namespace AnalyzeCommands.PipeExport;

/// <summary>
/// A circular arc in plan, running from a start point to an end point.
/// Used for curved pipes. No AutoCAD code, so it can be tested on its own.
/// </summary>
/// <param name="Sweep">Signed angle swept in radians: positive = counterclockwise (bends left).</param>
public readonly record struct PlanArc(PlanPoint Center, double Radius, double StartAngle, double Sweep)
{
    public double Length => Radius * Math.Abs(Sweep);

    /// <summary>The point a fraction f (0 to 1) of the way along the arc.</summary>
    public PlanPoint PointAt(double f)
    {
        double a = StartAngle + Sweep * f;
        return new PlanPoint(Center.X + Radius * Math.Cos(a), Center.Y + Radius * Math.Sin(a));
    }

    /// <summary>
    /// The two arcs through start and end with this radius and arc length: one bending
    /// left (counterclockwise), one bending right. Radius and length fix the size of the
    /// curve but not its side, which is why both come back.
    /// Returns false if the numbers don't describe a real arc.
    /// </summary>
    public static bool TryCandidates(PlanPoint s, PlanPoint e, double radius, double arcLength,
                                     out PlanArc left, out PlanArc right)
    {
        left = right = default;
        double chord = Dist(s, e);
        if (radius <= 0 || chord <= 1e-9 || chord > 2 * radius + 1e-6) return false;

        // EDU: Arc length = radius x angle (in radians), so the swept angle is length / radius.
        // Arc length tells a short arc (under 180 degrees) from a long one, which the chord alone can't.
        double sweep = arcLength / radius;
        if (sweep <= 0 || sweep >= 2 * Math.PI) return false;

        left = FromSide(s, e, radius, sweep, bendLeft: true);
        right = FromSide(s, e, radius, sweep, bendLeft: false);
        return true;
    }

    /// <summary>
    /// Arc from an AutoCAD-style bulge: bulge = tan(sweep / 4). Positive bulge bends left
    /// (counterclockwise), negative bends right. Same convention as polyline arc segments.
    /// </summary>
    public static PlanArc? FromBulge(PlanPoint s, PlanPoint e, double bulge)
    {
        double chord = Dist(s, e);
        if (Math.Abs(bulge) < 1e-12 || chord <= 1e-9) return null;
        double sweep = 4 * Math.Atan(Math.Abs(bulge));
        double radius = chord / (2 * Math.Sin(sweep / 2));
        return FromSide(s, e, radius, sweep, bendLeft: bulge > 0);
    }

    private static PlanArc FromSide(PlanPoint s, PlanPoint e, double radius, double sweep, bool bendLeft)
    {
        double dx = e.X - s.X, dy = e.Y - s.Y, chord = Math.Sqrt(dx * dx + dy * dy);
        // EDU: The center sits on the line square to the chord through its midpoint, at
        // distance r*cos(sweep/2). For arcs over 180 degrees cos is negative, which puts the
        // center on the other side automatically.
        double h = radius * Math.Cos(sweep / 2);
        double nx = -dy / chord, ny = dx / chord;           // unit normal, pointing left of start->end
        if (!bendLeft) { nx = -nx; ny = -ny; }
        var center = new PlanPoint((s.X + e.X) / 2 + nx * h, (s.Y + e.Y) / 2 + ny * h);
        double start = Math.Atan2(s.Y - center.Y, s.X - center.X);
        return new PlanArc(center, radius, start, bendLeft ? sweep : -sweep);
    }

    /// <summary>
    /// Clip the arc against a boundary: split it into equal pieces no longer than
    /// <paramref name="maxPiece"/>, clip each piece as a straight line, and join the results.
    /// Spans come back as fractions of the ARC length, so elevation interpolation works
    /// exactly as for a straight pipe (the slope is constant along the arc).
    /// </summary>
    public ClipResult Clip(Func<PlanPoint, PlanPoint, ClipResult> clipLine, double maxPiece)
    {
        int n = Math.Max(4, (int)Math.Ceiling(Length / maxPiece));
        var spans = new List<InsideSpan>();
        var prev = PointAt(0);
        for (int k = 0; k < n; k++)
        {
            var next = PointAt((k + 1.0) / n);
            foreach (var piece in clipLine(prev, next).Spans)
            {
                // Piece k covers [k/n, (k+1)/n] of the arc; map its local 0-1 span into that range.
                double t0 = (k + piece.T0) / n, t1 = (k + piece.T1) / n;
                if (spans.Count > 0 && t0 - spans[^1].T1 <= 1e-9)
                    spans[^1] = spans[^1] with { T1 = t1 };
                else
                    spans.Add(new InsideSpan(t0, t1));
            }
            prev = next;
        }
        return new ClipResult { Spans = spans };
    }

    /// <summary>Plan bounding box of the arc, by sampling.</summary>
    public (double MinX, double MinY, double MaxX, double MaxY) Box()
    {
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        for (int i = 0; i <= 64; i++)
        {
            var p = PointAt(i / 64.0);
            minX = Math.Min(minX, p.X); maxX = Math.Max(maxX, p.X);
            minY = Math.Min(minY, p.Y); maxY = Math.Max(maxY, p.Y);
        }
        return (minX, minY, maxX, maxY);
    }

    private static double Dist(PlanPoint a, PlanPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
}
