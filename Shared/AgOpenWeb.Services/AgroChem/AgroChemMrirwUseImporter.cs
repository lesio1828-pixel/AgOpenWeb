using System.Globalization;
using System.Text;
using System.Text.Json;
using AgOpenWeb.Services;

namespace AgOpenWeb.Services.AgroChem;

/// <summary>
/// Imports the public MRiRW use-search XLSX as reference records only.
/// These records are never converted into label rules or used to approve treatments.
/// </summary>
public sealed record AgroChemMrirwUseRecord(
    string ProductName, string AuthorizationNumber, DateOnly? AuthorizationExpiry,
    DateOnly? SaleEndDate, DateOnly? UseEndDate, string ProductType, string ActiveSubstance,
    string Crop, string Target, string DoseText, string TimingText, string CropGroup,
    string MinorUse, string ApplicationMethod, string TankMixText, string UserType,
    string Microbial, string AerialUse, DateOnly SourceRetrievedOn, string SourceUrl);

public sealed record AgroChemMrirwImportResult(
    IReadOnlyList<AgroChemMrirwUseRecord> Records, IReadOnlyList<string> Errors);

public static class AgroChemMrirwUseImporter
{
    public const string SourceUrl = "https://www.gov.pl/web/rolnictwo/wyszukiwarka-srodkow-ochrony-roslin---zastosowanie";
    private static readonly string[] RequiredHeaders =
    [
        "nazwa", "NrZezw", "TerminZezw", "TerminDoSprzedazy", "TerminDoStosowania",
        "Rodzaj", "Substancja_czynna", "uprawa", "agrofag", "dawka", "termin",
        "nazwa_grupy", "maloobszarowe", "metody_stosowania", "laczne_stosowanie",
        "zastosowanie/uzytkownik", "srodek_mikrobiologiczny", "stosowanie_agrolotnicze"
    ];

