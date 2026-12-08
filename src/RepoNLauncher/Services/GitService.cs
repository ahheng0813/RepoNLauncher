using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using RepoNLauncher.Models;

namespace RepoNLauncher.Services;

public interface IGitService
{
    bool IsGitRepo(string path);
    bool HasMergeConflict(string path);
    Task<GitPullResult> PullAsync(string path, CancellationToken ct = default);

    /// <summary>
    /// Pulls, then puts the current branch's own commits back on top of what came in. Uncommitted changes are set aside
    /// meanwhile and put back after; when they clash with what came in, the files are left conflicted and a copy stays
    /// in the stash list. A rebase that stops on a clash is left in progress (<see cref="IsRebasing"/>).
    /// </summary>
    Task<GitPullResult> PullRebaseAsync(string path, CancellationToken ct = default);
    bool IsRebasing(string path);
    Task<GitPullResult> AbortRebaseAsync(string path, CancellationToken ct = default);
    Task<GitPullResult> MergeAsync(string path, string branch, CancellationToken ct = default);
    Task<GitPullResult> FetchAsync(string path, CancellationToken ct = default);
    Task<GitPullResult> PushAsync(string path, string remote, string branch, CancellationToken ct = default);

    /// <summary>Pushes the current branch to the remote branch it pulls from, even when that one has another name.</summary>
    Task<GitPullResult> PushToUpstreamAsync(string path, CancellationToken ct = default);
    Task<string> GetCurrentBranchAsync(string path, CancellationToken ct = default);

    /// <summary>
    /// Clones <paramref name="url"/> into <paramref name="folder"/> and checks out <paramref name="branch"/>, or the
    /// remote's default branch when it's null. Each of git's progress lines goes to <paramref name="progress"/>.
    /// Cancelling stops git and removes the folder it was making.
    /// </summary>
    Task<GitPullResult> CloneAsync(string url, string folder, string? branch, IProgress<string>? progress, CancellationToken ct = default);

    /// <summary>The remote a new branch is published to: origin, else the first remote; null when the repo has none.</summary>
    Task<string?> GetPublishRemoteAsync(string path, CancellationToken ct = default);

    /// <summary>The folder of the git repo <paramref name="path"/> is in (itself, or a folder above); null when it's in none.</summary>
    Task<string?> GetRepoRootAsync(string path, CancellationToken ct = default);

    /// <summary>The branch checked out, even one with no commits yet; null when HEAD is detached.</summary>
    Task<string?> GetBranchNameAsync(string path, CancellationToken ct = default);

    /// <summary>Whether the current branch has a commit yet; a repo just made with git init has none.</summary>
    Task<bool> HasCommitsAsync(string path, CancellationToken ct = default);

    /// <summary>Makes the folder a git repo. Its first branch is the one git is set to start with, else main.</summary>
    Task<GitPullResult> InitAsync(string path, CancellationToken ct = default);

    /// <summary>Each remote's name and the URL it fetches from.</summary>
    Task<Dictionary<string, string>> GetRemotesAsync(string path, CancellationToken ct = default);

    Task<GitPullResult> AddRemoteAsync(string path, string name, string url, CancellationToken ct = default);

    /// <summary>The branch the current one pulls from, such as origin/main; null when it has none.</summary>
    Task<string?> GetUpstreamAsync(string path, CancellationToken ct = default);

    Task<GitBranches> GetBranchesAsync(string path, CancellationToken ct = default);

    /// <summary>Switches to a local branch, or with <paramref name="remote"/> makes a local branch that tracks the remote one.</summary>
    Task<GitPullResult> SwitchBranchAsync(string path, string branch, string? remote, CancellationToken ct = default);

    /// <summary>Makes a branch starting at <paramref name="startPoint"/> (a branch, or a remote's as origin/main), and switches to it when asked.</summary>
    Task<GitPullResult> CreateBranchAsync(string path, string name, string startPoint, bool switchTo, CancellationToken ct = default);

    /// <summary>Whether git accepts <paramref name="name"/> as a branch name.</summary>
    Task<bool> IsValidBranchNameAsync(string path, string name, CancellationToken ct = default);

    /// <summary>What to merge to take in <paramref name="branch"/>: the remote's copy when there is one, else the local branch.</summary>
    Task<string> MergeRefForAsync(string path, string branch, CancellationToken ct = default);

