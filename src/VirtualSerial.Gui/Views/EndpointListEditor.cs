using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using VirtualSerial.Devices;
using VirtualSerial.Gui.Infrastructure;
using VirtualSerial.Gui.ViewModels;

namespace VirtualSerial.Gui.Views;

/// <summary>
/// Editor for <see cref="FieldKind.EndpointList"/> (hub endpoints): one row per endpoint with a kind, a main value
/// and options. The rows are written back to the field as one <see cref="EndpointSpec"/> line each.
/// </summary>
internal sealed class EndpointListEditor : DockPanel
{
    private const string RawKind = "text";

    private sealed record KindInfo(string Id, string Label, string TargetHint, string OptionsHint, string OptionsHelp);

    private static readonly KindInfo[] KindInfos =
    [
        new("virtual", "Virtual port", "COM10", "", "A new virtual COM port. No options."),
        new("existing", "Existing port", "COM3", "baud=9600 format=8N1 flow=none",
            "Options: baud=<rate>  format=8N1|8E1|7E1…  flow=none|rtscts|dtrdsr|xonxoff"),
        new("tcpserver", "TCP server", "5000", "address=0.0.0.0 protocol=raw maxclients=1 whenfull=reject",
            "Listens on a TCP port.\nOptions: address=<ip>  protocol=raw|telnet|rfc2217  maxclients=<n>  whenfull=reject|replaceoldest"),
        new("tcpclient", "TCP client", "host:port", "protocol=raw reconnect=3",
            "Connects to host:port.\nOptions: protocol=raw|telnet|rfc2217  reconnect=<seconds>"),
        new("udp", "UDP", "6000", "remote=host:port broadcast=false",
            "Local UDP port.\nOptions: remote=<host:port> (empty = reply to the last sender)  broadcast=true|false"),
        new("pipe", "Named pipe", @"\\.\pipe\name", "role=client",
            "Windows named pipe, e.g. the COM port of a virtual machine.\nOptions: role=client|server"),
        new(RawKind, "Text line", "endpoint line, e.g. tcpserver 5001", "", "Free text: one endpoint line (or a # comment)."),
    ];

    private static readonly Brush ErrorBrush = EditorControls.Freeze(Color.FromRgb(0xB7, 0x1C, 0x1C));

