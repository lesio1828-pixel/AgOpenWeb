using System.IO.Compression;
using System.Globalization;
using System.Text;
using AgOpenWeb.Services.AgroChem;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.AgroChem;

[TestFixture]
public sealed class AgroChemLabelArchiveServiceTests
{
    [Test]
    public void Import_IndexesPdfTextAndProvidesSafePdfPath()
    {
        var root = Path.Combine(Path.GetTempPath(), "AgroChemLabelTests", Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(root);
        try
        {
            using var zip = new MemoryStream();
            using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
            {
                var entry = archive.CreateEntry("nested/etykieta-kukurydza.pdf");
                using var output = entry.Open();
                var pdf = CreateSimplePdf("Kukurydza");
                output.Write(pdf, 0, pdf.Length);
            }
            zip.Position = 0;

            var service = new AgroChemLabelArchiveService(Path.Combine(root, "LabelsText"));
            var imported = service.Import(zip);

            Assert.That(imported.PdfCount, Is.EqualTo(1));
            Assert.That(imported.TextCount, Is.EqualTo(1));
            Assert.That(service.Search("kukurydza"), Has.Count.EqualTo(1));
            var hit = service.Search("KUKURYDZA").Single();
            Assert.That(hit.FileName, Is.EqualTo("etykieta-kukurydza.pdf"));
            Assert.That(service.TryGetPdfPath(hit.Id, out var pdfPath), Is.True);
            Assert.That(File.Exists(pdfPath), Is.True);

            var reloaded = new AgroChemLabelArchiveService(Path.Combine(root, "LabelsText"));
            Assert.That(reloaded.Search("kukurydza"), Has.Count.EqualTo(1));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public void Import_PreservesScannedPdfAndAllowsFilenameSearch()
    {
        var root = Path.Combine(Path.GetTempPath(), "AgroChemLabelTests", Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(root);
        try
        {
            using var zip = CreateZip("scanned-etykieta-rzepak.pdf", CreateSimplePdf(""));
            var service = new AgroChemLabelArchiveService(Path.Combine(root, "LabelsText"));

            var imported = service.Import(zip);

            Assert.That(imported.PdfCount, Is.EqualTo(1));
            Assert.That(imported.TextCount, Is.Zero);
            Assert.That(imported.EmptyCount, Is.EqualTo(1));
            Assert.That(service.SearchableCount, Is.Zero);
            var hit = service.Search("rzepak").Single();
            Assert.That(hit.FileName, Is.EqualTo("scanned-etykieta-rzepak.pdf"));
            Assert.That(hit.Snippet, Does.Contain("nie zawierał tekstu"));
            Assert.That(service.TryGetPdfPath(hit.Id, out var pdfPath), Is.True);
            Assert.That(File.Exists(pdfPath), Is.True);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public void Import_RejectsInvalidPdfArchiveWithoutReplacingExistingIndex()
    {
        var root = Path.Combine(Path.GetTempPath(), "AgroChemLabelTests", Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
        var labels = Path.Combine(root, "LabelsText");
        Directory.CreateDirectory(root);
        try
        {
            var service = new AgroChemLabelArchiveService(labels);
            using var validZip = CreateZip("good.pdf", CreateSimplePdf("Rzepak"));
            service.Import(validZip);
            using var invalidZip = CreateZip("bad.pdf", Encoding.ASCII.GetBytes("not a pdf"));
            Assert.Throws<InvalidDataException>(() => service.Import(invalidZip));
            Assert.That(service.Search("rzepak"), Has.Count.EqualTo(1));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static MemoryStream CreateZip(string name, byte[] bytes)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry(name);
            using var output = entry.Open();
            output.Write(bytes, 0, bytes.Length);
        }
        stream.Position = 0;
        return stream;
    }

    private static byte[] CreateSimplePdf(string text)
    {
        var streamText = "BT /F1 12 Tf 72 720 Td (" + text + ") Tj ET\n";
        var streamLength = Encoding.ASCII.GetByteCount(streamText);
        var objects = new[]
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            "<< /Length " + streamLength.ToString(CultureInfo.InvariantCulture) + " >>\nstream\n" + streamText + "endstream"
        };
        var builder = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(builder.ToString()));
            builder.Append((i + 1).ToString(CultureInfo.InvariantCulture)).Append(" 0 obj\n").Append(objects[i]).Append("\nendobj\n");
        }
        var xrefOffset = Encoding.ASCII.GetByteCount(builder.ToString());
        builder.Append("xref\n0 ").Append((objects.Length + 1).ToString(CultureInfo.InvariantCulture)).Append("\n");
        builder.Append("0000000000 65535 f \n");
        foreach (var offset in offsets)
            builder.Append(offset.ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        builder.Append("trailer\n<< /Size ").Append((objects.Length + 1).ToString(CultureInfo.InvariantCulture)).Append(" /Root 1 0 R >>\n");
        builder.Append("startxref\n").Append(xrefOffset.ToString(CultureInfo.InvariantCulture)).Append("\n%%EOF\n");
        return Encoding.ASCII.GetBytes(builder.ToString());
    }
}