    /// <summary>The remote's default branch (what origin/HEAD points at), or null when git doesn't know it.</summary>
    Task<string?> GetRemoteDefaultBranchAsync(string path, string remote, CancellationToken ct = default);

    /// <summary>Subjects of the commits in a range such as origin/main..HEAD, newest first, at most <paramref name="max"/>.</summary>
    Task<List<string>> GetCommitSubjectsAsync(string path, string range, int max, CancellationToken ct = default);
    Task<GitStatusSummary> GetStatusAsync(string path, CancellationToken ct = default);

    /// <summary>
    /// A page of the history that <paramref name="from"/> (HEAD, or a commit's hash) reaches, newest first: at most
    /// <paramref name="count"/> commits, after leaving out the first <paramref name="skip"/>.
    /// </summary>
    Task<List<CommitInfo>> GetCommitsAsync(string path, string from, int skip, int count, CancellationToken ct = default);

    /// <summary>
    /// The newest commits on the current branch, at most <paramref name="max"/>, with <paramref name="text"/> in their
    /// message, author, hash, the paths of the files they changed, or the lines they added or removed; ignoring case.
    /// </summary>
    Task<List<CommitInfo>> SearchCommitsAsync(string path, string text, int max, CancellationToken ct = default);

    /// <summary>The files a commit changed, against its first parent.</summary>
    Task<List<FileChangeInfo>> GetCommitFilesAsync(string path, CommitInfo commit, CancellationToken ct = default);

    /// <summary>Paths of the files a commit added or removed a line with <paramref name="text"/> in, ignoring case.</summary>
    Task<List<string>> GetCommitFilesChangingAsync(string path, CommitInfo commit, string text, CancellationToken ct = default);
    Task<string> GetCommitFileDiffAsync(string path, CommitInfo commit, FileChangeInfo file, CancellationToken ct = default);

    Task<List<FileChangeInfo>> GetChangedFilesAsync(string path, CancellationToken ct = default);
    Task<string> GetFileDiffAsync(string path, FileChangeInfo file, CancellationToken ct = default);
    Task<GitPullResult> DiscardFileAsync(string path, FileChangeInfo file, CancellationToken ct = default);
    Task<GitPullResult> DiscardAllAsync(string path, CancellationToken ct = default);

    Task<GitPullResult> StashAsync(string path, string? message, CancellationToken ct = default);
    Task<List<StashInfo>> GetStashListAsync(string path, CancellationToken ct = default);
    Task<GitPullResult> StashApplyAsync(string path, string reference, CancellationToken ct = default);
    Task<GitPullResult> StashDropAsync(string path, string reference, CancellationToken ct = default);

    Task<GitPullResult> ResolveConflictAsync(string path, string filePath, ConflictResolution resolution, CancellationToken ct = default);
    Task<GitPullResult> MarkResolvedAsync(string path, string filePath, CancellationToken ct = default);
    Task<GitPullResult> AbortMergeAsync(string path, CancellationToken ct = default);
    Task<GitPullResult> CommitMergeAsync(string path, CancellationToken ct = default);
    Task<GitPullResult> CommitAllAsync(string path, string message, CancellationToken ct = default);
}

public class GitService : IGitService
{
    private const string FieldSep = "\u001f";
    private const string RecordSep = "\u001e";
    private readonly IProcessRunner _runner;

    public GitService(IProcessRunner runner) => _runner = runner;

    public bool IsGitRepo(string path) => Directory.Exists(Path.Combine(path, ".git"));

    public bool HasMergeConflict(string path) => File.Exists(Path.Combine(path, ".git", "MERGE_HEAD"));

    private static GitPullResult BuildResult(CaptureResult result)
    {
        var output = (result.StdOut + result.StdErr).Trim();
        return new GitPullResult
        {
            Success = result.ExitCode == 0,
            Output = output,
            AlreadyUpToDate = output.Contains("Already up to date", StringComparison.OrdinalIgnoreCase),
        };
    }

    public async Task<GitPullResult> PullAsync(string path, CancellationToken ct = default) =>
        BuildResult(await _runner.RunCaptureAsync(path, "git pull --ff-only", ct));

