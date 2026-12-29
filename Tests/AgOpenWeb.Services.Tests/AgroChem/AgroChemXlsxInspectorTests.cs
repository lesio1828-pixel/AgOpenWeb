using System.IO.Compression;
using System.Text;
using AgOpenWeb.Services.AgroChem;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.AgroChem;

[TestFixture]
public sealed class AgroChemXlsxInspectorTests
{
    [Test]
    public void Inspect_ResolvesNormalWorkbookRelativeSheetPath()
    {
        using var workbook = CreateWorkbook("worksheets/sheet1.xml");
        var result = AgroChemXlsxInspector.Inspect(workbook);
        Assert.That(result.Errors, Is.Empty);
        Assert.That(result.Sheets, Has.Count.EqualTo(1));
        Assert.That(result.Sheets[0].Rows[0][0], Is.EqualTo("Nazwa"));
    }

    [Test]
    public void Inspect_RejectsRelationshipThatEscapesXlFolder()
    {
        using var workbook = CreateWorkbook("../worksheets/sheet1.xml");
        var result = AgroChemXlsxInspector.Inspect(workbook);
        Assert.That(result.Sheets, Is.Empty);
        Assert.That(result.Errors, Is.Not.Empty);
    }

    [Test]
    public void Inspect_RejectsDuplicateRelationshipIdentifiers()
    {
        using var workbook = CreateWorkbook(
            "worksheets/sheet1.xml",
            duplicateRelationship: true);
        var result = AgroChemXlsxInspector.Inspect(workbook);
        Assert.That(result.Sheets, Is.Empty);
        Assert.That(result.Errors.Any(x => x.Contains("Powtórzony", StringComparison.Ordinal)), Is.True);
    }

    private static MemoryStream CreateWorkbook(string target, bool duplicateRelationship = false)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(archive, "xl/workbook.xml",
                "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"Dane\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
            var second = duplicateRelationship
                ? "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/>"
                : "";
            Write(archive, "xl/_rels/workbook.xml.rels",
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"" +
                System.Security.SecurityElement.Escape(target) + "\"/>" + second + "</Relationships>");
            Write(archive, "xl/worksheets/sheet1.xml",
                "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData><row r=\"1\"><c r=\"A1\" t=\"inlineStr\"><is><t>Nazwa</t></is></c></row></sheetData></worksheet>");
        }
        stream.Position = 0;
        return stream;
    }

    private static void Write(ZipArchive archive, string name, string content)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open(), new UTF8Encoding(false));
        writer.Write(content);
    }
}
