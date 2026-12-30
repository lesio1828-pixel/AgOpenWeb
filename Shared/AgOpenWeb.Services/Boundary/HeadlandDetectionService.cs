// AgOpenWeb
// Copyright (C) 2024-2025 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Headland;
using System;
using System.Collections.Generic;
using System.Linq;

namespace AgOpenWeb.Services.Headland
{
    /// <summary>
    /// Service for detecting tool position relative to headland boundaries.
    /// Supports section control, proximity warnings, and look-ahead detection.
    /// </summary>
    public class HeadlandDetectionService
    {

        /// <summary>
        /// Perform headland detection for tool sections and proximity.
        /// </summary>
        public HeadlandDetectionOutput DetectHeadland(HeadlandDetectionInput input)
        {
            var output = new HeadlandDetectionOutput();

            if (GetOuterParts(input.Boundaries).Count == 0)
            {
                return output;
            }

            // Detect section corner positions
            DetectToolCorners(input, output);

            // Detect look-ahead positions for section control
            DetectToolLookOnPoints(input, output);

            // Calculate proximity to headland boundary
            CalculateHeadlandProximity(input, output);

            return output;
        }

        /// <summary>
        /// Check if a point is inside the headland area (accounting for holes).
        /// </summary>
        public bool IsPointInsideHeadArea(Vec2 point, List<BoundaryData> boundaries)
        {
            var outerParts = GetOuterParts(boundaries);
            if (outerParts.Count == 0)
                return false;

            var point3 = new Vec3(point.Easting, point.Northing, 0);
            bool insideAnyOuter = false;
            foreach (var outer in outerParts)
            {
                if (GeometryMath.IsPointInPolygon(outer.HeadlandLine, point3))
                {
                    insideAnyOuter = true;
                    break;
                }
            }

            if (!insideAnyOuter)
                return false;

            foreach (var hole in GetInnerParts(boundaries))
            {
                if (hole.HeadlandLine.Count >= 3 &&
                    GeometryMath.IsPointInPolygon(hole.HeadlandLine, point3))
                    return false;
            }

            return true;
        }

        private static List<BoundaryData> GetOuterParts(List<BoundaryData> boundaries)
        {
            var explicitlyMarked = boundaries.Where(b => b.IsOuterPart && b.HeadlandLine.Count >= 3).ToList();
            if (explicitlyMarked.Count > 0)
                return explicitlyMarked;

            // Backward compatibility with the original first-outer/rest-holes model.
            return boundaries.Count > 0 && boundaries[0].HeadlandLine.Count >= 3
                ? new List<BoundaryData> { boundaries[0] }
                : new List<BoundaryData>();
        }

        private static List<BoundaryData> GetInnerParts(List<BoundaryData> boundaries)
        {
            var hasExplicitOuterParts = boundaries.Any(b => b.IsOuterPart);
            if (hasExplicitOuterParts)
                return boundaries.Where(b => !b.IsOuterPart && b.IsDriveThru && b.HeadlandLine.Count >= 3).ToList();

            return boundaries.Skip(1).Where(b => b.HeadlandLine.Count >= 3).ToList();
        }

        private void DetectToolCorners(HeadlandDetectionInput input, HeadlandDetectionOutput output)
        {
            if (input.Sections.Count == 0)
            {
                return;
            }

            bool isLeftInWk, isRightInWk = true;

            for (int j = 0; j < input.Sections.Count; j++)
            {
                // For first section, check left point. For others, reuse previous right point check
                isLeftInWk = j == 0
                    ? IsPointInsideHeadArea(input.Sections[j].LeftPoint, input.Boundaries)
                    : isRightInWk;

                isRightInWk = IsPointInsideHeadArea(input.Sections[j].RightPoint, input.Boundaries);

                // Save left side (first section only)
                if (j == 0)
                {
                    output.IsLeftSideInHeadland = !isLeftInWk;
                }

                // Section is in headland if both corners are NOT in work area
                var status = new SectionHeadlandStatus(!isLeftInWk && !isRightInWk, IsLookOnInHeadland: false);
                output.SectionStatus.Add(status);
            }

            // Save right side (last section)
            output.IsRightSideInHeadland = !isRightInWk;

            // Tool is in headland if both outer points are in headland
            output.IsToolOuterPointsInHeadland = output.IsLeftSideInHeadland && output.IsRightSideInHeadland;
        }

