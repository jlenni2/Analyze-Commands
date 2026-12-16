namespace AnalyzeCommands.PipeExport;

/// <summary>
/// Builds the readable report sheets: a chosen set of columns with plain-English headers,
/// picked from the full "All Data" rows. No AutoCAD code; it only reshapes rows.
/// </summary>
public static class ReportLayout
{
    // EDU: Func<ExportRow, ExportCell?> is a delegate type: a variable that holds a
    // function. Each report column stores "how to get my value from a raw row", so
    // building a sheet is just calling those functions row by row.
    private sealed record ReportColumn(string Header, Func<ExportRow, ExportCell?> Get);

    public static List<ExportSheet> Build(ExportResult result)
    {
        string u = result.LengthUnit;
        var layouts = new Dictionary<string, ReportColumn[]>
        {
            ["Pipes"] =
            [
                Copy("Category"), Copy("Boundary"), Copy("Network"), Copy("Name"), Copy("Style"), Copy("Status"),
                Copy("Size"), Copy("Material"), Copy("Start Structure"), Copy("End Structure"),
                Copy("Slope"),
                Copy($"2D Length ({u})", "Length2D"), Copy($"Clipped 2D Length ({u})", "Length2D (Clipped)"),
                Copy($"3D Length ({u})", "Length3D"), Copy($"Clipped 3D Length ({u})", "Length3D (Clipped)"),
                Copy("Start Invert", "Start Invert (calc)"), Copy("End Invert", "End Invert (calc)"),
                Copy("Clipped Start Invert"), Copy("Clipped End Invert"),
                Degrees("Bearing (deg)", "Bearing"), Copy("Handle"),
            ],
            ["Structures"] =
            [
                Copy("Category"), Copy("Boundary"), Copy("Network"), Copy("Name"), Copy("Style"),
                First("Type", "PartDescription", "PartFamilyName"), Copy("Size", "PartSizeName"),
                Copy("Rim Elev", "RimElevation"), Copy("Sump Elev", "SumpElevation"),
                Copy($"Depth ({u})", "Depth (Rim to Sump)"),
                Copy("Connected Pipes"), Copy("Connected Pipes Fully Outside"),
                Degrees("Rotation (deg)", "Rotation"), Copy("Handle"),
            ],
            ["Pressure Pipes"] =
            [
                Copy("Category"), Copy("Boundary"), Copy("Network"), Copy("Name"), Copy("Style"), Copy("Status"),
                Copy("Size"), Copy("Material"),
                Copy($"2D Length ({u})", "Length2D"), Copy($"Clipped 2D Length ({u})", "Length2D (Clipped)"),
                Copy($"3D Length ({u})", "Length3D"), Copy($"Clipped 3D Length ({u})", "Length3D (Clipped)"),
                Copy("Handle"),
            ],
            ["Fittings"] = PointPartColumns(),
            ["Appurtenances"] = PointPartColumns(),
        };

        var sheets = new List<ExportSheet>();
        foreach (var raw in result.Sheets)
        {
            if (!layouts.TryGetValue(raw.Name, out var columns)) continue;
            // Every layout column is shown, even when no row has a value for it.
            var report = new ExportSheet(raw.Name) { ColumnOrder = columns.Select(c => c.Header).ToList() };
            foreach (var rawRow in raw.Rows)
            {
                var row = new ExportRow();
                foreach (var col in columns)
                {
                    var cell = col.Get(rawRow);
                    if (cell != null) row.Set(ColumnGroup.Key, col.Header, cell.Value.Value, cell.Value.Note);
                }
                report.Rows.Add(row);
            }
            sheets.Add(report);
        }
        return sheets;
    }

    private static ReportColumn[] PointPartColumns() =>
    [
        Copy("Category"), Copy("Boundary"), Copy("Network"), Copy("Name"), Copy("Style"),
        First("Type", "PartDescription", "PartFamilyName"), Copy("Size", "PartSizeName"), Copy("Description"),
        Copy("Insertion Elevation"), Copy("Handle"),
    ];

    /// <summary>Copy a raw column (value and note) under a new header.</summary>
    private static ReportColumn Copy(string header, string? source = null) =>
        new(header, row => row.Cells.TryGetValue(source ?? header, out var c) ? c : null);

    /// <summary>The first of several raw columns that has a value (e.g. part description, else family name).</summary>
    private static ReportColumn First(string header, params string[] sources) =>
        new(header, row =>
        {
            foreach (var src in sources)
                if (row.Cells.TryGetValue(src, out var c) && c.Value is not null && c.Value.ToString() != "") return c;
            return null;
        });

    /// <summary>
    /// Civil 3D stores angles in radians. Convert to degrees, 0 to 360.
    /// </summary>
    private static ReportColumn Degrees(string header, string source) =>
        new(header, row =>
        {
            if (!row.Cells.TryGetValue(source, out var c) || c.Value is not double rad) return null;
            // EDU: 180/PI converts radians to degrees. The modulo (%) followed by "+ 360) % 360"
            // folds negative angles like -30 into 330, so every value lands in 0 to 360.
            double deg = ((rad * 180 / Math.PI) % 360 + 360) % 360;
            return c with { Value = deg };
        });
}
