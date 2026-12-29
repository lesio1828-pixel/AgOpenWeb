using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using AgOpenWeb.Services;

namespace AgOpenWeb.Services.AgroChem;

/// <summary>Downloads the official MRiRW use workbook, authorization register and label ZIP.</summary>
public sealed class AgroChemMrirwAutoSyncService
{
    private const string UsePage = "https://www.gov.pl/web/rolnictwo/wyszukiwarka-srodkow-ochrony-roslin.";
    private const string RegisterPage = "https://www.gov.pl/web/rolnictwo/rejestr-rodkow-ochrony-roslin";
    private const long MaximumDownloadBytes = 150L * 1024 * 1024;
    private static readonly HttpClient Client = CreateClient();
    private readonly AgroChemMrirwUseStore _store;
    private readonly AgroChemLabelArchiveService? _labelArchive;

    public AgroChemMrirwAutoSyncService(
        AgroChemMrirwUseStore store, AgroChemLabelArchiveService? labelArchive = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _labelArchive = labelArchive;
    }

    public async Task<AgroChemMrirwSyncResult> DownloadAndImportAsync(
        IProgress<AgroChemMrirwSyncProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        progress?.Report(new("Łączenie ze stronami MRiRW…"));
        var useHtml = await RetryAsync(() => Client.GetStringAsync(UsePage, cancellationToken), cancellationToken).ConfigureAwait(false);
        var registerHtml = await RetryAsync(() => Client.GetStringAsync(RegisterPage, cancellationToken), cancellationToken).ConfigureAwait(false);

        progress?.Report(new("Odnajduję trzy oficjalne załączniki MRiRW…"));
        var useAttachment = FindAttachment(useHtml, UsePage, ".xlsx", "Rejestr_zastosowanie");
        var registerAttachment = FindAttachment(registerHtml, RegisterPage, ".xlsx", "rejestr_sor");
        var labelsAttachment = FindAttachment(registerHtml, RegisterPage, ".zip", "etykiety");
        var useUri = useAttachment.Url;
        var registerUri = registerAttachment.Url;
        var labelsUri = labelsAttachment.Url;

        // Download sequentially: the official labels archive can exceed 35 MB.
        var useBytes = await DownloadAsync(useUri, "Baza zastosowań MRiRW", progress, cancellationToken).ConfigureAwait(false);
        var registerBytes = await DownloadAsync(registerUri, "Rejestr środków MRiRW", progress, cancellationToken).ConfigureAwait(false);
        var labelsBytes = await DownloadAsync(labelsUri, "Archiwum etykiet i decyzji MRiRW", progress, cancellationToken).ConfigureAwait(false);
        progress?.Report(new("Odczytuję rejestr i zapisuję oryginalne pakiety MRiRW…"));

        var retrievedOn = DateOnly.FromDateTime(DateTime.Now);
        AgroChemMrirwImportResult imported;
        using (var stream = new MemoryStream(useBytes, writable: false))
            imported = AgroChemMrirwUseImporter.ImportXlsx(stream, retrievedOn);
        if (imported.Records.Count == 0 || imported.Errors.Count > 0)
            throw new InvalidDataException("Nie udało się bezpiecznie odczytać bazy zastosowań MRiRW: "
                + string.Join(" | ", imported.Errors.Take(8)));

        IReadOnlyList<string> registerProducts = [];
        string? registerImportError = null;
        try
        {
            using var stream = new MemoryStream(registerBytes, writable: false);
            registerProducts = AgroChemMrirwRegisterImporter.ImportXlsx(stream);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException)
        {
            registerImportError = ex.Message;
        }

        var retrievedAt = DateTimeOffset.Now;
        var sourceFiles = new[]
        {
            CreateSourceMetadata("use-search", "MRiRW – Wyszukiwarka zastosowań", useUri,
                useAttachment.LinkText, useBytes, ExtractPageUpdateDate(useHtml), retrievedAt, "Rejestr_zastosowanie.xlsx"),
            CreateSourceMetadata("register", "MRiRW – Rejestr środków ochrony roślin", registerUri,
                registerAttachment.LinkText, registerBytes, ExtractPageUpdateDate(registerHtml), retrievedAt, "Rejestr_srodkow.xlsx"),
            CreateSourceMetadata("labels", "MRiRW – Etykiety, zezwolenia i decyzje", labelsUri,
                labelsAttachment.LinkText, labelsBytes, ExtractPageUpdateDate(registerHtml), retrievedAt, "Etykiety_zezwolenia_decyzje.zip")
        };

        var directory = Path.Combine(AppDataRoot.Documents, "AgroChem", "MRiRW");
        Directory.CreateDirectory(directory);
        SaveSourceFile(directory, "Rejestr_zastosowanie.xlsx", useBytes);
        SaveSourceFile(directory, "Rejestr_srodkow.xlsx", registerBytes);
        SaveSourceFile(directory, "Etykiety_zezwolenia_decyzje.zip", labelsBytes);

        _store.Replace(imported.Records);
        if (registerProducts.Count > 0)
            _store.ReplaceRegisterProductNames(registerProducts);

        var labelPdfCount = 0;
        var labelTextCount = 0;
        var labelEmptyCount = 0;
        var labelErrorCount = 0;
        long labelTextCharacters = 0;
        string? labelIndexError = null;
        if (_labelArchive is not null)
        {
            try
            {
                progress?.Report(new("Indeksuję tekst oryginalnych etykiet PDF…"));
                using var stream = new MemoryStream(labelsBytes, writable: false);
                var labelResult = _labelArchive.Import(stream);
                labelPdfCount = labelResult.PdfCount;
                labelTextCount = labelResult.TextCount;
                labelEmptyCount = labelResult.EmptyCount;
                labelErrorCount = labelResult.ErrorCount;
                labelTextCharacters = labelResult.TextCharacters;
                if (labelResult.Errors.Count > 0)
                    labelIndexError = string.Join(" | ", labelResult.Errors.Take(5));
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Source files and use/register indexes stay updated even if PDF text extraction fails.
                labelIndexError = ex.Message;
            }
        }
        else labelIndexError = "Indeks PDF nie został uruchomiony; archiwum ZIP zachowano w katalogu MRiRW.";

        var metadata = string.Join(Environment.NewLine,
            "Data pobrania: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            "Źródło zastosowań: " + useUri.AbsoluteUri,
            "Źródło rejestru: " + registerUri.AbsoluteUri,
            "Źródło etykiet i decyzji: " + labelsUri.AbsoluteUri,
            "Rekordy zastosowań: " + imported.Records.Count.ToString(CultureInfo.InvariantCulture),
            "Nazwy środków z rejestru: " + registerProducts.Count.ToString(CultureInfo.InvariantCulture),
            "PDF-y w archiwum: " + labelPdfCount.ToString(CultureInfo.InvariantCulture),
            "PDF-y z tekstem: " + labelTextCount.ToString(CultureInfo.InvariantCulture),
            "Puste/nieczytelne PDF-y: " + labelEmptyCount.ToString(CultureInfo.InvariantCulture),
            "Błędy indeksowania PDF: " + labelErrorCount.ToString(CultureInfo.InvariantCulture),
            "Znaki w indeksie PDF: " + labelTextCharacters.ToString(CultureInfo.InvariantCulture),
            "Rejestr i archiwum etykiet zachowano również w oryginalnej postaci.",
            registerImportError is null ? "" : "Błąd odczytu rejestru: " + registerImportError,
            labelIndexError is null ? "" : "Błąd indeksu etykiet: " + labelIndexError);
        File.WriteAllText(Path.Combine(directory, "aktualizacja.txt"), metadata, new UTF8Encoding(false));
        SaveSourceMetadata(directory, sourceFiles);
        progress?.Report(new("Aktualizacja MRiRW zakończona."));

        return new(imported.Records.Count, registerProducts.Count,
            useBytes.LongLength, registerBytes.LongLength, labelsBytes.LongLength,
            labelPdfCount, labelTextCount, labelEmptyCount, labelErrorCount, labelTextCharacters,
            registerImportError, labelIndexError, retrievedOn,
            useUri.AbsoluteUri, registerUri.AbsoluteUri, labelsUri.AbsoluteUri, sourceFiles);
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AgOpenWeb-AgroChem/1.1");
        return client;
    }

