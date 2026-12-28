using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using AgOpenWeb.Models.AgroChem;

namespace AgOpenWeb.Services.AgroChem;

/// <summary>Exports the persisted treatment log. GPS coverage is exported as an area estimate, not proof of liquid flow.</summary>
public static class AgroChemTreatmentXlsxExporter
{
    private const string MainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    public static byte[] Export(IReadOnlyList<AgroChemTreatmentRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8))
        {
            WriteText(archive, "[Content_Types].xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
                "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
                "<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>" +
                "<Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>" +
                "<Override PartName=\"/xl/worksheets/sheet2.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>" +
                "<Override PartName=\"/xl/worksheets/sheet3.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>" +
                "</Types>");
            WriteText(archive, "_rels/.rels",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>" +
                "</Relationships>");
            WriteText(archive, "xl/workbook.xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<workbook xmlns=\"" + MainNs + "\" xmlns:r=\"" + RelNs + "\"><sheets>" +
                "<sheet name=\"Zabiegi\" sheetId=\"1\" r:id=\"rId1\"/>" +
                "<sheet name=\"Dawki i pokrycie\" sheetId=\"2\" r:id=\"rId2\"/>" +
                "<sheet name=\"Ślad GPS\" sheetId=\"3\" r:id=\"rId3\"/>" +
                "</sheets></workbook>");
            WriteText(archive, "xl/_rels/workbook.xml.rels",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/>" +
                "<Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet2.xml\"/>" +
                "<Relationship Id=\"rId3\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet3.xml\"/>" +
                "</Relationships>");
            WriteSheet(archive, "xl/worksheets/sheet1.xml", BuildTreatmentRows(records));
            WriteSheet(archive, "xl/worksheets/sheet2.xml", BuildDoseRows(records));
            WriteSheet(archive, "xl/worksheets/sheet3.xml", BuildGpsRows(records));
        }
        return output.ToArray();
    }

    private static List<object?[]> BuildTreatmentRows(IReadOnlyList<AgroChemTreatmentRecord> records)
    {
        var rows = new List<object?[]>
        {
            new object?[] { "Data zabiegu", "Pole", "Działki Geoportalu", "Uprawa", "Preparat", "Agrofag / cel", "BBCH", "Powierzchnia ha", "Metoda pomiaru", "Kontrola etykiety", "Historia wcześniejszych zabiegów kompletna", "Dodatkowe wcześniejsze daty", "Ślad GPS kompletny" }
        };
        foreach (var r in records.OrderBy(x => x.AppliedAt))
            rows.Add([r.AppliedAt.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture),
                r.FieldName, string.Join(", ", r.GeoportalParcelIds ?? Array.Empty<string>()), r.Crop, r.Product,
                r.Target, r.Bbch, r.AreaHa, r.AreaMeasurementMethod, r.LabelVerification,
                r.ApplicationHistoryComplete ? "TAK" : "NIE",
                string.Join(", ", (r.AdditionalPreviousApplications ?? Array.Empty<DateOnly>()).Select(x => x.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))),
                r.CoverageTrackPointsTruncated ? "NIE — limit próbek" : "TAK"]);
        return rows;
    }

    private static List<object?[]> BuildDoseRows(IReadOnlyList<AgroChemTreatmentRecord> records)
    {
        var rows = new List<object?[]>
        {
            new object?[] { "Data zabiegu", "Pole", "Preparat", "Dawka/ha", "Jednostka", "Woda l/ha", "Łączna ilość preparatu", "Łączna ilość wody l", "Szerokość robocza m", "Pokrycie GPS m²", "Pokrycie GPS ha", "Start rejestracji GPS", "Koniec rejestracji GPS", "Metoda pokrycia" }
        };
        foreach (var r in records.OrderBy(x => x.AppliedAt))
            rows.Add([r.AppliedAt.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture),
                r.FieldName, r.Product, r.DosePerHa, r.DoseUnit, r.WaterPerHa, r.TotalProduct, r.TotalWaterLitres,
                r.EffectiveSprayWidthMetres, r.CoverageAreaSqM, r.CoverageAreaHa,
                r.CoverageStartedAt?.ToString("O", CultureInfo.InvariantCulture),
                r.CoverageEndedAt?.ToString("O", CultureInfo.InvariantCulture), r.CoverageMeasurementMethod]);
        return rows;
    }

    private static List<object?[]> BuildGpsRows(IReadOnlyList<AgroChemTreatmentRecord> records)
    {
        var rows = new List<object?[]>
        {
            new object?[] { "Data zabiegu", "Pole", "Preparat", "Easting lokalny m", "Northing lokalny m", "Nowy odcinek", "Ślad kompletny", "Typ danych" }
        };
        foreach (var r in records.OrderBy(x => x.AppliedAt))
        {
            foreach (var point in r.CoverageTrackPoints ?? Array.Empty<AgroChemGpsTrackPoint>())
                rows.Add([r.AppliedAt.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture),
                    r.FieldName, r.Product, point.Easting, point.Northing,
                    point.StartsNewSegment ? "TAK" : "NIE",
                    r.CoverageTrackPointsTruncated ? "NIE — limit próbek" : "TAK",
                    "Ślad przejazdu GPS — nie potwierdza przepływu cieczy ani rzeczywistego pokrycia"]);
        }
        return rows;
    }

    private static void WriteSheet(ZipArchive archive, string name, IReadOnlyList<object?[]> rows)
    {
        using var stream = archive.CreateEntry(name, CompressionLevel.Optimal).Open();
        using var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false), CloseOutput = false });
        writer.WriteStartDocument(true);
        writer.WriteStartElement("worksheet", MainNs);
        writer.WriteStartElement("sheetData", MainNs);
        for (var rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            writer.WriteStartElement("row", MainNs);
            writer.WriteAttributeString("r", (rowIndex + 1).ToString(CultureInfo.InvariantCulture));
            for (var column = 0; column < rows[rowIndex].Length; column++)
            {
                var value = rows[rowIndex][column];
                if (value is null) continue;
                writer.WriteStartElement("c", MainNs);
                writer.WriteAttributeString("r", ColumnName(column + 1) + (rowIndex + 1).ToString(CultureInfo.InvariantCulture));
                if (value is decimal or double or float or int or long)
                    writer.WriteElementString("v", MainNs, Convert.ToString(value, CultureInfo.InvariantCulture));
                else
                {
                    writer.WriteAttributeString("t", "inlineStr");
                    writer.WriteStartElement("is", MainNs);
                    writer.WriteStartElement("t", MainNs);
                    writer.WriteAttributeString("xml", "space", "http://www.w3.org/XML/1998/namespace", "preserve");
                    writer.WriteString(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "");
                    writer.WriteEndElement();
                    writer.WriteEndElement();
                }
                writer.WriteEndElement();
            }
            writer.WriteEndElement();
        }
        writer.WriteEndElement();
        writer.WriteEndElement();
        writer.WriteEndDocument();
    }

    private static string ColumnName(int column)
    {
        var name = new StringBuilder();
        while (column > 0) { column--; name.Insert(0, (char)('A' + column % 26)); column /= 26; }
        return name.ToString();
    }

    private static void WriteText(ZipArchive archive, string name, string content)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open(), new UTF8Encoding(false));
        writer.Write(content);
    }
}
