// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Text.RegularExpressions;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// The boundary menu and the recorder can be read on a tablet. Their buttons were icons whose words
/// were only a title (a tooltip: shown under a mouse, never under a finger), and the recorder said
/// "Stop Record Pause Boundary" whether it recorded the field's outer boundary or an obstacle: on a
/// tester's field (Couto da Ribeira, 20 Nov 2026) three obstacles driven round with the field's
/// button (the steering wheel, beside the obstacle's) were each saved as the outer boundary.
/// </summary>
[TestFixture]
public class BoundaryRecorderPageTests
{
    private static BoundaryDto Recording(bool obstacle) => new(
        Array.Empty<BoundaryItemDto>(), -1, true, true, false, 12, 0.5, 100, true, true, false,
        new double[] { 1, 2, 3, 4 }, obstacle);

    [Test]
    public void The_obstacle_flag_is_the_Boundary_frame_s_last_byte()
    {
        Assert.Multiple(() =>
        {
            Assert.That(WireCodec.EncodeBoundary(Recording(true))[^1], Is.EqualTo(1), "an obstacle");
            Assert.That(WireCodec.EncodeBoundary(Recording(false))[^1], Is.EqualTo(0), "the field's boundary");
        });
    }

    [Test]
    public void Every_button_with_an_icon_has_its_words_under_it()
    {
        var html = Html();
        var menu = Between(html, "<div id=\"boundarymenu\"", "<div class=\"bm-lhdr\">");
        var recorder = Between(html, "<div id=\"boundaryplayer\"", "<!-- Import KML boundary picker");
        var buttons = Regex.Matches(menu + recorder, "<button ([^>]*)>(.*?)</button>", RegexOptions.Singleline)
            .Where(m => m.Groups[2].Value.Contains("<img", StringComparison.Ordinal)).ToList();
        Assert.That(buttons, Has.Count.EqualTo(19), "11 in the menu's toolbar, 8 in the recorder");
        foreach (Match b in buttons)
        {
            var id = Regex.Match(b.Groups[1].Value, "id=\"([^\"]+)\"").Groups[1].Value;
            var words = Regex.Match(b.Groups[2].Value, "<span [^>]*class=\"(?:bm-tlbl|bp-lbl)\"[^>]*>([^<]*)</span>");
            Assert.That(words.Success && words.Groups[1].Value.Trim().Length > 0, Is.True, id + ": words under the icon, not only a title");
        }
    }

    [Test]
    public void The_field_s_and_the_obstacle_s_buttons_say_which_is_which()
    {
        var html = Html();
        Assert.That(Words(html, "bm-drivearound"), Does.Contain("field"));
        Assert.That(Words(html, "bm-driveinner"), Does.Contain("obstacle"));
        Assert.That(Words(html, "bm-drawinner"), Does.Contain("obstacle"));
    }

