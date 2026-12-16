using System.Reflection;
using AnalyzeCommands.PipeExport;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Core.Application;
using CivilPipe = Autodesk.Civil.DatabaseServices.Pipe;
using PressurePipe = Autodesk.Civil.DatabaseServices.PressurePipe;

// EDU: One DLL can hold several command classes; each needs its own CommandClass attribute.
[assembly: CommandClass(typeof(AnalyzeCommands.Commands.PipeCurveInfoCommand))]

namespace AnalyzeCommands.Commands;

/// <summary>
/// PIPECURVEINFO: diagnostic. Pick a pipe; lists every property and method the Civil 3D
/// API exposes on it (including geometry the export skips), then how the export resolves
/// its curve. Output goes to the command line only, never to a file. Read-only.
/// </summary>
public class PipeCurveInfoCommand
{
    [CommandMethod("ANALYZE", "PIPECURVEINFO", CommandFlags.Modal)]
    public void Run()
    {
        var doc = AcApp.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        var ed = doc.Editor;

        var peo = new PromptEntityOptions("\nSelect a pipe (gravity or pressure): ");
        peo.SetRejectMessage("\nThat is not a pipe.");
        peo.AddAllowedClass(typeof(CivilPipe), false);
        peo.AddAllowedClass(typeof(PressurePipe), false);
        var per = ed.GetEntity(peo);
        if (per.Status != PromptStatus.OK) return;

        using var tr = doc.Database.TransactionManager.StartTransaction();
        var pipe = (Entity)tr.GetObject(per.ObjectId, OpenMode.ForRead);
        var type = pipe.GetType();
        ed.WriteMessage($"\n===== {type.FullName} =====");

        // ---- Properties: every public one declared by a Civil 3D class --------------------
        ed.WriteMessage("\n--- Properties (name : type = value) ---");
        foreach (var p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                              .Where(p => IsCivil(p.DeclaringType) && p.GetIndexParameters().Length == 0)
                              .OrderBy(p => p.Name))
        {
            ed.WriteMessage($"\n{p.Name} : {p.PropertyType.Name} = {Read(() => p.GetValue(pipe))}");
            // One level deeper for curve/geometry objects, which is where an arc center would live.
            if (LooksLikeGeometry(p.PropertyType)) DumpObject(ed, Read(() => p.GetValue(pipe)), "    ");
        }

        // ---- Methods: names and parameters only; none are called --------------------------
        ed.WriteMessage("\n--- Methods (not called) ---");
        foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                              .Where(m => IsCivil(m.DeclaringType) && !m.IsSpecialName)
                              .OrderBy(m => m.Name))
        {
            string args = string.Join(", ", m.GetParameters().Select(a => $"{a.ParameterType.Name} {a.Name}"));
            ed.WriteMessage($"\n{m.ReturnType.Name} {m.Name}({args})");
        }

        // ---- What the export will do with it ---------------------------------------------------
        ed.WriteMessage("\n--- Export curve handling ---");
        var start = PropertyHarvester.TryGet<Point3d?>(pipe, "StartPoint");
        var end = PropertyHarvester.TryGet<Point3d?>(pipe, "EndPoint");
        if (start == null || end == null)
        {
            ed.WriteMessage("\nNo StartPoint/EndPoint found.");
        }
        else
        {
            foreach (var (name, _) in CurveResolver.FindCenters(pipe))
                ed.WriteMessage($"\nCenter-point property found: {name}");
            var res = CurveResolver.Resolve(pipe, start.Value, end.Value);
            if (res == null)
            {
                ed.WriteMessage("\nCurve not resolved (straight pipe, or no radius/length/extents).");
            }
            else
            {
                double deg = res.Arc.Sweep * 180 / Math.PI;
                ed.WriteMessage($"\nBend: {(deg > 0 ? "left (counterclockwise)" : "right (clockwise)")}, " +
                                $"sweep {Math.Abs(deg):0.##} deg, radius {res.Arc.Radius:0.##}, arc length {res.Arc.Length:0.##}");
                ed.WriteMessage($"\nDirection from: {res.Source}{(res.Uncertain ? " (uncertain)" : "")}");
                ed.WriteMessage($"\nCompare: Length2D = {PropertyHarvester.TryGetDouble(pipe, "Length2D"):0.##}");
            }
        }
        ed.WriteMessage("\n(Values above are shown on screen only and are not exported.)");
        tr.Commit();
    }

    private static void DumpObject(Editor ed, object? obj, string indent)
    {
        if (obj == null || obj is string) return;
        foreach (var p in obj.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
                             .Where(p => p.GetIndexParameters().Length == 0))
            ed.WriteMessage($"\n{indent}{p.Name} : {p.PropertyType.Name} = {Read(() => p.GetValue(obj))}");
    }

    private static bool IsCivil(Type? t) => t?.Namespace?.StartsWith("Autodesk.Civil", StringComparison.Ordinal) == true;

    private static bool LooksLikeGeometry(Type t) =>
        t.IsClass && t != typeof(string) &&
        (t.Name.Contains("Curve") || t.Name.Contains("Arc") || t.Name.Contains("Geometry"));

    private static string Read(Func<object?> get)
    {
        try { return get()?.ToString() ?? "(null)"; }
        catch (System.Exception ex) { return $"(error: {ex.GetType().Name})"; }
    }
}
