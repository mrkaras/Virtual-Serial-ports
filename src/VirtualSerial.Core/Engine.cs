using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VirtualSerial.Devices;
using VirtualSerial.Monitoring;
using VirtualSerial.Ports;
using VirtualSerial.Protocol;

namespace VirtualSerial;

public sealed class EngineOptions
{
    /// <summary>JSON file holding the device list. Null keeps devices in memory only.</summary>
    public string? ConfigPath { get; init; } = DefaultConfigPath;

    /// <summary>Remove leftover virtual port device nodes that no configured device owns (needs admin).</summary>
    public bool CleanupStalePorts { get; init; } = true;

    public Func<string, Endpoints.Endpoint>? MemoryPorts { get; init; }

    public static string DefaultConfigPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "VirtualSerial", "devices.json");
}

/// <summary>Owns the configured devices, persists them, and publishes monitor events.</summary>
public sealed class Engine : IAsyncDisposable
{
    private readonly EngineOptions _options;
    private readonly ILogger _log;
    private readonly DeviceContext _context;
    private readonly List<Device> _devices = new();
    private readonly SemaphoreSlim _lock = new(1, 1);

    public Engine(EngineOptions? options = null, ILogger? logger = null)
    {
        _options = options ?? new EngineOptions();
        _log = logger ?? NullLogger.Instance;
        Ports = new VirtualPortManager();
        _context = new DeviceContext { Ports = Ports, MemoryPorts = _options.MemoryPorts };
    }

    public MonitorHub Monitor { get; } = new();
    public VirtualPortManager Ports { get; }
    public string? ConfigPath => _options.ConfigPath;

    public event Action<DeviceInfo>? DeviceChanged;
    public event Action<string>? DeviceRemoved;

    public IReadOnlyList<Device> Devices
    {
        get { lock (_devices) return _devices.ToList(); }
    }

    public Device? Find(string idOrName)
    {
        lock (_devices)
            return _devices.FirstOrDefault(d => d.Config.Id.Equals(idOrName, StringComparison.OrdinalIgnoreCase))
                   ?? _devices.FirstOrDefault(d => d.Config.Name.Equals(idOrName, StringComparison.OrdinalIgnoreCase));
    }

    private Device Get(string id) => Find(id) ?? throw new KeyNotFoundException($"No device '{id}'");

    public HostInfo GetHostInfo() => new()
    {
        Version = typeof(Engine).Assembly.GetName().Version?.ToString() ?? "",
        IsAdministrator = VirtualPortManager.IsAdministrator(),
        DriverStaged = VirtualPortManager.IsDriverStaged(),
        ConfigPath = _options.ConfigPath ?? "(memory)",
        DeviceCount = Devices.Count,
    };

