// AgOpenWeb
// Copyright (C) 2024-2025 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Services.Geometry;

namespace AgOpenWeb.Services.Headland;

/// <summary>
/// Service for building headland lines from field boundaries
/// </summary>
public class HeadlandBuilderService(IPolygonOffsetService polygonOffsetService) : IHeadlandBuilderService
{
    /// <inheritdoc/>
    public HeadlandBuildResult BuildHeadland(Boundary boundary, HeadlandBuildOptions options)
    {
        if (boundary == null)
            return HeadlandBuildResult.Fail("No valid boundary available");
        if (options.Distance <= 0)
            return HeadlandBuildResult.Fail("Headland distance must be greater than 0");

        var outerParts = new List<List<Vec2>>();
        if (boundary.OuterBoundary is { IsValid: true } primary)
            outerParts.Add(primary.Points.Select(p => new Vec2(p.Easting, p.Northing)).ToList());
        outerParts.AddRange(boundary.AdditionalOuterBoundaries
            .Where(p => p.IsValid)
            .Select(p => p.Points.Select(point => new Vec2(point.Easting, point.Northing)).ToList()));

        outerParts = outerParts.Where(points => points.Count >= 3).ToList();
        if (outerParts.Count == 0)
            return HeadlandBuildResult.Fail("No valid outer boundary available");

        var allOuterLines = new List<List<Vec3>>();
        var allPartPasses = new List<List<List<Vec3>>>();
        var allPartPassRings = new List<List<List<List<Vec3>>>>();

        foreach (var boundaryPoints in outerParts)
        {
            if (options.Passes <= 1)
            {
                // A single boundary can split into multiple independent inner regions
                // when a narrow neck collapses. Preserve every resulting headland ring.
                var offsets = polygonOffsetService.CreateInwardOffsets(
                    boundaryPoints, options.Distance, options.JoinType);
                var singlePassRings = new List<List<Vec3>>();
                foreach (var offset in offsets.Where(pass => pass != null && pass.Count >= 3))
                {
                    var line = polygonOffsetService.CalculatePointHeadings(offset);
                    if (line.Count < 3)
                        continue;
                    singlePassRings.Add(line);
                    allOuterLines.Add(line);
                }
                if (singlePassRings.Count > 0)
                {
                    allPartPasses.Add(new List<List<Vec3>> { singlePassRings[0] });
                    allPartPassRings.Add(new List<List<List<Vec3>>> { singlePassRings });
                }
                continue;
            }

            var generatedPassGroups = polygonOffsetService.CreateMultiPassOffsetGroups(
                boundaryPoints, options.Distance, options.Passes, options.JoinType);
            var validPassGroups = generatedPassGroups
                .Select(level => level
                    .Where(ring => ring != null && ring.Count >= 3)
                    .Select(ring => polygonOffsetService.CalculatePointHeadings(ring))
                    .Where(ring => ring.Count >= 3)
                    .ToList())
                .Where(level => level.Count > 0)
                .ToList();
            if (validPassGroups.Count == 0)
                continue;

            allPartPassRings.Add(validPassGroups);
            allPartPasses.Add(validPassGroups.Select(level => level[0]).ToList());
            allOuterLines.AddRange(validPassGroups[validPassGroups.Count - 1]);
        }

        if (allOuterLines.Count == 0)
            return HeadlandBuildResult.Fail("Headland distance too large - all boundary parts collapsed");

        return new HeadlandBuildResult
        {
            Success = true,
            OuterHeadlandLine = allOuterLines[0],
            OuterHeadlandLines = allOuterLines,
            AllPasses = allPartPasses[0],
            OuterHeadlandPasses = allPartPasses,
            OuterHeadlandPassRings = allPartPassRings
        };
    }

    /// <inheritdoc/>
    public List<Vec2>? PreviewHeadland(List<Vec2> boundaryPoints, double distance, OffsetJoinType joinType = OffsetJoinType.Round)
    {
        if (boundaryPoints == null || boundaryPoints.Count < 3 || distance <= 0)
        {
            return null;
        }

        return polygonOffsetService.CreateInwardOffset(boundaryPoints, distance, joinType);
    }

    /// <inheritdoc/>
    public HeadlandBuildResult BuildAllHeadlands(Boundary boundary, HeadlandBuildOptions options)
    {
        // First build outer headland
        var outerResult = BuildHeadland(boundary, options);

        if (!outerResult.Success)
        {
            return outerResult;
        }

        // Build inner boundary headlands (outward offset for islands)
        if (options.IncludeInnerBoundaries && boundary.InnerBoundaries.Count > 0)
        {
            var innerHeadlands = new List<List<Vec3>>();

            foreach (var innerBoundary in boundary.InnerBoundaries)
            {
                if (!innerBoundary.IsValid || innerBoundary.IsDriveThrough)
                    continue;

                var innerPoints = innerBoundary.Points
                    .Select(p => new Vec2(p.Easting, p.Northing))
                    .ToList();

                // Outward offset for inner boundaries (headland goes around the island)
                var offsetPoints = polygonOffsetService.CreateOutwardOffset(
                    innerPoints,
                    options.Distance,
                    options.JoinType);

                if (offsetPoints != null && offsetPoints.Count >= 3)
                {
                    var withHeadings = polygonOffsetService.CalculatePointHeadings(offsetPoints);
                    innerHeadlands.Add(withHeadings);
                }
            }

            outerResult.InnerHeadlandLines = innerHeadlands;
        }

        return outerResult;
    }
}
