using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace RepoNLauncher.Services.VirtualBle;

/// <summary>
/// Android Studio's emulators. Their Bluetooth is a simulated radio in netsimd, which starts with the first of them and
/// takes other radios on a port of this PC. Each virtual device is one: it advertises there, and an emulator scans and
/// connects through Android's own Bluetooth, as it would to a real device.
/// </summary>
public sealed class AndroidEmulatorRoute(VirtualBleDevice device) : BleRoute(device, "Android Studio emulator")
{
    // netsimd's own default for its HCI port.
    private const int Port = 6402;
    private const string Waiting = "Waiting for an emulator to start";
    private const ushort AttChannel = 4, SignalingChannel = 5, SecurityChannel = 6;

    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(2);

    private volatile Link? _link;

    public override async Task RunAsync(CancellationToken ct)
    {
        var lastProblem = "";
        while (true)
        {
            State = Waiting;
            using var client = new TcpClient { NoDelay = true };
            try
            {
                await client.ConnectAsync(IPAddress.Loopback, Port, ct);
                await using var radio = new Radio(this, client.GetStream());
                await radio.RunAsync(ct);
            }
            catch (Exception e) when (e is SocketException or IOException)
            {
                // Nothing there yet, or the last emulator closed and netsimd with it.
            }
            catch (InvalidDataException e) when (e.Message != lastProblem)
            {
                lastProblem = e.Message;
                Device.Log(BleLogKind.Error, Name, null, [], e.Message);
            }
            catch (InvalidDataException)
            {
            }
            finally
            {
                if (_link != null)
                {
                    _link = null;
                    if (!ct.IsCancellationRequested) Disconnected("The emulator has closed");
                }
            }
            await Task.Delay(RetryAfter, ct);
        }
    }

    protected override void SendNotification(GattCharacteristic characteristic, byte[] value)
    {
        if (_link is { } link) link.Radio.Send(link.Handle, AttChannel, link.Server.Notification(characteristic, value));
    }

    /// <summary>A connection from an emulator.</summary>
    private sealed record Link(Radio Radio, ushort Handle, GattServer Server);

    /// <summary>
    /// The simulated radio, spoken to in HCI as a computer speaks to its Bluetooth chip: commands and events, and the
    /// connection's data, in packets that start with their kind.
    /// </summary>
    private sealed class Radio(AndroidEmulatorRoute route, NetworkStream stream) : IAsyncDisposable
    {
        private const byte CommandPacket = 1, DataPacket = 2, EventPacket = 4;

        private const ushort SetEventMask = 0x0C01, Reset = 0x0C03, ReadBufferSize = 0x1005,
            LeSetEventMask = 0x2001, LeReadBufferSize = 0x2002, LeSetRandomAddress = 0x2005, LeSetAdvertisingParameters = 0x2006,
            LeSetAdvertisingData = 0x2008, LeSetScanResponse = 0x2009, LeSetAdvertising = 0x200A, LeRefuseLongTermKey = 0x201B;

        // Everything goes out through here, in order: data waits until the radio has room for it, which the reader hears.
        private readonly Channel<byte[]> _outgoing = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
        private readonly SemaphoreSlim _writing = new(1, 1);
        private readonly SemaphoreSlim _room = new(0);
        private int _inRadio;
        private int _dataSize = 27;

        // The packet being put together from its parts.
        private readonly List<byte> _incoming = new();

        public async Task RunAsync(CancellationToken ct)
        {
            await SetUpAsync(ct);
            route.State = "Ready: scan for it in the emulator";

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var sending = SendDataAsync(stop.Token);
            try
            {
                while (true)
                {
                    var (kind, packet) = await ReadAsync(ct);
                    if (kind == EventPacket) await OnEventAsync(packet, ct);
                    else if (kind == DataPacket) OnData(packet);
                }
            }
            finally
            {
                stop.Cancel();
                try { await sending; }
                catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException) { }
            }
        }

        public async ValueTask DisposeAsync() => await stream.DisposeAsync();

