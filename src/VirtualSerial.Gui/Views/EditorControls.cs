using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using VirtualSerial.Gui.Infrastructure;

namespace VirtualSerial.Gui.Views;

/// <summary>Small building blocks shared by the generated editor forms.</summary>
internal static class EditorControls
{
    private static readonly Brush HintBrush = Freeze(Color.FromRgb(0x9E, 0x9E, 0x9E));

    /// <summary>Wraps a text box with a grey hint that is shown while the box is empty.</summary>
    public static FrameworkElement WithPlaceholder(TextBox box, string hint)
    {
        var grid = new Grid();
        grid.Children.Add(box);
        if (string.IsNullOrEmpty(hint)) return grid;
        var text = new TextBlock
        {
            Text = hint,
            Foreground = HintBrush,
            FontStyle = FontStyles.Italic,
            IsHitTestVisible = false,
            Margin = new Thickness(5, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        void Update() => text.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        box.TextChanged += (_, _) => Update();
        Update();
        grid.Children.Add(text);
        return grid;
    }

    /// <summary>
    /// Editable port combo. The drop-down shows labelled <see cref="PortOption"/>s (re-computed each time it opens);
    /// the bound text, and so the stored value, is only the port name.
    /// </summary>
    public static ComboBox CreatePortCombo(object source, string path, Func<IReadOnlyList<PortOption>> options, object? tip)
    {
        var combo = new ComboBox
        {
            IsEditable = true,
            DisplayMemberPath = nameof(PortOption.Label),
            ToolTip = tip,
            MaxDropDownHeight = 320,
        };
        TextSearch.SetTextPath(combo, nameof(PortOption.Name));
        combo.SetBinding(ComboBox.TextProperty, new Binding(path)
        {
            Source = source,
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
        });
        combo.DropDownOpened += (_, _) => RefreshPortCombo(combo, options());
        RefreshPortCombo(combo, options());
        return combo;
    }

    /// <summary>Replaces the items without losing the typed text.</summary>
    public static void RefreshPortCombo(ComboBox combo, IReadOnlyList<PortOption> items)
    {
        var text = combo.Text;
        combo.ItemsSource = items;
        if (combo.Text != text) combo.Text = text;
    }

    public static Brush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
