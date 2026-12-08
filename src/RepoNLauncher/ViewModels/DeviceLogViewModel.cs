using System.Collections.Concurrent;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RepoNLauncher.Models;
using RepoNLauncher.Services;

namespace RepoNLauncher.ViewModels;

/// <summary>The least important lines the phone's log shows: Android's own levels, from Verbose up.</summary>
public enum LogLevel
{
    Verbose,
    Debug,
    Info,
    Warning,
    Error,
}

/// <summary>
/// A device's own log (logcat) as it's written: every app's lines and Android's, whether or not the dashboard runs an
/// app there. Shown in the same console as a run's output, it keeps the latest lines, and shows the ones at a level
/// picked or above, and only those with some text when that's typed.
/// </summary>
public sealed partial class DeviceLogViewModel : ObservableObject
{
    // What the log starts with: enough of what came before to see a crash that just happened. Entries, not lines: a
    // stack trace is one entry.
    private const int RecentEntries = 2000;

    // The lines it keeps; the oldest go, some at a time, as new ones come.
    internal const int MaxLines = 20_000;
    private const int TrimChunk = 2_000;

    private readonly IDeviceToolsService _tools;
    private readonly List<LogLine> _lines = new();
    private readonly ConcurrentQueue<string> _incoming = new();
    // Lines come far faster than they can be shown one at a time; they go into the console together, a few times a second.
    private readonly DispatcherTimer _flush = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private CancellationTokenSource? _reading;

    public DeviceLogViewModel(IDeviceToolsService tools, AndroidDevice device)
    {
        _tools = tools;
        Device = device;
        _flush.Tick += (_, _) => Flush();
    }

    public AndroidDevice Device { get; }

    public string Title => $"{Device.Model} - Phone log";

    /// <summary>The lines shown: the ones kept that pass the level and the filter.</summary>
    public ConsoleLines ConsoleOutput { get; } = new();

    public IReadOnlyList<LogLevel> Levels { get; } = Enum.GetValues<LogLevel>();

    /// <summary>adb is reading the log.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText))]
    private bool _isRunning;

    [ObservableProperty] private LogLevel _level = LogLevel.Verbose;

    /// <summary>Only lines with this, ignoring case; every line while it's empty.</summary>
    [ObservableProperty] private string _filter = string.Empty;

    public string StateText => IsRunning ? "Live" : "Stopped";

    partial void OnLevelChanged(LogLevel value) => ShowAgain();

    partial void OnFilterChanged(string value) => ShowAgain();

    /// <summary>Starts reading the log, from its latest lines; a log already being read starts again.</summary>
    public void Start()
    {
        StopReading();
        var reading = _reading = new CancellationTokenSource();
        IsRunning = true;
        _flush.Start();
        _ = ReadAsync(reading);
    }

    /// <summary>Stops reading, for good: the window has closed.</summary>
    public void Close()
    {
        StopReading();
        _flush.Stop();
    }

    private void StopReading()
    {
        _reading?.Cancel();
        _reading = null;
        IsRunning = false;
    }

    private async Task ReadAsync(CancellationTokenSource reading)
    {
        string? stopped = null;
        var token = reading.Token;
        try
        {
            // A reading stopped for Restart can still have a line or two on the way, which would come twice.
            await Task.Run(() => _tools.StreamLogAsync(Device.Serial, RecentEntries, line =>
            {
                if (!token.IsCancellationRequested) _incoming.Enqueue(line);
            }, () =>
            {
                if (!token.IsCancellationRequested)
                    _incoming.Enqueue($"{DashboardPrefix}Waiting for {Device.Model} to be connected; the log carries on once it is.");
            }, token));
            stopped = $"The log stopped: {Device.Model} isn't connected any more, or adb ended it.";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception e) when (e is InvalidOperationException or TimeoutException)
        {
            stopped = $"The log stopped: {e.Message}.";
        }
        finally
        {
            reading.Dispose();
        }

        // Started again meanwhile: that reading's the one shown now.
        if (_reading != reading) return;
        _reading = null;
        Flush();
        IsRunning = false;
        AddDashboardLine($"{stopped} Press Restart to read it again.");
    }

