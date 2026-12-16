namespace AnalyzeCommands.PipeExport;

// EDU: A "record struct" is a small value type with the equality, ToString and
// constructor written for you. Value types are copied, not referenced, which suits
// tiny bundles of numbers like a coordinate pair.
/// <summary>A plan (X, Y) point. Kept separate from AutoCAD's Point2d so this file
/// has no Autodesk dependency and can be tested outside Civil 3D.</summary>
public readonly record struct PlanPoint(double X, double Y);

/// <summary>One stretch of a line that lies inside the boundary, as fractions
/// of the line's length: 0 = line start, 1 = line end.</summary>
public readonly record struct InsideSpan(double T0, double T1)
{
    public double Length => T1 - T0;
}

/// <summary>Result of clipping one straight line against the boundary.</summary>
public sealed class ClipResult
{
    public required IReadOnlyList<InsideSpan> Spans { get; init; }

    /// <summary>Total fraction of the line inside the boundary (0 to 1).</summary>
    public double InsideFraction => Spans.Sum(s => s.Length);

    public bool IsFullyInside => Spans.Count == 1 && Spans[0].T0 <= ClipTolerance && Spans[0].T1 >= 1 - ClipTolerance;
    public bool IsFullyOutside => Spans.Count == 0;
    public bool StartInside => Spans.Count > 0 && Spans[0].T0 <= ClipTolerance;
    public bool EndInside => Spans.Count > 0 && Spans[^1].T1 >= 1 - ClipTolerance;

    internal const double ClipTolerance = 1e-9;
}

/// <summary>
/// A closed boundary in plan, stored as a list of vertices (arcs already broken into
/// short straight pieces). Answers two questions: is a point inside, and which parts
/// of a straight line are inside.
/// </summary>
public sealed class BoundaryPolygon
{
    private readonly PlanPoint[] _v;
    private readonly double _minX, _minY, _maxX, _maxY;

    public BoundaryPolygon(IReadOnlyList<PlanPoint> vertices)
    {
        if (vertices.Count < 3)
            throw new ArgumentException("A boundary needs at least 3 vertices.", nameof(vertices));

        // EDU: Drop a repeated closing vertex (last == first). The polygon is treated as
        // closed anyway, and a zero-length edge would only add a useless intersection test.
        var list = vertices.ToList();
        if (list.Count > 3 && Same(list[0], list[^1])) list.RemoveAt(list.Count - 1);
        _v = list.ToArray();

        _minX = _v.Min(p => p.X); _maxX = _v.Max(p => p.X);
        _minY = _v.Min(p => p.Y); _maxY = _v.Max(p => p.Y);
    }

    public int VertexCount => _v.Length;

    /// <summary>Quick reject: true if the box around a-b can't touch the boundary's box.</summary>
    public bool BoxMisses(PlanPoint a, PlanPoint b) =>
        Math.Max(a.X, b.X) < _minX || Math.Min(a.X, b.X) > _maxX ||
        Math.Max(a.Y, b.Y) < _minY || Math.Min(a.Y, b.Y) > _maxY;

    /// <summary>
    /// Point-in-polygon by ray casting: shoot a ray to the right of the point and count
    /// how many edges it crosses. Odd = inside, even = outside. Works for concave shapes.
    /// Points exactly on an edge may go either way.
    /// </summary>
    public bool Contains(PlanPoint p)
    {
        if (p.X < _minX || p.X > _maxX || p.Y < _minY || p.Y > _maxY) return false;

        bool inside = false;
        for (int i = 0, j = _v.Length - 1; i < _v.Length; j = i++)
        {
            var a = _v[i];
            var b = _v[j];
            // EDU: The edge counts only if it straddles the ray's Y. Using > on one end and
            // <= on the other (via the != test) stops a vertex lying on the ray from being
            // counted twice.
            if ((a.Y > p.Y) != (b.Y > p.Y))
            {
                double xCross = a.X + (p.Y - a.Y) * (b.X - a.X) / (b.Y - a.Y);
                if (p.X < xCross) inside = !inside;
            }
        }
        return inside;
    }

