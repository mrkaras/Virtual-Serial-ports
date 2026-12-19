# Installer

`VirtualSerial.Installer` builds `VirtualSerial-<version>-x64.msi` with
[WixSharp](https://github.com/oleg-shilo/wixsharp), which is MIT licensed. Under it sits the
[WiX Toolset](https://wixtoolset.org) **v5.0.2**.

Why v5: since WiX v6, using the WiX binaries for revenue-generating work falls under the
[Open Source Maintenance Fee](https://docs.firegiant.com/wix/osmf/), and since v7 an EULA has to
be accepted. WiX v5 is the last release under the plain MS-RL licence. The installer project
refuses to build with any other `wix.exe` version, and it pins the UI and Util extensions to 5.0.2,
so nothing newer gets picked up by accident. Do not upgrade it without checking the licence first.

## Building locally

```powershell
dotnet tool install --global wix --version 5.0.2
```

```powershell
dotnet run --project installer/VirtualSerial.Installer -- --app <published apps> --driver <driver package> --version 1.2.3
```

- `--app`: a folder holding the framework-dependent publish of `VirtualSerial.Service`, `VirtualSerial.Cli` and `VirtualSerial.Gui`. Look at the `dotnet` job in `.github/workflows/build.yml` for the exact commands.
- `--driver`: a folder holding `vsport.inf`, `vsport.dll` and `vsport.cat`. That is the `vsport-driver-x64` CI artifact.
- The MSI is written to `artifacts/installer`, or to `--out`. Set `VSP_KEEP_WXS=1` to keep the generated `.wxs`.

The driver needs the Windows Driver Kit, so it is normally only built in CI.

## What the MSI does

| Feature | Contents |
|---|---|
| VirtualSerial (required) | Needs the .NET 10 Desktop Runtime (x64): a launch condition, using the WiX NetFx extension's `DotNetCompatibilityCheck` (also pinned to 5.0.2), stops setup with a download link if no compatible 10.x runtime is installed. The service, the GUI, `vsp`, and the scripts. It registers and starts the `VirtualSerial` service (LocalSystem, automatic, restarts on failure), adds the install folder to the system PATH, and adds a Start menu shortcut. |
| Virtual COM port driver (optional, on by default) | `driver\vsport.*`. A deferred custom action runs `scripts\install-driver.ps1 -NoDownload` before the service starts. That signs the package with a local certificate and stages it with pnputil. On uninstall, `uninstall-driver.ps1 -RemoveCertificate` removes the virtual port devices, the driver package and the certificate. |

Major upgrades install the new version first and then remove the old one. Unchanged files and a
user-edited `appsettings.json` stay; the old version's driver uninstall is skipped. Device
configuration lives in `%ProgramData%\VirtualSerial` and is never touched.
