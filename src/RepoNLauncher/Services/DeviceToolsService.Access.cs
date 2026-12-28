using System.Collections.Concurrent;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace RepoNLauncher.Services;

/// <summary>
/// Getting to files adb's own user can't: an app's data as the app itself (run-as, which Android allows for debug builds,
/// and is how Android Studio does it), and anything at all as root, on a device that's rooted.
/// </summary>
public partial class DeviceToolsService
{
    /// <summary>Where each app keeps its own files, for the device's first user.</summary>
    public const string AppDataFolder = "/data/data";

    // The one folder adb, and an app run as itself, can both read: files on their way into an app's data stop here.
    private const string DeviceTempFolder = "/data/local/tmp";

    private const string Locked = "RNL_LOCKED";
    private const string Names = "RNL_NAMES";

    // /data/data/com.app, /data/user/0/com.app and /data/user_de/0/com.app (what it can read before the first unlock).
    private static readonly Regex AppPath = new(@"^/data/(?:data|user(?:_de)?/(?<user>\d+))/(?<app>[A-Za-z0-9_.]+)(?=/|$)", RegexOptions.Compiled);
    private static readonly Regex AppsFolder = new(@"^/data/(?:data|user(?:_de)?/(?<user>\d+))$", RegexOptions.Compiled);
    private static readonly Regex PackageLine = new(@"^  Package \[([A-Za-z0-9_.]+)\]", RegexOptions.Compiled);
    private static readonly Regex UserLine = new(@"UserInfo\{(\d+):", RegexOptions.Compiled);

    // Asking takes a moment, so an answer is kept, but not for long: the app can be reinstalled, the phone unrooted, or
    // another emulator started with the same serial.
    private static readonly TimeSpan AccessKept = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, (DateTime Asked, Access? Access, string? Problem)> _access = new();

    /// <summary>Whose commands reach a file: adb's own user's (no prefix), an app's, or root's.</summary>
    private sealed record Access(string? Prefix, bool IsRoot = false)
    {
        public static readonly Access Shell = new((string?)null);

        public string Wrap(string command) => Prefix == null ? command : $"{Prefix} {Quote(command)}";
    }

    /// <summary>A phone's storage: internal, or a card. adb gets to it as it is, and it ignores capitals in names.</summary>
    public static bool IsUserStorage(string path) => IsIn(path, "/sdcard") || IsIn(path, "/storage");

    private static bool IsIn(string path, string folder) => path == folder || path.StartsWith(folder + "/", StringComparison.Ordinal);

    // The least that reaches it. Throws with the reason when it's an app's data and Android won't open it.
    private async Task<Access> AccessToAsync(string serial, string path, CancellationToken ct)
    {
        if (IsUserStorage(path) || IsIn(path, DeviceTempFolder)) return Access.Shell;
        var match = AppPath.Match(path);
        if (!match.Success) return await RootAsync(serial, ct).ConfigureAwait(false) ?? Access.Shell;

        // As the app rather than root where both work, so files put there are the app's own.
        var app = match.Groups["app"].Value;
        var user = match.Groups["user"].Value;
        var prefix = RunAs(app, user);
        var (asApp, problem) = await KeptAsync($"{serial}|{prefix}", async () =>
        {
            var result = await RunAdbAsync(ct, CommandTimeout, "-s", serial, "shell", $"{prefix} {Quote($"echo {Done}")}").ConfigureAwait(false);
            return result.Output.Contains(Done, StringComparison.Ordinal)
                ? (new Access(prefix), null)
                : (null, RunAsProblem(app, FirstLine(result.Errors) ?? FirstLine(result.Output)));
        }).ConfigureAwait(false);
        return asApp ?? await RootAsync(serial, ct).ConfigureAwait(false) ?? throw new InvalidOperationException(problem);
    }

    private async Task<Dictionary<Access, List<string>>> ByAccessAsync(string serial, IEnumerable<string> paths, CancellationToken ct)
    {
        var groups = new Dictionary<Access, List<string>>();
        foreach (var path in paths)
        {
            var access = await AccessToAsync(serial, path, ct).ConfigureAwait(false);
            if (!groups.TryGetValue(access, out var group)) groups[access] = group = new List<string>();
            group.Add(path);
        }
        return groups;
    }

    private static string RunAs(string app, string user) => $"run-as {app}{(user is "" or "0" ? "" : $" --user {user}")} sh -c";

