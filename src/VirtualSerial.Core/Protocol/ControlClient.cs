using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using VirtualSerial.Devices;

namespace VirtualSerial.Protocol;

/// <summary>Client for the engine's control pipe. Used by the GUI and the CLI.</summary>
public sealed class ControlClient : IAsyncDisposable
{
    private readonly NamedPipeClientStream _pipe;
    private readonly StreamWriter _writer;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<Response>> _pending = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _readLoop;
    private long _nextId;

    private ControlClient(NamedPipeClientStream pipe)
    {
        _pipe = pipe;
        _writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
        _readLoop = Task.Run(ReadLoopAsync);
    }

    public event Action<MonitorEventDto>? MonitorEvent;
    public event Action<DeviceInfo>? DeviceChanged;
    public event Action<string>? DeviceRemoved;
    public event Action? Disconnected;

    public bool IsConnected => _pipe.IsConnected && !_readLoop.IsCompleted;

    public static async Task<ControlClient> ConnectAsync(string pipeName = ControlProtocol.PipeName,
        int timeoutMs = 2000, CancellationToken ct = default)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(timeoutMs, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw new TimeoutException("The VirtualSerial service is not running (could not connect to its control pipe).");
        }
        catch (UnauthorizedAccessException)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw new UnauthorizedAccessException("Access to the VirtualSerial service was denied. Run as administrator.");
        }
        return new ControlClient(pipe);
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            using var reader = new StreamReader(_pipe, new UTF8Encoding(false), false, 64 * 1024, leaveOpen: true);
            while (!_cts.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                if (line is null) break;
                if (line.Length == 0) continue;
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("event", out _))
                {
                    var n = doc.RootElement.Deserialize<Notification>(ControlProtocol.Json);
                    if (n is not null) Dispatch(n);
                }
                else
                {
                    var r = doc.RootElement.Deserialize<Response>(ControlProtocol.Json);
                    if (r is not null && _pending.TryRemove(r.Id, out var tcs)) tcs.TrySetResult(r);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or JsonException) { }
        finally
        {
            foreach (var kv in _pending)
                if (_pending.TryRemove(kv.Key, out var tcs))
                    tcs.TrySetException(new IOException("Connection to the VirtualSerial service was lost."));
            Disconnected?.Invoke();
        }
    }

    private void Dispatch(Notification n)
    {
        if (n.Data is not { } data) return;
        try
        {
            switch (n.Event)
            {
                case ControlProtocol.Events.Monitor:
                    if (data.Deserialize<MonitorEventDto>(ControlProtocol.Json) is { } m) MonitorEvent?.Invoke(m);
                    break;
                case ControlProtocol.Events.Device:
                    if (data.Deserialize<DeviceInfo>(ControlProtocol.Json) is { } d) DeviceChanged?.Invoke(d);
                    break;
                case ControlProtocol.Events.DeviceRemoved:
                    if (data.Deserialize<IdParams>(ControlProtocol.Json) is { } id) DeviceRemoved?.Invoke(id.Id);
                    break;
            }
        }
        catch { /* a bad handler must not kill the connection */ }
    }

    public async Task<JsonElement?> CallRawAsync(string method, object? parameters = null, CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<Response>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        var req = new Request
        {
            Id = id,
            Method = method,
            Params = parameters is null ? null : JsonSerializer.SerializeToElement(parameters, ControlProtocol.Json),
        };
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _writer.WriteLineAsync(JsonSerializer.Serialize(req, ControlProtocol.Json)).ConfigureAwait(false);
        }
        catch (IOException)
        {
            _pending.TryRemove(id, out _);
            throw new IOException("Connection to the VirtualSerial service was lost.");
        }
        finally
        {
            _writeLock.Release();
        }
        using var reg = ct.Register(() => { if (_pending.TryRemove(id, out var t)) t.TrySetCanceled(ct); });
        var resp = await tcs.Task.ConfigureAwait(false);
        if (resp.Error is not null) throw new ControlException(resp.Error);
        return resp.Result;
    }

    public async Task<T> CallAsync<T>(string method, object? parameters = null, CancellationToken ct = default)
    {
        var r = await CallRawAsync(method, parameters, ct).ConfigureAwait(false);
        return r is { } e ? e.Deserialize<T>(ControlProtocol.Json)! : default!;
    }

    // Convenience wrappers
    public Task<HostInfo> GetInfoAsync(CancellationToken ct = default) => CallAsync<HostInfo>(ControlProtocol.Methods.GetInfo, null, ct);
    public Task<List<DeviceTypeDescriptor>> ListTypesAsync(CancellationToken ct = default) => CallAsync<List<DeviceTypeDescriptor>>(ControlProtocol.Methods.ListTypes, null, ct);
    public Task<List<DeviceInfo>> ListDevicesAsync(CancellationToken ct = default) => CallAsync<List<DeviceInfo>>(ControlProtocol.Methods.ListDevices, null, ct);
    public Task<List<PortInfo>> ListPortsAsync(CancellationToken ct = default) => CallAsync<List<PortInfo>>(ControlProtocol.Methods.ListPorts, null, ct);
    public Task<DeviceInfo> CreateDeviceAsync(DeviceConfig cfg, bool start = true, CancellationToken ct = default) =>
        CallAsync<DeviceInfo>(ControlProtocol.Methods.CreateDevice, new CreateDeviceParams { Device = cfg, Start = start }, ct);
    public Task<DeviceInfo> UpdateDeviceAsync(DeviceConfig cfg, CancellationToken ct = default) =>
        CallAsync<DeviceInfo>(ControlProtocol.Methods.UpdateDevice, new CreateDeviceParams { Device = cfg }, ct);
    public Task DeleteDeviceAsync(string id, CancellationToken ct = default) => CallRawAsync(ControlProtocol.Methods.DeleteDevice, new IdParams { Id = id }, ct);
    public Task<DeviceInfo> StartDeviceAsync(string id, CancellationToken ct = default) => CallAsync<DeviceInfo>(ControlProtocol.Methods.StartDevice, new IdParams { Id = id }, ct);
    public Task<DeviceInfo> StopDeviceAsync(string id, CancellationToken ct = default) => CallAsync<DeviceInfo>(ControlProtocol.Methods.StopDevice, new IdParams { Id = id }, ct);
    public Task<List<PortCleanupInfo>> CleanupPortsAsync(CancellationToken ct = default) => CallAsync<List<PortCleanupInfo>>(ControlProtocol.Methods.CleanupPorts, null, ct);
    public Task SendDataAsync(string id, string? endpoint, byte[] data, CancellationToken ct = default) =>
        CallRawAsync(ControlProtocol.Methods.SendData, new SendDataParams { Id = id, Endpoint = endpoint, Data = data }, ct);
    public Task SubscribeAsync(SubscribeParams p, CancellationToken ct = default) => CallRawAsync(ControlProtocol.Methods.Subscribe, p, ct);
    public Task<List<DeviceConfig>> ExportConfigAsync(CancellationToken ct = default) => CallAsync<List<DeviceConfig>>(ControlProtocol.Methods.ExportConfig, null, ct);
    public Task ImportConfigAsync(IEnumerable<DeviceConfig> devices, bool replace, CancellationToken ct = default) =>
        CallRawAsync(ControlProtocol.Methods.ImportConfig, new ImportParams { Devices = devices.ToList(), Replace = replace }, ct);

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        await _pipe.DisposeAsync().ConfigureAwait(false);
        try { await _readLoop.ConfigureAwait(false); } catch { }
        _writeLock.Dispose();
        _cts.Dispose();
    }
}

public sealed class ControlException(string message) : Exception(message);
