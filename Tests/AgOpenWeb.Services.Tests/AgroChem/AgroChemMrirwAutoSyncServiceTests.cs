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
        const string html = "<a href=\"https://www.gov.pl/attachment/123/Rejestr_zastosowanie.xlsx\">Pobierz Rejestr_zastosowanie.xlsx</a>";
        var uri = AgroChemMrirwAutoSyncService.FindWorkbookUrl(html, page);
        Assert.That(uri.Host, Is.EqualTo("www.gov.pl"));
        Assert.That(uri.AbsolutePath, Does.EndWith(".xlsx"));
    }

    [Test]
    public void FindWorkbookUrl_RejectsAttachmentOutsideGovPl()
    {
        const string page = "https://www.gov.pl/web/rolnictwo/wyszukiwarka-srodkow-ochrony-roslin.";
        const string html = "<a href=\"https://example.com/Rejestr_zastosowanie.xlsx\">Rejestr_zastosowanie.xlsx</a>";
        Assert.Throws<InvalidDataException>(() => AgroChemMrirwAutoSyncService.FindWorkbookUrl(html, page));
    }
}