    private static string RunAsProblem(string app, string? said)
    {
        if (said?.Contains("not debuggable", StringComparison.Ordinal) == true)
            return $"{app} isn't a debug build. Android only opens the data of debug builds, unless the phone is rooted";
        if (said?.Contains("unknown package", StringComparison.Ordinal) == true) return $"{app} isn't installed as an app whose data can be opened";
        return said == null ? $"Android didn't open {app}'s data" : $"Android didn't open {app}'s data ({said})";
    }

    // Root, when adb has it already (after "adb root") or the device's su gives it. A rooted phone may ask on its screen
    // first. Magisk's su takes "-c"; the one in Android's own debuggable systems takes a user and a command.
    private async Task<Access?> RootAsync(string serial, CancellationToken ct)
    {
        var (root, _) = await KeptAsync($"{serial}|root", async () =>
        {
            const string script = "if [ \"$(id -u)\" = 0 ]; then echo 'RNL_ROOT=sh -c'; elif command -v su >/dev/null 2>&1; then "
                                  + "if [ \"$(su -c 'id -u' </dev/null 2>/dev/null)\" = 0 ]; then echo 'RNL_ROOT=su -c'; "
                                  + "elif [ \"$(su 0 sh -c 'id -u' </dev/null 2>/dev/null)\" = 0 ]; then echo 'RNL_ROOT=su 0 sh -c'; fi; fi";
            try
            {
                var result = await RunAdbAsync(ct, CommandTimeout, "-s", serial, "shell", script).ConfigureAwait(false);
                var line = result.Output.Split('\n').FirstOrDefault(l => l.StartsWith("RNL_ROOT=", StringComparison.Ordinal));
                return (line == null ? null : new Access(line["RNL_ROOT=".Length..].Trim(), IsRoot: true), (string?)null);
            }
            catch (TimeoutException)
            {
                return (null, null); // nobody answered the phone's question
            }
        }).ConfigureAwait(false);
        return root;
    }

    private async Task<(Access? Access, string? Problem)> KeptAsync(string key, Func<Task<(Access?, string?)>> ask)
    {
        if (_access.TryGetValue(key, out var kept) && DateTime.UtcNow - kept.Asked < AccessKept) return (kept.Access, kept.Problem);
        var (access, problem) = await ask().ConfigureAwait(false);
        _access[key] = (DateTime.UtcNow, access, problem);
        return (access, problem);
    }

    // What's known to be in a folder adb may go through but not list, as Android Studio shows them. Null when nothing is.
    private async Task<DeviceFolder?> ListLockedFolderAsync(string serial, string folder, CancellationToken ct)
    {
        if (AppsFolder.Match(folder) is { Success: true } apps) return await ListAppsAsync(serial, folder, apps.Groups["user"].Value, ct).ConfigureAwait(false);

        IReadOnlyList<string> names;
        switch (folder)
        {
            case "/data":
                names = ["app", "data", "local", "user", "user_de"];
                break;
            case "/data/local":
                names = ["tmp"];
                break;
            case "/storage/emulated":
                names = ["0"];
                break;
            case "/data/user" or "/data/user_de":
                var users = await RunAdbAsync(ct, CommandTimeout, "-s", serial, "shell", "pm list users").ConfigureAwait(false);
                names = UserLine.Matches(users.Output).Select(m => m.Groups[1].Value).ToList();
                break;
            case var _ when IsIn(folder, "/data/app"):
                // "package:/data/app/~~x==/com.app-y==/base.apk=com.app": the folders on the way to each app.
                var packages = await RunAdbAsync(ct, CommandTimeout, "-s", serial, "shell", "pm list packages -f").ConfigureAwait(false);
                names = packages.Output.Split('\n').Select(l => l.Trim())
                    .Where(l => l.StartsWith($"package:{folder}/", StringComparison.Ordinal))
                    .Select(l => l[$"package:{folder}/".Length..].Split('/')[0]).Distinct().ToList();
                break;
            default:
                return null;
        }
        if (names.Count == 0) return null;

        var stats = await RunAdbAsync(ct, CommandTimeout, "-s", serial, "shell",
            $"stat -L -c '{StatFormat}' {string.Join(' ', names.Select(n => Quote(Combine(folder, n))))}").ConfigureAwait(false);
        var files = ParseStats(stats.Output, folder);
        AddUnread(files, names, folder);
        return new DeviceFolder(files, "Android doesn't let adb list this folder, so only the folders known to be in it show.");
    }

