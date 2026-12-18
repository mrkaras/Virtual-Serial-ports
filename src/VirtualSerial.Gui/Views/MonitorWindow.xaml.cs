using System.ComponentModel;
using System.Windows;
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
        DataContext = _vm;
    }

    private void ScrollToEnd()
    {
        if (List.Items.Count > 0) List.ScrollIntoView(List.Items[^1]);
    }

    private void ApplyViewMode()
    {
        if (HexColumn.Width > 0) _hexWidth = HexColumn.Width;
        if (AsciiColumn.Width > 0) _asciiWidth = AsciiColumn.Width;
        HexColumn.Width = _vm.ViewMode == MonitorViewMode.Ascii ? 0 : _hexWidth;
        AsciiColumn.Width = _vm.ViewMode == MonitorViewMode.Hex ? 0 : _asciiWidth;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _ = _vm.CloseAsync();
        base.OnClosing(e);
    }
}
