namespace AnalyzeCommands.PipeExport;

/// <summary>
/// The area to export: inside ANY include boundary and outside EVERY exclusion area.
/// Overlapping include boundaries act as one shape, so nothing is counted twice.
/// </summary>
public sealed class BoundaryRegion
{
    private readonly IReadOnlyList<BoundaryPolygon> _includes;
    private readonly IReadOnlyList<BoundaryPolygon> _excludes;

    public BoundaryRegion(IReadOnlyList<BoundaryPolygon> includes, IReadOnlyList<BoundaryPolygon> excludes)
    {
        _includes = includes;
        _excludes = excludes;
    }

    public bool Contains(PlanPoint p) =>
        _includes.Any(b => b.Contains(p)) && !_excludes.Any(b => b.Contains(p));

    /// <summary>
    /// Same method as BoundaryPolygon.Clip, but with crossings from every boundary and
    /// exclusion: the inside/outside answer can only change where the line crosses one of them.
    /// </summary>
    public ClipResult Clip(PlanPoint start, PlanPoint end)
    {
        var cuts = new List<double> { 0.0, 1.0 };
        foreach (var b in _includes) b.AddCrossings(start, end, cuts);
        foreach (var b in _excludes) b.AddCrossings(start, end, cuts);
        return ClipMath.BuildSpans(start, end, cuts, Contains);
    }
}