    // Every app installed for the user. run-as opens the debug builds' data; the rest are there, but locked.
    private async Task<DeviceFolder> ListAppsAsync(string serial, string folder, string user, CancellationToken ct)
    {
        var installed = RunAdbAsync(ct, CommandTimeout, "-s", serial, "shell", $"pm list packages --user {(user == "" ? "0" : user)}");
        var dump = await RunAdbAsync(ct, CommandTimeout, "-s", serial, "shell",
            "dumpsys package packages | grep -E '^  Package \\[|^ +(flags|pkgFlags)=\\[.* DEBUGGABLE '").ConfigureAwait(false);
        var debug = new HashSet<string>(StringComparer.Ordinal);
        string? package = null;
        foreach (var line in dump.Output.Split('\n'))
        {
            if (PackageLine.Match(line) is { Success: true } match) package = match.Groups[1].Value;
            else if (package != null && line.Contains("DEBUGGABLE", StringComparison.Ordinal)) debug.Add(package);
        }

        var files = new List<DeviceFile>();
        if (debug.Count > 0)
        {
            // One that isn't installed for this user says so on stderr, and is left out.
            var stats = await RunAdbAsync(ct, CommandTimeout, "-s", serial, "shell", string.Join("; ", debug.Select(a =>
                $"{RunAs(a, user)} {Quote($"stat -L -c '{StatFormat}' {Quote(Combine(folder, a))}")}"))).ConfigureAwait(false);
            files = ParseStats(stats.Output, folder);
        }

        var open = files.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var line in (await installed.ConfigureAwait(false)).Output.Split('\n', StringSplitOptions.TrimEntries))
            if (line.StartsWith("package:", StringComparison.Ordinal) && line["package:".Length..] is { Length: > 0 } app && open.Add(app))
                files.Add(new DeviceFile(app, Combine(folder, app), true, 0, DateTime.MinValue, IsLocked: true));

