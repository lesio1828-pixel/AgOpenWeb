namespace AgOpenWeb.Models.AgroChem;

/// <summary>Input for calculating a planned plant-protection treatment. Label compliance is not inferred.</summary>
public sealed record AgroChemTreatmentDraft(
    string Crop,
    string Product,
    string Target,
    int? Bbch,
    decimal AreaHa,
    decimal DosePerHa,
    string DoseUnit,
    decimal WaterPerHa,
    decimal EffectiveSprayWidthMetres = 24m);

/// <summary>Calculated quantities for a planned treatment.</summary>
public sealed record AgroChemTreatmentCalculation(
    decimal AreaHa,
    decimal DosePerHa,
    string DoseUnit,
    decimal TotalProduct,
    decimal WaterPerHa,
    decimal TotalWaterLitres,
    decimal EffectiveSprayWidthMetres);

/// <summary>One sampled vehicle position in the field-local AgOpenWeb metre grid; not a liquid-flow sensor.</summary>
public sealed record AgroChemGpsTrackPoint(double Easting, double Northing, bool StartsNewSegment = false);

/// <summary>Persistable treatment record. LabelVerification defaults to NOT_VERIFIED.</summary>
public sealed record AgroChemTreatmentRecord(
    DateTimeOffset AppliedAt,
    string FieldName,
    IReadOnlyList<string> GeoportalParcelIds,
    string Crop,
    string Product,
    string Target,
    int? Bbch,
    decimal AreaHa,
    decimal DosePerHa,
    string DoseUnit,
    decimal WaterPerHa,
    decimal TotalProduct,
    decimal TotalWaterLitres,
    decimal EffectiveSprayWidthMetres,
    string AreaMeasurementMethod,
    string LabelVerification = "NOT_VERIFIED",
    bool ApplicationHistoryComplete = false,
    IReadOnlyList<DateOnly>? AdditionalPreviousApplications = null,
    // Unique area added to AgOpenWeb coverage while the operator marked the spray as active.
    decimal? CoverageAreaSqM = null,
    decimal? CoverageAreaHa = null,
    DateTimeOffset? CoverageStartedAt = null,
    DateTimeOffset? CoverageEndedAt = null,
    string? CoverageMeasurementMethod = null,
    IReadOnlyList<AgroChemGpsTrackPoint>? CoverageTrackPoints = null,
    bool CoverageTrackPointsTruncated = false);
