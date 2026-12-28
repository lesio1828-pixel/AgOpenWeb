using AgOpenWeb.Models.AgroChem;
using AgOpenWeb.Services.AgroChem;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.AgroChem;

[TestFixture]
public sealed class AgroChemGpsOverlapAnalyzerTests
{
    [Test]
    public void Analyze_FindsLongParallelRunsWithinEffectiveSprayWidth()
    {
        var points = BuildRun(0, startsNewSegment: true)
            .Concat(BuildRun(4, startsNewSegment: true)).ToArray();

        var result = AgroChemGpsOverlapAnalyzer.Analyze(points, 24);

        Assert.That(result.HasPotentialOverlap, Is.True);
        Assert.That(result.PotentialOverlapPairs, Is.GreaterThan(0));
        Assert.That(result.MaximumPotentialOverlapWidthMetres, Is.EqualTo(20).Within(0.01));
        Assert.That(result.PotentialSegments, Is.Not.Empty);
    }

    [Test]
    public void Analyze_DoesNotFlagRunsSeparatedBeyondSprayWidth()
    {
        var points = BuildRun(0, startsNewSegment: true)
            .Concat(BuildRun(30, startsNewSegment: true)).ToArray();

        var result = AgroChemGpsOverlapAnalyzer.Analyze(points, 24);

        Assert.That(result.HasPotentialOverlap, Is.False);
        Assert.That(result.PotentialSegments, Is.Empty);
    }

    [Test]
    public void Analyze_RejectsExcessiveTrackPointCount()
    {
        var points = Enumerable.Range(0, 10_001)
            .Select(i => new AgroChemGpsTrackPoint(i, 0, i == 0)).ToArray();

        Assert.Throws<ArgumentException>(() => AgroChemGpsOverlapAnalyzer.Analyze(points, 24));
    }

    private static IEnumerable<AgroChemGpsTrackPoint> BuildRun(double northing, bool startsNewSegment)
    {
        for (var easting = 0.0; easting <= 50.0; easting += 5.0)
            yield return new(easting, northing, easting == 0 && startsNewSegment);
    }
}