    public async Task<GitPullResult> PullRebaseAsync(string path, CancellationToken ct = default) =>
        BuildResult(await _runner.RunCaptureAsync(path, "git pull --rebase --autostash", ct));

    public bool IsRebasing(string path) =>
        Directory.Exists(Path.Combine(path, ".git", "rebase-merge")) || Directory.Exists(Path.Combine(path, ".git", "rebase-apply"));

    public async Task<GitPullResult> AbortRebaseAsync(string path, CancellationToken ct = default) =>
        BuildResult(await _runner.RunCaptureAsync(path, "git rebase --abort", ct));

    // Commands go through cmd.exe, so branch names are quoted: git allows & ( ) and the like in them.
    public async Task<GitPullResult> MergeAsync(string path, string branch, CancellationToken ct = default) =>
        BuildResult(await _runner.RunCaptureAsync(path, $"git merge --no-edit \"{branch}\"", ct));

    public async Task<GitPullResult> FetchAsync(string path, CancellationToken ct = default) =>
        BuildResult(await _runner.RunCaptureAsync(path, "git fetch", ct));

    public async Task<GitPullResult> PushAsync(string path, string remote, string branch, CancellationToken ct = default) =>
        BuildResult(await _runner.RunCaptureAsync(path, $"git push -u \"{remote}\" \"{branch}\"", ct));

    // push.default=upstream sends only this branch, whatever the repo's own push.default says.
    public async Task<GitPullResult> PushToUpstreamAsync(string path, CancellationToken ct = default) =>
        BuildResult(await _runner.RunCaptureAsync(path, "git -c push.default=upstream push", ct));

    public async Task<GitPullResult> CloneAsync(
        string url, string folder, string? branch, IProgress<string>? progress, CancellationToken ct = default)
    {
        // Straight to git rather than through cmd.exe like the other commands, so nothing in the folder or branch name
        // needs quoting for cmd.exe.
        var startInfo = new ProcessStartInfo("git")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(folder)!,
        };
        startInfo.ArgumentList.Add("clone");
        startInfo.ArgumentList.Add("--progress");
        if (branch != null)
        {
            startInfo.ArgumentList.Add("--branch");
            startInfo.ArgumentList.Add(branch);
        }
        startInfo.ArgumentList.Add("--");
        startInfo.ArgumentList.Add(url);
        startInfo.ArgumentList.Add(folder);
        // As in RunCaptureAsync: Git Credential Manager can still ask for a sign-in in its own window.
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";

        var existed = Directory.Exists(folder);
        using var process = new Process { StartInfo = startInfo };
        try { process.Start(); }
        catch (Win32Exception) { return new GitPullResult { Output = "Git isn't installed, or isn't on the PATH." }; }

