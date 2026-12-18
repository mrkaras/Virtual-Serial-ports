using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VirtualSerial.Devices;
using VirtualSerial.Monitoring;

namespace VirtualSerial.Protocol;

/// <summary>Serves the control protocol on a named pipe for an <see cref="Engine"/>.</summary>
public sealed class ControlServer : IAsyncDisposable
{
    private readonly Engine _engine;
    private readonly ILogger _log;
    private readonly string _pipeName;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Task> _sessions = new();
    private Task? _acceptLoop;

    public ControlServer(Engine engine, ILogger? logger = null, string pipeName = ControlProtocol.PipeName,
        IReadOnlyList<SecurityIdentifier>? allowedUsers = null)
    {
        _engine = engine;
        _log = logger ?? NullLogger.Instance;
        _pipeName = pipeName;
        _allowedUsers = allowedUsers ?? ResolveAccess(DefaultAccess);
    }

    private readonly IReadOnlyList<SecurityIdentifier> _allowedUsers;

    /// <summary>Default for <see cref="ResolveAccess"/>: every local user may configure devices.</summary>
    public const string DefaultAccess = "Users";

    /// <summary>
    /// Turns an access setting into accounts allowed to use the control pipe (in addition to
    /// Administrators, SYSTEM and the account running the engine). Comma separated list of:
    /// "Users" (all local users), "AuthenticatedUsers", "Interactive" (people signed in at this computer),
    /// "Administrators" (nobody extra), a group or user name (e.g. "MYPC\SerialUsers"), or a SID (S-1-5-...).
    /// </summary>
    public static IReadOnlyList<SecurityIdentifier> ResolveAccess(string? spec)
    {
        var list = new List<SecurityIdentifier>();
        foreach (var raw in (spec ?? DefaultAccess).Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant().Replace(" ", ""))
            {
                case "users": list.Add(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null)); break;
                case "authenticatedusers": list.Add(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null)); break;
                case "interactive": list.Add(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null)); break;
                case "administrators" or "admins" or "none": break;
                default:
                    list.Add(raw.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase)
                        ? new SecurityIdentifier(raw)
                        : (SecurityIdentifier)new NTAccount(raw).Translate(typeof(SecurityIdentifier)));
                    break;
            }
        }
        return list;
    }

    public void Start() => _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));

    private PipeSecurity CreateSecurity()
    {
        // Administrators, SYSTEM, the account running the engine, and the configured users.
        var sec = new PipeSecurity();
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        using var me = WindowsIdentity.GetCurrent();
        if (me.User is not null)
            sec.AddAccessRule(new PipeAccessRule(me.User, PipeAccessRights.FullControl, AccessControlType.Allow));
        foreach (var sid in _allowedUsers)
            sec.AddAccessRule(new PipeAccessRule(sid, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        return sec;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        var security = CreateSecurity();
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = NamedPipeServerStreamAcl.Create(_pipeName, PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous, 0, 0, security);
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                _log.LogError(ex, "Control pipe error");
                try { await Task.Delay(1000, ct).ConfigureAwait(false); } catch { return; }
                continue;
            }
            var session = new Session(this, pipe);
            lock (_sessions)
            {
                _sessions.RemoveAll(t => t.IsCompleted);
                _sessions.Add(Task.Run(() => session.RunAsync(ct)));
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_acceptLoop is not null) { try { await _acceptLoop.ConfigureAwait(false); } catch { } }
        Task[] sessions;
        lock (_sessions) sessions = _sessions.ToArray();
        try { await Task.WhenAll(sessions).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
        _cts.Dispose();
    }

    private sealed class Session
    {
        private readonly ControlServer _server;
        private readonly NamedPipeServerStream _pipe;
        private readonly Channel<string> _responses = Channel.CreateUnbounded<string>();
        private readonly Channel<string> _events = Channel.CreateBounded<string>(
            new BoundedChannelOptions(20000) { FullMode = BoundedChannelFullMode.DropOldest });
        private SubscribeParams? _sub;
        private HashSet<string>? _deviceFilter;

        public Session(ControlServer server, NamedPipeServerStream pipe)
        {
            _server = server;
            _pipe = pipe;
        }

        private Engine Engine => _server._engine;

        public async Task RunAsync(CancellationToken ct)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var writer = Task.Run(() => WriteLoopAsync(linked.Token));
            Engine.Monitor.Event += OnMonitor;
            Engine.DeviceChanged += OnDeviceChanged;
            Engine.DeviceRemoved += OnDeviceRemoved;
            try
            {
                using var reader = new StreamReader(_pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
                while (!linked.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(linked.Token).ConfigureAwait(false);
                    if (line is null) break;
                    if (line.Length == 0) continue;
                    _ = Task.Run(() => HandleAsync(line, linked.Token));
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
            finally
            {
                Engine.Monitor.Event -= OnMonitor;
                Engine.DeviceChanged -= OnDeviceChanged;
                Engine.DeviceRemoved -= OnDeviceRemoved;
                linked.Cancel();
                _responses.Writer.TryComplete();
                _events.Writer.TryComplete();
                try { await writer.ConfigureAwait(false); } catch { }
                await _pipe.DisposeAsync().ConfigureAwait(false);
            }
        }

        private async Task WriteLoopAsync(CancellationToken ct)
        {
            var w = new StreamWriter(_pipe, new UTF8Encoding(false), 64 * 1024, leaveOpen: true) { AutoFlush = false };
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var readResp = _responses.Reader.WaitToReadAsync(ct).AsTask();
                    var readEv = _events.Reader.WaitToReadAsync(ct).AsTask();
                    await Task.WhenAny(readResp, readEv).ConfigureAwait(false);
                    bool any = false;
                    while (_responses.Reader.TryRead(out var r)) { await w.WriteLineAsync(r).ConfigureAwait(false); any = true; }
                    int budget = 500;
                    while (budget-- > 0 && _events.Reader.TryRead(out var e)) { await w.WriteLineAsync(e).ConfigureAwait(false); any = true; }
                    if (any) await w.FlushAsync(ct).ConfigureAwait(false);
                    if (readResp.IsCompletedSuccessfully && !readResp.Result && readEv.IsCompletedSuccessfully && !readEv.Result) break;
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        }

        private void PushEvent(string name, object data)
        {
            var n = new Notification { Event = name, Data = JsonSerializer.SerializeToElement(data, ControlProtocol.Json) };
            _events.Writer.TryWrite(JsonSerializer.Serialize(n, ControlProtocol.Json));
        }

        private void OnMonitor(MonitorEvent e)
        {
            var sub = _sub;
            if (sub is null || !sub.Monitor) return;
            if (_deviceFilter is { Count: > 0 } f && !f.Contains(e.DeviceId)) return;
            PushEvent(ControlProtocol.Events.Monitor, MonitorEventDto.From(e));
        }

        private void OnDeviceChanged(DeviceInfo info)
        {
            if (_sub is { Devices: true }) PushEvent(ControlProtocol.Events.Device, info);
        }

        private void OnDeviceRemoved(string id)
        {
            if (_sub is { Devices: true }) PushEvent(ControlProtocol.Events.DeviceRemoved, new IdParams { Id = id });
        }

        private async Task HandleAsync(string line, CancellationToken ct)
        {
            Request? req = null;
            var resp = new Response();
            try
            {
                req = JsonSerializer.Deserialize<Request>(line, ControlProtocol.Json) ?? throw new InvalidDataException("empty request");
                resp.Id = req.Id;
                object? result = await DispatchAsync(req, ct).ConfigureAwait(false);
                resp.Result = JsonSerializer.SerializeToElement(result, ControlProtocol.Json);
            }
            catch (Exception ex)
            {
                resp.Error = ex is AggregateException { InnerException: { } inner } ? inner.Message : ex.Message;
                if (ex is not (ArgumentException or KeyNotFoundException or InvalidOperationException))
                    _server._log.LogWarning(ex, "Request {Method} failed", req?.Method);
            }
            _responses.Writer.TryWrite(JsonSerializer.Serialize(resp, ControlProtocol.Json));
        }

        private T Params<T>(Request r) where T : new() =>
            r.Params is { ValueKind: JsonValueKind.Object } p ? p.Deserialize<T>(ControlProtocol.Json) ?? new T() : new T();

        private async Task<object?> DispatchAsync(Request r, CancellationToken ct)
        {
            switch (r.Method)
            {
                case ControlProtocol.Methods.GetInfo:
                    return Engine.GetHostInfo();
                case ControlProtocol.Methods.ListTypes:
                    return DeviceTypes.All.Select(t => t.Descriptor).ToList();
                case ControlProtocol.Methods.ListDevices:
                    return Engine.Devices.Select(d => d.GetInfo()).ToList();
                case ControlProtocol.Methods.CreateDevice:
                {
                    var p = Params<CreateDeviceParams>(r);
                    return await Engine.CreateAsync(p.Device, p.Start, ct).ConfigureAwait(false);
                }
                case ControlProtocol.Methods.UpdateDevice:
                    return await Engine.UpdateAsync(Params<CreateDeviceParams>(r).Device, ct).ConfigureAwait(false);
                case ControlProtocol.Methods.DeleteDevice:
                    await Engine.DeleteAsync(Params<IdParams>(r).Id).ConfigureAwait(false);
                    return true;
                case ControlProtocol.Methods.StartDevice:
                    return await Engine.StartDeviceAsync(Params<IdParams>(r).Id, ct).ConfigureAwait(false);
                case ControlProtocol.Methods.StopDevice:
                    return await Engine.StopDeviceAsync(Params<IdParams>(r).Id).ConfigureAwait(false);
                case ControlProtocol.Methods.ListPorts:
                    return Engine.ListPorts();
                case ControlProtocol.Methods.Subscribe:
                {
                    var p = Params<SubscribeParams>(r);
                    _deviceFilter = p.DeviceIds is { Count: > 0 }
                        ? p.DeviceIds.Select(id => Engine.Find(id)?.Config.Id ?? id).ToHashSet(StringComparer.OrdinalIgnoreCase)
                        : null;
                    _sub = p;
                    return true;
                }
                case ControlProtocol.Methods.Unsubscribe:
                    _sub = null;
                    return true;
                case ControlProtocol.Methods.ExportConfig:
                    return Engine.ExportConfig();
                case ControlProtocol.Methods.ImportConfig:
                {
                    var p = Params<ImportParams>(r);
                    await Engine.ImportAsync(p.Devices, p.Replace, ct).ConfigureAwait(false);
                    return true;
                }
                case ControlProtocol.Methods.CleanupPorts:
                    return await Engine.CleanupPortsAsync().ConfigureAwait(false);
                case ControlProtocol.Methods.SendData:
                {
                    var p = Params<SendDataParams>(r);
                    await Engine.SendDataAsync(p.Id, p.Endpoint, p.Data, ct).ConfigureAwait(false);
                    return true;
                }
                default:
                    throw new ArgumentException($"Unknown method '{r.Method}'");
            }
        }
    }
}