        private void DetectToolLookOnPoints(HeadlandDetectionInput input, HeadlandDetectionOutput output)
        {
            if (input.Sections.Count == 0 || output.SectionStatus.Count != input.Sections.Count)
            {
                return;
            }

            bool isLookRightIn = false;

            Vec3 toolFix = input.VehiclePosition;
            double sinAB = Math.Sin(toolFix.Heading);
            double cosAB = Math.Cos(toolFix.Heading);

            // Generate look-ahead points for finding closest point
            double pos = 0;
            double mOn = (input.LookAhead.LookAheadDistanceOnPixelsRight - input.LookAhead.LookAheadDistanceOnPixelsLeft)
                         / input.LookAhead.TotalWidth;

            for (int j = 0; j < input.Sections.Count; j++)
            {
                // For first section, check left look-ahead point. For others, reuse previous right point check
                bool isLookLeftIn = j == 0
                    ? IsPointInsideHeadArea(new Vec2(
                        input.Sections[j].LeftPoint.Easting + (sinAB * input.LookAhead.LookAheadDistanceOnPixelsLeft * 0.1),
                        input.Sections[j].LeftPoint.Northing + (cosAB * input.LookAhead.LookAheadDistanceOnPixelsLeft * 0.1)),
                        input.Boundaries)
                    : isLookRightIn;

                pos += input.Sections[j].SectionWidth;
                double endHeight = (input.LookAhead.LookAheadDistanceOnPixelsLeft + (mOn * pos)) * 0.1;

                isLookRightIn = IsPointInsideHeadArea(new Vec2(
                    input.Sections[j].RightPoint.Easting + (sinAB * endHeight),
                    input.Sections[j].RightPoint.Northing + (cosAB * endHeight)),
                    input.Boundaries);

                // Look-ahead is in headland if both look points are NOT in work area
                output.SectionStatus[j] = output.SectionStatus[j] with { IsLookOnInHeadland = !isLookLeftIn && !isLookRightIn };
            }
        }

        private void CalculateHeadlandProximity(HeadlandDetectionInput input, HeadlandDetectionOutput output)
        {
            var outerParts = GetOuterParts(input.Boundaries);
            if (!input.IsHeadlandOn || outerParts.Count == 0)
            {
                output.HeadlandNearestPoint = null;
                output.HeadlandDistance = null;
                output.ShouldTriggerWarning = false;
                return;
            }

            Vec3 vehiclePos = input.VehiclePosition;
            Vec2? nearest = null;
            double distance = double.MaxValue;
            foreach (var part in outerParts)
            {
                if (part.HeadlandLine.Count < 2)
                    continue;

                var candidate = GeometryMath.RaycastToPolygon(vehiclePos, part.HeadlandLine);
                if (!candidate.HasValue)
                    continue;

                var candidateDistance = GeometryMath.Distance(vehiclePos.ToVec2(), candidate.Value);
                if (candidateDistance < distance)
                {
                    distance = candidateDistance;
                    nearest = candidate;
                }
            }

            if (!nearest.HasValue)
            {
                output.HeadlandNearestPoint = null;
                output.HeadlandDistance = null;
                output.ShouldTriggerWarning = false;
                return;
            }

            Vec2 nearestVal = nearest.Value;
            output.HeadlandNearestPoint = nearestVal;
            output.HeadlandDistance = distance;

            // Treat the union of all outer parts as the field area, excluding holes.
            bool isInside = IsPointInsideHeadArea(vehiclePos.ToVec2(), input.Boundaries);

            // Calculate angle to nearest point
            double dx = nearestVal.Easting - vehiclePos.Easting;
            double dy = nearestVal.Northing - vehiclePos.Northing;
            double angleToPolygon = Math.Atan2(dx, dy);
            double headingDiff = GeometryMath.AngleDiff(vehiclePos.Heading, angleToPolygon);
            bool headingOk = headingDiff < GeometryMath.ToRadians(60);

            // Warning logic: trigger if heading toward boundary and within threshold
            output.ShouldTriggerWarning =
                (isInside && headingOk && distance < 20.0) ||
                (!isInside && headingOk && distance < 5.0);
        }
    }
}
