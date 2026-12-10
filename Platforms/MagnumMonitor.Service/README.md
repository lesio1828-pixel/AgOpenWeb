# Magnum Monitor Windows bridge

This worker service forwards the ESP32 USB serial JSONL stream to AgOpenWeb over
the local named pipe `AgOpenWeb.MagnumMonitor.v1`.

It is intentionally a transport bridge:
- opens the configured USB/COM port;
- requires a valid protocol-v1 `hello` as the first serial line;
- creates the named-pipe server and waits for AgOpenWeb;
- forwards the hello and subsequent JSONL frames unchanged;
- reconnects after serial or pipe errors.

The AgOpenWeb receiver remains responsible for telemetry parsing, session matching,
sequence validation and snapshot creation. This service does not command the tractor.

## Configuration

Edit `appsettings.json` next to the published executable:

```json
{
  "MagnumMonitor": {
    "SerialPort": "COMx",
    "BaudRate": 115200,
    "PipeName": "AgOpenWeb.MagnumMonitor.v1",
    "ReconnectDelaySeconds": 3,
    "MaxLineLength": 16384
  }
}
```

Replace `COMx` with the actual port shown by Windows Device Manager. The repository
does not assume a COM port number. Baud rate must match the ESP32 firmware.

## Publish

From the repository root on a machine with the .NET 10 SDK:

```powershell
dotnet publish .\Platforms\MagnumMonitor.Service\MagnumMonitor.Service.csproj -c Release -r win-x64 --self-contained false
```

The service is not installed automatically by publishing. The named pipe uses
`PipeOptions.CurrentUserOnly`: run the service and AgOpenWeb under the **same Windows
user account**, otherwise the client will be denied access. Do not run this service
as LocalSystem while AgOpenWeb runs as an interactive user. After verifying the COM
port, firmware output and build, install it with Windows Service Control Manager
using an administrator account. Do not install it until the ESP32 emits the protocol
documented in `Docs/MAGNUM_MONITOR_PROTOCOL.md`.

## Security and safety

The pipe is local-only and telemetry-only. Restrict service and pipe access to the
intended local Windows identities in the deployment configuration. Do not expose
this stream over TCP. This monitor is not a safety-rated tractor control or warning
system.
