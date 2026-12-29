using System.Text;
using AgOpenWeb.Services.AgroChem;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.AgroChem;

[TestFixture]
public sealed class AgroChemDataSourcesTests
{
    [Test]
    public void CalculateSha256_MatchesKnownDigest()
    {
        var hash = AgroChemDataSources.CalculateSha256(Encoding.UTF8.GetBytes("abc"));
        Assert.That(hash, Is.EqualTo("BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD"));
        Assert.That(AgroChemDataSources.IsSha256(hash), Is.True);
    }

    [Test]
    public void HasCompleteImportMetadata_RequiresFilePublicationRetrievalAndChecksum()
    {
        Assert.That(AgroChemDataSources.HasCompleteImportMetadata(
            "rejestr_sor_20261214.xlsx", new DateOnly(2026, 12, 14), null,
            new DateTimeOffset(2026, 12, 29, 9, 0, 0, TimeSpan.FromHours(1)),
            new string('A', 64)), Is.True);

        Assert.That(AgroChemDataSources.HasCompleteImportMetadata(
            "Rejestr_zastosowanie.xlsx", null, null,
            new DateTimeOffset(2026, 12, 29, 9, 0, 0, TimeSpan.FromHours(1)),
            new string('A', 64)), Is.False);
        Assert.That(AgroChemDataSources.HasCompleteImportMetadata(
            "Rejestr_zastosowanie.xlsx", new DateOnly(2026, 12, 14), null,
            null, new string('A', 64)), Is.False);
        Assert.That(AgroChemDataSources.HasCompleteImportMetadata(
            "Rejestr_zastosowanie.xlsx", new DateOnly(2026, 12, 14), null,
            new DateTimeOffset(2026, 12, 29, 9, 0, 0, TimeSpan.FromHours(1)), "bad"), Is.False);
    }

    [Test]
    public void OfficialPolishSources_ListsRegisterUseSearchAndLabelPages()
    {
        Assert.That(AgroChemDataSources.OfficialPolishSources, Has.Count.EqualTo(3));
        Assert.That(AgroChemDataSources.OfficialPolishSources.Select(x => x.Url),
            Does.Contain("https://www.gov.pl/web/rolnictwo/rejestr-rodkow-ochrony-roslin"));
        Assert.That(AgroChemDataSources.OfficialPolishSources.Select(x => x.Url),
            Does.Contain("https://www.gov.pl/web/rolnictwo/wyszukiwarka-srodkow-ochrony-roslin."));
    }
}
