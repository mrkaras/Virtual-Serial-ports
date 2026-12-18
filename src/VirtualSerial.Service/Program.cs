using VirtualSerial;
using VirtualSerial.Protocol;
using VirtualSerial.Service;

// VirtualSerial.Service.exe            -> runs as a Windows service (when started by the SCM)
// VirtualSerial.Service.exe --console  -> runs in the console (Ctrl+C to stop)
// Options: --config <path>  device configuration file (default %ProgramData%\VirtualSerial\devices.json)
//          --pipe <name>    control pipe name (default VirtualSerial.Control)

var configPath = ArgValue(args, "--config") ?? EngineOptions.DefaultConfigPath;
var pipeName = ArgValue(args, "--pipe") ?? ControlProtocol.PipeName;

// Our own switches are parsed above; do not hand them to the generic host.
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ContentRootPath = AppContext.BaseDirectory });
builder.Services.AddWindowsService(o => o.ServiceName = "VirtualSerial");
// "VirtualSerial:ControlAccess" in appsettings.json: who besides Administrators may configure devices (see ControlServer.ResolveAccess).
var access = builder.Configuration["VirtualSerial:ControlAccess"] ?? ControlServer.DefaultAccess;
builder.Services.AddSingleton(new EngineHostOptions(configPath, pipeName, access));
builder.Services.AddHostedService<EngineHost>();
var host = builder.Build();
host.Run();

static string? ArgValue(string[] args, string name)
{
    int i = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}
