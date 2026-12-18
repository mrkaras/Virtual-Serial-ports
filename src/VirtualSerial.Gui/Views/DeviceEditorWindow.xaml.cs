using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using Microsoft.Win32;
using VirtualSerial.Devices;
using VirtualSerial.Gui.Infrastructure;
using VirtualSerial.Gui.ViewModels;
using VirtualSerial.Protocol;

namespace VirtualSerial.Gui.Views;

/// <summary>Add / edit dialog. The form is generated from the device type's field descriptors.</summary>
public partial class DeviceEditorWindow : Window
{
    private sealed class FieldEntry
    {
        public required FieldViewModel Field { get; init; }
        public UIElement[] Elements { get; set; } = [];
        public ComboBox? PortCombo { get; set; }
        public EndpointListEditor? Endpoints { get; set; }
    }

    private readonly DeviceConfig? _existing;
    private readonly Func<DeviceConfig, Task> _save;
    private readonly PortCatalog _catalog;
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FieldEntry> _fields = new();

    public DeviceEditorWindow(IReadOnlyList<DeviceTypeDescriptor> types, IReadOnlyList<PortInfo> ports,
        IReadOnlyList<DeviceInfo> devices, DeviceConfig? existing, Func<DeviceConfig, Task> save)
    {
        InitializeComponent();
        _existing = existing;
        _save = save;
        _catalog = new PortCatalog(ports, devices, existing?.Id);

        TypeCombo.ItemsSource = types;
        if (existing is not null)
        {
            Title = $"Edit device — {existing.Name}";
            foreach (var kv in existing.Settings) _values[kv.Key] = kv.Value;
            NameBox.Text = existing.Name;
            EnabledBox.IsChecked = existing.Enabled;
            TypeCombo.SelectedItem = types.FirstOrDefault(t => t.Id.Equals(existing.Type, StringComparison.OrdinalIgnoreCase));
            TypeCombo.IsEnabled = false;
        }
        else
        {
            Title = "Add device";
            TypeCombo.SelectedIndex = types.Count > 0 ? 0 : -1;
        }
    }

    private DeviceTypeDescriptor? SelectedType => TypeCombo.SelectedItem as DeviceTypeDescriptor;
    private bool IsNew => _existing is null;

    private void OnTypeChanged(object sender, SelectionChangedEventArgs e)
    {
        // Remember what was typed so switching types back and forth does not lose it.
        foreach (var f in _fields) _values[f.Field.Key] = f.Field.Value;
        BuildForm();
    }

    private void BuildForm()
    {
        _fields.Clear();
        FieldsGrid.Children.Clear();
        FieldsGrid.RowDefinitions.Clear();
        ErrorText.Text = "";
        var type = SelectedType;
        TypeDescription.Text = type?.Description ?? "";
        if (type is null) return;

        int row = 0;
        foreach (var d in type.Fields)
        {
            var value = _values.TryGetValue(d.Key, out var v) ? v : d.Default;
            var entry = new FieldEntry { Field = new FieldViewModel(d, value) };
            entry.Field.PropertyChanged += (_, e) => OnFieldChanged(entry, e);
            _fields.Add(entry);

            FieldsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = new TextBlock
            {
                Text = entry.Field.Label,
                VerticalAlignment = d.Kind == FieldKind.EndpointList ? VerticalAlignment.Top : VerticalAlignment.Center,
                Margin = new Thickness(0, d.Kind == FieldKind.EndpointList ? 6 : 3, 8, 3),
                TextWrapping = TextWrapping.Wrap,
                ToolTip = string.IsNullOrEmpty(d.Help) ? null : d.Help,
            };
            Grid.SetRow(label, row);
            var editor = CreateEditor(entry);
            Grid.SetRow(editor, row);
            Grid.SetColumn(editor, 1);
            FieldsGrid.Children.Add(label);
            FieldsGrid.Children.Add(editor);
            var elements = new List<UIElement> { label, editor };
            row++;

            // The endpoint editor explains itself (placeholders and tooltips); other fields show their help below.
            if (!string.IsNullOrEmpty(d.Help) && d.Kind is not FieldKind.Bool and not FieldKind.EndpointList)
            {
                FieldsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var help = new TextBlock
                {
                    Text = d.Help,
                    Foreground = System.Windows.Media.Brushes.Gray,
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 4),
                };
                Grid.SetRow(help, row);
                Grid.SetColumn(help, 1);
                FieldsGrid.Children.Add(help);
                elements.Add(help);
                row++;
            }
            entry.Elements = elements.ToArray();
        }

