// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

namespace AgOpenWeb.Models.Magnum;

/// <summary>
/// Quality reported for one Magnum Monitor sensor. A value is usable only when
/// its status is <see cref="MagnumSensorStatus.Ok"/> and the value is present.
/// </summary>
public enum MagnumSensorStatus : byte
{
    Unknown = 0,
    Ok = 1,
    NoSignal = 2,
    OpenCircuit = 3,
    ShortCircuit = 4,
    OutOfRange = 5,
    NotInstalled = 6
}

/// <summary>State of the link between AgOpenWeb and Magnum Monitor.</summary>
public enum MagnumConnectionState : byte
{
    Disconnected = 0,
    Connecting = 1,
    Connected = 2,
    Stale = 3,
    Faulted = 4
}

/// <summary>
/// Read-only telemetry snapshot from the separate Magnum Monitor service.
/// This model contains measurements only; it does not command the tractor or
/// alter AgOpenWeb's GPS, steering, section-control, or speed data.
/// </summary>
public sealed record MagnumSnapshot
{
    /// <summary>Version of the Magnum Monitor inter-process protocol.</summary>
    public int ProtocolVersion { get; init; } = 1;

    /// <summary>ESP32 boot/session identifier; changes after a controller restart.</summary>
    public string SessionId { get; init; } = string.Empty;

    /// <summary>Controller identity supplied by the IPC hello handshake.</summary>
    public string DeviceId { get; init; } = string.Empty;

    /// <summary>Controller firmware version supplied by the IPC hello handshake.</summary>
    public string FirmwareVersion { get; init; } = string.Empty;

    /// <summary>Monotonically increasing packet number within <see cref="SessionId"/>.</summary>
    public long Sequence { get; init; }

    /// <summary>Timestamp assigned by the measurement controller, in UTC.</summary>
    public DateTimeOffset MeasuredAtUtc { get; init; }

    /// <summary>Timestamp when the Magnum Monitor service accepted this packet, in UTC.</summary>
    public DateTimeOffset ReceivedAtUtc { get; init; }

    public MagnumConnectionState ConnectionState { get; init; } =
        MagnumConnectionState.Disconnected;

    public double? EngineRpm { get; init; }
    public MagnumSensorStatus EngineRpmStatus { get; init; } =
        MagnumSensorStatus.Unknown;

    public double? EngineTemperatureC { get; init; }
    public MagnumSensorStatus EngineTemperatureStatus { get; init; } =
        MagnumSensorStatus.Unknown;

    public double? BatteryVoltage { get; init; }
    public MagnumSensorStatus BatteryVoltageStatus { get; init; } =
        MagnumSensorStatus.Unknown;

    /// <summary>Fuel sender reading expressed as a calibrated percentage, 0–100.</summary>
    public double? FuelLevelPercent { get; init; }
    public MagnumSensorStatus FuelLevelStatus { get; init; } =
        MagnumSensorStatus.Unknown;

    /// <summary>
    /// Binary state of the factory oil-pressure warning switch. This is not a
    /// pressure measurement in bar; null means no valid switch state is available.
    /// </summary>
    public bool? OilPressureSwitchOn { get; init; }
    public MagnumSensorStatus OilPressureSwitchStatus { get; init; } =
        MagnumSensorStatus.Unknown;

    /// <summary>
    /// Optional transmission temperature. It remains unavailable unless a
    /// compatible sensor and its signal are confirmed on the tractor.
    /// </summary>
    public double? TransmissionTemperatureC { get; init; }
    public MagnumSensorStatus TransmissionTemperatureStatus { get; init; } =
        MagnumSensorStatus.NotInstalled;
}
