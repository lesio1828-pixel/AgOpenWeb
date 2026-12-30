// AgOpenWeb
// Copyright (C) 2024-2025 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Headland;

namespace AgOpenWeb.Models;

/// <summary>
/// Represents a field boundary with outer boundary and optional inner boundaries (holes)
/// Matches AgOpenGPS Boundary.txt format
/// </summary>
public class Boundary
{
    /// <summary>
    /// Outer boundary polygon (required)
    /// </summary>
    public BoundaryPolygon? OuterBoundary { get; set; }

    /// <summary>
    /// Additional disjoint outer polygons. Parts must not overlap; adjacent parcels should
    /// be unioned before being added. OuterBoundary remains the primary polygon for legacy
    /// callers and files.
    /// </summary>
    public List<BoundaryPolygon> AdditionalOuterBoundaries { get; set; } = new List<BoundaryPolygon>();

    /// <summary>
    /// Inner boundary polygons (holes/exclusions like ponds)
    /// </summary>
    public List<BoundaryPolygon> InnerBoundaries { get; set; } = new List<BoundaryPolygon>();

    /// <summary>
    /// Headland polygon - defines the inner working area boundary.
    /// Points INSIDE this polygon are the work area (sections ON).
    /// Points OUTSIDE (but inside outer boundary) are the headland zone (sections OFF).
    /// This is separate from InnerBoundaries which are holes to avoid.
    /// </summary>
    public BoundaryPolygon? HeadlandPolygon { get; set; }

    /// <summary>
    /// Whether this boundary is turned on for display/guidance
    /// </summary>
    public bool IsActive { get; set; } = true;

    /// <summary>
    /// Total area in hectares (calculated from outer boundary minus inner boundaries)
    /// </summary>
    public double AreaHectares
    {
        get
        {
            double area = OuterBoundary?.AreaHectares ?? 0;
            foreach (var outer in AdditionalOuterBoundaries)
                area += outer.AreaHectares;
            foreach (var inner in InnerBoundaries)
            {
                area -= inner.AreaHectares;
            }
            return area;
        }
    }

    /// <summary>
    /// Check if this boundary is valid (has a valid outer boundary)
    /// </summary>
    public bool IsValid => OuterBoundary?.IsValid == true || AdditionalOuterBoundaries.Exists(p => p.IsValid);

    /// <summary>
    /// Check if a point is inside the boundary area (inside outer, outside inner holes)
    /// AgOpenGPS FenceAreaService.IsPointInsideFenceArea: every inner boundary is out, drive-through
    /// or not. The drive-through flag lets a U-turn pass (CTurn), nothing more; section control,
    /// which uses this, applies nothing on an inner boundary (checklist 4.5).
    /// </summary>
    /// <param name="easting">Point easting coordinate</param>
    /// <param name="northing">Point northing coordinate</param>
    /// <returns>True if point is inside the usable boundary area</returns>
    public bool IsPointInside(double easting, double northing)
    {
        // The usable outer area is the union of the primary and additional disjoint parts.
        bool insideOuter = OuterBoundary?.IsPointInside(easting, northing) == true;
        if (!insideOuter)
        {
            foreach (var outer in AdditionalOuterBoundaries)
            {
                if (outer.IsPointInside(easting, northing))
                {
                    insideOuter = true;
                    break;
                }
            }
        }

        if (!insideOuter)
            return false;

        // Check if inside any inner boundary (hole) - if so, it's outside the usable area
        foreach (var innerBoundary in InnerBoundaries)
        {
            if (innerBoundary.IsPointInside(easting, northing))
            {
                return false;
            }
        }

        // Inside outer, outside all inner holes
        return true;
    }

    /// <summary>
    /// Check if a position is inside the boundary
    /// </summary>
    public bool IsPointInside(Position position)
    {
        return IsPointInside(position.Easting, position.Northing);
    }

    /// <summary>
    /// Get segment-based boundary status for a section.
    /// Checks if section segment is inside outer boundary and outside inner holes.
    /// </summary>
    /// <param name="sectionCenter">Center point of section in world coords.</param>
    /// <param name="heading">Section heading in radians.</param>
    /// <param name="halfWidth">Half the section width in meters.</param>
    /// <returns>Boundary result with inside percentage.</returns>
    public BoundaryResult GetSegmentBoundaryStatus(Vec2 sectionCenter, double heading, double halfWidth)
    {
        // No valid outer parts means no boundary: preserve the legacy always-inside behavior.
        bool hasOuter = OuterBoundary?.IsValid == true;
        foreach (var outer in AdditionalOuterBoundaries)
            hasOuter |= outer.IsValid;
        if (!hasOuter)
            return BoundaryResult.FullyInside;

        // Sum the covered intervals of disjoint outer parts. The Geoportal merger unions
        // touching parcels and keeps disconnected components separate, so these parts do not
        // overlap and their percentages can be added without double-counting.
        double outerInsidePercent = 0;
        bool outerCrosses = false;
        if (OuterBoundary?.IsValid == true)
        {
            var result = OuterBoundary.GetSegmentBoundaryStatus(sectionCenter, heading, halfWidth);
            outerInsidePercent += result.InsidePercent;
            outerCrosses |= result.CrossesBoundary;
        }
        foreach (var outer in AdditionalOuterBoundaries)
        {
            if (!outer.IsValid) continue;
            var result = outer.GetSegmentBoundaryStatus(sectionCenter, heading, halfWidth);
            outerInsidePercent += result.InsidePercent;
            outerCrosses |= result.CrossesBoundary;
        }
        outerInsidePercent = System.Math.Clamp(outerInsidePercent, 0, 1);

        // Check inner boundaries (holes) - subtract their inside portions. Drive-through ones
        // too: as in AgOpenGPS, the flag is for U-turns, and nothing is applied on an inner boundary.
        double effectiveInsidePercent = outerInsidePercent;

        foreach (var innerBoundary in InnerBoundaries)
        {
            var innerResult = innerBoundary.GetSegmentBoundaryStatus(sectionCenter, heading, halfWidth);

            // Portion inside inner boundary is "outside" the usable area
            effectiveInsidePercent -= innerResult.InsidePercent;
        }

        effectiveInsidePercent = System.Math.Max(0, effectiveInsidePercent);

        return new BoundaryResult(
            IsFullyInside: effectiveInsidePercent > 0.99,
            IsFullyOutside: effectiveInsidePercent < 0.01,
            CrossesBoundary: outerCrosses || effectiveInsidePercent != outerInsidePercent,
            InsidePercent: effectiveInsidePercent
        );
    }
}
