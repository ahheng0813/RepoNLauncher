using System.Buffers.Binary;
using System.Text;

namespace RepoNLauncher.Services.VirtualBle;

/// <summary>
/// The device's side of ATT, the protocol apps find, read and write characteristics with: takes a request and gives the
/// response. One per connection.
/// </summary>
internal sealed class GattServer
{
    private const int MaxMtu = 517;
    private const int MaxValue = 512;

    private const byte InvalidHandle = 0x01, ReadNotPermitted = 0x02, WriteNotPermitted = 0x03, InvalidPdu = 0x04,
        NotSupported = 0x06, InvalidOffset = 0x07, NotFound = 0x0A, InvalidLength = 0x0D, UnsupportedGroup = 0x10;

    private static readonly Guid PrimaryService = BleBytes.Uuid(0x2800), CharacteristicDeclaration = BleBytes.Uuid(0x2803),
        ClientConfiguration = BleBytes.Uuid(0x2902);

    private sealed class Attribute
    {
        public required ushort Handle { get; init; }
        public required Guid Type { get; init; }
        public byte[] Value { get; init; } = [];
        /// <summary>Set on the attribute with a characteristic's value, and on the one that turns its notifications on.</summary>
        public GattCharacteristic? Characteristic { get; init; }
        public bool IsConfiguration => Characteristic != null && Type == ClientConfiguration;
        /// <summary>The last handle of the service this declares.</summary>
        public ushort End { get; set; }
    }

    private readonly List<Attribute> _attributes = new();
    private readonly List<(ushort Handle, int Offset, byte[] Value)> _prepared = new();
    private readonly Func<GattCharacteristic, byte[]> _read;
    private readonly Action<GattCharacteristic, byte[], bool> _written;
    private readonly Action<GattCharacteristic, bool> _subscribed;
    private readonly Func<GattCharacteristic, bool> _isSubscribed;

    public GattServer(VirtualBleDevice device, Func<GattCharacteristic, byte[]> read, Action<GattCharacteristic, byte[], bool> written,
        Action<GattCharacteristic, bool> subscribed, Func<GattCharacteristic, bool> isSubscribed)
    {
        (_read, _written, _subscribed, _isSubscribed) = (read, written, subscribed, isSubscribed);

        // Generic Access, which every device has: its name, and that it looks like nothing in particular.
        var access = Add(PrimaryService, BleBytes.UuidBytes(BleBytes.Uuid(0x1800)));
        AddCharacteristic(BleBytes.Uuid(0x2A00), 0x02, Encoding.UTF8.GetBytes(device.Name), null);
        AddCharacteristic(BleBytes.Uuid(0x2A01), 0x02, [0, 0], null);
        access.End = _attributes[^1].Handle;

        foreach (var service in device.Characteristics.GroupBy(c => c.Service))
        {
            var declaration = Add(PrimaryService, BleBytes.UuidBytes(service.Key));
            foreach (var c in service)
            {
                var properties = (c.CanRead ? 0x02 : 0) | (c.CanWriteWithoutResponse ? 0x04 : 0) | (c.CanWrite ? 0x08 : 0) | (c.CanNotify ? 0x10 : 0);
                AddCharacteristic(c.Uuid, (byte)properties, [], c);
                if (c.CanNotify) Add(ClientConfiguration, [], c);
            }
            declaration.End = _attributes[^1].Handle;
        }
    }

    public int Mtu { get; private set; } = 23;

    private Attribute Add(Guid type, byte[] value, GattCharacteristic? characteristic = null)
    {
        var attribute = new Attribute { Handle = (ushort)(_attributes.Count + 1), Type = type, Value = value, Characteristic = characteristic };
        _attributes.Add(attribute);
        return attribute;
    }

    private void AddCharacteristic(Guid uuid, byte properties, byte[] value, GattCharacteristic? characteristic)
    {
        var valueHandle = (ushort)(_attributes.Count + 2);
        Add(CharacteristicDeclaration, [properties, (byte)valueHandle, (byte)(valueHandle >> 8), .. BleBytes.UuidBytes(uuid)]);
        Add(uuid, value, characteristic);
    }

    /// <summary>The notification that sends a value, cut to what the connection takes.</summary>
    public byte[] Notification(GattCharacteristic characteristic, byte[] value)
    {
        var handle = _attributes.First(a => a.Characteristic == characteristic && !a.IsConfiguration).Handle;
        return [0x1B, (byte)handle, (byte)(handle >> 8), .. value.Take(Mtu - 3)];
    }

