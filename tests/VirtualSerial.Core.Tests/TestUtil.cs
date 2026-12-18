using System.Text;
using VirtualSerial.Endpoints;
using VirtualSerial.Serial;

namespace VirtualSerial.Core.Tests;

internal static class TestUtil
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>A memory endpoint that behaves like the engine side of a virtual port.</summary>
    public static MemoryEndpoint VirtualLike(string name) =>
        new(name, observable: SerialLines.Dtr | SerialLines.Rts | SerialLines.Break, controllable: SerialLines.DteInputs);

    /// <summary>A memory endpoint that behaves like a real port opened by the engine.</summary>
    public static MemoryEndpoint RealLike(string name) =>
        new(name, observable: SerialLines.DteInputs, controllable: SerialLines.DteOutputs | SerialLines.Break, acceptsSettings: true);

    public static async Task<byte[]> ReadExactlyAsync(Func<Memory<byte>, CancellationToken, ValueTask<int>> read, int count)
    {
        using var cts = new CancellationTokenSource(Timeout);
        var result = new byte[count];
        int got = 0;
        while (got < count)
        {
            int n = await read(result.AsMemory(got), cts.Token);
            if (n == 0) throw new EndOfStreamException();
            got += n;
        }
        return result;
    }

    public static Task<byte[]> ReadWrittenAsync(MemoryEndpoint ep, int count) => ReadExactlyAsync(ep.ReadWrittenAsync, count);

    public static async Task<string> ReadWrittenStringAsync(MemoryEndpoint ep, int count) =>
        Encoding.ASCII.GetString(await ReadWrittenAsync(ep, count));

    public static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting for {what}");
            await Task.Delay(10);
        }
    }

    public static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);
}
