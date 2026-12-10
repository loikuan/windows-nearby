using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using ShortDev.Microsoft.ConnectedDevices;
using ShortDev.Microsoft.ConnectedDevices.Encryption;
using ShortDev.Microsoft.ConnectedDevices.NearShare;
using ShortDev.Microsoft.ConnectedDevices.Transports;
using ShortDev.Microsoft.ConnectedDevices.Transports.Bluetooth;
using ShortDev.Microsoft.ConnectedDevices.Transports.Network;

namespace WindowsNearby;

/// <summary>
/// nekodrop plugin for Windows Nearby Sharing (MS-CDP / Project Rome).
/// Discovery over BLE and transfer over RFCOMM + TCP, reusing the
/// ShortDev.Microsoft.ConnectedDevices reference library (GPL-3.0).
/// </summary>
public static class Program
{
    const string MicrosoftCompanyId = "0006";  // 0x0006
    const int MaxRfcommChunk = 64 * 1024;

    static int _seq;
    static readonly object OutLock = new();
    static readonly Dictionary<int, TaskCompletionSource<JsonObject>> Pending = new();

    static string _folder = "";

    static ConnectedDevicesPlatform? _cdp;
    static NekodropBluetoothHandler? _bt;
    static CancellationTokenSource? _lookCts;
    static CancellationTokenSource? _hostCts;

    static readonly ConcurrentDictionary<string, CdpDevice> Peers = new();
    static readonly ConcurrentDictionary<string, FileTransferToken> PendingReceive = new();

