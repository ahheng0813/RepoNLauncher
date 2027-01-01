using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using RepoNLauncher.Models;
using RepoNLauncher.Services;

namespace RepoNLauncher.ViewModels;

/// <summary>
/// One of a project's terminals, each a tab over the Run tab's console with its own output, input and Stop, so any number
/// run at once: an app on a device (a Flutter project has one per device it's run on), a command or file, or a shell to
/// type commands into.
/// </summary>
public sealed partial class RunSession(DeviceInfo? device, string title, bool isShell = false) : ObservableObject
{
    /// <summary>The device it runs on; null for a run that isn't on a device (dotnet run, a dev server).</summary>
    public DeviceInfo? Device { get; } = device;

    /// <summary>A command prompt in the project's folder, rather than a command that was run.</summary>
    public bool IsShell { get; } = isShell;

    /// <summary>Its tab's name: the device's, or the file or command it runs.</summary>
    public string Title { get; } = title;

    public string ToolTip => (Device != null ? $"{Device.Name} ({Device.Platform}), {Device.Id}" : IsShell ? Title : Command ?? Title)
                             + (IsRunning ? ": running" : ": stopped");

    public ObservableCollection<string> ConsoleOutput { get; } = new();

    /// <summary>Addresses the app printed that it serves on.</summary>
    public ObservableCollection<string> DetectedUrls { get; } = new();

    /// <summary>It has printed the address of its site, the first one that isn't hidden.</summary>
    internal bool HasSite { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolTip))]
    private bool _isRunning;

    // The debugger goes with the app.
    partial void OnIsRunningChanged(bool value)
    {
        if (!value) DebuggerUrl = null;
    }

    /// <summary>The running Flutter app's debugger (DevTools), while flutter is connected to the app on its device; else null.</summary>
    [ObservableProperty] private string? _debuggerUrl;

    /// <summary>Restart has stopped it and is waiting for it to end before running it again.</summary>
    [ObservableProperty] private bool _isRestarting;

    /// <summary>When it was last started, so the Phone screen's Console shows the latest run on a device.</summary>
    public DateTime StartedAt { get; internal set; }

    internal RunningProcessHandle? Process { get; set; }

    /// <summary>The command it last ran and the ports that frees first, so Restart runs the same again; null before it has run.</summary>
    internal string? Command { get; set; }
    internal List<int> Ports { get; set; } = [];

    /// <summary>
    /// Which of the project's browser tabs its site shows in: null for the project's own, else one named after this run,
    /// as another run's site was showing in the project's own when this one started serving.
    /// </summary>
    internal string? SiteTab { get; set; }

    // Counts its starts. A process stopped just before the tab was run again can still have output and its exit to come,
    // which belong to that run, not this one's console.
    internal int Generation { get; set; }

    /// <summary>Watches this run's output for the port it wanted being taken; each run asks about that once.</summary>
    internal PortInUseDetector PortInUse { get; private set; } = new();

    // The console's last line is the start of one still being written, such as a prompt waiting for an answer.
    private bool _lastLineIsPartial;

    /// <summary>A new run in the tab starts from an empty console.</summary>
    internal void Clear()
    {
        ConsoleOutput.Clear();
        DetectedUrls.Clear();
        HasSite = false;
        DebuggerUrl = null;
        PortInUse = new();
        _lastLineIsPartial = false;
    }

    /// <summary>A line of the dashboard's own, shown in its own color.</summary>
    internal void AddDashboardLine(string text)
    {
        ConsoleOutput.Add($"[dashboard] {text}");
        _lastLineIsPartial = false;
    }

    /// <summary>
    /// The shell is at its own prompt (C:\Repos\App>), not running a program. It then shows the command typed itself, after
    /// the prompt; a program reading an answer doesn't.
    /// </summary>
    internal bool IsAtShellPrompt => IsShell && _lastLineIsPartial && ShellPrompt.Match(ConsoleOutput[^1]) is { Success: true } prompt
                                     && prompt.Length == ConsoleOutput[^1].Length;

    /// <summary>A shell's line with the command typed: its own prompt, then the command.</summary>
    internal bool IsTypedCommand(string line) => IsShell && ShellPrompt.IsMatch(line);

    private static readonly Regex ShellPrompt = new(@"^(?:[A-Za-z]:\\|\\\\)[^<>|""*?]*>", RegexOptions.Compiled);

    // A partial line stays the console's last line, and the next output replaces it with more of the same line.
    internal void ShowOutput(string line, bool partial)
    {
        // cls writes a form feed.
        if (IsShell && line.LastIndexOf('\f') is >= 0 and var cleared)
        {
            ConsoleOutput.Clear();
            _lastLineIsPartial = false;
            line = line[(cleared + 1)..];
        }
        if (_lastLineIsPartial) ConsoleOutput[ConsoleOutput.Count - 1] = line;
        else ConsoleOutput.Add(line);
        _lastLineIsPartial = partial;
    }

    // What was sent to the app, shown as a terminal echoes it: after the prompt it answers, else on its own line.
    internal void Echo(string text)
    {
        if (_lastLineIsPartial) ConsoleOutput[ConsoleOutput.Count - 1] += text;
        else ConsoleOutput.Add(text);
        _lastLineIsPartial = false;
    }
}
