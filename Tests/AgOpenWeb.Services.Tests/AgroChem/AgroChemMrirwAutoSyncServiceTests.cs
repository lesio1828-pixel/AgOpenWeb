using AgOpenWeb.Services.AgroChem;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.AgroChem;

[TestFixture]
public sealed class AgroChemMrirwAutoSyncServiceTests
{
    [Test]
    public void FindWorkbookUrl_ResolvesOfficialGovPlAttachment()
    {
        const string page = "https://www.gov.pl/web/rolnictwo/wyszukiwarka-srodkow-ochrony-roslin.";
        const string html = "<a href=\"/attachment/b63d263a-f0c7-45f6-8dec-a0c87faf101a\">Plik źródłowy Rejestr​_zastosowanie.xlsx 1.74MB</a>";
        var uri = AgroChemMrirwAutoSyncService.FindWorkbookUrl(html, page);
        Assert.That(uri.Host, Is.EqualTo("www.gov.pl"));
        Assert.That(uri.AbsolutePath, Does.StartWith("/attachment/"));
    }

    [Test]
    public void FindAttachmentUrl_ResolvesRegisterWorkbookAndLabelZip()
    {
        const string page = "https://www.gov.pl/web/rolnictwo/rejestr-rodkow-ochrony-roslin";
        const string registerHtml = "<a href=\"/attachment/register\">rejestr\\u200b_sor_20261214.xlsx 0.42MB</a>";
        const string labelsHtml = "<a href=\"/attachment/labels\">etykiety\\u200b_listopad_2026.zip 35.70MB</a>";
        var register = AgroChemMrirwAutoSyncService.FindAttachmentUrl(registerHtml, page, ".xlsx", "rejestr_sor");
        var labels = AgroChemMrirwAutoSyncService.FindAttachmentUrl(labelsHtml, page, ".zip", "etykiety");
        Assert.That(register.Host, Is.EqualTo("www.gov.pl"));
        Assert.That(register.AbsolutePath, Is.EqualTo("/attachment/register"));
        Assert.That(labels.Host, Is.EqualTo("www.gov.pl"));
        Assert.That(labels.AbsolutePath, Is.EqualTo("/attachment/labels"));
    }

    [Test]
    public void FindWorkbookUrl_RejectsAttachmentOutsideGovPl()
    {
        const string page = "https://www.gov.pl/web/rolnictwo/wyszukiwarka-srodkow-ochrony-roslin.";
        const string html = "<a href=\"https://example.com/Rejestr_zastosowanie.xlsx\">Rejestr_zastosowanie.xlsx</a>";
        Assert.Throws<InvalidDataException>(() => AgroChemMrirwAutoSyncService.FindWorkbookUrl(html, page));
    }
}
