using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Globalization;
using AgOpenWeb.Services;
using UglyToad.PdfPig;

namespace AgOpenWeb.Services.AgroChem;

public sealed record AgroChemLabelPdfEntry(string Id, string FileName, int PageCount, int TextCharacters);
public sealed record AgroChemLabelArchiveImportResult(
    int PdfCount, int TextCount, int EmptyCount, int ErrorCount, long TextCharacters,
    IReadOnlyList<string> Errors);
public sealed record AgroChemLabelSearchResult(string Id, string FileName, int PageCount, string Snippet);

/// <summary>
/// Imports official label PDFs from a ZIP into a bounded full-text index.
/// Indexed text is for finding the original document only; it is never converted into label rules.
/// </summary>
public sealed class AgroChemLabelArchiveService
{
    private const int MaxEntries = 1000;
    private const long MaxArchiveBytes = 150L * 1024L * 1024L;
    private const long MaxPdfBytes = 30L * 1024L * 1024L;
    private const int MaxPdfPages = 500;
    private const int MaxTextCharactersPerPdf = 2_000_000;
    private const long MaxTotalTextCharacters = 50_000_000;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly CompareInfo SearchComparer = CultureInfo.InvariantCulture.CompareInfo;
    private const CompareOptions SearchOptions = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;
    private readonly object _gate = new();
    private readonly string _root;
    private AgroChemLabelPdfEntry[] _entries = [];
    private Dictionary<string, string> _textById = new(StringComparer.Ordinal);

    public AgroChemLabelArchiveService()
        : this(Path.Combine(AppDataRoot.Documents, "AgroChem", "MRiRW", "LabelsText")) { }

    public AgroChemLabelArchiveService(string root)
    {
        _root = root ?? throw new ArgumentNullException(nameof(root));
        LoadIndex();
    }

    public int PdfCount { get { lock (_gate) return _entries.Length; } }
    public int SearchableCount { get { lock (_gate) return _textById.Count; } }

    public AgroChemLabelArchiveImportResult Import(Stream input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.CanSeek && input.Length > MaxArchiveBytes)
            throw new InvalidDataException("Archiwum etykiet przekracza limit 150 MB.");

