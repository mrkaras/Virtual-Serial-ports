using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using VirtualSerial.Devices;
using VirtualSerial.Gui.Infrastructure;
using VirtualSerial.Gui.Views;
using VirtualSerial.Protocol;

namespace VirtualSerial.Gui.ViewModels;

public sealed class MainViewModel : ObservableObject
{
    internal const string NotRunningMessage =
        "The VirtualSerial service is not running. Start the service (services.msc → VirtualSerial, or scripts\\install.ps1 to install it). " +
        "Retrying every few seconds…";

    internal const string AccessDeniedMessage =
        "You don't have access to the VirtualSerial service. Ask an administrator to add you (or a group you are in) to " +
        "VirtualSerial:ControlAccess in the service's appsettings.json. Retrying every few seconds…";

    /// <summary>User-facing text for a failed connection attempt (no elevation is ever needed for the app itself).</summary>
    internal static string ConnectionMessage(Exception ex) =>
        ex is UnauthorizedAccessException ? AccessDeniedMessage : NotRunningMessage;

    private const int PortRefreshTicks = 5; // ports are listed every 5th refresh (10 s)

    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _refreshTimer;
    private readonly CancellationTokenSource _cts = new();
    private ControlClient? _client;
    private DeviceRowViewModel? _selected;
    private string _status = "Connecting…";
    private string _hostStatus = "";
    private string _connectionProblem = "";
    private string _stalePorts = "";
    private bool _connected;
    private bool _busy;
    private bool _serviceCanCreatePorts = true;
    private bool _driverInstalled = true;
    private int _tick;

