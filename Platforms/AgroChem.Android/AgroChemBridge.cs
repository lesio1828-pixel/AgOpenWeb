using System.Text;
using System.Text.Json;
using Android.Webkit;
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

    public AgroChemBridge(string appDataPath)
    {
        var root = Path.Combine(appDataPath, "AgroChem");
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

    private static string Error(string message) => JsonSerializer.Serialize(new { success = false, error = message }, JsonOptions);
}
