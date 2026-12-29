using System.Security.Cryptography;

namespace AgOpenWeb.Services.AgroChem;

/// <summary>Official Polish plant-protection sources. Landing pages are not themselves a complete label.</summary>
public sealed record AgroChemDataSource(string Name, string Url, string Purpose, string UpdatePolicy);

/// <summary>
/// Provenance retained for each downloaded source package. PublicationLabel stores the text shown
/// by the authority when an exact publication date is not available (for example, "listopad 2026").
/// </summary>
public sealed record AgroChemSourceFileMetadata(
    string SourceKey,
    string SourceName,
    string SourceUrl,
    string OriginalFileName,
    DateOnly? PublicationDate,
    string? PublicationLabel,
    DateTimeOffset RetrievedAt,
    long SizeBytes,
    string Sha256)
{
    public bool HasCompleteMetadata =>
        !string.IsNullOrWhiteSpace(OriginalFileName)
        && (PublicationDate.HasValue || !string.IsNullOrWhiteSpace(PublicationLabel))
        && RetrievedAt != default
        && AgroChemDataSources.IsSha256(Sha256);
}

public static class AgroChemDataSources
{
    private static readonly IReadOnlyList<AgroChemDataSource> Sources =
    [
        new("MRiRW – Rejestr środków ochrony roślin",
            "https://www.gov.pl/web/rolnictwo/rejestr-rodkow-ochrony-roslin",
            "Status zezwoleń, terminy ważności, decyzje i wykaz preparatów.",
            "MRiRW deklaruje aktualizację rejestru co trzy miesiące. Zachowuj datę publikacji konkretnego pliku."),
        new("MRiRW – Wyszukiwarka zastosowań",
            "https://www.gov.pl/web/rolnictwo/wyszukiwarka-srodkow-ochrony-roslin.",
            "Powiązanie preparatu z uprawą, agrofagiem i konkretnym zastosowaniem.",
            "Wyniki należy weryfikować z rejestrem i właściwą etykietą. Sama nazwa produktu nie oznacza zatwierdzonego zastosowania."),
        new("MRiRW – Etykiety, zezwolenia i decyzje",
            "https://www.gov.pl/web/rolnictwo/etykiety-srodkow-ochrony-roslin",
            "Warunki stosowania: dawki, terminy, BBCH, karencja, prewencja i ograniczenia.",
            "Przed zatwierdzeniem zabiegu sprawdź najnowszą etykietę właściwą dla daty zabiegu.")
    ];

    public static IReadOnlyList<AgroChemDataSource> OfficialPolishSources => Sources;

    public static bool HasCompleteImportMetadata(
        string? originalFileName,
        DateOnly? publicationDate,
        string? publicationLabel,
        DateTimeOffset? retrievedOn,
        string? sha256)
    {
        return !string.IsNullOrWhiteSpace(originalFileName)
            && (publicationDate.HasValue || !string.IsNullOrWhiteSpace(publicationLabel))
            && retrievedOn.HasValue
            && IsSha256(sha256);
    }

    public static string CalculateSha256(ReadOnlySpan<byte> content) =>
        Convert.ToHexString(SHA256.HashData(content));

    public static bool IsSha256(string? value)
    {
        if (value is not { Length: 64 }) return false;
        foreach (var character in value)
            if (!Uri.IsHexDigit(character)) return false;
        return true;
    }
}
