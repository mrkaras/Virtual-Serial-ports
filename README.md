# VirtualSerial

Virtual serial ports for Windows, in the spirit of VSPE: not just port pairs, but
splitters, spies, bridges and serial-over-network, with a live traffic monitor.

| Part | Language | What it does |
|------|----------|--------------|
| `driver/` | C, UMDF2 | One virtual COM port per device node (`COMx`), full Win32 serial API emulation, plus an admin-only control channel the engine drives |
| `src/VirtualSerial.Core` | C# (.NET 10) | Routing engine: endpoints, junctions, signal wiring, monitoring, device types, control protocol |
| `src/VirtualSerial.Service` | C# | Windows service `VirtualSerial` that hosts the engine and keeps devices running |
| `src/VirtualSerial.Cli` | C# | `vsp` command line tool |
| `src/VirtualSerial.Gui` | C# WPF | Desktop app: create, edit, start and stop devices, monitor traffic |

## Device types

| Type | Purpose |
|------|---------|
| `connector` | One virtual port that loops data back (or discards it), for testing an application on its own |
| `pair` | Two virtual ports wired together (null modem by default), like com0com |
| `splitter` | One source port (real or virtual) shared by several virtual ports |
| `mapper` | Spy: a virtual port forwarded to a real port, so you can watch an application talk to a device |
| `bridge` | Joins any two ports, real or virtual (wiring crossed or straight) |
| `tcpserver` | Serves a port over TCP: raw, Telnet or RFC 2217 (remote baud rate and control lines), one or many clients |
| `tcpclient` | Connects a port to a remote TCP server, reconnecting automatically |
| `udp` | Sends and receives port data as UDP datagrams |
| `pipe` | Connects a port to a named pipe, for example a Hyper-V or VMware VM's COM port |

Ports in `splitter`, `bridge` and the network types can be **virtual** (created by
VirtualSerial) or **existing** (any COM port already on the machine, including USB adapters).
Every device can write its traffic to a log file, and every device can be monitored live.

Run `vsp types` for every type, or `vsp types tcpserver` for one type's settings.

## Examples

```powershell
# COM10 <-> COM11 pair, null-modem wiring
vsp create pair portA=COM10 portB=COM11

# Real COM3 available on TCP port 5000, with RFC 2217 so clients can set the baud rate
vsp create tcpserver port=COM3 portMode=existing listenPort=5000 protocol=rfc2217

# Virtual COM20 connected to a remote device server
vsp create tcpclient port=COM20 host=192.168.1.50 remotePort=4001

# Watch an application talk to a real device: the app opens COM30, the device is on COM3
vsp create mapper port=COM30 target=COM3 --name spy
vsp monitor spy --hex

# One GPS on COM4 shared by three applications
vsp create splitter source=COM4 ports=COM21,COM22,COM23

vsp list
vsp stop spy
vsp export > devices.json
```

`vsp monitor` with no names watches every device; `--ascii`, `--hex`, `--no-data` and
`--log <file>` change what it shows. `vsp run` starts the engine in the console instead of
as a service, which is handy for debugging.

## Building

Requirements: .NET SDK 10 or later. The driver needs Visual Studio 2022 with the
Windows Driver Kit; the GitHub Actions workflow builds it on `windows-2022`, so you can take
the driver from the `vsport-driver-x64` artifact instead.

```powershell
dotnet build VirtualSerial.sln
```

```powershell
dotnet test VirtualSerial.sln
```

```powershell
msbuild driver\vsport\vsport.vcxproj /p:Configuration=Release /p:Platform=x64
```

## Installing

From an elevated PowerShell, with the driver package in `build\driver\x64\Release` (or
pass `-DriverPath` to the folder from the CI artifact):

```powershell
.\scripts\install.ps1
```

This publishes the apps, installs the driver, copies everything to
`C:\Program Files\VirtualSerial`, registers and starts the `VirtualSerial` service, adds `vsp`
to the PATH and adds a Start menu shortcut for the GUI. `scripts\uninstall.ps1` removes it all.

The driver is signed with a local self-signed certificate. See [docs/DRIVER.md](docs/DRIVER.md)
for what that means, test signing, and troubleshooting.

Devices are stored in `%ProgramData%\VirtualSerial\devices.json`. The service and clients talk
over the named pipe `VirtualSerial.Control` (JSON lines), open to Administrators, SYSTEM and the
installing user.

Bridges, TCP and UDP between existing COM ports work without the driver. Anything that
creates a virtual port needs the driver installed.
