using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RepoNLauncher.Models;
using RepoNLauncher.Services;
using RepoNLauncher.Services.VirtualBle;

namespace RepoNLauncher.ViewModels;

/// <summary>A characteristic in the virtual device's set-up.</summary>
public partial class BleCharacteristicRow : ObservableObject
{
    [ObservableProperty] private string _service = string.Empty;
    [ObservableProperty] private string _uuid = string.Empty;
    [ObservableProperty] private bool _canRead;
    [ObservableProperty] private bool _canWrite;
    [ObservableProperty] private bool _canWriteWithoutResponse;
    [ObservableProperty] private bool _canNotify;
    [ObservableProperty] private string _value = string.Empty;
}

/// <summary>An automatic reply in the virtual device's set-up.</summary>
public partial class BleReplyRow : ObservableObject
{
    [ObservableProperty] private string _when = string.Empty;
    [ObservableProperty] private string _characteristic = string.Empty;
    [ObservableProperty] private string _reply = string.Empty;
}

/// <summary>How a way of connecting to the virtual device is doing.</summary>
public partial class BleRouteRow(string name) : ObservableObject
{
    public string Name { get; } = name;
    [ObservableProperty] private string _state = string.Empty;
}

/// <summary>A line of the virtual device's log.</summary>
public sealed class BleLogRow(BleLogEntry entry)
{
    public BleLogEntry Entry { get; } = entry;
    public string Time { get; } = entry.Time.ToString("HH:mm:ss.fff");
    public BleLogKind Kind => Entry.Kind;
    public string What { get; } = entry.Kind switch
    {
        BleLogKind.Written => "→ Write",
        BleLogKind.Notified => "← Notify",
        BleLogKind.Read => "← Read",
        BleLogKind.Subscribed => "Subscribe",
        BleLogKind.Connected => "Connect",
        BleLogKind.Disconnected => "Disconnect",
        BleLogKind.Error => "Problem",
        _ => "Info",
    };
    public string Route => Entry.Route;
    public string Characteristic => Entry.Characteristic;
    public string Bytes { get; } = BleBytes.Hex(entry.Bytes);
    public string Meaning => Entry.Meaning;

    public override string ToString() => string.Join('\t', Time, What, Route, Characteristic, Bytes, Meaning);
}

/// <summary>
/// One of the virtual Bluetooth devices: what it is, who can connect to it, and everything apps send it and get from it.
/// It runs until it's stopped, removed or the window closes, whatever the others do.
/// </summary>
public sealed partial class VirtualBleDeviceViewModel : ObservableObject
{
    // The lines it keeps; the oldest go, some at a time, as new ones come.
    private const int MaxRows = 5_000;
    private const int TrimChunk = 500;

    private readonly IEmulatorService _emulators;
    private readonly VirtualBleViewModel _owner;
    private readonly string _id;
    private readonly List<BleLogRow> _all = new();
    private readonly ConcurrentQueue<BleLogEntry> _incoming = new();
    // The device logs on any thread; its lines come here together, a few times a second.
    private readonly DispatcherTimer _flush = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private VirtualBleDevice? _device;

    public VirtualBleDeviceViewModel(VirtualBleViewModel owner, IEmulatorService emulators, VirtualBleProfile profile)
    {
        _owner = owner;
        _emulators = emulators;
        _id = profile.Id;
        ForAndroidStudioEmulators = profile.ForAndroidStudioEmulators;
        ForOtherEmulators = profile.ForOtherEmulators;
        ForPhones = profile.ForPhones;
        Nickname = profile.Nickname;
        Show(profile);
        Sample = Samples.FirstOrDefault(s => s.Name == profile.Sample);
        _flush.Tick += (_, _) => Flush();
    }

    /// <summary>What apps see. Its address comes from it, so with another name they have to find it anew.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName), nameof(FullName))]
    private string _name = string.Empty;

    /// <summary>Only for this window, so it can change at any time, even while an app is connected.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName), nameof(FullName), nameof(HasNickname))]
    private string _nickname = string.Empty;

    public bool HasNickname => !string.IsNullOrWhiteSpace(Nickname);

    /// <summary>What the window calls it: its nickname, or its name without one.</summary>
    public string DisplayName => HasNickname ? Nickname.Trim() : Name;

    /// <summary>Both, for where one of them may be cut short.</summary>
    public string FullName => HasNickname ? $"{DisplayName} ({Name})" : Name;

    /// <summary>The ready-made devices of this build; a published one has none.</summary>
    public IReadOnlyList<BleSample> Samples { get; } = BleSample.CreateAll();
    public bool HasSamples => Samples.Count > 0;

    /// <summary>The one it was set up as.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSample), nameof(SampleLabel))]
    private BleSample? _sample;

