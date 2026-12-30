// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Services.Geometry;
using AgOpenWeb.Services.Headland;

namespace AgOpenWeb.Services.Tests;

[TestFixture]
public class HeadlandBuilderMultiPartTests
{
    private static BoundaryPolygon Polygon(params (double e, double n)[] points)
    {
        var polygon = new BoundaryPolygon();
        foreach (var (e, n) in points)
            polygon.Points.Add(new BoundaryPoint(e, n, 0));
        polygon.UpdateBounds();
        return polygon;
    }

    [Test]
    public void BuildHeadland_keeps_every_ring_at_every_pass_for_each_disjoint_outer_part()
    {
        // The narrow 10 m neck disappears at a 6 m inward offset, leaving two lobes.
        var dumbbell = Polygon(
            (0, 0), (40, 0), (40, 15), (60, 15),
            (60, 0), (100, 0), (100, 40), (60, 40),
            (60, 25), (40, 25), (40, 40), (0, 40));
        var separate = Polygon(
            (200, 0), (260, 0), (260, 60), (200, 60));
        var boundary = new Boundary
        {
            OuterBoundary = dumbbell,
            AdditionalOuterBoundaries = new List<BoundaryPolygon> { separate }
        };
        var service = new HeadlandBuilderService(new PolygonOffsetService());

        var result = service.BuildHeadland(boundary, new HeadlandBuildOptions
        {
            Distance = 6,
            Passes = 2
        });

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.Multiple(() =>
        {
            Assert.That(result.OuterHeadlandPassRings, Has.Count.EqualTo(2),
                "one pass-group collection for each independent outer boundary");
            Assert.That(result.OuterHeadlandPassRings![0], Has.Count.EqualTo(2),
                "the dumbbell must have two successive passes");
            Assert.That(result.OuterHeadlandPassRings[0][0], Has.Count.EqualTo(2),
                "the first inward pass splits the dumbbell into two rings");
            Assert.That(result.OuterHeadlandPassRings[0][1], Has.Count.EqualTo(2),
                "both lobes continue inward on the next pass");
            Assert.That(result.OuterHeadlandPassRings[1], Has.Count.EqualTo(2),
                "the separate rectangle also has both passes");
            Assert.That(result.OuterHeadlandPassRings[1].All(pass => pass.Count == 1), Is.True);
            Assert.That(result.OuterHeadlandLines, Has.Count.EqualTo(3),
                "the final pass contains both dumbbell lobes and the separate field part");
            Assert.That(result.OuterHeadlandLines!.All(ring => ring.Count >= 3), Is.True);
        });
    }
}
