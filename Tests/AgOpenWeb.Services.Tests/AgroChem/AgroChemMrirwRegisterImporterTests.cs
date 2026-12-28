using System.Globalization;
using System.IO.Compression;
using System.Text;
using AgOpenWeb.Services.AgroChem;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.AgroChem;

[TestFixture]
public sealed class AgroChemMrirwRegisterImporterTests
{
    [Test]
    public void ImportXlsx_ExtractsDistinctNamesFromOfficialRegister()
    {
        using var workbook = CreateWorkbook(
            ["Numer zezwolenia", "Nazwa środka ochrony roślin"],
            ["R-1", "Preparat A"],
            ["R-2", "Preparat B"],
            ["R-3", "Preparat A"]);

        var names = AgroChemMrirwRegisterImporter.ImportXlsx(workbook);

        Assert.That(names, Is.EqualTo(new[] { "Preparat A", "Preparat B" }));
    }

    [Test]
    public void RegisterProductNames_ArePersistedForProductAutocomplete()
    {
        var root = Path.Combine(Path.GetTempPath(), "AgroChemRegisterTests", Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "mrirw-use-search.json");
        try
        {
            var store = new AgroChemMrirwUseStore(path);
            store.ReplaceRegisterProductNames(["Preparat A", "Preparat B", "Preparat A"]);
            var reloaded = new AgroChemMrirwUseStore(path);
            Assert.That(reloaded.GetProductNames(), Is.EqualTo(new[] { "Preparat A", "Preparat B" }));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static MemoryStream CreateWorkbook(params string[][] rows)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(archive, "[Content_Types].xml",
                "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/></Types>");
            Write(archive, "_rels/.rels",
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
            Write(archive, "xl/workbook.xml",
                "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"Rejestr\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
            Write(archive, "xl/_rels/workbook.xml.rels",
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>");
            var xml = new StringBuilder("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");
            for (var rowIndex = 0; rowIndex < rows.Length; rowIndex++)
            {
                xml.Append("<row r=\"").Append((rowIndex + 1).ToString(CultureInfo.InvariantCulture)).Append("\">");
                for (var column = 0; column < rows[rowIndex].Length; column++)
                {
                    xml.Append("<c r=\"").Append(ColumnName(column + 1)).Append((rowIndex + 1).ToString(CultureInfo.InvariantCulture))
                        .Append("\" t=\"inlineStr\"><is><t>")
                        .Append(System.Security.SecurityElement.Escape(rows[rowIndex][column]))
                        .Append("</t></is></c>");
                }
                xml.Append("</row>");
            }
            xml.Append("</sheetData></worksheet>");
            Write(archive, "xl/worksheets/sheet1.xml", xml.ToString());
        }
        stream.Position = 0;
        return stream;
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
