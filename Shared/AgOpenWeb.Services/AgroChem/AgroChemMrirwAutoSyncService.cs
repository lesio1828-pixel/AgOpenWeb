using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace AgOpenWeb.Services.AgroChem;

/// <summary>Downloads the official MRiRW use-search workbook and replaces only the reference-use catalogue.</summary>
public sealed class AgroChemMrirwAutoSyncService
{
    private const string LandingPage = "https://www.gov.pl/web/rolnictwo/wyszukiwarka-srodkow-ochrony-roslin.";
    private const long MaximumDownloadBytes = 25L * 1024 * 1024;
    private static readonly HttpClient Client = CreateClient();
    private readonly AgroChemMrirwUseStore _store;

    public AgroChemMrirwAutoSyncService(AgroChemMrirwUseStore store) =>
        _store = store ?? throw new ArgumentNullException(nameof(store));

    public async Task<AgroChemMrirwSyncResult> DownloadAndImportAsync(CancellationToken cancellationToken = default)
    {
        var html = await RetryAsync(() => Client.GetStringAsync(LandingPage, cancellationToken), cancellationToken);
        var workbookUrl = FindWorkbookUrl(html, LandingPage);
        var bytes = await DownloadAsync(workbookUrl, cancellationToken);
        using var stream = new MemoryStream(bytes, writable: false);
        var retrievedOn = DateOnly.FromDateTime(DateTime.Now);
        var imported = AgroChemMrirwUseImporter.ImportXlsx(stream, retrievedOn);
        if (imported.Records.Count == 0 || imported.Errors.Count > 0)
            throw new InvalidDataException("Pobrano plik MRiRW, ale nie udało się bezpiecznie zaimportować całości: "
                + string.Join(" | ", imported.Errors.Take(8)));
        _store.Replace(imported.Records);
        SaveSourceCopy(bytes);
        return new(imported.Records.Count, bytes.LongLength, retrievedOn, workbookUrl.AbsoluteUri);
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AgOpenWeb-AgroChem/1.0");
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
                if (attempt < 3) await Task.Delay(TimeSpan.FromSeconds(attempt * 2), cancellationToken).ConfigureAwait(false);
            }
        }
        throw new HttpRequestException("Nie udało się połączyć z MRiRW po trzech próbach.", last);
    }

    private static Uri FindWorkbookUrl(string html, string pageUrl)
    {
        var hint = Normalize("Rejestr_zastosowanie");
        var extension = Normalize(".xlsx");
        foreach (Match anchor in Regex.Matches(html, "<a\\b(?<attrs>[^>]*)>(?<body>.*?)</a>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            var attrs = anchor.Groups["attrs"].Value;
            var href = Regex.Match(attrs, "\\bhref\\s*=\\s*[\"'](?<url>[^\"']+)[\"']", RegexOptions.IgnoreCase);
            if (!href.Success) continue;
            var body = WebUtility.HtmlDecode(Regex.Replace(anchor.Groups["body"].Value, "<.*?>", " "));
            var decoded = WebUtility.HtmlDecode(href.Groups["url"].Value);
            if (!Normalize(body + " " + decoded + " " + attrs).Contains(hint, StringComparison.Ordinal)
                || !Normalize(body + " " + decoded + " " + attrs).Contains(extension, StringComparison.Ordinal))
                continue;
            if (Uri.TryCreate(new Uri(pageUrl), decoded, out var uri)
                && uri.Scheme == Uri.UriSchemeHttps
                && (uri.Host.Equals("gov.pl", StringComparison.OrdinalIgnoreCase)
                    || uri.Host.EndsWith(".gov.pl", StringComparison.OrdinalIgnoreCase)))
                return uri;
        }
        throw new InvalidDataException("Na oficjalnej stronie MRiRW nie znaleziono załącznika XLSX „Rejestr_zastosowanie”. Strona mogła zmienić nazwę lub sposób publikacji pliku.");
    }

    private static string Normalize(string value)
    {
        var builder = new StringBuilder();
        foreach (var character in WebUtility.HtmlDecode(value).Normalize(NormalizationForm.FormD))
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(character);
            if (category is UnicodeCategory.Format or UnicodeCategory.NonSpacingMark || char.IsWhiteSpace(character)) continue;
            builder.Append(char.ToLowerInvariant(character));
        }
        return builder.ToString().Normalize(NormalizationForm.FormC);
    }

    private static async Task<byte[]> DownloadAsync(Uri uri, CancellationToken cancellationToken)
    {
        return await RetryAsync(async () =>
        {
            using var response = await Client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is > MaximumDownloadBytes)
                throw new InvalidDataException("Plik MRiRW przekracza limit 25 MB.");
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var output = new MemoryStream();
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (output.Length + read > MaximumDownloadBytes)
                    throw new InvalidDataException("Plik MRiRW przekracza limit 25 MB.");
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
            var bytes = output.ToArray();
            if (bytes.Length < 4 || bytes[0] != 0x50 || bytes[1] != 0x4b)
                throw new InvalidDataException("Załącznik pobrany z MRiRW nie jest prawidłowym plikiem XLSX/ZIP.");
            return bytes;
        }, cancellationToken).ConfigureAwait(false);
    }

    private static void SaveSourceCopy(byte[] bytes)
    {
        var directory = Path.Combine(AppDataRoot.Documents, "AgroChem", "MRiRW");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "Rejestr_zastosowanie.xlsx");
        if (File.Exists(path))
        {
            var archive = Path.Combine(directory, "archive");
            Directory.CreateDirectory(archive);
            var name = "Rejestr_zastosowanie-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture) + ".xlsx";
            File.Copy(path, Path.Combine(archive, name), overwrite: false);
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

public sealed record AgroChemMrirwSyncResult(int ImportedCount, long FileBytes, DateOnly RetrievedOn, string SourceUrl);
