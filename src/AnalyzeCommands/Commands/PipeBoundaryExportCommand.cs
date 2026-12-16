using AnalyzeCommands.PipeExport;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Core.Application;

// EDU: This assembly attribute tells AutoCAD which class holds the commands, so it
// doesn't have to scan every type in the DLL on load.
[assembly: CommandClass(typeof(AnalyzeCommands.Commands.PipeBoundaryExportCommand))]

namespace AnalyzeCommands.Commands;

public class PipeBoundaryExportCommand
{
    /// <summary>
    /// PIPEBOUNDEXPORT: pick a closed polyline, export every gravity and pressure
    /// network part inside it to Excel, with pipes clipped at the boundary.
    /// Read-only: the drawing is not modified.
    /// </summary>
    [CommandMethod("ANALYZE", "PIPEBOUNDEXPORT", CommandFlags.Modal)]
    public void Run()
    {
        var doc = AcApp.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        var ed = doc.Editor;
        var db = doc.Database;

        // EDU: DBMOD is AutoCAD's "drawing has unsaved changes" flag. Reading it before
        // and after lets the command prove it didn't modify the drawing.
        int dbmodBefore = Convert.ToInt32(AcApp.GetSystemVariable("DBMOD"));

        // ---- Pick the boundary --------------------------------------------------
        var peo = new PromptEntityOptions("\nSelect a closed polyline as the boundary: ");
        // EDU: AddAllowedClass(type, true) accepts only that exact class. Picking anything
        // else prints the reject message and asks again, without ending the command.
        peo.SetRejectMessage("\nOnly polylines (PLINE) can be used as the boundary. Pick a polyline.");
        peo.AddAllowedClass(typeof(Polyline), true);
        var per = ed.GetEntity(peo);
        if (per.Status != PromptStatus.OK) return;

        // ---- Collect (read-only transaction) ------------------------------------
        ExportResult result;
        try
        {
            // EDU: A Transaction groups database access. Objects opened through it are
            // closed automatically when it ends. Every object here is opened ForRead.
            // Commit (rather than Abort) is used because, with nothing changed, it does
            // nothing to the drawing and is the cheaper way to end a transaction.
            using var tr = db.TransactionManager.StartTransaction();
            result = PipeBoundaryCollector.Collect(db, tr, per.ObjectId);
            tr.Commit();
        }
        catch (System.Exception ex)
        {
            // EDU: "System.Exception" is written in full because Autodesk.AutoCAD.Runtime
            // also has a class named Exception, and the short name would be ambiguous.
            ed.WriteMessage($"\nExport failed while reading the drawing: {ex.Message}");
            return;
        }

        if (result.Sheets.Count == 0)
        {
            // The boundary was rejected; the reason is in Warnings.
            foreach (var w in result.Warnings) ed.WriteMessage($"\n{w}");
            return;
        }

        int partCount = result.Sheets.Sum(s => s.Rows.Count);
        ed.WriteMessage($"\nFound {partCount} pipe network part(s) inside the boundary.");
        if (partCount == 0)
        {
            foreach (var w in result.Warnings) ed.WriteMessage($"\nNote: {w}");
            ed.WriteMessage("\nNothing to export.");
            return;
        }

        // ---- Output path: Downloads folder, timestamped -------------------------
        // Temporary: a save dialog comes back in a later version. The timestamp means a
        // previous export that's still open in Excel never blocks a new one.
        string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        string outPath = Path.Combine(downloads,
            $"{Path.GetFileNameWithoutExtension(doc.Name)}_PipeExport_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx");

        // ---- Write ----------------------------------------------------------------
        try
        {
            Directory.CreateDirectory(downloads);
            ExcelExporter.Write(outPath, result);
        }
        // EDU: Catch order matters: FileNotFoundException is a kind of IOException, so the
        // more specific one must come first or the general handler would swallow it.
        catch (FileNotFoundException ex)
        {
            ed.WriteMessage($"\nA support DLL failed to load: {ex.FileName ?? ex.Message}" +
                            $"\nMake sure every DLL from the build output folder is next to AnalyzeCommands.dll.");
            return;
        }
        catch (IOException ex)
        {
            ed.WriteMessage($"\nCould not write {outPath}. Is a file with that name open in Excel?\n({ex.Message})");
            return;
        }

        // ---- Report -------------------------------------------------------------------
        foreach (var w in result.Warnings) ed.WriteMessage($"\nNote: {w}");
        foreach (var (label, value) in result.Summary.Where(s => s.Label.Contains("exported") || s.Label.StartsWith("Time")))
            ed.WriteMessage($"\n  {label}: {value}");
        ed.WriteMessage($"\nExport saved: {outPath}");

        int dbmodAfter = Convert.ToInt32(AcApp.GetSystemVariable("DBMOD"));
        if (dbmodAfter != dbmodBefore)
            ed.WriteMessage("\nWARNING: the drawing was flagged as changed during the export. " +
                            "Run UNDO once to restore it, and please report this.");
    }
}
