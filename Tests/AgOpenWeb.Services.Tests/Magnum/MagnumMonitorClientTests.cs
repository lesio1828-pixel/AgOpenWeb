// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using AgOpenWeb.Models.Magnum;
using AgOpenWeb.Services.Magnum;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.Magnum;

[TestFixture]
public sealed class MagnumMonitorClientTests
{
    [Test]
    public async Task MalformedFrameDoesNotConsumeNextValidSequence()
    {
        const string payload = """
            {"version":1,"sessionId":"esp32-boot-1","sequence":0,"engineRpm":1420.0,"engineRpmStatus":"Ok","engineTemp":87.5,"engineTempStatus":"Ok","batteryVoltage":14.2,"batteryVoltageStatus":"Ok","fuelLevel":null,"fuelLevelStatus":"NoSignal","oilPressureSwitch":true,"oilPressureSwitchStatus":"Ok","transmissionTemp":null,"transmissionTempStatus":"NotInstalled"}
            """;
        var stream = new MemoryStream(Encoding.UTF8.GetBytes("""{"type":"hello","protocolVersion":1,"deviceId":"magnum-7230-controller","firmwareVersion":"0.1.0","sessionId":"esp32-boot-1"}""" + "\n{not-json}\n" + payload + "\n"));
        await using var client = new MagnumMonitorClient(
            _ => Task.FromResult<Stream>(stream),
            retryDelay: TimeSpan.FromSeconds(30));
        var received = new TaskCompletionSource<MagnumSnapshot>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        client.SnapshotUpdated += snapshot =>
        {
            if (snapshot.ConnectionState == MagnumConnectionState.Connected)
                received.TrySetResult(snapshot);
        };

        await client.StartAsync();
        try
        {
            var snapshot = await received.Task.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Multiple(() =>
            {
                Assert.That(snapshot.SessionId, Is.EqualTo("esp32-boot-1"));
                Assert.That(snapshot.DeviceId, Is.EqualTo("magnum-7230-controller"));
                Assert.That(snapshot.FirmwareVersion, Is.EqualTo("0.1.0"));
                Assert.That(snapshot.Sequence, Is.Zero);
                Assert.That(snapshot.EngineRpm, Is.EqualTo(1420.0));
                Assert.That(snapshot.EngineTemperatureC, Is.EqualTo(87.5));
                Assert.That(snapshot.BatteryVoltage, Is.EqualTo(14.2));
                Assert.That(snapshot.FuelLevelPercent, Is.Null);
                Assert.That(snapshot.OilPressureSwitchOn, Is.True);
                Assert.That(snapshot.TransmissionTemperatureStatus,
                    Is.EqualTo(MagnumSensorStatus.NotInstalled));
                Assert.That(snapshot.ConnectionState, Is.EqualTo(MagnumConnectionState.Connected));
            });
        }
        finally
        {
            await client.StopAsync();
        }
    }

    [Test]
    public async Task RejectsDuplicateAndOutOfOrderSequenceNumbers()
    {
        const string frame0 = """{"version":1,"sessionId":"boot-a","sequence":4}""";
        const string frame1 = """{"version":1,"sessionId":"boot-a","sequence":3}""";
        const string frame2 = """{"version":1,"sessionId":"boot-a","sequence":4}""";
        const string frame3 = """{"version":1,"sessionId":"boot-a","sequence":5}""";
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(
            """{"type":"hello","protocolVersion":1,"deviceId":"magnum-7230-controller","firmwareVersion":"0.1.0","sessionId":"boot-a"}""" + "\n" + string.Join("\n", frame0, frame1, frame2, frame3) + "\n"));
        await using var client = new MagnumMonitorClient(
            _ => Task.FromResult<Stream>(stream),
            retryDelay: TimeSpan.FromSeconds(30));
        var received = new TaskCompletionSource<MagnumSnapshot>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var accepted = new List<long>();
        client.SnapshotUpdated += snapshot =>
        {
            if (snapshot.ConnectionState == MagnumConnectionState.Connected)
            {
                lock (accepted) accepted.Add(snapshot.Sequence);
                if (snapshot.Sequence == 5) received.TrySetResult(snapshot);
            }
        };

        await client.StartAsync();
        try
        {
            var snapshot = await received.Task.WaitAsync(TimeSpan.FromSeconds(3));
            long[] sequences;
            lock (accepted) sequences = accepted.ToArray();

            Assert.That(snapshot.Sequence, Is.EqualTo(5));
            Assert.That(sequences, Is.EqualTo(new long[] { 4, 5 }));
        }
        finally
        {
            await client.StopAsync();
        }
    }

    [Test]
    public async Task RejectsTelemetryWhenHandshakeIsMissing()
    {
        const string telemetry = """{"version":1,"sessionId":"boot-no-hello","sequence":1,"engineRpm":900}""";
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(telemetry + "\\n"));
        await using var client = new MagnumMonitorClient(
            _ => Task.FromResult<Stream>(stream),
            retryDelay: TimeSpan.FromHours(1));
        var accepted = 0;
        client.SnapshotUpdated += snapshot =>
        {
            if (snapshot.ConnectionState == MagnumConnectionState.Connected)
                Interlocked.Increment(ref accepted);
        };

        await client.StartAsync();
        await Task.Delay(100);
        await client.StopAsync();

        Assert.Multiple(() =>
        {
            Assert.That(Volatile.Read(ref accepted), Is.Zero);
            Assert.That(client.CurrentSnapshot, Is.Null);
        });
    }

    [Test]
    public async Task RejectsHandshakeWithUnsupportedProtocolVersion()
    {
        const string hello = """{"type":"hello","protocolVersion":2,"deviceId":"controller","firmwareVersion":"0.1","sessionId":"boot-2"}""";
        const string telemetry = """{"version":1,"sessionId":"boot-2","sequence":1,"engineRpm":900}""";
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(hello + "\\n" + telemetry + "\\n"));
        await using var client = new MagnumMonitorClient(
            _ => Task.FromResult<Stream>(stream),
            retryDelay: TimeSpan.FromHours(1));
        var accepted = 0;
        client.SnapshotUpdated += snapshot =>
        {
            if (snapshot.ConnectionState == MagnumConnectionState.Connected)
                Interlocked.Increment(ref accepted);
        };

        await client.StartAsync();
        await Task.Delay(100);
        await client.StopAsync();

        Assert.That(Volatile.Read(ref accepted), Is.Zero);
        Assert.That(client.CurrentSnapshot, Is.Null);
    }

    [Test]
    public async Task RejectsTelemetryFromSessionDifferentThanHandshake()
    {
        const string hello = """{"type":"hello","protocolVersion":1,"deviceId":"controller","firmwareVersion":"0.1","sessionId":"boot-accepted"}""";
        const string telemetry = """{"version":1,"sessionId":"boot-other","sequence":1,"engineRpm":900}""";
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(hello + "\\n" + telemetry + "\\n"));
        await using var client = new MagnumMonitorClient(
            _ => Task.FromResult<Stream>(stream),
            retryDelay: TimeSpan.FromHours(1));
        var accepted = 0;
        client.SnapshotUpdated += snapshot =>
        {
            if (snapshot.ConnectionState == MagnumConnectionState.Connected)
                Interlocked.Increment(ref accepted);
        };

        await client.StartAsync();
        await Task.Delay(100);
        await client.StopAsync();

        Assert.That(Volatile.Read(ref accepted), Is.Zero);
        Assert.That(client.CurrentSnapshot, Is.Null);
    }
}
