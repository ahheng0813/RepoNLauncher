using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace RepoNLauncher.Services.VirtualBle;

/// <summary>
/// Emulators whose Bluetooth has no radio behind it, such as LDPlayer. The app itself connects here instead, through the
/// Flutter add-on (Assets\virtual_ble.dart), over a port adb passes on from the emulator to this PC. Android's Bluetooth
/// has no part in it: what the app sends is the same, how it's found and connected isn't tested. Every device that runs
/// shares the port (<see cref="OtherEmulatorLink"/>).
/// </summary>
public sealed class OtherEmulatorRoute(VirtualBleDevice device, IEmulatorService emulators) : BleRoute(device, "Other emulator")
{
    public override async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await OtherEmulatorLink.JoinAsync(this, emulators);
        }
        catch (SocketException)
        {
            State = "Not available";
            throw new InvalidOperationException($"Another program uses port {OtherEmulatorLink.Port}, perhaps another copy of the dashboard with its virtual devices started.");
        }
        try
        {
            await Task.Delay(Timeout.Infinite, ct);
        }
        finally
        {
            await OtherEmulatorLink.LeaveAsync(this);
        }
    }

    internal string Address => Device.Address;

    internal void Show(string state) => State = state;

    internal void OnConnected() => Connected("Connected through the Flutter add-on");

    internal void OnDisconnected(string why) => Disconnected(why);

    /// <summary>What an app needs to find it and connect.</summary>
    internal JsonObject Description() => new()
    {
        ["event"] = "device",
        ["id"] = Device.Address,
        ["name"] = Device.Name,
        ["services"] = new JsonArray(Device.Characteristics.GroupBy(c => c.Service).Select(service => (JsonNode)new JsonObject
        {
            ["uuid"] = service.Key.ToString(),
            ["characteristics"] = new JsonArray(service.Select(c => (JsonNode)new JsonObject
            {
                ["uuid"] = c.Uuid.ToString(),
                ["read"] = c.CanRead,
                ["write"] = c.CanWrite,
                ["writeWithoutResponse"] = c.CanWriteWithoutResponse,
                ["notify"] = c.CanNotify,
            }).ToArray()),
        }).ToArray()),
    };

    /// <summary>What a connected app asks of it, and the answer, if it waits for one.</summary>
    internal void OnRequest(JsonObject message, Action<JsonObject> answer)
    {
        if (!Guid.TryParse((string?)message["service"], out var service)
            || !Guid.TryParse((string?)message["characteristic"], out var uuid)
            || Device.Characteristics.FirstOrDefault(c => c.Service == service && c.Uuid == uuid) is not { } characteristic) return;

        switch ((string?)message["do"])
        {
            case "subscribe":
                SetSubscribed(characteristic, (bool)message["on"]!);
                break;
            case "read":
                answer(new JsonObject
                {
                    ["event"] = "done",
                    ["id"] = Address,
                    ["request"] = (int)message["request"]!,
                    ["value"] = Convert.ToHexString(Device.OnRead(this, characteristic)),
                });
                break;
            case "write":
                answer(new JsonObject { ["event"] = "done", ["id"] = Address, ["request"] = (int)message["request"]! });
                Device.OnWritten(this, characteristic, Convert.FromHexString((string)message["value"]!), (bool)message["withResponse"]!);
                break;
        }
    }

    protected override void SendNotification(GattCharacteristic characteristic, byte[] value) => OtherEmulatorLink.Notify(this, new JsonObject
    {
        ["event"] = "notify",
        ["id"] = Address,
        ["service"] = characteristic.Service.ToString(),
        ["characteristic"] = characteristic.Uuid.ToString(),
        ["value"] = Convert.ToHexString(value),
    });
}