    public MainViewModel(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        AddCommand = new RelayCommand(() => _ = AddAsync(), () => Connected);
        EditCommand = new RelayCommand(() => _ = EditAsync(), () => Connected && Selected is not null);
        RemoveCommand = new RelayCommand(() => _ = RemoveAsync(), () => Connected && Selected is not null);
        StartCommand = new RelayCommand(() => _ = RunAsync(c => c.StartDeviceAsync(Selected!.Id)), () => Connected && Selected is { IsRunning: false });
        StopCommand = new RelayCommand(() => _ = RunAsync(c => c.StopDeviceAsync(Selected!.Id)), () => Connected && Selected is { IsRunning: true });
        MonitorCommand = new RelayCommand(() => OpenMonitor(Selected), () => Connected && Selected is not null);
        MonitorAllCommand = new RelayCommand(() => OpenMonitor(null), () => Connected);
        ImportCommand = new RelayCommand(() => _ = ImportAsync(), () => Connected);
        ExportCommand = new RelayCommand(() => _ = ExportAsync(), () => Connected);
        CleanupPortsCommand = new RelayCommand(() => _ = CleanupPortsAsync(), () => Connected && !Busy);

        _refreshTimer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => _ = RefreshAsync(), dispatcher);
        _ = ConnectLoopAsync();
    }

    public ObservableCollection<DeviceRowViewModel> Devices { get; } = new();
    public List<DeviceTypeDescriptor> Types { get; private set; } = new();

    public DeviceRowViewModel? Selected
    {
        get => _selected;
        set => Set(ref _selected, value);
    }

    public string Status { get => _status; private set => Set(ref _status, value); }
    public string HostStatus { get => _hostStatus; private set => Set(ref _hostStatus, value); }
    public bool Connected
    {
        get => _connected;
        private set { if (Set(ref _connected, value)) OnBannersChanged(); }
    }
    public bool Busy { get => _busy; private set => Set(ref _busy, value); }

    /// <summary>Why the app is not connected (shown as a banner), empty while connected.</summary>
    public string ConnectionProblem
    {
        get => _connectionProblem;
        private set { if (Set(ref _connectionProblem, value)) OnBannersChanged(); }
    }
    public bool ShowConnectionProblem => !Connected && ConnectionProblem.Length > 0;

    /// <summary>Comma separated left-over virtual ports (no device owns them), empty if none.</summary>
    public string StalePorts
    {
        get => _stalePorts;
        private set { if (Set(ref _stalePorts, value)) OnBannersChanged(); }
    }
    public bool HasStalePorts => Connected && StalePorts.Length > 0;

    /// <summary>False when the service runs without the rights to create virtual ports, or the driver is missing.</summary>
    public bool ServiceCanCreatePorts
    {
        get => _serviceCanCreatePorts;
        private set { if (Set(ref _serviceCanCreatePorts, value)) OnBannersChanged(); }
    }
    public bool DriverInstalled
    {
        get => _driverInstalled;
        private set { if (Set(ref _driverInstalled, value)) OnBannersChanged(); }
    }
    public bool ShowServiceWarning => Connected && (!ServiceCanCreatePorts || !DriverInstalled);
    public string ServiceWarning =>
        !ServiceCanCreatePorts
            ? "The VirtualSerial service is not running elevated, so virtual ports are unavailable. Devices using existing ports or the network still work. " +
              "Run the service as an installed Windows service (LocalSystem) — the app itself never needs administrator rights."
            : "The virtual port driver is not installed, so virtual ports are unavailable. An administrator can install it with scripts\\install-driver.ps1.";

    private void OnBannersChanged()
    {
        OnPropertyChanged(nameof(ShowConnectionProblem));
        OnPropertyChanged(nameof(HasStalePorts));
        OnPropertyChanged(nameof(ShowServiceWarning));
        OnPropertyChanged(nameof(ServiceWarning));
    }

    public RelayCommand AddCommand { get; }
    public RelayCommand EditCommand { get; }
    public RelayCommand RemoveCommand { get; }
    public RelayCommand StartCommand { get; }
    public RelayCommand StopCommand { get; }
    public RelayCommand MonitorCommand { get; }
    public RelayCommand MonitorAllCommand { get; }
    public RelayCommand ImportCommand { get; }
    public RelayCommand ExportCommand { get; }
    public RelayCommand CleanupPortsCommand { get; }

    public ControlClient? Client => _client;

    // ------------------------------------------------------------ connection

    private async Task ConnectLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            if (_client is null)
            {
                try
                {
                    var client = await ControlClient.ConnectAsync(App.PipeName, timeoutMs: 1500, ct: _cts.Token);
                    await OnConnectedAsync(client);
                }
                catch (OperationCanceledException) when (_cts.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    ConnectionProblem = ConnectionMessage(ex);
                    Status = ex is UnauthorizedAccessException ? "Access to the service denied" : "Service not running";
                }
            }
            try { await Task.Delay(3000, _cts.Token); } catch { return; }
        }
    }

    private async Task OnConnectedAsync(ControlClient client)
    {
        client.DeviceChanged += info => _dispatcher.BeginInvoke(() => ApplyDevice(info));
        client.DeviceRemoved += id => _dispatcher.BeginInvoke(() => RemoveRow(id));
        client.Disconnected += () => _dispatcher.BeginInvoke(() => OnDisconnected(client));

        var info = await client.GetInfoAsync();
        Types = await client.ListTypesAsync();
        var devices = await client.ListDevicesAsync();
        await client.SubscribeAsync(new SubscribeParams { Devices = true });

        _client = client;
        Connected = true;
        ConnectionProblem = "";
        Status = "Connected to the VirtualSerial service";
        ServiceCanCreatePorts = info.IsAdministrator;
        DriverInstalled = info.DriverStaged;
        HostStatus = $"Service v{info.Version}: " +
                     (info.IsAdministrator && info.DriverStaged ? "running, can create virtual ports"
                      : info.IsAdministrator ? "running, virtual port driver not installed"
                      : "running without elevation, virtual ports unavailable") +
                     $"   ·   Config: {info.ConfigPath}";

        var selectedId = Selected?.Id;
        Devices.Clear();
        foreach (var d in devices) ApplyDevice(d);
        Selected = Devices.FirstOrDefault(d => d.Id == selectedId) ?? Devices.FirstOrDefault();
        _refreshTimer.Start();
        _ = RefreshPortsAsync();
        CommandManagerInvalidate();
    }

    private void OnDisconnected(ControlClient client)
    {
        if (!ReferenceEquals(_client, client)) return;
        _client = null;
        Connected = false;
        _refreshTimer.Stop();
        Status = "Connection to the service lost — reconnecting…";
        ConnectionProblem = NotRunningMessage;
        HostStatus = "";
        _ = client.DisposeAsync().AsTask();
        CommandManagerInvalidate();
    }

    private static void CommandManagerInvalidate() => System.Windows.Input.CommandManager.InvalidateRequerySuggested();

    private async Task RefreshAsync()
    {
        var c = _client;
        if (c is null) return;
        try
        {
            var devices = await c.ListDevicesAsync();
            foreach (var d in devices) ApplyDevice(d);
            foreach (var row in Devices.Where(r => devices.All(d => d.Config.Id != r.Id)).ToList()) Devices.Remove(row);
        }
        catch { /* disconnect handling does the rest */ }
        if (++_tick % PortRefreshTicks == 0) await RefreshPortsAsync();
    }

    /// <summary>Updates the left-over port notice.</summary>
    private async Task<List<PortInfo>> RefreshPortsAsync()
    {
        var c = _client;
        if (c is null) return new();
        var ports = await SafePortsAsync(c);
        StalePorts = string.Join(", ", ports.Where(p => p.Kind == "stale").Select(p => p.Name));
        return ports;
    }

    private string TypeName(string id) =>
        Types.FirstOrDefault(t => t.Id.Equals(id, StringComparison.OrdinalIgnoreCase))?.DisplayName ?? id;

    private void ApplyDevice(DeviceInfo info)
    {
        var row = Devices.FirstOrDefault(r => r.Id == info.Config.Id);
        if (row is null) Devices.Add(new DeviceRowViewModel(info, TypeName(info.Config.Type)));
        else row.Update(info, TypeName(info.Config.Type));
        CommandManagerInvalidate();
    }

    private void RemoveRow(string id)
    {
        var row = Devices.FirstOrDefault(r => r.Id == id);
        if (row is not null) Devices.Remove(row);
    }

    // ------------------------------------------------------------ actions

    private async Task RunAsync(Func<ControlClient, Task<DeviceInfo>> action)
    {
        var c = _client;
        if (c is null) return;
        Busy = true;
        try
        {
            ApplyDevice(await action(c));
        }
        catch (Exception ex)
        {
            ShowError(ex);
            await RefreshAsync();
        }
        finally
        {
            Busy = false;
        }
    }

    private async Task AddAsync()
    {
        var c = _client;
        if (c is null) return;
        var ports = await RefreshPortsAsync();
        var dlg = new DeviceEditorWindow(Types, ports, Devices.Select(d => d.Info).ToList(), existing: null, save: async cfg =>
        {
            var info = await c.CreateDeviceAsync(cfg, cfg.Enabled);
            ApplyDevice(info);
            Selected = Devices.FirstOrDefault(d => d.Id == info.Config.Id) ?? Selected;
        })
        { Owner = Application.Current.MainWindow };
        dlg.ShowDialog();
        _ = RefreshPortsAsync();
    }

    private async Task EditAsync()
    {
        var c = _client;
        var row = Selected;
        if (c is null || row is null) return;
        var ports = await RefreshPortsAsync();
        var dlg = new DeviceEditorWindow(Types, ports, Devices.Select(d => d.Info).ToList(), existing: row.Info.Config, save: async cfg =>
        {
            var info = await c.UpdateDeviceAsync(cfg);
            ApplyDevice(info);
        })
        { Owner = Application.Current.MainWindow };
        dlg.ShowDialog();
        _ = RefreshPortsAsync();
    }

    private static async Task<List<PortInfo>> SafePortsAsync(ControlClient c)
    {
        try { return await c.ListPortsAsync(); }
        catch { return new(); }
    }

    private async Task RemoveAsync()
    {
        var c = _client;
        var row = Selected;
        if (c is null || row is null) return;
        if (MessageBox.Show($"Remove device '{row.Name}'?\nIts virtual ports will be deleted.", "VirtualSerial",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            await c.DeleteDeviceAsync(row.Id);
            RemoveRow(row.Id);
        }
        catch (Exception ex)
        {
            ShowError(ex);
        }
        _ = RefreshPortsAsync();
    }

    private async Task CleanupPortsAsync()
    {
        var c = _client;
        if (c is null) return;
        Busy = true;
        CommandManagerInvalidate();
        try
        {
            var results = await c.CleanupPortsAsync();
            await RefreshPortsAsync();
            if (results.Count == 0)
            {
                Status = "No left-over virtual ports found";
                MessageBox.Show("There are no left-over virtual ports to remove.", "Clean up ports",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var text = new StringBuilder();
            void Section(string result, string heading)
            {
                var items = results.Where(r => r.Result.Equals(result, StringComparison.OrdinalIgnoreCase)).ToList();
                if (items.Count == 0) return;
                text.AppendLine(heading);
                foreach (var r in items)
                    text.AppendLine("   " + r.PortName + (string.IsNullOrWhiteSpace(r.Detail) ? "" : " — " + r.Detail));
                text.AppendLine();
            }
            Section("removed", "Removed:");
            Section("inUse", "Still open in an application (close that application; the port will then be removed automatically):");
            Section("failed", "Could not be removed:");
            var others = results.Where(r => r.Result is not ("removed" or "inUse" or "failed")).ToList();
            foreach (var r in others) text.AppendLine($"{r.PortName}: {r.Result} {r.Detail}");

            int removed = results.Count(r => r.Result == "removed");
            Status = $"Clean up: {removed} of {results.Count} left-over port(s) removed";
            bool problems = results.Any(r => r.Result != "removed");
            MessageBox.Show(text.ToString().TrimEnd(), "Clean up ports", MessageBoxButton.OK,
                problems ? MessageBoxImage.Warning : MessageBoxImage.Information);
        }
        catch (Exception ex) { ShowError(ex); }
        finally
        {
            Busy = false;
            CommandManagerInvalidate();
        }
    }

    private void OpenMonitor(DeviceRowViewModel? row)
    {
        var win = new MonitorWindow(row?.Id, row?.Name) { Owner = null };
        win.Show();
    }

    private static readonly JsonSerializerOptions s_fileJson = new(ControlProtocol.Json) { WriteIndented = true };

    private async Task ExportAsync()
    {
        var c = _client;
        if (c is null) return;
        var dlg = new SaveFileDialog { Filter = "VirtualSerial configuration (*.vsp.json)|*.vsp.json|JSON (*.json)|*.json", FileName = "devices.vsp.json" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var configs = await c.ExportConfigAsync();
            await File.WriteAllTextAsync(dlg.FileName, JsonSerializer.Serialize(configs, s_fileJson));
            Status = $"Exported {configs.Count} device(s) to {dlg.FileName}";
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private async Task ImportAsync()
    {
        var c = _client;
        if (c is null) return;
        var dlg = new OpenFileDialog { Filter = "VirtualSerial configuration (*.vsp.json;*.json)|*.vsp.json;*.json|All files|*.*" };
        if (dlg.ShowDialog() != true) return;
        var replace = MessageBox.Show("Replace all existing devices?\n\nYes = replace, No = add to the existing devices.",
            "Import", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (replace == MessageBoxResult.Cancel) return;
        try
        {
            var configs = JsonSerializer.Deserialize<List<DeviceConfig>>(await File.ReadAllTextAsync(dlg.FileName), ControlProtocol.Json)
                          ?? new();
            await c.ImportConfigAsync(configs, replace == MessageBoxResult.Yes);
            await RefreshAsync();
            _ = RefreshPortsAsync();
            Status = $"Imported {configs.Count} device(s)";
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private static void ShowError(Exception ex) =>
        MessageBox.Show(ex.Message, "VirtualSerial", MessageBoxButton.OK, MessageBoxImage.Warning);

    public async Task ShutdownAsync()
    {
        _cts.Cancel();
        _refreshTimer.Stop();
        if (_client is { } c) await c.DisposeAsync();
    }
}
