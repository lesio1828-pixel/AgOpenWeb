using NtsGeometry = NetTopologySuite.Geometries.Geometry;
using NetTopologySuite.IO;

namespace AgOpenWeb.Services.Geoportal;

/// <summary>Unions selected ULDK parcel geometries, preserving separate parcels as a MultiPolygon.</summary>
public static class GeoportalParcelMerger
{
    private const int MaximumWktCharacters = 5_000_000;

    public static string MergeAdjacentParcels(IEnumerable<string> parcelWkts)
    {
        ArgumentNullException.ThrowIfNull(parcelWkts);
        var reader = new WKTReader();
        NtsGeometry? merged = null;
        var parcelCount = 0;
        var totalWktCharacters = 0;

        foreach (var sourceWkt in parcelWkts)
        {
            if (string.IsNullOrWhiteSpace(sourceWkt)) continue;
            var wkt = sourceWkt.Trim();
            if (wkt.Length > 2_000_000 || totalWktCharacters + wkt.Length > MaximumWktCharacters)
                throw new FormatException("Dane geometrii działek przekraczają limit 5 MB.");
            totalWktCharacters += wkt.Length;
            if (wkt.StartsWith("SRID=", StringComparison.OrdinalIgnoreCase))
            {
                var separator = wkt.IndexOf(';');
                if (separator < 0)
                    throw new FormatException("Geometria ULDK zawiera nieprawidłowy nagłówek SRID.");
                wkt = wkt[(separator + 1)..].Trim();
            }

            NtsGeometry parcel;
            try { parcel = reader.Read(wkt); }
            catch (ParseException ex) { throw new FormatException("ULDK zwrócił nieprawidłowy WKT działki.", ex); }

            if (parcel.IsEmpty || !parcel.IsValid)
                throw new FormatException("Jedna z działek ma pustą lub nieprawidłową geometrię.");
            if (parcel is not NetTopologySuite.Geometries.Polygon && parcel is not NetTopologySuite.Geometries.MultiPolygon)
                throw new FormatException("Działka nie jest geometrią poligonową.");

            try { merged = merged is null ? parcel : merged.Union(parcel); }
            catch (NetTopologySuite.Geometries.TopologyException ex)
            {
                throw new FormatException("Nie można bezpiecznie połączyć geometrii wskazanych działek.", ex);
            }
            parcelCount++;
        }

        if (parcelCount == 0 || merged is null || merged.IsEmpty)
            throw new InvalidOperationException("Nie wybrano żadnej działki.");
        if (merged is not NetTopologySuite.Geometries.Polygon
            && merged is not NetTopologySuite.Geometries.MultiPolygon)
            throw new InvalidOperationException("Wynik łączenia działek nie jest prawidłową geometrią poligonową.");

        IEnumerable<NetTopologySuite.Geometries.Polygon> polygons =
            merged is NetTopologySuite.Geometries.Polygon polygon
                ? new[] { polygon }
                : ((NetTopologySuite.Geometries.MultiPolygon)merged).Geometries
                    .Cast<NetTopologySuite.Geometries.Polygon>();
        if (polygons.Any(x => x.NumInteriorRings > 0))
            throw new InvalidOperationException(
                "Połączenie działek utworzyłoby wewnętrzny otwór. Taki obrys wymaga ręcznej weryfikacji.");

        var result = new WKTWriter().Write(merged);
        if (result.Length > MaximumWktCharacters)
            throw new InvalidOperationException("Połączona geometria przekracza limit 5 MB.");
        return result;
    }
}
