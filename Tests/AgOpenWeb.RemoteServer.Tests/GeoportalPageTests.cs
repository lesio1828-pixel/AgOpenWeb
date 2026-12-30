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
    public void Geoportal_identify_and_aggregate_endpoints_are_present()
    {
        var host = File.ReadAllText(Path.Combine(
            RepoRoot(), "Shared", "AgOpenWeb.RemoteServer", "RemoteServerHost.cs"));

        Assert.That(host, Does.Contain("/api/geoportal/identify"));
        Assert.That(host, Does.Contain("/api/geoportal/aggregate"));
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
