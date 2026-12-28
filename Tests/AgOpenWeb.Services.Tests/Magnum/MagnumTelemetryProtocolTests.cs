// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Services.Magnum;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.Magnum;

[TestFixture]
public sealed class MagnumTelemetryProtocolTests
{
    [Test]
    public void ParsesExpectedHello()
    {
        var ok = MagnumTelemetryProtocol.TryParse(
            """{"type":"hello","device":"magnum-monitor","protocol":1}""",
            out var message, out var error);

        Assert.That(ok, Is.True, error);
        Assert.That(message!.Type, Is.EqualTo(MagnumMessageType.Hello));
        Assert.That(message.Protocol, Is.EqualTo(1));
    }

    [Test]
    public void RejectsWrongDeviceAndProtocol()
    {
        Assert.That(MagnumTelemetryProtocol.TryParse(
            """{"type":"hello","device":"other","protocol":1}""", out _, out _), Is.False);
        Assert.That(MagnumTelemetryProtocol.TryParse(
            """{"type":"hello","device":"magnum-monitor","protocol":2}""", out _, out _), Is.False);
    }

    [Test]
    public void ParsesTelemetryAndLeavesOptionalSensorsUnknown()
    {
        var ok = MagnumTelemetryProtocol.TryParse(
            """{"type":"telemetry","rpm":1850,"engine_temp_c":87.5,"battery_v":13.9,"fuel_pct":62}""",
            out var message, out var error);

        Assert.That(ok, Is.True, error);
        Assert.That(message!.Telemetry!.EngineRpm, Is.EqualTo(1850));
        Assert.That(message.Telemetry.EngineTemperatureC, Is.EqualTo(87.5));
        Assert.That(message.Telemetry.TransmissionTemperatureC, Is.Null);
        Assert.That(message.Telemetry.OilPressureSwitchOn, Is.Null);
    }

    [TestCase("""{"type":"telemetry","rpm":-1}""")]
    [TestCase("""{"type":"telemetry","fuel_pct":101}""")]
    [TestCase("""{"type":"telemetry","battery_v":"13.8"}""")]
    [TestCase("""{"type":"telemetry","oil_switch":1}""")]
    [TestCase("""{"type":"unknown"}""")]
    [TestCase("not-json")]
    public void RejectsInvalidMessages(string input)
    {
        Assert.That(MagnumTelemetryProtocol.TryParse(input, out _, out _), Is.False);
    }
}