        private async Task SetUpAsync(CancellationToken ct)
        {
            // Something else could be listening on the port: it would never answer.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await AskAsync(Reset, [], limit.Token);
                await AskAsync(SetEventMask, [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x3F], limit.Token);
                await AskAsync(LeSetEventMask, [0x1F, 0, 0, 0, 0, 0, 0, 0], limit.Token);

                // How much data it takes at once. No size of its own for Low Energy means it's shared with the rest.
                var sizes = await AskAsync(LeReadBufferSize, [], limit.Token);
                var (size, count) = (sizes[0] | sizes[1] << 8, (int)sizes[2]);
                if (size == 0 || count == 0)
                {
                    sizes = await AskAsync(ReadBufferSize, [], limit.Token);
                    (size, count) = (sizes[0] | sizes[1] << 8, sizes[3] | sizes[4] << 8);
                }
                if (size == 0 || count == 0) throw new InvalidDataException("The emulator's Bluetooth simulator has no room for data.");
                _dataSize = size;
                _room.Release(count);

                var address = route.Device.Address.Split(':').Select(b => Convert.ToByte(b, 16)).Reverse().ToArray();
                await AskAsync(LeSetRandomAddress, address, limit.Token);
                // Every 100 ms, connectable, from its random address, on all three channels.
                await AskAsync(LeSetAdvertisingParameters, [0xA0, 0, 0xA0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 7, 0], limit.Token);
                await AskAsync(LeSetAdvertisingData, Padded(Advertisement()), limit.Token);
                byte[] name = Encoding.UTF8.GetBytes(route.Device.Name);
                await AskAsync(LeSetScanResponse, Padded([(byte)(name.Length + 1), 0x09, .. name]), limit.Token);
                await AskAsync(LeSetAdvertising, [1], limit.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new InvalidDataException($"What listens on port {Port} doesn't answer as the emulator's Bluetooth simulator does.");
            }
        }

        // That it's Low Energy only and can be found, and its services, as many as fit. The name goes in the scan response.
        private byte[] Advertisement()
        {
            var data = new List<byte> { 2, 0x01, 0x06 };
            var services = route.Device.Characteristics.Select(c => BleBytes.UuidBytes(c.Service)).DistinctBy(Convert.ToHexString).ToList();
            foreach (var (length, all, some) in new[] { (2, (byte)0x03, (byte)0x02), (16, (byte)0x07, (byte)0x06) })
            {
                var ofLength = services.Where(s => s.Length == length).ToList();
                var fit = ofLength.Take(Math.Max(0, 31 - data.Count - 2) / length).ToList();
                if (fit.Count == 0) continue;
                data.Add((byte)(fit.Count * length + 1));
                data.Add(fit.Count == ofLength.Count ? all : some);
                foreach (var service in fit) data.AddRange(service);
            }
            return data.ToArray();
        }

        // Its length, then always 31 bytes.
        private static byte[] Padded(byte[] data)
        {
            var padded = new byte[32];
            padded[0] = (byte)data.Length;
            data.CopyTo(padded, 1);
            return padded;
        }

        private async Task<(byte Kind, byte[] Packet)> ReadAsync(CancellationToken ct)
        {
            var kind = (await ReadExactlyAsync(1, ct))[0];
            var head = await ReadExactlyAsync(kind switch
            {
                EventPacket => 2,
                DataPacket => 4,
                _ => throw new InvalidDataException("The emulator's Bluetooth simulator sent something unexpected."),
            }, ct);
            var body = await ReadExactlyAsync(kind == EventPacket ? head[1] : head[2] | head[3] << 8, ct);
            return (kind, [.. head, .. body]);
        }

        private async Task<byte[]> ReadExactlyAsync(int count, CancellationToken ct)
        {
            var bytes = new byte[count];
            await stream.ReadExactlyAsync(bytes, ct);
            return bytes;
        }

        private async Task WriteAsync(byte[] packet, CancellationToken ct)
        {
            await _writing.WaitAsync(ct);
            try { await stream.WriteAsync(packet, ct); }
            finally { _writing.Release(); }
        }

        private Task TellAsync(ushort command, byte[] parameters, CancellationToken ct) =>
            WriteAsync([CommandPacket, (byte)command, (byte)(command >> 8), (byte)parameters.Length, .. parameters], ct);

        // Sends a command and waits for its answer; only while setting up, before anything else reads.
        private async Task<byte[]> AskAsync(ushort command, byte[] parameters, CancellationToken ct)
        {
            await TellAsync(command, parameters, ct);
            while (true)
            {
                var (kind, e) = await ReadAsync(ct);
                if (kind != EventPacket || e[0] != 0x0E || e.Length < 6 || (e[3] | e[4] << 8) != command) continue;
                if (e[5] != 0) throw new InvalidDataException($"The emulator's Bluetooth simulator refused command {command:X4} (error {e[5]:X2}).");
                return e[6..];
            }
        }

