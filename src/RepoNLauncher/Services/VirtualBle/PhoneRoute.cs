using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace RepoNLauncher.Services.VirtualBle;

/// <summary>
/// Real phones, over the air: this PC's Bluetooth adapter plays the device. Windows gives the PC's own name to whoever
/// scans, whatever the device is called, and doesn't say who connects until an app reads, writes or subscribes.
/// </summary>
public sealed class PhoneRoute(VirtualBleDevice device) : BleRoute(device, "Phone")
{
    // Windows' Bluetooth API is a WinRT one, which .NET 8 only reaches with the Windows SDK projections (tens of MB in the
    // exe). Windows PowerShell can call it as it is, so this runs there, and the two talk in lines of words with tabs
    // between them. It ends when its input does, so it never outlives the dashboard. Its compiler knows C# 5.
    private const string Helper = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Threading.Tasks;
        using Windows.Devices.Bluetooth;
        using Windows.Devices.Bluetooth.GenericAttributeProfile;
        using Windows.Foundation;
        using Windows.Storage.Streams;

        public static class VirtualBleHelper
        {
            static readonly List<GattServiceProvider> Providers = new List<GattServiceProvider>();
            static readonly Dictionary<int, GattLocalCharacteristic> Characteristics = new Dictionary<int, GattLocalCharacteristic>();
            static readonly Dictionary<int, byte[]> Values = new Dictionary<int, byte[]>();

            static void Say(params object[] words) { lock (Providers) { Console.Out.WriteLine(string.Join("\t", words)); Console.Out.Flush(); } }
            static string Hex(byte[] bytes) { return BitConverter.ToString(bytes).Replace("-", ""); }
            static byte[] Bytes(string hex)
            {
                return Enumerable.Range(0, hex.Length / 2).Select(i => Convert.ToByte(hex.Substring(i * 2, 2), 16)).ToArray();
            }

            static IBuffer Buffer(byte[] bytes)
            {
                var writer = new DataWriter();
                writer.WriteBytes(bytes);
                return writer.DetachBuffer();
            }

            // .NET's own AsTask and AsBuffer only compile with a file from the Windows SDK, which few PCs have.
            static Task<T> Done<T>(IAsyncOperation<T> operation)
            {
                var done = new TaskCompletionSource<T>();
                operation.Completed = (o, status) =>
                {
                    if (status == AsyncStatus.Completed) done.TrySetResult(o.GetResults());
                    else done.TrySetException(o.ErrorCode ?? new Exception("Windows cancelled it."));
                };
                return done.Task;
            }

            public static void Run()
            {
                try { RunAsync().Wait(); }
                catch (AggregateException e) { Say("error", e.GetBaseException().Message.Replace("\r", "").Replace("\n", " ")); }
            }

            static async Task RunAsync()
            {
                var adapter = await Done(BluetoothAdapter.GetDefaultAsync());
                if (adapter == null) { Say("error", "This PC has no Bluetooth adapter, or it's turned off."); return; }
                if (!adapter.IsPeripheralRoleSupported) { Say("error", "This PC's Bluetooth adapter can't play a device: it only connects to them."); return; }

                string line;
                while ((line = await Console.In.ReadLineAsync()) != null)
                {
                    var words = line.Split('\t');
                    if (words[0] == "service") await AddServiceAsync(Guid.Parse(words[1]));
                    else if (words[0] == "characteristic") await AddCharacteristicAsync(int.Parse(words[1]), Guid.Parse(words[2]), int.Parse(words[3]), Bytes(words[4]));
                    else if (words[0] == "start") Start();
                    else if (words[0] == "value") lock (Values) Values[int.Parse(words[1])] = Bytes(words[2]);
                    else if (words[0] == "notify") await Done(Characteristics[int.Parse(words[1])].NotifyValueAsync(Buffer(Bytes(words[2]))));
                }
                foreach (var provider in Providers) provider.StopAdvertising();
            }