    /// <summary>Off is for how an app copes with a device that doesn't answer.</summary>
    [ObservableProperty] private bool _sampleAnswers = true;

    public bool HasSample => Sample != null;
    public string SampleLabel => $"Answer as the {Sample?.Name}";

    [ObservableProperty] private bool _forAndroidStudioEmulators;
    [ObservableProperty] private bool _forOtherEmulators;
    [ObservableProperty] private bool _forPhones;

    public ObservableCollection<BleCharacteristicRow> Characteristics { get; } = new();
    public ObservableCollection<BleReplyRow> Replies { get; } = new();
    public ObservableCollection<BleRouteRow> Routes { get; } = new();
    public ObservableCollection<BleLogRow> Log { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStopped), nameof(Summary))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand), nameof(SendCommand))]
    private bool _isRunning;

    public bool IsStopped => !IsRunning;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand))]
    private bool _isStopping;

    /// <summary>What's wrong with the set-up, or what was just done.</summary>
    [ObservableProperty] private string _status = string.Empty;

    /// <summary>It was started, but its set-up isn't right yet.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Summary))]
    private bool _hasProblem;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Summary))]
    private bool _isConnected;

    /// <summary>The one the window shows.</summary>
    [ObservableProperty] private bool _isSelected;

    /// <summary>How it's doing, for the list of devices.</summary>
    public string Summary => IsRunning ? IsConnected ? "Connected" : "Running" : HasProblem ? "Can't start: see its set-up" : "Stopped";

    [ObservableProperty] private string _address = string.Empty;

    /// <summary>What a ready-made device sends every second.</summary>
    [ObservableProperty] private bool _showHeartbeats;

    // What Send sends
    public ObservableCollection<GattCharacteristic> Notifying { get; } = new();
    [ObservableProperty] private GattCharacteristic? _sendOn;
    [ObservableProperty] private string _sendBytes = string.Empty;

    partial void OnShowHeartbeatsChanged(bool value)
    {
        Log.Clear();
        foreach (var row in _all.Where(IsShown)) Log.Add(row);
    }

    private bool IsShown(BleLogRow row) => ShowHeartbeats || !row.Entry.IsHeartbeat;

    // The device only: its nickname and who can connect stay as they are.
    private void Show(VirtualBleProfile profile)
    {
        Name = profile.Name;
        Characteristics.Clear();
        foreach (var c in profile.Characteristics)
            Characteristics.Add(new BleCharacteristicRow
            {
                Service = c.Service,
                Uuid = c.Uuid,
                CanRead = c.CanRead,
                CanWrite = c.CanWrite,
                CanWriteWithoutResponse = c.CanWriteWithoutResponse,
                CanNotify = c.CanNotify,
                Value = c.Value,
            });
        Replies.Clear();
        foreach (var r in profile.Replies)
            Replies.Add(new BleReplyRow { When = r.When, Characteristic = r.Characteristic, Reply = r.Reply });
        Status = string.Empty;
    }

    public VirtualBleProfile Profile() => new()
    {
        Id = _id,
        Name = Name,
        Nickname = Nickname,
        Sample = SampleAnswers ? Sample?.Name : null,
        ForAndroidStudioEmulators = ForAndroidStudioEmulators,
        ForOtherEmulators = ForOtherEmulators,
        ForPhones = ForPhones,
        Characteristics = Characteristics.Select(c => new VirtualBleCharacteristic
        {
            Service = c.Service,
            Uuid = c.Uuid,
            CanRead = c.CanRead,
            CanWrite = c.CanWrite,
            CanWriteWithoutResponse = c.CanWriteWithoutResponse,
            CanNotify = c.CanNotify,
            Value = c.Value,
        }).ToList(),
        Replies = Replies.Select(r => new VirtualBleReply { When = r.When, Characteristic = r.Characteristic, Reply = r.Reply }).ToList(),
    };

    [RelayCommand]
    private void UseSample(BleSample sample)
    {
        var profile = sample.Profile();
        profile.Name = _owner.FreeName(profile.Name, this);
        Show(profile);
        Sample = sample;
        SampleAnswers = true;
    }

    [RelayCommand]
    private void StartOver()
    {
        Show(new VirtualBleProfile { Name = _owner.FreeName(new VirtualBleProfile().Name, this) });
        Sample = null;
    }

    [RelayCommand]
    private void AddCharacteristic() => Characteristics.Add(new BleCharacteristicRow
    {
        Service = Characteristics.LastOrDefault()?.Service ?? string.Empty,
        CanRead = true,
    });

    [RelayCommand]
    private void RemoveCharacteristic(BleCharacteristicRow row) => Characteristics.Remove(row);

    [RelayCommand]
    private void AddReply() => Replies.Add(new BleReplyRow
    {
        Characteristic = Characteristics.FirstOrDefault(c => c.CanNotify)?.Uuid ?? string.Empty,
    });

    [RelayCommand]
    private void RemoveReply(BleReplyRow row) => Replies.Remove(row);

    private bool CanStart => !IsRunning && !IsStopping;

    [RelayCommand(CanExecute = nameof(CanStart))]
    public void Start()
    {
        VirtualBleDevice device;
        try
        {
            if (!ForAndroidStudioEmulators && !ForOtherEmulators && !ForPhones)
                throw new InvalidOperationException("Tick who can connect to it.");
            // Phones would see two as one device, this PC, with the services of both.
            if (ForPhones && _owner.Devices.FirstOrDefault(d => d != this && d.IsRunning && d.ForPhones) is { } other)
                throw new InvalidOperationException($"Phones can only see one device at a time, since it's this PC to them, and that's “{other.DisplayName}” now. Stop it, or untick Phones here.");
            device = new VirtualBleDevice(Profile());
        }
        catch (InvalidOperationException e)
        {
            Status = e.Message;
            HasProblem = true;
            return;
        }
        HasProblem = false;
        _owner.Save();

        if (ForAndroidStudioEmulators) device.Routes.Add(new AndroidEmulatorRoute(device));
        if (ForOtherEmulators) device.Routes.Add(new OtherEmulatorRoute(device, _emulators));
        if (ForPhones) device.Routes.Add(new PhoneRoute(device));

        Routes.Clear();
        foreach (var route in device.Routes) Routes.Add(new BleRouteRow(route.Name) { State = route.State });
        Notifying.Clear();
        foreach (var c in device.Characteristics.Where(c => c.CanNotify)) Notifying.Add(c);
        SendOn = Notifying.FirstOrDefault();

        device.Logged += _incoming.Enqueue;
        _device = device;
        Address = device.Address;
        Status = string.Empty;
        IsRunning = true;
        _flush.Start();
        device.Start();
    }

    private bool CanStop => IsRunning && !IsStopping;

    [RelayCommand(CanExecute = nameof(CanStop))]
    public async Task StopAsync()
    {
        if (_device is not { } device) return;
        IsStopping = true;
        try
        {
            await device.StopAsync();
        }
        finally
        {
            _flush.Stop();
            Flush();
            _device = null;
            Routes.Clear();
            Notifying.Clear();
            Address = string.Empty;
            IsConnected = false;
            IsRunning = false;
            IsStopping = false;
        }
    }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    private void Send()
    {
        if (_device is not { } device || SendOn is not { } characteristic) return;
        if (BleBytes.ParseHex(SendBytes) is not { Length: > 0 } bytes)
        {
            Status = "Type the bytes to send in hex, such as A5 A5 03.";
            return;
        }
        Status = string.Empty;
        device.Notify(characteristic, bytes);
    }

    [RelayCommand]
    private void ClearLog()
    {
        _all.Clear();
        Log.Clear();
    }

    [RelayCommand]
    private void CopyLog() => Copy(string.Join(Environment.NewLine, Log), $"Copied {Log.Count} lines.");

    /// <summary>The Dart file that lets an app in LDPlayer and the like connect.</summary>
    [RelayCommand]
    private void CopyAddOn()
    {
        using var stream = typeof(VirtualBleDeviceViewModel).Assembly.GetManifestResourceStream("virtual_ble.dart")!;
        using var reader = new StreamReader(stream);
        Copy(reader.ReadToEnd(),
            "Copied. Paste it into a new file in the app, such as lib/dev/virtual_ble.dart, and call VirtualBle.install(); in main(), right after WidgetsFlutterBinding.ensureInitialized();");
    }

    public void Copy(string text, string done)
    {
        if (text.Length == 0) return;
        try
        {
            System.Windows.Clipboard.SetDataObject(text, true);
            Status = done;
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            Status = "The clipboard is in use by another program. Try again.";
        }
    }

    private void Flush()
    {
        if (_device is { } device)
        {
            for (var i = 0; i < Routes.Count; i++) Routes[i].State = device.Routes[i].State;
            IsConnected = Routes.Any(r => r.State == BleRoute.ConnectedState);
        }

        while (_incoming.TryDequeue(out var entry))
        {
            var row = new BleLogRow(entry);
            _all.Add(row);
            if (IsShown(row)) Log.Add(row);
        }
        if (_all.Count <= MaxRows) return;
        var gone = _all.Take(TrimChunk).ToHashSet();
        _all.RemoveRange(0, TrimChunk);
        while (Log.Count > 0 && gone.Contains(Log[0])) Log.RemoveAt(0);
    }
}