    private readonly FieldViewModel _field;
    private readonly PortCatalog _catalog;
    private readonly Func<IEnumerable<string>> _otherVirtualNames;
    private readonly List<Row> _rows = new();
    private readonly StackPanel _rowPanel = new();
    private readonly TextBox _textBox;
    private readonly ScrollViewer _rowScroll;
    private readonly TextBlock _summary = new() { Foreground = ErrorBrush, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
    private readonly CheckBox _textMode = new() { Content = "Edit as text", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
    private bool _updating;

    public EndpointListEditor(FieldViewModel field, PortCatalog catalog, Func<IEnumerable<string>> otherVirtualNames, bool isNew)
    {
        _field = field;
        _catalog = catalog;
        _otherVirtualNames = otherVirtualNames;
        LastChildFill = true;

        // Toolbar: Add endpoint (menu of kinds) + text mode toggle.
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        var add = new Button { Content = "Add endpoint", Tag = Icons.Add, Style = (Style)Application.Current.FindResource("GlyphButton") };
        var menu = new ContextMenu { PlacementTarget = add, Placement = PlacementMode.Bottom };
        foreach (var k in KindInfos.Where(k => k.Id != RawKind))
        {
            var item = new MenuItem { Header = k.Label, ToolTip = k.OptionsHelp };
            var kind = k.Id;
            item.Click += (_, _) => AddRow(kind);
            menu.Items.Add(item);
        }
        add.Click += (_, _) => menu.IsOpen = true;
        bar.Children.Add(add);
        bar.Children.Add(_textMode);
        SetDock(bar, Dock.Bottom);
        Children.Add(bar);

        SetDock(_summary, Dock.Bottom);
        Children.Add(_summary);

        _textBox = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            FontFamily = new FontFamily("Consolas"),
            MinHeight = 120,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Visibility = Visibility.Collapsed,
            ToolTip = "One endpoint per line. Examples:\n" + string.Join("\n", EndpointSpec.Examples),
        };
        _textBox.SetBinding(TextBox.TextProperty, new Binding(nameof(FieldViewModel.Value))
        {
            Source = field, Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
        });
        _textBox.TextChanged += (_, _) => { if (_textMode.IsChecked == true) Validate(); };
        var body = new Grid();
        body.Children.Add(_textBox);

        _rowScroll = new ScrollViewer { Content = _rowPanel, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        body.Children.Add(_rowScroll);
        Children.Add(body);  // last child: fills the remaining space

        _textMode.Checked += (_, _) =>
        {
            _rowScroll.Visibility = Visibility.Collapsed;
            _textBox.Visibility = Visibility.Visible;
            Validate();
        };
        _textMode.Unchecked += (_, _) =>
        {
            LoadRows(_field.Value);
            _textBox.Visibility = Visibility.Collapsed;
            _rowScroll.Visibility = Visibility.Visible;
        };

        LoadRows(field.Value);
        if (isNew) ReplaceTakenDefaults();
        Write();
    }

    /// <summary>Validation message for the whole list, or null when it is fine.</summary>
    public string? Error { get; private set; }

    /// <summary>Virtual port names used by the rows (for excluding them in other port pickers).</summary>
    public IEnumerable<string> VirtualNames() =>
        _textMode.IsChecked == true
            ? ParseQuiet(_field.Value).Where(s => s.Kind == "virtual").Select(s => s.Target)
            : _rows.Where(r => r.Kind == "virtual" && r.Target.Trim().Length > 0).Select(r => r.Target.Trim());

    private static IEnumerable<EndpointSpec> ParseQuiet(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            EndpointSpec? spec = null;
            try { if (line.Trim().Length > 0 && !line.TrimStart().StartsWith('#')) spec = EndpointSpec.Parse(line.Trim()); }
            catch (ArgumentException) { }
            if (spec is not null) yield return spec;
        }
    }

    // ------------------------------------------------------------ rows

    private void LoadRows(string text)
    {
        _updating = true;
        try
        {
            _rows.Clear();
            _rowPanel.Children.Clear();
            foreach (var raw in text.Replace("\r", "").Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;
                var row = new Row(this);
                if (!line.StartsWith('#') && TryParse(line) is { } spec && KindInfos.Any(k => k.Id == spec.Kind))
                {
                    row.Kind = spec.Kind;
                    row.Target = spec.Target;
                    row.Options = string.Join(" ", spec.Options.Select(kv => $"{kv.Key}={kv.Value}"));
                }
                else if (KindInfos.Any(k => k.Id != RawKind && k.Id.Equals(line, StringComparison.OrdinalIgnoreCase)))
                {
                    row.Kind = line.ToLowerInvariant();  // a kind without its value yet (incomplete row)
                }
                else
                {
                    row.Kind = RawKind;
                    row.Target = line;
                }
                AddRowControl(row);
            }
        }
        finally { _updating = false; }
        Validate();
    }

    private static EndpointSpec? TryParse(string line)
    {
        try { return EndpointSpec.Parse(line); }
        catch (ArgumentException) { return null; }
    }

    /// <summary>For a new device: the default "virtual COM10/COM11" may be taken; use free names instead.</summary>
    private void ReplaceTakenDefaults()
    {
        foreach (var row in _rows.Where(r => r.Kind == "virtual"))
        {
            if (_catalog.IsFree(row.Target) && _rows.Count(r => r.Kind == "virtual" && PortCatalog.Normalize(r.Target) == PortCatalog.Normalize(row.Target)) == 1)
                continue;
            var free = _catalog.FirstFree(AllVirtualNames(except: row));
            if (free is not null) row.SetTarget(free);
        }
    }

    private IEnumerable<string> AllVirtualNames(Row? except) =>
        _rows.Where(r => r != except && r.Kind == "virtual").Select(r => r.Target).Concat(_otherVirtualNames());

    private void AddRow(string kind)
    {
        if (_textMode.IsChecked == true) _textMode.IsChecked = false;
        var row = new Row(this) { Kind = kind };
        row.Target = kind switch
        {
            "virtual" => _catalog.FirstFree(AllVirtualNames(null)) ?? "",
            "existing" => _catalog.ExistingPorts(null).FirstOrDefault()?.Name ?? "",
            "tcpserver" => NextNumber("tcpserver", 5000),
            "udp" => NextNumber("udp", 6000),
            _ => "",
        };
        AddRowControl(row);
        Write();
        row.Focus();
    }

    private string NextNumber(string kind, int start)
    {
        var used = _rows.Where(r => r.Kind == kind).Select(r => int.TryParse(r.Target, out var n) ? n : 0).ToHashSet();
        int p = start;
        while (used.Contains(p)) p++;
        return p.ToString(CultureInfo.InvariantCulture);
    }

    private void AddRowControl(Row row)
    {
        _rows.Add(row);
        _rowPanel.Children.Add(row.Root);
    }

    private void RemoveRow(Row row)
    {
        _rows.Remove(row);
        _rowPanel.Children.Remove(row.Root);
        Write();
    }

    private void Write()
    {
        if (_updating) return;
        var lines = _rows.Select(r => r.ToLine()).Where(l => l.Length > 0);
        _updating = true;
        try { _field.Value = string.Join("\n", lines); }
        finally { _updating = false; }
        Validate();
    }

    private void Validate()
    {
        if (_textMode.IsChecked == true)
        {
            var errors = new List<string>();
            int count = 0, lineNo = 0;
            foreach (var raw in _field.Value.Split('\n'))
            {
                lineNo++;
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                count++;
                try { EndpointSpec.Parse(line); }
                catch (ArgumentException ex) { errors.Add($"Line {lineNo}: {ex.Message}"); }
            }
            if (errors.Count == 0 && count < 2) errors.Add("A hub needs at least two endpoints.");
            Error = errors.Count > 0 ? string.Join("\n", errors) : null;
            ShowSummary();
            return;
        }

        int valid = 0;
        bool anyRowError = false;
        foreach (var row in _rows)
        {
            var err = row.Check();
            if (err is null && !row.IsComment) valid++;
            if (err is not null) anyRowError = true;
            row.ShowError(err);
        }
        Error = anyRowError ? "Fix the endpoints marked in red."
            : valid < 2 ? "A hub needs at least two endpoints."
            : null;
        ShowSummary();
    }

    private void ShowSummary()
    {
        _summary.Text = Error ?? "";
        _summary.Visibility = Error is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private string? CheckDuplicateVirtual(Row row)
    {
        if (row.Kind != "virtual" || row.Target.Trim().Length == 0) return null;
        var name = PortCatalog.Normalize(row.Target);
        if (_rows.Count(r => r.Kind == "virtual" && PortCatalog.Normalize(r.Target) == name) > 1) return $"{name} is listed twice.";
        if (_otherVirtualNames().Any(n => PortCatalog.Normalize(n) == name)) return $"{name} is used by another field.";
        if (!_catalog.IsFree(name)) return $"{name} already exists or belongs to another device. Choose a free name.";
        return null;
    }

    // ------------------------------------------------------------ one row

    private sealed class Row : ObservableObject
    {
        private readonly EndpointListEditor _owner;
        private readonly ComboBox _kindCombo;
        private readonly ContentControl _targetHost = new() { Margin = new Thickness(4, 0, 0, 0), IsTabStop = false };
        private readonly TextBox _options = new();
        private readonly FrameworkElement _optionsHost;
        private readonly TextBlock _optionsHint;
        private readonly TextBlock _error = new()
        {
            Foreground = ErrorBrush, FontSize = 11, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed,
            Margin = new Thickness(2, 1, 0, 0),
        };
        private string _kind = "virtual";
        private string _target = "";
        private Control? _targetControl;

        public Row(EndpointListEditor owner)
        {
            _owner = owner;
            Root = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 90 });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.3, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _kindCombo = new ComboBox
            {
                ItemsSource = KindInfos,
                DisplayMemberPath = nameof(KindInfo.Label),
                SelectedValuePath = nameof(KindInfo.Id),
                ToolTip = "Endpoint kind",
            };
            _kindCombo.SelectionChanged += (_, _) =>
            {
                if (_kindCombo.SelectedValue is string k && k != _kind) ChangeKind(k);
            };
            grid.Children.Add(_kindCombo);

            Grid.SetColumn(_targetHost, 1);
            grid.Children.Add(_targetHost);

            _options.SetBinding(TextBox.TextProperty, new Binding(nameof(Options))
            {
                Source = this, Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
            });
            _optionsHost = EditorControls.WithPlaceholder(_options, "");
            _optionsHint = new TextBlock
            {
                Foreground = Brushes.Gray, FontStyle = FontStyles.Italic, IsHitTestVisible = false,
                Margin = new Thickness(5, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            ((Grid)_optionsHost).Children.Add(_optionsHint);
            _options.TextChanged += (_, _) => UpdateOptionsHint();
            _optionsHost.Margin = new Thickness(4, 0, 0, 0);
            Grid.SetColumn(_optionsHost, 2);
            grid.Children.Add(_optionsHost);

            var remove = new Button
            {
                Content = Icons.Delete,
                Style = (Style)Application.Current.FindResource("IconOnlyButton"),
                Margin = new Thickness(4, 0, 0, 0),
                ToolTip = "Remove this endpoint",
            };
            remove.Click += (_, _) => _owner.RemoveRow(this);
            Grid.SetColumn(remove, 3);
            grid.Children.Add(remove);

            Root.Children.Add(grid);
            Root.Children.Add(_error);
            PropertyChanged += (_, _) => _owner.Write();
            ApplyKind();
        }

        public StackPanel Root { get; }

        public string Kind
        {
            get => _kind;
            set { _kind = value; ApplyKind(); }
        }

        public string Target
        {
            get => _target;
            set => Set(ref _target, value ?? "");
        }

        private string _optionsText = "";
        public string Options
        {
            get => _optionsText;
            set => Set(ref _optionsText, value ?? "");
        }

        public bool IsComment => _kind == RawKind && (_target.Trim().Length == 0 || _target.TrimStart().StartsWith('#'));

        public void SetTarget(string value) => Target = value;

        public void Focus() => _targetControl?.Focus();

        private KindInfo Info => KindInfos.First(k => k.Id == _kind);

        private void ChangeKind(string kind)
        {
            var oldKind = _kind;
            if (oldKind == RawKind && TryParse(_target) is { } spec && KindInfos.Any(k => k.Id == spec.Kind))
            {
                // Turning a text line into a structured row: take what it says.
                _target = spec.Target;
                _optionsText = string.Join(" ", spec.Options.Select(kv => $"{kv.Key}={kv.Value}"));
            }
            else if (kind == RawKind)
            {
                _target = ToLine();
                _optionsText = "";
            }
            else
            {
                // Values rarely make sense across kinds; keep port names between virtual/existing only.
                bool portToPort = oldKind is "virtual" or "existing" && kind is "virtual" or "existing";
                if (!portToPort) _target = "";
                _optionsText = "";
            }
            _kind = kind;
            ApplyKind();
            OnPropertyChanged(nameof(Options));
            OnPropertyChanged(nameof(Target));
        }

        private void ApplyKind()
        {
            if (!Equals(_kindCombo.SelectedValue, _kind)) _kindCombo.SelectedValue = _kind;
            var info = Info;
            _kindCombo.ToolTip = info.OptionsHelp;
            if (_kind is "virtual" or "existing")
            {
                var role = _kind == "virtual" ? PortCatalog.RoleVirtual : PortCatalog.RoleExisting;
                _targetControl = EditorControls.CreatePortCombo(this, nameof(Target),
                    () => _owner._catalog.Options(role, _owner.AllVirtualNames(this), _target),
                    _kind == "virtual" ? "Name of the new virtual port (free names are listed)" : "A port that exists on this computer");
            }
            else
            {
                var box = new TextBox { ToolTip = info.OptionsHelp };
                box.SetBinding(TextBox.TextProperty, new Binding(nameof(Target))
                {
                    Source = this, Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
                });
                _targetControl = box;
            }
            _targetHost.Content = _targetControl is TextBox tb ? EditorControls.WithPlaceholder(tb, info.TargetHint) : _targetControl;

            bool hasOptions = info.OptionsHint.Length > 0;
            _optionsHost.Visibility = hasOptions ? Visibility.Visible : Visibility.Hidden;
            _options.ToolTip = info.OptionsHelp;
            Grid.SetColumnSpan(_targetHost, _kind == RawKind ? 2 : 1);
            if (_kind == RawKind) _optionsHost.Visibility = Visibility.Collapsed;
            UpdateOptionsHint();
        }

        private void UpdateOptionsHint()
        {
            _optionsHint.Text = Info.OptionsHint;
            _optionsHint.Visibility = _options.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        public string ToLine()
        {
            if (_kind == RawKind) return _target.Trim();
            var t = _target.Trim();
            var o = _optionsText.Trim();
            if (t.Length == 0 && o.Length == 0) return _kind;  // incomplete row: kept, and reported as such
            return o.Length > 0 ? $"{_kind} {t} {o}" : $"{_kind} {t}";
        }

        public string? Check()
        {
            if (IsComment) return null;
            var t = _target.Trim();
            if (_kind != RawKind && t.Length == 0)
                return _kind switch
                {
                    "virtual" or "existing" => "Enter a port name, e.g. " + Info.TargetHint,
                    "tcpserver" or "udp" => "Enter a port number, e.g. " + Info.TargetHint,
                    "tcpclient" => "Enter host:port, e.g. 192.168.1.50:4001",
                    _ => @"Enter a pipe name, e.g. \\.\pipe\vm-com1",
                };
            if (t.Contains(' ') && _kind != RawKind) return "The main value must not contain spaces.";
            try { EndpointSpec.Parse(ToLine()); }
            catch (ArgumentException ex) { return ex.Message; }
            return _owner.CheckDuplicateVirtual(this);
        }

        public void ShowError(string? error)
        {
            _error.Text = error ?? "";
            _error.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
        }
    }
}
