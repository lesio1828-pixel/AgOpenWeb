// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text;
using System.Xml.Linq;
using AgOpenWeb.Models;

namespace AgOpenWeb.Services.Geoportal;

/// <summary>
/// Small, dependency-free client for the official GUGiK aggregated EGiB WFS.
/// The query is deliberately limited to a small EPSG:2180 box around the live GPS fix;
/// the returned parcel is only a preview until the operator explicitly applies it.
/// </summary>
public static class GeoportalWfsClient
{
    private const string ServiceUrl = "https://mapy.geoportal.gov.pl/wss/service/PZGIK/EGIB/WFS/UslugaZbiorcza";
    private const string FeatureNamespace = "http://mapserver.gis.umn.edu/mapserver";
    private const string GmlNamespace = "http://www.opengis.net/gml/3.2";
    private const double SearchRadiusMetres = 80.0;
    private const int MaxResponseBytes = 8 * 1024 * 1024;

    // Use the platform default handler (including Android/iOS native handlers).
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(25) };

    static GeoportalWfsClient()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("AgOpenWeb/GeoportalBoundary");
    }

    public sealed record ParcelPoint(double E, double N);
    public sealed record ParcelPreview(string Id, IReadOnlyList<ParcelPoint> Points);

    /// <summary>Find the cadastral parcel containing the GPS position and express its ring
    /// in the field's local E/N coordinates. Returns null when no parcel contains the fix.</summary>
    public static async Task<ParcelPreview?> FindContainingParcelAsync(
        double latitude, double longitude, double fieldOriginLatitude, double fieldOriginLongitude,
        CancellationToken cancellationToken = default)
    {
        if (!double.IsFinite(latitude) || !double.IsFinite(longitude)
            || latitude is < 49 or > 55 || longitude is < 14 or > 25
            || !double.IsFinite(fieldOriginLatitude) || !double.IsFinite(fieldOriginLongitude)
            || fieldOriginLatitude is < 49 or > 55 || fieldOriginLongitude is < 14 or > 25)
            throw new ArgumentOutOfRangeException(nameof(latitude), "A valid GPS fix and open field origin in Poland are required.");

        var gps = Polish1992.Forward(latitude, longitude);
        var minE = gps.Easting - SearchRadiusMetres;
        var maxE = gps.Easting + SearchRadiusMetres;
        var minN = gps.Northing - SearchRadiusMetres;
        var maxN = gps.Northing + SearchRadiusMetres;

        // EPSG:2180 uses Northing/Easting axis order in the GML Envelope.
        var filter = string.Format(CultureInfo.InvariantCulture,
            "<fes:Filter xmlns:fes=\"http://www.opengis.net/fes/2.0\" xmlns:gml=\"http://www.opengis.net/gml/3.2\"><fes:BBOX><fes:ValueReference>geom</fes:ValueReference><gml:Envelope srsName=\"EPSG:2180\"><gml:lowerCorner>{0:R} {1:R}</gml:lowerCorner><gml:upperCorner>{2:R} {3:R}</gml:upperCorner></gml:Envelope></fes:BBOX></fes:Filter>",
            minN, minE, maxN, maxE);

        var query = "service=WFS&version=2.0.0&request=GetFeature&typenames=ms%3Adzialki&count=100&propertyName=geom&filter="
            + Uri.EscapeDataString(filter);
        var uri = new Uri(ServiceUrl + "?" + query);

        string xml = await DownloadWithRetryAsync(uri, cancellationToken).ConfigureAwait(false);
        var document = XDocument.Parse(xml, LoadOptions.None);
        if (document.Root?.Name.LocalName is "ExceptionReport" or "ServiceExceptionReport")
            throw new InvalidOperationException("Geoportal WFS zwrócił błąd usługi.");

        // Match the exact field-local projection used by KML/ISO-XML imports and GPS.
        var localPlane = new LocalPlane(new Wgs84(fieldOriginLatitude, fieldOriginLongitude), new SharedFieldProperties());
        foreach (var feature in document.Descendants(XName.Get("dzialki", FeatureNamespace)))
        {
            var geometry = feature.Descendants().FirstOrDefault(e => e.Name.LocalName == "geom");
            if (geometry is null) continue;

            var id = feature.Descendants().FirstOrDefault(e => e.Name.LocalName == "id_dzialki")?.Value?.Trim() ?? "";
            if (string.IsNullOrEmpty(id))
            {
                // The aggregated service's GML response can expose the parcel identifier
                // only through gml:id (e.g. "dzialki.022602_1.0003.59").
                id = feature.Attribute(XName.Get("id", GmlNamespace))?.Value ?? "";
                if (id.StartsWith("dzialki.", StringComparison.Ordinal)) id = id[8..];
            }
            foreach (var polygon in geometry.Descendants().Where(e => e.Name.LocalName == "Polygon"))
            {
                var exterior = polygon.Elements().FirstOrDefault(e => e.Name.LocalName is "exterior" or "outerBoundaryIs");
                if (exterior is null) continue;
                var posList = exterior.Descendants().FirstOrDefault(e => e.Name.LocalName == "posList");
                if (posList is null) continue;

                var ring = ParseEpsg2180Ring(posList.Value, posList.Attribute("srsDimension")?.Value);
                if (ring.Count < 4 || !ContainsPoint(ring, gps.Easting, gps.Northing)) continue;

                // GML rings are normally closed. AgOpenWeb's BoundaryPolygon stores the
                // unique vertices and closes the last→first segment itself.
                if (DistanceSquared(ring[0], ring[^1]) < 0.0001) ring.RemoveAt(ring.Count - 1);
                if (ring.Count < 3) continue;

                var points = ring.Select(p =>
                {
                    var wgs = Polish1992.Inverse(p.Northing, p.Easting);
                    var en = localPlane.ConvertWgs84ToGeoCoord(new Wgs84(wgs.Latitude, wgs.Longitude));
                    return new ParcelPoint(en.Easting, en.Northing);
                }).ToList();
                return new ParcelPreview(id, points);
            }
        }

        return null;
    }

    private static async Task<string> DownloadWithRetryAsync(Uri uri, CancellationToken ct)
    {
        Exception? last = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if ((int)response.StatusCode is 429 or 500 or 502 or 503 or 504)
                {
                    last = new HttpRequestException($"Geoportal WFS HTTP {(int)response.StatusCode}");
                    if (attempt < 2) { await Task.Delay(TimeSpan.FromSeconds(attempt + 1), ct).ConfigureAwait(false); continue; }
                }
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var output = new MemoryStream();
                var buffer = new byte[32 * 1024];
                int read;
                while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    if (output.Length + read > MaxResponseBytes)
                        throw new InvalidOperationException("Odpowiedź Geoportalu przekracza limit 8 MB.");
                    output.Write(buffer, 0, read);
                }
                return Encoding.UTF8.GetString(output.ToArray());
            }
            catch (Exception ex) when (attempt < 2 && (ex is HttpRequestException || ex is TaskCanceledException))
            {
                last = ex;
                await Task.Delay(TimeSpan.FromSeconds(attempt + 1), ct).ConfigureAwait(false);
            }
        }
        throw new HttpRequestException("Nie udało się pobrać działki z Geoportalu po 3 próbach.", last);
    }

    private static List<(double Easting, double Northing)> ParseEpsg2180Ring(string text, string? dimensionText)
    {
        var values = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var dimension = int.TryParse(dimensionText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) && d >= 2 ? d : 2;
        var points = new List<(double Easting, double Northing)>(values.Length / dimension);
        for (int i = 0; i + dimension - 1 < values.Length; i += dimension)
        {
            // Official GUGiK EPSG:2180 GML follows CRS axis order: Northing, then Easting.
            if (!double.TryParse(values[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var northing)
                || !double.TryParse(values[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var easting)
                || !double.IsFinite(easting) || !double.IsFinite(northing)) continue;
            points.Add((easting, northing));
        }
        return points;
    }

    private static bool ContainsPoint(IReadOnlyList<(double Easting, double Northing)> ring, double x, double y)
    {
        bool inside = false;
        for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
        {
            var a = ring[i]; var b = ring[j];
            double de = b.Easting - a.Easting, dn = b.Northing - a.Northing;
            double lengthSquared = de * de + dn * dn;
            if (lengthSquared > 0)
            {
                double along = Math.Clamp(((x - a.Easting) * de + (y - a.Northing) * dn) / lengthSquared, 0, 1);
                double nearestE = a.Easting + along * de, nearestN = a.Northing + along * dn;
                if (DistanceSquared((x, y), (nearestE, nearestN)) <= 0.0625) return true; // within 25 cm of an edge
            }
            if (((a.Northing > y) != (b.Northing > y))
                && x < de * (y - a.Northing) / dn + a.Easting)
                inside = !inside;
        }
        return inside;
    }

    private static double DistanceSquared((double Easting, double Northing) a, (double Easting, double Northing) b)
    {
        var de = a.Easting - b.Easting; var dn = a.Northing - b.Northing;
        return de * de + dn * dn;
    }

    /// <summary>EPSG:2180 (PL-1992), GRS80 / Transverse Mercator, central meridian 19°,
    /// k=0.9993, false easting 500000 m, false northing -5300000 m.</summary>
    private static class Polish1992
    {
        private const double A = 6378137.0;
        private const double InverseFlattening = 298.257222101;
        private const double K0 = 0.9993;
        private const double FalseEasting = 500000.0;
        private const double FalseNorthing = -5300000.0;
        private static readonly double F = 1.0 / InverseFlattening;
        private static readonly double E2 = F * (2.0 - F);
        private static readonly double Ep2 = E2 / (1.0 - E2);
        private static readonly double Lon0 = 19.0 * Math.PI / 180.0;

        internal static (double Easting, double Northing) Forward(double latitude, double longitude)
        {
            double phi = latitude * Math.PI / 180.0, lambda = longitude * Math.PI / 180.0;
            double sin = Math.Sin(phi), cos = Math.Cos(phi), tan = Math.Tan(phi);
            double n = A / Math.Sqrt(1.0 - E2 * sin * sin);
            double t = tan * tan, c = Ep2 * cos * cos, aa = cos * (lambda - Lon0);
            double e4 = E2 * E2, e6 = e4 * E2;
            double m = A * ((1 - E2 / 4 - 3 * e4 / 64 - 5 * e6 / 256) * phi
                - (3 * E2 / 8 + 3 * e4 / 32 + 45 * e6 / 1024) * Math.Sin(2 * phi)
                + (15 * e4 / 256 + 45 * e6 / 1024) * Math.Sin(4 * phi)
                - (35 * e6 / 3072) * Math.Sin(6 * phi));
            double east = FalseEasting + K0 * n * (aa + (1 - t + c) * Math.Pow(aa, 3) / 6
                + (5 - 18 * t + t * t + 72 * c - 58 * Ep2) * Math.Pow(aa, 5) / 120);
            double north = FalseNorthing + K0 * (m + n * tan * (aa * aa / 2
                + (5 - t + 9 * c + 4 * c * c) * Math.Pow(aa, 4) / 24
                + (61 - 58 * t + t * t + 600 * c - 330 * Ep2) * Math.Pow(aa, 6) / 720));
            return (east, north);
        }

        internal static (double Latitude, double Longitude) Inverse(double northing, double easting)
        {
            double x = (easting - FalseEasting) / K0;
            double y = (northing - FalseNorthing) / K0;
            double e4 = E2 * E2, e6 = e4 * E2;
            double m = y;
            double mu = m / (A * (1 - E2 / 4 - 3 * e4 / 64 - 5 * e6 / 256));
            double e1 = (1 - Math.Sqrt(1 - E2)) / (1 + Math.Sqrt(1 - E2));
            double phi1 = mu
                + (3 * e1 / 2 - 27 * Math.Pow(e1, 3) / 32) * Math.Sin(2 * mu)
                + (21 * e1 * e1 / 16 - 55 * Math.Pow(e1, 4) / 32) * Math.Sin(4 * mu)
                + (151 * Math.Pow(e1, 3) / 96) * Math.Sin(6 * mu)
                + (1097 * Math.Pow(e1, 4) / 512) * Math.Sin(8 * mu);
            double sin = Math.Sin(phi1), cos = Math.Cos(phi1), tan = Math.Tan(phi1);
            double n1 = A / Math.Sqrt(1 - E2 * sin * sin);
            double r1 = A * (1 - E2) / Math.Pow(1 - E2 * sin * sin, 1.5);
            double t1 = tan * tan, c1 = Ep2 * cos * cos, d = x / n1;
            double lat = phi1 - (n1 * tan / r1) * (d * d / 2
                - (5 + 3 * t1 + 10 * c1 - 4 * c1 * c1 - 9 * Ep2) * Math.Pow(d, 4) / 24
                + (61 + 90 * t1 + 298 * c1 + 45 * t1 * t1 - 252 * Ep2 - 3 * c1 * c1) * Math.Pow(d, 6) / 720);
            double lon = Lon0 + (d - (1 + 2 * t1 + c1) * Math.Pow(d, 3) / 6
                + (5 - 2 * c1 + 28 * t1 - 3 * c1 * c1 + 8 * Ep2 + 24 * t1 * t1) * Math.Pow(d, 5) / 120) / cos;
            return (lat * 180.0 / Math.PI, lon * 180.0 / Math.PI);
        }
    }
}
