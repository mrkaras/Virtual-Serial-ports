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
| `hub` | Joins any number of endpoints (virtual ports, existing ports, TCP server or client, UDP, pipes): data from each goes to all the others. Use it for three or more ports, or to add a TCP port to a pair |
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

# Three virtual ports and a TCP port, all hearing each other
vsp create hub "endpoints=COM10;COM11;COM12;tcpserver 5000"

# Type into a device: send to the application on COM10
vsp send "Hub COM10 + COM11 + COM12 + tcp :5000" --to COM10 "AT\r\n"

vsp list
vsp stop spy
vsp export > devices.json
```

`vsp monitor` with no names watches every device; `--ascii`, `--hex`, `--no-data` and
`--log <file>` change what it shows. `vsp run` starts the engine in the console instead of
as a service, which is handy for debugging.

## Building

Releases (the MSI) are built by GitHub Actions; see [docs/RELEASING.md](docs/RELEASING.md).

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

First install the **.NET 10 Desktop Runtime (x64)** from
[Microsoft](https://dotnet.microsoft.com/download/dotnet/10.0). It is a separate download, and the installer stops with a link if it is missing.
Then download `VirtualSerial-<version>-x64.msi` from the
[latest release](https://github.com/mrkaras/Virtual-Serial-ports/releases/latest) and run it.
It needs administrator rights once, to install; after that the app and `vsp` work without
elevation (see [Using it without administrator rights](#using-it-without-administrator-rights)).

The installer:

- installs the service, the app and `vsp` to `C:\Program Files\VirtualSerial`.;
- registers and starts the `VirtualSerial` service;
- adds `vsp` to the PATH and puts **VirtualSerial** in the Start menu;
- installs the virtual COM port driver. This is the **Virtual COM port driver** feature, which you can untick if you only need TCP/UDP/pipe/bridge devices between existing ports.

Upgrades install over the top and keep your devices and `appsettings.json`. Uninstall from
**Settings > Apps**; this also removes the virtual ports and the driver.

If you installed with `scripts\install.ps1` before, remove that first. Run `.\scripts\uninstall.ps1 -KeepConfig` elevated; it keeps your devices. The MSI can then take over.

Silent install: `msiexec /i VirtualSerial-1.0.0-x64.msi /qn`. Add `ADDLOCAL=CoreFeature` to leave out the driver.

The driver is signed on your computer with a local self-signed certificate. See
[docs/DRIVER.md](docs/DRIVER.md) for what that means, test signing, and troubleshooting.

Devices are stored in `%ProgramData%\VirtualSerial\devices.json`. The service and clients talk
over the named pipe `VirtualSerial.Control` (JSON lines).

Bridges, TCP and UDP between existing COM ports work without the driver. Anything that
creates a virtual port needs the driver installed.

### Installing from source

From an elevated PowerShell in a clone of this repository:

```powershell
.\scripts\install.ps1
```

This publishes the apps, installs the driver (downloading it from CI if you have no local
build), and sets things up the same way as the MSI. `scripts\uninstall.ps1` removes it.
To build the MSI yourself, see [installer/README.md](installer/README.md).

### Hub endpoints

A hub's `endpoints` setting has one endpoint per line (or separated by `;` on the command line):

```text
virtual COM10                         a new virtual port (just "COM10" works too)
existing COM3 baud=115200 format=8N1 flow=rtscts
tcpserver 5000 address=0.0.0.0 protocol=raw maxclients=4 whenfull=replaceoldest
tcpclient 192.168.1.50:4001 protocol=rfc2217 reconnect=3
udp 6000 remote=192.168.1.255:6000 broadcast=true
pipe \\.\pipe\vm-com1 role=server
```

Each endpoint sees the combined DTR/RTS of all the others, mapped by the `signals` setting.

## Using it without administrator rights

Installing needs an administrator once (it installs the driver and the service). After that the
service does the privileged work, and anyone allowed by `VirtualSerial:ControlAccess` in
`C:\Program Files\VirtualSerial\appsettings.json` can create, edit and monitor devices with the GUI
or `vsp`, without elevation. The default is `Users` (every local user). Other values:
`Interactive`, `AuthenticatedUsers`, `Administrators` (nobody else), or group and user names
separated by commas. Set it at install time with `.\scripts\install.ps1 -ControlAccess "MYPC\SerialUsers"`,
or edit the file and restart the service.

## Left-over virtual ports

Virtual ports stay in place while their device is being edited, so applications keep their port.
Once no device owns a port any more (device deleted, stopped, or its port renamed), the service
removes it, but only after the last application has closed it; it checks again every few seconds.
`vsp cleanup` (or **Clean up ports** in the GUI) does it immediately and says which ports are still in use.
