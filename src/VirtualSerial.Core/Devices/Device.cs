using VirtualSerial.Endpoints;
using VirtualSerial.Monitoring;
using VirtualSerial.Protocol;
using VirtualSerial.Routing;

namespace VirtualSerial.Devices;

public enum DeviceState { Stopped, Starting, Running, Error }

/// <summary>A configured device and, while running, its endpoints and junction.</summary>
public sealed class Device
{
    private readonly DeviceContext _context;
    private readonly MonitorHub _monitor;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private DeviceLayout? _layout;
    private Junction? _junction;
    private MonitorLogWriter? _log;

    internal Device(DeviceConfig config, DeviceContext context, MonitorHub monitor)
    {
        Config = config;
        Type = DeviceTypes.Get(config.Type);
        _context = context;
        _monitor = monitor;
    }

    public DeviceConfig Config { get; internal set; }
    public DeviceType Type { get; private set; }
    public DeviceState State { get; private set; } = DeviceState.Stopped;
    public string? Error { get; private set; }
    public DateTime? StartedAt { get; private set; }

    public event Action<Device>? Changed;

    internal void Reconfigure(DeviceConfig config)
    {
        Config = config;
        Type = DeviceTypes.Get(config.Type);
    }

    public IReadOnlyList<string> VirtualPorts => Type.VirtualPorts(Config).Where(p => p.Length > 0).ToList();

    public async Task StartAsync(CancellationToken ct = default)
    {
        await _lifecycle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (State is DeviceState.Running or DeviceState.Starting) return;
            SetState(DeviceState.Starting, null);
            var opened = new List<Endpoint>();
            try
            {
                var logFile = Config.Get("logFile");
                if (logFile.Length > 0) _log = new MonitorLogWriter(Environment.ExpandEnvironmentVariables(logFile));

                _layout = Type.Build(Config, _context);
                foreach (var ep in _layout.Members.Prepend(_layout.Primary))
                {
                    await ep.OpenAsync(ct).ConfigureAwait(false);
                    opened.Add(ep);
                }
                _junction = new Junction(_layout.Primary, _layout.Members, _layout.Options, Publish);
                _junction.Faulted += OnFaulted;
                _junction.Start();
                StartedAt = DateTime.UtcNow;
                SetState(DeviceState.Running, null);
                Publish(MonitorKind.Info, _layout.Primary, null, null, $"started: {Type.Summarize(Config)}");
            }
            catch (Exception ex)
            {
                foreach (var ep in opened) { try { await ep.DisposeAsync().ConfigureAwait(false); } catch { } }
                if (_layout is not null)
                    foreach (var ep in _layout.Members.Prepend(_layout.Primary).Except(opened))
                        try { await ep.DisposeAsync().ConfigureAwait(false); } catch { }
                _layout = null;
                _log?.Dispose();
                _log = null;
                SetState(DeviceState.Error, ex.Message);
                PublishText(MonitorKind.Error, ex.Message);
                throw;
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            await TeardownAsync().ConfigureAwait(false);
            SetState(DeviceState.Stopped, null);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task TeardownAsync()
    {
        if (_junction is not null)
        {
            _junction.Faulted -= OnFaulted;
            await _junction.DisposeAsync().ConfigureAwait(false);
            _junction = null;
        }
        if (_layout is not null)
        {
            foreach (var ep in _layout.Members.Prepend(_layout.Primary))
            {
                try { await ep.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) { PublishText(MonitorKind.Error, $"closing {ep.Name}: {ex.Message}"); }
            }
            _layout = null;
        }
        if (State == DeviceState.Running) PublishText(MonitorKind.Info, "stopped");
        _log?.Dispose();
        _log = null;
        StartedAt = null;
    }

    private void OnFaulted(Exception ex)
    {
        _ = Task.Run(async () =>
        {
            await _lifecycle.WaitAsync().ConfigureAwait(false);
            try
            {
                await TeardownAsync().ConfigureAwait(false);
                SetState(DeviceState.Error, ex.Message);
            }
            finally
            {
                _lifecycle.Release();
            }
        });
    }

    /// <summary>
    /// Writes bytes to one endpoint (by name; null = the primary), as if they arrived from the rest of the
    /// device. Used by the monitor's terminal to talk to an application or a device directly.
    /// </summary>
    public async Task SendAsync(string? endpointName, byte[] data, CancellationToken ct = default)
    {
        var layout = _layout;
        if (layout is null || State != DeviceState.Running) throw new InvalidOperationException($"Device '{Config.Name}' is not running");
        var all = layout.Members.Prepend(layout.Primary).ToList();
        var target = string.IsNullOrWhiteSpace(endpointName)
            ? layout.Primary
            : all.FirstOrDefault(e => e.Name.Equals(endpointName, StringComparison.OrdinalIgnoreCase))
              ?? throw new ArgumentException($"Device '{Config.Name}' has no endpoint '{endpointName}'. Endpoints: {string.Join(", ", all.Select(e => e.Name))}");
        if (data.Length == 0) return;
        var e = new MonitorEvent(DateTime.UtcNow, Config.Id, Config.Name, MonitorKind.Data, "terminal", target.Name, data, null);
        _log?.Write(e);
        _monitor.Publish(e);
        await target.WriteAsync(data, ct).ConfigureAwait(false);
    }

    private void SetState(DeviceState state, string? error)
    {
        State = state;
        Error = error;
        Changed?.Invoke(this);
    }

    private void Publish(MonitorKind kind, Endpoint source, Endpoint? target, byte[]? data, string? text)
    {
        var e = new MonitorEvent(DateTime.UtcNow, Config.Id, Config.Name, kind, source.Name, target?.Name, data, text);
        _log?.Write(e);
        _monitor.Publish(e);
        if (kind is MonitorKind.Lines or MonitorKind.Settings || (kind == MonitorKind.Info && text is "active" or "inactive"))
            Changed?.Invoke(this);
    }

    private void PublishText(MonitorKind kind, string text)
    {
        var e = new MonitorEvent(DateTime.UtcNow, Config.Id, Config.Name, kind, Config.Name, null, null, text);
        _log?.Write(e);
        _monitor.Publish(e);
    }

    public DeviceInfo GetInfo()
    {
        var layout = _layout;
        var junction = _junction;
        var endpoints = layout is null
            ? new List<EndpointInfo>()
            : layout.Members.Prepend(layout.Primary).Select(ep => new EndpointInfo
            {
                Name = ep.Name,
                Kind = ep.GetType().Name.Replace("Endpoint", ""),
                Active = ep.IsActive,
                Lines = ep.Observed.ToString(),
                Settings = ep.ObservedSettings?.ToString(),
            }).ToList();

        string summary;
        try { summary = Type.Summarize(Config); } catch { summary = ""; }

        return new DeviceInfo
        {
            Config = Config.Clone(),
            State = State.ToString(),
            Error = Error,
            Summary = summary,
            VirtualPorts = VirtualPorts.ToList(),
            BytesFromPrimary = junction?.BytesFromPrimary ?? 0,
            BytesToPrimary = junction?.BytesToPrimary ?? 0,
            StartedAt = StartedAt,
            Endpoints = endpoints,
        };
    }
}
