namespace AnalyzeCommands.PipeExport;

/// <summary>Which block of columns a value belongs to. The Excel writer puts the
/// groups left to right in this order.</summary>
public enum ColumnGroup
{
    Key = 0,        // name, handle, status: always first
    Computed = 1,   // boundary results: clipped lengths, elevations at the cut
    Property = 2,   // every readable Civil 3D property, found by reflection
    PartData = 3,   // catalog part data fields
}

/// <summary>One cell: the value, plus an optional note (shown as an Excel comment).</summary>
public readonly record struct ExportCell(ColumnGroup Group, object? Value, string? Note);

/// <summary>One row of a sheet: one pipe, structure, fitting, etc.</summary>
public sealed class ExportRow
{
    // EDU: A Dictionary looks values up by key (the column name) in constant time.
    // Setting the same column twice simply overwrites it, so there are no duplicates.
    public Dictionary<string, ExportCell> Cells { get; } = new(StringComparer.OrdinalIgnoreCase);

    public void Set(ColumnGroup group, string column, object? value, string? note = null) =>
        Cells[column] = new ExportCell(group, value, note);

    /// <summary>
    /// For each boundary this part falls in: the pipe length inside that boundary alone
    /// (0 for point parts like structures). Used for the per-boundary summary, not written as columns.
    /// </summary>
    public Dictionary<string, (double L2, double L3)> BoundaryShares { get; } = new();
}

/// <summary>One picked boundary or exclusion area, for the Summary's Boundaries table.</summary>
public sealed record BoundaryInfo(string Name, string Kind, string Layer, string Handle,
                                  double Area, double Perimeter, int Vertices);

/// <summary>One worksheet's worth of rows.</summary>
public sealed class ExportSheet(string name)
{
    // EDU: "(string name)" after the class name is a primary constructor (C# 12):
    // the parameter is available throughout the class body without a separate field.
    public string Name { get; } = name;
    public List<ExportRow> Rows { get; } = new();

    /// <summary>Fixed column order (report sheets). When null, columns are ordered by group.</summary>
    public List<string>? ColumnOrder { get; set; }
}

/// <summary>Everything the command collected, ready to write.</summary>
public sealed class ExportResult
{
    public List<ExportSheet> Sheets { get; } = new();
    public List<(string Label, object? Value)> Summary { get; } = new();
    public List<string> Warnings { get; } = new();

    /// <summary>Every boundary and exclusion area used, in pick order.</summary>
    public List<BoundaryInfo> Boundaries { get; } = new();

    /// <summary>Length unit label for headers ("ft" or "m").</summary>
    public string LengthUnit { get; set; } = "ft";

    /// <summary>Pipe size unit label ("in" or "mm").</summary>
    public string SizeUnit { get; set; } = "in";
}
