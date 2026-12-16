using ClosedXML.Excel;

namespace AnalyzeCommands.PipeExport;

/// <summary>Writes an ExportResult to an .xlsx file with ClosedXML.
/// This class knows nothing about AutoCAD; it only sees plain rows and values.</summary>
public static class ExcelExporter
{
    // Light yellow fill for calculated (clipped/interpolated) cells, and grey for table headers.
    private static readonly XLColor CalculatedFill = XLColor.FromHtml("#FFF2CC");
    private static readonly XLColor HeaderFill = XLColor.FromHtml("#D9D9D9");

    public static void Write(string path, ExportResult result)
    {
        // EDU: "using var" disposes the workbook when the method ends, releasing its memory
        // and file handles even if an exception is thrown partway through.
        using var wb = new XLWorkbook();

        WriteSummary(wb.Worksheets.Add("Summary"), result, QuantitySummary.Build(result));

        // Readable report sheets first, then the full data behind them.
        foreach (var sheet in ReportLayout.Build(result))
            WriteSheet(wb.Worksheets.Add(sheet.Name), sheet);
        foreach (var sheet in result.Sheets.Where(s => s.Rows.Count > 0))
            WriteSheet(wb.Worksheets.Add(sheet.Name + " - All Data"), sheet);

        wb.SaveAs(path);
    }

    private static void WriteSummary(IXLWorksheet ws, ExportResult result, List<SummaryTable> tables)
    {
        int r = 1;
        ws.Cell(r, 1).Value = "Pipe network boundary export";
        ws.Cell(r, 1).Style.Font.Bold = true;
        ws.Cell(r, 1).Style.Font.FontSize = 14;
        r += 2;

        foreach (var table in tables)
            r = WriteTable(ws, r, table) + 2;

        if (result.Warnings.Count > 0)
        {
            ws.Cell(r++, 1).Value = "Warnings";
            ws.Cell(r - 1, 1).Style.Font.Bold = true;
            foreach (var w in result.Warnings) ws.Cell(r++, 1).Value = w;
            r++;
        }

        ws.Cell(r++, 1).Value = "Export details";
        ws.Cell(r - 1, 1).Style.Font.Bold = true;
        foreach (var (label, value) in result.Summary)
        {
            // Label spans columns A-C so it isn't cut off by the narrow column A.
            ws.Range(r, 1, r, 3).Merge().Value = label;
            SetValue(ws.Cell(r, 4), value);
            ws.Cell(r, 4).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
            if (value is double d && Math.Abs(d - Math.Round(d)) > 1e-9)
                ws.Cell(r, 4).Style.NumberFormat.Format = "#,##0.00";
            r++;
        }

        var used = ws.ColumnsUsed();
        used.AdjustToContents();
        foreach (var col in used)
            if (col.Width > 45) col.Width = 45;
        // Column A holds long note and warning lines; keep it narrow, the text spills right.
        ws.Column(1).Width = 16;
    }

    /// <summary>Write one summary table starting at <paramref name="top"/>. Returns the last row used.</summary>
    private static int WriteTable(IXLWorksheet ws, int top, SummaryTable table)
    {
        int r = top;
        ws.Cell(r, 1).Value = table.Title;
        ws.Cell(r, 1).Style.Font.Bold = true;
        ws.Cell(r, 1).Style.Font.FontSize = 12;
        r++;

        int headerRow = r;
        for (int c = 0; c < table.Headers.Count; c++)
            ws.Cell(r, c + 1).Value = table.Headers[c];
        var header = ws.Range(r, 1, r, table.Headers.Count);
        header.Style.Font.Bold = true;
        header.Style.Fill.BackgroundColor = HeaderFill;
        r++;

        for (int i = 0; i < table.Rows.Count; i++, r++)
        {
            var values = table.Rows[i];
            for (int c = 0; c < values.Length; c++)
            {
                var cell = ws.Cell(r, c + 1);
                SetValue(cell, values[c]);
                if (values[c] is double)
                    cell.Style.NumberFormat.Format = table.Headers[c].Contains("Slope") ? "0.00%" : "#,##0.00";
            }
            if (table.BoldRows.Contains(i)) ws.Range(r, 1, r, table.Headers.Count).Style.Font.Bold = true;
        }

        if (r > headerRow)
        {
            var body = ws.Range(headerRow, 1, r - 1, table.Headers.Count);
            body.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            body.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
        }

        foreach (var note in table.Notes)
        {
            ws.Cell(r, 1).Value = note;
            ws.Cell(r, 1).Style.Font.Italic = true;
            r++;
        }
        return r - 1;
    }

