using System.Text.Json;
using VirtualSerial;
using VirtualSerial.Devices;
using VirtualSerial.Monitoring;
using VirtualSerial.Protocol;

return await Cli.RunAsync(args);

internal static class Cli
{
    private const string Usage = """
        vsp - VirtualSerial command line

        Usage: vsp [--pipe <name>] <command> [arguments]

        Commands:
          status                         Service, driver and device summary
          types [type]                   List device types, or show the settings of one type
          list                           List devices
          show <device>                  Show one device in detail
          ports                          List COM ports on this computer
          cleanup                        Remove left-over virtual ports that no device owns
          create <type> [key=value ...]  Create a device and start it
                 [--name <name>] [--stopped]
          edit <device> [key=value ...]  Change settings (restarts the device)
                 [--name <name>]
          delete <device>                Remove a device (and its virtual ports)
          start <device>                 Start a device
          stop <device>                  Stop a device
          monitor [device ...]           Show live traffic (Ctrl+C to quit)
                 [--hex | --ascii] [--no-data] [--log <file>]
          send <device> <text>           Send text into a running device (\r \n \xNN escapes)
                 [--to <endpoint>] [--hex]   --hex: text is hex bytes, e.g. "01 03 00 00"
          export <file>                  Save the device list as JSON
          import <file> [--replace]      Load devices from JSON
          run [--config <file>]          Run the engine in this console instead of the service

        <device> is a device id or name.

        Examples:
          vsp create pair portA=COM10 portB=COM11
          vsp create tcpserver port=COM12 listenPort=5000 protocol=rfc2217
          vsp create tcpserver port=COM3 portMode=existing portBaud=115200 listenPort=4001
          vsp create tcpclient port=COM13 host=192.168.1.50 remotePort=4001
          vsp create splitter source=COM3 sourceBaud=9600 ports=COM20,COM21
          vsp create mapper port=COM30 target=COM3
          vsp create hub "endpoints=COM10;COM11;COM12;tcpserver 5000"
          vsp send "Pair COM10 <-> COM11" --to COM10 "hello\r\n"
          vsp monitor "Pair COM10 <-> COM11"
        """;

    public static async Task<int> RunAsync(string[] argv)
    {
        var args = argv.ToList();
        var pipe = TakeOption(args, "--pipe") ?? ControlProtocol.PipeName;
        if (args.Count == 0 || args[0] is "-h" or "--help" or "help" or "/?")
        {
            Console.WriteLine(Usage);
            return 0;
        }
        var command = args[0].ToLowerInvariant();
        args.RemoveAt(0);

        try
        {
            if (command == "run") return await RunEngineAsync(args, pipe);
            if (command == "types" && args.Count > 0) { ShowType(DeviceTypes.Get(args[0]).Descriptor); return 0; }
            if (command == "types") { ListTypes(DeviceTypes.All.Select(t => t.Descriptor)); return 0; }

            await using var client = await ControlClient.ConnectAsync(pipe);
            switch (command)
            {
                case "status": await StatusAsync(client); break;
                case "list": PrintDevices(await client.ListDevicesAsync()); break;
                case "show": PrintDevice(await FindAsync(client, Arg(args, 0, "device"))); break;
                case "ports": await PortsAsync(client); break;
                case "cleanup": await CleanupAsync(client); break;
                case "send": await SendAsync(client, args); break;
                case "create": await CreateAsync(client, args); break;
                case "edit": await EditAsync(client, args); break;
                case "delete":
                {
                    var d = await FindAsync(client, Arg(args, 0, "device"));
                    await client.DeleteDeviceAsync(d.Config.Id);
                    Console.WriteLine($"Deleted {d.Config.Name}");
                    break;
                }
                case "start": PrintDevice(await client.StartDeviceAsync((await FindAsync(client, Arg(args, 0, "device"))).Config.Id)); break;
                case "stop": PrintDevice(await client.StopDeviceAsync((await FindAsync(client, Arg(args, 0, "device"))).Config.Id)); break;
                case "monitor": await MonitorAsync(client, args); break;
                case "export":
                {
                    var file = Arg(args, 0, "file");
                    var list = await client.ExportConfigAsync();
                    await File.WriteAllTextAsync(file, JsonSerializer.Serialize(list, new JsonSerializerOptions(ControlProtocol.Json) { WriteIndented = true }));
                    Console.WriteLine($"Exported {list.Count} device(s) to {file}");
                    break;
                }
                case "import":
                {
                    bool replace = TakeFlag(args, "--replace");
                    var file = Arg(args, 0, "file");
                    var list = JsonSerializer.Deserialize<List<DeviceConfig>>(await File.ReadAllTextAsync(file), ControlProtocol.Json) ?? [];
                    await client.ImportConfigAsync(list, replace);
                    Console.WriteLine($"Imported {list.Count} device(s)");
                    break;
                }
                default:
                    Console.Error.WriteLine($"Unknown command '{command}'. Run 'vsp help'.");
                    return 2;
            }
            return 0;
        }
        catch (Exception ex) when (ex is ControlException or ArgumentException or TimeoutException or UnauthorizedAccessException
                                       or IOException or KeyNotFoundException or JsonException)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }

    // ------------------------------------------------------------------ commands

    private static async Task StatusAsync(ControlClient c)
    {
        var info = await c.GetInfoAsync();
        var devices = await c.ListDevicesAsync();
        Console.WriteLine($"Service      : running (v{info.Version})");
        Console.WriteLine($"Administrator: {(info.IsAdministrator ? "yes" : "no - virtual ports cannot be created")}");
        Console.WriteLine($"Driver       : {(info.DriverStaged ? "installed" : "NOT installed - run scripts\\install-driver.ps1")}");
        Console.WriteLine($"Config       : {info.ConfigPath}");
        Console.WriteLine($"Devices      : {devices.Count} ({devices.Count(d => d.State == "Running")} running, {devices.Count(d => d.State == "Error")} with errors)");
    }

    private static async Task PortsAsync(ControlClient c)
    {
        var ports = await c.ListPortsAsync();
        foreach (var p in ports)
        {
            Console.WriteLine($"{p.Name,-8} {p.Kind,-8} {p.Description}");
        }
    }

    private static async Task CleanupAsync(ControlClient c)
    {
        var results = await c.CleanupPortsAsync();
        if (results.Count == 0) Console.WriteLine("No left-over virtual ports.");
        foreach (var r in results)
            Console.WriteLine(r.Result switch
            {
                "removed" => $"{r.PortName,-8} removed",
                "inUse" => $"{r.PortName,-8} not removed: {r.Detail}. Close the application using it; it is retried automatically.",
                _ => $"{r.PortName,-8} failed: {r.Detail}",
            });
    }

    private static async Task SendAsync(ControlClient c, List<string> args)
    {
        var to = TakeOption(args, "--to");
        bool hex = TakeFlag(args, "--hex");
        var device = await FindAsync(c, Arg(args, 0, "device"));
        var text = string.Join(" ", args.Skip(1));
        if (text.Length == 0) throw new ArgumentException("Nothing to send");
        var data = hex ? Convert.FromHexString(new string(text.Where(Uri.IsHexDigit).ToArray())) : Unescape(text);
        await c.SendDataAsync(device.Config.Id, to, data);
        Console.WriteLine($"Sent {data.Length} byte(s) to {to ?? device.Endpoints.FirstOrDefault()?.Name ?? device.Config.Name}");
    }