    /// <summary>Loads the configuration file and starts enabled devices.</summary>
    public async Task LoadAsync(CancellationToken ct = default)
    {
        var configs = ReadConfigFile();
        if (_options.CleanupStalePorts && VirtualPortManager.IsAdministrator())
        {
            try
            {
                var keep = configs.Where(c => c.Enabled).SelectMany(SafeVirtualPorts);
                await Task.Run(() => Ports.RemoveAllExcept(keep), ct).ConfigureAwait(false);
            }
            catch (Exception ex) { _log.LogWarning(ex, "Cleaning up stale virtual ports failed"); }
        }
        foreach (var cfg in configs)
        {
            try
            {
                var d = AddDevice(cfg);
                if (cfg.Enabled) await StartQuietlyAsync(d, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Device {Name} ({Id}) could not be loaded", cfg.Name, cfg.Id);
            }
        }
        ScheduleCleanup(TimeSpan.FromSeconds(5));
    }

    private static IEnumerable<string> SafeVirtualPorts(DeviceConfig c)
    {
        try { return DeviceTypes.Get(c.Type).VirtualPorts(c).ToList(); }
        catch { return []; }
    }

    private async Task StartQuietlyAsync(Device d, CancellationToken ct)
    {
        try { await d.StartAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) { _log.LogError("Device {Name} failed to start: {Message}", d.Config.Name, ex.Message); }
    }

    private Device AddDevice(DeviceConfig cfg)
    {
        var d = new Device(cfg, _context, Monitor);
        d.Changed += dev => DeviceChanged?.Invoke(dev.GetInfo());
        lock (_devices) _devices.Add(d);
        return d;
    }

    public async Task<DeviceInfo> CreateAsync(DeviceConfig cfg, bool start = true, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        Device d;
        try
        {
            cfg = Normalize(cfg.Clone(), isNew: true);
            Validate(cfg, ignoreId: null);
            d = AddDevice(cfg);
            Save();
        }
        finally
        {
            _lock.Release();
        }
        DeviceChanged?.Invoke(d.GetInfo());
        if (start && cfg.Enabled) await d.StartAsync(ct).ConfigureAwait(false);
        return d.GetInfo();
    }

    public async Task<DeviceInfo> UpdateAsync(DeviceConfig cfg, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        Device d;
        try
        {
            d = Get(cfg.Id);
            cfg = Normalize(cfg.Clone(), isNew: false);
            Validate(cfg, ignoreId: d.Config.Id);
            await d.StopAsync().ConfigureAwait(false);
            d.Reconfigure(cfg);
            Save();
            ScheduleCleanup(TimeSpan.FromSeconds(1));
        }
        finally
        {
            _lock.Release();
        }
        if (cfg.Enabled) await d.StartAsync(ct).ConfigureAwait(false);
        else DeviceChanged?.Invoke(d.GetInfo());
        return d.GetInfo();
    }

    public async Task DeleteAsync(string id)
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            var d = Get(id);
            await d.StopAsync().ConfigureAwait(false);
            lock (_devices) _devices.Remove(d);
            Save();
            ScheduleCleanup(TimeSpan.FromSeconds(1));
            DeviceRemoved?.Invoke(d.Config.Id);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<DeviceInfo> StartDeviceAsync(string id, CancellationToken ct = default)
    {
        var d = Get(id);
        if (!d.Config.Enabled)
        {
            d.Config.Enabled = true;
            Save();
        }
        await d.StartAsync(ct).ConfigureAwait(false);
        return d.GetInfo();
    }

    public async Task<DeviceInfo> StopDeviceAsync(string id)
    {
        var d = Get(id);
        await d.StopAsync().ConfigureAwait(false);
        if (d.Config.Enabled)
        {
            d.Config.Enabled = false;
            Save();
        }
        ScheduleCleanup(TimeSpan.FromSeconds(1));
        return d.GetInfo();
    }

    // ------------------------------------------------------------------ virtual port housekeeping

    private Timer? _cleanupTimer;
    private int _cleanupRunning;

    /// <summary>Ports that must not be removed: those of enabled devices and of devices still running.</summary>
    private HashSet<string> OwnedPorts()
    {
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in Devices)
            if (d.Config.Enabled || d.State is DeviceState.Running or DeviceState.Starting)
                foreach (var p in d.VirtualPorts) keep.Add(p);
        return keep;
    }

    /// <summary>
    /// Removes virtual ports that no device owns any more (device deleted, stopped, or renamed its ports).
    /// A port an application still has open is skipped and retried by the background check.
    /// </summary>
    public async Task<IReadOnlyList<PortCleanupInfo>> CleanupPortsAsync()
    {
        if (!VirtualPortManager.IsAdministrator())
            throw new UnauthorizedAccessException("Removing virtual ports needs the VirtualSerial service (or an elevated engine).");
        var results = await Task.Run(() =>
        {
            var r = Ports.RemoveAllExcept(OwnedPorts());
            VirtualPortManager.RemoveStaleSerialCommEntries();
            return r;
        }).ConfigureAwait(false);
        foreach (var r in results)
        {
            if (r.Result == PortRemoval.Removed) _log.LogInformation("Removed unused virtual port {Port}", r.PortName);
            else _log.LogInformation("Virtual port {Port} not removed yet: {Detail}", r.PortName, r.Detail);
        }
        return results.Select(r => new PortCleanupInfo
        {
            PortName = r.PortName,
            Result = r.Result switch { PortRemoval.Removed => "removed", PortRemoval.InUse => "inUse", _ => "failed" },
            Detail = r.Detail,
        }).ToList();
    }