        var output = new StringBuilder();
        var stdOut = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stdErr = ReadProgressAsync(process.StandardError, output, progress);
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            // git can't tidy up after being killed, so the half-made clone is removed here.
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            await process.WaitForExitAsync(CancellationToken.None);
            if (!existed) DeleteFolder(folder);
            throw;
        }

        await Task.WhenAll(stdOut, stdErr);
        output.Insert(0, await stdOut);
        return new GitPullResult { Success = process.ExitCode == 0, Output = output.ToString().Trim() };
    }

    // git writes its progress to stderr, rewriting one line with \r as the percentage goes up. Each version of the line
    // is reported; only finished lines (a progress line's last version, messages, errors) are kept in the output.
    private static async Task ReadProgressAsync(StreamReader reader, StringBuilder output, IProgress<string>? progress)
    {
        var buffer = new char[1024];
        var line = new StringBuilder();
        int read;
        while ((read = await reader.ReadAsync(buffer, CancellationToken.None)) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                if (buffer[i] is not ('\r' or '\n'))
                {
                    line.Append(buffer[i]);
                    continue;
                }
                if (line.Length == 0) continue;

                var text = line.ToString();
                progress?.Report(text);
                if (buffer[i] == '\n') output.AppendLine(text);
                line.Clear();
            }
        }
        if (line.Length > 0) output.AppendLine(line.ToString());
    }

    // Git makes its object files read-only, which Directory.Delete won't remove.
    private static void DeleteFolder(string folder)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public async Task<string?> GetPublishRemoteAsync(string path, CancellationToken ct = default)
    {
        var result = await _runner.RunCaptureAsync(path, "git remote", ct);
        var remotes = result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return remotes.Contains("origin") ? "origin" : remotes.FirstOrDefault();
    }

    public async Task<string?> GetRepoRootAsync(string path, CancellationToken ct = default)
    {
        var result = await _runner.RunCaptureAsync(path, "git", ["rev-parse", "--show-toplevel"], ct);
        var root = result.StdOut.Trim();
        if (result.ExitCode != 0 || root.Length == 0) return null;
        // git answers with forward slashes: C:/Users/me/app.
        try { return Path.GetFullPath(root); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    // rev-parse --abbrev-ref says HEAD until the first commit; symbolic-ref already knows the branch's name.
    public async Task<string?> GetBranchNameAsync(string path, CancellationToken ct = default)
    {
        var result = await _runner.RunCaptureAsync(path, "git", ["symbolic-ref", "--quiet", "--short", "HEAD"], ct);
        var branch = result.StdOut.Trim();
        return result.ExitCode == 0 && branch.Length > 0 ? branch : null;
    }

    public async Task<bool> HasCommitsAsync(string path, CancellationToken ct = default) =>
        (await _runner.RunCaptureAsync(path, "git", ["rev-parse", "--verify", "--quiet", "HEAD"], ct)).ExitCode == 0;

    // GitHub, like git's own hint, starts repos on main; someone who set init.defaultBranch for themselves gets theirs.
    // Only their own (global) setting counts: the Git for Windows installer puts master in the system-wide config,
    // which says nothing about what the user wants. Setting HEAD afterwards rather than git init --initial-branch
    // also works with a git from before 2.28.
    public async Task<GitPullResult> InitAsync(string path, CancellationToken ct = default)
    {
        var configured = await _runner.RunCaptureAsync(path, "git", ["config", "--global", "--get", "init.defaultBranch"], ct);
        var init = await _runner.RunCaptureAsync(path, "git", ["init"], ct);
        if (init.ExitCode != 0 || configured.StdOut.Trim().Length > 0) return BuildResult(init);
        return BuildResult(await _runner.RunCaptureAsync(path, "git", ["symbolic-ref", "HEAD", "refs/heads/main"], ct));
    }

    public async Task<Dictionary<string, string>> GetRemotesAsync(string path, CancellationToken ct = default)
    {
        // "origin\thttps://github.com/me/app.git (fetch)", then the same with (push).
        var result = await _runner.RunCaptureAsync(path, "git", ["remote", "-v"], ct);
        var remotes = new Dictionary<string, string>();
        foreach (var line in result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split('\t', 2);
            if (parts.Length == 2 && parts[1].EndsWith(" (fetch)", StringComparison.Ordinal))
                remotes.TryAdd(parts[0], parts[1][..^" (fetch)".Length]);
        }
        return remotes;
    }

    public async Task<GitPullResult> AddRemoteAsync(string path, string name, string url, CancellationToken ct = default) =>
        BuildResult(await _runner.RunCaptureAsync(path, "git", ["remote", "add", name, url], ct));

    public async Task<string> GetCurrentBranchAsync(string path, CancellationToken ct = default)
    {
        var result = await _runner.RunCaptureAsync(path, "git rev-parse --abbrev-ref HEAD", ct);
        return result.StdOut.Trim();
    }

    public async Task<string?> GetUpstreamAsync(string path, CancellationToken ct = default)
    {
        var result = await _runner.RunCaptureAsync(path, "git rev-parse --abbrev-ref --symbolic-full-name @{u}", ct);
        var upstream = result.StdOut.Trim();
        return result.ExitCode == 0 && upstream.Length > 0 ? upstream : null;
    }

    public async Task<GitBranches> GetBranchesAsync(string path, CancellationToken ct = default)
    {
        var result = await _runner.RunCaptureAsync(path, "git for-each-ref --format=%(refname) refs/heads refs/remotes", ct);
        var local = new List<string>();
        var remote = new List<RemoteBranch>();
        foreach (var line in result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith("refs/heads/", StringComparison.Ordinal))
            {
                local.Add(line["refs/heads/".Length..]);
            }
            else if (line.StartsWith("refs/remotes/", StringComparison.Ordinal))
            {
                // refs/remotes/origin/feature/login: the remote is the first part, the rest is the branch.
                var parts = line["refs/remotes/".Length..].Split('/', 2);
                if (parts.Length == 2 && parts[1] != "HEAD") remote.Add(new RemoteBranch(parts[0], parts[1]));
            }
        }
        return new GitBranches(local, remote);
    }

    public async Task<GitPullResult> SwitchBranchAsync(string path, string branch, string? remote, CancellationToken ct = default)
    {
        var command = remote == null ? $"git switch \"{branch}\"" : $"git switch --track \"{remote}/{branch}\"";
        return BuildResult(await _runner.RunCaptureAsync(path, command, ct));
    }

    // --no-track: a branch started from origin/main would otherwise pull from main and push nowhere it could.
    // It gets its own remote branch when it's first pushed (Publish branch, or Create Pull Request, does that).
    public async Task<GitPullResult> CreateBranchAsync(string path, string name, string startPoint, bool switchTo, CancellationToken ct = default)
    {
        var command = switchTo
            ? $"git switch --no-track -c \"{name}\" \"{startPoint}\""
            : $"git branch --no-track \"{name}\" \"{startPoint}\"";
        return BuildResult(await _runner.RunCaptureAsync(path, command, ct));
    }

    public async Task<bool> IsValidBranchNameAsync(string path, string name, CancellationToken ct = default) =>
        (await _runner.RunCaptureAsync(path, $"git check-ref-format --branch \"{name}\"", ct)).ExitCode == 0;

    public async Task<string> MergeRefForAsync(string path, string branch, CancellationToken ct = default)
    {
        var upstream = await _runner.RunCaptureAsync(path, $"git rev-parse --verify --quiet \"refs/remotes/origin/{branch}\"", ct);
        return upstream.ExitCode == 0 ? $"origin/{branch}" : branch;
    }

    public async Task<string?> GetRemoteDefaultBranchAsync(string path, string remote, CancellationToken ct = default)
    {
        var result = await _runner.RunCaptureAsync(path, $"git symbolic-ref --short \"refs/remotes/{remote}/HEAD\"", ct);
        var head = result.StdOut.Trim();
        return result.ExitCode == 0 && head.StartsWith(remote + "/", StringComparison.Ordinal) ? head[(remote.Length + 1)..] : null;
    }

    public async Task<List<string>> GetCommitSubjectsAsync(string path, string range, int max, CancellationToken ct = default)
    {
        var result = await _runner.RunCaptureAsync(path, $"git log -n {max} --format=%s \"{range}\"", ct);
        return result.ExitCode == 0
            ? result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
            : [];
    }

    public async Task<GitStatusSummary> GetStatusAsync(string path, CancellationToken ct = default)
    {
        var summary = new GitStatusSummary();

        summary.Branch = await GetCurrentBranchAsync(path, ct);

        var porcelain = await _runner.RunCaptureAsync(path, "git status --porcelain", ct);
        summary.IsDirty = !string.IsNullOrWhiteSpace(porcelain.StdOut);

        var aheadBehind = await _runner.RunCaptureAsync(path, "git rev-list --left-right --count HEAD...@{u}", ct);
        // Fails when the branch pulls from nowhere: it was made here and never pushed, or its remote branch was deleted.
        summary.HasUpstream = aheadBehind.ExitCode == 0;
        if (aheadBehind.ExitCode == 0)
        {
            var parts = aheadBehind.StdOut.Trim().Split('\t', ' ');
            if (parts.Length == 2 && int.TryParse(parts[0], out var ahead) && int.TryParse(parts[1], out var behind))
            {
                summary.Ahead = ahead;
                summary.Behind = behind;
            }
        }

        return summary;
    }

    private const string CommitFormat = $"%H{FieldSep}%P{FieldSep}%an{FieldSep}%aI{FieldSep}%s{FieldSep}%b{RecordSep}";

    public async Task<List<CommitInfo>> GetCommitsAsync(string path, string from, int skip, int count, CancellationToken ct = default)
    {
        // The -- keeps git from taking the hash for a file's name.
        var result = await _runner.RunCaptureAsync(path, "git",
            ["log", $"--skip={skip}", $"-n{count}", $"--pretty=format:{CommitFormat}", from, "--"], ct);
        return ParseCommits(result);
    }

    public async Task<List<CommitInfo>> SearchCommitsAsync(string path, string text, int max, CancellationToken ct = default)
    {
        // git log only finds commits matching every search it's given, so each is its own run and the results are put
        // together. The text goes to git as typed, not through cmd.exe, so quotes, & or % in it are just searched for.
        string[] log = ["log", $"-n{max}", $"--pretty=format:{CommitFormat}", "-i"];
        var glob = EscapeGlob(text);
        var searches = new List<Task<CaptureResult>>
        {
            _runner.RunCaptureAsync(path, "git", [.. log, "-F", $"--grep={text}"], ct),
            _runner.RunCaptureAsync(path, "git", [.. log, "-F", $"--author={text}"], ct),
            // The lines a commit added or removed; -G takes a regex, so the text's own . * ( and such are escaped.
            _runner.RunCaptureAsync(path, "git", [.. log, $"-G{EscapeRegex(text)}"], ct),
            // A file's name, or a folder's anywhere in its path.
            _runner.RunCaptureAsync(path, "git", [.. log, "--", $":(icase,glob)**/*{glob}*", $":(icase,glob)**/*{glob}*/**"], ct),
        };
        if (text.Length >= 4 && text.All(char.IsAsciiHexDigit))
            searches.Add(_runner.RunCaptureAsync(path, "git", ["log", "-n1", $"--pretty=format:{CommitFormat}", text, "--"], ct));

        var results = await Task.WhenAll(searches);
        return results.SelectMany(ParseCommits)
            .DistinctBy(c => c.Hash)
            .OrderByDescending(c => c.Date)
            .Take(max)
            .ToList();
    }

    private static string EscapeRegex(string text)
    {
        var escaped = new StringBuilder(text.Length * 2);
        foreach (var c in text)
        {
            if (@"\.^$|()[]{}*+?".Contains(c)) escaped.Append('\\');
            escaped.Append(c);
        }
        return escaped.ToString();
    }

    private static string EscapeGlob(string text)
    {
        var escaped = new StringBuilder(text.Length * 2);
        foreach (var c in text)
        {
            if (@"\*?[]".Contains(c)) escaped.Append('\\');
            escaped.Append(c);
        }
        return escaped.ToString();
    }

    private static List<CommitInfo> ParseCommits(CaptureResult result)
    {
        var commits = new List<CommitInfo>();
        if (result.ExitCode != 0) return commits;

        var records = result.StdOut.Split(RecordSep, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var record in records)
        {
            var fields = record.Split(FieldSep);
            if (fields.Length < 6) continue;

            commits.Add(new CommitInfo
            {
                Hash = fields[0],
                // %P lists every parent, a merge's first parent first; the repo's first commit has none.
                ParentHash = fields[1].Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(),
                Author = fields[2],
                Date = DateTimeOffset.TryParse(fields[3], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                    ? date
                    : DateTimeOffset.MinValue,
                Message = fields[4],
                Body = fields[5].Trim(),
            });
        }

        return commits;
    }

    // Against the first parent, so a merge shows what it brought into the branch; the first commit is shown against
    // nothing (--root). diff-tree is plumbing, so a diff.external tool or color setting doesn't change its output.
    private static string CommitDiffTrees(CommitInfo commit) =>
        commit.ParentHash == null ? $"--root \"{commit.Hash}\"" : $"\"{commit.ParentHash}\" \"{commit.Hash}\"";

    public async Task<List<FileChangeInfo>> GetCommitFilesAsync(string path, CommitInfo commit, CancellationToken ct = default)
    {
        var result = await _runner.RunCaptureAsync(
            path, $"git diff-tree -r -z -M --name-status --no-commit-id {CommitDiffTrees(commit)}", ct);
        var files = new List<FileChangeInfo>();
        if (result.ExitCode != 0) return files;

        // Each status is followed by its path, or for a rename by the old path then the new one.
        var tokens = result.StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i + 1 < tokens.Length; i += 2)
        {
            var status = tokens[i][0];
            string? originalPath = null;
            if (status is 'R' or 'C')
            {
                if (i + 2 >= tokens.Length) break;
                originalPath = tokens[++i];
            }

            files.Add(new FileChangeInfo
            {
                Path = tokens[i + 1],
                OriginalPath = originalPath,
                Type = status switch
                {
                    'A' => FileChangeType.Added,
                    'D' => FileChangeType.Deleted,
                    'R' => FileChangeType.Renamed,
                    'C' => FileChangeType.Copied,
                    _ => FileChangeType.Modified,
                },
            });
        }

        return files;
    }

    public async Task<List<string>> GetCommitFilesChangingAsync(string path, CommitInfo commit, string text, CancellationToken ct = default)
    {
        string[] trees = commit.ParentHash == null ? ["--root", commit.Hash] : [commit.ParentHash, commit.Hash];
        var result = await _runner.RunCaptureAsync(
            path, "git", ["diff-tree", "-r", "-z", "-M", "--name-only", "--no-commit-id", "-i", $"-G{EscapeRegex(text)}", .. trees], ct);
        return result.ExitCode != 0 ? [] : [.. result.StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries)];
    }

    public async Task<string> GetCommitFileDiffAsync(string path, CommitInfo commit, FileChangeInfo file, CancellationToken ct = default)
    {
        // A rename is only found as one when both its paths are given. Literal pathspecs: a file such as [id].tsx
        // would otherwise be read as a pattern.
        var paths = file.OriginalPath != null ? $"\"{file.OriginalPath}\" \"{file.Path}\"" : $"\"{file.Path}\"";
        var result = await _runner.RunCaptureAsync(
            path, $"git --literal-pathspecs diff-tree -r -p -M --no-commit-id {CommitDiffTrees(commit)} -- {paths}", ct);
        var diff = result.StdOut.Trim();
        return string.IsNullOrEmpty(diff) ? "(no textual changes — possibly a binary file)" : diff;
    }

    public async Task<List<FileChangeInfo>> GetChangedFilesAsync(string path, CancellationToken ct = default)
    {
        var result = await _runner.RunCaptureAsync(path, "git status --porcelain=v1 -z", ct);
        var changes = new List<FileChangeInfo>();
        if (string.IsNullOrEmpty(result.StdOut)) return changes;

        var tokens = result.StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < tokens.Length; i++)
        {
            var entry = tokens[i];
            if (entry.Length < 4) continue;

            var x = entry[0];
            var y = entry[1];
            var filePath = entry[3..];

            string? originalPath = null;
            if (x is 'R' or 'C' || y is 'R' or 'C')
            {
                if (i + 1 < tokens.Length) originalPath = tokens[++i];
            }

            changes.Add(new FileChangeInfo
            {
                Path = filePath,
                OriginalPath = originalPath,
                Type = ClassifyChange(x, y),
                IsStaged = x != ' ' && x != '?',
            });
        }

        return changes;
    }

    private static FileChangeType ClassifyChange(char x, char y)
    {
        if (x == '?' && y == '?') return FileChangeType.Untracked;
        if (x == 'U' || y == 'U' || (x == 'A' && y == 'A') || (x == 'D' && y == 'D')) return FileChangeType.Conflicted;
        if (x == 'R' || y == 'R') return FileChangeType.Renamed;
        if (x == 'C' || y == 'C') return FileChangeType.Copied;
        if (x == 'D' || y == 'D') return FileChangeType.Deleted;
        if (x == 'A' || y == 'A') return FileChangeType.Added;
        return FileChangeType.Modified;
    }

    public async Task<string> GetFileDiffAsync(string path, FileChangeInfo file, CancellationToken ct = default)
    {
        if (file.Type == FileChangeType.Untracked)
        {
            var fullPath = Path.Combine(path, file.Path);
            if (!File.Exists(fullPath)) return "(file not found)";
            try
            {
                var text = await File.ReadAllTextAsync(fullPath, ct);
                var lines = text.Replace("\r\n", "\n").Split('\n');
                return string.Join('\n', lines.Select(l => "+" + l));
            }
            catch (IOException)
            {
                return "(unable to read file — likely binary)";
            }
        }

        // --no-ext-diff bypasses any diff.external tool (e.g. Diffchecker) configured globally,
        // which would otherwise shell out to a GUI tool instead of returning text here.
        var result = await _runner.RunCaptureAsync(path, $"git diff --no-ext-diff HEAD -- \"{file.Path}\"", ct);
        var diff = result.StdOut.Trim();
        return string.IsNullOrEmpty(diff) ? "(no textual changes — possibly a binary file)" : diff;
    }

    public async Task<GitPullResult> DiscardFileAsync(string path, FileChangeInfo file, CancellationToken ct = default)
    {
        var command = file.Type == FileChangeType.Untracked
            ? $"git clean -f -- \"{file.Path}\""
            : $"git checkout -- \"{file.Path}\"";
        return BuildResult(await _runner.RunCaptureAsync(path, command, ct));
    }

    public async Task<GitPullResult> DiscardAllAsync(string path, CancellationToken ct = default)
    {
        var reset = await _runner.RunCaptureAsync(path, "git reset --hard HEAD", ct);
        var clean = await _runner.RunCaptureAsync(path, "git clean -fd", ct);
        var output = $"{reset.StdOut}{reset.StdErr}\n{clean.StdOut}{clean.StdErr}".Trim();
        return new GitPullResult { Success = reset.ExitCode == 0 && clean.ExitCode == 0, Output = output };
    }

    public async Task<GitPullResult> StashAsync(string path, string? message, CancellationToken ct = default)
    {
        var command = string.IsNullOrWhiteSpace(message)
            ? "git stash push -u"
            : $"git stash push -u -m \"{message}\"";
        return BuildResult(await _runner.RunCaptureAsync(path, command, ct));
    }

    public async Task<List<StashInfo>> GetStashListAsync(string path, CancellationToken ct = default)
    {
        var format = $"%gd{FieldSep}%aI{FieldSep}%s{RecordSep}";
        var result = await _runner.RunCaptureAsync(path, $"git stash list --pretty=format:{format}", ct);

        var stashes = new List<StashInfo>();
        if (string.IsNullOrWhiteSpace(result.StdOut)) return stashes;

        var records = result.StdOut.Split(RecordSep, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var record in records)
        {
            var fields = record.Split(FieldSep);
            if (fields.Length < 3) continue;

            stashes.Add(new StashInfo
            {
                Reference = fields[0],
                Date = DateTimeOffset.TryParse(fields[1], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                    ? date
                    : DateTimeOffset.MinValue,
                Message = fields[2],
            });
        }

        return stashes;
    }

    public async Task<GitPullResult> StashApplyAsync(string path, string reference, CancellationToken ct = default) =>
        BuildResult(await _runner.RunCaptureAsync(path, $"git stash apply {reference}", ct));

    public async Task<GitPullResult> StashDropAsync(string path, string reference, CancellationToken ct = default) =>
        BuildResult(await _runner.RunCaptureAsync(path, $"git stash drop {reference}", ct));

    public async Task<GitPullResult> ResolveConflictAsync(string path, string filePath, ConflictResolution resolution, CancellationToken ct = default)
    {
        var flag = resolution == ConflictResolution.Ours ? "--ours" : "--theirs";
        var checkoutResult = await _runner.RunCaptureAsync(path, $"git checkout {flag} -- \"{filePath}\"", ct);
        if (checkoutResult.ExitCode != 0) return BuildResult(checkoutResult);

        return BuildResult(await _runner.RunCaptureAsync(path, $"git add -- \"{filePath}\"", ct));
    }

    public async Task<GitPullResult> MarkResolvedAsync(string path, string filePath, CancellationToken ct = default) =>
        BuildResult(await _runner.RunCaptureAsync(path, $"git add -- \"{filePath}\"", ct));

    public async Task<GitPullResult> AbortMergeAsync(string path, CancellationToken ct = default) =>
        BuildResult(await _runner.RunCaptureAsync(path, "git merge --abort", ct));

    public async Task<GitPullResult> CommitMergeAsync(string path, CancellationToken ct = default) =>
        BuildResult(await _runner.RunCaptureAsync(path, "git commit --no-edit", ct));

    public async Task<GitPullResult> CommitAllAsync(string path, string message, CancellationToken ct = default)
    {
        var add = await _runner.RunCaptureAsync(path, "git add -A", ct);
        if (add.ExitCode != 0) return BuildResult(add);

        // -F reads the message from a file, so quotes, & or newlines in it can't break the cmd.exe command line.
        var messageFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(messageFile, message, ct);
            return BuildResult(await _runner.RunCaptureAsync(path, $"git commit -F \"{messageFile}\"", ct));
        }
        finally
        {
            File.Delete(messageFile);
        }
    }
}
