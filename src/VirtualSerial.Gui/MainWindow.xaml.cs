using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using VirtualSerial.Gui.ViewModels;

namespace VirtualSerial.Gui;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel(Dispatcher);
        DataContext = _vm;
    }

    private void OnGridDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_vm.EditCommand.CanExecute(null)) _vm.EditCommand.Execute(null);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _ = _vm.ShutdownAsync();
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        Application.Current.Shutdown();
    }
}