    private void ScheduleCleanup(TimeSpan delay)
    {
        if (!_options.CleanupStalePorts || !VirtualPortManager.IsAdministrator()) return;
        _cleanupTimer ??= new Timer(_ => _ = BackgroundCleanupAsync(), null, Timeout.Infinite, Timeout.Infinite);
        _cleanupTimer.Change(delay, TimeSpan.FromSeconds(10));
    }

    private async Task BackgroundCleanupAsync()
    {
        if (Interlocked.Exchange(ref _cleanupRunning, 1) == 1) return;
        try
        {
            var keep = OwnedPorts();
            var stale = await Task.Run(() => Ports.List().Where(n => !keep.Contains(n.PortName)).ToList()).ConfigureAwait(false);
            if (stale.Count == 0)
            {
                _cleanupTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                return;
            }
            await CleanupPortsAsync().ConfigureAwait(false);
        }
        catch (Exception ex) { _log.LogDebug(ex, "Background port cleanup failed"); }
        finally { Interlocked.Exchange(ref _cleanupRunning, 0); }
    }

    /// <summary>Writes bytes to one endpoint of a running device, as if they came from the other side.</summary>
    public Task SendDataAsync(string id, string? endpoint, byte[] data, CancellationToken ct = default) =>
        Get(id).SendAsync(endpoint, data, ct);

    public IReadOnlyList<DeviceConfig> ExportConfig() => Devices.Select(d => d.Config.Clone()).ToList();

    public async Task ImportAsync(IEnumerable<DeviceConfig> configs, bool replace, CancellationToken ct = default)
    {
        if (replace)
            foreach (var d in Devices) await DeleteAsync(d.Config.Id).ConfigureAwait(false);
        foreach (var cfg in configs)
        {
            var c = cfg.Clone();
            if (Find(c.Id) is not null) c.Id = "";
            await CreateAsync(c, c.Enabled, ct).ConfigureAwait(false);
        }
    }

    public IReadOnlyList<PortInfo> ListPorts()
    {
        var owners = new Dictionary<string, Device>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in Devices)
            foreach (var p in d.VirtualPorts) owners.TryAdd(p, d);
        var nodes = new Dictionary<string, VirtualPortNode>(StringComparer.OrdinalIgnoreCase);
        try { foreach (var n in Ports.List()) nodes.TryAdd(n.PortName, n); } catch { /* SetupAPI unavailable */ }

        var result = new List<PortInfo>();
        void Add(string name)
        {
            if (result.Any(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) return;
            var info = new PortInfo { Name = name };
            if (owners.TryGetValue(name, out var owner))
            {
                info.Kind = "virtual";
                info.OwnerDeviceId = owner.Config.Id;
                info.OwnerDeviceName = owner.Config.Name;
                info.Description = $"virtual, {owner.Config.Name}";
            }
            else if (nodes.TryGetValue(name, out var node))
            {
                info.Kind = "stale";
                info.Description = node.Present ? "left-over virtual port (no device owns it)" : "left-over virtual port (not present)";
            }
            else
            {
                info.Kind = "system";
                info.Description = "existing port";
            }
            result.Add(info);
        }
        foreach (var name in VirtualPortManager.GetSystemPortNames()) Add(name);
        foreach (var name in owners.Keys) Add(name);
        foreach (var name in nodes.Keys) Add(name);
        return result.OrderBy(r => VirtualPortManager.PortSortKey(r.Name)).ThenBy(r => r.Name).ToList();
    }

    private DeviceConfig Normalize(DeviceConfig cfg, bool isNew)
    {
        var type = DeviceTypes.Get(cfg.Type);
        cfg.Type = type.Id;
        if (isNew && string.IsNullOrWhiteSpace(cfg.Id)) cfg.Id = Guid.NewGuid().ToString("N")[..8];
        foreach (var f in type.Descriptor.Fields)
            if (!cfg.Settings.ContainsKey(f.Key) && f.Default.Length > 0) cfg.Settings[f.Key] = f.Default;
        if (string.IsNullOrWhiteSpace(cfg.Name))
        {
            string summary;
            try { summary = type.Summarize(cfg); } catch { summary = cfg.Id; }
            cfg.Name = $"{type.Descriptor.DisplayName} {summary}";
        }
        return cfg;
    }

