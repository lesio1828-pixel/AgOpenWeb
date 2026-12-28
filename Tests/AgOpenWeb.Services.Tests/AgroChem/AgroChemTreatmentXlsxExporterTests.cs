using System.IO;
using AgOpenWeb.Models.AgroChem;
using AgOpenWeb.Services.AgroChem;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.AgroChem;

[TestFixture]
public sealed class AgroChemTreatmentXlsxExporterTests
{
    [Test]
    public void Export_CreatesReadableWorkbookWithTreatmentAndCoverageData()
    {
        var record = new AgroChemTreatmentRecord(
            new DateTimeOffset(2026, 12, 28, 10, 30, 0, TimeSpan.FromHours(1)),
            "Pole północne", ["281407_2.0003.123/4"], "Kukurydza", "Preparat A", "chwasty",
            15, 2.5m, 1m, "l/ha", 300m, 2.5m, 750m, 24m, "GPS",
            "PARTIALLY_VERIFIED", true, [], 25000m, 2.5m,
            new DateTimeOffset(2026, 12, 28, 10, 0, 0, TimeSpan.FromHours(1)),
            new DateTimeOffset(2026, 12, 28, 10, 30, 0, TimeSpan.FromHours(1)), "AgOpenWeb worked-area delta",
            [new AgroChemGpsTrackPoint(100, 200, true), new AgroChemGpsTrackPoint(110, 200)]);

        var bytes = AgroChemTreatmentXlsxExporter.Export([record]);
        using var stream = new MemoryStream(bytes);
        var preview = AgroChemXlsxInspector.Inspect(stream, maxRows: 8, maxColumns: 20);

        Assert.That(preview.Errors, Is.Empty);
        Assert.That(preview.Sheets, Has.Count.EqualTo(3));
        Assert.That(preview.Sheets[0].Name, Is.EqualTo("Zabiegi"));
        Assert.That(preview.Sheets[0].Rows[1], Does.Contain("Preparat A"));
        Assert.That(preview.Sheets[0].Rows[1], Does.Contain("TAK"));
        Assert.That(preview.Sheets[1].Name, Is.EqualTo("Dawki i pokrycie"));
        Assert.That(preview.Sheets[1].Rows[1], Does.Contain("2.5"));
        Assert.That(preview.Sheets[1].Rows[1], Does.Contain("25000"));
        Assert.That(preview.Sheets[2].Name, Is.EqualTo("Ślad GPS"));
        Assert.That(preview.Sheets[2].Rows[1], Does.Contain("100"));
    }
}
