using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using VirtualSerial.Gui.Infrastructure;
using VirtualSerial.Monitoring;
using VirtualSerial.Protocol;

namespace VirtualSerial.Gui.ViewModels;

public enum MonitorViewMode { Both, Hex, Ascii }

public sealed class MonitorRow
{
    public required MonitorEventDto Event { get; init; }
    public required string Time { get; init; }
    public required string Device { get; init; }
    public required string Kind { get; init; }
    public required string Direction { get; init; }
    public string Hex { get; init; } = "";
    public string Ascii { get; init; } = "";
    public string Text { get; init; } = "";
    public required Brush Brush { get; init; }
    public int Length { get; init; }
}

/// <summary>Live traffic monitor. Owns its own control connection (one subscription per connection).</summary>
public sealed class MonitorViewModel : ObservableObject
{
    private const int MaxRows = 50_000;
    private const int MaxDisplayBytes = 512;

    private static readonly Brush[] Palette =
    [
        Freeze(Color.FromRgb(0x15, 0x65, 0xC0)), Freeze(Color.FromRgb(0xC6, 0x28, 0x28)),
        Freeze(Color.FromRgb(0x2E, 0x7D, 0x32)), Freeze(Color.FromRgb(0x6A, 0x1B, 0x9A)),
        Freeze(Color.FromRgb(0xEF, 0x6C, 0x00)), Freeze(Color.FromRgb(0x00, 0x83, 0x8F)),
        Freeze(Color.FromRgb(0x5D, 0x40, 0x37)), Freeze(Color.FromRgb(0xAD, 0x14, 0x57)),
    ];
    private static readonly Brush GrayBrush = Freeze(Colors.DimGray);
    private static readonly Brush ErrorBrush = Freeze(Colors.Firebrick);

    private readonly string? _deviceId;
    private readonly Dispatcher _dispatcher;
    private readonly ConcurrentQueue<MonitorEventDto> _incoming = new();
    private readonly DispatcherTimer _timer;
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<string, Brush> _sourceBrushes = new();
    private readonly Dictionary<string, long> _directionBytes = new();
    private ControlClient? _client;
    private bool _paused;
    private bool _autoScroll = true;
    private MonitorViewMode _viewMode = MonitorViewMode.Both;
    private bool _showData = true, _showLines = true, _showSettings = true, _showInfo = true, _showError = true;
    private string _status = "Connecting…";
    private string _counters = "";
    private long _dropped;

