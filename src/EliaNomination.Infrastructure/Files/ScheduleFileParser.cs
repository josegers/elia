using System.Globalization;
using System.Xml.Linq;
using ClosedXML.Excel;
using EliaNomination.Application.Abstractions;
using EliaNomination.Application.Contracts;
using EliaNomination.Domain.Enums;
using EliaNomination.Domain.Services;
using EliaNomination.Domain.ValueObjects;

namespace EliaNomination.Infrastructure.Files;

/// <summary>
/// Parses CSV (comma or Belgian semicolon-delimited), Excel (.xlsx), and Elia/ENTSO-E CIM XML schedule files.
/// </summary>
public sealed class ScheduleFileParser : IScheduleFileParser
{
    public ParsedScheduleFile Parse(string fileName, Stream stream, DateOnly fallbackDeliveryDate)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".xml" => ParseXml(stream, fallbackDeliveryDate),
            ".xlsx" => ParseExcel(stream, fallbackDeliveryDate),
            ".csv" or ".txt" => ParseCsv(stream, fallbackDeliveryDate),
            _ => throw new ArgumentException($"Unsupported schedule file extension '{ext}'. Supported: .csv, .xlsx, .xml.")
        };
    }

    private static ParsedScheduleFile ParseXml(Stream stream, DateOnly fallbackDate)
    {
        var doc = XDocument.Load(stream);
        var root = doc.Root ?? throw new InvalidOperationException("XML file has no root element.");
        XNamespace ns = root.Name.Namespace;

        DateOnly deliveryDate = fallbackDate;
        var startElem = root.Descendants(ns + "start").FirstOrDefault();
        if (startElem is not null && DateTimeOffset.TryParse(startElem.Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var utcStart))
        {
            var localStart = DeliveryDayCalendar.ToBrusselsLocal(utcStart);
            deliveryDate = DateOnly.FromDateTime(localStart.DateTime);
        }

        string? ean = root.Descendants(ns + "marketEvaluationPoint.mRID").FirstOrDefault()?.Value?.Trim();
        if (ean is not null && !Ean18.TryParse(ean, out _, out _))
        {
            ean = null;
        }

        string resolutionStr = root.Descendants(ns + "resolution").FirstOrDefault()?.Value?.Trim() ?? "PT15M";
        var resolution = string.Equals(resolutionStr, "PT60M", StringComparison.OrdinalIgnoreCase)
            ? CurveResolution.PT60M
            : CurveResolution.PT15M;

        string unitStr = root.Descendants(ns + "measurement_Unit.name").FirstOrDefault()?.Value?.Trim() ?? "MAW";
        var unit = string.Equals(unitStr, "MWH", StringComparison.OrdinalIgnoreCase) ? PowerUnit.MWh : PowerUnit.MW;

        var points = root.Descendants(ns + "Point")
            .Select(pt => new
            {
                Pos = int.Parse(pt.Element(ns + "position")?.Value ?? "0", CultureInfo.InvariantCulture),
                Qty = ParseFlexibleDecimal(pt.Element(ns + "quantity")?.Value ?? "0")
            })
            .OrderBy(p => p.Pos)
            .Select(p => p.Qty)
            .ToList();

        if (points.Count == 0)
        {
            throw new InvalidOperationException("No <Point><quantity> elements found in XML document.");
        }

        return new ParsedScheduleFile(
            deliveryDate,
            ean,
            unit,
            resolution,
            points,
            $"CIM XML ({points.Count} {resolution} intervals in {unit})");
    }

    private static ParsedScheduleFile ParseCsv(Stream stream, DateOnly fallbackDate)
    {
        using var reader = new StreamReader(stream, leaveOpen: true);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line)
        {
            if (!string.IsNullOrWhiteSpace(line) && !line.TrimStart().StartsWith('#'))
            {
                lines.Add(line.Trim());
            }
        }

        if (lines.Count == 0)
        {
            throw new InvalidOperationException("CSV file is empty.");
        }

        char delimiter = lines[0].Contains(';') ? ';' : ',';
        var rows = lines.Select(l => l.Split(delimiter).Select(c => c.Trim().Trim('"')).ToArray()).ToList();

        return ExtractTabularCurve(rows, fallbackDate, "CSV");
    }

    private static ParsedScheduleFile ParseExcel(Stream stream, DateOnly fallbackDate)
    {
        using var workbook = new XLWorkbook(stream);
        var sheet = workbook.Worksheets.First();
        var usedRange = sheet.RangeUsed()
            ?? throw new InvalidOperationException("Excel worksheet is empty.");

        var rows = new List<string[]>();
        foreach (var row in usedRange.Rows())
        {
            var cells = row.Cells().Select(c => c.GetFormattedString().Trim()).ToArray();
            if (cells.Any(c => !string.IsNullOrWhiteSpace(c)))
            {
                rows.Add(cells);
            }
        }

        return ExtractTabularCurve(rows, fallbackDate, "Excel (.xlsx)");
    }

    private static ParsedScheduleFile ExtractTabularCurve(List<string[]> rows, DateOnly fallbackDate, string sourceLabel)
    {
        int startRow = 0;
        var unit = PowerUnit.MW;
        DateOnly? detectedDate = null;
        string? detectedEan = null;

        // Inspect header row if first row contains non-numeric text
        var header = rows[0];
        bool hasHeader = header.Any(h => h.Any(char.IsLetter));
        int valueColIndex = header.Length - 1;
        int? dateColIndex = null;
        int? eanColIndex = null;

        if (hasHeader)
        {
            startRow = 1;
            for (int c = 0; c < header.Length; c++)
            {
                string h = header[c].ToLowerInvariant();
                if (h.Contains("mwh"))
                {
                    unit = PowerUnit.MWh;
                    valueColIndex = c;
                }
                else if (h.Contains("kwh"))
                {
                    unit = PowerUnit.KWh;
                    valueColIndex = c;
                }
                else if (h.Contains("kw") && !h.Contains("kwh"))
                {
                    unit = PowerUnit.KW;
                    valueColIndex = c;
                }
                else if (h.Contains("mw") || h.Contains("quantity") || h.Contains("volume") || h.Contains("offtake") || h.Contains("value"))
                {
                    valueColIndex = c;
                }
                else if (h.Contains("date") || h.Contains("delivery"))
                {
                    dateColIndex = c;
                }
                else if (h.Contains("ean") || h.Contains("accesspoint"))
                {
                    eanColIndex = c;
                }
            }
        }

        var values = new List<decimal>();
        for (int r = startRow; r < rows.Count; r++)
        {
            var row = rows[r];
            if (row.Length == 0) continue;

            if (detectedDate is null && dateColIndex.HasValue && dateColIndex.Value < row.Length &&
                DateOnly.TryParse(row[dateColIndex.Value], CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate))
            {
                detectedDate = parsedDate;
            }

            if (detectedEan is null && eanColIndex.HasValue && eanColIndex.Value < row.Length &&
                Ean18.TryParse(row[eanColIndex.Value], out var parsedEan, out _))
            {
                detectedEan = parsedEan!.Value;
            }

            int col = Math.Min(valueColIndex, row.Length - 1);
            values.Add(ParseFlexibleDecimal(row[col]));
        }

        var finalDate = detectedDate ?? fallbackDate;
        var window = DeliveryDayCalendar.GetDeliveryWindow(finalDate);

        CurveResolution resolution;
        if (values.Count == window.QuarterCount)
        {
            resolution = CurveResolution.PT15M;
        }
        else if (values.Count == window.HourCount)
        {
            resolution = CurveResolution.PT60M;
        }
        else
        {
            throw new InvalidOperationException(
                $"{sourceLabel} contains {values.Count} data rows, which does not match expected {window.QuarterCount} quarter-hourly (PT15M) or {window.HourCount} hourly (PT60M) intervals for {finalDate:yyyy-MM-dd}.");
        }

        return new ParsedScheduleFile(
            finalDate,
            detectedEan,
            unit,
            resolution,
            values,
            $"{sourceLabel} ({values.Count} {resolution} rows in {unit})");
    }

    private static decimal ParseFlexibleDecimal(string raw)
    {
        var clean = raw.Trim().Replace(" ", string.Empty).Replace(',', '.');
        if (!decimal.TryParse(clean, NumberStyles.Number | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var d))
        {
            throw new FormatException($"Cannot parse numeric power/energy value '{raw}'.");
        }
        return d;
    }
}