        lock (_gate)
        {
            var parent = Path.GetDirectoryName(_root);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            var staging = _root + ".new";
            var backup = _root + ".old";
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            Directory.CreateDirectory(staging);
            var pdfDirectory = Path.Combine(staging, "OriginalPdf");
            var textDirectory = Path.Combine(staging, "Text");
            Directory.CreateDirectory(pdfDirectory);
            Directory.CreateDirectory(textDirectory);

            var errors = new List<string>();
            var entries = new List<AgroChemLabelPdfEntry>();
            var texts = new Dictionary<string, string>(StringComparer.Ordinal);
            var pdfCount = 0;
            var emptyCount = 0;
            var errorCount = 0;
            long expandedBytes = 0;
            long totalTextCharacters = 0;

            try
            {
                using (var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true))
                {
                    if (archive.Entries.Count > MaxEntries)
                        throw new InvalidDataException("Archiwum zawiera więcej niż 1000 pozycji.");

                    long declaredExpandedBytes = 0;
                    foreach (var zipEntry in archive.Entries)
                    {
                        if (zipEntry.Length < 0 || zipEntry.Length > MaxArchiveBytes - declaredExpandedBytes)
                            throw new InvalidDataException("Rozpakowana zawartość całego archiwum przekracza limit 150 MB.");
                        declaredExpandedBytes += zipEntry.Length;
                    }

                    foreach (var entry in archive.Entries)
                    {
                        var name = Path.GetFileName(entry.Name);
                        if (name.Length > 240) name = name[..240];
                        if (string.IsNullOrWhiteSpace(name)
                            || !name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (entry.Length <= 0 || entry.Length > MaxPdfBytes)
                        {
                            errorCount++;
                            if (errors.Count < 20) errors.Add(name + ": pominięto plik pusty lub większy niż 30 MB.");
                            continue;
                        }
                        expandedBytes += entry.Length;
                        if (expandedBytes > MaxArchiveBytes)
                            throw new InvalidDataException("Rozpakowana zawartość PDF przekracza limit 150 MB.");

                        pdfCount++;
                        try
                        {
                            byte[] pdfBytes;
                            using (var source = entry.Open())
                            using (var memory = new MemoryStream())
                            {
                                var buffer = new byte[8192];
                                int read;
                                while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                                {
                                    if (memory.Length + read > MaxPdfBytes)
                                        throw new InvalidDataException("PDF przekracza limit 30 MB po rozpakowaniu.");
                                    memory.Write(buffer, 0, read);
                                }
                                if (memory.Length <= 5)
                                    throw new InvalidDataException("Nieprawidłowy rozmiar PDF.");
                                pdfBytes = memory.ToArray();
                            }
                            if (pdfBytes[0] != (byte)'%' || pdfBytes[1] != (byte)'P'
                                || pdfBytes[2] != (byte)'D' || pdfBytes[3] != (byte)'F' || pdfBytes[4] != (byte)'-')
                                throw new InvalidDataException("Plik nie ma nagłówka PDF.");

                            string extracted;
                            int pageCount;
                            using (var memory = new MemoryStream(pdfBytes, writable: false))
                            using (var document = PdfDocument.Open(memory))
                            {
                                pageCount = document.NumberOfPages;
                                if (pageCount <= 0 || pageCount > MaxPdfPages)
                                    throw new InvalidDataException("PDF zawiera niedozwoloną liczbę stron (limit 500).");
                                var builder = new StringBuilder();
                                foreach (var page in document.GetPages())
                                {
                                    if (!string.IsNullOrWhiteSpace(page.Text))
                                        builder.AppendLine(page.Text);
                                    if (builder.Length > MaxTextCharactersPerPdf)
                                        throw new InvalidDataException("Tekst PDF przekracza limit 2 mln znaków.");
                                }
                                extracted = builder.ToString();
                            }

                            if (string.IsNullOrWhiteSpace(extracted))
                            {
                                emptyCount++;
                                var emptyId = Guid.NewGuid().ToString("N");
                                entries.Add(new(emptyId, name, pageCount, 0));
                                File.WriteAllBytes(Path.Combine(pdfDirectory, emptyId + ".pdf"), pdfBytes);
                                File.WriteAllText(Path.Combine(textDirectory, emptyId + ".txt"), "", new UTF8Encoding(false));
                                continue;
                            }
                            if (totalTextCharacters + extracted.Length > MaxTotalTextCharacters)
                                throw new InvalidDataException("Tekst całego archiwum przekracza limit 50 mln znaków.");
                            totalTextCharacters += extracted.Length;

                            var id = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
                            var entryInfo = new AgroChemLabelPdfEntry(id, name, pageCount, extracted.Length);
                            File.WriteAllBytes(Path.Combine(pdfDirectory, id + ".pdf"), pdfBytes);
                            File.WriteAllText(Path.Combine(textDirectory, id + ".txt"), extracted, new UTF8Encoding(false));
                            entries.Add(entryInfo);
                            texts[id] = extracted;
                        }
                        catch (InvalidDataException ex) when (ex.Message.StartsWith("Tekst całego archiwum", StringComparison.Ordinal))
                        {
                            throw;
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        {
                            errorCount++;
                            if (errors.Count < 20) errors.Add(name + ": " + ex.Message);
                        }
                    }
                }

                if (entries.Count == 0)
                    throw new InvalidDataException("Nie udało się odczytać tekstu z żadnego pliku PDF. Poprzedni indeks pozostaje bez zmian.");

                File.WriteAllText(Path.Combine(staging, "index.json"),
                    JsonSerializer.Serialize(entries, JsonOptions), new UTF8Encoding(false));
                var manifest = string.Join(Environment.NewLine,
                    "Źródło: archiwum ZIP MRiRW",
                    "Data importu: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    "Pliki PDF: " + pdfCount.ToString(CultureInfo.InvariantCulture),
                    "Pliki z tekstem: " + (entries.Count - emptyCount).ToString(CultureInfo.InvariantCulture),
                    "Puste/nieczytelne: " + emptyCount.ToString(CultureInfo.InvariantCulture),
                    "Błędy odczytu: " + errorCount.ToString(CultureInfo.InvariantCulture),
                    "Liczba znaków: " + totalTextCharacters.ToString(CultureInfo.InvariantCulture),
                    "Uwaga: indeks pełnotekstowy służy wyłącznie do wyszukania oryginalnej etykiety; nie jest automatycznie zweryfikowaną bazą reguł stosowania.");
                File.WriteAllText(Path.Combine(staging, "import-info.txt"), manifest, new UTF8Encoding(false));

                if (Directory.Exists(backup)) Directory.Delete(backup, recursive: true);
                if (Directory.Exists(_root)) Directory.Move(_root, backup);
                Directory.Move(staging, _root);
                if (Directory.Exists(backup)) Directory.Delete(backup, recursive: true);
                _entries = entries.ToArray();
                _textById = texts;
                return new(pdfCount, entries.Count - emptyCount, emptyCount, errorCount, totalTextCharacters, errors);
            }
            catch
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
                if (!Directory.Exists(_root) && Directory.Exists(backup)) Directory.Move(backup, _root);
                throw;
            }
        }
    }

    public IReadOnlyList<AgroChemLabelSearchResult> Search(string? query, int limit = 30)
    {
        if (query is { Length: > 256 })
            throw new ArgumentException("Fraza wyszukiwania etykiet nie może przekraczać 256 znaków.", nameof(query));
        var terms = Normalize(query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(x => x.Length <= 80).Take(12).ToArray();
        if (terms.Length == 0) return [];
        lock (_gate)
        {
            var matches = new List<AgroChemLabelSearchResult>();
            foreach (var entry in _entries)
            {
                var hasText = _textById.TryGetValue(entry.Id, out var text);
                text ??= "";
                if (!terms.All(term => SearchComparer.IndexOf(text, term, SearchOptions) >= 0
                    || SearchComparer.IndexOf(entry.FileName, term, SearchOptions) >= 0)) continue;
                var first = SearchComparer.IndexOf(text, terms[0], SearchOptions);
                var start = first < 0 ? 0 : Math.Max(0, first - 110);
                var snippet = text.Substring(Math.Min(start, text.Length),
                    Math.Min(260, Math.Max(0, text.Length - Math.Min(start, text.Length))))
                    .Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (!hasText && snippet.Length == 0) snippet = "PDF zapisany, ale nie zawierał tekstu możliwego do indeksowania; otwórz oryginał.";
                matches.Add(new(entry.Id, entry.FileName, entry.PageCount, snippet));
                if (matches.Count >= Math.Clamp(limit, 1, 100)) break;
            }
            return matches;
        }
    }

    public bool TryGetPdfPath(string id, out string path)
    {
        path = "";
        if (!Guid.TryParseExact(id, "N", out _)) return false;
        lock (_gate)
        {
            if (!_entries.Any(x => x.Id == id)) return false;
            var candidate = Path.Combine(_root, "OriginalPdf", id + ".pdf");
            if (!File.Exists(candidate)) return false;
            path = candidate;
            return true;
        }
    }

    private void LoadIndex()
    {
        lock (_gate)
        {
            var indexPath = Path.Combine(_root, "index.json");
            if (!File.Exists(indexPath)) return;
            try
            {
                var entries = JsonSerializer.Deserialize<AgroChemLabelPdfEntry[]>(File.ReadAllText(indexPath), JsonOptions) ?? [];
                var texts = new Dictionary<string, string>(StringComparer.Ordinal);
                long totalCharacters = 0;
                foreach (var entry in entries.Take(MaxEntries))
                {
                    if (!Guid.TryParseExact(entry.Id, "N", out _)) continue;
                    var path = Path.Combine(_root, "Text", entry.Id + ".txt");
                    if (!File.Exists(path)) continue;
                    var pdfPath = Path.Combine(_root, "OriginalPdf", entry.Id + ".pdf");
                    if (!File.Exists(pdfPath)) continue;
                    var text = File.Exists(path) ? File.ReadAllText(path) : "";
                    if (text.Length > MaxTextCharactersPerPdf) continue;
                    if (totalCharacters + text.Length > MaxTotalTextCharacters) break;
                    totalCharacters += text.Length;
                    if (!string.IsNullOrWhiteSpace(text)) texts[entry.Id] = text;
                }
                _entries = entries.Where(x => File.Exists(Path.Combine(_root, "OriginalPdf", x.Id + ".pdf")))
                    .Take(MaxEntries).ToArray();
                _textById = texts;
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                _entries = [];
                _textById = new(StringComparer.Ordinal);
            }
        }
    }

    private static string Normalize(string value)
    {
        var builder = new StringBuilder();
        foreach (var character in value.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) is UnicodeCategory.NonSpacingMark or UnicodeCategory.Format)
                continue;
            if (char.IsWhiteSpace(character)) { builder.Append(' '); continue; }
            builder.Append(char.ToLowerInvariant(character));
        }
        return builder.ToString().Normalize(NormalizationForm.FormC);
    }
}
