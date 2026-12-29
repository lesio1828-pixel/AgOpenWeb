// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Magnum;
using AgOpenWeb.Services.Magnum;

namespace AgOpenWeb.Services.Tests.Magnum;

[TestFixture]
public sealed class MagnumTelemetryStoreTests
{
    [Test]
    public void NewStore_HasNoLatestSampleAndEmptyHistory()
    {
        var store = new MagnumTelemetryStore();

        Assert.That(store.Latest, Is.Null);
        Assert.That(store.LatestAgeMilliseconds, Is.Null);
        Assert.That(store.IsLatestFresh(TimeSpan.FromSeconds(3)), Is.False);
        Assert.That(store.Count, Is.Zero);
        Assert.That(store.GetHistory(), Is.Empty);
    }

    [Test]
    public void Add_UpdatesLatestAndKeepsSamplesInOrder()
    {
        var store = new MagnumTelemetryStore();
        var first = Sample(1200);
        var second = Sample(1500);

        store.Add(first);
        store.Add(second);

        Assert.That(store.Latest, Is.SameAs(second));
        Assert.That(store.LatestAgeMilliseconds, Is.GreaterThanOrEqualTo(0));
        Assert.That(store.IsLatestFresh(TimeSpan.FromSeconds(3)), Is.True);
        Assert.That(store.Count, Is.EqualTo(2));
        Assert.That(store.GetHistory(), Is.EqualTo(new[] { first, second }));
    }

    [Test]
    public void Add_WhenCapacityReached_DropsOldestSample()
    {
        var store = new MagnumTelemetryStore(capacity: 2);
        var first = Sample(1000);
        var second = Sample(1100);
        var third = Sample(1200);

        store.Add(first);
        store.Add(second);
        store.Add(third);

        Assert.That(store.Latest, Is.SameAs(third));
        Assert.That(store.Count, Is.EqualTo(2));
        Assert.That(store.GetHistory(), Is.EqualTo(new[] { second, third }));
    }

    [Test]
    public void Clear_ResetsLatestAndHistory()
    {
        var store = new MagnumTelemetryStore();
        store.Add(Sample(900));

        store.Clear();

        Assert.That(store.Latest, Is.Null);
        Assert.That(store.LatestAgeMilliseconds, Is.Null);
        Assert.That(store.IsLatestFresh(TimeSpan.FromSeconds(3)), Is.False);
        Assert.That(store.Count, Is.Zero);
        Assert.That(store.GetHistory(), Is.Empty);
    }

    [Test]
    public void Dispose_PersistsEngineHoursForNextSession()
    {
        var directory = Path.Combine(Path.GetTempPath(), "AgOpenWeb-Magnum-" + Guid.NewGuid().ToString("N"));
        try
        {
            var start = DateTimeOffset.UtcNow;
            using (var store = new MagnumTelemetryStore(dataDirectory: directory))
            {
                store.Add(Sample(1200) with { ReceivedAtUtc = start });
                store.Add(Sample(1200) with { ReceivedAtUtc = start.AddSeconds(2) });
                Assert.That(store.EngineHours, Is.EqualTo(2.0 / 3600.0).Within(0.0000001));
            }

            using var reloaded = new MagnumTelemetryStore(dataDirectory: directory);
            Assert.That(reloaded.EngineHours, Is.EqualTo(2.0 / 3600.0).Within(0.0000001));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void ExportCsv_ContainsHeaderAndSamples()
    {
        var directory = Path.Combine(Path.GetTempPath(), "AgOpenWeb-Magnum-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var store = new MagnumTelemetryStore(dataDirectory: directory);
            store.Add(Sample(1450));
            var csv = store.ExportCsv();
            Assert.That(csv, Does.StartWith("timestamp_utc,rpm,engine_temp_c"));
            Assert.That(csv, Does.Contain(",1450,"));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void Constructor_RejectsNonPositiveCapacity()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new MagnumTelemetryStore(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MagnumTelemetryStore(-1));
    }

    [Test]
    public void Add_RejectsNullSample()
    {
        var store = new MagnumTelemetryStore();

        Assert.Throws<ArgumentNullException>(() => store.Add(null!));
    }

    private static MagnumTelemetry Sample(int rpm) =>
        new(rpm, 82.5, 13.9, 64, true, 71.2, DateTimeOffset.UtcNow);
}
