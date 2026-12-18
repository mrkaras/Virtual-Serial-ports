using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Media;
using VirtualSerial.Gui.Infrastructure;
using VirtualSerial.Monitoring;
using VirtualSerial.Protocol;

namespace VirtualSerial.Gui.ViewModels;

/// <summary>One line of the terminal view. The text grows while data of the same direction keeps arriving.</summary>
public sealed class TerminalLine : ObservableObject
{
    private readonly StringBuilder _text = new();

    public TerminalLine(DateTime time, string source, Brush brush)
    {
        Time = time.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
        Source = source;
        Brush = brush;
    }

    public string Time { get; }
    public string Source { get; }
    public Brush Brush { get; }
    public string Text => _text.ToString();
    internal int Length => _text.Length;

    internal void Append(string s) => _text.Append(s);
    internal void Append(char c) => _text.Append(c);
    internal void NotifyText() => OnPropertyChanged(nameof(Text));

    public override string ToString() => $"{Time}  {Source,-14} {Text}";
}

/// <summary>A device the terminal can send to.</summary>
public sealed class TerminalDevice(string id, string name)
{
    public string Id { get; } = id;
    public string Name { get; set; } = name;
    public bool IsRunning { get; set; }
    public List<string> Endpoints { get; set; } = new();
    public override string ToString() => Name;
}

/// <summary>
/// Serial-terminal style view of the monitored traffic: consecutive data of one direction is joined into lines,
/// broken at CR / LF / CRLF, on a change of direction, or after an idle gap. Also sends data into a device.
/// </summary>
public sealed class TerminalViewModel : ObservableObject
{
    private const int MaxLines = 5000;
    private const int MaxLineLength = 2000;
    private const long MaxHistoryBytes = 4 * 1024 * 1024;
    private const int MaxSendHistory = 50;

    public static readonly string[] Encodings = ["ASCII", "UTF-8"];
    public static readonly string[] LineEndings = ["None", "CR", "LF", "CR+LF"];

    private static readonly Brush TerminalBrush = Freeze(Color.FromRgb(0x37, 0x47, 0x4F));

    private readonly Func<string, Brush> _brushFor;
    private readonly bool _multiDevice;
    private readonly string? _fixedDeviceId;
    private readonly Func<string, string?, byte[], Task> _send;

    // Raw data kept so that changing the encoding / markers can re-render everything.
    private readonly LinkedList<MonitorEventDto> _history = new();
    private long _historyBytes;

    // Parser state.
    private readonly Dictionary<string, SourceState> _sources = new();
    private readonly HashSet<TerminalLine> _dirty = new();
    private TerminalLine? _open;          // line receiving data, null after a line end
    private TerminalLine? _lastClosed;    // for the LF of a CRLF
    private string? _currentKey;          // direction of the last data
    private DateTime _lastTime;
    private long _skipped;

    private ObservableCollection<TerminalLine> _lines = new();
    private string _encoding = "ASCII";
    private bool _showTimestamps = true;
    private bool _showLineEnds;
    private bool _autoScroll = true;
    private bool _paused;
    private string _idleGap = "100";
    private int _idleGapMs = 100;

    private TerminalDevice? _selectedDevice;
    private string? _selectedEndpoint;
    private string _sendText = "";
    private string _lineEnding = "CR";
    private bool _hexInput;
    private string _sendStatus = "";
    private readonly List<string> _sendHistory = new();
    private int _historyIndex = -1;

    private sealed class SourceState
    {
        public byte[]? LastData;
        public DateTime LastDataTime;
        public readonly HashSet<string> Targets = new();
        public bool PendingCr;
        public readonly List<byte> Utf8 = new();
        public int Utf8Expected;
    }

    public TerminalViewModel(string? fixedDeviceId, Func<string, Brush> brushFor, Func<string, string?, byte[], Task> send)
    {
        _fixedDeviceId = fixedDeviceId;
        _multiDevice = fixedDeviceId is null;
        _brushFor = brushFor;
        _send = send;
        ClearCommand = new RelayCommand(Clear);
        PauseCommand = new RelayCommand(() => Paused = !Paused);
        SendCommand = new RelayCommand(() => _ = SendAsync(), () => CanSend);
        CopyAllCommand = new RelayCommand(() => CopyLines(Lines), () => Lines.Count > 0);
    }

