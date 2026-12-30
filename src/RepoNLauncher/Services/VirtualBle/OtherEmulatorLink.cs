using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RepoNLauncher.Services.VirtualBle;

/// <summary>
/// The port apps with the Flutter add-on connect to, open while at least one device runs. An app connects to it once, hears
/// which devices are there as they come and go, and everything after that says which device it's for.
/// </summary>
internal static class OtherEmulatorLink
{
    /// <summary>The add-on has it too.</summary>
    public const int Port = 47321;

    private static readonly TimeSpan AdbLimit = TimeSpan.FromSeconds(8);

    // One device at a time comes or goes, so the port never opens and closes at once.
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static CancellationTokenSource? _stop;
    private static Task _running = Task.CompletedTask;

    // Both are locked by this.
    private static readonly object Lock = new();
    private static readonly List<OtherEmulatorRoute> Routes = new();
    private static readonly List<App> Apps = new();

    private static volatile bool _hasNoAdb;

    /// <summary>An app with the add-on.</summary>
    private sealed class App(StreamWriter writer)
    {
        /// <summary>The devices it's connected to.</summary>
        public readonly HashSet<OtherEmulatorRoute> Connected = new();

        public void Send(JsonObject message)
        {
            try
            {
                lock (writer)
                {
                    writer.WriteLine(message.ToJsonString());
                    writer.Flush();
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                // The app has gone; the reader notices.
            }
        }
    }

    /// <summary>Makes a device known to the apps. Throws a <see cref="SocketException"/> when the port is taken.</summary>
    public static async Task JoinAsync(OtherEmulatorRoute route, IEmulatorService emulators)
    {
        await Gate.WaitAsync();
        try
        {
            if (_stop == null)
            {
                var listener = new TcpListener(IPAddress.Loopback, Port);
                listener.Start();
                _stop = new CancellationTokenSource();
                _running = Task.WhenAll(AcceptAsync(listener, _stop.Token), PassPortOnAsync(emulators, _stop.Token));
            }
            List<App> apps;
            lock (Lock)
            {
                Routes.Add(route);
                apps = Apps.ToList();
            }
            foreach (var app in apps) app.Send(route.Description());
            ShowStates();
        }
        finally
        {
            Gate.Release();
        }
    }

