using VirtualSerial.Network;
using VirtualSerial.Serial;

namespace VirtualSerial.Endpoints;

/// <summary>A loopback plug: echoes data and reflects DTR to DSR/DCD and RTS to CTS.</summary>
public sealed class LoopbackEndpoint : Endpoint
{
    private readonly ChunkQueue _queue = new();

    public LoopbackEndpoint() : base("loopback") { }

    public override SerialLines ObservableLines => SerialLines.DteInputs;
    public override SerialLines ControllableLines => SerialLines.DteOutputs;

    public override Task OpenAsync(CancellationToken ct)
    {
        SetActive(true);
        return Task.CompletedTask;
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct) => _queue.ReadAsync(buffer, ct);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => _queue.EnqueueAsync(data.ToArray(), ct);

    public override Task SetLinesAsync(SerialLines mask, SerialLines values, CancellationToken ct)
    {
        var lines = SerialLines.None;
        if ((values & SerialLines.Dtr) != 0) lines |= SerialLines.Dsr | SerialLines.Dcd;
        if ((values & SerialLines.Rts) != 0) lines |= SerialLines.Cts;
        SetObserved(lines);
        return Task.CompletedTask;
    }

    public override ValueTask DisposeAsync()
    {
        _queue.Complete();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Swallows everything and never produces data.</summary>
public sealed class SinkEndpoint : Endpoint
{
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public SinkEndpoint() : base("discard") { }

    public override Task OpenAsync(CancellationToken ct)
    {
        SetActive(true);
        return Task.CompletedTask;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        await _closed.Task.WaitAsync(ct).ConfigureAwait(false);
        return 0;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => ValueTask.CompletedTask;

    public override ValueTask DisposeAsync()
    {
        _closed.TrySetResult();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// An in-process endpoint whose far side is driven by code: <see cref="Inject"/> data
/// that will come out of it, and read what was written to it with <see cref="ReadWrittenAsync"/>.
/// Used by tests and by hosts that embed the engine.
/// </summary>
public sealed class MemoryEndpoint : Endpoint
{
    private readonly ChunkQueue _out = new();
    private readonly ChunkQueue _written = new();
    private readonly SerialLines _observable;
    private readonly SerialLines _controllable;
    private readonly bool _acceptsSettings;

    public MemoryEndpoint(string name, SerialLines observable = SerialLines.None, SerialLines controllable = SerialLines.None,
        bool acceptsSettings = false) : base(name)
    {
        _observable = observable;
        _controllable = controllable;
        _acceptsSettings = acceptsSettings;
    }

    public override SerialLines ObservableLines => _observable;
    public override SerialLines ControllableLines => _controllable;
    public override bool AcceptsSettings => _acceptsSettings;

    /// <summary>Lines most recently set through <see cref="SetLinesAsync"/>.</summary>
    public SerialLines DrivenLines { get; private set; }
    public SerialSettings? AppliedSettings { get; private set; }
    public int BreaksSent { get; private set; }
    public event Action<MemoryEndpoint>? DrivenChanged;

    public bool StartActive { get; init; } = true;

    public override Task OpenAsync(CancellationToken ct)
    {
        SetActive(StartActive);
        return Task.CompletedTask;
    }

    public void Inject(ReadOnlySpan<byte> data) => _out.EnqueueAsync(data.ToArray(), CancellationToken.None).AsTask().Wait();
    public void SetLines(SerialLines lines) => SetObserved(lines);
    public void SetSettings(SerialSettings? s) => SetObservedSettings(s);
    public void SetIsActive(bool active) => SetActive(active);
    public void SignalBreak() => RaiseBreak();

    public ValueTask<int> ReadWrittenAsync(Memory<byte> buffer, CancellationToken ct) => _written.ReadAsync(buffer, ct);

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct) => _out.ReadAsync(buffer, ct);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => _written.EnqueueAsync(data.ToArray(), ct);

    public override Task SetLinesAsync(SerialLines mask, SerialLines values, CancellationToken ct)
    {
        DrivenLines = (DrivenLines & ~mask) | (values & mask);
        DrivenChanged?.Invoke(this);
        return Task.CompletedTask;
    }

    public override Task ApplySettingsAsync(SerialSettings settings, CancellationToken ct)
    {
        AppliedSettings = settings;
        DrivenChanged?.Invoke(this);
        return Task.CompletedTask;
    }

    public override Task SendBreakAsync(bool on, CancellationToken ct)
    {
        if (on) BreaksSent++;
        DrivenChanged?.Invoke(this);
        return Task.CompletedTask;
    }

    public override ValueTask DisposeAsync()
    {
        _out.Complete();
        _written.Complete();
        return ValueTask.CompletedTask;
    }
}
