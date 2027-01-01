namespace AgOpenWeb.Models.AgroChem;

/// <summary>A normalized, explicitly reviewed label-use rule with source provenance.</summary>
public sealed record AgroChemLabelUse(
    string AuthorizationNumber,
    string ProductName,
    string Crop,
    string Target,
    string DoseUnit,
    decimal MinimumDose,
    decimal MaximumDose,
    DateOnly AuthorizationValidFrom,
    DateOnly AuthorizationValidTo,
    int MinimumBbch,
    int MaximumBbch,
    int MaximumApplications,
    int MinimumIntervalDays,
    int PreHarvestIntervalDays,
    string SourceTitle,
    string SourceUrl,
    DateOnly SourceRetrievedOn,
    string LabelVersion);

public sealed record AgroChemLabelImportResult(
    IReadOnlyList<AgroChemLabelUse> Records,
    IReadOnlyList<string> Errors);

public sealed record AgroChemLabelValidationRequest(
    string ProductName,
    string Crop,
    string Target,
    string DoseUnit,
    decimal DosePerHa,
    DateOnly ApplicationDate,
    int? Bbch,
    IReadOnlyList<DateOnly> PreviousApplications,
    bool ApplicationHistoryComplete = false,
    DateOnly? PlannedHarvestDate = null);

public sealed record AgroChemLabelValidationIssue(string Code, string Message, bool IsBlocking);

public sealed record AgroChemLabelValidationResult(
    string Status,
    IReadOnlyList<AgroChemLabelValidationIssue> Issues,
    string? SourceTitle,
    string? SourceUrl,
    DateOnly? SourceRetrievedOn,
    string? LabelVersion);
