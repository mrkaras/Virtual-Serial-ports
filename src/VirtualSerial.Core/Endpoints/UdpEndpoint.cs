using System.Net;
using System.Net.Sockets;

namespace VirtualSerial.Endpoints;

/// <summary>
/// Sends and receives serial data as UDP datagrams. If no remote host is set, replies
/// go to whoever sent the last datagram.
/// </summary>
public sealed class UdpEndpoint : Endpoint
{
    private readonly int _localPort;
    private readonly string? _remoteHost;
    private readonly int _remotePort;
    private readonly bool _broadcast;
    private UdpClient? _udp;
    private IPEndPoint? _remote;
    private ReadOnlyMemory<byte> _pending;

    public UdpEndpoint(int localPort, string? remoteHost, int remotePort, bool broadcast)
        : base($"udp://:{localPort}" + (string.IsNullOrEmpty(remoteHost) ? "" : $"->{remoteHost}:{remotePort}"))
    {
        _localPort = localPort;
        _remoteHost = string.IsNullOrWhiteSpace(remoteHost) ? null : remoteHost;
        _remotePort = remotePort;
        _broadcast = broadcast;
    }

    public override async Task OpenAsync(CancellationToken ct)
    {
        _udp = new UdpClient(new IPEndPoint(IPAddress.Any, _localPort)) { EnableBroadcast = _broadcast };
        if (_remoteHost is not null)
        {
            var addrs = await Dns.GetHostAddressesAsync(_remoteHost, ct).ConfigureAwait(false);
            var addr = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addrs.First();
            _remote = new IPEndPoint(addr, _remotePort);
        }
        SetActive(true);
        RaiseInfo($"bound to UDP port {((IPEndPoint)_udp.Client.LocalEndPoint!).Port}");
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        while (_pending.IsEmpty)
        {
            UdpReceiveResult r;
            try { r = await _udp!.ReceiveAsync(ct).ConfigureAwait(false); }
            catch (SocketException) { continue; }  // e.g. ICMP port unreachable from an earlier send
            if (_remoteHost is null) _remote = r.RemoteEndPoint;
            _pending = r.Buffer;
        }
        int n = Math.Min(buffer.Length, _pending.Length);
        _pending[..n].CopyTo(buffer);
        _pending = _pending[n..];
        return n;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        var remote = _remote;
        if (remote is null || _udp is null) return;
        for (int off = 0; off < data.Length; off += 1400)
        {
            var chunk = data.Slice(off, Math.Min(1400, data.Length - off));
            try { await _udp.SendAsync(chunk, remote, ct).ConfigureAwait(false); }
            catch (SocketException) { }
        }
    }

    public override ValueTask DisposeAsync()
    {
        _udp?.Dispose();
        SetActive(false);
        return ValueTask.CompletedTask;
    }
}