    private static async Task<T> RetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        Exception? last = null;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try { return await operation().ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                last = ex;
                if (attempt < 3)
                    await Task.Delay(TimeSpan.FromSeconds(attempt * 3), cancellationToken).ConfigureAwait(false);
            }
        }
        throw new HttpRequestException("Nie udało się połączyć z oficjalnym serwisem MRiRW po trzech próbach.", last);
    }

    internal static Uri FindWorkbookUrl(string html, string pageUrl) =>
        FindAttachmentUrl(html, pageUrl, ".xlsx", "Rejestr_zastosowanie");

    private sealed record AttachmentInfo(Uri Url, string LinkText);

    internal static Uri FindAttachmentUrl(string html, string pageUrl, string extension, string nameHint) =>
        FindAttachment(html, pageUrl, extension, nameHint).Url;

    private static AttachmentInfo FindAttachment(string html, string pageUrl, string extension, string nameHint)
    {
        ArgumentNullException.ThrowIfNull(html);
        if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out var pageUri))
            throw new ArgumentException("Nieprawidłowy adres strony MRiRW.", nameof(pageUrl));
        var hint = Normalize(nameHint).Replace("_", "", StringComparison.Ordinal);
        var normalizedExtension = Normalize(extension);
        foreach (Match anchor in Regex.Matches(html, "<a\\b(?<attrs>[^>]*)>(?<body>.*?)</a>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant))
        {
            var attrs = anchor.Groups["attrs"].Value;
            var href = Regex.Match(attrs, "\\bhref\\s*=\\s*[\"'](?<url>[^\"']+)[\"']", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!href.Success) continue;
            var body = WebUtility.HtmlDecode(Regex.Replace(anchor.Groups["body"].Value, "<.*?>", " "))
                .Replace('\u00a0', ' ').Trim();
            var decoded = WebUtility.HtmlDecode(href.Groups["url"].Value);
            var searchable = Normalize(body + " " + decoded + " " + attrs).Replace("_", "", StringComparison.Ordinal);
            if (!searchable.Contains(hint, StringComparison.Ordinal)
                || !searchable.Contains(normalizedExtension, StringComparison.Ordinal))
                continue;
            if (Uri.TryCreate(pageUri, decoded, out var uri)
                && uri.Scheme == Uri.UriSchemeHttps
                && (uri.Host.Equals("gov.pl", StringComparison.OrdinalIgnoreCase)
                    || uri.Host.EndsWith(".gov.pl", StringComparison.OrdinalIgnoreCase)))
                return new(uri, body);
        }
        throw new InvalidDataException("Na oficjalnej stronie MRiRW nie znaleziono załącznika „"
            + nameHint + "*." + extension.TrimStart('.') + "”. Strona mogła zmienić nazwę lub sposób publikacji pliku.");
    }

    private static DateOnly? ExtractPageUpdateDate(string html)
    {
        var visible = WebUtility.HtmlDecode(Regex.Replace(html ?? "", "<.*?>", " "));
        var match = Regex.Match(visible,
            @"(?:aktualizacja|update)\s*(?:/\s*update)?\s*[-–:]?\s*(?<date>\d{1,2}\.\d{1,2}\.\d{4})",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success) return null;
        return DateOnly.TryParseExact(match.Groups["date"].Value, "dd.MM.yyyy",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;
    }

    private static AgroChemSourceFileMetadata CreateSourceMetadata(
        string key, string sourceName, Uri sourceUrl, string linkText, byte[] bytes,
        DateOnly? pageUpdateDate, DateTimeOffset retrievedAt, string fallbackFileName)
    {
        var fileMatch = Regex.Match(linkText ?? "", @"(?<file>[^\s<>""']+\.(?:xlsx|zip))",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var originalFileName = fileMatch.Success ? fileMatch.Groups["file"].Value : fallbackFileName;
        var labelDate = Regex.Match(originalFileName, @"(?<date>20\d{6})");
        DateOnly? publicationDate = null;
        if (labelDate.Success && DateOnly.TryParseExact(labelDate.Groups["date"].Value, "yyyyMMdd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateFromName))
            publicationDate = dateFromName;
        var monthYearLabel = ExtractMonthYearLabel(originalFileName);
        if (!publicationDate.HasValue && monthYearLabel is null)
            publicationDate = pageUpdateDate;
        var publicationLabel = publicationDate?.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture)
            ?? monthYearLabel;
        return new(key, sourceName, sourceUrl.AbsoluteUri, originalFileName, publicationDate,
            publicationLabel, retrievedAt, bytes.LongLength, AgroChemDataSources.CalculateSha256(bytes));
    }

    private static string? ExtractMonthYearLabel(string fileName)
    {
        var normalized = Normalize(fileName);
        var match = Regex.Match(normalized,
            @"(?<period>(?:styczen|luty|marzec|kwiecien|maj|czerwiec|lipiec|sierpien|wrzesien|pazdziernik|listopad|grudzien|january|february|march|april|june|july|august|september|october|november|december)[_-]?20\d{2})",
            RegexOptions.CultureInvariant);
        return match.Success ? match.Groups["period"].Value.Replace('_', ' ') : null;
    }

    private static void SaveSourceMetadata(string directory, IReadOnlyList<AgroChemSourceFileMetadata> sourceFiles)
    {
        var path = Path.Combine(directory, "source-metadata.json");
        var archiveDirectory = Path.Combine(directory, "archive");
        Directory.CreateDirectory(archiveDirectory);
        if (File.Exists(path))
        {
            var archived = Path.Combine(archiveDirectory,
                "source-metadata-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture) + ".json");
            File.Copy(path, archived, overwrite: false);
        }
        var temporary = path + ".tmp";
        try
        {
            File.WriteAllText(temporary,
                System.Text.Json.JsonSerializer.Serialize(sourceFiles,
                    new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web) { WriteIndented = true }),
                new UTF8Encoding(false));
            if (File.Exists(path)) File.Move(temporary, path, overwrite: true);
            else File.Move(temporary, path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static string Normalize(string value)
    {
        var builder = new StringBuilder();
        foreach (var character in WebUtility.HtmlDecode(value).Normalize(NormalizationForm.FormD))
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(character);
            if (category is UnicodeCategory.Format or UnicodeCategory.NonSpacingMark || char.IsWhiteSpace(character)) continue;
            if (char.IsLetterOrDigit(character) || character is '_' or '.')
                builder.Append(char.ToLowerInvariant(character));
        }
        return builder.ToString().Normalize(NormalizationForm.FormC);
    }

    private static async Task<byte[]> DownloadAsync(
        Uri uri, string stage, IProgress<AgroChemMrirwSyncProgress>? progress, CancellationToken cancellationToken)
    {
        return await RetryAsync(async () =>
        {
            using var response = await Client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is > MaximumDownloadBytes)
                throw new InvalidDataException("Załącznik MRiRW przekracza limit 150 MB.");
            var total = response.Content.Headers.ContentLength;
            progress?.Report(new(stage, 0, total));
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var output = new MemoryStream();
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (output.Length + read > MaximumDownloadBytes)
                    throw new InvalidDataException("Załącznik MRiRW przekracza limit 150 MB.");
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                progress?.Report(new(stage, output.Length, total));
            }
            var bytes = output.ToArray();
            if (bytes.Length < 4 || bytes[0] != 0x50 || bytes[1] != 0x4b)
                throw new InvalidDataException("Załącznik pobrany z MRiRW nie jest prawidłowym plikiem XLSX/ZIP.");
            return bytes;
        }, cancellationToken).ConfigureAwait(false);
    }

    private static void SaveSourceFile(string directory, string fileName, byte[] bytes)
    {
        var path = Path.Combine(directory, fileName);
        var archiveDirectory = Path.Combine(directory, "archive");
        Directory.CreateDirectory(archiveDirectory);
        if (File.Exists(path))
        {
            var archiveName = Path.GetFileNameWithoutExtension(fileName) + "-"
                + DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture)
                + Path.GetExtension(fileName);
            File.Copy(path, Path.Combine(archiveDirectory, archiveName), overwrite: false);
        }
        var temporary = path + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            if (File.Exists(path)) File.Move(temporary, path, overwrite: true);
            else File.Move(temporary, path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}

public sealed record AgroChemMrirwSyncProgress(string Stage, long BytesReceived = 0, long? TotalBytes = null);

public sealed record AgroChemMrirwSyncResult(
    int ImportedCount, int RegisterProductCount,
    long UseWorkbookBytes, long RegisterWorkbookBytes, long LabelsArchiveBytes,
    int LabelPdfCount, int LabelTextCount, int LabelEmptyCount, int LabelErrorCount, long LabelTextCharacters,
    string? RegisterImportError, string? LabelIndexError, DateOnly RetrievedOn,
    string UseSourceUrl, string RegisterSourceUrl, string LabelsSourceUrl,
    IReadOnlyList<AgroChemSourceFileMetadata> SourceFiles);