    /// <summary>The response to a request, or null for what gets none.</summary>
    public byte[]? Handle(byte[] pdu)
    {
        if (pdu.Length == 0) return null;
        var op = pdu[0];
        try
        {
            return op switch
            {
                0x02 => ExchangeMtu(pdu),
                0x04 => FindInformation(pdu),
                0x06 => FindByTypeValue(pdu),
                0x08 => ReadByType(pdu),
                0x0A => Read(pdu, 0),
                0x0C => Read(pdu, U16(pdu, 3)),
                0x10 => ReadByGroup(pdu),
                0x12 or 0x52 => Write(pdu, withResponse: op == 0x12),
                0x16 => PrepareWrite(pdu),
                0x18 => ExecuteWrite(pdu),
                0x01 or 0x1E => null,
                // Bit 6 marks a command, which never gets a response.
                _ => (op & 0x40) != 0 ? null : Error(op, 0, NotSupported),
            };
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or IndexOutOfRangeException or ArgumentException)
        {
            // Shorter than its kind of request is.
            return (op & 0x40) != 0 ? null : Error(op, 0, InvalidPdu);
        }
    }

    private static ushort U16(byte[] bytes, int at) => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at, 2));

    private static byte[] Error(byte op, ushort handle, byte code) => [0x01, op, (byte)handle, (byte)(handle >> 8), code];

    private Attribute? Find(ushort handle) => handle >= 1 && handle <= _attributes.Count ? _attributes[handle - 1] : null;

    private IEnumerable<Attribute> InRange(byte[] pdu)
    {
        var (start, end) = (U16(pdu, 1), U16(pdu, 3));
        return _attributes.Where(a => a.Handle >= start && a.Handle <= end);
    }

    private static bool IsBadRange(byte[] pdu) => U16(pdu, 1) == 0 || U16(pdu, 1) > U16(pdu, 3);

    private byte[] ExchangeMtu(byte[] pdu)
    {
        Mtu = Math.Clamp((int)U16(pdu, 1), 23, MaxMtu);
        return [0x03, MaxMtu & 0xFF, MaxMtu >> 8];
    }

    private byte[] FindInformation(byte[] pdu)
    {
        if (IsBadRange(pdu)) return Error(pdu[0], U16(pdu, 1), InvalidHandle);
        var response = new List<byte> { 0x05, 0 };
        var size = 0;
        foreach (var a in InRange(pdu))
        {
            var type = BleBytes.UuidBytes(a.Type);
            if (size == 0) (size, response[1]) = (type.Length, (byte)(type.Length == 2 ? 1 : 2));
            // One response has UUIDs of one size.
            if (type.Length != size || response.Count + 2 + size > Mtu) break;
            response.AddRange([(byte)a.Handle, (byte)(a.Handle >> 8), .. type]);
        }
        return size == 0 ? Error(pdu[0], U16(pdu, 1), NotFound) : response.ToArray();
    }

    private byte[] FindByTypeValue(byte[] pdu)
    {
        if (IsBadRange(pdu)) return Error(pdu[0], U16(pdu, 1), InvalidHandle);
        var type = BleBytes.Uuid(U16(pdu, 5));
        var value = pdu[7..];
        var response = new List<byte> { 0x07 };
        foreach (var a in InRange(pdu).Where(a => a.Type == type && type == PrimaryService && a.Value.SequenceEqual(value)))
        {
            if (response.Count + 4 > Mtu) break;
            response.AddRange([(byte)a.Handle, (byte)(a.Handle >> 8), (byte)a.End, (byte)(a.End >> 8)]);
        }
        return response.Count == 1 ? Error(pdu[0], U16(pdu, 1), NotFound) : response.ToArray();
    }

    private byte[] ReadByType(byte[] pdu)
    {
        if (IsBadRange(pdu)) return Error(pdu[0], U16(pdu, 1), InvalidHandle);
        var type = BleBytes.UuidFromBytes(pdu.AsSpan(5));
        return ReadMany(pdu, 0x09, InRange(pdu).Where(a => a.Type == type), a => [(byte)a.Handle, (byte)(a.Handle >> 8)]);
    }

    private byte[] ReadByGroup(byte[] pdu)
    {
        if (IsBadRange(pdu)) return Error(pdu[0], U16(pdu, 1), InvalidHandle);
        if (BleBytes.UuidFromBytes(pdu.AsSpan(5)) != PrimaryService) return Error(pdu[0], U16(pdu, 1), UnsupportedGroup);
        return ReadMany(pdu, 0x11, InRange(pdu).Where(a => a.Type == PrimaryService),
            a => [(byte)a.Handle, (byte)(a.Handle >> 8), (byte)a.End, (byte)(a.End >> 8)]);
    }

    // A list of attributes with their values; one response has values of one size.
    private byte[] ReadMany(byte[] pdu, byte responseOp, IEnumerable<Attribute> attributes, Func<Attribute, byte[]> head)
    {
        var response = new List<byte> { responseOp, 0 };
        foreach (var a in attributes)
        {
            if (a.Characteristic is { CanRead: false } && !a.IsConfiguration)
            {
                if (response.Count > 2) break;
                return Error(pdu[0], a.Handle, ReadNotPermitted);
            }
            var start = head(a);
            byte[] entry = [.. start, .. ValueOf(a).Take(Math.Min(Mtu - 2, 255) - start.Length)];
            if (response.Count == 2) response[1] = (byte)entry.Length;
            else if (entry.Length != response[1] || response.Count + entry.Length > Mtu) break;
            response.AddRange(entry);
        }
        return response.Count == 2 ? Error(pdu[0], U16(pdu, 1), NotFound) : response.ToArray();
    }

    private byte[] ValueOf(Attribute a) =>
        a.IsConfiguration ? [(byte)(_isSubscribed(a.Characteristic!) ? 1 : 0), 0]
        : a.Characteristic != null ? _read(a.Characteristic)
        : a.Value;

    private byte[] Read(byte[] pdu, int offset)
    {
        var handle = U16(pdu, 1);
        if (Find(handle) is not { } a) return Error(pdu[0], handle, InvalidHandle);
        if (a.Characteristic is { CanRead: false } && !a.IsConfiguration) return Error(pdu[0], handle, ReadNotPermitted);

        // The rest of a long value isn't another read.
        var value = offset > 0 && a.Characteristic != null && !a.IsConfiguration ? a.Characteristic.Value : ValueOf(a);
        if (offset > value.Length) return Error(pdu[0], handle, InvalidOffset);
        return [(byte)(pdu[0] + 1), .. value.Skip(offset).Take(Mtu - 1)];
    }

    // Why the attribute can't be written this way, or null when it can.
    private static byte? WriteProblem(Attribute? a, bool withResponse) =>
        a == null ? InvalidHandle
        : a.IsConfiguration ? null
        : a.Characteristic is { } c && (withResponse ? c.CanWrite : c.CanWriteWithoutResponse) ? null
        : WriteNotPermitted;

    private byte[]? Write(byte[] pdu, bool withResponse)
    {
        var handle = U16(pdu, 1);
        var value = pdu[3..];
        var a = Find(handle);
        if (WriteProblem(a, withResponse) is { } problem) return withResponse ? Error(pdu[0], handle, problem) : null;
        if (a!.IsConfiguration)
        {
            if (value.Length != 2) return withResponse ? Error(pdu[0], handle, InvalidLength) : null;
            _subscribed(a.Characteristic!, (value[0] & 1) != 0);
        }
        else
        {
            _written(a.Characteristic!, value, withResponse);
        }
        return withResponse ? [0x13] : null;
    }

    // A write longer than the connection takes at once comes in parts, then the word to write them.
    private byte[] PrepareWrite(byte[] pdu)
    {
        var handle = U16(pdu, 1);
        var a = Find(handle);
        if (WriteProblem(a, withResponse: true) is { } problem) return Error(pdu[0], handle, problem);
        if (a!.IsConfiguration) return Error(pdu[0], handle, NotSupported);
        _prepared.Add((handle, U16(pdu, 3), pdu[5..]));
        return [0x17, .. pdu[1..]];
    }

    private byte[] ExecuteWrite(byte[] pdu)
    {
        var parts = _prepared.ToList();
        _prepared.Clear();
        if (pdu[1] == 0) return [0x19];

        var values = new List<(ushort Handle, List<byte> Value)>();
        foreach (var (handle, offset, value) in parts)
        {
            if (values.Count == 0 || values[^1].Handle != handle) values.Add((handle, new List<byte>()));
            if (offset != values[^1].Value.Count) return Error(pdu[0], handle, InvalidOffset);
            values[^1].Value.AddRange(value);
            if (values[^1].Value.Count > MaxValue) return Error(pdu[0], handle, InvalidLength);
        }
        foreach (var (handle, value) in values) _written(Find(handle)!.Characteristic!, value.ToArray(), true);
        return [0x19];
    }
}
