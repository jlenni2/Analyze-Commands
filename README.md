# Analyze-Commands
Custom commands that are used for quick property analysis in Civil3D

Target: Civil 3D 2025 on the .NET 10 update line (Civil 3D 2025.2.7 or later), `net10.0-windows`.

## Commands

### PIPEBOUNDEXPORT
1. Select one or more closed polylines as boundaries (pick, window or crossing; Shift+click removes).
   Polylines selected before starting the command are used directly.
2. Optionally select exclusion areas to cut out (Enter for none).
3. The parts found are highlighted. Answer `Yes` to export, `Open` to export and open in Excel, `No` to cancel.
4. Choose the file name and location (starts in the drawing's folder).

Every gravity and pressure network part inside is exported to an .xlsx file:

| Sheet | Contents |
|---|---|
| Summary | Boundaries used; quantity tables by utility (Storm / Sanitary / Water) and style: LF per pipe size, structure counts and depths, pressure parts; with several boundaries, the same per boundary. Then warnings and export details |
| Pipes, Structures, Pressure Pipes, Fittings, Appurtenances | Readable report: chosen columns, plain headers, angles in degrees |
| ... - All Data | Every property and part data field collected, for anything the report leaves out |

The utility category (Storm / Sanitary / Water) is found by keyword (`StyleClassifier.cs`), checking in order:
**style name**, then **part description** (catalog family, e.g. `STRM - RCP`), then **description**, then
**network name**. The first match decides. Parts whose part description points to a different utility than
their style are flagged (note on the Category cell). Anything unmatched is listed on the Summary.

Null structures stay on the Structures sheet but are not counted in the structure quantities.

Overlapping boundaries count each part once in the totals; the per-boundary tables give each boundary its own share.

- **Clipped values** sit next to the originals. Calculated cells are shaded yellow and carry an Excel note with the original value.
- **Status** column: Inside, Clipped at start/end, Passes through, Multiple crossings; "(curved)" for curved pipes.
- **Curved pipes** are clipped along their arc. The bend direction comes from a Bulge or center-point property
  if Civil 3D exposes one, otherwise from the pipe's bounding box (`Curve Direction From` column). Low-confidence
  cases are listed on the Summary.
- **No location data**: northing/easting, points, stations and offsets are excluded. Connections are given as part names.
- **Read-only**: everything is opened ForRead. The command compares `DBMOD` before and after and tells you to `UNDO` if the drawing was flagged as changed.
- **Xrefs**: parts inside xrefs are not included; the command warns when xrefs are present.
- **Arcs** in the boundary are split into 0.25 ft pieces (converted for metric drawings).

### PIPECURVEINFO (diagnostic)
Pick a pipe; lists every property and method Civil 3D exposes on it, and how the export resolves its curve.
Command line only, nothing is written to a file.

## Build and load
1. Open `src/AnalyzeCommands/AnalyzeCommands.csproj` in Visual Studio (or `dotnet build`).
   If Civil 3D isn't in `C:\Program Files\Autodesk\AutoCAD 2025\`, pass `-p:AcadDir="your\path\"`.
2. In Civil 3D: `NETLOAD` → `src\AnalyzeCommands\bin\Debug\net10.0-windows\AnalyzeCommands.dll`.
3. Run `PIPEBOUNDEXPORT`.

For autoloading, copy `bundle/AnalyzeCommands.bundle` to `%APPDATA%\Autodesk\ApplicationPlugins\`
and put the build output in its `Contents` folder.

## How the code is organized

```
src/AnalyzeCommands/
  Commands/PipeBoundaryExportCommand.cs   The command: prompts, transaction, save dialog, messages
  Commands/PipeCurveInfoCommand.cs        PIPECURVEINFO diagnostic
  PipeExport/
    PolylineBoundaryBuilder.cs   Polyline -> list of points (arcs split into short pieces)
    BoundaryPolygon.cs           Pure geometry: point-in-polygon and line clipping (no AutoCAD code)
    BoundaryRegion.cs            Several boundaries + exclusion areas treated as one shape
    PlanArc.cs                   Arc math for curved pipes: center, sampling, clipping (no AutoCAD code)
    CurveResolver.cs             Finds which way a curved pipe bends (bulge, center point, or extents)
    PipeBoundaryCollector.cs     Finds network parts, clips pipes, builds the rows
    PropertyHarvester.cs         Reflection: reads every Civil 3D property and part data field
    StyleClassifier.cs           Style name -> Storm / Sanitary / Water (edit keywords here)
    ExportModel.cs               Plain data classes: rows, cells, sheets, result
    ReportLayout.cs              Picks and renames columns for the readable report sheets
    QuantitySummary.cs           Builds the Summary tables (grouping and totals)
    ExcelExporter.cs             Writes the result to .xlsx with ClosedXML (no AutoCAD code)
```

Flow: **Command** → picks polyline → **Collector** (inside a read-only transaction) uses
**BoundaryBuilder** + **BoundaryPolygon** for geometry and **PropertyHarvester** for values →
produces an **ExportResult** → **ExcelExporter** (using **ReportLayout** and **QuantitySummary**)
writes it after the transaction is closed. Plugin startup (`PluginInit.cs`) lets .NET find
ClosedXML's DLLs in the plugin folder.

Comments marked `// EDU:` explain the concept behind a line of code, not just what it does.

## Things to verify on the first test
These depend on API details that couldn't be checked without Civil 3D:
1. **Build**: the pressure-network type names (`PressurePipe`, `PressureFitting`, `PressureAppurtenance`) and DLL paths in the .csproj.
2. **ClosedXML loads inside Civil 3D** without a `DocumentFormat.OpenXml` version conflict.
3. **Inverts**: `Start Invert (calc)` should match Civil 3D's Start Invert on an unclipped pipe
   (assumes pipe start/end points are at the centerline).
4. **Curved detection**: straight pipes must not show as Curved (assumes `Length2D` runs between the pipe's start and end points).
5. **Property sweep**: check that no location-type values slipped into the property columns.
