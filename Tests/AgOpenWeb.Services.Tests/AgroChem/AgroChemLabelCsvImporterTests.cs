using System.Text;
using System.IO;
using AgOpenWeb.Services.AgroChem;
using AgOpenWeb.Models.AgroChem;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.AgroChem;

[TestFixture]
public sealed class AgroChemLabelCsvImporterTests
{
    private const string Header = "AuthorizationNumber;ProductName;Crop;Target;DoseUnit;MinimumDose;MaximumDose;AuthorizationValidFrom;AuthorizationValidTo;MinimumBbch;MaximumBbch;MaximumApplications;MinimumIntervalDays;PreHarvestIntervalDays;SourceTitle;SourceUrl;SourceRetrievedOn;LabelVersion";
    private const string Row = "R-123;Preparat X;Kukurydza;Chwasty;l/ha;0,5;1,0;2026-01-01;2027-12-31;10;19;2;7;30;Etykieta MRiRW;https://www.gov.pl/etykiety;2026-12-01;1.0";

    [Test]
    public void Import_AcceptsCompleteNormalizedCsv()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Header + "\n" + Row));
        var result = AgroChemLabelCsvImporter.Import(stream);
        Assert.That(result.Errors, Is.Empty);
        Assert.That(result.Records, Has.Count.EqualTo(1));
        Assert.That(result.Records[0].MaximumDose, Is.EqualTo(1.0m));
    }

    [Test]
    public void Import_RejectsMissingRequiredColumns()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("ProductName;Crop\nX;Kukurydza"));
        var result = AgroChemLabelCsvImporter.Import(stream);
        Assert.That(result.Records, Is.Empty);
        Assert.That(result.Errors, Is.Not.Empty);
    }

    [Test]
    public void Validation_RequiresExactCropAndDoseRange()
    {
        var use = new AgroChemLabelUse("R-123","Preparat X","Kukurydza","Chwasty","l/ha",0.5m,1m,
            new DateOnly(2026,1,1),new DateOnly(2027,12,31),10,19,2,7,30,"Etykieta","https://www.gov.pl",new DateOnly(2026,12,1),"1.0");
        var request = new AgroChemLabelValidationRequest("Preparat X","Pszenica ozima","Chwasty","l/ha",1m,
            new DateOnly(2026,12,28),15,[]);
        var result = AgroChemLabelValidationService.Validate(request,use);
        Assert.That(result.Status, Is.EqualTo("NOT_VERIFIED"));
        Assert.That(result.Issues.Any(x => x.Code == "CROP_MISMATCH"), Is.True);
    }
    [Test]
    public void Validation_RequiresCompleteHistoryAndHarvestDate()
    {
        var use = new AgroChemLabelUse("R-123","Preparat X","Kukurydza","Chwasty","l/ha",0.5m,1m,
            new DateOnly(2026,1,1),new DateOnly(2027,12,31),10,19,2,7,30,"Etykieta","https://www.gov.pl",new DateOnly(2026,12,1),"1.0");
        var request = new AgroChemLabelValidationRequest("Preparat X","Kukurydza","Chwasty","l/ha",1m,
            new DateOnly(2026,12,28),15,[]);
        var result = AgroChemLabelValidationService.Validate(request,use);
        Assert.That(result.Status, Is.EqualTo("NOT_VERIFIED"));
        Assert.That(result.Issues.Any(x => x.Code == "HISTORY_INCOMPLETE"), Is.True);
        Assert.That(result.Issues.Any(x => x.Code == "HARVEST_DATE_MISSING"), Is.True);
    }

    [Test]
    public void Validation_WithoutHarvestDateReturnsPartialStatusAndEarliestSafeDate()
    {
        var use = new AgroChemLabelUse("R-123","Preparat X","Kukurydza","Chwasty","l/ha",0.5m,1m,
            new DateOnly(2026,1,1),new DateOnly(2027,12,31),10,19,2,7,30,"Etykieta","https://www.gov.pl",new DateOnly(2026,12,1),"1.0");
        var request = new AgroChemLabelValidationRequest("Preparat X","Kukurydza","Chwasty","l/ha",1m,
            new DateOnly(2026,12,1),15,[],true);
        var result = AgroChemLabelValidationService.Validate(request,use);
        Assert.That(result.Status, Is.EqualTo("PARTIALLY_VERIFIED"));
        var harvestIssue = result.Issues.Single(x => x.Code == "HARVEST_DATE_MISSING");
        Assert.That(harvestIssue.IsBlocking, Is.False);
        Assert.That(harvestIssue.Message, Does.Contain("2026-12-31"));
    }

    [Test]
    public void Validation_RejectsHarvestBeforePreHarvestIntervalEnds()
    {
        var use = new AgroChemLabelUse("R-123","Preparat X","Kukurydza","Chwasty","l/ha",0.5m,1m,
            new DateOnly(2026,1,1),new DateOnly(2027,12,31),10,19,2,7,30,"Etykieta","https://www.gov.pl",new DateOnly(2026,12,1),"1.0");
        var request = new AgroChemLabelValidationRequest("Preparat X","Kukurydza","Chwasty","l/ha",1m,
            new DateOnly(2026,12,1),15,[],true,new DateOnly(2026,12,20));
        var result = AgroChemLabelValidationService.Validate(request,use);
        Assert.That(result.Issues.Any(x => x.Code == "PRE_HARVEST_INTERVAL"), Is.True);
    }

    [Test]
    public void Catalogue_PersistsRulesAcrossInstances()
    {
        var directory = Path.Combine(Path.GetTempPath(), "AgroChemTests", Guid.NewGuid().ToString("N"));
        var file = Path.Combine(directory, "labels.json");
        try
        {
            var rule = new AgroChemLabelUse("R-123","Preparat X","Kukurydza","Chwasty","l/ha",0.5m,1m,
                new DateOnly(2026,1,1),new DateOnly(2027,12,31),10,19,2,7,30,"Etykieta","https://www.gov.pl",new DateOnly(2026,12,1),"1.0");
            new AgroChemLabelCatalog(file).Replace([rule]);
            var loaded = new AgroChemLabelCatalog(file);
            Assert.That(loaded.Count, Is.EqualTo(1));
            Assert.That(loaded.GetAll()[0].ProductName, Is.EqualTo("Preparat X"));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void TreatmentStore_PersistsRecordsAcrossInstances()
    {
        var directory = Path.Combine(Path.GetTempPath(), "AgroChemTreatmentTests", Guid.NewGuid().ToString("N"));
        var file = Path.Combine(directory, "treatments.json");
        try
        {
            var record = new AgroChemTreatmentRecord(DateTimeOffset.UtcNow, "Pole północne", ["280412_5.0001.12"],
                "Kukurydza", "Preparat X", "Chwasty", 15, 2m, 1m, "l/ha", 300m, 2m, 600m, 24m,
                "MANUAL_ENTRY", "NOT_VERIFIED");
            new AgroChemTreatmentStore(file).Add(record);
            var loaded = new AgroChemTreatmentStore(file);
            Assert.That(loaded.GetAll(), Has.Count.EqualTo(1));
            Assert.That(loaded.GetAll()[0].FieldName, Is.EqualTo("Pole północne"));
            Assert.That(loaded.GetAll()[0].GeoportalParcelIds, Does.Contain("280412_5.0001.12"));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void TreatmentStore_FindsPreviousApplicationsByParcelProductAndCrop()
    {
        var directory = Path.Combine(Path.GetTempPath(), "AgroChemTreatmentTests", Guid.NewGuid().ToString("N"));
        var file = Path.Combine(directory, "treatments.json");
        try
        {
            var record = new AgroChemTreatmentRecord(new DateTimeOffset(2026, 5, 10, 8, 0, 0, TimeSpan.Zero),
                "Pole północne", ["280412_5.0001.12"], "Kukurydza", "Preparat X", "Chwasty", 15,
                2m, 1m, "l/ha", 300m, 2m, 600m, 24m, "MANUAL_ENTRY");
            var store = new AgroChemTreatmentStore(file);
            store.Add(record);
            var dates = store.GetPreviousApplicationDates(["280412_5.0001.12"], "Preparat X", "Kukurydza");
            Assert.That(dates, Is.EqualTo(new[] { new DateOnly(2026, 5, 10) }));
            Assert.That(store.GetPreviousApplicationDates(["999999_1.0001.1"], "Preparat X", "Kukurydza"), Is.Empty);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

}

    [Test]
    public void Validation_IgnoresApplicationsAfterTreatmentDate()
    {
        var use = new AgroChemLabelUse("R-123","Preparat X","Kukurydza","Chwasty","l/ha",0.5m,1m,
            new DateOnly(2026,1,1),new DateOnly(2027,12,31),10,19,2,7,30,"Etykieta","https://www.gov.pl",new DateOnly(2026,12,1),"1.0");
        var request = new AgroChemLabelValidationRequest("Preparat X","Kukurydza","Chwasty","l/ha",1m,
            new DateOnly(2026,12,1),15,[new DateOnly(2026,12,20)],true);
        var result = AgroChemLabelValidationService.Validate(request,use);
        Assert.That(result.Issues.Any(x => x.Code == "APPLICATION_LIMIT"), Is.False);
        Assert.That(result.Issues.Any(x => x.Code == "INTERVAL"), Is.False);
    }

    [Test]
    public void Validation_CountsSameDayPreviousApplicationForIntervalAndLimit()
    {
        var use = new AgroChemLabelUse("R-123","Preparat X","Kukurydza","Chwasty","l/ha",0.5m,1m,
            new DateOnly(2026,1,1),new DateOnly(2027,12,31),10,19,2,7,30,"Etykieta","https://www.gov.pl",new DateOnly(2026,12,1),"1.0");
        var request = new AgroChemLabelValidationRequest("Preparat X","Kukurydza","Chwasty","l/ha",1m,
            new DateOnly(2026,12,1),15,[new DateOnly(2026,12,1)],true);
        var result = AgroChemLabelValidationService.Validate(request,use);
        Assert.That(result.Issues.Any(x => x.Code == "INTERVAL"), Is.True);
    }
