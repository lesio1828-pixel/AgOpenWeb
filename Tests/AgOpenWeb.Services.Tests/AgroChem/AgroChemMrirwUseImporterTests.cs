using System.IO.Compression;
using System.Text;
using AgOpenWeb.Services.AgroChem;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.AgroChem;

[TestFixture]
public sealed class AgroChemMrirwUseImporterTests
{
    private static readonly string[] Headers =
    [
        "nazwa", "NrZezw", "TerminZezw", "TerminDoSprzedazy", "TerminDoStosowania",
        "Rodzaj", "Substancja_czynna", "uprawa", "agrofag", "dawka", "termin",
        "nazwa_grupy", "maloobszarowe", "metody_stosowania", "laczne_stosowanie",
        "zastosowanie/uzytkownik", "srodek_mikrobiologiczny", "stosowanie_agrolotnicze"
    ];

    [Test]
    public void ImportXlsx_ImportsUseReferencesWithoutCreatingLabelRules()
    {
        using var workbook = CreateWorkbook(Headers, [
            "Preparat A", "R-123", "31.12.2027", "30.06.2027", "31.12.2027",
            "Herbicyd", "substancja X", "Kukurydza", "chwasty", "1 l/ha", "BBCH 12-18",
            "grupa", "nie", "oprysk", "brak", "użytkownik profesjonalny", "nie", "nie"
        ]);
        var result = AgroChemMrirwUseImporter.ImportXlsx(workbook, new DateOnly(2026, 12, 28));
        Assert.That(result.Errors, Is.Empty);
        Assert.That(result.Records, Has.Count.EqualTo(1));
        Assert.That(result.Records[0].ProductName, Is.EqualTo("Preparat A"));
        Assert.That(result.Records[0].Crop, Is.EqualTo("Kukurydza"));
        Assert.That(result.Records[0].UseEndDate, Is.EqualTo(new DateOnly(2027, 12, 31)));
        Assert.That(result.Records[0].SourceUrl, Is.EqualTo(AgroChemMrirwUseImporter.SourceUrl));
    }

    [Test]
    public void ImportCsv_ImportsSemicolonSeparatedOfficialUseExport()
    {
        var csv = string.Join(";", Headers) + "\\r\\n" +
            "Preparat A;R-123;31.12.2027;30.06.2027;31.12.2027;Herbicyd;substancja X;Kukurydza;chwasty;1 l/ha;BBCH 12-18;grupa;nie;oprysk;brak;użytkownik profesjonalny;nie;nie";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var result = AgroChemMrirwUseImporter.ImportCsv(stream, new DateOnly(2026, 12, 28));
        Assert.That(result.Errors, Is.Empty);
        Assert.That(result.Records, Has.Count.EqualTo(1));
        Assert.That(result.Records[0].ProductName, Is.EqualTo("Preparat A"));
        Assert.That(result.Records[0].UseEndDate, Is.EqualTo(new DateOnly(2027, 12, 31)));
    }

    [Test]
    public void ImportXlsx_RejectsWorkbookWithoutAllRequiredHeaders()
    {
        using var workbook = CreateWorkbook(["nazwa", "uprawa"], ["Preparat A", "Kukurydza"]);
        var result = AgroChemMrirwUseImporter.ImportXlsx(workbook, new DateOnly(2026, 12, 28));
        Assert.That(result.Records, Is.Empty);
        Assert.That(result.Errors, Is.Not.Empty);
    }

    [Test]
    public void Store_PersistsAndSearchesReferenceRecords()
    {
        var directory = Path.Combine(Path.GetTempPath(), "AgroChemMrirwTests", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "uses.json");
        try
        {
            var record = new AgroChemMrirwUseRecord("Preparat A", "R-123", null, null, null,
                "Herbicyd", "substancja X", "Kukurydza", "chwasty", "1 l/ha", "BBCH 12-18",
                "", "", "", "", "", "", "", new DateOnly(2026, 12, 28), AgroChemMrirwUseImporter.SourceUrl);
            new AgroChemMrirwUseStore(path).Replace([record]);
            var loaded = new AgroChemMrirwUseStore(path);
            Assert.That(loaded.Count, Is.EqualTo(1));
            Assert.That(loaded.Search("preparat kukurydza chwasty"), Has.Count.EqualTo(1));
            Assert.That(loaded.Search("rzepak"), Is.Empty);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static MemoryStream CreateWorkbook(IReadOnlyList<string> headers, IReadOnlyList<string> values)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(archive, "xl/workbook.xml",
                "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"Dane\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
            Write(archive, "xl/_rels/workbook.xml.rels",
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>");
            var rows = new StringBuilder("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");
            rows.Append(Row(1, headers));
            rows.Append(Row(2, values));
            rows.Append("</sheetData></worksheet>");
            Write(archive, "xl/worksheets/sheet1.xml", rows.ToString());
        }
        stream.Position = 0;
        return stream;
    }

    private static string Row(int number, IReadOnlyList<string> values)
    {
        var xml = new StringBuilder($"<row r=\"{number}\">");
        for (var i = 0; i < values.Count; i++)
        {
            var column = ColumnName(i + 1);
            xml.Append($"<c r=\"{column}{number}\" t=\"inlineStr\"><is><t>")
                .Append(System.Security.SecurityElement.Escape(values[i]))
                .Append("</t></is></c>");
        }
        return xml.Append("</row>").ToString();
    }

    private static string ColumnName(int value)
    {
        var name = "";
        while (value > 0) { value--; name = (char)('A' + value % 26) + name; value /= 26; }
        return name;
    }

    private static void Write(ZipArchive archive, string name, string content)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open(), new UTF8Encoding(false));
        writer.Write(content);
    }
}
