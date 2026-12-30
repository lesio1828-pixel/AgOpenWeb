// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Headland;
using AgOpenWeb.Services.Headland;

namespace AgOpenWeb.Services.Tests;

[TestFixture]
public class HeadlandDetectionMultiPartTests
{
    private static BoundaryData Square(double x0, double y0, double x1, double y1, bool outer, bool driveThrough = false)
    {
        return new BoundaryData
        {
            IsOuterPart = outer,
            IsDriveThru = driveThrough,
            HeadlandLine = new List<Vec3>
            {
                new(x0, y0, 0), new(x1, y0, 0),
                new(x1, y1, 0), new(x0, y1, 0)
            }
        };
    }

    [Test]
    public void PointInsideEitherDisjointOuterPart_IsInsideHeadland()
    {
        var service = new HeadlandDetectionService();
        var boundaries = new List<BoundaryData>
        {
            Square(0, 0, 10, 10, outer: true),
            Square(20, 0, 30, 10, outer: true)
        };

        Assert.Multiple(() =>
        {
            Assert.That(service.IsPointInsideHeadArea(new Vec2(5, 5), boundaries), Is.True);
            Assert.That(service.IsPointInsideHeadArea(new Vec2(25, 5), boundaries), Is.True);
            Assert.That(service.IsPointInsideHeadArea(new Vec2(15, 5), boundaries), Is.False);
        });
    }

    [Test]
    public void InnerDriveThroughPart_IsExcludedFromEveryOuterPart()
    {
        var service = new HeadlandDetectionService();
        var boundaries = new List<BoundaryData>
        {
            Square(0, 0, 10, 10, outer: true),
            Square(20, 0, 30, 10, outer: true),
            Square(22, 2, 24, 4, outer: false, driveThrough: true)
        };

        Assert.Multiple(() =>
        {
            Assert.That(service.IsPointInsideHeadArea(new Vec2(21, 3), boundaries), Is.True);
            Assert.That(service.IsPointInsideHeadArea(new Vec2(23, 3), boundaries), Is.False);
        });
    }

    [Test]
    public void LegacyFirstOuterAndRemainingHolesConvention_IsPreserved()
    {
        var service = new HeadlandDetectionService();
        var boundaries = new List<BoundaryData>
        {
            Square(0, 0, 10, 10, outer: false),
            Square(2, 2, 4, 4, outer: false)
        };

        Assert.Multiple(() =>
        {
            Assert.That(service.IsPointInsideHeadArea(new Vec2(1, 1), boundaries), Is.True);
            Assert.That(service.IsPointInsideHeadArea(new Vec2(3, 3), boundaries), Is.False);
        });
    }
}
