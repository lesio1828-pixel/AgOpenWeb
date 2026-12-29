using System.Globalization;
using System.IO;
using System.Text.Json;
using AgOpenWeb.Services;
using System.Text;
using AgOpenWeb.Models.AgroChem;

namespace AgOpenWeb.Services.AgroChem;

/// <summary>
/// Strict importer for the reviewed, normalized AgroChem label CSV format.
/// It deliberately does not convert free-text MRiRW use descriptions into label rules.
/// </summary>
public static class AgroChemLabelCsvImporter
{
    private static readonly string[] RequiredHeaders =
    [
        "AuthorizationNumber", "ProductName", "Crop", "Target", "DoseUnit",
        "MinimumDose", "MaximumDose", "AuthorizationValidFrom", "AuthorizationValidTo",
        "MinimumBbch", "MaximumBbch", "MaximumApplications", "MinimumIntervalDays",
        "PreHarvestIntervalDays", "SourceTitle", "SourceUrl", "SourceRetrievedOn", "LabelVersion"
    ];

    public static AgroChemLabelImportResult Import(Stream input)
    {
        ArgumentNullException.ThrowIfNull(input);
        string csv;
        using (var reader = new StreamReader(input, new UTF8Encoding(false, true), true, 4096, leaveOpen: true))
            csv = reader.ReadToEnd();

        var errors = new List<string>();
        var records = new List<AgroChemLabelUse>();
        List<List<string>> rows;
        try { rows = ParseRows(csv); }
        catch (FormatException ex) { return new(records, [$"Błąd składni CSV: {ex.Message}"]); }
        if (rows.Count == 0) return new(records, ["Plik CSV jest pusty."]);

        var header = rows[0].Select((name, index) => (Name: name.Trim().TrimStart('\uFEFF'), Index: index)).ToArray();
        if (header.Any(x => string.IsNullOrWhiteSpace(x.Name)))
            return new(records, ["Nagłówek zawiera pustą nazwę kolumny."]);
        var duplicate = header.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToArray();
        if (duplicate.Length > 0) return new(records, ["Powtórzone kolumny: " + string.Join(", ", duplicate)]);
        var map = header.ToDictionary(x => x.Name, x => x.Index, StringComparer.OrdinalIgnoreCase);
        var missing = RequiredHeaders.Where(x => !map.ContainsKey(x)).ToArray();
        if (missing.Length > 0) return new(records, ["Brak wymaganych kolumn: " + string.Join(", ", missing)]);

        for (var i = 1; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.All(string.IsNullOrWhiteSpace)) continue;
            try
            {
                string Get(string name) => map[name] < row.Count ? row[map[name]].Trim() : "";
                var use = new AgroChemLabelUse(
                    Required(Get("AuthorizationNumber"), "numer zezwolenia"),
                    Required(Get("ProductName"), "nazwa preparatu"),
                    Required(Get("Crop"), "uprawa"),
                    Required(Get("Target"), "agrofag/cel"),
                    Required(Get("DoseUnit"), "jednostka dawki"),
                    Decimal(Get("MinimumDose")), Decimal(Get("MaximumDose")),
                    Date(Get("AuthorizationValidFrom")), Date(Get("AuthorizationValidTo")),
                    Integer(Get("MinimumBbch")), Integer(Get("MaximumBbch")),
                    Integer(Get("MaximumApplications")), Integer(Get("MinimumIntervalDays")),
                    Integer(Get("PreHarvestIntervalDays")),
                    Required(Get("SourceTitle"), "tytuł źródła"),
                    Required(Get("SourceUrl"), "adres źródła"),
                    Date(Get("SourceRetrievedOn")),
                    Required(Get("LabelVersion"), "wersja etykiety"));
                Validate(use);
                records.Add(use);
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException)
            {
                errors.Add($"Wiersz {i + 1}: {ex.Message}");
            }
        }
        if (records.Count == 0 && errors.Count == 0) errors.Add("Plik nie zawiera rekordów.");
        return new(records, errors);
    }

    private static string Required(string value, string name) =>
        string.IsNullOrWhiteSpace(value) ? throw new FormatException($"Brak pola: {name}.") : value;

    private static decimal Decimal(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new FormatException("Brak wartości dawki.");
        var normalized = value.Trim().Replace(',', '.');
        if (!decimal.TryParse(normalized, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var result))
            throw new FormatException($"Nieprawidłowa liczba: {value}");
        return result;
    }

    private static int Integer(string value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)
            ? result : throw new FormatException($"Nieprawidłowa liczba całkowita: {value}");

    private static DateOnly Date(string value) =>
        DateOnly.TryParseExact(value, ["yyyy-MM-dd", "dd.MM.yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var result)
            ? result : throw new FormatException($"Nieprawidłowa data: {value}");

    private static void Validate(AgroChemLabelUse x)
    {
        if (x.MinimumDose <= 0 || x.MaximumDose < x.MinimumDose) throw new FormatException("Nieprawidłowy zakres dawki.");
        if (x.AuthorizationValidTo < x.AuthorizationValidFrom) throw new FormatException("Nieprawidłowy okres zezwolenia.");
        if (x.MinimumBbch is < 0 or > 99 || x.MaximumBbch is < 0 or > 99 || x.MaximumBbch < x.MinimumBbch)
            throw new FormatException("Nieprawidłowy zakres BBCH.");
        if (x.MaximumApplications < 1 || x.MinimumIntervalDays < 0 || x.PreHarvestIntervalDays < 0)
            throw new FormatException("Nieprawidłowy limit zabiegów, odstęp lub karencja.");
        if (!Uri.TryCreate(x.SourceUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new FormatException("SourceUrl musi być pełnym adresem HTTP/HTTPS.");
    }

    private static List<List<string>> ParseRows(string input)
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
        if (quoted) throw new FormatException("Niezamknięte pole w cudzysłowie.");
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add(row); }
        return rows;
    }
}

/// <summary>Thread-safe, atomically persisted label catalogue.</summary>
public sealed class AgroChemLabelCatalog
{
    private readonly object _gate = new();
    private readonly string _filePath;
    private AgroChemLabelUse[] _records = [];
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public AgroChemLabelCatalog() : this(Path.Combine(AppDataRoot.Documents, "AgroChem", "label-catalog.json")) { }

    public AgroChemLabelCatalog(string filePath)
    {
        _filePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
        if (!File.Exists(_filePath)) return;
        try
        {
            var loaded = JsonSerializer.Deserialize<AgroChemLabelUse[]>(File.ReadAllText(_filePath), JsonOptions);
            if (loaded is not null) _records = loaded;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Keep the catalogue empty rather than silently accepting a damaged file.
        }
    }

    public int Count { get { lock (_gate) return _records.Length; } }
    public IReadOnlyList<AgroChemLabelUse> GetAll() { lock (_gate) return _records.ToArray(); }

    public void Replace(IReadOnlyList<AgroChemLabelUse> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        var next = records.ToArray();
        lock (_gate)
        {
            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var tempPath = _filePath + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(next, JsonOptions), new UTF8Encoding(false));
            if (File.Exists(_filePath)) File.Move(tempPath, _filePath, overwrite: true);
            else File.Move(tempPath, _filePath);
            _records = next;
        }
    }
}