    internal static byte[] Unescape(string s)
    {
        var bytes = new List<byte>();
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                char n = s[++i];
                switch (n)
                {
                    case 'r': bytes.Add(13); continue;
                    case 'n': bytes.Add(10); continue;
                    case 't': bytes.Add(9); continue;
                    case '0': bytes.Add(0); continue;
                    case '\\': bytes.Add((byte)'\\'); continue;
                    case 'x' when i + 2 < s.Length && Uri.IsHexDigit(s[i + 1]) && Uri.IsHexDigit(s[i + 2]):
                        bytes.Add(Convert.ToByte(s.Substring(i + 1, 2), 16)); i += 2; continue;
                    default: bytes.Add((byte)'\\'); i--; continue;
                }
            }
            bytes.AddRange(System.Text.Encoding.UTF8.GetBytes(s[i].ToString()));
        }
        return bytes.ToArray();
    }

    private static async Task CreateAsync(ControlClient c, List<string> args)
    {
        var name = TakeOption(args, "--name");
        bool stopped = TakeFlag(args, "--stopped");
        var type = DeviceTypes.Get(Arg(args, 0, "type")).Descriptor;
        var cfg = new DeviceConfig { Type = type.Id, Name = name ?? "", Enabled = !stopped };
        foreach (var kv in args.Skip(1)) SetKeyValue(cfg, type, kv);
        var info = await c.CreateDeviceAsync(cfg, start: !stopped);
        PrintDevice(info);
    }

    private static async Task EditAsync(ControlClient c, List<string> args)
    {
        var name = TakeOption(args, "--name");
        var d = await FindAsync(c, Arg(args, 0, "device"));
        var cfg = d.Config;
        var type = (await c.ListTypesAsync()).First(t => t.Id == cfg.Type);
        if (name is not null) cfg.Name = name;
        foreach (var kv in args.Skip(1)) SetKeyValue(cfg, type, kv);
        PrintDevice(await c.UpdateDeviceAsync(cfg));
    }

    private static void SetKeyValue(DeviceConfig cfg, DeviceTypeDescriptor type, string kv)
    {
        int eq = kv.IndexOf('=');
        if (eq <= 0) throw new ArgumentException($"Expected key=value, got '{kv}'");
        var key = kv[..eq];
        var field = type.Fields.FirstOrDefault(f => f.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ArgumentException($"'{key}' is not a setting of {type.Id}. Run 'vsp types {type.Id}'.");
        cfg.Settings[field.Key] = kv[(eq + 1)..];
    }

    private static async Task MonitorAsync(ControlClient c, List<string> args)
    {
        bool hexOnly = TakeFlag(args, "--hex");
        bool asciiOnly = TakeFlag(args, "--ascii");
        bool noData = TakeFlag(args, "--no-data");
        var logPath = TakeOption(args, "--log");
        var ids = new List<string>();
        foreach (var a in args) ids.Add((await FindAsync(c, a)).Config.Id);

        using var log = logPath is null ? null : new MonitorLogWriter(logPath);
        var done = new TaskCompletionSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.TrySetResult(); };
        c.Disconnected += () => done.TrySetResult();
        var consoleLock = new object();
        c.MonitorEvent += dto =>
        {
            var e = dto.ToEvent();
            log?.Write(e);
            if (noData && e.Kind == MonitorKind.Data) return;
            lock (consoleLock) Print(e, hexOnly, asciiOnly);
        };
        await c.SubscribeAsync(new SubscribeParams { Monitor = true, DeviceIds = ids });
        Console.WriteLine(ids.Count == 0 ? "Monitoring all devices. Ctrl+C to stop." : "Monitoring. Ctrl+C to stop.");
        await done.Task;
    }

    private static readonly ConsoleColor[] s_palette = [ConsoleColor.Cyan, ConsoleColor.Yellow, ConsoleColor.Green, ConsoleColor.Magenta, ConsoleColor.Blue];
    private static readonly Dictionary<string, ConsoleColor> s_colors = new();

    private static void Print(MonitorEvent e, bool hexOnly, bool asciiOnly)
    {
        var t = e.Time.ToLocalTime().ToString("HH:mm:ss.fff");
        var old = Console.ForegroundColor;
        switch (e.Kind)
        {
            case MonitorKind.Data:
                if (!s_colors.TryGetValue(e.Source, out var col)) s_colors[e.Source] = col = s_palette[s_colors.Count % s_palette.Length];
                Console.ForegroundColor = col;
                var body = hexOnly ? MonitorEvent.Hex(e.Data!) : asciiOnly ? MonitorEvent.Ascii(e.Data!)
                    : $"{MonitorEvent.Hex(e.Data!)}  |{MonitorEvent.Ascii(e.Data!)}|";
                Console.WriteLine($"{t} {e.Source} -> {e.Target} [{e.Data!.Length}] {body}");
                break;
            case MonitorKind.Error:
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"{t} {e.DeviceName}: {e.Source}: {e.Text}");
                break;
            default:
                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.WriteLine($"{t} {e.DeviceName}: {e.Kind.ToString().ToLowerInvariant()} {e.Source}: {e.Text}");
                break;
        }
        Console.ForegroundColor = old;
    }

    private static async Task<int> RunEngineAsync(List<string> args, string pipe)
    {
        var config = TakeOption(args, "--config") ?? EngineOptions.DefaultConfigPath;
        await using var engine = new Engine(new EngineOptions { ConfigPath = config });
        engine.Monitor.Event += e => { if (e.Kind != MonitorKind.Data) Console.WriteLine(e.Format()); };
        await using var server = new ControlServer(engine, pipeName: pipe);
        server.Start();
        await engine.LoadAsync();
        Console.WriteLine($"Engine running ({engine.Devices.Count} devices, config {config}). Ctrl+C to stop.");
        if (!VirtualSerial.Ports.VirtualPortManager.IsAdministrator())
            Console.WriteLine("Note: not elevated - virtual ports cannot be created.");
        var done = new TaskCompletionSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.TrySetResult(); };
        await done.Task;
        Console.WriteLine("Stopping...");
        return 0;
    }

    // ------------------------------------------------------------------ output

    private static void ListTypes(IEnumerable<DeviceTypeDescriptor> types)
    {
        foreach (var t in types)
        {
            Console.WriteLine($"{t.Id,-11} {t.DisplayName}");
            Console.WriteLine($"{"",-11} {t.Description}");
        }
        Console.WriteLine();
        Console.WriteLine("Run 'vsp types <type>' to see its settings.");
    }

    private static void ShowType(DeviceTypeDescriptor t)
    {
        Console.WriteLine($"{t.DisplayName} ({t.Id})");
        Console.WriteLine(t.Description);
        Console.WriteLine();
        foreach (var f in t.Fields)
        {
            var extra = new List<string>();
            if (f.Required) extra.Add("required");
            if (f.Default.Length > 0) extra.Add($"default {f.Default}");
            if (f.Choices is { } ch) extra.Add(string.Join("|", ch));
            if (f.VisibleWhen is { } w) extra.Add($"when {w}");
            Console.WriteLine($"  {f.Key,-18} {f.Label}{(extra.Count > 0 ? $"  ({string.Join("; ", extra)})" : "")}");
            if (f.Help.Length > 0) Console.WriteLine($"  {"",-18} {f.Help}");
        }
    }

    private static void PrintDevices(List<DeviceInfo> devices)
    {
        if (devices.Count == 0) { Console.WriteLine("No devices. Create one with 'vsp create'."); return; }
        Console.WriteLine($"{"ID",-9} {"STATE",-8} {"TYPE",-10} {"NAME",-30} DETAILS");
        foreach (var d in devices)
        {
            Console.WriteLine($"{d.Config.Id,-9} {d.State,-8} {d.Config.Type,-10} {Trim(d.Config.Name, 30),-30} {d.Summary}");
            if (d.Error is not null) Console.WriteLine($"{"",-9} error: {d.Error}");
        }
    }

    private static void PrintDevice(DeviceInfo d)
    {
        Console.WriteLine($"{d.Config.Name} [{d.Config.Id}] {d.Config.Type}: {d.State}");
        Console.WriteLine($"  {d.Summary}");
        if (d.Error is not null) Console.WriteLine($"  error: {d.Error}");
        foreach (var kv in d.Config.Settings.OrderBy(k => k.Key)) Console.WriteLine($"  {kv.Key} = {kv.Value}");
        if (d.State == "Running")
        {
            Console.WriteLine($"  bytes: {d.BytesFromPrimary} from / {d.BytesToPrimary} to {d.Endpoints.FirstOrDefault()?.Name}");
            foreach (var e in d.Endpoints)
                Console.WriteLine($"  - {e.Name} ({e.Kind}) {(e.Active ? "active" : "idle")} lines={e.Lines}{(e.Settings is null ? "" : $" {e.Settings}")}");
        }
    }

    private static string Trim(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "~";

    // ------------------------------------------------------------------ args

    private static async Task<DeviceInfo> FindAsync(ControlClient c, string key)
    {
        var all = await c.ListDevicesAsync();
        return all.FirstOrDefault(d => d.Config.Id.Equals(key, StringComparison.OrdinalIgnoreCase))
               ?? all.FirstOrDefault(d => d.Config.Name.Equals(key, StringComparison.OrdinalIgnoreCase))
               ?? throw new KeyNotFoundException($"No device '{key}'. Run 'vsp list'.");
    }

    private static string Arg(List<string> args, int index, string what) =>
        index < args.Count ? args[index] : throw new ArgumentException($"Missing <{what}>. Run 'vsp help'.");

    private static string? TakeOption(List<string> args, string name)
    {
        int i = args.FindIndex(a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (i < 0) return null;
        if (i + 1 >= args.Count) throw new ArgumentException($"{name} needs a value");
        var v = args[i + 1];
        args.RemoveRange(i, 2);
        return v;
    }

    private static bool TakeFlag(List<string> args, string name)
    {
        int i = args.FindIndex(a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (i < 0) return false;
        args.RemoveAt(i);
        return true;
    }
}
