using System.Collections.ObjectModel;
using System.IO;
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
    private const string NotRunningMessage =
        @"Service not running — start it with: VirtualSerial.Service.exe --console, or install it: scripts\install.ps1";

    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _refreshTimer;
    private readonly CancellationTokenSource _cts = new();
    private ControlClient? _client;
    private DeviceRowViewModel? _selected;
    private string _status = "Connecting…";
    private string _hostStatus = "";
    private bool _connected;
    private bool _busy;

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
    public bool Connected { get => _connected; private set => Set(ref _connected, value); }
    public bool Busy { get => _busy; private set => Set(ref _busy, value); }

    public RelayCommand AddCommand { get; }
    public RelayCommand EditCommand { get; }
    public RelayCommand RemoveCommand { get; }
    public RelayCommand StartCommand { get; }
    public RelayCommand StopCommand { get; }
    public RelayCommand MonitorCommand { get; }
    public RelayCommand MonitorAllCommand { get; }
    public RelayCommand ImportCommand { get; }
    public RelayCommand ExportCommand { get; }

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
                    var client = await ControlClient.ConnectAsync(timeoutMs: 1500, ct: _cts.Token);
                    await OnConnectedAsync(client);
                }
                catch (OperationCanceledException) when (_cts.IsCancellationRequested) { return; }
                catch (UnauthorizedAccessException ex)
                {
                    Status = ex.Message;
                }
                catch (Exception)
                {
                    Status = NotRunningMessage;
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
        Status = "Connected to the VirtualSerial service";
        HostStatus = $"v{info.Version}   Admin: {(info.IsAdministrator ? "yes" : "NO")}   Driver: {(info.DriverStaged ? "installed" : "NOT installed")}   Config: {info.ConfigPath}";

        var selectedId = Selected?.Id;
        Devices.Clear();
        foreach (var d in devices) ApplyDevice(d);
        Selected = Devices.FirstOrDefault(d => d.Id == selectedId) ?? Devices.FirstOrDefault();
        _refreshTimer.Start();
        CommandManagerInvalidate();
    }

    private void OnDisconnected(ControlClient client)
    {
        if (!ReferenceEquals(_client, client)) return;
        _client = null;
        Connected = false;
        _refreshTimer.Stop();
        Status = NotRunningMessage;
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
        var ports = await SafePortsAsync(c);
        var dlg = new DeviceEditorWindow(Types, ports, existing: null, save: async cfg =>
        {
            var info = await c.CreateDeviceAsync(cfg, cfg.Enabled);
            ApplyDevice(info);
        })
        { Owner = Application.Current.MainWindow };
        dlg.ShowDialog();
    }

    private async Task EditAsync()
    {
        var c = _client;
        var row = Selected;
        if (c is null || row is null) return;
        var ports = await SafePortsAsync(c);
        var dlg = new DeviceEditorWindow(Types, ports, existing: row.Info.Config, save: async cfg =>
        {
            var info = await c.UpdateDeviceAsync(cfg);
            ApplyDevice(info);
        })
        { Owner = Application.Current.MainWindow };
        dlg.ShowDialog();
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