    public static AgroChemMrirwImportResult ImportXlsx(Stream input, DateOnly retrievedOn)
    {
        ArgumentNullException.ThrowIfNull(input);
        // Inspector bounds the archive to 30 MB expanded, 256 entries and 20 MB/XML part.
        // Import is additionally capped at 100,000 rows and 64 columns.
        var inspected = AgroChemXlsxInspector.Inspect(input, maxRows: 100_000, maxColumns: 64);
        var errors = new List<string>();
        var records = new List<AgroChemMrirwUseRecord>();
        var found = false;
        foreach (var sheet in inspected.Sheets)
        {
            for (var headerRow = 0; headerRow < Math.Min(sheet.Rows.Count, 40); headerRow++)
            {
                var headers = sheet.Rows[headerRow].Select((value, index) =>
                    (Name: (value ?? "").Trim().TrimStart('\uFEFF'), Index: index)).ToArray();
                var map = headers.Where(x => x.Name.Length > 0)
                    .GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Count() == 1 ? g.First().Index : -1,
                        StringComparer.OrdinalIgnoreCase);
                if (!RequiredHeaders.All(map.ContainsKey)) continue;
                if (map.Values.Any(x => x < 0))
                {
                    errors.Add("Arkusz zawiera powtórzone wymagane nagłówki.");
                    return new(records, errors);
                }
                found = true;
                for (var rowIndex = headerRow + 1; rowIndex < sheet.Rows.Count; rowIndex++)
                {
                    var row = sheet.Rows[rowIndex];
                    string Get(string name) => map[name] < row.Count ? (row[map[name]] ?? "").Trim() : "";
                    if (row.All(string.IsNullOrWhiteSpace)) continue;
                    try
                    {
                        var product = Get("nazwa");
                        var authorization = Get("NrZezw");
                        var crop = Get("uprawa");
                        var target = Get("agrofag");
                        if (product.Length == 0 || authorization.Length == 0 || crop.Length == 0 || target.Length == 0)
                            throw new FormatException("Brak nazwy środka, numeru zezwolenia, uprawy lub agrofaga.");
                        records.Add(new(product, authorization,
                            ParseDate(Get("TerminZezw")), ParseDate(Get("TerminDoSprzedazy")),
                            ParseDate(Get("TerminDoStosowania")), Get("Rodzaj"), Get("Substancja_czynna"),
                            crop, target, Get("dawka"), Get("termin"), Get("nazwa_grupy"),
                            Get("maloobszarowe"), Get("metody_stosowania"), Get("laczne_stosowanie"),
                            Get("zastosowanie/uzytkownik"), Get("srodek_mikrobiologiczny"),
                            Get("stosowanie_agrolotnicze"), retrievedOn, SourceUrl));
                    }
                    catch (FormatException ex) { errors.Add($"Wiersz {rowIndex + 1}: {ex.Message}"); }
                }
                break;
            }
            if (found) break;
        }
        if (!found) errors.Add("Nie znaleziono arkusza z kompletem 18 wymaganych kolumn eksportu zastosowań MRiRW.");
        if (records.Count == 0 && errors.Count == 0) errors.Add("Eksport MRiRW nie zawiera rekordów.");
        if (inspected.Errors.Count > 0) errors.AddRange(inspected.Errors);
        return new(records, errors);
    }

    public static AgroChemMrirwImportResult ImportCsv(Stream input, DateOnly retrievedOn)
    {
        ArgumentNullException.ThrowIfNull(input);
        string csv;
        using (var reader = new StreamReader(input, new UTF8Encoding(false, true), true, 4096, leaveOpen: true))
            csv = reader.ReadToEnd();
        List<List<string>> rows;
        try { rows = ParseCsvRows(csv); }
        catch (FormatException ex) { return new([], ["Błąd składni CSV MRiRW: " + ex.Message]); }
        if (rows.Count == 0) return new([], ["Plik CSV MRiRW jest pusty."]);
        var headers = rows[0].Select((name, index) => (Name: name.Trim().TrimStart('\uFEFF'), Index: index)).ToArray();
        if (headers.Any(x => x.Name.Length == 0)) return new([], ["Eksport MRiRW zawiera pustą nazwę kolumny."]);
        if (headers.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
            return new([], ["Eksport MRiRW zawiera powtórzone kolumny."]);
        var map = headers.ToDictionary(x => x.Name, x => x.Index, StringComparer.OrdinalIgnoreCase);
        var missing = RequiredHeaders.Where(x => !map.ContainsKey(x)).ToArray();
        if (missing.Length > 0) return new([], ["To nie jest rozpoznany eksport zastosowań MRiRW. Brak kolumn: " + string.Join(", ", missing)]);
        var records = new List<AgroChemMrirwUseRecord>();
        var errors = new List<string>();
        for (var i = 1; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.All(string.IsNullOrWhiteSpace)) continue;
            string Get(string name) => map[name] < row.Count ? row[map[name]].Trim() : "";
            try
            {
                var product = Get("nazwa"); var authorization = Get("NrZezw");
                var crop = Get("uprawa"); var target = Get("agrofag");
                if (product.Length == 0 || authorization.Length == 0 || crop.Length == 0 || target.Length == 0)
                    throw new FormatException("Brak nazwy środka, numeru zezwolenia, uprawy lub agrofaga.");
                records.Add(new(product, authorization, ParseDate(Get("TerminZezw")),
                    ParseDate(Get("TerminDoSprzedazy")), ParseDate(Get("TerminDoStosowania")),
                    Get("Rodzaj"), Get("Substancja_czynna"), crop, target, Get("dawka"), Get("termin"),
                    Get("nazwa_grupy"), Get("maloobszarowe"), Get("metody_stosowania"), Get("laczne_stosowanie"),
                    Get("zastosowanie/uzytkownik"), Get("srodek_mikrobiologiczny"),
                    Get("stosowanie_agrolotnicze"), retrievedOn, SourceUrl));
            }
            catch (FormatException ex) { errors.Add($"Wiersz {i + 1}: {ex.Message}"); }
        }
        if (records.Count == 0 && errors.Count == 0) errors.Add("Eksport MRiRW nie zawiera rekordów.");
        return new(records, errors);
    }

    private static List<List<string>> ParseCsvRows(string input)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];
            if (quoted)
            {
                if (ch == '"')
                {
                    if (i + 1 < input.Length && input[i + 1] == '"') { cell.Append('"'); i++; }
                    else quoted = false;
                }
                else cell.Append(ch);
                continue;
            }
            if (ch == '"' && cell.Length == 0) quoted = true;
            else if (ch == ';') { row.Add(cell.ToString()); cell.Clear(); }
            else if (ch is '\r' or '\n')
            {
                if (ch == '\r' && i + 1 < input.Length && input[i + 1] == '\n') i++;
                row.Add(cell.ToString()); cell.Clear(); rows.Add(row); row = [];
            }
            else cell.Append(ch);
        }
        if (quoted) throw new FormatException("Niezamknięte pole tekstowe.");
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add(row); }
        return rows;
    }

    private static DateOnly? ParseDate(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var serial)
            && serial >= 1 && serial <= 100000)
        {
            try { return DateOnly.FromDateTime(DateTime.FromOADate(serial)); }
            catch (ArgumentException) { }
        }
        if (DateOnly.TryParseExact(value, ["dd-MM-yyyy", "dd.MM.yyyy", "yyyy-MM-dd"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)) return parsed;
        throw new FormatException("Nieprawidłowa data: " + value);
    }
}

