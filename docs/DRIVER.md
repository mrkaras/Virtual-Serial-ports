# The vsport driver

`vsport` is a UMDF2 (user-mode) driver. Each virtual COM port is a root-enumerated device
node with hardware ID `VirtualSerial\VSPort` in the Ports class. The engine creates and removes
these nodes as devices start and stop, writes the port name to the node's
`Device Parameters\VspPortName`, and reserves the name in the COM name database.

## Two faces per port

* **COM face**: `\\.\COMx`, the normal serial port applications open. It implements the
  Win32 serial API: baud rate, line control, handflow (RTS/CTS, DTR/DSR, XON/XOFF), timeouts
  in all their modes, wait masks (`WaitCommEvent`), purge, break, modem status,
  `ClearCommError` and `GetCommProperties`. Only one application can open it at a time, like a
  real port.
* **Control face**: a device interface (`{9C3E6E0B-8D1C-4E7F-9C59-2B0E5F3D7A11}`, reference
  string `VspControl`) that only Administrators and SYSTEM can open. The engine reads what the
  application wrote, writes what the application should receive, sets DSR/CTS/DCD/RI,
  injects errors and breaks, and waits for state changes (baud rate, DTR/RTS, open/close).
  The contract is in `driver/inc/vsp_public.h` and `src/VirtualSerial.Core/Native/DriverProtocol.cs`.

## Signing

Windows only loads signed drivers. `scripts/install-driver.ps1`:

1. creates a self-signed code signing certificate, `CN=VirtualSerial Local Driver Signing`,
   if it does not exist;
2. trusts it on this machine only (LocalMachine `Root` and `TrustedPublisher`);
3. builds the catalog with Inf2Cat if the package has none, and signs it;
4. installs the package with `pnputil /add-driver /install`.

On most machines that is not enough for a kernel-mode driver, but UMDF drivers run in a user
process (WUDFHost) and usually load with a locally trusted signature. If Device Manager shows
**Code 52** ("cannot verify the digital signature") for a VirtualSerial port, turn on test
signing and reboot:

```powershell
bcdedit /set testsigning on
```

Test signing needs Secure Boot off on many machines. For distribution to other machines the
driver should be attestation signed through the Microsoft Partner Center instead.

## Troubleshooting

| Symptom | Check |
|---------|-------|
| `Driver did not start for ROOT\PORTS\...` | `pnputil /enum-drivers` lists `vsport.inf`? Device Manager status of the port (Code 52 → see above, Code 10 → see Event Viewer > Applications and Services > Microsoft > Windows > DriverFrameworks-UserMode) |
| Port exists but `Access denied` on open | Another application has it open. Ports are exclusive. |
| Engine cannot open the control channel | The service must run as LocalSystem or the CLI/engine must be elevated. |
| Left-over ports (a port no device owns) | The service removes them once no application has them open. `vsp cleanup` or **Clean up ports** in the GUI does it now and names any port still in use. As a last resort: `pnputil /remove-device <instance id>` from an elevated prompt. |

## Removing

```powershell
.\scripts\uninstall-driver.ps1
```

removes every VirtualSerial device node, the driver package and, with `-RemoveCertificate`,
the signing certificate.
