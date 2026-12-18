using System.IO.Pipes;
using VirtualSerial.Network;

namespace VirtualSerial.Endpoints;

/// <summary>
/// Carries serial data over a Windows named pipe. Useful with virtual machines
/// (Hyper-V, VMware and VirtualBox can expose a guest COM port as a named pipe).
/// </summary>
public sealed class NamedPipeEndpoint : Endpoint
{
    private readonly string _pipeName;
    private readonly bool _server;
    private readonly ChunkQueue _incoming = new();
    private readonly CancellationTokenSource _cts = new();
    private volatile PipeStream? _pipe;
    private Task? _loop;

    public NamedPipeEndpoint(string pipeName, bool server)
        : base(@"\\.\pipe\" + StripPrefix(pipeName))
    {
        _pipeName = StripPrefix(pipeName);
        _server = server;
    }

    private static string StripPrefix(string name)
    {
        const string prefix = @"\\.\pipe\";
        return name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? name[prefix.Length..] : name;
    }

    public override Task OpenAsync(CancellationToken ct)
    {
        _loop = Task.Run(() => LoopAsync(_cts.Token));
        return Task.CompletedTask;
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        while (!ct.IsCancellationRequested)
        {
            PipeStream pipe;
            try
            {
                if (_server)
                {
                    var s = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await s.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    pipe = s;
                }
                else
                {
                    var c = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                    await c.ConnectAsync(ct).ConfigureAwait(false);
                    pipe = c;
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                RaiseInfo($"pipe error: {ex.Message}");
                try { await Task.Delay(1000, ct).ConfigureAwait(false); } catch { return; }
                continue;
            }

            _pipe = pipe;
            SetActive(true);
            RaiseInfo("pipe connected");
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    int n = await pipe.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (n == 0) break;
                    await _incoming.EnqueueAsync(buffer.AsSpan(0, n).ToArray(), ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
            _pipe = null;
            await pipe.DisposeAsync().ConfigureAwait(false);
            SetActive(false);
            if (!ct.IsCancellationRequested) RaiseInfo("pipe disconnected");
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct) =>
        await _incoming.ReadAsync(buffer, ct).ConfigureAwait(false);

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        var p = _pipe;
        if (p is null) return;
        try
        {
            await p.WriteAsync(data, ct).ConfigureAwait(false);
            await p.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }

    public override async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_pipe is { } p) await p.DisposeAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try { await _loop.ConfigureAwait(false); } catch { }
        }
        _incoming.Complete();
        _cts.Dispose();
    }
}