/// <summary>Separate persistent store for MRiRW use-search references, not label rules.</summary>
public sealed class AgroChemMrirwUseStore
{
    private readonly object _gate = new();
    private readonly string _path;
    private AgroChemMrirwUseRecord[] _records = [];
    private readonly string _registerPath;
    private string[] _registerProductNames = [];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public AgroChemMrirwUseStore() : this(Path.Combine(AppDataRoot.Documents, "AgroChem", "mrirw-use-search.json")) { }
    public AgroChemMrirwUseStore(string path)
    {
        _path = path ?? throw new ArgumentNullException(nameof(path));
        var directory = Path.GetDirectoryName(_path) ?? AppDataRoot.Documents;
        _registerPath = Path.Combine(directory, "mrirw-register-products.json");
        if (File.Exists(path))
        {
            try { _records = JsonSerializer.Deserialize<AgroChemMrirwUseRecord[]>(File.ReadAllText(path), JsonOptions) ?? []; }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { _records = []; }
        }
        if (File.Exists(_registerPath))
        {
            try { _registerProductNames = JsonSerializer.Deserialize<string[]>(File.ReadAllText(_registerPath), JsonOptions) ?? []; }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { _registerProductNames = []; }
        }
    }
    public int Count { get { lock (_gate) return _records.Length; } }
    public IReadOnlyList<string> GetProductNames()
    {
        lock (_gate)
            return _registerProductNames.Concat(_records.Select(x => x.ProductName))
                .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }
    public IReadOnlyList<AgroChemMrirwUseRecord> Search(string? query, int limit = 100)
    {
        var terms = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        lock (_gate)
            return _records.Where(x => terms.All(term =>
                Contains(x.ProductName, term) || Contains(x.AuthorizationNumber, term)
                || Contains(x.ActiveSubstance, term) || Contains(x.Crop, term) || Contains(x.Target, term)
                || Contains(x.DoseText, term) || Contains(x.TimingText, term) || Contains(x.ProductType, term)
                || Contains(x.CropGroup, term) || Contains(x.ApplicationMethod, term)
                || Contains(x.TankMixText, term) || Contains(x.UserType, term)
                || Contains(x.Microbial, term) || Contains(x.AerialUse, term)))
                .Take(Math.Clamp(limit, 1, 200)).ToArray();
    }
    private static bool Contains(string? value, string term) =>
        value?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;
    public void ReplaceRegisterProductNames(IReadOnlyList<string> productNames)
    {
        ArgumentNullException.ThrowIfNull(productNames);
        if (productNames.Count > 100_000) throw new ArgumentException("Przekroczono limit 100 000 nazw środków.");
        var next = productNames.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.CurrentCultureIgnoreCase).ToArray();
        lock (_gate)
        {
            var directory = Path.GetDirectoryName(_registerPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            if (File.Exists(_registerPath) && !string.IsNullOrEmpty(directory))
            {
                var archiveDirectory = Path.Combine(directory, "archive");
                Directory.CreateDirectory(archiveDirectory);
                var archiveName = "mrirw-register-products-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture) + ".json";
                File.Copy(_registerPath, Path.Combine(archiveDirectory, archiveName), overwrite: false);
            }
            var temp = _registerPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(next, JsonOptions), new UTF8Encoding(false));
            if (File.Exists(_registerPath)) File.Move(temp, _registerPath, overwrite: true);
            else File.Move(temp, _registerPath);
            _registerProductNames = next;
        }
    }

    public void Replace(IReadOnlyList<AgroChemMrirwUseRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count > 100_000) throw new ArgumentException("Przekroczono limit 100 000 rekordów.");
        var next = records.ToArray();
        lock (_gate)
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            if (File.Exists(_path) && !string.IsNullOrEmpty(directory))
            {
                var archiveDirectory = Path.Combine(directory, "archive");
                Directory.CreateDirectory(archiveDirectory);
                var archiveName = "mrirw-use-search-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture) + ".json";
                File.Copy(_path, Path.Combine(archiveDirectory, archiveName), overwrite: false);
            }
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(next, JsonOptions), new UTF8Encoding(false));
            if (File.Exists(_path)) File.Move(temp, _path, overwrite: true);
            else File.Move(temp, _path);
            _records = next;
        }
    }
}
