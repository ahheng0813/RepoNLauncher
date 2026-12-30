using System.Security.Cryptography;
using System.Text;
using RepoNLauncher.Models;

namespace RepoNLauncher.Services.VirtualBle;

/// <summary>A characteristic of the virtual device while it runs. Every way of connecting shares its value.</summary>
public sealed class GattCharacteristic(Guid service, Guid uuid, bool canRead, bool canWrite, bool canWriteWithoutResponse, bool canNotify)
{
    public Guid Service { get; } = service;
    public Guid Uuid { get; } = uuid;
    public bool CanRead { get; } = canRead;
    public bool CanWrite { get; } = canWrite;
    public bool CanWriteWithoutResponse { get; } = canWriteWithoutResponse;
    public bool CanNotify { get; } = canNotify;

    /// <summary>What a read gets: what was last written or notified, or what it was set up with.</summary>
    public volatile byte[] Value = [];

    public string ShortName => BleBytes.ShortUuid(Uuid);

    public override string ToString() => ShortName;
}

public enum BleLogKind
{
    Info,
    Error,
    Connected,
    Disconnected,
    Subscribed,
    Written,
    Read,
    Notified,
}

/// <summary>Something that happened on the virtual device; <paramref name="Route"/> is who it was with.</summary>
public sealed record BleLogEntry(DateTime Time, BleLogKind Kind, string Route, string Characteristic, byte[] Bytes, string Meaning, bool IsHeartbeat = false);

/// <summary>One way of connecting to the virtual device: a kind of emulator, or phones over the air.</summary>
public abstract class BleRoute(VirtualBleDevice device, string name)
{
    public const string ConnectedState = "Connected";

    private readonly HashSet<GattCharacteristic> _subscribed = new();
    private volatile string _state = "Starting…";

    protected VirtualBleDevice Device { get; } = device;
    public string Name { get; } = name;

    /// <summary>How it's doing, for the window.</summary>
    public string State
    {
        get => _state;
        protected set => _state = value;
    }

    /// <summary>Lets apps connect this way until it's cancelled.</summary>
    public abstract Task RunAsync(CancellationToken ct);

    /// <summary>Sends a notification to the app connected this way, which is subscribed to it.</summary>
    protected abstract void SendNotification(GattCharacteristic characteristic, byte[] value);

    public bool HasSubscribed(GattCharacteristic characteristic)
    {
        lock (_subscribed) return _subscribed.Contains(characteristic);
    }

    public bool Notify(GattCharacteristic characteristic, byte[] value)
    {
        if (!HasSubscribed(characteristic)) return false;
        SendNotification(characteristic, value);
        return true;
    }

    protected void SetSubscribed(GattCharacteristic characteristic, bool subscribed)
    {
        bool changed;
        lock (_subscribed) changed = subscribed ? _subscribed.Add(characteristic) : _subscribed.Remove(characteristic);
        if (changed)
            Device.Log(BleLogKind.Subscribed, Name, characteristic, [], subscribed ? "Notifications on" : "Notifications off");
    }

    protected void ClearSubscribed()
    {
        lock (_subscribed) _subscribed.Clear();
    }

    protected void Connected(string who) => Device.Log(BleLogKind.Connected, Name, null, [], who);

    protected void Disconnected(string why)
    {
        ClearSubscribed();
        Device.Log(BleLogKind.Disconnected, Name, null, [], why);
    }
}

/// <summary>
/// A Bluetooth Low Energy device that isn't there: apps scan for it, connect and write to it as they would to a real one,
/// and everything they send is logged. Emulators and phones each reach it their own way (<see cref="BleRoute"/>).
/// </summary>
public sealed class VirtualBleDevice
{
    private readonly BleSample? _sample;
    private readonly GattCharacteristic? _sampleAnswers;
    private readonly List<(byte?[] When, GattCharacteristic On, byte[] Reply)> _replies = new();
    private readonly CancellationTokenSource _stop = new();
    private Task _running = Task.CompletedTask;

