// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;

namespace AgOpenWeb.Models.Tests;

[TestFixture]
public class BoundaryMultiPartTests
{
    private static BoundaryPolygon Rectangle(double minE, double minN, double maxE, double maxN)
    {
        var polygon = new BoundaryPolygon();
        polygon.Points.Add(new BoundaryPoint(minE, minN, 0));
        polygon.Points.Add(new BoundaryPoint(maxE, minN, 0));
        polygon.Points.Add(new BoundaryPoint(maxE, maxN, 0));
        polygon.Points.Add(new BoundaryPoint(minE, maxN, 0));
        polygon.UpdateBounds();
        return polygon;
    }

    [Test]
    public void Point_inside_any_outer_part_is_inside_boundary()
    {
        var boundary = new Boundary
        {
            OuterBoundary = Rectangle(0, 0, 20, 10),
            AdditionalOuterBoundaries = { Rectangle(80, 0, 100, 10) },
        };

        Assert.Multiple(() =>
        {
            Assert.That(boundary.IsPointInside(10, 5), Is.True);
            Assert.That(boundary.IsPointInside(90, 5), Is.True);
            Assert.That(boundary.IsPointInside(50, 5), Is.False);
        });
    }

    [Test]
    public void Section_inside_percentage_combines_disjoint_outer_parts_and_subtracts_holes()
    {
        var boundary = new Boundary
        {
            OuterBoundary = Rectangle(0, 0, 20, 10),
            AdditionalOuterBoundaries = { Rectangle(80, 0, 100, 10) },
            InnerBoundaries = { Rectangle(5, 0, 15, 10) },
        };

        // A 120 m section line crosses 20 m in each outer part, minus the 10 m hole.
        var result = boundary.GetSegmentBoundaryStatus(new Vec2(50, 5), heading: 0, halfWidth: 60);

        Assert.That(result.InsidePercent, Is.EqualTo(0.25).Within(0.01));
        Assert.That(result.IsFullyInside, Is.False);
        Assert.That(result.IsFullyOutside, Is.False);
    }

    [Test]
    public void Area_includes_all_outer_parts_and_subtracts_inner_boundaries()
    {
        var boundary = new Boundary
        {
            OuterBoundary = Rectangle(0, 0, 20, 10),
            AdditionalOuterBoundaries = { Rectangle(80, 0, 100, 10) },
            InnerBoundaries = { Rectangle(5, 0, 15, 10) },
        };

        Assert.That(boundary.AreaHectares, Is.EqualTo(0.03).Within(1e-9));
    }
}
