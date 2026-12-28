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
        Assert.That(store.Count, Is.Zero);
        Assert.That(store.GetHistory(), Is.Empty);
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
