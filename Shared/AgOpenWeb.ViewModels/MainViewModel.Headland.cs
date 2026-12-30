// AgOpenWeb
// Copyright (C) 2024-2025 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Headland;
using Microsoft.Extensions.Logging;

using AgOpenWeb.Services;

namespace AgOpenWeb.ViewModels;

/// <summary>
/// MainViewModel partial class containing headland segment offset computation,
/// headland polygon building from segments, and related geometry helpers.
/// </summary>
public partial class MainViewModel
{
    /// <summary>
    /// Compute offset points for a headland segment by offsetting boundary points inward
    /// (<see cref="Services.Headland.HeadlandSegmentBuilder.ComputeSegmentOffset"/>, against the
    /// open field's outer boundary).
    /// </summary>
    public void ComputeSegmentOffset(Models.Headland.HeadlandSegment segment) =>
        Services.Headland.HeadlandSegmentBuilder.ComputeSegmentOffset(segment, State.Field.CurrentBoundary?.OuterBoundary);

    /// <summary>
    /// Build the headland polygon from segments. If a single Boundary segment exists,
    /// use its offset points directly. Otherwise, concatenate all segment offset points
    /// and check if they form a loop.
    /// </summary>
    private static IEnumerable<Models.BoundaryPolygon> GetOuterBoundaryParts(Models.Boundary? boundary)
    {
        if (boundary?.OuterBoundary is { IsValid: true } primary)
            yield return primary;

        if (boundary?.AdditionalOuterBoundaries == null)
            yield break;

        foreach (var part in boundary.AdditionalOuterBoundaries)
            if (part is { IsValid: true })
                yield return part;
    }

    private static List<Vec3> CreateClosedHeadlandRing(Models.BoundaryPolygon boundary)
    {
        var points = boundary.Points
            .Select(point => new Vec3(point.Easting, point.Northing, point.Heading))
            .ToList();
        if (points.Count >= 3 &&
            (points[0].Easting != points[^1].Easting || points[0].Northing != points[^1].Northing))
            points.Add(new Vec3(points[0].Easting, points[0].Northing, points[0].Heading));
        return points;
    }

