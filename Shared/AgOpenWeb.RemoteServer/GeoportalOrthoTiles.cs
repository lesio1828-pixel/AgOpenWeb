// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;

namespace AgOpenWeb.RemoteServer;

/// <summary>Same-origin proxy for GUGiK's EPSG:3857 WMTS orthophoto tiles.</summary>
internal static class GeoportalOrthoTiles
{
    private const string ServiceUrl = "https://mapy.geoportal.gov.pl/wss/service/PZGIK/ORTO/WMTS/StandardResolution";
    private const int MaxTileBytes = 2 * 1024 * 1024;
    private const int MaxCachedTiles = 600;
    // Use the platform default handler so the embedded host remains portable to iOS too.
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(12) };
    private static readonly ConcurrentDictionary<string, byte[]> Cache = new();

    static GeoportalOrthoTiles() => Http.DefaultRequestHeaders.UserAgent.ParseAdd("AgOpenWeb/GeoportalOrtho");

    internal static bool TryParseKey(string key, out int z, out int x, out int y)
    {
        z = x = y = 0;
        var parts = key.Split('/');
        if (parts.Length != 3
            || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out z)
            || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out x)
            || !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out y)
            || z is < 0 or > 22)
            return false;
        int side = 1 << z;
        return x >= 0 && y >= 0 && x < side && y < side;
    }

    internal static async Task<byte[]?> FetchAsync(int z, int x, int y, CancellationToken ct = default)
    {
        var key = string.Concat(z.ToString(CultureInfo.InvariantCulture), "/",
            x.ToString(CultureInfo.InvariantCulture), "/", y.ToString(CultureInfo.InvariantCulture));
        if (Cache.TryGetValue(key, out var cached)) return cached;

        var uri = new Uri(ServiceUrl
            + "?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0"
            + "&LAYER=ORTOFOTOMAPA&STYLE=default&FORMAT=image/jpeg"
            + "&TILEMATRIXSET=EPSG:3857&TILEMATRIX=EPSG:3857:" + z.ToString(CultureInfo.InvariantCulture)
            + "&TILEROW=" + y.ToString(CultureInfo.InvariantCulture)
            + "&TILECOL=" + x.ToString(CultureInfo.InvariantCulture));

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NotFound) return null;
                if ((int)response.StatusCode is 429 or 500 or 502 or 503 or 504)
                {
                    if (attempt == 0) { await Task.Delay(350, ct).ConfigureAwait(false); continue; }
                }
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is > MaxTileBytes)
                    throw new InvalidOperationException("Geoportal returned an oversized orthophoto tile.");
                var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                if (bytes.Length < 4 || bytes.Length > MaxTileBytes
                    || bytes[0] != 0xFF || bytes[1] != 0xD8)
                    throw new InvalidOperationException("Geoportal returned an invalid JPEG orthophoto tile.");
                Cache[key] = bytes;
                if (Cache.Count > MaxCachedTiles && Cache.Keys.FirstOrDefault() is { } oldest && oldest != key)
                    Cache.TryRemove(oldest, out _);
                return bytes;
            }
            catch (Exception ex) when (attempt == 0 && (ex is HttpRequestException || ex is TaskCanceledException))
            {
                await Task.Delay(350, ct).ConfigureAwait(false);
            }
        }
        throw new HttpRequestException("Geoportal orthophoto tile download failed.");
    }
}