    public static async Task LeaveAsync(OtherEmulatorRoute route)
    {
        await Gate.WaitAsync();
        try
        {
            List<App> apps;
            bool isLast;
            lock (Lock)
            {
                Routes.Remove(route);
                isLast = Routes.Count == 0;
                apps = Apps.ToList();
                foreach (var app in apps) app.Connected.Remove(route);
            }
            foreach (var app in apps) app.Send(new JsonObject { ["event"] = "gone", ["id"] = route.Address });
            if (!isLast || _stop == null) return;

            _stop.Cancel();
            await _running;
            _stop.Dispose();
            _stop = null;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>Tells the apps connected to the device.</summary>
    public static void Notify(OtherEmulatorRoute route, JsonObject message)
    {
        List<App> apps;
        lock (Lock) apps = Apps.Where(a => a.Connected.Contains(route)).ToList();
        foreach (var app in apps) app.Send(message);
    }

    private static void ShowStates()
    {
        lock (Lock)
            foreach (var route in Routes)
                route.Show(Apps.Any(a => a.Connected.Contains(route)) ? BleRoute.ConnectedState
                    : Apps.Count > 0 ? "Ready: scan for it in the app"
                    : _hasNoAdb ? "Needs adb, from the Android SDK's platform tools"
                    : "Waiting for a debug build of the app with the add-on");
    }

    private static async Task AcceptAsync(TcpListener listener, CancellationToken ct)
    {
        try
        {
            while (true) _ = ServeAsync(await listener.AcceptTcpClientAsync(ct), ct);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            listener.Stop();
        }
    }

    // The emulators can start at any time, and forget the port when they restart, so it's passed on again and again.
    private static async Task PassPortOnAsync(IEmulatorService emulators, CancellationToken ct)
    {
        var passedOn = new HashSet<string>();
        try
        {
            while (true)
            {
                var adb = Adb();
                _hasNoAdb = adb == null;
                ShowStates();
                if (adb != null)
                    foreach (var serial in await OtherEmulatorsAsync(adb, emulators, ct))
                    {
                        await RunAdbAsync(adb, ct, "-s", serial, "reverse", $"tcp:{Port}", $"tcp:{Port}");
                        passedOn.Add(serial);
                    }
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }
        catch (OperationCanceledException)
        {
            if (Adb() is { } adb)
                foreach (var serial in passedOn) await RunAdbAsync(adb, CancellationToken.None, "-s", serial, "reverse", "--remove", $"tcp:{Port}");
        }
    }

    private static string? Adb() => AndroidSdk.CandidateRoots
        .Select(root => Path.Combine(root, "platform-tools", "adb.exe")).FirstOrDefault(File.Exists);

    // The emulators adb has that aren't Android Studio's: those have a Bluetooth radio of their own.
    private static async Task<List<string>> OtherEmulatorsAsync(string adb, IEmulatorService emulators, CancellationToken ct)
    {
        var serials = (await RunAdbAsync(adb, ct, "devices")).Split('\n')
            .Select(line => line.Trim().Split('\t'))
            .Where(words => words.Length == 2 && words[1] == "device" && (words[0].StartsWith("emulator-") || words[0].StartsWith("127.0.0.1:")))
            .Select(words => words[0]).ToList();
        if (serials.Count == 0) return serials;
        var fromStudio = await emulators.GetAvdNamesAsync(serials, ct);
        return serials.Where(serial => !fromStudio.ContainsKey(serial)).ToList();
    }

    private static async Task<string> RunAdbAsync(string adb, CancellationToken ct, params string[] arguments)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(AdbLimit);
        var info = new ProcessStartInfo(adb) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(info)!;
            try
            {
                var output = await process.StandardOutput.ReadToEndAsync(limit.Token);
                await process.WaitForExitAsync(limit.Token);
                return output;
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(); } catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
                ct.ThrowIfCancellationRequested();
                return string.Empty;
            }
        }
        catch (Win32Exception)
        {
            return string.Empty;
        }
    }

    // One app, for as long as it runs: a line of JSON for each thing either side says.
    private static async Task ServeAsync(TcpClient tcp, CancellationToken ct)
    {
        using var _ = tcp;
        tcp.NoDelay = true;
        var utf8 = new UTF8Encoding(false);
        using var reader = new StreamReader(tcp.GetStream(), utf8);
        var app = new App(new StreamWriter(tcp.GetStream(), utf8) { NewLine = "\n" });
        List<OtherEmulatorRoute> routes;
        lock (Lock)
        {
            Apps.Add(app);
            routes = Routes.ToList();
        }
        foreach (var route in routes) app.Send(route.Description());
        ShowStates();
        try
        {
            while (await reader.ReadLineAsync(ct) is { } line)
                if (JsonNode.Parse(line) is JsonObject message) OnMessage(app, message);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or JsonException or InvalidOperationException or FormatException)
        {
        }
        finally
        {
            List<OtherEmulatorRoute> connected;
            lock (Lock)
            {
                Apps.Remove(app);
                connected = app.Connected.ToList();
            }
            foreach (var route in connected) route.OnDisconnected("The app has closed");
            ShowStates();
        }
    }

    private static void OnMessage(App app, JsonObject message)
    {
        OtherEmulatorRoute? route;
        bool isConnected;
        lock (Lock)
        {
            var id = (string?)message["id"];
            route = Routes.FirstOrDefault(r => r.Address == id);
            if (route == null) return; // it has just stopped, and the app is about to hear of it
            isConnected = app.Connected.Contains(route);
            if ((string?)message["do"] == "connect") app.Connected.Add(route);
            if ((string?)message["do"] == "disconnect") app.Connected.Remove(route);
        }
        switch ((string?)message["do"])
        {
            case "connect":
                route.OnConnected();
                app.Send(new JsonObject { ["event"] = "connected", ["id"] = route.Address });
                ShowStates();
                break;
            case "disconnect" when isConnected:
                route.OnDisconnected("The app disconnected");
                ShowStates();
                break;
            case not "disconnect" when isConnected:
                route.OnRequest(message, app.Send);
                break;
        }
    }
}
