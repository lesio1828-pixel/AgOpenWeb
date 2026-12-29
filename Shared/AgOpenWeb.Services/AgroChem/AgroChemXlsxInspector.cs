using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace AgOpenWeb.Services.AgroChem;

/// <summary>Read-only, bounded preview of an XLSX workbook. It never imports label data.</summary>
public static class AgroChemXlsxInspector
{
    private static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PackageRel = "http://schemas.openxmlformats.org/package/2006/relationships";

    public static AgroChemXlsxInspection Inspect(Stream input, int maxRows = 8, int maxColumns = 20)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (maxRows is < 1 or > 100_000 || maxColumns is < 1 or > 64)
            throw new ArgumentOutOfRangeException(nameof(maxRows), "Limit podglądu XLSX jest poza dozwolonym zakresem.");
        var result = new AgroChemXlsxInspection();
        try
        {
            using var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
            // Reject ZIP bombs and oversized workbook parts before XML parsing.
            if (archive.Entries.Count > 256)
            { result.Errors.Add("Skoroszyt zawiera więcej niż 256 elementów ZIP."); return result; }
            long expandedBytes = 0;
            var zipNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var zipEntry in archive.Entries)
            {
                var zipName = zipEntry.FullName.Replace('\\', '/');
                if (!zipNames.Add(zipName))
                { result.Errors.Add("Skoroszyt zawiera powtórzoną nazwę elementu ZIP: " + zipName); return result; }
                if (zipEntry.Length < 0 || zipEntry.Length > 30L * 1024 * 1024 - expandedBytes
                    || zipEntry.Length > 20L * 1024 * 1024)
                { result.Errors.Add("Rozpakowany skoroszyt przekracza bezpieczny limit 30 MB."); return result; }
                expandedBytes += zipEntry.Length;
            }
            var workbookEntry = archive.GetEntry("xl/workbook.xml");
            var relsEntry = archive.GetEntry("xl/_rels/workbook.xml.rels");
            if (workbookEntry is null || relsEntry is null)
            { result.Errors.Add("Plik nie zawiera prawidłowej struktury skoroszytu XLSX."); return result; }
            var workbook = ReadXml(workbookEntry);
            var relationships = ReadXml(relsEntry);
            var targets = relationships.Root?.Elements(PackageRel + "Relationship")
                .Where(x => x.Attribute("Id") is not null)
                .GroupBy(x => (string)x.Attribute("Id")!, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group =>
                {
                    if (group.Count() != 1) throw new InvalidDataException("Powtórzony identyfikator relacji XLSX.");
                    return ResolvePath((string?)group.First().Attribute("Target"));
                }, StringComparer.Ordinal)
                ?? new Dictionary<string, string>();
            var shared = ReadSharedStrings(archive);
            foreach (var sheet in workbook.Descendants(Main + "sheet"))
            {
                var name = (string?)sheet.Attribute("name") ?? "(bez nazwy)";
                var relId = (string?)sheet.Attribute(Rel + "id");
                if (string.IsNullOrEmpty(relId) || !targets.TryGetValue(relId, out var path))
                { result.Errors.Add("Nie można odnaleźć pliku arkusza: " + name); continue; }
                var entry = archive.GetEntry(path);
                if (entry is null) { result.Errors.Add("Brak danych arkusza: " + name); continue; }
                var preview = new AgroChemXlsxSheet(name);
                var sheetXml = ReadXml(entry);
                foreach (var row in sheetXml.Descendants(Main + "sheetData").Elements(Main + "row").Take(maxRows))
                {
                    var cells = new string[maxColumns];
                    foreach (var cell in row.Elements(Main + "c"))
                    {
                        var column = ColumnIndex((string?)cell.Attribute("r") ?? "");
                        if (column >= 0 && column < maxColumns) cells[column] = CellValue(cell, shared);
                    }
                    var last = Array.FindLastIndex(cells, value => !string.IsNullOrEmpty(value));
                    preview.Rows.Add(cells.Take(Math.Max(1, last + 1)).ToArray());
                }
                result.Sheets.Add(preview);
            }
        }
        catch (InvalidDataException ex) { result.Errors.Add("Nieprawidłowy plik XLSX: " + ex.Message); }
        catch (XmlException ex) { result.Errors.Add("Nie można odczytać struktury XLSX: " + ex.Message); }
        catch (ArgumentException ex) { result.Errors.Add("Nieprawidłowe relacje w XLSX: " + ex.Message); }
        catch (IOException ex) { result.Errors.Add("Błąd odczytu XLSX: " + ex.Message); }
        if (result.Sheets.Count == 0 && result.Errors.Count == 0) result.Errors.Add("Skoroszyt nie zawiera arkuszy.");
        return result;
    }

    private static XDocument ReadXml(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 20_000_000 });
        return XDocument.Load(reader);
    }
    private static List<string> ReadSharedStrings(ZipArchive archive)
    {
        var values = new List<string>();
        var entry = archive.GetEntry("xl/sharedStrings.xml");
        if (entry is null) return values;
        foreach (var item in ReadXml(entry).Descendants(Main + "si"))
            values.Add(string.Concat(item.Descendants(Main + "t").Select(x => (string?)x ?? "")));
        return values;
    }
    private static string CellValue(XElement cell, IReadOnlyList<string> shared)
    {
        var type = (string?)cell.Attribute("t");
        if (type == "inlineStr") return string.Concat(cell.Descendants(Main + "t").Select(x => (string?)x ?? ""));
        var value = (string?)cell.Element(Main + "v");
        if (value is null) return "";
        if (type == "s" && int.TryParse(value, out var index)) return index >= 0 && index < shared.Count ? shared[index] : "";
        if (type == "b") return value == "1" ? "TRUE" : "FALSE";
        return value;
    }
    private static int ColumnIndex(string reference)
    {
        var value = 0; var count = 0;
        foreach (var c in reference)
        {
            if (c is >= 'A' and <= 'Z') { value = value * 26 + c - 'A' + 1; count++; }
            else if (c is >= 'a' and <= 'z') { value = value * 26 + char.ToUpperInvariant(c) - 'A' + 1; count++; }
            else break;
        }
        return count == 0 ? -1 : value - 1;
    }
    private static string ResolvePath(string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return "";
        target = Uri.UnescapeDataString(target).Replace('\\', '/');
        if (target.Any(char.IsControl) || target.Contains(':') || target.Contains('?') || target.Contains('#'))
            return "";

        var rooted = target.StartsWith("/", StringComparison.Ordinal)
            || target.StartsWith("xl/", StringComparison.Ordinal);
        var segments = new List<string>();
        if (!rooted) segments.Add("xl");
        foreach (var segment in target.Split('/'))
        {
            if (segment.Length == 0 || segment == ".") continue;
            if (segment == "..")
            {
                if (segments.Count == 0) return "";
                segments.RemoveAt(segments.Count - 1);
                continue;
            }
            if (segment is "." or ".." || segment.Contains('\\')) return "";
            segments.Add(segment);
        }
        if (segments.Count == 0 || segments.Any(x => x.Length == 0)) return "";
        var resolved = string.Join('/', segments);
        return resolved.StartsWith("xl/", StringComparison.Ordinal) ? resolved : "";
    }
}
public sealed class AgroChemXlsxInspection
{
    public List<AgroChemXlsxSheet> Sheets { get; } = [];
    public List<string> Errors { get; } = [];
}
public sealed class AgroChemXlsxSheet(string name)
{
    public string Name { get; } = name;
    public List<IReadOnlyList<string>> Rows { get; } = [];
}