            static async Task AddServiceAsync(Guid uuid)
            {
                var result = await Done(GattServiceProvider.CreateAsync(uuid));
                if (result.Error != BluetoothError.Success) throw new Exception("Windows didn't take the service " + uuid + ": " + result.Error + ". Is Bluetooth on?");
                result.ServiceProvider.AdvertisementStatusChanged += (p, e) => Say("status", e.Status, e.Error);
                Providers.Add(result.ServiceProvider);
            }

            static async Task AddCharacteristicAsync(int index, Guid uuid, int properties, byte[] value)
            {
                var result = await Done(Providers.Last().Service.CreateCharacteristicAsync(uuid, new GattLocalCharacteristicParameters
                {
                    CharacteristicProperties = (GattCharacteristicProperties)properties,
                    ReadProtectionLevel = GattProtectionLevel.Plain,
                    WriteProtectionLevel = GattProtectionLevel.Plain,
                }));
                if (result.Error != BluetoothError.Success) throw new Exception("Windows didn't take the characteristic " + uuid + ": " + result.Error);

                var characteristic = result.Characteristic;
                Characteristics[index] = characteristic;
                Values[index] = value;
                characteristic.ReadRequested += async (c, e) =>
                {
                    var deferral = e.GetDeferral();
                    try
                    {
                        var request = await Done(e.GetRequestAsync());
                        if (request == null) return;
                        byte[] current;
                        lock (Values) current = Values[index];
                        request.RespondWithValue(Buffer(current.Skip((int)request.Offset).ToArray()));
                        if (request.Offset == 0) Say("read", index);
                    }
                    catch (Exception x) { Say("problem", x.Message.Replace("\r", "").Replace("\n", " ")); }
                    finally { deferral.Complete(); }
                };
                characteristic.WriteRequested += async (c, e) =>
                {
                    var deferral = e.GetDeferral();
                    try
                    {
                        var request = await Done(e.GetRequestAsync());
                        if (request == null) return;
                        var written = new byte[request.Value.Length];
                        DataReader.FromBuffer(request.Value).ReadBytes(written);
                        var withResponse = request.Option == GattWriteOption.WriteWithResponse;
                        lock (Values) Values[index] = written;
                        if (withResponse) request.Respond();
                        Say("written", index, withResponse ? 1 : 0, Hex(written));
                    }
                    catch (Exception x) { Say("problem", x.Message.Replace("\r", "").Replace("\n", " ")); }
                    finally { deferral.Complete(); }
                };
                characteristic.SubscribedClientsChanged += (c, e) => Say("subscribed", index, c.SubscribedClients.Count);
            }

