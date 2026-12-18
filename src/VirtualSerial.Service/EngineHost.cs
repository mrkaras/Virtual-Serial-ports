using VirtualSerial.Ports;
using VirtualSerial.Protocol;

namespace VirtualSerial.Service;

public sealed record EngineHostOptions(string ConfigPath, string PipeName, string ControlAccess);

/// <summary>Runs the engine and its control pipe for the lifetime of the host.</summary>
public sealed class EngineHost(EngineHostOptions options, ILogger<EngineHost> log, ILoggerFactory loggers) : IHostedService
{
    private Engine? _engine;
    private ControlServer? _server;

    public async Task StartAsync(CancellationToken ct)
    {
        log.LogInformation("VirtualSerial engine starting. Config: {Path}", options.ConfigPath);
        if (!VirtualPortManager.IsAdministrator())
            log.LogWarning("Not running as administrator: virtual ports cannot be created (TCP, UDP, pipes and existing ports still work).");
        if (!VirtualPortManager.IsDriverStaged())
            log.LogWarning("The vsport driver does not appear to be installed. Run scripts\\install-driver.ps1 to enable virtual ports.");

        _engine = new Engine(new EngineOptions { ConfigPath = options.ConfigPath }, loggers.CreateLogger<Engine>());
        _engine.Monitor.Event += e =>
        {
            if (e.Kind is Monitoring.MonitorKind.Error) log.LogWarning("{Device}: {Source}: {Text}", e.DeviceName, e.Source, e.Text);
            else if (e.Kind is Monitoring.MonitorKind.Info) log.LogInformation("{Device}: {Source}: {Text}", e.DeviceName, e.Source, e.Text);
        };
        _server = new ControlServer(_engine, loggers.CreateLogger<ControlServer>(), options.PipeName, ControlServer.ResolveAccess(options.ControlAccess));
        log.LogInformation("Control pipe access: Administrators, SYSTEM and {Access}", options.ControlAccess);
        _server.Start();
        await _engine.LoadAsync(ct);
        log.LogInformation("VirtualSerial engine running with {Count} device(s). Control pipe: {Pipe}", _engine.Devices.Count, options.PipeName);
    }

    public async Task StopAsync(CancellationToken ct)
    {
        if (_server is not null) await _server.DisposeAsync();
        if (_engine is not null) await _engine.DisposeAsync();
        log.LogInformation("VirtualSerial engine stopped");
    }
}
