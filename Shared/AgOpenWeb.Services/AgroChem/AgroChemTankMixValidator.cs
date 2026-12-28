using AgOpenWeb.Models.AgroChem;

namespace AgOpenWeb.Services.AgroChem;

/// <summary>
/// Conservative tank-mix assessment. Individual product authorizations are not
/// evidence that a particular combination is permitted.
/// </summary>
public static class AgroChemTankMixValidator
{
    public static AgroChemTankMixResult Validate(AgroChemTankMixRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var products = request.Products ?? Array.Empty<AgroChemTankMixProduct>();
        if (products.Count < 2)
            return new("NOT_APPLICABLE",
                "Do kontroli mieszaniny potrzebne są co najmniej dwa preparaty.", null);

        if (products.Any(x => string.IsNullOrWhiteSpace(x.ProductName)))
            return new("NOT_VERIFIED",
                "Każdy preparat musi mieć podaną nazwę. Nie potwierdzono zgodności mieszaniny.", null);

        if (string.IsNullOrWhiteSpace(request.CombinationEvidenceSource) || !request.EvidenceReviewedByOperator)
            return new("NOT_VERIFIED",
                "Brak zweryfikowanego źródła dotyczącego dokładnie tej kombinacji preparatów. Nie można potwierdzić zgodności mieszaniny.", null);

        return new("EVIDENCE_RECORDED_REQUIRES_LABEL_CHECK",
            "Zapisano źródło dotyczące kombinacji. Nadal sprawdź etykiety wszystkich preparatów, warunki mieszania, kolejność dodawania i ograniczenia.",
            request.CombinationEvidenceSource.Trim());
    }
}

public sealed record AgroChemTankMixProduct(string ProductName, string? AuthorizationNumber = null);

public sealed record AgroChemTankMixRequest(
    IReadOnlyList<AgroChemTankMixProduct> Products,
    string? CombinationEvidenceSource = null,
    bool EvidenceReviewedByOperator = false);

public sealed record AgroChemTankMixResult(
    string Status,
    string Message,
    string? EvidenceSource);