            static void Start()
            {
                foreach (var provider in Providers)
                    provider.StartAdvertising(new GattServiceProviderAdvertisingParameters { IsConnectable = true, IsDiscoverable = true });
            }
        }
        """;

    private static readonly string Script = $$"""
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        try {
            $metadata = "$env:windir\System32\WinMetadata"
            $framework = [Runtime.InteropServices.RuntimeEnvironment]::GetRuntimeDirectory()
            # Not Add-Type: it tries to load what it compiles against, which Windows' metadata doesn't allow.
            $options = New-Object CodeDom.Compiler.CompilerParameters
            $options.GenerateInMemory = $true
            foreach ($file in "$metadata\Windows.Devices.winmd", "$metadata\Windows.Foundation.winmd", "$metadata\Windows.Storage.winmd",
                "$framework\System.Runtime.dll", "$framework\System.Runtime.InteropServices.WindowsRuntime.dll",
                "$framework\System.Threading.Tasks.dll", 'System.dll', 'System.Core.dll') { $null = $options.ReferencedAssemblies.Add($file) }
            $compiled = (New-Object Microsoft.CSharp.CSharpCodeProvider).CompileAssemblyFromSource($options, @'
        {{Helper}}
        '@)
            if ($compiled.Errors.HasErrors) { throw "The Bluetooth helper didn't compile: $($compiled.Errors[0])" }
            $compiled.CompiledAssembly.GetType('VirtualBleHelper').GetMethod('Run').Invoke($null, @())
        } catch { "error`t" + ($_.Exception.Message -replace '\s+', ' ') }
        """;

    private readonly object _writing = new();
    private Process? _process;

    public override async Task RunAsync(CancellationToken ct)
    {
        var info = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand",
                     Convert.ToBase64String(Encoding.Unicode.GetBytes("[Console]::OutputEncoding = [Text.Encoding]::UTF8\n" + Script)) })
            info.ArgumentList.Add(arg);

        Process process;
        try
        {
            process = Process.Start(info)!;
        }
        catch (Win32Exception)
        {
            State = "Not available";
            throw new InvalidOperationException("Windows PowerShell, which uses this PC's Bluetooth for the dashboard, isn't on this PC.");
        }

        using (process)
        {
            _process = process;
            var characteristics = Device.Characteristics.GroupBy(c => c.Service).SelectMany(g => g).ToList();
            var service = Guid.Empty;
            for (var i = 0; i < characteristics.Count; i++)
            {
                var c = characteristics[i];
                if (c.Service != service) Tell($"service\t{service = c.Service}");
                var properties = (c.CanRead ? 0x02 : 0) | (c.CanWriteWithoutResponse ? 0x04 : 0) | (c.CanWrite ? 0x08 : 0) | (c.CanNotify ? 0x10 : 0);
                Tell($"characteristic\t{i}\t{c.Uuid}\t{properties}\t{Convert.ToHexString(c.Value)}");
            }
            Tell("start");

            var problem = "";
            try
            {
                while (await process.StandardOutput.ReadLineAsync(ct) is { } line)
                {
                    var words = line.Split('\t');
                    if (words[0] == "error") problem = words[^1];
                    else OnLine(words, characteristics);
                }
            }
            finally
            {
                _process = null;
                // The end of its input ends it, and stops the advertising; it's only killed when that doesn't work.
                try
                {
                    lock (_writing) process.StandardInput.Close();
                    if (!process.WaitForExit(2000)) process.Kill();
                }
                catch (Exception e) when (e is InvalidOperationException or System.IO.IOException or Win32Exception) { }
            }
            State = "Stopped";
            throw new InvalidOperationException(problem.Length > 0 ? problem : "Windows stopped playing the device.");
        }
    }

    private void OnLine(string[] words, List<GattCharacteristic> characteristics)
    {
        switch (words[0])
        {
            // Windows says this once before it starts advertising, with nothing wrong.
            case "status" when words[1] == "Aborted" && words[2] == "Success":
                break;
            case "status":
                // Aborted is how Windows says that advertising stopped, such as with Bluetooth turned off.
                State = words[1] switch
                {
                    "Started" or "StartedWithoutAllAdvertisementData" => $"Ready: scan for “{Environment.MachineName}” on the phone",
                    "Aborted" => "Windows can't advertise it. Is Bluetooth on?",
                    var status => status,
                };
                if (words[1] == "Aborted") Device.Log(BleLogKind.Error, Name, null, [], $"Windows stopped advertising the device ({words[2]})");
                break;
            case "written":
                Device.OnWritten(this, characteristics[int.Parse(words[1])], Convert.FromHexString(words[3]), words[2] == "1");
                break;
            case "read":
                Device.OnRead(this, characteristics[int.Parse(words[1])]);
                break;
            case "subscribed":
                SetSubscribed(characteristics[int.Parse(words[1])], words[2] != "0");
                break;
            case "problem":
                Device.Log(BleLogKind.Error, Name, null, [], words[1]);
                break;
        }
    }

    protected override void SendNotification(GattCharacteristic characteristic, byte[] value)
    {
        var index = Device.Characteristics.GroupBy(c => c.Service).SelectMany(g => g).ToList().IndexOf(characteristic);
        Tell($"value\t{index}\t{Convert.ToHexString(value)}");
        Tell($"notify\t{index}\t{Convert.ToHexString(value)}");
    }

    private void Tell(string line)
    {
        try
        {
            lock (_writing) _process?.StandardInput.WriteLine(line);
        }
        catch (Exception e) when (e is System.IO.IOException or ObjectDisposedException or InvalidOperationException)
        {
            // It has ended; RunAsync says why.
        }
    }
}
