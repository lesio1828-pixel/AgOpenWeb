using System.Globalization;
using AgOpenWeb.Models.AgroChem;

namespace AgOpenWeb.Services.AgroChem;

/// <summary>
/// Conservative diagnostic for long, near-parallel, non-adjacent spray-track fragments.
/// The result is a warning only: it never changes the recorded worked-area measurement.
/// </summary>
public static class AgroChemGpsOverlapAnalyzer
{
    private const double MinimumChunkLengthMetres = 20.0;
    private const double MinimumLongitudinalOverlapMetres = 15.0;
    private const double MaximumDirectionDifferenceDegrees = 10.0;
    private const double MinimumPossibleOverlapWidthMetres = 0.5;
    private const int MaximumTrackPoints = 10_000;
    private const int MaximumChunks = 2_500;
    private const int MaximumReturnedPairs = 2_000;

    private sealed record Chunk(double X1, double Y1, double X2, double Y2, int RunIndex, int ChunkIndex);

    public static AgroChemGpsOverlapResult Analyze(
        IReadOnlyList<AgroChemGpsTrackPoint> points, double effectiveWidthMetres)
    {
        ArgumentNullException.ThrowIfNull(points);
        if (!double.IsFinite(effectiveWidthMetres) || effectiveWidthMetres <= 0 || effectiveWidthMetres > 100)
            throw new ArgumentOutOfRangeException(nameof(effectiveWidthMetres));
        if (points.Count > MaximumTrackPoints)
            throw new ArgumentException(FormattableString.Invariant($"Ślad GPS przekracza limit {MaximumTrackPoints} punktów."), nameof(points));
        if (points.Count < 2) return new(0, 0, 0, []);

        var chunks = BuildChunks(points);
        if (chunks.Count > MaximumChunks)
            throw new ArgumentException(FormattableString.Invariant($"Ślad GPS tworzy więcej niż {MaximumChunks} odcinków analizy."), nameof(points));

        var comparisons = 0;
        var potentialPairs = 0;
        var maximumWidth = 0.0;
        var segments = new List<AgroChemGpsOverlapSegment>();
        var minimumDot = Math.Cos(MaximumDirectionDifferenceDegrees * Math.PI / 180.0);

        for (var i = 0; i < chunks.Count; i++)
        {
            var a = chunks[i];
            var ax = a.X2 - a.X1;
            var ay = a.Y2 - a.Y1;
            var aLength = Math.Sqrt(ax * ax + ay * ay);
            if (aLength < MinimumChunkLengthMetres) continue;
            var ux = ax / aLength;
            var uy = ay / aLength;

            for (var j = i + 1; j < chunks.Count; j++)
            {
                var b = chunks[j];
                if (a.RunIndex == b.RunIndex && Math.Abs(a.ChunkIndex - b.ChunkIndex) < 2)
                    continue;

                var bx = b.X2 - b.X1;
                var by = b.Y2 - b.Y1;
                var bLength = Math.Sqrt(bx * bx + by * by);
                if (bLength < MinimumChunkLengthMetres) continue;

                comparisons++;
                var dot = Math.Abs((ax * bx + ay * by) / (aLength * bLength));
                if (dot < minimumDot) continue;

                var midpointDx = ((b.X1 + b.X2) - (a.X1 + a.X2)) * 0.5;
                var midpointDy = ((b.Y1 + b.Y2) - (a.Y1 + a.Y2)) * 0.5;
                var lateralDistance = Math.Abs(midpointDx * -uy + midpointDy * ux);
                var overlapWidth = effectiveWidthMetres - lateralDistance;
                if (overlapWidth < MinimumPossibleOverlapWidthMetres) continue;

                var aStart = a.X1 * ux + a.Y1 * uy;
                var aEnd = a.X2 * ux + a.Y2 * uy;
                var bStart = b.X1 * ux + b.Y1 * uy;
                var bEnd = b.X2 * ux + b.Y2 * uy;
                var overlapStart = Math.Max(Math.Min(aStart, aEnd), Math.Min(bStart, bEnd));
                var overlapEnd = Math.Min(Math.Max(aStart, aEnd), Math.Max(bStart, bEnd));
                if (overlapEnd - overlapStart < MinimumLongitudinalOverlapMetres) continue;

                potentialPairs++;
                maximumWidth = Math.Max(maximumWidth, overlapWidth);
                if (potentialPairs <= MaximumReturnedPairs)
                {
                    segments.Add(CreateSegment(a, overlapStart, overlapEnd, ux, uy));
                    segments.Add(CreateSegment(b, overlapStart, overlapEnd, ux, uy));
                }
            }
        }

        return new(comparisons, potentialPairs, maximumWidth, segments);
    }