    public void BuildHeadlandFromSegments()
    {
        if (HeadlandSegments.Count == 0)
        {
            // With no edited segments, preserve every independent outer field part.
            var boundary = State.Field.CurrentBoundary;
            var originalBoundaryRings = GetOuterBoundaryParts(boundary)
                .Select(CreateClosedHeadlandRing)
                .Where(line => line.Count >= 3)
                .ToList();

            CurrentHeadlandLines = originalBoundaryRings;
            HasHeadland = originalBoundaryRings.Count > 0;
            IsHeadlandOn = originalBoundaryRings.Count > 0;
            _mapService.SetHeadlandVisible(originalBoundaryRings.Count > 0);
            OnPropertyChanged(nameof(HeadlandStatusText));
            return;
        }

        // A whole-boundary segment is the direct closed-polygon offset path.
        // Use the all-components builder here so a collapsed neck does not silently
        // discard one of the resulting field regions before saving to FieldState.
        if (HeadlandSegments.Count == 1 &&
            HeadlandSegments[0].Type == Models.Headland.HeadlandSegmentType.Boundary)
        {
            var boundary = State.Field.CurrentBoundary;
            var segment = HeadlandSegments[0];
            var boundaryJoinType = IsHeadlandCurveMode
                ? Services.Geometry.OffsetJoinType.Round
                : Services.Geometry.OffsetJoinType.Miter;
            var built = _headlandBuilderService.BuildHeadland(boundary,
                new Services.Headland.HeadlandBuildOptions
                {
                    Distance = segment.Offset,
                    Passes = 1,
                    JoinType = boundaryJoinType
                });
            if (!built.Success || built.OuterHeadlandLines == null || built.OuterHeadlandLines.Count == 0)
            {
                ReportFailure(built.ErrorMessage ?? "Headland could not be built");
                return;
            }

            var builtRings = built.OuterHeadlandLines
                .Where(line => line is { Count: >= 3 })
                .Select(line =>
                {
                    var ring = line.Select(point => new Vec3(point.Easting, point.Northing, point.Heading)).ToList();
                    if (ring[0].Easting != ring[^1].Easting || ring[0].Northing != ring[^1].Northing)
                        ring.Add(new Vec3(ring[0].Easting, ring[0].Northing, ring[0].Heading));
                    return ring;
                })
                .Where(ring => ring.Count >= 4)
                .ToList();
            if (builtRings.Count == 0)
            {
                ReportFailure("Headland offset collapsed all boundary parts");
                return;
            }

            CurrentHeadlandLines = builtRings;
            HasHeadland = true;
            IsHeadlandOn = true;
            _mapService.SetHeadlandVisible(true);
            OnPropertyChanged(nameof(HeadlandStatusText));
            OnPropertyChanged(nameof(CurrentHeadlandLineForPreview));
            segment.IsEffective = true;
            SaveHeadlandSegments();
            StatusMessage = $"Headland modified ({builtRings.Count} independent ring(s))";
            return;
        }

        // Start with headland = boundary
        var bnd = State.Field.CurrentBoundary?.OuterBoundary;
        if (bnd?.Points == null || bnd.Points.Count < 3)
        {
            ReportFailure("No boundary for headland");
            return;
        }

        var (headland, cutsApplied) = Services.Headland.HeadlandSegmentBuilder.Build(HeadlandSegments, bnd, _logger);

        // Segment editing currently applies to the primary boundary. Generate independent
        // inward-offset rings for every additional outer part instead of omitting them.
        var rings = new List<List<Vec3>>();
        if (headland is { Count: >= 3 })
            rings.Add(headland);

        var extraParts = GetOuterBoundaryParts(State.Field.CurrentBoundary).Skip(1);
        var joinType = IsHeadlandCurveMode
            ? Services.Geometry.OffsetJoinType.Round
            : Services.Geometry.OffsetJoinType.Miter;
        foreach (var part in extraParts)
        {
            var offset = _headlandBuilderService.PreviewHeadland(
                part.Points.Select(point => new Models.Base.Vec2(point.Easting, point.Northing)).ToList(),
                HeadlandDistance,
                joinType);
            if (offset is { Count: >= 3 })
            {
                var ring = offset.Select(point => new Vec3(point.Easting, point.Northing, 0)).ToList();
                if (ring[0].Easting != ring[^1].Easting || ring[0].Northing != ring[^1].Northing)
                    ring.Add(new Vec3(ring[0].Easting, ring[0].Northing, ring[0].Heading));
                rings.Add(ring);
            }
        }

        CurrentHeadlandLines = rings;
        HasHeadland = rings.Count > 0;
        IsHeadlandOn = rings.Count > 0;
        _mapService.SetHeadlandVisible(rings.Count > 0);

        OnPropertyChanged(nameof(HeadlandStatusText));
        OnPropertyChanged(nameof(CurrentHeadlandLineForPreview));
        // Build can return no primary ring when the edited offsets do not form a loop.
        // Additional outer parts may still have produced valid rings, so never dereference
        // the nullable primary result while reporting the build.
        var primaryPointCount = headland?.Count ?? 0;
        if (headland != null)
        {
            for (int p = 0; p < headland.Count; p++)
                _logger.LogDebug($"[Headland] Point {p}: E={headland[p].Easting:F1} N={headland[p].Northing:F1}");
        }

        StatusMessage = cutsApplied > 0
            ? $"Headland modified ({cutsApplied} cuts, {primaryPointCount} primary points; {rings.Count} ring(s))"
            : $"Headland built ({primaryPointCount} primary points; {rings.Count} ring(s))";

        SaveHeadlandSegments();
    }

    /// <summary>The drawable offset line for a segment — its inward-offset points plus the
    /// straight extension overshoots at each end. This is exactly what the headland build
    /// intersects/trims against neighbours, so drawing it shows the operator the lines that
    /// must cross to enclose the headland (mirrors native's "Create and Edit Headland" view).</summary>
    public List<Vec3> GetHeadlandSegmentEditLine(Models.Headland.HeadlandSegment seg)
        => HeadlandGeometry.BuildOffsetLineWithExtensions(seg);

