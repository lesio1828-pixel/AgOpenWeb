using System.Globalization;
using System.Text;
using AgOpenWeb.Services;

namespace AgOpenWeb.Services.AgroChem;

/// <summary>Extracts product names from the official MRiRW authorization register; names alone do not authorize a use.</summary>
public static class AgroChemMrirwRegisterImporter
{
    public static IReadOnlyList<string> ImportXlsx(Stream input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var inspection = AgroChemXlsxInspector.Inspect(input, maxRows: 100_000, maxColumns: 64);
        foreach (var sheet in inspection.Sheets)
        {
            var headerRow = -1;
            var nameColumn = -1;
            for (var row = 0; row < Math.Min(sheet.Rows.Count, 40); row++)
            {
                for (var column = 0; column < sheet.Rows[row].Count; column++)
                {
                    var header = NormalizeHeader(sheet.Rows[row][column]);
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

            var names = new List<string>();
            for (var row = headerRow + 1; row < sheet.Rows.Count; row++)
            {
                if (nameColumn >= sheet.Rows[row].Count) continue;
                var value = (sheet.Rows[row][nameColumn] ?? "").Trim();
                if (value.Length == 0) continue;
                var normalized = NormalizeHeader(value);
                if (normalized.Contains("nazwa", StringComparison.Ordinal)
                    && normalized.Contains("srod", StringComparison.Ordinal))
                    continue;
                names.Add(value);
            }
            var distinct = names.Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.CurrentCultureIgnoreCase).ToArray();
            if (distinct.Length > 0) return distinct;
        }
        throw new InvalidDataException("Nie znaleziono kolumny z nazwami środków w oficjalnym rejestrze MRiRW.");
    }

    private static string NormalizeHeader(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var builder = new StringBuilder();
        foreach (var character in value.Normalize(NormalizationForm.FormD))
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(character);
            if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.Format) continue;
            if (char.IsLetterOrDigit(character)) builder.Append(char.ToLowerInvariant(character));
        }
        return builder.ToString();
    }
}