    public static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);

        string address = "", name = "nekodrop", folder = "", data = "";
        bool selftest = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--address": address = Arg(args, ++i); break;
                case "--name": name = Arg(args, ++i); break;
                case "--folder": folder = Arg(args, ++i); break;
                case "--data": data = Arg(args, ++i); break;
                case "--selftest": selftest = true; break;
            }
        }
        _folder = folder;

        if (selftest)
            return SelfTest();

        _cdp = BuildPlatform(name, address);
        _cdp.DeviceDiscovered += OnDeviceDiscovered;
        StartHost(); // advertise + listen + register the whole time, so phones can find the PC in the background

        string? first = Console.ReadLine();
        if (first is not null)
            _ = Parse(first); // first line is the settings payload (unused here)

        string? line;
        while ((line = Console.ReadLine()) is not null)
        {
            JsonObject? cmd = Parse(line);
            if (cmd is null)
                continue;
            switch (cmd["do"]?.GetValue<string>())
            {
                case "look": OnLook(cmd["on"]?.GetValue<bool>() ?? false); break;
                case "send": OnSend(cmd); break;
                case "answer": OnAnswer(cmd); break;
                case "cancel": OnCancel(cmd); break;
                case "reply": OnReply(cmd); break;
                case "ble": _bt?.OnBleAdvertisement(cmd); break;
                case "ble_stopped": Log($"BLE stopped: {cmd["error"]?.GetValue<string>()}"); break;
                case "rfcomm_opened":
                    Log($"rfcomm_opened server={cmd["server"]?.GetValue<int>()} conn={cmd["conn"]?.GetValue<int>()} addr={cmd["address"]?.GetValue<string>()}");
                    _bt?.Router.OnOpened(cmd["server"]?.GetValue<int>() ?? -1,
                        cmd["conn"]?.GetValue<int>() ?? -1,
                        cmd["address"]?.GetValue<string>() ?? "");
                    break;
                case "rfcomm_data":
                    _bt?.Router.OnData(cmd["conn"]?.GetValue<int>() ?? -1,
                        cmd["data"]?.GetValue<string>() ?? "");
                    break;
                case "rfcomm_closed":
                    _bt?.Router.OnClosed(cmd["conn"]?.GetValue<int>() ?? -1);
                    break;
                case "quit": return 0;
            }
        }
        return 0;
    }

    static string Arg(string[] args, int i) => i < args.Length ? args[i] : "";

    static JsonObject? Parse(string line)
    {
        try { return JsonNode.Parse(line) as JsonObject; }
        catch { return null; }
    }

    static JsonNode? ToNode(object? v) => v switch
    {
        null => null,
        JsonNode n => n,
        _ => JsonValue.Create(v)
    };

    static void Emit(string eventName, params (string Key, object? Value)[] fields)
    {
        try
        {
            var obj = new JsonObject { ["event"] = eventName };
            foreach (var (k, v) in fields)
                obj[k] = ToNode(v);
            lock (OutLock)
                Console.WriteLine(obj.ToJsonString());
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("windows-nearby: [emit-error] " + eventName + ": " + e.Message);
        }
    }

    static void Notify(string title, string text)
    {
        // Don't toast while the radar is open (the result is already on screen).
        if (Volatile.Read(ref _lookActive) != 0)
            return;
        _ = CallAsync("notify", CancellationToken.None, ("title", title), ("text", text));
    }

    static Task<JsonObject> CallAsync(string name, CancellationToken ct, params (string Key, object? Value)[] fields)
    {
        int seq = Interlocked.Increment(ref _seq);
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        Pending[seq] = tcs;

        var obj = new JsonObject { ["call"] = name, ["seq"] = seq };
        foreach (var (k, v) in fields)
            obj[k] = ToNode(v);
        lock (OutLock)
            Console.WriteLine(obj.ToJsonString());

        if (ct.CanBeCanceled)
        {
            try { ct.Register(() => { if (Pending.Remove(seq, out var t)) t.TrySetCanceled(); }); }
            catch (ObjectDisposedException) { }
        }
        return tcs.Task;
    }

    static void Log(string text) => Console.Error.WriteLine("windows-nearby: " + text);

    // ---- platform ----
    static ConnectedDevicesPlatform BuildPlatform(string name, string address)
    {
        var deviceInfo = new LocalDeviceInfo
        {
            Name = name,
            Type = DeviceType.Windows10Desktop,
            OemManufacturerName = "Windows",
            OemModelName = "PC",
            DeviceCertificate = ConnectedDevicesPlatform.CreateDeviceCertificate(CdpEncryptionParams.Default)
        };
        var cdp = new ConnectedDevicesPlatform(deviceInfo, new StderrLoggerFactory());
        _bt = new NekodropBluetoothHandler();
        cdp.AddTransport(new BluetoothTransport(_bt));
        // TCP (5040) is needed for the RFCOMM -> TCP transport upgrade; UDP (5050)
        // is only presence discovery and is skipped when the sandbox refuses to
        // bind it (NetworkTransport is now UDP-optional).
        var network = new NekodropNetworkHandler(address);
        _localIp = network.GetLocalIp().ToString();
        cdp.AddTransport(new NetworkTransport(network));
        return cdp;
    }

    // ---- discovery ----
    static int _lookActive = 0;

    static void StartHost()
    {
        if (_hostCts is not null)
            return;
        _hostCts = new CancellationTokenSource();
        var ct = _hostCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                var reply = await CallAsync("bluetooth_info", CancellationToken.None);
                string? addr = reply["address"]?.GetValue<string>();
                var mac = ParseMac(addr ?? "");
                Log($"bluetooth_info address='{addr}' parsed='{mac}'");
                if (mac is not null)
                    _bt!.MacAddress = mac;
            }
            catch (Exception e) { Log("bluetooth_info failed: " + e.Message); }

            // Make this PC visible and receivable the whole time, not only while a panel is open.
            _cdp!.Advertise(ct);
            _cdp.Listen(ct);
            NearShareReceiver.FileTransfer += OnFileTransfer;
            NearShareReceiver.ReceivedUri += OnReceivedUri;
            try { NearShareReceiver.Register(_cdp); }
            catch (Exception e) { Log("register: " + e.Message); }
            Log("host on (advertise + listen)");
        });
    }

    static void OnLook(bool on)
    {
        if (on)
        {
            if (Interlocked.CompareExchange(ref _lookActive, 1, 0) != 0)
            {
                Log("look already active, skip");
                return;
            }
            _lookCts?.Cancel();
            _lookCts = new CancellationTokenSource();
            var ct = _lookCts.Token;
            _cdp!.Discover(ct); // only scan for other devices
            _ = Task.Run(async () =>
            {
                var token = ct;
                while (!token.IsCancellationRequested)
                {
                    try { await Task.Delay(TimeSpan.FromSeconds(20), token); }
                    catch (OperationCanceledException) { break; }
                    DateTime now = DateTime.UtcNow;
                    foreach (var (pid, seen) in _peerSeen.ToList())
                    {
                        if (now - seen <= TimeSpan.FromSeconds(60))
                            continue;
                        _peerSeen.Remove(pid);
                        if (Peers.Remove(pid, out _))
                            Emit("peer_gone", ("id", pid));
                    }
                }
            });
            Log("look on");
        }
        else
        {
            Interlocked.Exchange(ref _lookActive, 0);
            try { _lookCts?.Cancel(); } catch (ObjectDisposedException) { }
            _lookCts = null;
            foreach (var id in Peers.Keys.ToList())
                Emit("peer_gone", ("id", id));
            Peers.Clear();
            Log("look off");
        }
    }

    static PhysicalAddress? ParseMac(string s)
    {
        s = s.Replace(":", "").Replace("-", "").Replace(" ", "");
        if (s.Length != 12)
            return null;
        try { return PhysicalAddress.Parse(s); }
        catch { return null; }
    }

    static readonly Dictionary<string, DateTime> _peerSeen = new();
    static readonly HashSet<string> _acceptedIds = new();
    static readonly ConcurrentDictionary<string, FileTransferToken> _receiving = new();
    static readonly ConcurrentDictionary<string, List<string>> _receivePaths = new();
    static readonly ConcurrentDictionary<string, CancellationTokenSource> _sendCts = new();
    static string _localIp = "";
    static int _notifiedPortConflict = 0;

    static string NormalizeAddr(string s) => (s ?? "").Replace(":", "").Replace("-", "").Replace(" ", "").ToLowerInvariant();

    static readonly object _peerLock = new();

    static void OnDeviceDiscovered(ICdpTransport sender, CdpDevice device)
    {
        // Use the name as the stable peer id, so BLE (RFCOMM) and UDP (TCP) merge into
        // one entry whose id does not flip between the IP and the MAC.
        string id = string.IsNullOrEmpty(device.Name) ? device.Endpoint.Address : device.Name;
        if (_localIp.Length > 0 && NormalizeAddr(device.Endpoint.Address) == NormalizeAddr(_localIp))
            return; // our own UDP presence (self-discovery)

        string? emitId = null;
        string emitName = "", emitModel = "";

        lock (_peerLock)
        {
            if (Peers.TryGetValue(id, out _))
            {
                _peerSeen[id] = DateTime.UtcNow;
                // Prefer the WiFi (TCP) endpoint when it shows up; RFCOMM stays as the fallback.
                if (device.Endpoint.TransportType == CdpTransportType.Tcp)
                    Peers[id] = device;
                return;
            }

            _peerSeen[id] = DateTime.UtcNow;
            Peers[id] = device;
            emitId = id;
            emitName = device.Name;
            emitModel = DeviceTypeLabel(device.Type);
        }

        if (emitId is not null)
        {
            Emit("peer", ("id", emitId), ("name", emitName), ("model", emitModel));
            Log($"peer {emitId} {emitName} [{emitModel}]");
        }
    }

    static string DeviceTypeLabel(DeviceType t) => t switch
    {
        DeviceType.Windows10Desktop => "Windows 台式机",
        DeviceType.WindowsLaptop => "Windows 笔记本",
        DeviceType.WindowsTablet => "Windows 平板",
        DeviceType.SurfaceHub => "Surface Hub",
        DeviceType.WindowsIoT => "Windows IoT",
        DeviceType.XboxOne or DeviceType.Xbox360 => "Xbox",
        DeviceType.iPhone => "iPhone",
        DeviceType.iPad => "iPad",
        DeviceType.Android => "Android",
        DeviceType.Linux => "Linux",
        _ => "Windows 设备",
    };

    // ---- send ----
    static void OnSend(JsonObject cmd)
    {
        string id = cmd["id"]?.GetValue<string>() ?? "";
        string peer = cmd["peer"]?.GetValue<string>() ?? "";
        var files = (cmd["files"] as JsonArray)?
            .Select(n => n?.GetValue<string>() ?? "")
            .Where(s => s.Length > 0)
            .ToList() ?? new List<string>();

        if (files.Count == 0)
        {
            Emit("send", ("id", id), ("state", "failed"), ("reason", "no files"));
            return;
        }
        if (!Peers.TryGetValue(peer, out var device))
        {
            Emit("send", ("id", id), ("state", "failed"), ("reason", "unknown device"));
            return;
        }
        var cts = new CancellationTokenSource();
        _sendCts[id] = cts;
        _ = Task.Run(() => DoSendAsync(id, device, files, cts.Token));
    }

    static async Task DoSendAsync(string id, CdpDevice device, List<string> files, CancellationToken ct)
    {
        var providers = new List<CdpFileProvider>();
        ulong transferred = 0;
        long lastProgress = Environment.TickCount64;
        bool stalled = false;
        using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            foreach (var f in files)
                providers.Add(CdpFileProvider.FromStream(Path.GetFileName(f), File.OpenRead(f)));

            ulong total = 0;
            foreach (var p in providers)
                total += p.FileSize;

            Emit("send", ("id", id), ("state", "sending"), ("done", 0L), ("total", (long)total));

            var sender = new NearShareSender(_cdp!);
            var progress = new Progress<NearShareProgress>(p =>
            {
                transferred = p.TransferedBytes;
                lastProgress = Environment.TickCount64;
                Emit("send", ("id", id), ("state", "sending"), ("done", (long)p.TransferedBytes), ("total", (long)p.TotalBytes));
            });

            // Stall guard: if the receiver stops asking for data for 60s but keeps
            // the connection open, cancel so the UI doesn't stay stuck on "sending".
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(10));
                    if (Environment.TickCount64 - lastProgress < 10_000) continue;
                    stalled = true;
                    try { stallCts.Cancel(); } catch (ObjectDisposedException) { }
                    return;
                }
            });

            await sender.SendFilesAsync(device, providers, progress, stallCts.Token);
            Emit("send", ("id", id), ("state", "sent"));
            Notify("Windows 就近共享", $"发送到 {device.Name} 完成");
        }
        catch (OperationCanceledException)
        {
            // The receiver sends CancelTransfer both when it declines up front and when it
            // cancels midway; no data moved yet means "declined". A cancel from our side
            // (double-click the icon) is always "cancelled".
            if (stalled || ct.IsCancellationRequested)
            {
                Emit("send", ("id", id), ("state", "cancelled"));
                Notify("Windows 就近共享", $"发送到 {device.Name} 已取消");
            }
            else if (transferred > 0)
            {
                Emit("send", ("id", id), ("state", "cancelled"));
                Notify("Windows 就近共享", $"{device.Name} 中断了接收，发送已取消");
            }
            else
            {
                Emit("send", ("id", id), ("state", "declined"));
                Notify("Windows 就近共享", $"{device.Name} 已拒绝");
            }
        }
        catch (Exception e)
        {
            Emit("send", ("id", id), ("state", "failed"), ("reason", e.Message));
            Notify("Windows 就近共享", $"发送到 {device.Name} 失败");
        }
        finally
        {
            foreach (var p in providers)
                p.Dispose();
            _sendCts.TryRemove(id, out _);
            // Keep the peer's radar entry alive across the send (don't let the idle cleanup drop it).
            _peerSeen[string.IsNullOrEmpty(device.Name) ? device.Endpoint.Address : device.Name] = DateTime.UtcNow;
        }
    }

    static void DeletePartial(string id)
    {
        if (_receivePaths.TryRemove(id, out var paths) && paths.Count > 0)
        {
            foreach (var p in paths)
                try { File.Delete(p); } catch (Exception) { }
            Log($"receive {id}: removed {paths.Count} partial file(s)");
        }
    }

    // ---- receive ----
    static void OnFileTransfer(FileTransferToken token)
    {
        // Keep the id short: nekodrop prefixes it with "pluginreq:<id>:" and adds
        // "ask-" for the toast tag, which Windows limits to 64 chars.
        string id = "r" + Guid.NewGuid().ToString("N")[..12];

        // A new transfer arrived: cancel any still-active receive from before so the
        // old "接收中" clears and this new one doesn't spawn a second device icon.
        foreach (var (oldId, oldToken) in PendingReceive.ToList())
        {
            PendingReceive.TryRemove(oldId, out _);
            _acceptedIds.Remove(oldId);
            try { oldToken.Cancel(); } catch (ObjectDisposedException) { }
            DeletePartial(oldId);
            Emit("lost", ("id", oldId), ("reason", "cancelled"));
        }
        foreach (var (oldId, oldToken) in _receiving.ToList())
        {
            _receiving.TryRemove(oldId, out _);
            _acceptedIds.Remove(oldId);
            try { oldToken.Cancel(); } catch (ObjectDisposedException) { }
            DeletePartial(oldId);
            Emit("lost", ("id", oldId), ("reason", "cancelled"));
        }

        PendingReceive[id] = token;
        Log($"FileTransfer from '{token.DeviceName}': {token.Files.Count} file(s), {token.TotalBytes} bytes");

        var files = new JsonArray();
        foreach (var f in token.Files)
            files.Add(new JsonObject { ["name"] = f.Name, ["type"] = "" });

        // "peer" carries the same id nekodrop already knows the device by
        // ("plugin:<id>:<name>"), so the request attaches to the existing icon
        // instead of spawning a second placeholder even while the radar is closed.
        var ask = new JsonObject
        {
            ["event"] = "asked",
            ["id"] = id,
            ["sender"] = token.DeviceName,
            ["model"] = "Windows 就近共享",
            ["total"] = token.TotalBytes,
            ["files"] = files,
            ["waits"] = true,
            ["contact"] = false,
            ["peer"] = "plugin:org.example.windows-nearby:" + token.DeviceName,
        };
        lock (OutLock)
            Console.WriteLine(ask.ToJsonString());

        long lastProgress = Environment.TickCount64;
        token.Progress += p =>
        {
            lastProgress = Environment.TickCount64;
            Emit("incoming", ("id", id), ("done", (long)p.TransferedBytes), ("total", (long)p.TotalBytes));
        };

        // Stall guard: if the sender stops feeding data but keeps the connection
        // open, cancel so the UI doesn't stay stuck on "receiving".
        _ = Task.Run(async () =>
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(10));
                if (Environment.TickCount64 - lastProgress < 10_000) continue;
                if (PendingReceive.Remove(id, out var t) || _receiving.TryRemove(id, out t))
                {
                    _acceptedIds.Remove(id); // let Finished not emit a duplicate "lost"
                    try { t.Cancel(); } catch (ObjectDisposedException) { }
                    DeletePartial(id);
                    Emit("lost", ("id", id), ("reason", "cancelled"));
                    Notify("Windows 就近共享", $"{token.DeviceName} 传输超时，已取消");
                }
                return;
            }
        });

        token.Finished += () =>
        {
            _receiving.TryRemove(id, out _);
            if (_acceptedIds.Remove(id))
            {
                if (token.IsTransferComplete)
                    Emit("stored", ("id", id), ("names", token.Files.Select(f => f.Name).ToArray()));
                else
                {
                    // The transfer did not finish: remove the partial file(s) so a
                    // failed receive doesn't leave half-written files behind.
                    DeletePartial(id);
                    Emit("lost", ("id", id), ("reason", "cancelled"));
                    Notify("Windows 就近共享", $"{token.DeviceName} 中断了传输，文件未接收");
                }
            }
            else if (PendingReceive.Remove(id, out _))
            {
                // The sender cancelled while the user was still being asked.
                Emit("lost", ("id", id), ("reason", "cancelled"));
                Notify("Windows 就近共享", $"{token.DeviceName} 取消了发送");
            }
        };
    }

    static void OnReceivedUri(UriTransferToken token)
    {
        Log("received URI: " + token.Uri + " from " + token.DeviceName);
        _ = CallAsync("notify", CancellationToken.None,
            ("title", "Windows 就近共享"),
            ("text", token.DeviceName + " 发来链接: " + token.Uri));
    }

    static void OnCancel(JsonObject cmd)
    {
        string id = cmd["id"]?.GetValue<string>() ?? "";
        if (_sendCts.TryRemove(id, out var cts))
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            return;
        }
        if (_receiving.TryRemove(id, out var activeToken))
        {
            try { activeToken.Cancel(); } catch (ObjectDisposedException) { }
            return; // the Finished callback emits "lost"
        }
        if (PendingReceive.TryRemove(id, out var token))
        {
            token.Cancel();
            Emit("lost", ("id", id), ("reason", "cancelled"));
        }
    }

    static void OnAnswer(JsonObject cmd)
    {
        string id = cmd["id"]?.GetValue<string>() ?? "";
        bool accept = cmd["accept"]?.GetValue<bool>() ?? false;

        if (!PendingReceive.Remove(id, out var token))
            return;
        if (!accept)
        {
            token.Cancel();
            Emit("lost", ("id", id), ("reason", "declined"));
            return;
        }

        _acceptedIds.Add(id);
        _receiving[id] = token;
        var streams = new Dictionary<uint, Stream>();
        var paths = new List<string>();
        try
        {
            string folder = _folder;
            if (string.IsNullOrEmpty(folder))
                folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            Directory.CreateDirectory(folder);

            foreach (var f in token.Files)
            {
                string path = UniquePath(folder, f.Name);
                streams[f.Id] = File.Create(path);
                paths.Add(path);
            }
            _receivePaths[id] = paths;
            token.Accept(streams.ToFrozenDictionary());
        }
        catch (Exception e)
        {
            _acceptedIds.Remove(id); // let Finished not emit a duplicate "lost"
            _receiving.TryRemove(id, out _);
            token.Cancel();
            foreach (var s in streams.Values)
                s.Dispose();
            foreach (var p in paths)
                try { File.Delete(p); } catch (Exception) { }
            _receivePaths.TryRemove(id, out _);
            if (e is ObjectDisposedException or IOException)
                Emit("lost", ("id", id), ("reason", "cancelled"));
            else
                Emit("lost", ("id", id), ("reason", e.Message));
        }
    }

    static string UniquePath(string folder, string name)
    {
        name = SanitizeFileName(name);
        string path = Path.Combine(folder, name);
        if (!File.Exists(path))
            return path;
        string stem = Path.GetFileNameWithoutExtension(name);
        string ext = Path.GetExtension(name);
        for (int n = 1; ; n++)
        {
            string candidate = Path.Combine(folder, $"{stem} ({n}){ext}");
            if (!File.Exists(candidate))
                return candidate;
        }
    }

    // Hardens the file name a nearby device sent us before it touches the disk:
    //  1. strips any directory / absolute path (path traversal),
    //  2. drops control, bidi-override (RLO) and zero-width characters that can
    //     make "photo[RLO]gpj.exe" look like "photo.jpg",
    //  3. neutralises the ".jpg.exe" double-extension disguise, while leaving a
    //     clearly-named executable such as "setup.exe" untouched.
    static string SanitizeFileName(string name)
    {
        string s = Path.GetFileName(name ?? "");
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (char.IsControl(c)) continue;
            if (c is '\u202A' or '\u202B' or '\u202C' or '\u202D' or '\u202E' or
                '\u200B' or '\u200C' or '\u200D' or '\u200E' or '\u200F' or '\uFEFF') continue;
            sb.Append(c);
        }
        s = sb.ToString().Trim();
        if (s.Length == 0 || s == "." || s == "..")
            s = "file";

        string ext = Path.GetExtension(s);
        if (IsDangerousExecutable(ext) && Path.HasExtension(Path.GetFileNameWithoutExtension(s)))
            s += ".txt"; // "photo.jpg.exe" -> "photo.jpg.exe.txt"
        return s;
    }

    static bool IsDangerousExecutable(string ext) => ext.ToLowerInvariant() switch
    {
        ".exe" or ".bat" or ".cmd" or ".com" or ".scr" or ".pif" or
        ".ps1" or ".vbs" or ".vbe" or ".js" or ".jse" or ".wsf" or ".wsh" or
        ".msi" or ".msp" or ".lnk" or ".reg" => true,
        _ => false,
    };

    static void OnReply(JsonObject cmd)
    {
        int seq = cmd["seq"]?.GetValue<int>() ?? -1;
        if (Pending.Remove(seq, out var tcs))
            tcs.TrySetResult(cmd);
        else if (cmd["ok"]?.GetValue<bool>() == false)
            Log($"call {seq} refused: {cmd["error"]?.GetValue<string>()}");
    }

    static int SelfTest()
    {
        var mac = PhysicalAddress.Parse("00-11-22-33-44-55");
        var beacon = new BLeBeacon(DeviceType.WindowsLaptop, mac, "MY-PC");
        byte[] data = beacon.ToArray();
        if (!BLeBeacon.TryParse(data, out var parsed))
        { Console.Error.WriteLine("selftest: beacon parse failed"); return 1; }
        if (parsed.DeviceType != DeviceType.WindowsLaptop)
        { Console.Error.WriteLine("selftest: device type mismatch"); return 1; }
        if (parsed.DeviceName != "MY-PC")
        { Console.Error.WriteLine($"selftest: name round-trip failed, got '{parsed.DeviceName}'"); return 1; }

        // Non-ASCII name must also round-trip (this was the original bug).
        var cnBeacon = new BLeBeacon(DeviceType.WindowsLaptop, mac, "测试电脑");
        if (!BLeBeacon.TryParse(cnBeacon.ToArray(), out var cnParsed) || cnParsed.DeviceName != "测试电脑")
        { Console.Error.WriteLine($"selftest: non-ASCII name round-trip failed, got '{cnParsed?.DeviceName}'"); return 1; }

        byte[] mine = NekodropBluetoothHandler.BuildBeacon(beacon);
        if (mine[3] != 9 || data[3] != 10)
        { Console.Error.WriteLine($"selftest: device-status mismatch (mine={mine[3]}, ref={data[3]})"); return 1; }
        Console.WriteLine("windows-nearby selftest: ok (name round-trip, deviceStatus: " + mine[3] + ")");
        return 0;
    }

    // ---- RFCOMM bridge ----
    sealed class RfcommRouter
    {
        readonly Dictionary<int, RfcommStream> _conns = new();
        readonly Dictionary<int, Action<CdpSocket>?> _servers = new();

        public RfcommStream AddConnection(int conn)
        {
            var stream = new RfcommStream(conn, this);
            lock (_conns) _conns[conn] = stream;
            return stream;
        }

        public async Task SendAsync(int conn, string hex, CancellationToken ct)
            => await CallAsync("rfcomm_send", ct, ("conn", conn), ("data", hex));

        public void Close(int conn)
        {
            lock (_conns) _conns.Remove(conn);
            _ = CallAsync("rfcomm_close", CancellationToken.None, ("conn", conn));
        }

        public void SetServerHandler(int server, Action<CdpSocket>? handler)
        {
            lock (_servers) _servers[server] = handler;
        }

        public void ClearServerHandler(int server)
        {
            lock (_servers) _servers.Remove(server);
        }

        public void OnData(int conn, string hex)
        {
            RfcommStream? stream;
            lock (_conns) _conns.TryGetValue(conn, out stream);
            if (stream is null || hex.Length == 0)
                return;
            byte[] data;
            try { data = Convert.FromHexString(hex); } catch { return; }
            Log($"rfcomm_data conn={conn} bytes={data.Length}");
            stream.FeedInput(data);
        }

        public void OnOpened(int server, int conn, string address)
        {
            Action<CdpSocket>? handler;
            lock (_servers) _servers.TryGetValue(server, out handler);
            if (handler is null)
                return;
            var stream = AddConnection(conn);
            handler(new CdpSocket
            {
                Endpoint = new EndpointInfo(CdpTransportType.Rfcomm, address, Constants.RfcommServiceId),
                InputStream = stream,
                OutputStream = stream,
                Close = () => stream.Close()
            });
        }

        public void OnClosed(int conn)
        {
            Log($"rfcomm_closed conn={conn}");
            RfcommStream? stream;
            lock (_conns) _conns.TryGetValue(conn, out stream);
            stream?.MarkClosed();
        }
    }

    sealed class RfcommStream : Stream
    {
        readonly int _conn;
        readonly RfcommRouter _router;
        readonly Queue<byte> _buf = new();
        readonly SemaphoreSlim _sig = new(0, 1);
        bool _closed = false;
        readonly object _lock = new();

        public RfcommStream(int conn, RfcommRouter router)
        {
            _conn = conn;
            _router = router;
        }

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            while (true)
            {
                lock (_lock)
                {
                    if (_buf.Count > 0)
                    {
                        int n = Math.Min(count, _buf.Count);
                        for (int i = 0; i < n; i++)
                            buffer[offset + i] = _buf.Dequeue();
                        return n;
                    }
                    if (_closed)
                        return 0;
                }
                _sig.Wait();
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
            => WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            Log($"rfcomm_send conn={_conn} bytes={count}");
            int sent = 0;
            while (sent < count)
            {
                int chunk = Math.Min(count - sent, MaxRfcommChunk);
                await _router.SendAsync(_conn, Convert.ToHexString(buffer.AsSpan(offset + sent, chunk)), ct);
                sent += chunk;
            }
        }

        public void FeedInput(ReadOnlySpan<byte> data)
        {
            lock (_lock)
                foreach (var b in data)
                    _buf.Enqueue(b);
            try { _sig.Release(); } catch (SemaphoreFullException) { }
        }

        public void MarkClosed()
        {
            lock (_lock) _closed = true;
            try { _sig.Release(); } catch (SemaphoreFullException) { }
        }

        public override void Close()
        {
            MarkClosed();
            _router.Close(_conn);
            base.Close();
        }
    }

    // ---- handlers ----
    sealed class NekodropBluetoothHandler : IBluetoothHandler
    {
        ScanOptions? _scanOptions;
        public RfcommRouter Router { get; } = new();
        public PhysicalAddress MacAddress { get; set; } = PhysicalAddress.None;

        public async Task ScanBLeAsync(ScanOptions scanOptions, CancellationToken ct)
        {
            _scanOptions = scanOptions;
            var reply = await CallAsync("ble_scan", ct, ("on", true), ("active", true));
            Log($"ble_scan reply ok={reply["ok"]?.GetValue<bool>()} err={reply["error"]?.GetValue<string>()}");
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { }
            finally
            {
                _scanOptions = null;
                _ = CallAsync("ble_scan", CancellationToken.None, ("on", false));
            }
        }

        public void OnBleAdvertisement(JsonObject ble)
        {
            var address = ble["address"]?.GetValue<string>() ?? "?";
            var manufacturer = ble["manufacturer"] as JsonObject;
            string? hex = null;
            if (manufacturer is not null)
            {
                foreach (var kv in manufacturer)
                {
                    if (NormalizeCompanyId(kv.Key) == MicrosoftCompanyId)
                    { hex = kv.Value?.GetValue<string>(); break; }
                }
            }
            if (hex is null)
                return;
            byte[] data;
            try { data = Convert.FromHexString(hex); } catch { return; }
            if (!BLeBeacon.TryParse(data, out var beacon))
                return;
            if (MacAddress != PhysicalAddress.None && beacon.MacAddress.Equals(MacAddress))
                return; // our own beacon (self-discovery)
            double rssi = ble["rssi"]?.GetValue<double>() ?? double.NegativeInfinity;
            _scanOptions?.OnDeviceDiscovered?.Invoke(beacon, rssi);
        }

        static string NormalizeCompanyId(string s)
        {
            s = (s ?? "").Trim().ToLowerInvariant();
            if (s.StartsWith("0x"))
                s = s[2..];
            return s.PadLeft(4, '0');
        }

        public async Task AdvertiseBLeBeaconAsync(AdvertiseOptions options, CancellationToken ct = default)
        {
            byte[] data = BuildBeacon(options.BeaconData);
            var reply = await CallAsync("ble_advertise", ct, ("on", true), ("company", options.ManufacturerId), ("data", Convert.ToHexString(data)));
            Log($"ble_advertise reply ok={reply["ok"]?.GetValue<bool>()} err={reply["error"]?.GetValue<string>()}");
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { }
            _ = CallAsync("ble_advertise", CancellationToken.None, ("on", false));
        }

        /// <summary>
        /// Same layout as BLeBeacon.ToArray(), except the device-status byte uses
        /// RemoteSessionsHosted (1) instead of the Android app's
        /// RemoteSessionsNotHosted (2), so a real Windows PC treats this device
        /// as a host that accepts incoming NearShare.
        /// </summary>
        internal static byte[] BuildBeacon(BLeBeacon beacon)
        {
            byte[] mac = beacon.MacAddress.GetAddressBytes();
            byte[] name = Encoding.UTF8.GetBytes(beacon.DeviceName);
            if (name.Length > 17)
            {
                int cut = 17;
                while (cut > 0 && (name[cut - 1] & 0xC0) == 0x80)
                    cut--; // back up over UTF-8 continuation bytes
                name = name[..cut];
            }
            byte[] data = new byte[10 + name.Length];
            data[0] = 1;            // ScenarioType.Bluetooth
            data[1] = (byte)beacon.DeviceType;
            data[2] = 0x21;         // BLeBeaconVersion(1)<<5 | BeaconFlags.Public(1)
            data[3] = 9;            // RemoteSessionsHosted(1) | NearShareAuthPolicyPermissive(8)
            Array.Copy(mac, 0, data, 4, 6);
            Array.Copy(name, 0, data, 10, name.Length);
            return data;
        }

        public async Task<CdpSocket> ConnectRfcommAsync(EndpointInfo endpoint, RfcommOptions options, CancellationToken ct = default)
        {
            var reply = await CallAsync("rfcomm_connect", ct, ("address", endpoint.Address), ("service", endpoint.Service));
            int conn = reply["conn"]?.GetValue<int>() ?? throw new InvalidOperationException("no conn in rfcomm_connect reply");
            var stream = Router.AddConnection(conn);
            return new CdpSocket
            {
                Endpoint = endpoint,
                InputStream = stream,
                OutputStream = stream,
                Close = () => stream.Close()
            };
        }

        public async Task ListenRfcommAsync(RfcommOptions options, CancellationToken ct = default)
        {
            var reply = await CallAsync("rfcomm_listen", ct,
                ("service", options.ServiceId ?? ""),
                ("name", options.ServiceName ?? "nekodrop"));
            Log($"rfcomm_listen reply ok={reply["ok"]?.GetValue<bool>()} err={reply["error"]?.GetValue<string>()}");
            int server = reply["server"]?.GetValue<int>() ?? throw new InvalidOperationException("no server in rfcomm_listen reply");
            Router.SetServerHandler(server, options.SocketConnected);
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { }
            finally
            {
                Router.ClearServerHandler(server);
                _ = CallAsync("rfcomm_close", CancellationToken.None, ("server", server));
            }
        }
    }

    sealed class NekodropNetworkHandler : INetworkHandler
    {
        readonly string _address;
        public NekodropNetworkHandler(string address) => _address = address;
        public IPAddress GetLocalIp()
        {
            if (!string.IsNullOrEmpty(_address) && IPAddress.TryParse(_address, out var ip))
                return ip;
            return INetworkHandler.GetLocalIpDefault();
        }
    }

    sealed class StderrLoggerFactory : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => new StderrLogger(categoryName);
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }

        sealed class StderrLogger(string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var text = formatter(state, exception);
                if (exception is not null)
                    text += $" | {exception.GetType().Name}: {exception.Message}";
                Console.Error.WriteLine($"[cdp:{category}] {text}");

                if (exception is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse }
                    && Interlocked.Exchange(ref _notifiedPortConflict, 1) == 0)
                {
                    _ = CallAsync("notify", CancellationToken.None,
                        ("title", "Windows 就近共享"),
                        ("text", "端口 5040/5050 被占用：系统「就近共享」(CDPSvc) 仍在运行。请运行「停用CDPSvc」脚本后重新开启检测。"));
                }
            }
        }
    }
}