    private static List<Chunk> BuildChunks(IReadOnlyList<AgroChemGpsTrackPoint> points)
    {
        var chunks = new List<Chunk>();
        var runIndex = 0;
        var chunkIndex = 0;
        var hasPrevious = false;
        var runStartX = 0.0;
        var runStartY = 0.0;
        var previousX = 0.0;
        var previousY = 0.0;
        var accumulated = 0.0;

        void Flush()
        {
            var dx = previousX - runStartX;
            var dy = previousY - runStartY;
            var length = Math.Sqrt(dx * dx + dy * dy);
            if (length >= MinimumChunkLengthMetres)
            {
                chunks.Add(new(runStartX, runStartY, previousX, previousY, runIndex, chunkIndex++));
            }
            runStartX = previousX;
            runStartY = previousY;
            accumulated = 0.0;
        }

        foreach (var point in points)
        {
            if (!double.IsFinite(point.Easting) || !double.IsFinite(point.Northing)
                || Math.Abs(point.Easting) > 10_000_000 || Math.Abs(point.Northing) > 10_000_000)
            {
                if (hasPrevious) Flush();
                hasPrevious = false;
                runIndex++;
                chunkIndex = 0;
                continue;
            }

            var x = point.Easting;
            var y = point.Northing;
            if (!hasPrevious || point.StartsNewSegment)
            {
                if (hasPrevious) Flush();
                hasPrevious = true;
                runIndex++;
                chunkIndex = 0;
                runStartX = previousX = x;
                runStartY = previousY = y;
                accumulated = 0.0;
                continue;
            }

            var dx = x - previousX;
            var dy = y - previousY;
            var step = Math.Sqrt(dx * dx + dy * dy);
            if (step <= 0.5 || step > 30.0)
            {
                Flush();
                runIndex++;
                chunkIndex = 0;
                runStartX = previousX = x;
                runStartY = previousY = y;
                accumulated = 0.0;
                continue;
            }

            previousX = x;
            previousY = y;
            accumulated += step;
            if (accumulated >= MinimumChunkLengthMetres) Flush();
        }
        if (hasPrevious) Flush();
        return chunks;
    }

    private static AgroChemGpsOverlapSegment CreateSegment(
        Chunk chunk, double projectionStart, double projectionEnd, double axisX, double axisY)
    {
        var startProjection = chunk.X1 * axisX + chunk.Y1 * axisY;
        var endProjection = chunk.X2 * axisX + chunk.Y2 * axisY;
        var projectionLength = endProjection - startProjection;
        if (Math.Abs(projectionLength) < 0.000001)
            return new(chunk.X1, chunk.Y1, chunk.X2, chunk.Y2);

        var startRatio = Math.Clamp((projectionStart - startProjection) / projectionLength, 0.0, 1.0);
        var endRatio = Math.Clamp((projectionEnd - startProjection) / projectionLength, 0.0, 1.0);
        return new(
            chunk.X1 + (chunk.X2 - chunk.X1) * startRatio,
            chunk.Y1 + (chunk.Y2 - chunk.Y1) * startRatio,
            chunk.X1 + (chunk.X2 - chunk.X1) * endRatio,
            chunk.Y1 + (chunk.Y2 - chunk.Y1) * endRatio);
    }
}

public sealed record AgroChemGpsOverlapRequest(
    IReadOnlyList<AgroChemGpsTrackPoint> Points, double EffectiveSprayWidthMetres);

public sealed record AgroChemGpsOverlapSegment(
    double StartEasting, double StartNorthing, double EndEasting, double EndNorthing);

public sealed record AgroChemGpsOverlapResult(
    int ComparedChunkPairs, int PotentialOverlapPairs, double MaximumPotentialOverlapWidthMetres,
    IReadOnlyList<AgroChemGpsOverlapSegment> PotentialSegments)
{
    public bool HasPotentialOverlap => PotentialOverlapPairs > 0;
}