    [RelayCommand]
    private void Restart()
    {
        // The lines it read so far come again: they're in the latest ones adb starts with.
        _lines.Clear();
        while (_incoming.TryDequeue(out _)) { }
        ConsoleOutput.Clear();
        Start();
    }

    /// <summary>Empties the window; the log carries on with the lines written from now.</summary>
    [RelayCommand]
    private void Clear()
    {
        _lines.Clear();
        while (_incoming.TryDequeue(out _)) { }
        ConsoleOutput.Clear();
    }

    private void Flush()
    {
        if (_incoming.IsEmpty) return;
        var batch = new List<LogLine>();
        while (_incoming.TryDequeue(out var text)) batch.Add(LogLine.Parse(text));
        Append(batch);
    }

    // The console shows the dashboard's own lines in a color of their own; a device's log lines never start like that.
    private const string DashboardPrefix = "[dashboard] ";

    private void AddDashboardLine(string text) => Append([LogLine.Parse(DashboardPrefix + text)]);

    private void Append(List<LogLine> batch)
    {
        // More than it keeps at once (the latest lines it starts with, on a phone that keeps a long log): just the newest.
        if (batch.Count > MaxLines) batch.RemoveRange(0, batch.Count - MaxLines);
        _lines.AddRange(batch);
        ConsoleOutput.AddRange(batch.Where(Shows).Select(line => line.Text).ToList());

        if (_lines.Count <= MaxLines + TrimChunk) return;
        var drop = _lines.Count - MaxLines;
        var shown = 0;
        for (var i = 0; i < drop; i++)
            if (Shows(_lines[i])) shown++;
        _lines.RemoveRange(0, drop);
        ConsoleOutput.RemoveFirst(shown);
    }

    // The level or the filter changed: the lines kept, shown again through it.
    private void ShowAgain()
    {
        ConsoleOutput.Clear();
        ConsoleOutput.AddRange(_lines.Where(Shows).Select(line => line.Text).ToList());
    }

    // The dashboard's own lines always show, and so do lines without a level (adb's, "--------- beginning of main").
    private bool Shows(LogLine line) =>
        line.IsDashboard
        || ((line.Level is not { } level || level >= Level)
            && (Filter.Length == 0 || line.Text.Contains(Filter, StringComparison.OrdinalIgnoreCase)));

    private readonly record struct LogLine(string Text, LogLevel? Level, bool IsDashboard)
    {
        /// <summary>A threadtime line, "12-08 10:15:30.123  1234  5678 W Tag: message", or one of the dashboard's own.</summary>
        public static LogLine Parse(string text) =>
            text.StartsWith(DashboardPrefix, StringComparison.Ordinal)
                ? new(text, null, IsDashboard: true)
                : new(text, LogLevelOf(text), IsDashboard: false);
    }

    /// <summary>The level of a threadtime log line ("12-08 10:15:30.123  1234  5678 W Tag: message"); null for other lines.</summary>
    public static LogLevel? LogLevelOf(string text)
    {
        // Date, time, process, thread: four words, then the level's letter on its own.
        var at = 0;
        for (var word = 0; word < 4; word++)
        {
            while (at < text.Length && text[at] == ' ') at++;
            if (at == text.Length) return null;
            while (at < text.Length && text[at] != ' ') at++;
        }
        while (at < text.Length && text[at] == ' ') at++;
        if (at + 1 >= text.Length || text[at + 1] != ' ') return null;
        return text[at] switch
        {
            'V' => LogLevel.Verbose,
            'D' => LogLevel.Debug,
            'I' => LogLevel.Info,
            'W' => LogLevel.Warning,
            // Fatal, and Assert (what wtf() writes) count as errors.
            'E' or 'F' or 'A' => LogLevel.Error,
            _ => null,
        };
    }
}
