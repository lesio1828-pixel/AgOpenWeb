using AgOpenWeb.Models.AgroChem;
using AgOpenWeb.Services.AgroChem;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.AgroChem;

[TestFixture]
public sealed class AgroChemTankMixValidatorTests
{
    [Test]
    public void Validate_OneProductIsNotApplicable()
    {
        var result = AgroChemTankMixValidator.Validate(new([new("Preparat A")]));
        Assert.That(result.Status, Is.EqualTo("NOT_APPLICABLE"));
    }

    [Test]
    public void Validate_SeparateProductNamesDoNotConfirmCompatibility()
    {
        var result = AgroChemTankMixValidator.Validate(new([
            new("Preparat A", "R-1"), new("Preparat B", "R-2")
        ]));
        Assert.That(result.Status, Is.EqualTo("NOT_VERIFIED"));
        Assert.That(result.EvidenceSource, Is.Null);
    }

    [Test]
    public void Validate_RequiresOperatorReviewOfCombinationSpecificEvidence()
    {
        var result = AgroChemTankMixValidator.Validate(new([
            new("Preparat A"), new("Preparat B")
        ], "Dokument producenta, strona 4", false));
        Assert.That(result.Status, Is.EqualTo("NOT_VERIFIED"));
    }

    [Test]
    public void Validate_RecordsReviewedEvidenceButStillRequiresLabelChecks()
    {
        var result = AgroChemTankMixValidator.Validate(new([
            new("Preparat A"), new("Preparat B")
        ], "Dokument producenta, strona 4", true));
        Assert.That(result.Status, Is.EqualTo("EVIDENCE_RECORDED_REQUIRES_LABEL_CHECK"));
        Assert.That(result.EvidenceSource, Is.EqualTo("Dokument producenta, strona 4"));
        Assert.That(result.Message, Does.Contain("sprawdź etykiety"));
    }
}
