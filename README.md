# Analyze-Commands
Custom commands that are used for quick property analysis in Civil3D

Target: Civil 3D 2025 on the .NET 10 update line (Civil 3D 2025.2.7 or later), `net10.0-windows`.

## Commands

### PIPEBOUNDEXPORT
Pick a closed polyline. Every gravity and pressure network part inside it is exported to an .xlsx file:

| Sheet | Contents |
|---|---|
| Summary | Drawing, boundary info, counts, timings, warnings |
| Pipes | Gravity pipes touching the boundary. Lengths and elevations clipped at the boundary |
| Structures | Structures whose insertion point is inside |
| Pressure Pipes | Same clipping as gravity pipes |
| Fittings / Appurtenances | Parts whose insertion point is inside |

- **Clipped values** sit next to the originals (`Length2D` and `Length2D (Clipped)`). Calculated cells carry an Excel note with the original value.
- **Status** column: Inside, Clipped at start/end, Passes through, Multiple crossings, or Curved (curved pipes are flagged, not clipped).
- **No location data**: northing/easting, points, stations and offsets are excluded. Connections are given as part names.
- **Read-only**: everything is opened ForRead. The command compares `DBMOD` before and after and tells you to `UNDO` if the drawing was flagged as changed.
- **Xrefs**: parts inside xrefs are not included; the command warns when xrefs are present.
- **Arcs** in the boundary are split into 0.25 ft pieces (converted for metric drawings).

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
  PipeExport/
    PolylineBoundaryBuilder.cs   Polyline -> list of points (arcs split into short pieces)
    BoundaryPolygon.cs           Pure geometry: point-in-polygon and line clipping (no AutoCAD code)
    PipeBoundaryCollector.cs     Finds network parts, clips pipes, builds the rows
    PropertyHarvester.cs         Reflection: reads every Civil 3D property and part data field
    ExportModel.cs               Plain data classes: rows, cells, sheets, result
    ExcelExporter.cs             Writes the result to .xlsx with ClosedXML (no AutoCAD code)
```

Flow: **Command** → picks polyline → **Collector** (inside a read-only transaction) uses
**BoundaryBuilder** + **BoundaryPolygon** for geometry and **PropertyHarvester** for values →
produces an **ExportResult** → **ExcelExporter** writes it after the transaction is closed.

Comments marked `// EDU:` explain the concept behind a line of code, not just what it does.

## Things to verify on the first test
These depend on API details that couldn't be checked without Civil 3D:
1. **Build**: the pressure-network type names (`PressurePipe`, `PressureFitting`, `PressureAppurtenance`) and DLL paths in the .csproj.
2. **ClosedXML loads inside Civil 3D** without a `DocumentFormat.OpenXml` version conflict.
3. **Inverts**: `Start Invert (calc)` should match Civil 3D's Start Invert on an unclipped pipe
   (assumes pipe start/end points are at the centerline).
4. **Curved detection**: straight pipes must not show as Curved (assumes `Length2D` runs between the pipe's start and end points).
5. **Property sweep**: check that no location-type values slipped into the property columns.