    /// <summary>Throws an <see cref="InvalidOperationException"/> that says what's wrong with the set-up.</summary>
    public VirtualBleDevice(VirtualBleProfile profile)
    {
        Name = profile.Name.Trim();
        if (Name.Length == 0) throw new InvalidOperationException("Give the device a name.");
        // What fits beside nothing else in the scan response.
        if (Encoding.UTF8.GetByteCount(Name) > 29) throw new InvalidOperationException("The name is too long: Bluetooth has room for 29 characters.");

        foreach (var c in profile.Characteristics)
        {
            if (!BleBytes.TryParseUuid(c.Service, out var service))
                throw new InvalidOperationException($"“{c.Service}” isn't a service UUID. Use 4 hex digits, such as 180F, or a whole UUID.");
            if (!BleBytes.TryParseUuid(c.Uuid, out var uuid))
                throw new InvalidOperationException($"“{c.Uuid}” isn't a characteristic UUID. Use 4 hex digits, such as 2A19, or a whole UUID.");
            if (Characteristics.Any(other => other.Service == service && other.Uuid == uuid))
                throw new InvalidOperationException($"{BleBytes.ShortUuid(uuid)} is there twice.");
            if (!c.CanRead && !c.CanWrite && !c.CanWriteWithoutResponse && !c.CanNotify)
                throw new InvalidOperationException($"Tick what an app can do with {BleBytes.ShortUuid(uuid)}.");
            Characteristics.Add(new GattCharacteristic(service, uuid, c.CanRead, c.CanWrite, c.CanWriteWithoutResponse, c.CanNotify)
            {
                Value = BleBytes.ParseHex(c.Value) ?? throw new InvalidOperationException($"The value of {BleBytes.ShortUuid(uuid)} isn't hex."),
            });
        }
        if (Characteristics.Count == 0) throw new InvalidOperationException("Add at least one characteristic.");

        foreach (var reply in profile.Replies)
        {
            if (BleBytes.ParsePattern(reply.When) is not { Length: > 0 } when)
                throw new InvalidOperationException($"“{reply.When}” in the automatic replies isn't hex. Use ?? for any byte.");
            if (BleBytes.ParseHex(reply.Reply) is not { Length: > 0 } bytes)
                throw new InvalidOperationException($"The automatic reply “{reply.Reply}” isn't hex.");
            var on = BleBytes.TryParseUuid(reply.Characteristic, out var uuid)
                ? Characteristics.FirstOrDefault(c => c.Uuid == uuid && c.CanNotify)
                : null;
            _replies.Add((when, on ?? throw new InvalidOperationException(
                $"The automatic reply on “{reply.Characteristic}” needs a characteristic that notifies."), bytes));
        }

        _sample = BleSample.CreateAll().FirstOrDefault(s => s.Name == profile.Sample);
        if (_sample != null)
        {
            var on = BleBytes.ShortUuid(_sample.AnswersOn);
            _sampleAnswers = Characteristics.FirstOrDefault(c => c.Uuid == _sample.AnswersOn && c.CanNotify)
                ?? throw new InvalidOperationException($"The {_sample.Name} answers on {on}, so it needs {on} with Notify ticked.");
        }

        Address = AddressFor(profile.Id, Name, Characteristics);
    }

    public string Name { get; }
    public List<GattCharacteristic> Characteristics { get; } = new();

    /// <summary>
    /// The address apps know it by. They remember a device's services by its address, so another name or other
    /// characteristics give another one, and so does another device set up the same. C0:DE:B1 marks it as ours for the Flutter add-on.
    /// </summary>
    public string Address { get; }

    public List<BleRoute> Routes { get; } = new();

    /// <summary>Raised on any thread.</summary>
    public event Action<BleLogEntry>? Logged;

    private static string AddressFor(string id, string name, IEnumerable<GattCharacteristic> characteristics)
    {
        var layout = string.Join('|', characteristics.Select(c =>
            $"{c.Service}{c.Uuid}{c.CanRead}{c.CanWrite}{c.CanWriteWithoutResponse}{c.CanNotify}"));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{id}|{name}|{layout}"));
        return $"C0:DE:B1:{hash[0]:X2}:{hash[1]:X2}:{hash[2]:X2}";
    }

    public void Start()
    {
        var tasks = Routes.Select(route => Task.Run(() => RunRouteAsync(route))).ToList();
        if (_sample != null) tasks.Add(Task.Run(SendHeartbeatsAsync));
        _running = Task.WhenAll(tasks);
    }

    public async Task StopAsync()
    {
        _stop.Cancel();
        await _running;
    }

    private async Task RunRouteAsync(BleRoute route)
    {
        try
        {
            await route.RunAsync(_stop.Token);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            Log(BleLogKind.Error, route.Name, null, [], e.Message);
        }
    }

    private async Task SendHeartbeatsAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token))
                if (_sample!.Heartbeat() is { } heartbeat) Notify(_sampleAnswers!, heartbeat, logUnheard: false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Notifies every app that's subscribed; false when none is.</summary>
    public bool Notify(GattCharacteristic characteristic, byte[] value, bool logUnheard = true)
    {
        characteristic.Value = value;
        var heard = false;
        foreach (var route in Routes)
        {
            if (!route.Notify(characteristic, value)) continue;
            heard = true;
            Log(BleLogKind.Notified, route.Name, characteristic, value, Describe(value), _sample?.IsHeartbeat(value) == true);
        }
        if (!heard && logUnheard)
            Log(BleLogKind.Error, "", characteristic, value, "Not sent: no app has turned on its notifications");
        return heard;
    }

    /// <summary>An app wrote this.</summary>
    internal void OnWritten(BleRoute route, GattCharacteristic characteristic, byte[] value, bool withResponse)
    {
        characteristic.Value = value;
        var meaning = Describe(value);
        var how = withResponse ? "" : "without response";
        Log(BleLogKind.Written, route.Name, characteristic, value, meaning.Length > 0 && how.Length > 0 ? $"{meaning}  ({how})" : meaning + how);

        foreach (var (when, on, reply) in _replies)
        {
            if (value.Length < when.Length || when.Where((b, i) => b != null && b != value[i]).Any()) continue;
            Notify(on, reply);
            return;
        }
        if (_sample?.Answer(value) is { } answer) Notify(_sampleAnswers!, answer);
    }

    internal byte[] OnRead(BleRoute route, GattCharacteristic characteristic)
    {
        var value = characteristic.Value;
        Log(BleLogKind.Read, route.Name, characteristic, value, Describe(value));
        return value;
    }

    private string Describe(byte[] value) => _sample != null && value.Length > 0 ? _sample.Describe(value) : "";

    internal void Log(BleLogKind kind, string route, GattCharacteristic? characteristic, byte[] bytes, string meaning, bool isHeartbeat = false) =>
        Logged?.Invoke(new BleLogEntry(DateTime.Now, kind, route, characteristic?.ShortName ?? "", bytes, meaning, isHeartbeat));
}
