using System.Windows;
using System.Windows.Threading;
using VirtualSerial.Protocol;

namespace VirtualSerial.Gui;

public partial class App : Application
{
    /// <summary>Control pipe of the service. Override with "--pipe &lt;name&gt;" (e.g. for an engine started with "vsp run --pipe").</summary>
    public static string PipeName { get; private set; } = ControlProtocol.PipeName;

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnUnhandled;
        var args = e.Args;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--pipe", StringComparison.OrdinalIgnoreCase)) PipeName = args[i + 1];
        }
        base.OnStartup(e);
    }

    private static void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(e.Exception.Message, "VirtualSerial", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