    /// <summary>
    /// Clip the straight line start-end to this boundary alone.
    /// Method: find every place the line crosses a boundary edge (as a fraction t along
    /// the line), sort those, then test the midpoint of each piece between crossings.
    /// Pieces whose midpoint is inside are inside. This handles concave boundaries and
    /// lines that leave and re-enter.
    /// </summary>
    public ClipResult Clip(PlanPoint start, PlanPoint end)
    {
        if (BoxMisses(start, end))
            return new ClipResult { Spans = Array.Empty<InsideSpan>() };

        var cuts = new List<double> { 0.0, 1.0 };
        AddCrossings(start, end, cuts);
        return ClipMath.BuildSpans(start, end, cuts, Contains);
    }

    /// <summary>Add the fractions t where line start-end crosses this boundary's edges.</summary>
    internal void AddCrossings(PlanPoint start, PlanPoint end, List<double> cuts)
    {
        if (BoxMisses(start, end)) return;
        for (int i = 0, j = _v.Length - 1; i < _v.Length; j = i++)
        {
            if (TryIntersect(start, end, _v[j], _v[i], out double t))
                cuts.Add(t);
        }
    }

    /// <summary>
    /// Intersection of line p1-p2 with edge q1-q2. Returns the fraction t along p1-p2.
    /// Parallel (including overlapping) edges return false; the midpoint test in Clip
    /// still classifies those pieces.
    /// </summary>
    private static bool TryIntersect(PlanPoint p1, PlanPoint p2, PlanPoint q1, PlanPoint q2, out double t)
    {
        t = 0;
        double rX = p2.X - p1.X, rY = p2.Y - p1.Y;   // direction of the pipe line
        double sX = q2.X - q1.X, sY = q2.Y - q1.Y;   // direction of the boundary edge
        // EDU: The 2D cross product r x s is zero when the two directions are parallel.
        // It is also the denominator below, so checking it first avoids dividing by zero.
        double denom = rX * sY - rY * sX;
        if (Math.Abs(denom) < 1e-12) return false;

        double qpX = q1.X - p1.X, qpY = q1.Y - p1.Y;
        t = (qpX * sY - qpY * sX) / denom;   // fraction along the pipe line
        double u = (qpX * rY - qpY * rX) / denom; // fraction along the boundary edge

        const double e = 1e-12;
        return t > e && t < 1 - e && u >= -e && u <= 1 + e;
    }

    private static bool Same(PlanPoint a, PlanPoint b) =>
        Math.Abs(a.X - b.X) < 1e-9 && Math.Abs(a.Y - b.Y) < 1e-9;
}

/// <summary>Shared clipping step used by BoundaryPolygon and BoundaryRegion.</summary>
internal static class ClipMath
{
    /// <summary>
    /// Given every crossing fraction along a line, keep the pieces whose midpoint is inside.
    /// </summary>
    // EDU: Func<PlanPoint, bool> is a delegate parameter: the caller passes in the
    // "is this point inside?" test. One polygon and a combined region use different
    // tests but share this method.
    public static ClipResult BuildSpans(PlanPoint start, PlanPoint end, List<double> cuts, Func<PlanPoint, bool> contains)
    {
        cuts.Sort();
        var spans = new List<InsideSpan>();
        for (int k = 0; k < cuts.Count - 1; k++)
        {
            double t0 = cuts[k], t1 = cuts[k + 1];
            if (t1 - t0 <= ClipResult.ClipTolerance) continue; // duplicate cut (line hits a vertex)

            double tm = (t0 + t1) / 2;
            var mid = new PlanPoint(start.X + (end.X - start.X) * tm, start.Y + (end.Y - start.Y) * tm);
            if (!contains(mid)) continue;

            // EDU: Merge with the previous span when they touch. That happens when the line
            // passes exactly through a boundary vertex but stays inside, or crosses from one
            // overlapping boundary into another.
            if (spans.Count > 0 && t0 - spans[^1].T1 <= ClipResult.ClipTolerance)
                spans[^1] = spans[^1] with { T1 = t1 };
            else
                spans.Add(new InsideSpan(t0, t1));
        }
        return new ClipResult { Spans = spans };
    }
}
