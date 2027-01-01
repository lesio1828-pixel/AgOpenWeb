using AgOpenWeb.Models.AgroChem;

namespace AgOpenWeb.Services.AgroChem;

/// <summary>Calculates treatment quantities only; it does not certify label compliance.</summary>
public static class AgroChemCalculationService
{
    private static readonly HashSet<string> SupportedDoseUnits = new(StringComparer.OrdinalIgnoreCase)
    {
        "l/ha", "kg/ha", "ml/ha", "g/ha"
    };

    public static AgroChemTreatmentCalculation Calculate(AgroChemTreatmentDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (string.IsNullOrWhiteSpace(draft.Crop)) throw new ArgumentException("Crop is required.", nameof(draft));
        if (string.IsNullOrWhiteSpace(draft.Product)) throw new ArgumentException("Product is required.", nameof(draft));
        if (string.IsNullOrWhiteSpace(draft.Target)) throw new ArgumentException("Treatment target is required.", nameof(draft));
        if (draft.Bbch is < 0 or > 99) throw new ArgumentOutOfRangeException(nameof(draft), "BBCH must be between 0 and 99.");
        if (draft.AreaHa <= 0) throw new ArgumentOutOfRangeException(nameof(draft), "Area must be greater than zero.");
        if (draft.DosePerHa <= 0) throw new ArgumentOutOfRangeException(nameof(draft), "Dose must be greater than zero.");
        if (!SupportedDoseUnits.Contains(draft.DoseUnit ?? string.Empty)) throw new ArgumentException("Dose unit must be l/ha, kg/ha, ml/ha or g/ha.", nameof(draft));
        if (draft.WaterPerHa <= 0) throw new ArgumentOutOfRangeException(nameof(draft), "Water volume must be greater than zero.");
        if (draft.EffectiveSprayWidthMetres <= 0) throw new ArgumentOutOfRangeException(nameof(draft), "Effective spray width must be greater than zero.");

        return new AgroChemTreatmentCalculation(
            draft.AreaHa,
            draft.DosePerHa,
            draft.DoseUnit.ToLowerInvariant(),
            checked(draft.AreaHa * draft.DosePerHa),
            draft.WaterPerHa,
            checked(draft.AreaHa * draft.WaterPerHa),
            draft.EffectiveSprayWidthMetres);
    }
}
