using System.Diagnostics;
using System.Threading.Channels;
using VirtualSerial.Endpoints;
using VirtualSerial.Serial;

namespace VirtualSerial.Routing;

public sealed class JunctionOptions
{
    public SignalMode Signals { get; init; } = SignalMode.Auto;

    /// <summary>Forward settings changes made on the primary to the members.</summary>
    public bool SettingsToMembers { get; init; } = true;

    /// <summary>Forward settings changes made on a member to the primary.</summary>
    public bool SettingsToPrimary { get; init; } = true;

    /// <summary>Delay data so it flows no faster than the configured baud rate would allow.</summary>
    public bool EmulateBaudRate { get; init; }

    /// <summary>
    /// Endpoints without control lines (raw TCP, UDP, pipes) are treated as a device
    /// that raises DTR and RTS while it is connected.
    /// </summary>
    public bool ConnectionAsLines { get; init; } = true;

    /// <summary>Only the first member's lines drive the primary (otherwise lines are OR-ed).</summary>
    public bool FirstMemberControls { get; init; }

    /// <summary>
    /// Hub mode: every endpoint is equal. Data, breaks and settings from any endpoint go to all the others,
    /// and each endpoint sees the combined (OR-ed) control lines of all the others.
    /// </summary>
    public bool Mesh { get; init; }
}

/// <summary>
/// Connects one primary endpoint with one or more members. Data from the primary is
/// copied to every member; data from any member goes to the primary. Control lines,
/// breaks and settings are routed according to <see cref="JunctionOptions"/>.
/// A two-endpoint junction is a simple link (pair, bridge, TCP connection...).
/// </summary>
public sealed class Junction : IAsyncDisposable
{
    private readonly Endpoint _primary;
    private readonly IReadOnlyList<Endpoint> _members;
    private readonly JunctionOptions _options;
    private readonly Action<Monitoring.MonitorKind, Endpoint, Endpoint?, byte[]?, string?> _monitor;
    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<Func<Task>> _control = Channel.CreateUnbounded<Func<Task>>(new() { SingleReader = true });
    private readonly List<Task> _tasks = new();
    private readonly Dictionary<Endpoint, SerialLines> _lastBreak = new();
    private long _bytesFromPrimary, _bytesToPrimary;

    public Junction(Endpoint primary, IReadOnlyList<Endpoint> members, JunctionOptions options,
        Action<Monitoring.MonitorKind, Endpoint, Endpoint?, byte[]?, string?> monitor)
    {
        if (members.Count == 0) throw new ArgumentException("At least one member is required", nameof(members));
        _primary = primary;
        _members = members;
        _options = options;
        _monitor = monitor;
    }

    public long BytesFromPrimary => Interlocked.Read(ref _bytesFromPrimary);
    public long BytesToPrimary => Interlocked.Read(ref _bytesToPrimary);

    /// <summary>Raised when a data pump stops because of an error.</summary>
    public event Action<Exception>? Faulted;

    private IEnumerable<Endpoint> All => _members.Prepend(_primary);

    public void Start()
    {
        foreach (var ep in All)
        {
            ep.ObservedChanged += OnLinesChanged;
            ep.ActiveChanged += OnActiveChanged;
            ep.SettingsChanged += OnSettingsChanged;
            ep.BreakReceived += OnBreakReceived;
            ep.PurgeRequested += OnPurgeRequested;
            ep.Info += OnInfo;
            _lastBreak[ep] = ep.Observed & SerialLines.Break;
        }
        var ct = _cts.Token;
        _tasks.Add(Task.Run(() => ControlLoopAsync(ct)));
        foreach (var ep in All)
        {
            var source = ep;
            var targets = TargetsOf(source).ToList();
            _tasks.Add(Task.Run(() => PumpAsync(source, targets, fromPrimary: source == _primary, ct)));
        }

        Enqueue(RecomputeLinesAsync);
        foreach (var ep in All)
            if (ep.ObservedSettings is not null) OnSettingsChanged(ep);
    }