        private async Task OnEventAsync(byte[] e, CancellationToken ct)
        {
            switch (e[0])
            {
                case 0x3E when e[2] == 0x01 && e[3] == 0: // connected
                {
                    var handle = (ushort)((e[4] | e[5] << 8) & 0x0FFF);
                    var who = string.Join(':', e[8..14].Reverse().Select(b => b.ToString("X2")));
                    route._link = new Link(this, handle, new GattServer(route.Device,
                        c => route.Device.OnRead(route, c),
                        (c, value, withResponse) => route.Device.OnWritten(route, c, value, withResponse),
                        route.SetSubscribed, route.HasSubscribed));
                    _incoming.Clear();
                    route.State = ConnectedState;
                    route.Connected($"Connected from {who}");
                    break;
                }
                case 0x3E when e[2] == 0x05: // asks for the key of a pairing, which there never was
                    await TellAsync(LeRefuseLongTermKey, [e[3], e[4]], ct);
                    break;
                case 0x05 when route._link != null: // disconnected
                    route._link = null;
                    // What it still had to send is gone.
                    var gone = Interlocked.Exchange(ref _inRadio, 0);
                    if (gone > 0) _room.Release(gone);
                    route.Disconnected(e[5] == 0x13 ? "The app disconnected" : $"Disconnected (reason {e[5]:X2})");
                    route.State = "Ready: scan for it in the emulator";
                    // Advertising stops with a connection.
                    await TellAsync(LeSetAdvertising, [1], ct);
                    break;
                case 0x13: // data sent, so there's room for more
                    for (var i = 0; i < e[2]; i++)
                    {
                        var sent = Math.Min(e[5 + i * 4] | e[6 + i * 4] << 8, Volatile.Read(ref _inRadio));
                        if (sent <= 0) continue;
                        Interlocked.Add(ref _inRadio, -sent);
                        _room.Release(sent);
                    }
                    break;
            }
        }

        private void OnData(byte[] packet)
        {
            if (route._link is not { } link) return;
            var isContinued = (packet[1] >> 4 & 0x3) == 1;
            if (!isContinued) _incoming.Clear();
            _incoming.AddRange(packet[4..]);
            if (_incoming.Count < 4) return;
            var length = _incoming[0] | _incoming[1] << 8;
            if (_incoming.Count < length + 4) return;

            var channel = (ushort)(_incoming[2] | _incoming[3] << 8);
            var data = _incoming.GetRange(4, length).ToArray();
            _incoming.Clear();
            switch (channel)
            {
                case AttChannel:
                    if (link.Server.Handle(data) is { } response) Send(link.Handle, AttChannel, response);
                    break;
                case SecurityChannel when data.Length > 0 && data[0] == 0x01:
                    Send(link.Handle, SecurityChannel, [0x05, 0x05]); // pairing isn't supported
                    break;
                case SignalingChannel when data.Length >= 4 && data[0] is not (0x01 or 0x13 or 0x15):
                    Send(link.Handle, SignalingChannel, [0x01, data[1], 2, 0, 0, 0]); // not understood
                    break;
            }
        }

        /// <summary>Queues data for the app, in as many parts as the radio needs.</summary>
        public void Send(ushort handle, ushort channel, byte[] data)
        {
            byte[] whole = [(byte)data.Length, (byte)(data.Length >> 8), (byte)channel, (byte)(channel >> 8), .. data];
            for (var at = 0; at < whole.Length; at += _dataSize)
            {
                var part = whole[at..Math.Min(whole.Length, at + _dataSize)];
                var flags = at == 0 ? 0 : 0x10;
                _outgoing.Writer.TryWrite([DataPacket, (byte)handle, (byte)(handle >> 8 | flags), (byte)part.Length, (byte)(part.Length >> 8), .. part]);
            }
        }

        private async Task SendDataAsync(CancellationToken ct)
        {
            await foreach (var packet in _outgoing.Reader.ReadAllAsync(ct))
            {
                await _room.WaitAsync(ct);
                var handle = (packet[1] | packet[2] << 8) & 0x0FFF;
                if (route._link?.Handle != handle)
                {
                    _room.Release(); // for a connection that has ended
                    continue;
                }
                Interlocked.Increment(ref _inRadio);
                await WriteAsync(packet, ct);
            }
        }
    }
}