    [Test]
    public void The_recorder_s_title_comes_from_what_the_host_records()
    {
        var html = Html();
        Assert.That(html, Does.Not.Contain("Stop Record Pause Boundary"), "one title for both");
        Assert.That(html, Does.Contain("<span id=\"bp-title\" class=\"ln-hdr-title\">"));
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "hud-tools.js"));
        Assert.That(js, Does.Contain("b.recordingObstacle"), "the host's flag");
        Assert.That(js, Does.Contain("tr('Record Obstacle')").And.Contain("tr('Record Field Boundary')"));
        var transport = File.ReadAllText(Path.Combine(WwwRoot(), "transport.js"));
        Assert.That(transport, Does.Contain("recordingObstacle"), "decoded from the Boundary frame");
    }

    [Test]
    public void Geoportal_button_uses_the_existing_map_tap_and_boundary_pipeline()
    {
        var html = Html();
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "field-builder.js"));
        var host = File.ReadAllText(Path.Combine(WwwRoot(), "..", "RemoteServerHost.cs"));

        Assert.That(html, Does.Contain("id=\"bm-geoportal\""));
        Assert.That(js, Does.Contain("startMapTap(").And.Contain("Tap the parcel to download its boundary"));
        Assert.That(js, Does.Contain("fetch('/api/geoportal/identify'"));
        Assert.That(js, Does.Contain("transport.send('boundary.fromMapPoints|' + arg)"));
        Assert.That(host, Does.Contain("/api/geoportal/identify"));
        Assert.That(host, Does.Contain("request=GetParcelByXY"));
        Assert.That(host, Does.Contain("string latLon = tap.Latitude.ToString").And.Contain("string lonLat = tap.Longitude.ToString"), "both EPSG:4326 input axis orders are available");
        Assert.That(host, Does.Contain("foreach (var coordinates in new[] { lonLat, latLon })"), "try both EPSG:4326 axis orders");
        Assert.That(host, Does.Contain("unrecognized response: "), "retry the alternate axis order after malformed service replies");
        Assert.That(host, Does.Contain("invalid parcel geometry"), "retry when the first response has unusable geometry");
        Assert.That(host, Does.Contain("coordinates +").And.Contain("&srid=4326"), "the input xy declares EPSG:4326; srid selects the output geometry CRS");
        Assert.That(host, Does.Contain("wktIsLonLat"), "returned WKT must handle either EPSG:4326 axis order");
        Assert.That(host, Does.Contain("result=geom_wkt"));
    }

    [Test]
    public void Geoportal_map_underlay_uses_the_official_GUGiK_orthophoto_tiles()
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "map-layers.js"));
        var host = File.ReadAllText(Path.Combine(WwwRoot(), "..", "RemoteServerHost.cs"));

        Assert.That(js, Does.Contain("fetch('/geotile/' + z + '/' + x + '/' + y)"));
        Assert.That(js, Does.Not.Contain("fetch('/sattile/"));
        Assert.That(host, Does.Contain("/geotile/"));
        Assert.That(host, Does.Contain("ORTO/WMTS/StandardResolution"));
        Assert.That(host, Does.Contain("TILEMATRIXSET=EPSG:3857"));
    }


    [Test]
    public void Geoportal_tap_hides_the_saved_Bing_aerial_until_another_map_tool_is_selected()
    {
        var core = File.ReadAllText(Path.Combine(WwwRoot(), "js", "core.js"));
        var input = File.ReadAllText(Path.Combine(WwwRoot(), "js", "map-input.js"));
        var draw = File.ReadAllText(Path.Combine(WwwRoot(), "js", "map-draw.js"));
        var picker = File.ReadAllText(Path.Combine(WwwRoot(), "js", "field-builder.js"));

        Assert.That(core, Does.Contain("let geoportalMapMode = false"));
        Assert.That(picker, Does.Contain("geoportal: true"));
        Assert.That(input, Does.Contain("geoportalMapMode = cfg.geoportal === true"));
        Assert.That(input, Does.Contain("if (!options.keepSatellite) geoportalMapMode = false"));
        Assert.That(draw, Does.Contain("if (geoportalMapMode) return"));
    }

    [Test]
    public void Geoportal_uses_a_fallback_map_reference_without_GPS_and_reports_a_missing_parcel()
    {
        var host = File.ReadAllText(Path.Combine(WwwRoot(), "..", "RemoteServerHost.cs"));
        var scene = File.ReadAllText(Path.Combine(WwwRoot(), "..", "SceneProjector.cs"));

        Assert.That(host, Does.Contain("state.Field.LocalPlane"));
        Assert.That(host, Does.Contain("geoportalOriginLat = 52.7568"));
        Assert.That(host, Does.Contain("geoportalOriginLon = 22.1236"));
        Assert.That(host, Does.Contain("fieldOriginValid ? state.Field.OriginLatitude : geoportalOriginLat"));
        Assert.That(host, Does.Contain("fieldOriginValid ? state.Field.OriginLongitude : geoportalOriginLon"));
        Assert.That(scene, Does.Contain("? f.OriginLatitude : 52.7568"));
        Assert.That(scene, Does.Contain("? f.OriginLongitude : 22.1236"));
        Assert.That(host, Does.Contain("ULDK lookup failed for both EPSG:4326 axis orders: "));
        Assert.That(host, Does.Contain("unrecognized response: "));
        Assert.That(host, Does.Contain("ULDK request timed out"));
    }

    private static string Words(string html, string id)
    {
        var b = Regex.Match(html, "<button id=\"" + id + "\"[^>]*>(.*?)</button>", RegexOptions.Singleline);
        Assert.That(b.Success, Is.True, id);
        return Regex.Match(b.Groups[1].Value, "class=\"bm-tlbl\">([^<]*)<").Groups[1].Value;
    }

    private static string Between(string s, string from, string to)
    {
        int a = s.IndexOf(from, StringComparison.Ordinal);
        Assert.That(a, Is.GreaterThanOrEqualTo(0), from);
        int b = s.IndexOf(to, a, StringComparison.Ordinal);
        Assert.That(b, Is.GreaterThan(a), to);
        return s[a..b];
    }

    private static string Html() => File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));

    private static string WwwRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln"))) dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Could not locate repo root (AgOpenWeb.sln) from test base dir.");
        return Path.Combine(dir!.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
    }
}
