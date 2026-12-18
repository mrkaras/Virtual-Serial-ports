using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Win32;
using VirtualSerial.Devices;
using VirtualSerial.Gui.ViewModels;
using VirtualSerial.Protocol;

namespace VirtualSerial.Gui.Views;

/// <summary>Add / edit dialog. The form is generated from the device type's field descriptors.</summary>
public partial class DeviceEditorWindow : Window
{
    private readonly DeviceConfig? _existing;
    private readonly Func<DeviceConfig, Task> _save;
    private readonly List<string> _portNames;
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(FieldViewModel Field, UIElement[] Elements)> _fields = new();

    public DeviceEditorWindow(IReadOnlyList<DeviceTypeDescriptor> types, IReadOnlyList<PortInfo> ports,
        DeviceConfig? existing, Func<DeviceConfig, Task> save)
    {
        InitializeComponent();
        _existing = existing;
        _save = save;
        _portNames = ports.Select(p => p.Name).ToList();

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

    private void OnTypeChanged(object sender, SelectionChangedEventArgs e)
    {
        // Remember what was typed so switching types back and forth does not lose it.
        foreach (var (f, _) in _fields) _values[f.Key] = f.Value;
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
            var field = new FieldViewModel(d, value);
            field.PropertyChanged += OnFieldChanged;

            FieldsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = new TextBlock
            {
                Text = field.Label,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 3, 8, 3),
                TextWrapping = TextWrapping.Wrap,
                ToolTip = string.IsNullOrEmpty(d.Help) ? null : d.Help,
            };
            Grid.SetRow(label, row);
            var editor = CreateEditor(field);
            Grid.SetRow(editor, row);
            Grid.SetColumn(editor, 1);
            FieldsGrid.Children.Add(label);
            FieldsGrid.Children.Add(editor);
            var elements = new List<UIElement> { label, editor };
            row++;

            if (!string.IsNullOrEmpty(d.Help) && d.Kind != FieldKind.Bool)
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
            _fields.Add((field, elements.ToArray()));
        }
        UpdateVisibility();
    }

    private FrameworkElement CreateEditor(FieldViewModel field)
    {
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
                var combo = new ComboBox { Margin = margin, ItemsSource = _portNames, IsEditable = true, ToolTip = tip };
                combo.SetBinding(ComboBox.TextProperty, binding);
                return combo;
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

    private void OnFieldChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FieldViewModel.Value)) UpdateVisibility();
    }

    private void UpdateVisibility()
    {
        var values = _fields.ToDictionary(f => f.Field.Key, f => f.Field.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var (field, elements) in _fields)
        {
            field.IsVisible = field.EvaluateVisibility(values);
            foreach (var el in elements) el.Visibility = field.IsVisible ? Visibility.Visible : Visibility.Collapsed;
        }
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

        var cfg = new DeviceConfig
        {
            Id = _existing?.Id ?? "",
            Type = type.Id,
            Name = NameBox.Text.Trim(),
            Enabled = EnabledBox.IsChecked == true,
        };
        foreach (var (field, _) in _fields)
        {
            if (!string.IsNullOrWhiteSpace(field.Value)) cfg.Settings[field.Key] = field.Value.Trim();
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
