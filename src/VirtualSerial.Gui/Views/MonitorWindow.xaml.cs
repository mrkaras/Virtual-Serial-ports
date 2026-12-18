using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using VirtualSerial.Gui.ViewModels;

namespace VirtualSerial.Gui.Views;

public partial class MonitorWindow : Window
{
    private readonly MonitorViewModel _vm;
    private double _hexWidth = 330, _asciiWidth = 170;

    public MonitorWindow(string? deviceId, string? deviceName)
    {
        InitializeComponent();
        _vm = new MonitorViewModel(deviceId, deviceName, Dispatcher);
        _vm.RowsAppended += ScrollToEnd;
        _vm.ViewModeChanged += ApplyViewMode;
        _vm.Terminal.LinesAppended += ScrollTerminalToEnd;
        DataContext = _vm;
    }

    private void ScrollToEnd()
    {
        if (List.Items.Count > 0) List.ScrollIntoView(List.Items[^1]);
    }

    private void ScrollTerminalToEnd()
    {
        if (_vm.Terminal.AutoScroll && TerminalList.Items.Count > 0) TerminalList.ScrollIntoView(TerminalList.Items[^1]);
    }

    private void ApplyViewMode()
    {
        if (HexColumn.Width > 0) _hexWidth = HexColumn.Width;
        if (AsciiColumn.Width > 0) _asciiWidth = AsciiColumn.Width;
        HexColumn.Width = _vm.ViewMode == MonitorViewMode.Ascii ? 0 : _hexWidth;
        AsciiColumn.Width = _vm.ViewMode == MonitorViewMode.Hex ? 0 : _asciiWidth;
    }

    /// <summary>Enter sends; Up/Down walk through the send history.</summary>
    private void OnSendBoxKeyDown(object sender, KeyEventArgs e)
    {
        var t = _vm.Terminal;
        switch (e.Key)
        {
            case Key.Enter:
                if (t.SendCommand.CanExecute(null)) t.SendCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Up:
                t.HistoryStep(-1);
                SendBox.CaretIndex = SendBox.Text.Length;
                e.Handled = true;
                break;
            case Key.Down:
                t.HistoryStep(+1);
                SendBox.CaretIndex = SendBox.Text.Length;
                e.Handled = true;
                break;
        }
    }

    /// <summary>Ctrl+C copies the selected terminal lines.</summary>
    private void OnTerminalKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.C && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            var selected = TerminalList.SelectedItems.Cast<TerminalLine>()
                .OrderBy(l => TerminalList.Items.IndexOf(l)).ToList();
            TerminalViewModel.CopyLines(selected);
            e.Handled = true;
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _ = _vm.CloseAsync();
        base.OnClosing(e);
    }
}