    public MonitorViewModel(string? deviceId, string? deviceName, Dispatcher dispatcher)
    {
        _deviceId = deviceId;
        Title = deviceName is null ? "Monitor — all devices" : $"Monitor — {deviceName}";
        View = CollectionViewSource.GetDefaultView(Rows);
        View.Filter = o => o is MonitorRow r && PassesFilter(r.Event.Kind);

        PauseCommand = new RelayCommand(() => Paused = !Paused);
        ClearCommand = new RelayCommand(Clear);
        SaveCommand = new RelayCommand(Save, () => Rows.Count > 0);
        _dispatcher = dispatcher;
        Terminal = new TerminalViewModel(deviceId, SourceBrush, SendAsync);

        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) => Drain(), dispatcher);
        _timer.Start();
        _ = ConnectLoopAsync();
    }

    public string Title { get; }
    public ObservableCollection<MonitorRow> Rows { get; } = new();
    public ICollectionView View { get; }

    public RelayCommand PauseCommand { get; }
    public RelayCommand ClearCommand { get; }
    public RelayCommand SaveCommand { get; }

    /// <summary>Raised after a batch of rows was appended (for autoscroll).</summary>
    public event Action? RowsAppended;
    public event Action? ViewModeChanged;

    public bool Paused
    {
        get => _paused;
        set
        {
            if (!Set(ref _paused, value)) return;
            OnPropertyChanged(nameof(PauseText));
            OnPropertyChanged(nameof(PauseGlyph));
        }
    }

    public string PauseText => Paused ? "Resume" : "Pause";
    public string PauseGlyph => Paused ? Icons.Play : Icons.Pause;

    /// <summary>Terminal view of the same traffic, with a send bar.</summary>
    public TerminalViewModel Terminal { get; }
    public bool AutoScroll { get => _autoScroll; set => Set(ref _autoScroll, value); }

    public MonitorViewMode ViewMode
    {
        get => _viewMode;
        set { if (Set(ref _viewMode, value)) ViewModeChanged?.Invoke(); }
    }

    public IReadOnlyList<MonitorViewMode> ViewModes { get; } = Enum.GetValues<MonitorViewMode>();

    public bool ShowData { get => _showData; set { if (Set(ref _showData, value)) View.Refresh(); } }
    public bool ShowLines { get => _showLines; set { if (Set(ref _showLines, value)) View.Refresh(); } }
    public bool ShowSettings { get => _showSettings; set { if (Set(ref _showSettings, value)) View.Refresh(); } }
    public bool ShowInfo { get => _showInfo; set { if (Set(ref _showInfo, value)) View.Refresh(); } }
    public bool ShowError { get => _showError; set { if (Set(ref _showError, value)) View.Refresh(); } }

    public string Status { get => _status; private set => Set(ref _status, value); }
    public string Counters { get => _counters; private set => Set(ref _counters, value); }

    private bool PassesFilter(MonitorKind k) => k switch
    {
        MonitorKind.Data => ShowData,
        MonitorKind.Lines => ShowLines,
        MonitorKind.Settings => ShowSettings,
        MonitorKind.Info => ShowInfo,
        _ => ShowError,
    };

    private async Task ConnectLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            if (_client is null)
            {
                try
                {
                    var c = await ControlClient.ConnectAsync(App.PipeName, timeoutMs: 1500, ct: _cts.Token);
                    c.MonitorEvent += e => _incoming.Enqueue(e);
                    c.Disconnected += () => _dispatcher.BeginInvoke(() => OnDisconnected(c));
                    c.DeviceChanged += d => _dispatcher.BeginInvoke(() => Terminal.UpdateDevice(d));
                    c.DeviceRemoved += id => _dispatcher.BeginInvoke(() => Terminal.RemoveDevice(id));
                    await c.SubscribeAsync(new SubscribeParams
                    {
                        Monitor = true,
                        Devices = true,  // keeps the terminal's endpoint list up to date
                        DeviceIds = _deviceId is null ? null : [_deviceId],
                    });
                    _client = c;
                    Status = "Monitoring";
                    try { Terminal.SetDevices(await c.ListDevicesAsync(), connected: true); }
                    catch (Exception ex) when (ex is not OperationCanceledException) { Terminal.SetConnected(true); }
                }
                catch (OperationCanceledException) when (_cts.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    Status = MainViewModel.ConnectionMessage(ex);
                }
            }
            try { await Task.Delay(3000, _cts.Token); } catch { return; }
        }
    }

    private void OnDisconnected(ControlClient c)
    {
        if (!ReferenceEquals(_client, c)) return;
        _client = null;
        Status = "Connection to the service lost — reconnecting…";
        Terminal.SetConnected(false);
        _ = c.DisposeAsync().AsTask();
    }

    private Task SendAsync(string deviceId, string? endpoint, byte[] data) =>
        _client is { } c
            ? c.SendDataAsync(deviceId, endpoint, data)
            : throw new InvalidOperationException("Not connected to the VirtualSerial service.");

    private void Drain()
    {
        if (_incoming.IsEmpty) return;
        int added = 0;
        var batch = new List<MonitorRow>();
        var all = new List<MonitorEventDto>();
        while (_incoming.TryDequeue(out var e))
        {
            all.Add(e);
            if (e.Kind == MonitorKind.Data && e.Data is { } d)
            {
                var key = $"{e.Source} → {e.Target}";
                _directionBytes[key] = _directionBytes.GetValueOrDefault(key) + d.Length;
            }
            if (Paused) { _dropped++; continue; }
            batch.Add(MakeRow(e));
        }
        if (batch.Count > 0)
        {
            // Keep the list bounded: drop the oldest rows.
            int overflow = Rows.Count + batch.Count - MaxRows;
            if (overflow > 0)
            {
                if (overflow >= Rows.Count) Rows.Clear();
                else for (int i = 0; i < overflow; i++) Rows.RemoveAt(0);
                if (batch.Count > MaxRows) batch = batch.Skip(batch.Count - MaxRows).ToList();
            }
            foreach (var r in batch) { Rows.Add(r); added++; }
        }
        Counters = string.Join("    ", _directionBytes.Select(kv => $"{kv.Key}: {Format.Bytes(kv.Value)}"))
                   + (_dropped > 0 ? $"    (skipped while paused: {_dropped})" : "");
        if (added > 0 && AutoScroll) RowsAppended?.Invoke();
        Terminal.Append(all);
    }

    private MonitorRow MakeRow(MonitorEventDto e)
    {
        Brush brush = e.Kind switch
        {
            MonitorKind.Error => ErrorBrush,
            MonitorKind.Data => SourceBrush(e.Source),
            _ => GrayBrush,
        };
        string hex = "", ascii = "";
        int len = 0;
        if (e.Data is { } d)
        {
            len = d.Length;
            var shown = d.AsSpan(0, Math.Min(d.Length, MaxDisplayBytes));
            hex = MonitorEvent.Hex(shown) + (d.Length > MaxDisplayBytes ? " …" : "");
            ascii = MonitorEvent.Ascii(shown) + (d.Length > MaxDisplayBytes ? "…" : "");
        }
        return new MonitorRow
        {
            Event = e,
            Time = e.Time.ToLocalTime().ToString("HH:mm:ss.fff"),
            Device = e.DeviceName,
            Kind = e.Kind.ToString(),
            Direction = e.Target is null ? e.Source : $"{e.Source} → {e.Target}",
            Hex = hex,
            Ascii = ascii,
            Text = e.Kind == MonitorKind.Data ? $"{len} bytes" : e.Text ?? "",
            Brush = brush,
            Length = len,
        };
    }

    private Brush SourceBrush(string source)
    {
        if (!_sourceBrushes.TryGetValue(source, out var b))
        {
            b = Palette[_sourceBrushes.Count % Palette.Length];
            _sourceBrushes[source] = b;
        }
        return b;
    }

    private void Clear()
    {
        Rows.Clear();
        _directionBytes.Clear();
        _dropped = 0;
        Counters = "";
    }

    private void Save()
    {
        var dlg = new SaveFileDialog
        {
            Filter = "Text log (*.log;*.txt)|*.log;*.txt|All files|*.*",
            FileName = $"monitor-{DateTime.Now:yyyyMMdd-HHmmss}.log",
        };
        if (dlg.ShowDialog() != true) return;
        using var w = new StreamWriter(dlg.FileName);
        foreach (var r in Rows.Where(r => PassesFilter(r.Event.Kind)))
            w.WriteLine(r.Event.ToEvent().Format());
        Status = $"Saved to {dlg.FileName}";
    }

    public async Task CloseAsync()
    {
        _cts.Cancel();
        _timer.Stop();
        if (_client is { } c) await c.DisposeAsync();
    }

    private static Brush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
