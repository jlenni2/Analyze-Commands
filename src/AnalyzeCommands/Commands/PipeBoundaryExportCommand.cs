using System.Diagnostics;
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
    // EDU: A static field lives as long as AutoCAD runs (not per command call), so the
    // confirm prompt can offer last time's answer as its default.
    private static string _lastChoice = "Yes";

    /// <summary>
    /// PIPEBOUNDEXPORT: select one or more closed polylines (and optional exclusion areas),
    /// export every gravity and pressure network part inside to Excel, with pipes clipped
    /// at the boundaries. Read-only: the drawing is not modified.
    /// </summary>
    // EDU: UsePickSet lets the command use objects selected BEFORE it started
    // (the "pickfirst" selection), the way ERASE or MOVE do.
    [CommandMethod("ANALYZE", "PIPEBOUNDEXPORT", CommandFlags.Modal | CommandFlags.UsePickSet)]
    public void Run()
    {
        var doc = AcApp.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        var ed = doc.Editor;
        var db = doc.Database;

        // EDU: DBMOD is AutoCAD's "drawing has unsaved changes" flag. Reading it before
        // and after lets the command prove it didn't modify the drawing.
        int dbmodBefore = Convert.ToInt32(AcApp.GetSystemVariable("DBMOD"));

        // ---- 1. Boundaries: pre-selected polylines, or ask -------------------------
        var includeIds = new List<ObjectId>();
        var implied = ed.SelectImplied();
        if (implied.Status == PromptStatus.OK)
        {
            includeIds = KeepPolylines(implied.Value.GetObjectIds(), ed);
            ed.SetImpliedSelection(Array.Empty<ObjectId>()); // clear the grips
            if (includeIds.Count > 0)
                ed.WriteMessage($"\nUsing {includeIds.Count} pre-selected polyline(s) as boundaries.");
        }
        if (includeIds.Count == 0)
        {
            var ids = Select(ed,
                "\nSelect boundary polylines (pick, window or crossing; Shift+click removes): ",
                allowEmpty: false);
            if (ids == null) return;
            includeIds = KeepPolylines(ids, ed);
            if (includeIds.Count == 0)
            {
                ed.WriteMessage("\nNo polylines selected. Boundaries must be closed polylines (PLINE).");
                return;
            }
        }

        // ---- 2. Exclusion areas (optional) ------------------------------------------
        var excludeIds = new List<ObjectId>();
        var exIds = Select(ed, "\nSelect exclusion areas to cut out, or press Enter for none: ", allowEmpty: true);
        if (exIds == null) return; // Esc cancels the command
        if (exIds.Length > 0)
        {
            excludeIds = KeepPolylines(exIds, ed);
            int overlap = excludeIds.RemoveAll(includeIds.Contains);
            if (overlap > 0)
                ed.WriteMessage($"\n{overlap} polyline(s) were already boundaries and are not used as exclusions.");
        }

        // ---- 3. Collect (read-only transaction) ------------------------------------
        ExportResult result;
        var exportedIds = new List<ObjectId>();
        try
        {
            // EDU: A Transaction groups database access. Objects opened through it are
            // closed automatically when it ends. Every object here is opened ForRead.
            // Commit (rather than Abort) is used because, with nothing changed, it does
            // nothing to the drawing and is the cheaper way to end a transaction.
            using var tr = db.TransactionManager.StartTransaction();
            result = PipeBoundaryCollector.Collect(db, tr, includeIds, excludeIds, exportedIds);
            tr.Commit();
        }
        catch (System.Exception ex)
        {
            // EDU: "System.Exception" is written in full because Autodesk.AutoCAD.Runtime
            // also has a class named Exception, and the short name would be ambiguous.
            ed.WriteMessage($"\nExport failed while reading the drawing: {ex.Message}");
            return;
        }

        foreach (var w in result.Warnings) ed.WriteMessage($"\nNote: {w}");
        if (result.Sheets.Count == 0) return; // no usable boundary; the reason is in Warnings

        int partCount = result.Sheets.Sum(s => s.Rows.Count);
        if (partCount == 0)
        {
            ed.WriteMessage("\nNo pipe network parts found inside the boundaries. Nothing to export.");
            return;
        }
        ed.WriteMessage("\nFound: " + string.Join(", ",
            result.Sheets.Where(s => s.Rows.Count > 0).Select(s => $"{s.Rows.Count} {s.Name.ToLowerInvariant()}")));

        // ---- 4. Highlight what was found and confirm -----------------------------------
        string choice;
        SetHighlight(db, exportedIds, on: true);
        try
        {
            var pko = new PromptKeywordOptions($"\nExport {partCount} highlighted part(s)?");
            pko.Keywords.Add("Yes");
            pko.Keywords.Add("Open");   // export, then open the file in Excel
            pko.Keywords.Add("No");
            pko.Keywords.Default = _lastChoice;
            pko.AllowNone = true;       // Enter takes the default
            var pkr = ed.GetKeywords(pko);
            if (pkr.Status == PromptStatus.Cancel) return;
            choice = pkr.Status == PromptStatus.None || string.IsNullOrEmpty(pkr.StringResult)
                ? _lastChoice : pkr.StringResult;
        }
        finally
        {
            // EDU: "finally" runs whether the try block finishes, returns early or throws,
            // so the highlight is always cleared, even if the user presses Esc.
            SetHighlight(db, exportedIds, on: false);
        }
        if (choice == "No") return;
        _lastChoice = choice;

        // ---- 5. Where to save: dialog opens in the drawing's folder ------------------------
        string drawingName = Path.GetFileNameWithoutExtension(doc.Name);
        var pso = new PromptSaveFileOptions("\nSave pipe export as")
        {
            Filter = "Excel Workbook (*.xlsx)|*.xlsx",
            InitialFileName = $"{drawingName}_PipeExport_{DateTime.Now:yyyyMMdd}.xlsx",
        };
        // A drawing that was never saved has no folder yet; start in Documents instead.
        string? folder = doc.IsNamedDrawing ? Path.GetDirectoryName(db.Filename) : null;
        pso.InitialDirectory = !string.IsNullOrEmpty(folder)
            ? folder
            : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

        var pfr = ed.GetFileNameForSave(pso);
        if (pfr.Status != PromptStatus.OK) return;
        string outPath = pfr.StringResult;
        if (!outPath.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase)) outPath += ".xlsx";

        // ---- 6. Write ------------------------------------------------------------------
        try
        {
            ExcelExporter.Write(outPath, result);
        }
        // EDU: Catch order matters: FileNotFoundException is a kind of IOException, so the
        // more specific one must come first or the general handler would swallow it.
        catch (FileNotFoundException ex)
        {
            ed.WriteMessage($"\nA support DLL failed to load: {ex.FileName ?? ex.Message}" +
                            "\nMake sure every DLL from the build output folder is next to AnalyzeCommands.dll.");
            return;
        }
        catch (IOException ex)
        {
            ed.WriteMessage($"\nCould not write {outPath}. Is that file open in Excel? Close it and run the command again.\n({ex.Message})");
            return;
        }

        // ---- 7. Report -------------------------------------------------------------------
        foreach (var (label, value) in result.Summary.Where(s => s.Label.StartsWith("Time")))
            ed.WriteMessage($"\n  {label}: {value}");
        ed.WriteMessage($"\nExport saved: {outPath}");

        if (choice == "Open")
        {
            try
            {
                // EDU: UseShellExecute = true asks Windows to open the file with its default
                // program (Excel for .xlsx), the same as double-clicking it.
                Process.Start(new ProcessStartInfo(outPath) { UseShellExecute = true });
            }
            catch (System.Exception ex)
            {
                ed.WriteMessage($"\nSaved, but could not open it automatically: {ex.Message}");
            }
        }

        int dbmodAfter = Convert.ToInt32(AcApp.GetSystemVariable("DBMOD"));
        if (dbmodAfter != dbmodBefore)
            ed.WriteMessage("\nWARNING: the drawing was flagged as changed during the export. " +
                            "Run UNDO once to restore it, and please report this.");
    }

    /// <summary>
    /// Ask for a selection. Returns null if the user pressed Esc; an empty array if
    /// <paramref name="allowEmpty"/> and they pressed Enter without selecting.
    /// </summary>
    private static ObjectId[]? Select(Editor ed, string message, bool allowEmpty)
    {
        // EDU: GetSelection gives the standard AutoCAD selection: pick, window, crossing,
        // fence, Shift+click to remove, R/A to switch Remove/Add mode, Enter to finish.
        var pso = new PromptSelectionOptions
        {
            MessageForAdding = message,
            MessageForRemoval = "\nSelect objects to remove: ",
        };
        var res = ed.GetSelection(pso);
        return res.Status switch
        {
            PromptStatus.OK => res.Value.GetObjectIds(),
            // Enter with nothing selected comes back as Error, not None.
            PromptStatus.Error or PromptStatus.None when allowEmpty => Array.Empty<ObjectId>(),
            _ => null,
        };
    }

    /// <summary>
    /// Keep only polylines (LWPOLYLINE) and say how many other objects were ignored.
    /// Whether each polyline is closed is checked later, with a warning per rejected one.
    /// </summary>
    private static List<ObjectId> KeepPolylines(ObjectId[] ids, Editor ed)
    {
        // EDU: ObjectClass tells an object's type without opening it, so this check needs
        // no transaction. IsDerivedFrom also accepts classes based on Polyline.
        var polylineClass = RXObject.GetClass(typeof(Polyline));
        var keep = ids.Where(id => id.ObjectClass.IsDerivedFrom(polylineClass)).Distinct().ToList();
        int ignored = ids.Length - keep.Count;
        if (ignored > 0)
            ed.WriteMessage($"\n{ignored} object(s) ignored: only polylines (PLINE) can be boundaries.");
        return keep;
    }

    /// <summary>
    /// Turn the selection-style highlight on or off. Display only: nothing in the
    /// drawing database changes, so the drawing is not marked as modified.
    /// </summary>
    private static void SetHighlight(Database db, List<ObjectId> ids, bool on)
    {
        using var tr = db.TransactionManager.StartTransaction();
        foreach (var id in ids)
        {
            if (tr.GetObject(id, OpenMode.ForRead) is not Entity ent) continue;
            if (on) ent.Highlight(); else ent.Unhighlight();
        }
        tr.Commit();
    }
}
