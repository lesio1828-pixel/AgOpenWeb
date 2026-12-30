// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using AgOpenWeb.RemoteServer;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Interfaces;
using NSubstitute;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

[TestFixture]
[NonParallelizable]
public class MultiHeadlandSceneTests
{
    private static (SceneProjector Projector, ApplicationState State) Make()
    {
        var state = new ApplicationState();
        var settings = Substitute.For<ISettingsService>();
        settings.Settings.Returns(new AppSettings { FieldsDirectory = "" });
        var projector = new SceneProjector(state, Substitute.For<ISectionControlService>(),
            Substitute.For<IToolPositionService>(), new ConfigurationStore(), Substitute.For<ICoverageMapService>(),
            Substitute.For<IJobService>(), Substitute.For<IConfigurationService>(), Substitute.For<IAutoSteerService>(),
            Substitute.For<ISmartWasCalibrationService>(), Substitute.For<IUdpCommunicationService>(),
            Substitute.For<INtripProfileService>(), Substitute.For<IFieldService>(), settings,
            Substitute.For<IVehicleProfileService>(), Substitute.For<IPersistentStateService>());
        return (projector, state);
    }

    private static List<Vec3> Ring(double east, double north) => new()
    {
        new Vec3(east, north, 0),
        new Vec3(east + 10, north, 0),
        new Vec3(east + 10, north + 10, 0),
        new Vec3(east, north + 10, 0)
    };

    [Test]
    public void BuildScene_projects_each_headland_ring_independently_and_keeps_primary_legacy_ring()
    {
        var (projector, state) = Make();
        state.Field.SetHeadlandLines(new[] { Ring(0, 0), Ring(100, 200) });

        var scene = projector.BuildScene(1);

        Assert.That(scene.Headlands, Has.Count.EqualTo(2));
        Assert.That(scene.Headlands[0].Select(p => (p.E, p.N)),
            Is.EqualTo(new[] { (0d, 0d), (10d, 0d), (10d, 10d), (0d, 10d) }));
        Assert.That(scene.Headlands[1].Select(p => (p.E, p.N)),
            Is.EqualTo(new[] { (100d, 200d), (110d, 200d), (110d, 210d), (100d, 210d) }));
        Assert.That(scene.Headland!.Select(p => (p.E, p.N)),
            Is.EqualTo(scene.Headlands[0].Select(p => (p.E, p.N))));
    }

    [Test]
    public void BuildScene_projects_legacy_single_headland_as_one_ring()
    {
        var (projector, state) = Make();
        state.Field.HeadlandLine = Ring(25, 50);

        var scene = projector.BuildScene(1);

        Assert.That(scene.Headlands, Has.Count.EqualTo(1));
        Assert.That(scene.Headlands[0].Select(p => (p.E, p.N)),
            Is.EqualTo(new[] { (25d, 50d), (35d, 50d), (35d, 60d), (25d, 60d) }));
        Assert.That(scene.Headland!.Select(p => (p.E, p.N)),
            Is.EqualTo(scene.Headlands[0].Select(p => (p.E, p.N))));
    }

    [Test]
    public void SceneFingerprint_changes_when_a_headland_ring_moves_without_changing_point_count()
    {
        var (projector, state) = Make();
        state.Field.SetHeadlandLines(new[] { Ring(0, 0), Ring(100, 200) });
        var before = projector.SceneFingerprint();

        state.Field.SetHeadlandLines(new[] { Ring(0, 0), Ring(101, 200) });

        Assert.That(projector.SceneFingerprint(), Is.Not.EqualTo(before));
    }
}
