using System.Reflection;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace AnalyzeCommands.PipeExport;

/// <summary>
/// Works out the plan arc of a curved pipe. The pipe's ends, radius and length leave two
/// mirror-image arcs (bending left or right); this picks one, trying in order:
///   1. a Bulge property (pressure pipes have one; it gives the side directly)
///   2. a center-point property on the pipe or on a curve-geometry object it exposes
///   3. the pipe's bounding box (GeometricExtents), which sits on the side it bows toward
/// Everything is read-only. Coordinates are used internally and never exported.
/// </summary>
public static class CurveResolver
{
    /// <param name="Source">Which of the three methods decided the side.</param>
    /// <param name="Uncertain">True when the bounding box barely favours one side.</param>
    public sealed record Result(PlanArc Arc, string Source, bool Uncertain);

    public static Result? Resolve(Entity pipe, Point3d start, Point3d end)
    {
        var s = new PlanPoint(start.X, start.Y);
        var e = new PlanPoint(end.X, end.Y);

        // ---- 1. Bulge ----------------------------------------------------------------
        double? bulge = PropertyHarvester.TryGetDouble(pipe, "Bulge");
        if (bulge is double b && Math.Abs(b) > 1e-12 && PlanArc.FromBulge(s, e, b) is PlanArc fromBulge)
            return new Result(fromBulge, "Bulge property", false);

        double? radius = PropertyHarvester.TryGetDouble(pipe, "Radius");
        double? length = PropertyHarvester.TryGetDouble(pipe, "Length2D");
        if (radius == null || length == null ||
            !PlanArc.TryCandidates(s, e, radius.Value, length.Value, out var left, out var right))
            return null;

        // ---- 2. A center point ---------------------------------------------------------
        foreach (var (name, center) in FindCenters(pipe))
        {
            double dl = Dist(center, left.Center), dr = Dist(center, right.Center);
            // Accept only a point that really is one of the two centers.
            if (Math.Min(dl, dr) < Math.Max(0.01, radius.Value * 0.001))
                return new Result(dl < dr ? left : right, $"Center point ({name})", false);
        }

        // ---- 3. Bounding box -------------------------------------------------------------
        try
        {
            // EDU: GeometricExtents is the axis-aligned box around everything the entity draws.
            // A curve bowing left pushes the box left of the chord; bowing right pushes it right.
            var ext = pipe.GeometricExtents;
            var boxMid = new PlanPoint((ext.MinPoint.X + ext.MaxPoint.X) / 2, (ext.MinPoint.Y + ext.MaxPoint.Y) / 2);
            var lb = left.Box(); var rb = right.Box();
            var lMid = new PlanPoint((lb.MinX + lb.MaxX) / 2, (lb.MinY + lb.MaxY) / 2);
            var rMid = new PlanPoint((rb.MinX + rb.MaxX) / 2, (rb.MinY + rb.MaxY) / 2);
            double dl = Dist(boxMid, lMid), dr = Dist(boxMid, rMid);
            // Uncertain when the box is nearly as close to both candidates.
            bool uncertain = Math.Abs(dl - dr) < 0.1 * Dist(lMid, rMid);
            return new Result(dl < dr ? left : right, "Bounding box", uncertain);
        }
        catch
        {
            return null; // some entities have no extents; the pipe is then left unclipped
        }
    }

    /// <summary>
    /// Every readable point property with "Center" in its name, on the pipe and on any
    /// curve-geometry object the pipe exposes (by property, or a parameterless Get...Curve... method).
    /// </summary>
    public static IEnumerable<(string Name, PlanPoint Point)> FindCenters(object pipe)
    {
        var sources = new List<(string Prefix, object Obj)> { ("", pipe) };
        var type = pipe.GetType();

        foreach (var p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (p.GetIndexParameters().Length > 0 || !IsCurveType(p.PropertyType)) continue;
            if (TryRead(() => p.GetValue(pipe)) is object o) sources.Add((p.Name + ".", o));
        }
        foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            // Only "Get..." methods with no parameters: getters by convention, so calling them reads, not writes.
            if (m.IsSpecialName || m.GetParameters().Length > 0 || !m.Name.StartsWith("Get", StringComparison.Ordinal)
                || !IsCurveType(m.ReturnType)) continue;
            if (TryRead(() => m.Invoke(pipe, null)) is object o) sources.Add((m.Name + "().", o));
        }

        foreach (var (prefix, obj) in sources)
        {
            foreach (var p in obj.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (p.GetIndexParameters().Length > 0 || !p.Name.Contains("Center", StringComparison.OrdinalIgnoreCase)) continue;
                var v = TryRead(() => p.GetValue(obj));
                if (v is Point3d p3) yield return (prefix + p.Name, new PlanPoint(p3.X, p3.Y));
                else if (v is Point2d p2) yield return (prefix + p.Name, new PlanPoint(p2.X, p2.Y));
            }
        }
    }

    private static bool IsCurveType(Type t) =>
        t.IsClass && t != typeof(string) &&
        (t.Name.Contains("Curve", StringComparison.OrdinalIgnoreCase) || t.Name.Contains("Arc", StringComparison.Ordinal));

    private static object? TryRead(Func<object?> read)
    {
        try { return read(); } catch { return null; }
    }

    private static double Dist(PlanPoint a, PlanPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
}
