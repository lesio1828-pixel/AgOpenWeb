// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

[TestFixture]
public sealed class GeoportalPageTests
{
    [Test]
    public void Geoportal_panel_exposes_only_the_two_parcel_pick_methods_and_transfer()
    {
        var html = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        var panel = html.Split("<section id=\"geoportal-panel\"", 2)[1]
            .Split("</section>", 2)[0];

        foreach (var id in new[]
        {
            "geoportal-pick-gps",
            "geoportal-pick-map",
            "geoportal-results",
            "geoportal-transfer"
        })
            Assert.That(panel, Does.Contain("id=\"" + id + "\""), id);

        Assert.That(panel, Does.Not.Contain("geoportal-search"));
        Assert.That(panel, Does.Not.Contain("geoportal-locality"));
        Assert.That(panel, Does.Not.Contain("geoportal-save-boundary"));
    }

    [Test]
    public void Client_selection_limit_matches_the_server_aggregation_limit()
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "magnum.js"));
        var host = File.ReadAllText(Path.Combine(
            RepoRoot(), "Shared", "AgOpenWeb.RemoteServer", "RemoteServerHost.cs"));

        Assert.That(js, Does.Contain("selectedCount + added >= 10"));
        Assert.That(js, Does.Contain("Osiągnięto limit 10 działek"));
        Assert.That(host, Does.Contain("ids.Length > 10"));
    }

    [Test]
    public void Geoportal_uses_the_shared_Draw_on_Map_touch_capture_without_changing_Draw()
    {
        var mapInput = File.ReadAllText(Path.Combine(WwwRoot(), "js", "map-input.js"));
        var geoportal = File.ReadAllText(Path.Combine(WwwRoot(), "js", "magnum.js"));
        var draw = File.ReadAllText(Path.Combine(WwwRoot(), "js", "tracks.js"));

        Assert.That(mapInput, Does.Contain("window.startMapTap = startMapTap"));
        Assert.That(mapInput, Does.Contain("if (gestureOnMap && !moved && mapTap)"));
        Assert.That(geoportal, Does.Contain("window.startMapTap({"));
        Assert.That(geoportal, Does.Contain("onTap: async (east, north) =>"));
        Assert.That(geoportal, Does.Contain("fetch('/api/geoportal/identify'"));
        Assert.That(draw, Does.Contain("startMapTap({ hint: satObstacle"));
        Assert.That(draw, Does.Contain("function satFinish()"));
    }

    [Test]
    public void Geoportal_identify_and_aggregate_endpoints_are_present()
    {
        var host = File.ReadAllText(Path.Combine(
            RepoRoot(), "Shared", "AgOpenWeb.RemoteServer", "RemoteServerHost.cs"));

        Assert.That(host, Does.Contain("/api/geoportal/identify"));
        Assert.That(host, Does.Contain("/api/geoportal/aggregate"));
    }

    [Test]
    public void Transfer_rechecks_selection_before_writing_to_agrochem()
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "magnum.js"));
        var transfer = js.Split("geoTransfer?.addEventListener('click'", 2)[1]
            .Split("close.addEventListener", 2)[0];

        var finalSelectionCheck = transfer.LastIndexOf("if (!sameGeoportalSelection(ids))", StringComparison.Ordinal);
        var parcelWrite = transfer.IndexOf("getElementById('ag-parcels').value = ids.join(', ')", StringComparison.Ordinal);
        var fieldWrite = transfer.IndexOf("getElementById('ag-field').value = generatedName", StringComparison.Ordinal);
        Assert.That(finalSelectionCheck, Is.GreaterThanOrEqualTo(0));
        Assert.That(parcelWrite, Is.GreaterThan(finalSelectionCheck));
        Assert.That(fieldWrite, Is.GreaterThan(finalSelectionCheck));
    }

    [Test]
    public void Transfer_preserves_manual_area_and_uses_geometry_only_when_not_edited()
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "magnum.js"));
        var transfer = js.Split("geoTransfer?.addEventListener('click'", 2)[1]
            .Split("close.addEventListener", 2)[0];

        Assert.That(transfer, Does.Contain("if (measuredArea != null && !agAreaWasEdited)"));
        Assert.That(transfer, Does.Contain("else if (agAreaWasEdited)"));
        Assert.That(transfer, Does.Contain("Zachowano ręcznie wpisaną powierzchnię"));
        Assert.That(transfer, Does.Contain("agAreaMeasurementMethod = 'GEOportal'"));
    }

    [Test]
    public void Geometry_area_sums_disconnected_components_and_subtracts_holes()
    {
        var area = File.ReadAllText(Path.Combine(WwwRoot(), "js", "geoportal-area.js"));

        Assert.That(area, Does.Contain("function splitPolygonComponents(wkt)"));
        Assert.That(area, Does.Contain("function geometryAreaHa(wkt)"));
        Assert.That(area, Does.Contain("const components = splitPolygonComponents(wkt)"));
        Assert.That(area, Does.Contain("total += Math.max(0, rings[0] - rings.slice(1).reduce"));
        Assert.That(area, Does.Contain("return Number.isFinite(total) && total > 0 ? total : null"));
    }

    private static string WwwRoot() =>
        Path.Combine(RepoRoot(), "Shared", "AgOpenWeb.RemoteServer", "wwwroot");

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln")))
            dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Could not locate repository root from test base directory.");
        return dir!.FullName;
    }
}
