using Autodesk.AutoCAD.DatabaseServices;

namespace AnalyzeCommands.PipeExport;

/// <summary>Turns a closed AutoCAD polyline into a BoundaryPolygon, breaking arc
/// segments into short straight pieces.</summary>
public static class PolylineBoundaryBuilder
{
    /// <summary>
    /// Build the boundary. Returns null and sets <paramref name="error"/> if the
    /// polyline isn't usable as a boundary.
    /// </summary>
    /// <param name="maxArcPiece">Longest straight piece used to approximate an arc,
    /// in drawing units (0.25 ft, or the metric equivalent).</param>
    public static BoundaryPolygon? Build(Polyline pl, double maxArcPiece, out int arcPieces, out string? error)
    {
        arcPieces = 0;
        error = null;
        int n = pl.NumberOfVertices;

        // EDU: A polyline can look closed without its Closed flag set, when the last vertex
        // sits on the first. Accept both; BoundaryPolygon drops the duplicate vertex.
        bool closedByFlag = pl.Closed;
        bool closedByGeometry = n > 2 && pl.GetPoint3dAt(0).DistanceTo(pl.GetPoint3dAt(n - 1)) < 1e-6;
        if (!closedByFlag && !closedByGeometry)
        {
            error = "The polyline is not closed. Close it (PEDIT > Close) or pick a closed one.";
            return null;
        }

        // A closed-flag polyline has n segments (the last runs back to vertex 0); an open one has n - 1.
        int segmentCount = closedByFlag ? n : n - 1;
        var pts = new List<PlanPoint>();

        for (int i = 0; i < segmentCount; i++)
        {
            // EDU: GetPoint3dAt returns world (WCS) coordinates even if the polyline was drawn
            // in a rotated UCS. GetPoint2dAt would return its own object coordinates (OCS),
            // which would not line up with the pipes.
            var p = pl.GetPoint3dAt(i);
            pts.Add(new PlanPoint(p.X, p.Y));

            if (pl.GetSegmentType(i) != SegmentType.Arc) continue;

            // EDU: Curve parameters on a polyline are vertex numbers: parameter i is vertex i,
            // i + 0.5 is halfway along segment i. Converting to distances lets us step along
            // the arc in equal lengths with GetPointAtDist.
            double d0 = pl.GetDistanceAtParameter(i);
            double d1 = pl.GetDistanceAtParameter(i + 1);
            double arcLength = d1 - d0;
            int pieces = Math.Max(2, (int)Math.Ceiling(arcLength / maxArcPiece));
            for (int k = 1; k < pieces; k++)
            {
                var a = pl.GetPointAtDist(d0 + arcLength * k / pieces);
                pts.Add(new PlanPoint(a.X, a.Y));
            }
            arcPieces += pieces;
        }

        if (pts.Count < 3)
        {
            error = "The polyline has fewer than 3 distinct vertices.";
            return null;
        }
        return new BoundaryPolygon(pts);
    }
}