        return new DeviceFolder(files, files.Any(f => f.IsLocked)
            ? "Android only opens the data of debug builds, so the other apps are locked. On a rooted phone they all open."
            : null);
    }

    // Names Android lists but says nothing more about. A name ending in a slash is a folder.
    private static void AddUnread(List<DeviceFile> files, IEnumerable<string> names, string folder)
    {
        var read = files.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var name in names)
        {
            var bare = name.TrimEnd('/');
            if (bare.Length > 0 && read.Add(bare)) files.Add(new DeviceFile(bare, Combine(folder, bare), name.EndsWith('/'), 0, DateTime.MinValue));
        }
    }

    // Files adb can't pull itself come as a tar archive, which every Android since 6 can make, unpacked as it arrives.
    private async Task<CopiedFiles> GetArchivedAsync(string serial, Access access, IReadOnlyList<string> devicePaths, string pcFolder, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var files = 0;
        long bytes = 0;
        foreach (var group in devicePaths.GroupBy(ParentOf))
        {
            var names = string.Join(' ', group.Select(p => Quote(NameOf(p))));
            // What tar complains of would be mixed in with the archive, so only whether it worked comes, after it.
            var command = access.Wrap($"tar -c -C {Quote(group.Key)} -- {names} 2>/dev/null; echo {Done}$?");
            using var process = StartAdb(NewAdbStartInfo("-s", serial, "exec-out", command));
            var errors = process.StandardError.ReadToEndAsync(ct);
            var found = false;
            var end = string.Empty;
            try
            {
                var stream = process.StandardOutput.BaseStream;
                await using (var tar = new TarReader(stream, leaveOpen: true))
                {
                    while (await tar.GetNextEntryAsync(copyData: false, ct).ConfigureAwait(false) is { } entry)
                    {
                        found = true;
                        var target = PathOnPc(pcFolder, entry.Name);
                        if (target == null) continue;
                        switch (entry.EntryType)
                        {
                            case TarEntryType.Directory:
                                Directory.CreateDirectory(target);
                                break;
                            case TarEntryType.HardLink when PathOnPc(pcFolder, entry.LinkName) is { } original && File.Exists(original):
                                File.Copy(original, target, overwrite: true);
                                files++;
                                break;
                            case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                                await using (var file = File.Create(target))
                                    if (entry.DataStream is { } data) await data.CopyToAsync(file, ct).ConfigureAwait(false);
                                if (entry.ModificationTime.Year >= 1980) File.SetLastWriteTimeUtc(target, entry.ModificationTime.UtcDateTime);
                                files++;
                                bytes += entry.Length;
                                break;
                            // Links to elsewhere on the phone, sockets and the like mean nothing on this PC.
                        }
                    }
                }
                using var rest = new StreamReader(stream, Encoding.ASCII);
                end = await rest.ReadToEndAsync(ct).ConfigureAwait(false);
                await process.WaitForExitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Kill(process);
                throw;
            }
            catch (Exception e) when (e is IOException or InvalidDataException or FormatException or UnauthorizedAccessException or ArgumentException)
            {
                // Not an archive, or one cut short: the device went, most likely. Or this PC couldn't write it.
                Kill(process);
                throw new InvalidOperationException(e is EndOfStreamException or InvalidDataException or FormatException
                    ? "the phone stopped sending the files" : e.Message);
            }
            if (!found) throw new InvalidOperationException(CleanAdbError(await errors.ConfigureAwait(false)) ?? "Android didn't let them be read");
            if (!end.Contains(Done + "0", StringComparison.Ordinal)) throw new InvalidOperationException("some of the files couldn't be read, so not everything was copied");
        }
        return new CopiedFiles(files, bytes, watch.Elapsed.TotalSeconds);
    }

    // Where an archive's entry goes: always inside the folder, with "_" for characters Windows doesn't allow in names.
    private static string? PathOnPc(string pcFolder, string entry)
    {
        var parts = entry.Split('/').Where(p => p is not "" and not "." and not "..").Select(NameOnPc).ToArray();
        return parts.Length == 0 ? null : Path.Combine([pcFolder, .. parts]);
    }

    private static string NameOnPc(string name)
    {
        var allowed = string.Join('_', name.Split(Path.GetInvalidFileNameChars()));
        return allowed.TrimEnd('.', ' ') is { Length: > 0 } trimmed && trimmed.Length == allowed.Length ? allowed : allowed[..^1] + "_";
    }

    // Files going where adb can't push them stop in its temp folder on the way.
    private async Task<CopiedFiles?> SendThroughTempAsync(string serial, IReadOnlyList<string> paths, string folder, CancellationToken ct)
    {
        var temp = $"{DeviceTempFolder}/RepoNLauncher-{Guid.NewGuid():N}";
        await RunShellAsync(serial, $"mkdir {Quote(temp)}", ct).ConfigureAwait(false);
        try
        {
            var sent = await PushAsync(serial, paths, temp + "/", ct).ConfigureAwait(false);
            await CopyOnDeviceAsync(serial, paths.Select(p => Path.GetFileName(p.TrimEnd('\\', '/')))
                .Select(name => (Combine(temp, name), Combine(folder, name))).ToList(), ct).ConfigureAwait(false);
            return sent;
        }
        finally
        {
            try
            {
                await RunShellAsync(serial, $"rm -rf {Quote(temp)}", CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e) when (e is InvalidOperationException or TimeoutException)
            {
                // unplugged, most likely
            }
        }
    }

    // One copy, as a shell command, by whoever can read the one end and write the other.
    private async Task<string> CopyScriptAsync(string serial, string from, string to, CancellationToken ct)
    {
        var reader = await AccessToAsync(serial, from, ct).ConfigureAwait(false);
        var writer = await AccessToAsync(serial, to, ct).ConfigureAwait(false);
        // "folder/." copies what's in the folder, so one that's there already gets it added rather than a copy inside it.
        var copy = $"if [ -d {Quote(from)} ]; then mkdir -p {Quote(to)} && cp -r {Quote(from + "/.")} {Quote(to + "/")}; "
                   + $"else cp {Quote(from)} {Quote(to)}; fi";
        if (reader.IsRoot || writer.IsRoot) return (reader.IsRoot ? reader : writer).Wrap($"{copy}{GiveToApp(to)}");
        if (reader == writer) return reader.Wrap(copy);

        // Neither can do both, so one packs it and the other unpacks it. Only a copy beside the original gets another
        // name, and that's one reader's. The app's files are for it alone, not as open as the temp folder's.
        var pack = reader.Wrap($"tar -c -C {Quote(ParentOf(from))} -- {Quote(NameOf(from))}");
        var unpack = writer.Wrap($"(umask 077; tar -x -C {Quote(ParentOf(to))})");
        return $"{pack} | {unpack}";
    }

    // Files root puts in an app's data would be root's, which the app couldn't open.
    private static string GiveToApp(string path)
    {
        if (AppPath.Match(path) is not { Success: true } match) return "";
        return $" && chown -R \"$(stat -c %u:%g {Quote(match.Value)})\" {Quote(path)} && restorecon -R {Quote(path)}";
    }

    private static string NameOf(string path) => path[(path.TrimEnd('/').LastIndexOf('/') + 1)..].TrimEnd('/');
}
