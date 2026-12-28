using System.Text;
using System.Text.Json;
using AgOpenWeb.Models.AgroChem;

namespace AgOpenWeb.Services.AgroChem;

/// <summary>Persistent, bounded treatment log. A record is saved only after explicit user action.</summary>
public sealed class AgroChemTreatmentStore
{
    private readonly object _gate = new();
    private readonly string _filePath;
    private AgroChemTreatmentRecord[] _records = [];
    private const int MaximumRecords = 10000;
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public AgroChemTreatmentStore() : this(Path.Combine(AppDataRoot.Documents, "AgroChem", "treatments.json")) { }

    public AgroChemTreatmentStore(string filePath)
    {
        _filePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
        if (!File.Exists(_filePath)) return;
        try
        {
            _records = JsonSerializer.Deserialize<AgroChemTreatmentRecord[]>(File.ReadAllText(_filePath), Options) ?? [];
            if (_records.Length > MaximumRecords) _records = _records.TakeLast(MaximumRecords).ToArray();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _records = [];
        }
    }

    public IReadOnlyList<AgroChemTreatmentRecord> GetAll()
    {
        lock (_gate) return _records.ToArray();
    }

    public IReadOnlyList<DateOnly> GetPreviousApplicationDates(IEnumerable<string> parcelIds, string product, string crop)
    {
        ArgumentNullException.ThrowIfNull(parcelIds);
        var ids = parcelIds.Where(x => !string.IsNullOrWhiteSpace(x)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (ids.Count == 0) return [];
        lock (_gate)
        {
            return _records
                .Where(x => string.Equals(x.Product, product, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(x.Crop, crop, StringComparison.OrdinalIgnoreCase)
                    && x.GeoportalParcelIds.Any(ids.Contains))
                .Select(x => DateOnly.FromDateTime(x.AppliedAt.LocalDateTime))
                .OrderBy(x => x)
                .ToArray();
        }
    }

    public void Add(AgroChemTreatmentRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (string.IsNullOrWhiteSpace(record.FieldName)) throw new ArgumentException("Nazwa pola jest wymagana.");
        if (record.AreaHa <= 0 || record.DosePerHa <= 0 || record.WaterPerHa <= 0)
            throw new ArgumentException("Powierzchnia, dawka i ilość wody muszą być większe od zera.");
        if (record.GeoportalParcelIds is null) throw new ArgumentException("Lista działek jest wymagana.");
        lock (_gate)
        {
            var next = _records.Append(record).TakeLast(MaximumRecords).ToArray();
            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var temp = _filePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(next, Options), new UTF8Encoding(false));
            if (File.Exists(_filePath)) File.Move(temp, _filePath, overwrite: true);
            else File.Move(temp, _filePath);
            _records = next;
        }
    }
}
