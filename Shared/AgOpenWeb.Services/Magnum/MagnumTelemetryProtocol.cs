// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.Json;
using AgOpenWeb.Models.Magnum;

namespace AgOpenWeb.Services.Magnum;

internal enum MagnumMessageType
{
    Hello,
    Telemetry
}

internal sealed record MagnumProtocolMessage(
    MagnumMessageType Type,
    string? Device = null,
    int? Protocol = null,
    MagnumTelemetry? Telemetry = null);

/// <summary>
/// Validates newline-delimited JSON messages from the USB Magnum Monitor adapter.
/// This class only decodes data; it does not open a serial port or assume sensors exist.
/// </summary>
internal static class MagnumTelemetryProtocol
{
    private const int MaximumLineLength = 4096;
    private const string ExpectedDevice = "magnum-monitor";

    internal static bool TryParse(string? line, out MagnumProtocolMessage? message, out string? error)
    {
        message = null;
        error = null;

        if (string.IsNullOrWhiteSpace(line) || line.Length > MaximumLineLength)
        {
            error = "Pusta wiadomość albo przekroczony limit długości.";
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("type", out var typeElement) ||
                typeElement.ValueKind != JsonValueKind.String)
            {
                error = "Wiadomość JSON nie zawiera pola type.";
                return false;
            }

            var type = typeElement.GetString();
            if (type == "hello")
            {
                if (!TryInt(root, "protocol", out var protocol) || protocol != 1 ||
                    !TryString(root, "device", out var device) || device != ExpectedDevice)
                {
                    error = "Nieprawidłowa identyfikacja urządzenia lub nieobsługiwana wersja protokołu.";
                    return false;
                }

                message = new MagnumProtocolMessage(MagnumMessageType.Hello, device, protocol);
                return true;
            }

            if (type != "telemetry")
            {
                error = "Nieznany typ wiadomości.";
                return false;
            }

            if (!TryNullableInt(root, "rpm", 0, 4000, out var rpm) ||
                !TryNullableDouble(root, "engine_temp_c", -40, 200, out var engineTemp) ||
                !TryNullableDouble(root, "battery_v", 0, 40, out var battery) ||
                !TryNullableDouble(root, "fuel_pct", 0, 100, out var fuel) ||
                !TryNullableDouble(root, "transmission_temp_c", -40, 200, out var transmissionTemp))
            {
                error = "Wartość telemetrii jest poza zakresem albo ma nieprawidłowy format.";
                return false;
            }

            bool? oilSwitch = null;
            if (root.TryGetProperty("oil_switch", out var oil))
            {
                if (oil.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    error = "Pole oil_switch musi mieć wartość true albo false.";
                    return false;
                }
                oilSwitch = oil.GetBoolean();
            }

            var telemetry = new MagnumTelemetry(
                rpm, engineTemp, battery, fuel, oilSwitch, transmissionTemp, DateTimeOffset.UtcNow);
            message = new MagnumProtocolMessage(MagnumMessageType.Telemetry, Telemetry: telemetry);
            return true;
        }
        catch (JsonException)
        {
            error = "Nieprawidłowy format JSON.";
            return false;
        }
    }

    private static bool TryString(JsonElement root, string name, out string? value)
    {
        value = null;
        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
            return false;
        value = element.GetString();
        return value is not null;
    }

    private static bool TryInt(JsonElement root, string name, out int value)
    {
        value = 0;
        return root.TryGetProperty(name, out var element) &&
               element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out value);
    }

    private static bool TryNullableInt(JsonElement root, string name, int min, int max, out int? value)
    {
        value = null;
        if (!root.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
            return true;
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var parsed) ||
            parsed < min || parsed > max)
            return false;
        value = parsed;
        return true;
    }

    private static bool TryNullableDouble(JsonElement root, string name, double min, double max, out double? value)
    {
        value = null;
        if (!root.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
            return true;
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetDouble(out var parsed) ||
            !double.IsFinite(parsed) || parsed < min || parsed > max)
            return false;
        value = parsed;
        return true;
    }
}