    // ---------------------------------------------------------------- data

    private async Task PumpAsync(Endpoint from, IReadOnlyList<Endpoint> to, bool fromPrimary, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        var pacer = new Pacer();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n = await from.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (n <= 0) break;
                var data = buffer.AsMemory(0, n);

                if (_options.EmulateBaudRate)
                    await pacer.WaitAsync(n, CurrentSettings(from, to), ct).ConfigureAwait(false);

                if (fromPrimary) Interlocked.Add(ref _bytesFromPrimary, n);
                else Interlocked.Add(ref _bytesToPrimary, n);

                byte[]? copy = null;
                foreach (var target in to)
                {
                    copy ??= data.ToArray();
                    _monitor(Monitoring.MonitorKind.Data, from, target, copy, null);
                    try
                    {
                        await target.WriteAsync(data, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _monitor(Monitoring.MonitorKind.Error, target, null, null, $"write failed: {ex.Message}");
                        if (to.Count == 1) throw;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                _monitor(Monitoring.MonitorKind.Error, from, null, null, ex.Message);
                Faulted?.Invoke(ex);
            }
        }
    }

    private SerialSettings CurrentSettings(Endpoint from, IReadOnlyList<Endpoint> to) =>
        from.ObservedSettings ?? to.Select(t => t.ObservedSettings).FirstOrDefault(s => s is not null)
        ?? (from as SerialPortEndpoint)?.Settings ?? to.OfType<SerialPortEndpoint>().FirstOrDefault()?.Settings
        ?? SerialSettings.Default;

    // ---------------------------------------------------------------- control

    private void Enqueue(Func<Task> action) => _control.Writer.TryWrite(action);

    private async Task ControlLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var action in _control.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try { await action().ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex) { _monitor(Monitoring.MonitorKind.Error, _primary, null, null, $"control: {ex.Message}"); }
            }
        }
        catch (OperationCanceledException) { }
    }

    private SerialLines EffectiveLines(Endpoint ep)
    {
        if (ep.ObservableLines == SerialLines.None && _options.ConnectionAsLines)
            return ep.IsActive ? SerialLines.Dtr | SerialLines.Rts : SerialLines.None;
        return ep.Observed & ~SerialLines.Break;
    }

    private async Task RecomputeLinesAsync()
    {
        var ct = _cts.Token;
        if (_options.Mesh)
        {
            if (_options.Signals == SignalMode.None) return;
            foreach (var ep in All)
            {
                var mask = ep.ControllableLines & ~SerialLines.Break;
                if (mask == SerialLines.None) continue;
                var value = SerialLines.None;
                foreach (var other in All.Where(o => o != ep))
                    value |= SignalMap.Apply(_options.Signals, EffectiveLines(other), ep.ControllableLines);
                await ep.SetLinesAsync(mask, value, ct).ConfigureAwait(false);
            }
            return;
        }
        var primarySource = EffectiveLines(_primary);
        foreach (var m in _members)
        {
            var mask = m.ControllableLines & ~SerialLines.Break;
            if (mask == SerialLines.None || _options.Signals == SignalMode.None) continue;
            await m.SetLinesAsync(mask, SignalMap.Apply(_options.Signals, primarySource, m.ControllableLines), ct).ConfigureAwait(false);
        }

        var pmask = _primary.ControllableLines & ~SerialLines.Break;
        if (pmask != SerialLines.None && _options.Signals != SignalMode.None)
        {
            var value = SerialLines.None;
            foreach (var m in _options.FirstMemberControls ? _members.Take(1) : _members)
                value |= SignalMap.Apply(_options.Signals, EffectiveLines(m), _primary.ControllableLines);
            await _primary.SetLinesAsync(pmask, value, ct).ConfigureAwait(false);
        }
    }

    private IEnumerable<Endpoint> TargetsOf(Endpoint source) =>
        _options.Mesh ? All.Where(e => e != source) : source == _primary ? _members : [_primary];

    private void OnLinesChanged(Endpoint ep)
    {
        _monitor(Monitoring.MonitorKind.Lines, ep, null, null, ep.Observed.Describe());
        var brk = ep.Observed & SerialLines.Break;
        bool breakChanged;
        lock (_lastBreak)
        {
            breakChanged = _lastBreak.TryGetValue(ep, out var old) && old != brk;
            _lastBreak[ep] = brk;
        }
        if (breakChanged)
        {
            bool on = brk != 0;
            Enqueue(async () =>
            {
                foreach (var t in TargetsOf(ep)) await t.SendBreakAsync(on, _cts.Token).ConfigureAwait(false);
            });
        }
        Enqueue(RecomputeLinesAsync);
    }

    private void OnActiveChanged(Endpoint ep)
    {
        _monitor(Monitoring.MonitorKind.Info, ep, null, null, ep.IsActive ? "active" : "inactive");
        Enqueue(RecomputeLinesAsync);
    }

    private void OnBreakReceived(Endpoint ep)
    {
        _monitor(Monitoring.MonitorKind.Lines, ep, null, null, "BREAK received");
        Enqueue(async () =>
        {
            foreach (var t in TargetsOf(ep))
            {
                await t.SendBreakAsync(true, _cts.Token).ConfigureAwait(false);
                await t.SendBreakAsync(false, _cts.Token).ConfigureAwait(false);
            }
        });
    }

    private void OnSettingsChanged(Endpoint ep)
    {
        var s = ep.ObservedSettings;
        if (s is null) return;
        _monitor(Monitoring.MonitorKind.Settings, ep, null, null, s.ToString());
        bool forward = _options.Mesh || (ep == _primary ? _options.SettingsToMembers : _options.SettingsToPrimary);
        if (!forward) return;
        Enqueue(async () =>
        {
            foreach (var t in TargetsOf(ep).Where(t => t.AcceptsSettings))
                await t.ApplySettingsAsync(s, _cts.Token).ConfigureAwait(false);
        });
    }

    private void OnPurgeRequested(Endpoint ep, bool rx, bool tx)
    {
        _monitor(Monitoring.MonitorKind.Info, ep, null, null, $"purge rx={rx} tx={tx}");
        Enqueue(async () =>
        {
            // The far side's receive buffer holds what we would transmit, and vice versa.
            foreach (var t in TargetsOf(ep)) await t.PurgeAsync(rx: tx, tx: rx, _cts.Token).ConfigureAwait(false);
        });
    }

    private void OnInfo(Endpoint ep, string text) => _monitor(Monitoring.MonitorKind.Info, ep, null, null, text);

    public async ValueTask DisposeAsync()
    {
        foreach (var ep in All)
        {
            ep.ObservedChanged -= OnLinesChanged;
            ep.ActiveChanged -= OnActiveChanged;
            ep.SettingsChanged -= OnSettingsChanged;
            ep.BreakReceived -= OnBreakReceived;
            ep.PurgeRequested -= OnPurgeRequested;
            ep.Info -= OnInfo;
        }
        _cts.Cancel();
        _control.Writer.TryComplete();
        try { await Task.WhenAll(_tasks).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
        _cts.Dispose();
    }
}

/// <summary>Spaces out data to match a serial line's speed.</summary>
internal sealed class Pacer
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _next;

    public async Task WaitAsync(int bytes, SerialSettings s, CancellationToken ct)
    {
        double now = _clock.Elapsed.TotalSeconds;
        if (_next < now) _next = now;
        _next += bytes * s.BitsPerCharacter / Math.Max(1, s.BaudRate);
        double wait = _next - now;
        if (wait > 0.001) await Task.Delay(TimeSpan.FromSeconds(wait), ct).ConfigureAwait(false);
    }
}
