using System;
using System.IO;
using AgOpenWeb.Models.AgroChem;
using AgOpenWeb.Services.AgroChem;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.AgroChem;

[TestFixture]
public sealed class AgroChemTreatmentStoreTests
{
    [Test]
    public void Add_PersistsGeoportalParcelIdsAndHistoryCanBeReadAfterRestart()
    {
        var directory = Path.Combine(Path.GetTempPath(), "AgroChemTreatmentStoreTests", Guid.NewGuid().ToString("N"));
        var file = Path.Combine(directory, "treatments.json");
        try
        {
            var appliedAt = new DateTimeOffset(2026, 12, 20, 10, 30, 0, TimeSpan.FromHours(1));
            var store = new AgroChemTreatmentStore(file);
            store.Add(CreateRecord(appliedAt, ["281407_2.0003.123/4", "281407_2.0003.123/5"]));

            var reopened = new AgroChemTreatmentStore(file);
            var records = reopened.GetAll();

            Assert.That(records, Has.Count.EqualTo(1));
            Assert.That(records[0].GeoportalParcelIds,
                Is.EqualTo(new[] { "281407_2.0003.123/4", "281407_2.0003.123/5" }));
            Assert.That(reopened.GetPreviousApplicationDates(
                ["281407_2.0003.123/5"], "preparat a", "kukurydza"),
                Is.EqualTo(new[] { DateOnly.FromDateTime(appliedAt.LocalDateTime) }));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void GetPreviousApplicationDates_RequiresMatchingParcelProductAndCrop()
    {
        var directory = Path.Combine(Path.GetTempPath(), "AgroChemTreatmentStoreTests", Guid.NewGuid().ToString("N"));
        var file = Path.Combine(directory, "treatments.json");
        try
        {
            var store = new AgroChemTreatmentStore(file);
            store.Add(CreateRecord(new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero),
                ["parcel-a", "parcel-b"]));

            Assert.That(store.GetPreviousApplicationDates(["parcel-b"], "Preparat A", "Kukurydza"), Has.Count.EqualTo(1));
            Assert.That(store.GetPreviousApplicationDates(["parcel-c"], "Preparat A", "Kukurydza"), Is.Empty);
            Assert.That(store.GetPreviousApplicationDates(["parcel-b"], "Preparat B", "Kukurydza"), Is.Empty);
            Assert.That(store.GetPreviousApplicationDates(["parcel-b"], "Preparat A", "Pszenica ozima"), Is.Empty);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static AgroChemTreatmentRecord CreateRecord(
        DateTimeOffset appliedAt,
        System.Collections.Generic.IReadOnlyList<string> parcelIds) =>
        new(
            appliedAt, "Pole testowe", parcelIds, "Kukurydza", "Preparat A", "chwasty",
            15, 2.5m, 1m, "l/ha", 300m, 2.5m, 750m, 24m, "GPS");
}