    public ObservableCollection<TerminalLine> Lines
    {
        get => _lines;
        private set => Set(ref _lines, value);
    }

    public RelayCommand ClearCommand { get; }
    public RelayCommand PauseCommand { get; }
    public RelayCommand SendCommand { get; }
    public RelayCommand CopyAllCommand { get; }

    /// <summary>Raised after new text was added (for autoscroll).</summary>
    public event Action? LinesAppended;

    public IReadOnlyList<string> EncodingChoices => Encodings;
    public IReadOnlyList<string> LineEndingChoices => LineEndings;

    public string Encoding { get => _encoding; set { if (Set(ref _encoding, value)) Rebuild(); } }
    public bool ShowTimestamps { get => _showTimestamps; set => Set(ref _showTimestamps, value); }
    public bool ShowLineEnds { get => _showLineEnds; set { if (Set(ref _showLineEnds, value)) Rebuild(); } }
    public bool AutoScroll { get => _autoScroll; set => Set(ref _autoScroll, value); }

    public bool Paused
    {
        get => _paused;
        set
        {
            if (!Set(ref _paused, value)) return;
            OnPropertyChanged(nameof(PauseText));
            OnPropertyChanged(nameof(PauseGlyph));
            if (!value && _skipped > 0) { SendStatus = $"{_skipped} data block(s) were skipped while paused"; _skipped = 0; }
        }
    }
    public string PauseText => Paused ? "Resume" : "Pause";
    public string PauseGlyph => Paused ? Icons.Play : Icons.Pause;

