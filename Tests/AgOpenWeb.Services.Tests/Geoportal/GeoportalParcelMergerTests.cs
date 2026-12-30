using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using AgOpenWeb.Services.Geoportal;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.Geoportal;

[TestFixture]
public sealed class GeoportalParcelMergerTests
{
    [Test]
    public void MergeAdjacentParcels_UnionsSharedBoundaryIntoSinglePolygon()
    {
        const string first = "SRID=4326;POLYGON((0 0,1 0,1 1,0 1,0 0))";
        const string second = "POLYGON((1 0,2 0,2 1,1 1,1 0))";

        var mergedWkt = GeoportalParcelMerger.MergeAdjacentParcels([first, second]);
        var merged = new WKTReader().Read(mergedWkt);

        Assert.That(merged, Is.TypeOf<Polygon>());
        Assert.That(merged.Area, Is.EqualTo(2).Within(0.000001));
        Assert.That(((Polygon)merged).NumInteriorRings, Is.Zero);
    }

    [Test]
    public void MergeAdjacentParcels_PreservesDisconnectedParcelsAsMultiPolygon()
    {
        const string first = "POLYGON((0 0,1 0,1 1,0 1,0 0))";
        const string second = "POLYGON((3 0,4 0,4 1,3 1,3 0))";

        var mergedWkt = GeoportalParcelMerger.MergeAdjacentParcels([first, second]);
        var merged = new WKTReader().Read(mergedWkt);

        Assert.That(merged, Is.TypeOf<MultiPolygon>());
        Assert.That(merged.NumGeometries, Is.EqualTo(2));
        Assert.That(merged.Area, Is.EqualTo(2).Within(0.000001));
    }

    [Test]
    public void MergeAdjacentParcels_PreservesInteriorHolesForNetAreaCalculation()
    {
        const string polygonWithHole =
            "POLYGON((0 0,10 0,10 10,0 10,0 0),(2 2,8 2,8 8,2 8,2 2))";

        var mergedWkt = GeoportalParcelMerger.MergeAdjacentParcels([polygonWithHole]);
        var merged = new WKTReader().Read(mergedWkt);

        Assert.That(merged, Is.TypeOf<Polygon>());
        Assert.That(((Polygon)merged).NumInteriorRings, Is.EqualTo(1));
        Assert.That(merged.Area, Is.EqualTo(64).Within(0.000001));
    }
}
