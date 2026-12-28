// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

namespace AgOpenWeb.Models.Magnum;

/// <summary>One validated telemetry sample received from a Magnum Monitor adapter.</summary>
public sealed record MagnumTelemetry(
    int? EngineRpm,
    double? EngineTemperatureC,
    double? BatteryVoltage,
    double? FuelLevelPercent,
    bool? OilPressureSwitchOn,
    double? TransmissionTemperatureC,
    DateTimeOffset ReceivedAtUtc);