        // New device: suggest free names for the virtual ports it needs.
        if (IsNew)
        {
            foreach (var f in _fields.Where(f => f.Field.Descriptor.Kind == FieldKind.PortName && f.Field.Value.Trim().Length == 0
                                                 && RoleOf(f.Field) == PortCatalog.RoleVirtual))
            {
                if (_catalog.FirstFree(OtherVirtualNames(f)) is { } free) f.Field.Value = free;
            }
        }
        RefreshPortCombos();
        UpdateVisibility();
    }

    // ------------------------------------------------------------ ports

    /// <summary>"virtual" or "existing": fixed by the descriptor, or taken from the sibling "{Key}Mode" field.</summary>
    private string RoleOf(FieldViewModel field)
    {
        if (field.Descriptor.PortRole is { Length: > 0 } role) return role.ToLowerInvariant();
        var modeKey = field.Key + "Mode";
        string? mode = _fields.FirstOrDefault(f => f.Field.Key.Equals(modeKey, StringComparison.OrdinalIgnoreCase))?.Field.Value;
        if (mode is null)
        {
            var d = SelectedType?.Fields.FirstOrDefault(f => f.Key.Equals(modeKey, StringComparison.OrdinalIgnoreCase));
            mode = d is null ? null : _values.TryGetValue(d.Key, out var v) ? v : d.Default;
        }
        return string.Equals(mode, PortCatalog.RoleExisting, StringComparison.OrdinalIgnoreCase)
            ? PortCatalog.RoleExisting : PortCatalog.RoleVirtual;
    }

    /// <summary>Virtual port names used by the other fields of this form.</summary>
    private IEnumerable<string> OtherVirtualNames(FieldEntry? except)
    {
        foreach (var f in _fields)
        {
            if (f == except) continue;
            switch (f.Field.Descriptor.Kind)
            {
                case FieldKind.PortName when RoleOf(f.Field) == PortCatalog.RoleVirtual && f.Field.Value.Trim().Length > 0:
                    yield return f.Field.Value.Trim();
                    break;
                case FieldKind.PortList:
                    foreach (var n in SplitPortList(f.Field.Value)) yield return n;
                    break;
                case FieldKind.EndpointList when f.Endpoints is not null:
                    foreach (var n in f.Endpoints.VirtualNames()) yield return n;
                    break;
            }
        }
    }

    private static IEnumerable<string> SplitPortList(string text) =>
        text.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private IReadOnlyList<PortOption> PortOptionsFor(FieldEntry entry) =>
        _catalog.Options(RoleOf(entry.Field), OtherVirtualNames(entry), entry.Field.Value);

    private void RefreshPortCombos()
    {
        foreach (var f in _fields.Where(f => f.PortCombo is not null))
            EditorControls.RefreshPortCombo(f.PortCombo!, PortOptionsFor(f));
    }

    // ------------------------------------------------------------ editors

    private FrameworkElement CreateEditor(FieldEntry entry)
    {
        var field = entry.Field;
        var d = field.Descriptor;
        var margin = new Thickness(0, 3, 0, 3);
        var binding = new Binding(nameof(FieldViewModel.Value))
        {
            Source = field,
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
        };
        string? tip = string.IsNullOrEmpty(d.Help) ? null : d.Help;

        switch (d.Kind)
        {
            case FieldKind.Bool:
            {
                var cb = new CheckBox { Margin = margin, VerticalAlignment = VerticalAlignment.Center, ToolTip = tip, Content = d.Help };
                cb.SetBinding(CheckBox.IsCheckedProperty, new Binding(nameof(FieldViewModel.BoolValue)) { Source = field, Mode = BindingMode.TwoWay });
                return cb;
            }
            case FieldKind.Choice:
            {
                var choices = (d.Choices ?? []).ToList();
                if (field.Value.Length > 0 && !choices.Contains(field.Value, StringComparer.OrdinalIgnoreCase)) choices.Add(field.Value);
                // Formats may be custom (e.g. 5N1); other choices are strict.
                bool editable = d.Key.EndsWith("Format", StringComparison.OrdinalIgnoreCase);
                var combo = new ComboBox { Margin = margin, ItemsSource = choices, IsEditable = editable, ToolTip = tip };
                if (editable) combo.SetBinding(ComboBox.TextProperty, binding);
                else combo.SetBinding(ComboBox.SelectedItemProperty, new Binding(nameof(FieldViewModel.Value)) { Source = field, Mode = BindingMode.TwoWay });
                return combo;
            }
            case FieldKind.PortName:
            {
                var combo = EditorControls.CreatePortCombo(field, nameof(FieldViewModel.Value), () => PortOptionsFor(entry), tip);
                combo.Margin = margin;
                entry.PortCombo = combo;
                return combo;
            }
            case FieldKind.PortList:
                return CreatePortListEditor(entry, binding, tip, margin);
            case FieldKind.EndpointList:
            {
                var editor = new EndpointListEditor(field, _catalog, () => OtherVirtualNames(entry), IsNew) { Margin = margin };
                entry.Endpoints = editor;
                return editor;
            }
            case FieldKind.FilePath:
            {
                var panel = new DockPanel { Margin = margin };
                var browse = new Button { Content = "…", Width = 28, Margin = new Thickness(4, 0, 0, 0) };
                DockPanel.SetDock(browse, Dock.Right);
                var box = new TextBox { ToolTip = tip };
                box.SetBinding(TextBox.TextProperty, binding);
                browse.Click += (_, _) =>
                {
                    var dlg = new SaveFileDialog
                    {
                        Filter = "Log files (*.log;*.txt)|*.log;*.txt|All files|*.*",
                        OverwritePrompt = false,
                        FileName = field.Value,
                    };
                    if (dlg.ShowDialog(this) == true) field.Value = dlg.FileName;
                };
                panel.Children.Add(browse);
                panel.Children.Add(box);
                return panel;
            }
            default:
            {
                var box = new TextBox { Margin = margin, ToolTip = tip };
                box.SetBinding(TextBox.TextProperty, binding);
                return box;
            }
        }
    }

    /// <summary>Comma separated list of new virtual ports, with a "+" menu of free names.</summary>
    private FrameworkElement CreatePortListEditor(FieldEntry entry, Binding binding, string? tip, Thickness margin)
    {
        var field = entry.Field;
        var panel = new DockPanel { Margin = margin };
        var add = new Button
        {
            Content = Icons.Add,
            Style = (Style)FindResource("IconOnlyButton"),
            Margin = new Thickness(4, 0, 0, 0),
            ToolTip = "Add a free port name",
        };
        DockPanel.SetDock(add, Dock.Right);
        var menu = new ContextMenu { PlacementTarget = add, Placement = PlacementMode.Bottom };
        add.Click += (_, _) =>
        {
            menu.Items.Clear();
            var inList = SplitPortList(field.Value).ToList();
            var free = _catalog.FreeNames(OtherVirtualNames(entry).Concat(inList), null).Take(24).ToList();
            if (free.Count == 0) menu.Items.Add(new MenuItem { Header = "No free names", IsEnabled = false });
            foreach (var option in free)
            {
                var item = new MenuItem { Header = option.Label };
                item.Click += (_, _) =>
                {
                    var current = field.Value.Trim().TrimEnd(',', ';').Trim();
                    field.Value = current.Length == 0 ? option.Name : $"{current}, {option.Name}";
                };
                menu.Items.Add(item);
            }
            menu.IsOpen = true;
        };
        var box = new TextBox { ToolTip = tip };
        box.SetBinding(TextBox.TextProperty, binding);
        panel.Children.Add(add);
        panel.Children.Add(EditorControls.WithPlaceholder(box, "COM20, COM21"));
        return panel;
    }

    private void OnFieldChanged(FieldEntry entry, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(FieldViewModel.Value)) return;
        // A "{port}Mode" switch changes what the port combo offers (free names vs. existing ports).
        if (entry.Field.Key.EndsWith("Mode", StringComparison.OrdinalIgnoreCase))
        {
            var portKey = entry.Field.Key[..^4];
            var port = _fields.FirstOrDefault(f => f.Field.Key.Equals(portKey, StringComparison.OrdinalIgnoreCase));
            if (port?.PortCombo is { } combo) EditorControls.RefreshPortCombo(combo, PortOptionsFor(port));
        }
        UpdateVisibility();
    }

    private void UpdateVisibility()
    {
        var values = _fields.ToDictionary(f => f.Field.Key, f => f.Field.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var f in _fields)
        {
            f.Field.IsVisible = f.Field.EvaluateVisibility(values);
            foreach (var el in f.Elements) el.Visibility = f.Field.IsVisible ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    // ------------------------------------------------------------ validation / save

    private string? ValidatePorts()
    {
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in _fields.Where(f => f.Field.IsVisible))
        {
            var d = f.Field.Descriptor;
            IEnumerable<string> names = d.Kind switch
            {
                FieldKind.PortName when RoleOf(f.Field) == PortCatalog.RoleVirtual => [f.Field.Value.Trim()],
                FieldKind.PortList => SplitPortList(f.Field.Value),
                _ => [],
            };
            foreach (var raw in names.Where(n => n.Length > 0))
            {
                var name = PortCatalog.Normalize(raw);
                if (seen.TryGetValue(name, out var other))
                    return $"{name} is used twice ({other} and {d.Label}).";
                seen[name] = d.Label;
                if (!_catalog.IsFree(name))
                    return $"{d.Label}: {name} already exists or belongs to another device. Pick a free name from the list.";
            }
            if (f.Endpoints?.Error is { } err) return $"{d.Label}: {err}";
        }
        return null;
    }

    private async void OnOk(object sender, RoutedEventArgs e)
    {
        var type = SelectedType;
        if (type is null)
        {
            ErrorText.Text = "Choose a device type.";
            return;
        }
        var missing = _fields.Where(f => f.Field.IsVisible && f.Field.Descriptor.Required && string.IsNullOrWhiteSpace(f.Field.Value))
            .Select(f => f.Field.Descriptor.Label).ToList();
        if (missing.Count > 0)
        {
            ErrorText.Text = "Required: " + string.Join(", ", missing);
            return;
        }
        if (ValidatePorts() is { } portError)
        {
            ErrorText.Text = portError;
            return;
        }

        var cfg = new DeviceConfig
        {
            Id = _existing?.Id ?? "",
            Type = type.Id,
            Name = NameBox.Text.Trim(),
            Enabled = EnabledBox.IsChecked == true,
        };
        foreach (var f in _fields)
        {
            if (!string.IsNullOrWhiteSpace(f.Field.Value)) cfg.Settings[f.Field.Key] = f.Field.Value.Trim();
        }

        OkButton.IsEnabled = false;
        ErrorText.Text = "Applying…";
        try
        {
            await _save(cfg);
            DialogResult = true;
        }
        catch (Exception ex)
        {
            ErrorText.Text = ex.Message;
        }
        finally
        {
            OkButton.IsEnabled = true;
        }
    }
}
