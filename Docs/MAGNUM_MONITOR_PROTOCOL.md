# Magnum Monitor IPC protocol

Protocol version: **1**  
Transport: local Windows Named Pipe  
Pipe name: `AgOpenWeb.MagnumMonitor.v1`  
Encoding: UTF-8 without BOM  
Framing: one JSON object followed by LF (`\n`) per line  
Direction: Magnum Monitor pipe server -> AgOpenWeb pipe client

The pipe carries read-only telemetry. It must not be used to send tractor-control,
steering, valve, or section-control commands.

## Connection lifecycle

1. The Magnum Monitor Windows service creates the named-pipe server.
2. AgOpenWeb connects as a client and reads one mandatory `hello` line.
3. The first line must identify the protocol, controller, firmware, and current
   controller boot session. AgOpenWeb rejects the connection if the handshake is
   missing, malformed, or uses an unsupported protocol version.
4. After the handshake, the server sends zero or more telemetry snapshot lines.
5. On disconnect or controller restart, close the pipe. A reconnect starts with
   a new `hello` line. The session identifier changes after an ESP32 reboot.
6. Sequence numbers start at zero (or another non-negative value) and increase
   strictly within one session. AgOpenWeb rejects duplicate, older, or wrong-session
   snapshots.

The named-pipe server should enforce a Windows pipe ACL that permits only the
intended local account/service identities. Do not expose this protocol over TCP.

## 1. Mandatory handshake

The first line after every successful connection:

```json
{
  "type": "hello",
  "protocolVersion": 1,
  "deviceId": "magnum-7230-controller",
  "firmwareVersion": "0.1.0",
  "sessionId": "esp32-boot-unique-id"
}
```

Fields:

| Field | Type | Rule |
|---|---|---|
| `type` | string | Must equal `hello` |
| `protocolVersion` | integer | Must equal `1` |
| `deviceId` | string | Required, 1–128 characters |
| `firmwareVersion` | string | Required, 1–64 characters |
| `sessionId` | string | Required, 1–128 characters; stable for one controller boot |

## 2. Telemetry snapshot

Every subsequent line is one complete snapshot:

```json
{
  "version": 1,
  "sessionId": "esp32-boot-unique-id",
  "sequence": 1250,
  "measuredAtUtc": "2026-12-10T20:15:30.125Z",
  "engineRpm": 1850.0,
  "engineRpmStatus": "Ok",
  "engineTemp": 86.0,
  "engineTempStatus": "Ok",
  "batteryVoltage": 14.1,
  "batteryVoltageStatus": "Ok",
  "fuelLevel": null,
  "fuelLevelStatus": "NoSignal",
  "oilPressureSwitch": true,
  "oilPressureSwitchStatus": "Ok",
  "transmissionTemp": null,
  "transmissionTempStatus": "NotInstalled"
}
```

Required envelope fields:

- `version`: integer, must equal `1`.
- `sessionId`: must exactly match the accepted handshake session.
- `sequence`: non-negative integer, strictly increasing within the session.

Measurement fields:

| JSON field | Type | Meaning |
|---|---|---|
| `measuredAtUtc` | ISO-8601 UTC string | Measurement timestamp; if omitted/invalid, receiver records its own time |
| `engineRpm` | number or null | Engine speed in RPM |
| `engineTemp` | number or null | Engine coolant temperature in °C |
| `batteryVoltage` | number or null | Electrical system voltage in V |
| `fuelLevel` | number or null | Calibrated fuel level, 0–100 percent |
| `oilPressureSwitch` | boolean or null | Factory warning-switch state; not pressure in bar |
| `transmissionTemp` | number or null | Transmission temperature in °C, only if a verified sensor is installed |

Each measurement has a matching status field: `engineRpmStatus`,
`engineTempStatus`, `batteryVoltageStatus`, `fuelLevelStatus`,
`oilPressureSwitchStatus`, and `transmissionTempStatus`.

Allowed status strings:

- `Unknown`
- `Ok`
- `NoSignal`
- `OpenCircuit`
- `ShortCircuit`
- `OutOfRange`
- `NotInstalled`

A missing or invalid measurement must be sent as JSON `null`, never as zero.
A status of `Ok` is meaningful only when the corresponding value is present.
The sender must not report a measurement it cannot physically verify.

## Tractor-specific constraints

For the 1994 Case IH Magnum 7230 currently being integrated:

- Do not invent a factory hydraulic-oil temperature reading. The tractor has no
  confirmed factory hydraulic temperature sensor.
- The oil-pressure circuit is currently represented as a binary warning-switch
  state. Do not label it as pressure in bar.
- Do not assume transmission temperature is available until its sensor and
  electrical signal are identified.
- Keep the original tractor instruments operational. Any measurement tap must
  be electrically isolated or otherwise proven not to load or disturb the
  factory sensor circuit.

## Receiver limits and behavior

- Maximum JSON line length: 16 KiB.
- UTF-8 decoding is strict; malformed encoding or an invalid handshake causes
  the connection to be discarded and retried.
- Malformed snapshot JSON, unsupported fields, invalid values, wrong sessions,
  and non-increasing sequence numbers are discarded.
- The receiver retries a disconnected pipe; it does not open or create the server.
- This protocol is telemetry-only and is not a safety-rated warning or control system.