    private void SaveHeadlandSegments()
    {
        if (!IsFieldOpen || string.IsNullOrEmpty(CurrentFieldName)) return;
        try
        {
            var fieldsDir = _settingsService.Settings.FieldsDirectory;
            if (string.IsNullOrEmpty(fieldsDir))
                fieldsDir = Path.Combine(AppDataRoot.Documents, "Fields");
            var fieldPath = Path.Combine(fieldsDir, CurrentFieldName);
            Services.Headland.HeadlandSegmentFileService.Save(fieldPath, HeadlandSegments);
        }
        catch (System.Exception ex)
        {
            _logger.LogDebug($"[Headland] Failed to save headland segments: {ex.Message}");
        }
    }

    /// <summary>
    /// The operator redrew, re-recorded, rebuilt or deleted the outer boundary. The headland and
    /// the tram lines were built on the old one and would stay where it was: a headland outside
    /// the new field, tram lines along the old edge, a headland with no boundary at all. A
    /// whole-boundary headland segment is rebuilt on the new boundary at its distance; a line or
    /// curve segment named points of the old boundary and is dropped; the tram systems are
    /// rebuilt (a boundary system follows the new boundary, a track system is clipped to it).
    /// Returns what was done, for the status line; empty when there was nothing to do.
    /// </summary>
    private string OuterBoundaryChanged()
    {
        // The builder's undo goes: the lists it kept name points of the old boundary.
        _sessionData.Headland.ForgetHistory();
        var done = new List<string>();
        var droppedNames = new List<string>();
        var outer = State.Field.CurrentBoundary?.OuterBoundary;
        bool hasOuter = outer?.Points != null && outer.Points.Count >= 3;

        if (HeadlandSegments.Count > 0 || HasHeadland)
        {
            if (!hasOuter)
            {
                SelectedHeadlandSegment = null;
                _sessionData.Headland.Clear();
                ClearHeadland();
                done.Add("headland removed");
            }
            else
            {
                for (int i = HeadlandSegments.Count - 1; i >= 0; i--)
                {
                    if (HeadlandSegments[i].Type == Models.Headland.HeadlandSegmentType.Boundary) continue;
                    if (ReferenceEquals(SelectedHeadlandSegment, HeadlandSegments[i])) SelectedHeadlandSegment = null;
                    droppedNames.Insert(0, HeadlandSegments[i].Name);
                    _sessionData.Headland.RemoveAt(i);
                }
                int dropped = droppedNames.Count;
                if (HeadlandSegments.Count == 0)
                {
                    ClearHeadland();
                    done.Add("headland removed (its lines were drawn on the old boundary)");
                }
                else
                {
                    var ring = new List<Vec3>(outer!.Points.Count + 1);
                    foreach (var p in outer.Points) ring.Add(new Vec3(p.Easting, p.Northing, p.Heading));
                    ring.Add(ring[0]);
                    foreach (var seg in HeadlandSegments)
                    {
                        seg.BoundaryPoints = new List<Vec3>(ring);
                        seg.BoundaryStartIndex = 0;
                        seg.BoundaryEndIndex = outer.Points.Count - 1;
                        ComputeSegmentOffset(seg);
                    }
                    BuildHeadlandFromSegments();
                    done.Add(dropped > 0
                        ? $"headland rebuilt on the new boundary ({dropped} line/curve segment(s) of the old one dropped)"
                        : "headland rebuilt on the new boundary");
                }
            }
        }

        if (TramSystems.Count > 0 || _tramLineService.HasTramLines)
        {
            RebuildAndSaveTram();
            done.Add("tram lines rebuilt");
        }
        string summary = string.Join(", ", done);

        // A line or curve segment named points of the old boundary, so it can't be carried over.
        // The operator drew it: say so in a notification, not only in the status line.
        if (droppedNames.Count > 0)
            FailureReported?.Invoke(
                $"Headland: {string.Join(", ", droppedNames)} drawn on the old boundary, removed. Draw them again on the new boundary.");
        return summary;
    }

}
