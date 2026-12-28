using AgOpenWeb.Models.AgroChem;
using AgOpenWeb.Services.AgroChem;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.AgroChem;

[TestFixture]
public sealed class AgroChemCalculationServiceTests
{
    [Test]
    public void Calculate_ReturnsTotalProductAndWater()
    {
        var draft = new AgroChemTreatmentDraft("Kukurydza", "Preparat X", "Chwasty",  Bbch: 15,
            AreaHa: 5m, DosePerHa: 1.2m, DoseUnit: "l/ha", WaterPerHa: 250m);

        var result = AgroChemCalculationService.Calculate(draft);

        Assert.That(result.TotalProduct, Is.EqualTo(6m));
        Assert.That(result.TotalWaterLitres, Is.EqualTo(1250m));
        Assert.That(result.DoseUnit, Is.EqualTo("l/ha"));
        Assert.That(result.EffectiveSprayWidthMetres, Is.EqualTo(24m));
    }

    [TestCase(0)]
    [TestCase(-1)]
    public void Calculate_RejectsNonPositiveArea(decimal area)
    {
        var draft = new AgroChemTreatmentDraft("Żyto", "Preparat X", "Chwasty", null, area, 1m, "l/ha", 200m);
        Assert.Throws<ArgumentOutOfRangeException>(() => AgroChemCalculationService.Calculate(draft));
    }

    [Test]
    public void Calculate_RejectsUnknownDoseUnit()
    {
        var draft = new AgroChemTreatmentDraft("Rzepak", "Preparat X", "Chwasty", null, 1m, 1m, "mg/ha", 200m);
        Assert.Throws<ArgumentException>(() => AgroChemCalculationService.Calculate(draft));
    }

    [Test]
    public void Calculate_RejectsMissingLabelTarget()
    {
        var draft = new AgroChemTreatmentDraft("Pszenica ozima", "Preparat X", "", null, 1m, 1m, "l/ha", 200m);
        Assert.Throws<ArgumentException>(() => AgroChemCalculationService.Calculate(draft));
    }
}
