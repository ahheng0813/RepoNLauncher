using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using RepoNLauncher.Models;

namespace RepoNLauncher.Services;

public interface IFlutterService
{
    Task<List<DeviceInfo>> GetDevicesAsync(CancellationToken ct = default);
    string BuildRunCommand(string deviceId);
}

public class FlutterService : IFlutterService
{
    private readonly IProcessRunner _runner;

    public FlutterService(IProcessRunner runner) => _runner = runner;

    public async Task<List<DeviceInfo>> GetDevicesAsync(CancellationToken ct = default)
    {
        // Run from the user's home directory; device listing isn't project-specific.
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var result = await _runner.RunCaptureAsync(home, "flutter devices --machine", ct);

        var devices = new List<DeviceInfo>();
        if (string.IsNullOrWhiteSpace(result.StdOut)) return devices;

        try
        {
            var dtos = JsonSerializer.Deserialize<List<FlutterDeviceDto>>(result.StdOut);
            if (dtos == null) return devices;

            foreach (var dto in dtos)
            {
                devices.Add(new DeviceInfo
                {
                    Id = dto.Id ?? string.Empty,
                    Name = dto.Name ?? dto.Id ?? "Unknown device",
                    Platform = dto.TargetPlatform ?? dto.Platform ?? "unknown",
                    IsEmulator = dto.Emulator,
                });
            }
        }
        catch (JsonException)
        {
            // `flutter devices --machine` prints non-JSON noise (e.g. a slow-start warning)
            // before the array on some setups; nothing usable to parse in that case.
        }

        return devices;
    }

    public string BuildRunCommand(string deviceId) =>
        string.IsNullOrWhiteSpace(deviceId) ? "flutter run" : $"flutter run -d {deviceId}";

    /// <summary>The device a flutter command of your own names: flutter run -d chrome, --device-id=emulator-5554.</summary>
    public static readonly Regex DeviceArgument = new(@"(?:^|\s)(?:-d|--device-id)(?:=|\s+)[""']?(?<device>[^\s""']+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Programs that run a file or tool on this PC.
    private static readonly Regex PcProgram = new(
        @"^\s*(?:""(?:[^""]*[\\/])?|(?:[^\s""]*[\\/])?)(?:dart|python|pythonw|py|node|npm|npx|yarn|pnpm|php|ruby|go|java|dotnet)(?:\.exe|\.cmd|\.bat)?""?(?:\s|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// A command of your own that runs on this PC rather than on a device, such as dart run tool\gen.dart or a Python
    /// server beside the app. One that isn't known to, such as a script that may start flutter, isn't one.
    /// </summary>
    public static bool RunsOnPc(string command) =>
        PcProgram.IsMatch(command) && !command.Contains("flutter", StringComparison.OrdinalIgnoreCase);

    // The flutter commands that start or reach an app on one device: flutter run, drive, attach, and test (for
    // integration tests). Also fvm flutter run, a path to flutter.bat, and flags of flutter's own first (flutter -v run).
    private static readonly Regex DeviceCommand = new(
        @"(?<=^|[\s&|(\\/""])flutter(?:\.bat|\.exe)?""?(?:\s+-{1,2}[\w-]+(?:=\S+)?)*\s+(?<verb>run|drive|attach|test)(?=\s|$|[&|)])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// A command of your own, sent to the device picked: -d and the device go after each flutter run, drive or attach in it
    /// (and flutter test of integration tests) that names no device of its own. Without them flutter picks a device
    /// itself, or stops to ask which when there are several.
    /// </summary>
    public static string OnDevice(string command, string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return command;
        var device = StartCommandBuilder.Quote(deviceId);
        return DeviceCommand.Replace(command, match =>
        {
            // Its arguments run to the next & or |, where cmd starts the next command.
            var end = command.IndexOfAny(['&', '|'], match.Index + match.Length);
            var arguments = command[(match.Index + match.Length)..(end < 0 ? command.Length : end)];
            if (DeviceArgument.IsMatch(match.Value + arguments)) return match.Value;
            // flutter test runs unit tests on this PC: only integration tests go to a device.
            if (match.Groups["verb"].Value.Equals("test", StringComparison.OrdinalIgnoreCase)
                && !arguments.Contains("integration_test", StringComparison.OrdinalIgnoreCase))
                return match.Value;
            return $"{match.Value} -d {device}";
        });
    }

    // flutter run and attach print this once they're connected to the app on the device. Only flutter's own line, from its
    // start: what the app itself logs comes after a prefix (I/flutter).
    private static readonly Regex DevToolsLine = new(
        @"^The Flutter DevTools debugger and profiler on .+ is available at: (?<url>https?://\S+)\s*$", RegexOptions.Compiled);

    /// <summary>
    /// The address of the app's debugger (Flutter DevTools) in a line flutter printed, at its Logging page; null for any
    /// other line. <paramref name="line"/> has no color codes.
    /// </summary>
    public static string? TryExtractDebuggerUrl(string line)
    {
        if (DevToolsLine.Match(line) is not { Success: true } match
            || !Uri.TryCreate(match.Groups["url"].Value, UriKind.Absolute, out var url) || !url.IsLoopback)
            return null;
        // DevTools' pages are paths under its address, which keep the app's own address in the query.
        return $"{url.GetLeftPart(UriPartial.Path).TrimEnd('/')}/logging{url.Query}";
    }

    /// <summary>Flutter's own line saying it's no longer connected to the app: it was closed, or the device went away.</summary>
    public static bool SaysDisconnected(string line) =>
        line.Trim() is "Lost connection to device." or "Application finished.";

    private class FlutterDeviceDto
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("targetPlatform")]
        public string? TargetPlatform { get; set; }

        [JsonPropertyName("platform")]
        public string? Platform { get; set; }

        [JsonPropertyName("emulator")]
        public bool Emulator { get; set; }
    }
}
