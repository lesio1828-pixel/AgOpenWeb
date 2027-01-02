using System.Text;
using System.Text.Json;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Android.Webkit;
using Android.App;
using Android.Content;
using Android.Net;
using Java.Interop;
using AgOpenWeb.Models.AgroChem;
using AgOpenWeb.Services.AgroChem;

namespace AgroChem.Android;

/// <summary>Small, local-only bridge between the standalone WebView and the shared AgroChem domain services.</summary>
public sealed class AgroChemBridge : Java.Lang.Object
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly AgroChemTreatmentStore _treatments;
    private readonly AgroChemLabelCatalog _labels;
    private readonly string _root;
    private readonly Activity _activity;
    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromMinutes(15)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AgroChem-GPS/1.0 (Android; MRiRW public data downloader)");
        client.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/zip,application/octet-stream,*/*");
        return client;
    }

    // Port of the resilient WinForms download policy: 15-minute timeout and three attempts.
    private static HttpResponseMessage GetWithRetry(string url, HttpCompletionOption option = HttpCompletionOption.ResponseContentRead)
    {
        Exception? last = null;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                var response = Http.GetAsync(url, option).GetAwaiter().GetResult();
                if (response.IsSuccessStatusCode) return response;
                var status = (int)response.StatusCode;
                response.Dispose();
                throw new HttpRequestException($"Serwer MRiRW zwrócił HTTP {status}.");
            }
            catch (Exception ex) when (attempt < 3)
            {
                last = ex;
                Thread.Sleep(TimeSpan.FromSeconds(attempt * 2));
            }
            catch (Exception ex) { last = ex; }
        }
        throw new HttpRequestException("Nie udało się pobrać danych MRiRW po 3 próbach.", last);
    }

    public AgroChemBridge(Activity activity)
    {
        _activity = activity;
        var appDataPath = activity.FilesDir!.AbsolutePath;
        var root = Path.Combine(appDataPath, "AgroChem");
        _root = root;
        Directory.CreateDirectory(root);
        _treatments = new AgroChemTreatmentStore(Path.Combine(root, "treatments.json"));
        _labels = new AgroChemLabelCatalog(Path.Combine(root, "label-catalog.json"));
    }

    [JavascriptInterface, Export("calculate")]
    public string Calculate(string json)
    {
        try
        {
            var draft = JsonSerializer.Deserialize<AgroChemTreatmentDraft>(json, JsonOptions)
                ?? throw new ArgumentException("Brak danych zabiegu.");
            return JsonSerializer.Serialize(new { success = true, calculation = AgroChemCalculationService.Calculate(draft) }, JsonOptions);
        }
        catch (Exception ex) { return Error(ex.Message); }
    }

    [JavascriptInterface, Export("getProductSuggestions")]
    public string GetProductSuggestions(string crop, string prefix)
    {
        try
        {
            var cropKey = (crop ?? string.Empty).Trim();
            var prefixKey = (prefix ?? string.Empty).Trim();
            if (prefixKey.Length == 0)
                return JsonSerializer.Serialize(new { success = true, count = 0, suggestions = Array.Empty<object>() }, JsonOptions);
            var catalog = _labels.GetAll();
            var productIndexPath = Path.Combine(_root, "product-index.json");
            var registeredProducts = File.Exists(productIndexPath)
                ? JsonSerializer.Deserialize<string[]>(File.ReadAllText(productIndexPath), JsonOptions) ?? Array.Empty<string>()
                : Array.Empty<string>();
            var registeredMatches = registeredProducts
                .Where(x => x.StartsWith(prefixKey, StringComparison.OrdinalIgnoreCase))
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).Take(30).ToArray();
            var suggestions = catalog
                .Where(x => (string.IsNullOrWhiteSpace(cropKey) || string.Equals(x.Crop.Trim(), cropKey, StringComparison.OrdinalIgnoreCase))
                    && x.ProductName.Trim().StartsWith(prefixKey, StringComparison.OrdinalIgnoreCase))
                .GroupBy(x => new { x.AuthorizationNumber, x.ProductName, x.Crop, x.Target, x.LabelVersion })
                .Select(g => g.OrderByDescending(x => x.SourceRetrievedOn).First())
                .OrderBy(x => x.ProductName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Target, StringComparer.OrdinalIgnoreCase)
                .Take(30)
                .Select(x => new
                {
                    x.ProductName, x.AuthorizationNumber, x.Crop, x.Target, x.DoseUnit,
                    x.MinimumDose, x.MaximumDose, x.MinimumBbch, x.MaximumBbch,
                    x.MaximumApplications, x.MinimumIntervalDays, x.PreHarvestIntervalDays,
                    x.AuthorizationValidFrom, x.AuthorizationValidTo, x.SourceTitle, x.SourceUrl,
                    x.SourceRetrievedOn, x.LabelVersion
                }).ToArray();

            // The MRiRW ZIP downloader stores original documents separately; it does not
            // convert PDFs/DOC files into verified label rules. Offer matching source files
            // as manual lookup results rather than inventing crop/dose recommendations.
            var docsDir = Path.Combine(_root, "mrirw-labels");
            var documents = Directory.Exists(docsDir)
                ? Directory.EnumerateFiles(docsDir, "*", SearchOption.AllDirectories)
                    .Where(f => new[] { ".pdf", ".doc", ".docx" }.Contains(Path.GetExtension(f).ToLowerInvariant()))
                    .Select(f => new { FullPath = f, Name = Path.GetFileNameWithoutExtension(f), RelativePath = Path.GetRelativePath(docsDir, f).Replace('\\', '/') })
                    .Where(x => x.Name.StartsWith(prefixKey, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                    .Take(30)
                    .Select(x => (object)new { productName = x.Name, path = x.RelativePath })
                    .ToArray()
                : Array.Empty<object>();
            return JsonSerializer.Serialize(new { success = true, count = suggestions.Length, suggestions, registeredProducts = registeredMatches, registeredProductCount = registeredMatches.Length, registerImported = registeredProducts.Length > 0, documentCount = documents.Length, documents, catalogCount = catalog.Count }, JsonOptions);
        }
        catch (Exception ex) { return Error(ex.Message); }
    }

    [JavascriptInterface, Export("getLabelSuggestions")]
    public string GetLabelSuggestions(string crop, string target)
    {
        try
        {
            var cropKey = (crop ?? string.Empty).Trim();
            var targetKey = (target ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(cropKey) || string.IsNullOrWhiteSpace(targetKey))
                return JsonSerializer.Serialize(new { success = true, count = 0, suggestions = Array.Empty<object>(), message = "Wybierz uprawę i wpisz agrofaga/cel zabiegu." }, JsonOptions);

            // Match crop and target on the same reviewed label-use record. Never combine
            // separate uses belonging to the same product into a false recommendation.
            var suggestions = _labels.GetAll()
                .Where(x => string.Equals(x.Crop.Trim(), cropKey, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(x.Target.Trim(), targetKey, StringComparison.OrdinalIgnoreCase))
                .GroupBy(x => new { x.AuthorizationNumber, x.ProductName, x.Crop, x.Target, x.LabelVersion })
                .Select(g => g.OrderByDescending(x => x.SourceRetrievedOn).First())
                .OrderBy(x => x.ProductName, StringComparer.OrdinalIgnoreCase)
                .Select(x => new
                {
                    x.ProductName, x.AuthorizationNumber, x.Crop, x.Target, x.DoseUnit,
                    x.MinimumDose, x.MaximumDose, x.AuthorizationValidFrom, x.AuthorizationValidTo,
                    x.MinimumBbch, x.MaximumBbch, x.MaximumApplications, x.MinimumIntervalDays,
                    x.PreHarvestIntervalDays, x.SourceTitle, x.SourceUrl, x.SourceRetrievedOn, x.LabelVersion
                }).ToArray();
            var officialUseMatches = new List<object>();
            var useIndexPath = Path.Combine(_root, "use-index.json");
            if (File.Exists(useIndexPath))
            {
                using var index = JsonDocument.Parse(File.ReadAllText(useIndexPath));
                var root = index.RootElement;
                if (root.TryGetProperty("records", out var rows) && rows.ValueKind == JsonValueKind.Array)
                {
                    var headers = root.TryGetProperty("headers", out var h) && h.ValueKind == JsonValueKind.Array
                        ? h.EnumerateArray().Select(x => x.GetString() ?? "").ToArray() : Array.Empty<string>();
                    var cropHeader = headers.FirstOrDefault(x => x.Contains("uprawa", StringComparison.OrdinalIgnoreCase));
                    var targetHeader = headers.FirstOrDefault(x => x.Contains("agrofag", StringComparison.OrdinalIgnoreCase) || x.Contains("cel", StringComparison.OrdinalIgnoreCase));
                    var nameHeader = headers.FirstOrDefault(x => x.Contains("nazwa", StringComparison.OrdinalIgnoreCase));
                    foreach (var row in rows.EnumerateArray())
                    {
                        if (row.ValueKind != JsonValueKind.Object) continue;
                        string Get(string? key) => key is not null && row.TryGetProperty(key, out var value) ? value.ToString().Trim() : "";
                        var rowCrop = Get(cropHeader);
                        var rowTarget = Get(targetHeader);
                        var rowName = Get(nameHeader);
                        if (rowName.Length == 0 || !rowCrop.Contains(cropKey, StringComparison.OrdinalIgnoreCase)
                            || !rowTarget.Contains(targetKey, StringComparison.OrdinalIgnoreCase)) continue;
                        officialUseMatches.Add(new { productName = rowName, crop = rowCrop, target = rowTarget });
                        if (officialUseMatches.Count >= 100) break;
                    }
                }
            }
            return JsonSerializer.Serialize(new
            {
                success = true, count = suggestions.Length, suggestions, officialUseMatches,
                officialUseCount = officialUseMatches.Count,
                message = suggestions.Length == 0
                    ? "Brak dokładnego dopasowania w zweryfikowanym katalogu etykiet."
                    : "Dopasowanie uprawy i agrofaga w tym samym rekordzie zaimportowanego katalogu etykiet. Przed zabiegiem sprawdź pełną, aktualną etykietę."
            }, JsonOptions);
        }
        catch (Exception ex) { return Error(ex.Message); }
    }

    [JavascriptInterface, Export("validateLabel")]
    public string ValidateLabel(string json)
    {
        try
        {
            var request = JsonSerializer.Deserialize<AgroChemLabelValidationRequest>(json, JsonOptions)
                ?? throw new ArgumentException("Brak danych do kontroli etykiety.");
            var use = _labels.GetAll().FirstOrDefault(x =>
                string.Equals(x.ProductName.Trim(), request.ProductName.Trim(), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(x.Crop.Trim(), request.Crop.Trim(), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(x.Target.Trim(), request.Target.Trim(), StringComparison.OrdinalIgnoreCase));
            var result = AgroChemLabelValidationService.Validate(request, use);
            return JsonSerializer.Serialize(new { success = true, result }, JsonOptions);
        }
        catch (Exception ex) { return Error(ex.Message); }
    }

    [JavascriptInterface, Export("saveTreatment")]
    public string SaveTreatment(string json)
    {
        try
        {
            var record = JsonSerializer.Deserialize<AgroChemTreatmentRecord>(json, JsonOptions)
                ?? throw new ArgumentException("Brak rekordu zabiegu.");
            _treatments.Add(record);
            return JsonSerializer.Serialize(new { success = true, count = _treatments.GetAll().Count }, JsonOptions);
        }
        catch (Exception ex) { return Error(ex.Message); }
    }

    [JavascriptInterface, Export("getTreatments")]
    public string GetTreatments() => JsonSerializer.Serialize(_treatments.GetAll(), JsonOptions);

    [JavascriptInterface, Export("importLabelsCsv")]
    public string ImportLabelsCsv(string csv)
    {
        try
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv ?? string.Empty));
            var imported = AgroChemLabelCsvImporter.Import(stream);
            if (imported.Errors.Count > 0)
                return JsonSerializer.Serialize(new { success = false, imported = imported.Records.Count, errors = imported.Errors }, JsonOptions);
            var merged = _labels.GetAll().Concat(imported.Records)
                .GroupBy(x => new { x.AuthorizationNumber, x.ProductName, x.Crop, x.Target, x.LabelVersion })
                .Select(g => g.Last()).ToArray();
            _labels.Replace(merged);
            return JsonSerializer.Serialize(new { success = true, imported = imported.Records.Count, total = merged.Length, errors = imported.Errors }, JsonOptions);
        }
        catch (Exception ex) { return Error(ex.Message); }
    }


    // Downloads and indexes the two official MRiRW XLSX datasets independently
    // from reviewed label rules. Registry names never become dose/use recommendations.
    [JavascriptInterface, Export("downloadMriRwCatalog")]
    public string DownloadMriRwCatalog()
    {
        try
        {
            const string registerPage = "https://www.gov.pl/web/rolnictwo/rejestr-rodkow-ochrony-roslin";
            const string usePage = "https://www.gov.pl/web/rolnictwo/wyszukiwarka-srodkow-ochrony-roslin.";
            var registerUrl = FindXlsxAttachment(registerPage, "rejestr_sor");
            var useUrl = FindXlsxAttachment(usePage, "rejestr_zastosowanie");
            var registerBytes = DownloadBytes(registerUrl, 15 * 1024 * 1024);
            var useBytes = DownloadBytes(useUrl, 30 * 1024 * 1024);
            var registerRows = ReadFirstWorksheet(registerBytes);
            var useRows = ReadFirstWorksheet(useBytes);
            if (registerRows.Count < 2 || useRows.Count < 2)
                throw new InvalidDataException("Plik XLSX nie zawiera danych w pierwszym arkuszu.");
            var registerHeader = registerRows[0];
            var nameColumn = registerHeader.FindIndex(x =>
                x.Contains("nazwa środka", StringComparison.OrdinalIgnoreCase) ||
                x.Contains("nazwa preparatu", StringComparison.OrdinalIgnoreCase));
            if (nameColumn < 0)
                nameColumn = registerHeader.FindIndex(x => x.Equals("nazwa", StringComparison.OrdinalIgnoreCase));
            if (nameColumn < 0) throw new InvalidDataException("Nie znaleziono kolumny z nazwą środka w rejestrze MRiRW.");
            var names = registerRows.Skip(1).Where(row => row.Count > nameColumn)
                .Select(row => row[nameColumn].Trim()).Where(x => x.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
            if (names.Length < 100) throw new InvalidDataException("Rejestr zawiera podejrzanie mało nazw preparatów; poprzedni indeks pozostawiono bez zmian.");
            var uses = useRows.Skip(1).Where(row => row.Any(x => !string.IsNullOrWhiteSpace(x)))
                .Select(row => useRows[0].Select((header, i) => (header, value: i < row.Count ? row[i] : ""))
                    .Where(x => !string.IsNullOrWhiteSpace(x.header))
                    .ToDictionary(x => x.header, x => x.value, StringComparer.OrdinalIgnoreCase)).ToArray();
            if (uses.Length < 100) throw new InvalidDataException("Plik zastosowań zawiera podejrzanie mało rekordów; poprzedni indeks pozostawiono bez zmian.");
            var retrieved = DateTimeOffset.UtcNow;
            WriteJsonAtomically(Path.Combine(_root, "product-index.json"), names);
            WriteJsonAtomically(Path.Combine(_root, "use-index.json"), new { source = usePage, retrievedAt = retrieved, headers = useRows[0], records = uses });
            WriteJsonAtomically(Path.Combine(_root, "mrirw-catalog-source.json"), new
            {
                registerSource = registerPage, registerDownload = registerUrl, registerSha256 = AgroChemDataSources.CalculateSha256(registerBytes),
                useSource = usePage, useDownload = useUrl, useSha256 = AgroChemDataSources.CalculateSha256(useBytes),
                retrievedAt = retrieved, registerProducts = names.Length, useRecords = uses.Length
            });
            return JsonSerializer.Serialize(new { success = true, registeredProducts = names.Length, useRecords = uses.Length, retrievedAt = retrieved }, JsonOptions);
        }
        catch (Exception ex) { return Error("Nie udało się pobrać katalogu MRiRW: " + ex.Message + ". Poprzedni katalog pozostawiono bez zmian."); }
    }

    private static string FindXlsxAttachment(string pageUrl, string fileHint)
    {
        using var page = GetWithRetry(pageUrl);
        var html = WebUtility.HtmlDecode(page.Content.ReadAsStringAsync().GetAwaiter().GetResult());
        foreach (Match anchor in Regex.Matches(html, @"<a\b[^>]*href\s*=\s*[""']([^""']+)[""'][^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            var href = WebUtility.HtmlDecode(anchor.Groups[1].Value).Replace("\\u200b", "").Trim();
            var label = WebUtility.HtmlDecode(Regex.Replace(anchor.Groups[2].Value, "<.*?>", " ")).Replace("\\u200b", " ");
            if (!(href.Contains(".xlsx", StringComparison.OrdinalIgnoreCase) || label.Contains(".xlsx", StringComparison.OrdinalIgnoreCase))) continue;
            if (!(href.Contains(fileHint, StringComparison.OrdinalIgnoreCase) || label.Contains(fileHint, StringComparison.OrdinalIgnoreCase)
                || (fileHint == "rejestr_zastosowanie" && label.Contains("plik źródłowy wyszukiwarki", StringComparison.OrdinalIgnoreCase)))) continue;
            return new System.Uri(new System.Uri(pageUrl), href).ToString();
        }
        throw new FileNotFoundException("Nie znaleziono załącznika XLSX (" + fileHint + ") na stronie MRiRW.");
    }

    private static byte[] DownloadBytes(string url, int maxBytes)
    {
        using var response = GetWithRetry(url, HttpCompletionOption.ResponseHeadersRead);
        using var input = response.Content.ReadAsStream();
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (output.Length + read > maxBytes) throw new InvalidDataException("Pobrany plik przekracza limit rozmiaru.");
            output.Write(buffer, 0, read);
        }
        var bytes = output.ToArray();
        if (bytes.Length < 1000) throw new InvalidDataException("Pobrany XLSX jest zbyt mały.");
        using var probe = new MemoryStream(bytes);
        using var zip = new ZipArchive(probe, ZipArchiveMode.Read);
        if (!zip.Entries.Any(x => x.FullName.StartsWith("xl/worksheets/", StringComparison.Ordinal)))
            throw new InvalidDataException("Pobrany plik nie jest prawidłowym arkuszem XLSX.");
        return bytes;
    }

    private static List<List<string>> ReadFirstWorksheet(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var shared = new List<string>();
        var sharedEntry = archive.GetEntry("xl/sharedStrings.xml");
        if (sharedEntry is not null)
        {
            using var input = sharedEntry.Open();
            var doc = XDocument.Load(input);
            XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            shared = doc.Descendants(ns + "si").Select(si => string.Concat(si.Descendants(ns + "t").Select(t => t.Value))).ToList();
        }
        var sheet = archive.GetEntry("xl/worksheets/sheet1.xml")
            ?? archive.Entries.FirstOrDefault(x => x.FullName.StartsWith("xl/worksheets/sheet", StringComparison.Ordinal) && x.FullName.EndsWith(".xml", StringComparison.Ordinal))
            ?? throw new InvalidDataException("Brak arkusza w pliku XLSX.");
        using var sheetStream = sheet.Open();
        var sheetDoc = XDocument.Load(sheetStream);
        XNamespace main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        var rows = new List<List<string>>();
        foreach (var row in sheetDoc.Descendants(main + "sheetData").Elements(main + "row"))
        {
            var cells = new SortedDictionary<int, string>();
            foreach (var cell in row.Elements(main + "c"))
            {
                var reference = (string?)cell.Attribute("r") ?? "";
                var column = 0;
                foreach (var ch in reference.TakeWhile(char.IsLetter)) column = column * 26 + char.ToUpperInvariant(ch) - 'A' + 1;
                if (column == 0) continue;
                column--;
                var type = (string?)cell.Attribute("t");
                var value = type == "inlineStr"
                    ? string.Concat(cell.Descendants(main + "t").Select(t => t.Value))
                    : (string?)cell.Element(main + "v") ?? "";
                if (type == "s" && int.TryParse(value, out var index) && index >= 0 && index < shared.Count) value = shared[index];
                cells[column] = value;
            }
            if (cells.Count == 0) continue;
            var values = Enumerable.Range(0, cells.Keys.Max() + 1).Select(i => cells.TryGetValue(i, out var value) ? value : "").ToList();
            rows.Add(values);
        }
        if (rows.Count == 0) return rows;
        var headerRow = rows.FindIndex(r => r.Count > 1 && r.Count(x => !string.IsNullOrWhiteSpace(x)) > 1);
        if (headerRow > 0) rows = rows.Skip(headerRow).ToList();
        return rows;
    }

    private static void WriteJsonAtomically(string path, object value)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value, JsonOptions), new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }

    [JavascriptInterface, Export("downloadMriRwLabels")]
    public string DownloadMriRwLabels()
    {
        try
        {
            const string registerUrl = "https://www.gov.pl/web/rolnictwo/rejestr-rodkow-ochrony-roslin";
            const string labelsUrl = "https://www.gov.pl/web/rolnictwo/etykiety-srodkow-ochrony-roslin";
            var candidatePages = new[] { registerUrl, labelsUrl };
            var candidates = new List<(string Url, string Page)>();

            // MRiRW publishes the bulk ZIP in the register. The separate labels page is
            // also checked because the portal sometimes changes the placement of attachments.
            foreach (var pageUrl in candidatePages)
            {
                using var page = GetWithRetry(pageUrl);
                var html = WebUtility.HtmlDecode(page.Content.ReadAsStringAsync().GetAwaiter().GetResult());
                foreach (Match anchor in Regex.Matches(html, @"<a\b[^>]*href\s*=\s*[""']([^""']+)[""'][^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
                {
                    var href = WebUtility.HtmlDecode(anchor.Groups[1].Value).Replace("\u200b", "").Trim();
                    var label = Regex.Replace(anchor.Groups[2].Value, "<.*?>", " ");
                    label = WebUtility.HtmlDecode(label).Replace("\u200b", " ");
                    var isLabelAttachment = label.Contains("etykiet", StringComparison.OrdinalIgnoreCase)
                        || href.Contains("etykiet", StringComparison.OrdinalIgnoreCase);
                    var isZipAttachment = href.Contains(".zip", StringComparison.OrdinalIgnoreCase)
                        || label.Contains(".zip", StringComparison.OrdinalIgnoreCase);
                    var isAuthorizationAttachment = href.Contains("zezwolen", StringComparison.OrdinalIgnoreCase)
                        || label.Contains("zezwolen", StringComparison.OrdinalIgnoreCase);
                    // Gov.pl attachment URLs may not expose the original .zip extension.
                    // Prefer the bulk-label attachment by its visible title; ZIP validity is checked after download.
                    if (!isLabelAttachment && !(isZipAttachment && isAuthorizationAttachment)) continue;
                    var absolute = new System.Uri(new System.Uri(pageUrl), href).ToString();
                    candidates.Add((absolute, pageUrl));
                }
            }

            var selected = candidates
                .DistinctBy(x => x.Url, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(x => x.Url.Contains("etykiet", StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault();
            if (string.IsNullOrWhiteSpace(selected.Url))
                return Error("Nie znaleziono archiwum ZIP etykiet na stronach MRiRW. Nie zmieniono dotychczas pobranych danych.");

            byte[] bytes;
            using (var response = GetWithRetry(selected.Url, HttpCompletionOption.ResponseHeadersRead))
            using (var input = response.Content.ReadAsStream())
            using (var output = new MemoryStream())
            {
                input.CopyTo(output);
                bytes = output.ToArray();
            }

            if (bytes.Length < 1000 || bytes.Length > 250 * 1024 * 1024)
                return Error("Pobrany plik ma nieprawidłowy rozmiar (" + bytes.Length + " B). Dotychczasowe etykiety pozostawiono bez zmian.");
            using (var probe = new MemoryStream(bytes))
            using (var zip = new ZipArchive(probe, ZipArchiveMode.Read))
                if (zip.Entries.Count == 0) return Error("Pobrany ZIP jest pusty. Dotychczasowe etykiety pozostawiono bez zmian.");

            var baseDir = Path.Combine(_root, "mrirw-labels");
            var staging = baseDir + ".new";
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            Directory.CreateDirectory(staging);
            var extracted = 0;
            var total = 0L;
            try
            {
                using var stream = new MemoryStream(bytes);
                using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
                foreach (var entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name)) continue;
                    if (++extracted > 50000) throw new InvalidDataException("Archiwum zawiera zbyt wiele plików.");
                    total += entry.Length;
                    if (total > 500 * 1024 * 1024) throw new InvalidDataException("Rozpakowane archiwum przekracza limit 500 MB.");
                    var target = Path.GetFullPath(Path.Combine(staging, entry.FullName));
                    var prefix = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
                    if (!target.StartsWith(prefix, StringComparison.Ordinal)) throw new InvalidDataException("Nieprawidłowa ścieżka w archiwum.");
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    using var input = entry.Open();
                    using var output = File.Create(target);
                    input.CopyTo(output);
                }
                // Replace the previous archive only after the new archive has been fully downloaded and extracted.
                if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
                Directory.Move(staging, baseDir);
            }
            catch
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
                throw;
            }

            var archiveName = Path.GetFileName(new System.Uri(selected.Url).AbsolutePath);
            File.WriteAllText(Path.Combine(_root, "mrirw-labels-source.json"), JsonSerializer.Serialize(new
            {
                source = selected.Page, download = selected.Url, fileName = archiveName, retrievedAt = DateTimeOffset.UtcNow,
                sizeBytes = bytes.Length, extractedFiles = extracted, sha256 = AgroChemDataSources.CalculateSha256(bytes)
            }, JsonOptions));
            return JsonSerializer.Serialize(new { success = true, fileName = archiveName, sizeBytes = bytes.Length, extractedFiles = extracted, documents = Directory.EnumerateFiles(baseDir, "*", SearchOption.AllDirectories).Count(f => new[] { ".pdf", ".doc", ".docx" }.Contains(Path.GetExtension(f).ToLowerInvariant())) }, JsonOptions);
        }
        catch (Exception ex) { return Error("Pobieranie etykiet MRiRW nie powiodło się: " + ex.Message + ". Poprzednie etykiety pozostawiono bez zmian."); }
    }

    [JavascriptInterface, Export("getMriRwLabels")]
    public string GetMriRwLabels(string query)
    {
        try
        {
            var dir = Path.Combine(_root, "mrirw-labels");
            if (!Directory.Exists(dir)) return JsonSerializer.Serialize(new { success = true, downloaded = false, files = Array.Empty<string>() }, JsonOptions);
            var term = (query ?? string.Empty).Trim();
            var files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                .Where(f => new[] { ".pdf", ".doc", ".docx" }.Contains(Path.GetExtension(f).ToLowerInvariant()))
                .Select(f => Path.GetRelativePath(dir, f).Replace('\\', '/'))
                .Where(f => term.Length == 0 || f.Contains(term, StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).Take(100).ToArray();
            return JsonSerializer.Serialize(new { success = true, downloaded = true, files }, JsonOptions);
        }
        catch (Exception ex) { return Error(ex.Message); }
    }


    [JavascriptInterface, Export("openMriRwLabel")]
    public string OpenMriRwLabel(string relativePath)
    {
        try
        {
            var dir = Path.GetFullPath(Path.Combine(_root, "mrirw-labels"));
            var file = Path.GetFullPath(Path.Combine(dir, (relativePath ?? string.Empty).Replace('/', Path.DirectorySeparatorChar)));
            if (!file.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.Ordinal) || !File.Exists(file))
                throw new FileNotFoundException("Nie znaleziono etykiety.");
            var ext = Path.GetExtension(file).ToLowerInvariant();
            var mime = ext switch { ".pdf" => "application/pdf", ".doc" => "application/msword", ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document", _ => throw new InvalidDataException("Nieobsługiwany format etykiety.") };
            var token = Convert.ToBase64String(Encoding.UTF8.GetBytes(Path.GetRelativePath(dir, file))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var uri = global::Android.Net.Uri.Parse("content://com.agrochem.gps.files/label/" + token);
            var intent = new Intent(Intent.ActionView);
            intent.SetDataAndType(uri, mime);
            intent.AddFlags(ActivityFlags.GrantReadUriPermission);
            _activity.StartActivity(Intent.CreateChooser(intent, "Otwórz etykietę MRiRW"));
            return JsonSerializer.Serialize(new { success = true }, JsonOptions);
        }
        catch (Exception ex) { return Error("Nie można otworzyć etykiety: " + ex.Message); }
    }

    private static string Error(string message) => JsonSerializer.Serialize(new { success = false, error = message }, JsonOptions);
}