public static class AgroChemLabelValidationService
{
    public static AgroChemLabelValidationResult Validate(
        AgroChemLabelValidationRequest request, AgroChemLabelUse? use)
    {
        ArgumentNullException.ThrowIfNull(request);
        var issues = new List<AgroChemLabelValidationIssue>();
        void Add(string code, string message, bool blocking = true) => issues.Add(new(code, message, blocking));
        bool Same(string a, string b) => !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) &&
            string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
        if (use is null)
        {
            Add("LABEL_NOT_FOUND", "Brak dokładnego rekordu etykiety. Nie potwierdzono dopuszczenia.");
            return new("NOT_VERIFIED", issues, null, null, null, null);
        }
        if (!Same(request.ProductName, use.ProductName)) Add("PRODUCT_MISMATCH", "Nazwa preparatu nie odpowiada rekordowi.");
        if (!Same(request.Crop, use.Crop)) Add("CROP_MISMATCH", "Uprawa nie odpowiada rekordowi.");
        if (!Same(request.Target, use.Target)) Add("TARGET_MISMATCH", "Agrofag/cel nie odpowiada rekordowi.");
        if (!Same(request.DoseUnit, use.DoseUnit) || request.DosePerHa < use.MinimumDose || request.DosePerHa > use.MaximumDose)
            Add("DOSE_OUT_OF_RANGE", $"Dawka musi mieścić się w zakresie {use.MinimumDose}–{use.MaximumDose} {use.DoseUnit}.");
        if (request.ApplicationDate < use.AuthorizationValidFrom || request.ApplicationDate > use.AuthorizationValidTo)
            Add("AUTHORIZATION_DATE", "Data zabiegu jest poza okresem ważności zezwolenia.");
        if (request.Bbch is null || request.Bbch < use.MinimumBbch || request.Bbch > use.MaximumBbch)
            Add("BBCH_OUT_OF_RANGE", "Faza BBCH nie mieści się w zakresie etykiety lub nie została podana.");
        // Entries dated after this treatment are not previous applications. They may
        // exist when an operator enters older treatments after newer ones.
        var previous = (request.PreviousApplications ?? [])
            .Where(date => date <= request.ApplicationDate)
            .Distinct()
            .ToArray();
        if (!request.ApplicationHistoryComplete)
            Add("HISTORY_INCOMPLETE", "Nie potwierdzono kompletności historii zabiegów na działce; limit i odstępy pozostają niesprawdzone.");
        if (previous.Length + 1 > use.MaximumApplications) Add("APPLICATION_LIMIT", "Przekroczono maksymalną liczbę zabiegów.");
        if (previous.Length > 0 && request.ApplicationDate < previous.Max().AddDays(use.MinimumIntervalDays))
            Add("INTERVAL", "Nie zachowano minimalnego odstępu między zabiegami.");
        if (request.PlannedHarvestDate is null)
            Add("HARVEST_DATE_MISSING",
                $"Nie podano daty zbioru. Karencja wynosi {use.PreHarvestIntervalDays} dni; najwcześniejszy bezpieczny zbiór: {request.ApplicationDate.AddDays(use.PreHarvestIntervalDays):yyyy-MM-dd}.",
                blocking: false);
        else if (request.PlannedHarvestDate.Value < request.ApplicationDate.AddDays(use.PreHarvestIntervalDays))
            Add("PRE_HARVEST_INTERVAL", "Planowany zbiór przypada przed upływem okresu karencji.");
        var hasBlockingIssues = issues.Any(x => x.IsBlocking);
        var status = hasBlockingIssues ? "NOT_VERIFIED"
            : issues.Count > 0 ? "PARTIALLY_VERIFIED"
            : "RULES_MATCH_LABEL_DATA";
        return new(status, issues,
            use.SourceTitle, use.SourceUrl, use.SourceRetrievedOn, use.LabelVersion);
    }
}
