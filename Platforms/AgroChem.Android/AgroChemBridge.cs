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
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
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

    [JavascriptInterface, Export("validateLabelAsync")]
    public void ValidateLabelAsync(string json)
    {
        _ = Task.Run(() =>
        {
            var result = ValidateLabel(json);
            if (_activity is MainActivity main) main.NotifyLabelCheckFinished(result);
        });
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
            if (use is not null)
            {
                var reviewedResult = AgroChemLabelValidationService.Validate(request, use);
                return JsonSerializer.Serialize(new { success = true, result = reviewedResult }, JsonOptions);
            }

            // The MRiRW use register is useful for checking whether a product/use
            // combination exists, but it is not the complete product label. Return
            // a clearly partial result rather than silently treating it as a reviewed label.
            var official = FindOfficialUse(request.ProductName, request.Crop, request.Target);
            if (official is not null)
            {
                var issues = new List<AgroChemLabelValidationIssue>
                {
                    new("OFFICIAL_USE_FOUND", "Znaleziono zastosowanie w rejestrze MRiRW. Sprawdź szczegóły dawki i terminu poniżej.", false),
                    new("FULL_LABEL_REQUIRED", "To nie jest pełna etykieta. Nie potwierdzono wszystkich warunków, ograniczeń ani dopuszczenia do zabiegu.", true)
                };
                if (string.IsNullOrWhiteSpace(request.Target))
                    issues.Add(new("TARGET_MISSING", "Wpisz agrofaga lub cel zabiegu.", true));
                var partial = new
                {
                    status = "PARTIALLY_VERIFIED",
                    issues,
                    sourceTitle = "Wyszukiwarka zastosowań MRiRW",
                    sourceUrl = "https://www.gov.pl/web/rolnictwo/wyszukiwarka-srodkow-ochrony-roslin.",
                    sourceRetrievedOn = DateOnly.FromDateTime(DateTime.Today),
                    labelVersion = "Rejestr zastosowań MRiRW",
                    officialUse = official
                };
                return JsonSerializer.Serialize(new { success = true, result = partial }, JsonOptions);
            }

            var result = AgroChemLabelValidationService.Validate(request, null);
            return JsonSerializer.Serialize(new { success = true, result }, JsonOptions);
        }
        catch (Exception ex) { return Error(ex.Message); }
    }

    private object? FindOfficialUse(string productName, string crop, string target)
    {
        if (string.IsNullOrWhiteSpace(productName) || string.IsNullOrWhiteSpace(crop) || string.IsNullOrWhiteSpace(target))
            return null;
        var path = Path.Combine(_root, "use-index.json");
        if (!File.Exists(path)) return null;
        using var index = JsonDocument.Parse(File.ReadAllText(path));
        var root = index.RootElement;
        if (!root.TryGetProperty("headers", out var headersElement) || headersElement.ValueKind != JsonValueKind.Array ||
            !root.TryGetProperty("records", out var rows) || rows.ValueKind != JsonValueKind.Array) return null;
        var headers = headersElement.EnumerateArray().Select(x => x.GetString() ?? "").ToArray();
        string? Header(params string[] fragments) => headers.FirstOrDefault(h => fragments.Any(f => h.Contains(f, StringComparison.OrdinalIgnoreCase)));
        var nameHeader = Header("nazwa");
        var cropHeader = Header("uprawa");
        var targetHeader = Header("agrofag", "cel");
        var doseHeader = Header("dawka");
        var termHeader = Header("termin");
        var authorizationHeader = Header("nrzezw");
        var validToHeader = Header("terminzezwdostosowania", "terminzastosowania");
        if (nameHeader is null || cropHeader is null || targetHeader is null) return null;
        string Get(JsonElement row, string? key) => key is not null && row.TryGetProperty(key, out var value) ? value.ToString().Trim() : "";
        var match = rows.EnumerateArray().FirstOrDefault(row =>
            row.ValueKind == JsonValueKind.Object &&
            string.Equals(Get(row, nameHeader), productName.Trim(), StringComparison.OrdinalIgnoreCase) &&
            Get(row, cropHeader).Contains(crop.Trim(), StringComparison.OrdinalIgnoreCase) &&
            Get(row, targetHeader).Contains(target.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match.ValueKind != JsonValueKind.Object) return null;
        return new
        {
            productName = Get(match, nameHeader),
            crop = Get(match, cropHeader),
            target = Get(match, targetHeader),
            dose = Get(match, doseHeader),
            timing = Get(match, termHeader),
            authorizationNumber = Get(match, authorizationHeader),
            authorizationValidity = Get(match, validToHeader)
        };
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
            var registerBytes = DownloadBytes(registerUrl, 30 * 1024 * 1024);
            var useBytes = DownloadBytes(useUrl, 30 * 1024 * 1024);

            // Match the WinForms importer: inspect every workbook sheet and search
            // the first 40 rows for the real header, not just row 1 of sheet1.xml.
            var registerSheets = ReadWorksheets(registerBytes);
            var useSheets = ReadWorksheets(useBytes);
            var names = new List<string>();
            foreach (var sheet in registerSheets)
            {
                var headerRow = -1;
                var nameColumn = -1;
                for (var row = 0; row < Math.Min(sheet.Count, 40); row++)
                {
                    for (var column = 0; column < sheet[row].Count; column++)
                    {
                        var header = NormalizeMriRwHeader(sheet[row][column]);
                        if (!header.Contains("nazwa", StringComparison.Ordinal)
                            || (!header.Contains("srod", StringComparison.Ordinal)
                                && !header.Contains("produktu", StringComparison.Ordinal)))
                            continue;
                        headerRow = row;
                        nameColumn = column;
                        break;
                    }
                    if (headerRow >= 0) break;
                }
                if (headerRow < 0) continue;
                for (var row = headerRow + 1; row < sheet.Count; row++)
                {
                    if (nameColumn >= sheet[row].Count) continue;
                    var value = (sheet[row][nameColumn] ?? "").Trim();
                    if (value.Length > 0) names.Add(value);
                }
                if (names.Count > 0) break;
            }
            var registerNames = names.Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.CurrentCultureIgnoreCase).ToArray();
            if (registerNames.Length < 100)
                throw new InvalidDataException("Rejestr MRiRW nie zawiera kompletnej kolumny nazw preparatów (odczytano "
                    + registerNames.Length + "). Poprzedni indeks pozostawiono bez zmian.");

            var requiredHeaders = new[]
            {
                "nazwa", "NrZezw", "TerminZezw", "TerminDoSprzedazy", "TerminDoStosowania",
                "Rodzaj", "Substancja_czynna", "uprawa", "agrofag", "dawka", "termin",
                "nazwa_grupy", "maloobszarowe", "metody_stosowania", "laczne_stosowanie",
                "zastosowanie/uzytkownik", "srodek_mikrobiologiczny", "stosowanie_agrolotnicze"
            };
            string[]? useHeaders = null;
            List<Dictionary<string, string>>? uses = null;
            foreach (var sheet in useSheets)
            {
                for (var headerRow = 0; headerRow < Math.Min(sheet.Count, 40); headerRow++)
                {
                    var headers = sheet[headerRow].Select(x => (x ?? "").Trim().TrimStart('\uFEFF')).ToArray();
                    if (!requiredHeaders.All(required => headers.Contains(required, StringComparer.OrdinalIgnoreCase)))
                        continue;
                    if (headers.Where(x => x.Length > 0).GroupBy(x => x, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
                        throw new InvalidDataException("Plik zastosowań MRiRW zawiera powtórzone nagłówki.");
                    useHeaders = headers;
                    uses = new List<Dictionary<string, string>>();
                    for (var rowIndex = headerRow + 1; rowIndex < sheet.Count; rowIndex++)
                    {
                        var row = sheet[rowIndex];
                        if (row.All(string.IsNullOrWhiteSpace)) continue;
                        var record = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        for (var column = 0; column < headers.Length; column++)
                            if (!string.IsNullOrWhiteSpace(headers[column]))
                                record[headers[column]] = column < row.Count ? row[column] : "";
                        if (record.TryGetValue("nazwa", out var product) && !string.IsNullOrWhiteSpace(product)
                            && record.TryGetValue("uprawa", out var crop) && !string.IsNullOrWhiteSpace(crop)
                            && record.TryGetValue("agrofag", out var target) && !string.IsNullOrWhiteSpace(target))
                            uses.Add(record);
                    }
                    break;
                }
                if (uses is not null) break;
            }
            if (uses is null || uses.Count < 100)
                throw new InvalidDataException("Nie znaleziono kompletnego arkusza zastosowań MRiRW lub zawiera on zbyt mało rekordów ("
                    + (uses?.Count ?? 0) + "). Poprzedni indeks pozostawiono bez zmian.");

            // WinForms autocomplete combines names from BOTH official sources:
            // the authorization register and the use-search export. The latter
            // contains products omitted from the authorization workbook.
            var distinctNames = registerNames
                .Concat(uses.Select(record => record.TryGetValue("nazwa", out var name) ? name : ""))
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();

            var retrieved = DateTimeOffset.UtcNow;
            WriteJsonAtomically(Path.Combine(_root, "product-index.json"), distinctNames);
            WriteJsonAtomically(Path.Combine(_root, "use-index.json"), new
            {
                source = usePage, retrievedAt = retrieved, headers = useHeaders, records = uses
            });
            WriteJsonAtomically(Path.Combine(_root, "mrirw-catalog-source.json"), new
            {
                registerSource = registerPage, registerDownload = registerUrl,
                registerSha256 = AgroChemDataSources.CalculateSha256(registerBytes),
                useSource = usePage, useDownload = useUrl,
                useSha256 = AgroChemDataSources.CalculateSha256(useBytes),
                retrievedAt = retrieved, registerProducts = distinctNames.Length, useRecords = uses.Count
            });
            return JsonSerializer.Serialize(new
            {
                success = true, registeredProducts = distinctNames.Length,
                useRecords = uses.Count, retrievedAt = retrieved
            }, JsonOptions);
        }
        catch (Exception ex)
        {
            return Error("Nie udało się pobrać kompletnego katalogu MRiRW: " + ex.Message
                + ". Poprzedni katalog pozostawiono bez zmian.");
        }
    }

    private static string NormalizeMriRwHeader(string value)
    {
        var builder = new StringBuilder();
        foreach (var character in (value ?? "").Normalize(NormalizationForm.FormD))
        {
            var category = System.Globalization.CharUnicodeInfo.GetUnicodeCategory(character);
            if (category is System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.Format)
                continue;
            if (char.IsLetterOrDigit(character)) builder.Append(char.ToLowerInvariant(character));
        }
        return builder.ToString();
    }

    private static List<List<List<string>>> ReadWorksheets(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
        if (archive.Entries.Count > 256) throw new InvalidDataException("Skoroszyt ma zbyt wiele elementów ZIP.");
        long expanded = 0;
        foreach (var entry in archive.Entries)
        {
            expanded += entry.Length;
            if (entry.Length > 20L * 1024 * 1024 || expanded > 30L * 1024 * 1024)
                throw new InvalidDataException("Skoroszyt przekracza bezpieczny limit rozmiaru.");
        }
        XNamespace main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        XNamespace rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        XNamespace packageRel = "http://schemas.openxmlformats.org/package/2006/relationships";
        var workbookEntry = archive.GetEntry("xl/workbook.xml")
            ?? throw new InvalidDataException("Brak xl/workbook.xml.");
        var relsEntry = archive.GetEntry("xl/_rels/workbook.xml.rels")
            ?? throw new InvalidDataException("Brak relacji skoroszytu XLSX.");
        XDocument LoadXml(ZipArchiveEntry entry)
        {
            using var input = entry.Open();
            using var reader = System.Xml.XmlReader.Create(input, new System.Xml.XmlReaderSettings
            {
                DtdProcessing = System.Xml.DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 20_000_000
            });
            return XDocument.Load(reader);
        }
        var workbook = LoadXml(workbookEntry);
        var relationships = LoadXml(relsEntry);
        var targets = relationships.Root?.Elements(packageRel + "Relationship")
            .Where(x => x.Attribute("Id") is not null)
            .ToDictionary(x => (string)x.Attribute("Id")!, x => (string?)x.Attribute("Target") ?? "",
                StringComparer.Ordinal) ?? new Dictionary<string, string>();
        var shared = new List<string>();
        var sharedEntry = archive.GetEntry("xl/sharedStrings.xml");
        if (sharedEntry is not null)
            shared = LoadXml(sharedEntry).Descendants(main + "si")
                .Select(si => string.Concat(si.Descendants(main + "t").Select(t => t.Value))).ToList();

        var result = new List<List<List<string>>>();
        foreach (var sheet in workbook.Descendants(main + "sheet"))
        {
            var relId = (string?)sheet.Attribute(rel + "id");
            if (relId is null || !targets.TryGetValue(relId, out var target))
                continue;
            var normalized = target.Replace('\\', '/').TrimStart('/');
            var sheetPath = normalized.StartsWith("xl/", StringComparison.Ordinal) ? normalized : "xl/" + normalized;
            var entry = archive.GetEntry(sheetPath);
            if (entry is null) continue;
            var sheetDoc = LoadXml(entry);
            var rows = new List<List<string>>();
            foreach (var row in sheetDoc.Descendants(main + "sheetData").Elements(main + "row").Take(100_000))
            {
                var cells = new SortedDictionary<int, string>();
                foreach (var cell in row.Elements(main + "c"))
                {
                    var reference = (string?)cell.Attribute("r") ?? "";
                    var column = 0;
                    foreach (var ch in reference.TakeWhile(char.IsLetter))
                        column = column * 26 + char.ToUpperInvariant(ch) - 'A' + 1;
                    if (column <= 0 || column > 64) continue;
                    var value = (string?)cell.Element(main + "v") ?? "";
                    var type = (string?)cell.Attribute("t");
                    if (type == "inlineStr")
                        value = string.Concat(cell.Descendants(main + "t").Select(t => t.Value));
                    else if (type == "s" && int.TryParse(value, out var index) && index >= 0 && index < shared.Count)
                        value = shared[index];
                    cells[column - 1] = value;
                }
                if (cells.Count == 0) { rows.Add(new List<string>()); continue; }
                rows.Add(Enumerable.Range(0, cells.Keys.Max() + 1)
                    .Select(i => cells.TryGetValue(i, out var value) ? value : "").ToList());
            }
            result.Add(rows);
        }
        if (result.Count == 0) throw new InvalidDataException("XLSX nie zawiera odczytywalnych arkuszy.");
        return result;
    }

    private static string FindXlsxAttachment(string pageUrl, string fileHint)
    {
        using var page = GetWithRetry(pageUrl);
        var html = WebUtility.HtmlDecode(page.Content.ReadAsStringAsync().GetAwaiter().GetResult());
        var normalizedHint = NormalizeMriRwHeader(fileHint);
        foreach (Match anchor in Regex.Matches(html, "<a\\b(?<attrs>[^>]*)>(?<body>.*?)</a>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant))
        {
            var attrs = anchor.Groups["attrs"].Value;
            var hrefMatch = Regex.Match(attrs, @"\bhref\s*=\s*[""'](?<url>[^""']+)[""']",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!hrefMatch.Success) continue;
            var href = WebUtility.HtmlDecode(hrefMatch.Groups["url"].Value).Trim();
            var label = WebUtility.HtmlDecode(Regex.Replace(anchor.Groups["body"].Value, "<.*?>", " "))
                .Replace('\u00a0', ' ').Trim();
            // Gov.pl inserts zero-width format characters into attachment names.
            // Normalize both visible text and href exactly like the WinForms importer.
            var searchable = NormalizeMriRwHeader(label + " " + System.Uri.UnescapeDataString(href));
            if (!searchable.Contains(normalizedHint, StringComparison.Ordinal)
                || !searchable.Contains("xlsx", StringComparison.Ordinal))
                continue;
            if (!System.Uri.TryCreate(new System.Uri(pageUrl), href, out var uri)
                || uri.Scheme != System.Uri.UriSchemeHttps
                || !(uri.Host.Equals("gov.pl", StringComparison.OrdinalIgnoreCase)
                    || uri.Host.EndsWith(".gov.pl", StringComparison.OrdinalIgnoreCase)))
                continue;
            return uri.ToString();
        }
        throw new FileNotFoundException("Nie znaleziono oficjalnego załącznika XLSX (" + fileHint + ") na stronie MRiRW.");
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

    [JavascriptInterface, Export("startDownloadMriRwLabels")]
    public void StartDownloadMriRwLabels()
    {
        _ = Task.Run(() =>
        {
            var result = DownloadMriRwLabels();
            if (_activity is MainActivity main) main.NotifyDownloadFinished("labels", result);
        });
    }

    [JavascriptInterface, Export("startDownloadMriRwCatalog")]
    public void StartDownloadMriRwCatalog()
    {
        _ = Task.Run(() =>
        {
            var result = DownloadMriRwCatalog();
            if (_activity is MainActivity main) main.NotifyDownloadFinished("catalog", result);
        });
    }

    [JavascriptInterface, Export("downloadMriRwLabels")]
    public string DownloadMriRwLabels()
    {
        try
        {
            const string registerUrl = "https://www.gov.pl/web/rolnictwo/rejestr-rodkow-ochrony-roslin";
            const string labelsUrl = "https://www.gov.pl/web/rolnictwo/etykiety-srodkow-ochrony-roslin";
            var candidatePages = new[] { registerUrl, labelsUrl };
            var candidates = new List<(string Url, string Page, string Label)>();

            // The current MRiRW register publishes the bulk file as
            // "etykiety_listopad_2026.zip". Never select a page or a non-ZIP attachment
            // merely because its title contains the word "etykiety".
            foreach (var pageUrl in candidatePages)
            {
                using var page = GetWithRetry(pageUrl);
                var pageHtml = WebUtility.HtmlDecode(page.Content.ReadAsStringAsync().GetAwaiter().GetResult());
                foreach (Match anchor in Regex.Matches(pageHtml, @"<a\b(?<attrs>[^>]*)>(?<body>.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant))
                {
                    var hrefMatch = Regex.Match(anchor.Groups["attrs"].Value, @"\bhref\s*=\s*[""'](?<url>[^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                    if (!hrefMatch.Success) continue;
                    var href = WebUtility.HtmlDecode(hrefMatch.Groups["url"].Value).Replace("\u200b", "").Trim();
                    var label = WebUtility.HtmlDecode(Regex.Replace(anchor.Groups["body"].Value, "<.*?>", " "))
                        .Replace("\u200b", " ").Replace('\u00a0', ' ').Trim();
                    var searchable = System.Uri.UnescapeDataString(label + " " + href);
                    var isLabelArchive = searchable.Contains("etykiet", StringComparison.OrdinalIgnoreCase);
                    var isZip = Regex.IsMatch(searchable, @"\.zip(?:[?#\s""']|$)", RegexOptions.IgnoreCase);
                    if (!isLabelArchive || !isZip) continue;
                    if (!System.Uri.TryCreate(new System.Uri(pageUrl), href, out var absoluteUri)
                        || absoluteUri.Scheme != System.Uri.UriSchemeHttps
                        || !(absoluteUri.Host.Equals("gov.pl", StringComparison.OrdinalIgnoreCase)
                            || absoluteUri.Host.EndsWith(".gov.pl", StringComparison.OrdinalIgnoreCase))) continue;
                    candidates.Add((absoluteUri.ToString(), pageUrl, label));
                }
            }

            var selected = candidates
                .DistinctBy(x => x.Url, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(x => x.Label.Contains(".zip", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(x => x.Label.Contains("etykiet", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(x => x.Url, StringComparer.OrdinalIgnoreCase)
                .Select(x => (x.Url, x.Page))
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
            if (bytes.Length < 4 || bytes[0] != 0x50 || bytes[1] != 0x4B)
                return Error("MRiRW zwróciło stronę lub plik inny niż ZIP (" + bytes.Length + " B). Nie zmieniono poprzednich etykiet.");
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