    private void Validate(DeviceConfig cfg, string? ignoreId)
    {
        var type = DeviceTypes.Get(cfg.Type);
        foreach (var f in type.Descriptor.Fields.Where(f => f.Required))
        {
            if (f.VisibleWhen is { } cond)
            {
                var parts = cond.Split('=');
                if (!cfg.Get(parts[0]).Equals(parts[1], StringComparison.OrdinalIgnoreCase)) continue;
            }
            cfg.Require(f.Key);
        }
        foreach (var f in type.Descriptor.Fields)
        {
            var v = cfg.Get(f.Key);
            if (v.Length == 0) continue;
            if (f.Kind == FieldKind.Number && !int.TryParse(v, out _)) throw new ArgumentException($"'{f.Label}' must be a number");
            if (f.Kind == FieldKind.Bool) cfg.GetBool(f.Key, false);
            if (f.Kind == FieldKind.EndpointList) EndpointSpec.ParseList(v);
            if (f.Kind == FieldKind.Choice && f.Choices is { } ch &&
                !ch.Contains(v, StringComparer.OrdinalIgnoreCase) && !(f.Key.EndsWith("Mode") && v.Equals("memory", StringComparison.OrdinalIgnoreCase)) &&
                !f.Key.EndsWith("Format"))
                throw new ArgumentException($"'{f.Label}' must be one of: {string.Join(", ", ch)}");
        }
        foreach (var f in type.Descriptor.Fields.Where(f => f.Key.EndsWith("Format")))
            if (cfg.Get(f.Key).Length > 0) SerialSettings_Validate(cfg.Get(f.Key), f.Label);

        var ports = type.VirtualPorts(cfg).ToList();
        var dup = ports.GroupBy(p => p, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (dup is not null) throw new ArgumentException($"{dup.Key} is used twice in this device");
        foreach (var other in Devices.Where(d => d.Config.Id != ignoreId && d.Config.Id != cfg.Id))
        {
            var clash = other.VirtualPorts.Intersect(ports, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
            if (clash is not null) throw new ArgumentException($"{clash} already belongs to device '{other.Config.Name}'");
        }
        if (ignoreId is null && Find(cfg.Id) is not null) throw new ArgumentException($"Device id '{cfg.Id}' already exists");
    }

    private static void SerialSettings_Validate(string format, string label)
    {
        try { Serial.SerialSettings.Parse("9600 " + format); }
        catch { throw new ArgumentException($"'{label}': '{format}' is not a data format like 8N1"); }
    }

    // ------------------------------------------------------------------ persistence

    private static readonly JsonSerializerOptions s_fileJson = new(ControlProtocol.Json) { WriteIndented = true };

    private sealed class ConfigFile
    {
        public int Version { get; set; } = 1;
        public List<DeviceConfig> Devices { get; set; } = new();
    }

    private List<DeviceConfig> ReadConfigFile()
    {
        var path = _options.ConfigPath;
        if (path is null || !File.Exists(path)) return new();
        try
        {
            var file = JsonSerializer.Deserialize<ConfigFile>(File.ReadAllText(path), s_fileJson);
            return file?.Devices.Select(d =>
            {
                d.Settings = new Dictionary<string, string>(d.Settings ?? new(), StringComparer.OrdinalIgnoreCase);
                return d;
            }).ToList() ?? new();
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Cannot read {Path}", path);
            return new();
        }
    }

    private void Save()
    {
        var path = _options.ConfigPath;
        if (path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var file = new ConfigFile { Devices = Devices.Select(d => d.Config).ToList() };
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(file, s_fileJson));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Cannot save {Path}", path);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cleanupTimer?.Dispose();
        foreach (var d in Devices)
        {
            try { await d.StopAsync().ConfigureAwait(false); }
            catch (Exception ex) { _log.LogWarning(ex, "Stopping {Name}", d.Config.Name); }
        }
    }
}