    private static void WriteSheet(IXLWorksheet ws, ExportSheet sheet)
    {
        if (sheet.Rows.Count == 0)
        {
            ws.Cell(1, 1).Value = "None found inside the boundary.";
            return;
        }

        var columns = sheet.ColumnOrder ?? OrderColumns(sheet);

        for (int c = 0; c < columns.Count; c++)
            ws.Cell(1, c + 1).Value = columns[c];
        ws.Row(1).Style.Font.Bold = true;

        for (int r = 0; r < sheet.Rows.Count; r++)
        {
            var cells = sheet.Rows[r].Cells;
            for (int c = 0; c < columns.Count; c++)
            {
                if (!cells.TryGetValue(columns[c], out var cell)) continue;
                var xl = ws.Cell(r + 2, c + 1);
                SetValue(xl, cell.Value);
                // EDU: A note (Excel calls the classic kind "Notes", ClosedXML calls them
                // comments) shows a red corner on the cell and pops up on hover. Used here to
                // carry the original value behind each calculated one.
                if (cell.Note != null)
                {
                    xl.CreateComment().AddText(cell.Note);
                    xl.Style.Fill.BackgroundColor = CalculatedFill;
                }
            }
        }

        ApplyNumberFormats(ws, sheet, columns);

        // Freeze the header row and every column up to Name, add filter arrows.
        int nameCol = columns.FindIndex(c => c.Equals("Name", StringComparison.OrdinalIgnoreCase)) + 1;
        ws.SheetView.Freeze(1, Math.Max(nameCol, 1));
        ws.Range(1, 1, sheet.Rows.Count + 1, columns.Count).SetAutoFilter();
        var xlColumns = ws.Columns(1, columns.Count);
        xlColumns.AdjustToContents();
        foreach (var col in xlColumns)
            if (col.Width > 60) col.Width = 60; // long text (descriptions) would make huge columns
    }

    /// <summary>
    /// Every column any row uses, ordered by group (key, computed, properties, part data).
    /// Key and computed columns keep the order they were first written in;
    /// property and part data columns are sorted A to Z so they're easy to scan.
    /// </summary>
    private static List<string> OrderColumns(ExportSheet sheet)
    {
        var firstSeen = new Dictionary<string, (ColumnGroup Group, int Order)>(StringComparer.OrdinalIgnoreCase);
        int order = 0;
        foreach (var row in sheet.Rows)
            foreach (var (name, cell) in row.Cells)
                firstSeen.TryAdd(name, (cell.Group, order++));

        // EDU: LINQ chains: OrderBy sorts by the first key, ThenBy breaks ties with the second.
        // The ternary picks "order written" or "alphabetical" depending on the group.
        return firstSeen
            .OrderBy(kv => kv.Value.Group)
            .ThenBy(kv => kv.Value.Group <= ColumnGroup.Computed ? kv.Value.Order.ToString("D9") : kv.Key,
                    StringComparer.OrdinalIgnoreCase)
            .Select(kv => kv.Key)
            .ToList();
    }

    /// <summary>
    /// Show decimals at 2 places. Slopes show as a percentage (0.005 -> 0.50%) so small
    /// grades don't display as 0.00. Columns holding only whole numbers (counts) stay plain.
    /// </summary>
    private static void ApplyNumberFormats(IXLWorksheet ws, ExportSheet sheet, List<string> columns)
    {
        int lastRow = sheet.Rows.Count + 1;
        for (int c = 0; c < columns.Count; c++)
        {
            bool hasFraction = sheet.Rows.Any(row =>
                row.Cells.TryGetValue(columns[c], out var cell) &&
                cell.Value is double d && Math.Abs(d - Math.Round(d)) > 1e-9);
            if (!hasFraction) continue;

            // EDU: A number format changes only how Excel DISPLAYS the value. The full
            // precision is still stored, so sums and formulas on these cells stay exact.
            string format = columns[c].Contains("Slope", StringComparison.OrdinalIgnoreCase) ? "0.00%" : "0.00";
            ws.Range(2, c + 1, lastRow, c + 1).Style.NumberFormat.Format = format;
        }
    }

    private static void SetValue(IXLCell cell, object? value)
    {
        // EDU: Pattern-matching switch: each "case double d" checks the runtime type and
        // gives a typed variable in one step. Numbers stay numbers in Excel, so they sort
        // and sum properly instead of being stored as text.
        switch (value)
        {
            case null: break;
            case string s: cell.Value = s; break;
            case bool b: cell.Value = b; break;
            case DateTime dt: cell.Value = dt; break;
            case double d when double.IsNaN(d) || double.IsInfinity(d): break;
            case double or float or int or long or short or byte or decimal or uint or ushort or ulong:
                cell.Value = Convert.ToDouble(value); break;
            default: cell.Value = value.ToString(); break;
        }
    }
}