    /// <summary>Start a new line when a direction has been quiet this long (ms); 0 = never.</summary>
    public string IdleGap
    {
        get => _idleGap;
        set
        {
            if (!Set(ref _idleGap, value)) return;
            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms) && ms >= 0)
            {
                _idleGapMs = ms;
                Rebuild();
            }
        }
    }

    // ------------------------------------------------------------ incoming data

    /// <summary>Feeds a batch of monitor events (called on the UI thread by the monitor's timer).</summary>
    public void Append(IReadOnlyList<MonitorEventDto> events)
    {
        bool any = false;
        foreach (var e in events)
        {
            if (e.Kind != MonitorKind.Data || e.Data is not { Length: > 0 }) continue;
            if (Paused) { _skipped++; continue; }
            _history.AddLast(e);
            _historyBytes += e.Data.Length;
            while (_historyBytes > MaxHistoryBytes && _history.First is { } first)
            {
                _historyBytes -= first.Value.Data!.Length;
                _history.RemoveFirst();
            }
            Process(e);
            any = true;
        }
        if (!any) return;
        Flush();
        LinesAppended?.Invoke();
    }

    private void Flush()
    {
        foreach (var l in _dirty) l.NotifyText();
        _dirty.Clear();
        int overflow = Lines.Count - MaxLines;
        if (overflow <= 0) return;
        if (overflow > MaxLines / 4)
            Lines = new ObservableCollection<TerminalLine>(Lines.Skip(overflow));
        else
            for (int i = 0; i < overflow; i++) Lines.RemoveAt(0);
    }

    private void Rebuild()
    {
        // Build off-screen, then swap in one go.
        ResetParser();
        _lines = new ObservableCollection<TerminalLine>();
        foreach (var e in _history) Process(e);
        _dirty.Clear();
        if (_lines.Count > MaxLines) _lines = new ObservableCollection<TerminalLine>(_lines.Skip(_lines.Count - MaxLines));
        OnPropertyChanged(nameof(Lines));
        LinesAppended?.Invoke();
    }

    private void ResetParser()
    {
        _sources.Clear();
        _dirty.Clear();
        _open = null;
        _lastClosed = null;
        _currentKey = null;
    }

    private void Clear()
    {
        _history.Clear();
        _historyBytes = 0;
        _skipped = 0;
        ResetParser();
        Lines = new ObservableCollection<TerminalLine>();
        SendStatus = "";
    }

    private string Label(MonitorEventDto e)
    {
        var src = e.Source == "terminal" ? $"you → {e.Target}" : e.Source;
        return _multiDevice ? $"{e.DeviceName}: {src}" : src;
    }

    private void Process(MonitorEventDto e)
    {
        var data = e.Data!;
        var key = e.DeviceId + "\u0001" + e.Source;
        if (!_sources.TryGetValue(key, out var st)) _sources[key] = st = new SourceState();

        // The engine publishes one event per destination; a hub forwards each block to several endpoints.
        // Show a block once: same source, same bytes, a new target, published right after the first copy.
        var target = e.Target ?? "";
        if (st.LastData is not null && (e.Time - st.LastDataTime).TotalMilliseconds < 50 && !st.Targets.Contains(target)
            && st.LastData.AsSpan().SequenceEqual(data))
        {
            st.Targets.Add(target);
            return;
        }
        st.LastData = data;
        st.LastDataTime = e.Time;
        st.Targets.Clear();
        st.Targets.Add(target);

        // New line when the direction changes, or after an idle gap.
        if (_currentKey != key)
        {
            if (_currentKey is not null && _sources.TryGetValue(_currentKey, out var prev)) FlushUtf8(prev, null);
            _open = null;
            _lastClosed = null;
            st.PendingCr = false;
            _currentKey = key;
        }
        else if (_open is not null && _idleGapMs > 0 && (e.Time - _lastTime).TotalMilliseconds > _idleGapMs)
        {
            FlushUtf8(st, null);
            _open = null;
            _lastClosed = null;
            st.PendingCr = false;
        }
        _lastTime = e.Time;

        bool utf8 = _encoding == "UTF-8";
        string label = Label(e);
        Brush brush = e.Source == "terminal" ? TerminalBrush : _brushFor(e.Source);

        foreach (var b in data)
        {
            if (b == 0x0D)
            {
                FlushUtf8(st, e, label, brush);
                var line = Ensure(e, label, brush);
                if (_showLineEnds) line.Append("⟨CR⟩");
                CloseLine();
                st.PendingCr = true;
                continue;
            }
            if (b == 0x0A)
            {
                FlushUtf8(st, e, label, brush);
                if (st.PendingCr && _open is null && _lastClosed is not null)
                {
                    // The LF of a CRLF: the line was already ended by the CR.
                    if (_showLineEnds) { _lastClosed.Append("⟨LF⟩"); _dirty.Add(_lastClosed); }
                }
                else
                {
                    var line = Ensure(e, label, brush);
                    if (_showLineEnds) line.Append("⟨LF⟩");
                    CloseLine();
                }
                st.PendingCr = false;
                continue;
            }
            st.PendingCr = false;

            if (utf8 && b >= 0x80)
            {
                if (st.Utf8.Count > 0 && b is >= 0x80 and <= 0xBF)
                {
                    st.Utf8.Add(b);
                    if (st.Utf8.Count == st.Utf8Expected)
                    {
                        var text = DecodeUtf8(st.Utf8);
                        st.Utf8.Clear();
                        if (text is null) continue;
                        Ensure(e, label, brush).Append(text);
                    }
                    continue;
                }
                FlushUtf8(st, e, label, brush);
                int expected = b switch { >= 0xC2 and <= 0xDF => 2, >= 0xE0 and <= 0xEF => 3, >= 0xF0 and <= 0xF4 => 4, _ => 0 };
                if (expected > 0)
                {
                    st.Utf8.Add(b);
                    st.Utf8Expected = expected;
                }
                else Ensure(e, label, brush).Append(Hex(b));
                continue;
            }
            FlushUtf8(st, e, label, brush);

            var l = Ensure(e, label, brush);
            if (b is >= 0x20 and < 0x7F) l.Append((char)b);
            else if (b == 0x09) l.Append("    ");
            else l.Append(Hex(b));
        }
    }

    private static string? DecodeUtf8(List<byte> bytes)
    {
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes.ToArray());
        }
        catch (ArgumentException)
        {
            return string.Concat(bytes.Select(Hex));
        }
    }

    /// <summary>An incomplete UTF-8 sequence is shown as hex.</summary>
    private void FlushUtf8(SourceState st, MonitorEventDto? e, string label = "", Brush? brush = null)
    {
        if (st.Utf8.Count == 0) return;
        var hex = string.Concat(st.Utf8.Select(Hex));
        st.Utf8.Clear();
        if (e is not null) Ensure(e, label, brush!).Append(hex);
        else if (_open is not null) { _open.Append(hex); _dirty.Add(_open); }
    }

    private TerminalLine Ensure(MonitorEventDto e, string label, Brush brush)
    {
        if (_open is not null && _open.Length >= MaxLineLength) CloseLine();
        if (_open is null)
        {
            _open = new TerminalLine(e.Time, label, brush);
            Lines.Add(_open);
            _lastClosed = null;
        }
        _dirty.Add(_open);
        return _open;
    }

    private void CloseLine()
    {
        if (_open is not null) _lastClosed = _open;
        _open = null;
    }

    private static string Hex(byte b) => $"⟨{b:X2}⟩";

    public static void CopyLines(IEnumerable<TerminalLine> lines)
    {
        var text = string.Join(Environment.NewLine, lines.Select(l => l.ToString()));
        if (text.Length == 0) return;
        try { Clipboard.SetText(text); } catch { /* clipboard busy */ }
    }

    // ------------------------------------------------------------ sending

    public ObservableCollection<TerminalDevice> Devices { get; } = new();
    public bool ShowDeviceSelector => _multiDevice;

    public TerminalDevice? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (!Set(ref _selectedDevice, value)) return;
            RefreshEndpoints();
        }
    }

    public ObservableCollection<string> Endpoints { get; } = new();

    public string? SelectedEndpoint
    {
        get => _selectedEndpoint;
        set => Set(ref _selectedEndpoint, value);
    }

    public string SendText { get => _sendText; set => Set(ref _sendText, value ?? ""); }
    public string LineEnding { get => _lineEnding; set => Set(ref _lineEnding, value); }

    public bool HexInput
    {
        get => _hexInput;
        set { if (Set(ref _hexInput, value)) OnPropertyChanged(nameof(SendHint)); }
    }

    public string SendHint => HexInput ? "Hex bytes, e.g. 01 03 00 00 00 0A C5 CD" : "Text to send — Enter sends, Up/Down recalls";
    public string SendStatus { get => _sendStatus; private set => Set(ref _sendStatus, value); }

    public bool Connected { get; private set; }

    public bool CanSend => Connected && SelectedDevice is { IsRunning: true } && Endpoints.Count > 0;

    /// <summary>Replaces the device list (after (re)connecting).</summary>
    public void SetDevices(IEnumerable<DeviceInfo> devices, bool connected)
    {
        Connected = connected;
        var keep = SelectedDevice?.Id;
        Devices.Clear();
        foreach (var d in devices.Where(Relevant)) Devices.Add(ToDevice(d));
        SelectedDevice = Devices.FirstOrDefault(d => d.Id == keep) ?? Devices.FirstOrDefault();
        RefreshEndpoints();
        OnPropertyChanged(nameof(CanSend));
    }

    public void SetConnected(bool connected)
    {
        Connected = connected;
        OnPropertyChanged(nameof(CanSend));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    public void UpdateDevice(DeviceInfo info)
    {
        if (!Relevant(info)) return;
        var existing = Devices.FirstOrDefault(d => d.Id == info.Config.Id);
        if (existing is null)
        {
            Devices.Add(ToDevice(info));
            SelectedDevice ??= Devices[0];
        }
        else
        {
            existing.Name = info.Config.Name;
            existing.IsRunning = info.State == "Running";
            existing.Endpoints = info.Endpoints.Select(ep => ep.Name).ToList();
        }
        if (SelectedDevice?.Id == info.Config.Id) RefreshEndpoints();
    }

    public void RemoveDevice(string id)
    {
        var d = Devices.FirstOrDefault(x => x.Id == id);
        if (d is null) return;
        Devices.Remove(d);
        if (SelectedDevice == d) SelectedDevice = Devices.FirstOrDefault();
    }

    private bool Relevant(DeviceInfo d) => _fixedDeviceId is null || d.Config.Id == _fixedDeviceId;

    private static TerminalDevice ToDevice(DeviceInfo d) => new(d.Config.Id, d.Config.Name)
    {
        IsRunning = d.State == "Running",
        Endpoints = d.Endpoints.Select(ep => ep.Name).ToList(),
    };

    private void RefreshEndpoints()
    {
        var keep = SelectedEndpoint;
        var names = SelectedDevice?.Endpoints ?? new List<string>();
        if (!names.SequenceEqual(Endpoints))
        {
            Endpoints.Clear();
            foreach (var n in names) Endpoints.Add(n);
        }
        SelectedEndpoint = Endpoints.FirstOrDefault(n => n == keep) ?? Endpoints.FirstOrDefault();
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(SendTargetHint));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    public string SendTargetHint =>
        SelectedDevice is null ? "No device"
        : !SelectedDevice.IsRunning ? "Start the device to send data"
        : "Data is written to the selected endpoint, as if it came from the other side";

    private async Task SendAsync()
    {
        var device = SelectedDevice;
        if (device is null) return;
        byte[] payload;
        try
        {
            payload = BuildPayload(SendText, HexInput, LineEnding, _encoding);
        }
        catch (FormatException ex)
        {
            SendStatus = ex.Message;
            return;
        }
        if (payload.Length == 0) return;
        try
        {
            await _send(device.Id, SelectedEndpoint, payload);
            if (SendText.Length > 0)
            {
                _sendHistory.Remove(SendText);
                _sendHistory.Add(SendText);
                if (_sendHistory.Count > MaxSendHistory) _sendHistory.RemoveAt(0);
            }
            _historyIndex = -1;
            SendStatus = $"Sent {payload.Length} byte(s) to {SelectedEndpoint ?? device.Name}";
            SendText = "";
        }
        catch (Exception ex)
        {
            SendStatus = "Send failed: " + ex.Message;
        }
    }

    /// <summary>Converts the send box into bytes. Hex accepts "01 03 FF", "0x01,0x03", "0103FF".</summary>
    public static byte[] BuildPayload(string text, bool hex, string lineEnding, string encoding)
    {
        var bytes = new List<byte>();
        if (hex)
        {
            var tokens = text.Replace("0x", " ", StringComparison.OrdinalIgnoreCase)
                .Split([' ', ',', ';', ':', '-', '\t'], StringSplitOptions.RemoveEmptyEntries);
            foreach (var t in tokens)
            {
                var token = t.Length % 2 == 1 ? "0" + t : t;
                for (int i = 0; i < token.Length; i += 2)
                {
                    if (!byte.TryParse(token.AsSpan(i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
                        throw new FormatException($"'{t}' is not a hex byte. Use pairs of hex digits, e.g. 01 03 FF.");
                    bytes.Add(b);
                }
            }
        }
        else
        {
            var enc = encoding == "UTF-8" ? System.Text.Encoding.UTF8 : System.Text.Encoding.Latin1;
            bytes.AddRange(enc.GetBytes(text));
        }
        bytes.AddRange(lineEnding switch
        {
            "CR" => [0x0D],
            "LF" => [0x0A],
            "CR+LF" => [0x0D, 0x0A],
            _ => Array.Empty<byte>(),
        });
        return bytes.ToArray();
    }

    /// <summary>Up/Down in the send box: walk through what was sent before.</summary>
    public void HistoryStep(int delta)
    {
        if (_sendHistory.Count == 0) return;
        if (_historyIndex < 0) _historyIndex = _sendHistory.Count;
        _historyIndex = Math.Clamp(_historyIndex + delta, 0, _sendHistory.Count);
        SendText = _historyIndex == _sendHistory.Count ? "" : _sendHistory[_historyIndex];
    }

    private static Brush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
