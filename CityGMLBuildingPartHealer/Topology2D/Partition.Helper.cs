using CityGmlGeometry;

using System.Buffers;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Text;

using static CityGmlGeometry.VectorExtensions;

namespace CityGMLBuildingPartHealer.Topology2D;


public sealed partial class Partition
{
    public static readonly Vector128<double> MaxGridLimit = Vector128.Create((double)(MaxCoordinate));

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static bool TryDetermineGridScale(
        Vector128<double> min,
        Vector128<double> max,
        double tolerance,
        out Vector128<double> scaleToInteger,
        out Vector128<double> scaleToDouble,
        out double deduplicationTolerance,
        out Vector128<long> maxIntegerCoords)
    {
        // 1. Die echte Ausdehnung (Breite und Höhe) im Raum parallel berechnen
        Vector128<double> size = max - min;
        double sizeX = size.GetElement(0);
        double sizeY = size.GetElement(1);

        // 2. Wunsch-Skalierung berechnen (10-mal feiner als die Toleranz)
        // Beispiel: Toleranz 0.001 m -> Wunsch-Zellengröße 0.0001 m -> Faktor 10000.0
        double targetScale = 1.0 / (tolerance / 10.0);

        // 3. Prüfen, ob die größte Ausdehnung mit dieser Skalierung das Int32-Limit sprengt
        double maxExtent = Math.Max(sizeX, sizeY);

        if (maxExtent * targetScale > (int.MaxValue - 1))
        {
            // Die Geometrie ist zu groß für den Wunsch-Faktor! 
            // Wir versuchen dynamisch den maximal erlaubten Faktor für dieses Polygon zu berechnen:
            targetScale = (int.MaxValue - 1) / maxExtent;

            // Sicherheitsprüfung: Ist dieser Notfall-Faktor immer noch feiner oder gleich der Toleranz?
            // Wenn das Raster gröber als die Toleranz werden müsste, versagt das System.
            if (targetScale < (1.0 / tolerance))
            {
                scaleToInteger = Vector128<double>.Zero;
                scaleToDouble = Vector128<double>.Zero;
                deduplicationTolerance = 0.0;
                maxIntegerCoords = Vector128<long>.Zero;
                return false; // Polygon ist schlicht zu riesig für diesen Zahlenraum
            }
        }

        // 4. Die finalen Ausgabeparameter im Register und als Skalar aufbauen
        scaleToInteger = Vector128.Create(targetScale);
        scaleToDouble = Vector128.Create(1.0 / targetScale);

        // Die Toleranz umgerechnet in Gittereinheiten für deine "DeduplicateAndAverage"-Methode
        deduplicationTolerance = tolerance * targetScale;

        // 5. Maximale Ganzzahlen-Koordinaten berechnen, die real auftreten werden
        // Wir skalieren die tatsächliche maximale Ausdehnung und runden sie mathematisch korrekt
        Vector128<double> scaledMax = size * scaleToInteger;
        Vector128<double> roundedMax = Vector128.Ceiling(scaledMax);
        maxIntegerCoords = Vector128.ConvertToInt64(roundedMax);

        return true;
    }


    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static Vector128<long>[] DeduplicateAndAverage(
        ReadOnlySpan<Vector128<double>> inputPoints,
        Vector128<double> min,
        Vector128<double> scaleToInteger,
        double deduplicationTolerance,
        out int[] mapping)
    {
        int vertexCount = inputPoints.Length;
        mapping = new int[vertexCount];
        if (vertexCount == 0) return [];

        // 1. Alle Punkte mithilfe der vorbereiteten Werte in das feine Integer-Gitter konvertieren
        // Nutzt deine optimierte ToIntegerGrid-Logik parallel im Register
        var gridPoints = new Vector128<long>[vertexCount];
        for (int i = 0; i < vertexCount; i++)
        {
            gridPoints[i] = inputPoints[i].ToIntegerGrid(min, scaleToInteger);
        }

        // Toleranz quadratisch im Integer-Raum (Gittereinheiten) berechnen
        long toleranceUnits = (long)deduplicationTolerance;
        long toleranceUnitsSq = toleranceUnits * toleranceUnits;

        // 2. Union-Find (Disjoint Set) Strukturen mieten (GC-Schonung)
        int[] parents = ArrayPool<int>.Shared.Rent(vertexCount);
        int[] sizes = ArrayPool<int>.Shared.Rent(vertexCount);
        for (int i = 0; i < vertexCount; i++)
        {
            parents[i] = i;
            sizes[i] = 1;
        }

        // 3. Cluster im Integer-Raum bestimmen (O(N²) - bei max. 280 Punkten unter 1µs!)
        // Da wir mit den originalen Grid-Koordinaten vergleichen, bleibt die Metrik absolut starr
        for (int i = 0; i < vertexCount; i++)
        {
            var pI = gridPoints[i];
            for (int j = 0; j < i; j++)
            {
                var diff = pI - gridPoints[j];
                long distSq = Vector128.Dot(diff, diff);

                if (distSq <= toleranceUnitsSq)
                {
                    Union(parents, sizes, i, j);
                }
            }
        }

        // 4. Eindeutige Indizes vergeben und Schwerpunkte aufbauen
        int[] rootToNext = ArrayPool<int>.Shared.Rent(vertexCount);
        Array.Fill(rootToNext, -1);

        var sums = ArrayPool<Vector128<long>>.Shared.Rent(vertexCount);
        Array.Fill(sums, Vector128<long>.Zero);
        int[] counts = ArrayPool<int>.Shared.Rent(vertexCount);
        Array.Fill(counts, 0);

        int uniqueCount = 0;

        for (int i = 0; i < vertexCount; i++)
        {
            int root = FindRoot(parents, i);
            if (rootToNext[root] < 0)
            {
                rootToNext[root] = uniqueCount++;
            }

            int finalIdx = rootToNext[root];
            mapping[i] = finalIdx; // Mapping für dein Dreiecksnetz

            sums[finalIdx] += gridPoints[i];
            counts[finalIdx]++;
        }

        // 5. Die gemittelten finalen Integer-Punkte berechnen
        var finalVertices = new Vector128<long>[uniqueCount];
        for (int i = 0; i < uniqueCount; i++)
        {
            // Ganzzahl-Mittelung (Schwerpunktbildung im Grid)
            var avg = sums[i] / counts[i];
            finalVertices[i] = avg;
        }

        // Ressourcen wieder sauber an den Pool zurückgeben
        ArrayPool<int>.Shared.Return(parents);
        ArrayPool<int>.Shared.Return(sizes);
        ArrayPool<int>.Shared.Return(rootToNext);
        ArrayPool<Vector128<long>>.Shared.Return(sums);
        ArrayPool<int>.Shared.Return(counts);

        return finalVertices;
    }

    private static int FindRoot(int[] parents, int i)
    {
        while (i != parents[i])
        {
            parents[i] = parents[parents[i]]; // Path compression
            i = parents[i];
        }
        return i;
    }

    private static void Union(int[] parents, int[] sizes, int i, int j)
    {
        int rootI = FindRoot(parents, i);
        int rootJ = FindRoot(parents, j);
        if (rootI != rootJ)
        {
            if (sizes[rootI] < sizes[rootJ])
            {
                parents[rootI] = rootJ;
                sizes[rootJ] += sizes[rootI];
            }
            else
            {
                parents[rootJ] = rootI;
                sizes[rootI] += sizes[rootJ];
            }
        }
    }



    static readonly ImmutableArray<string> ColorPalette = ["#0057d9", "#4aa3ff", "#ffd6a5", "#ff9a3c"];

    public void WriteSvg(string filename, ReadOnlySpan<int> windingNumbers)
    {
        var inv = CultureInfo.InvariantCulture;
        var range = MaxVector - MinVector;
        double viewWidth = range[0];
        double viewHeight = range[1];
        double scale = Math.Max(viewWidth, viewHeight); // Referenz für Radien/Stärken

        // Margin in world units (nicht mehr an ein fixes targetSize gebunden)
        double margin = Math.Max(1e-6, scale * 0.05);

        (string x, string y) XandY(SubVertex v)
        {
            var pt = v.Point - MinVector;
            double vx = pt[0];
            double vy = -pt[1]; // invert Y, vertices liegen in [0..viewWidth] ox [-viewHeight..0]
            return (vx.ToString("F2", inv), vy.ToString("F2", inv));
        }

        string FormatWorldCoord(SubVertex v)
        {
            var pt = v.Point;
            return FormattableString.Invariant($"({pt[0]}, {pt[1]})");
        }

        // Legend dimensions (placed outside the mesh area), in world units
        double legendWidth = scale * 0.35;
        double legendHeight = scale * 0.45;
        double legendMargin = margin * 0.5;

        // Adaptive sizing based on mesh density
        int vertexCount = SubVertices.Count;
        double densityFactor = Math.Max(0.3, Math.Min(1.0, 100.0 / Math.Sqrt(Math.Max(1, vertexCount))));

        double strokeWidth = Math.Max(1e-6, scale * 0.001 * densityFactor);
        double constraintStrokeWidth = strokeWidth * 2.5;
        double boundaryStrokeWidth = strokeWidth * 2;
        double vertexRadius = Math.Max(0.001, scale * 0.004 * densityFactor);
        double inexactVertexRadius = vertexRadius * 1.3;
        double hoverStrokeWidth = strokeWidth * 4;
        double hoverRadius = vertexRadius * 2;

        // Extended viewBox to accommodate legend
        double totalWidth = viewWidth + (2 * margin) + legendWidth + legendMargin;
        double totalHeight = viewHeight + (2 * margin);

        // viewBox coordinates: ox = -margin, oy = -viewHeight - margin (because Y coordinates are negative downwards)
        string vbX = (-margin).ToString(inv);
        string vbY = (-(viewHeight + margin)).ToString(inv);
        string vbW = totalWidth.ToString(inv);
        string vbH = totalHeight.ToString(inv);

        var sb = new StringBuilder(16384);

        // SVG Header with correct viewBox in world units
        sb.AppendLine($$"""
            <?xml version="1.0" encoding="UTF-8"?>
            <svg xmlns="http://www.w3.org/2000/svg" 
                 width="100%" height="90vh"
                 viewBox="{{vbX}} {{vbY}} {{vbW}} {{vbH}}"
                 preserveAspectRatio="xMidYMid meet"
                 style="background-color: #f8f9fa; border: 1px solid #ccc;">
            """);

        sb.AppendLine($$"""
            <defs>
                <style type="text/css">
                    .face { fill-opacity: 0.25; stroke: #333; stroke-width: {{strokeWidth.ToString(inv)}}; stroke-linejoin: round; cursor: pointer; }
                    .face:hover { fill-opacity: 0.6; stroke: #000; stroke-width: {{hoverStrokeWidth.ToString(inv)}}; }
                    .edge { stroke: #555; stroke-width: {{strokeWidth.ToString(inv)}}; stroke-linecap: round; cursor: pointer; }
                    .edge:hover { stroke: #e74c3c; stroke-width: {{hoverStrokeWidth.ToString(inv)}}; }
                    .edge-boundary { stroke: #27ae60; stroke-width: {{boundaryStrokeWidth.ToString(inv)}}; }
                    .edge-boundary:hover { stroke: #2ecc71; stroke-width: {{hoverStrokeWidth.ToString(inv)}}; }
                    .edge-constrained { stroke: #e67e22; stroke-width: {{constraintStrokeWidth.ToString(inv)}}; }
                    .edge-constrained:hover { stroke: #d35400; stroke-width: {{hoverStrokeWidth.ToString(inv)}}; }
                    .vId { cursor: pointer; }
                    .vId:hover { r: {{hoverRadius.ToString(inv)}}; }
                    .vId-exact { fill: #2c3e50; }
                    .vId-inexact { fill: #3498db; stroke: #2980b9; stroke-width: {{(strokeWidth * 0.5).ToString(inv)}}; }
                    .legend { font-family: 'Segoe UI', Arial, sans-serif; font-size: {{(scale * 0.015).ToString(inv)}}px; }
                    .legend-title { font-weight: bold; font-size: {{(scale * 0.018).ToString(inv)}}px; }
                    .legend-item { fill: #333; }
                    .legend-bg { fill: #ffffff; stroke: #ccc; stroke-width: {{strokeWidth.ToString(inv)}}; rx: {{(scale * 0.01).ToString(inv)}}; }
                </style>
            </defs>
            """);

        // JavaScript pan/zoom unchanged (omitted here to keep snippet short)
        sb.AppendLine("""
            <script type="text/javascript"><![CDATA[
                let viewBox, svg, isPanning = false, startPoint, scale = 1;

                document.addEventListener('DOMContentLoaded', function() {
                    svg = document.querySelector('svg');
                    viewBox = svg.viewBox.baseVal;

                    svg.addEventListener('wheel', function(e) {
                        e.preventDefault();
                        const zoomFactor = e.deltaY > 0 ? 1.15 : 0.87;
                        const pt = svg.createSVGPoint();
                        pt.x = e.clientX; pt.y = e.clientY;
                        const cursor = pt.matrixTransform(svg.getScreenCTM().inverse());

                        const newWidth = viewBox.width * zoomFactor;
                        const newHeight = viewBox.height * zoomFactor;

                        viewBox.x = cursor.x - (cursor.x - viewBox.x) * zoomFactor;
                        viewBox.y = cursor.y - (cursor.y - viewBox.y) * zoomFactor;
                        viewBox.width = newWidth;
                        viewBox.height = newHeight;
                        scale *= zoomFactor;
                    });

                    svg.addEventListener('mousedown', function(e) {
                        if (e.button === 0) {
                            isPanning = true;
                            startPoint = { x: e.clientX, y: e.clientY };
                            svg.style.cursor = 'grabbing';
                        }
                    });

                    svg.addEventListener('mousemove', function(e) {
                        if (isPanning) {
                            const dx = (e.clientX - startPoint.x) * viewBox.width / svg.clientWidth;
                            const dy = (e.clientY - startPoint.y) * viewBox.height / svg.clientHeight;
                            viewBox.x -= dx;
                            viewBox.y -= dy;
                            startPoint = { x: e.clientX, y: e.clientY };
                        }
                    });

                    svg.addEventListener('mouseup', function() { 
                        isPanning = false; 
                        svg.style.cursor = 'default'; 
                    });
                    svg.addEventListener('mouseleave', function() { 
                        isPanning = false; 
                        svg.style.cursor = 'default'; 
                    });

                    // Double-click to reset view
                    svg.addEventListener('dblclick', function() {
                        const vb = svg.getAttribute('viewBox').split(' ').map(Number);
                        viewBox.x = vb[0]; viewBox.y = vb[1];
                        viewBox.width = vb[2]; viewBox.height = vb[3];
                        scale = 1;
                    });
                });
            ]]></script>
            """);

        const string neutralFaceColor = "#f6f7fb"; // etwas heller neutrales Grau
        sb.AppendLine("    <g id=\"faces\">");

        for (int i = 1; i < Faces.Count; i++)
        {
            var face = Faces[i];

            int wn = i < windingNumbers.Length ? windingNumbers[i] : 0;
            string fill;
            // Map winding numbers to exactly five distinct colors:
            // 0 (or null) -> neutral
            // 1 -> positive level 1
            // >1 -> positive level 2
            // -1 -> negative level 1
            // < -1 -> negative level 2
            if (wn == 0) fill = neutralFaceColor;
            else if (wn == 1) fill = "#4aa3ff";      // positive, lighter
            else if (wn > 1) fill = "#00308f";       // positive, stronger (darker/more saturated)
            else if (wn == -1) fill = "#ff9a3c";     // negative, lighter
            else /* wn < -1 */ fill = "#b33a00";     // negative, stronger (darker/more saturated)

            var tooltip = new StringBuilder();
            tooltip.AppendLine($"Face #{face.Id}");
            tooltip.AppendLine("─────────────────");
            tooltip.AppendLine($"Area: {face.Area2() * 0.5}");
            tooltip.AppendLine($"Windingnr.: {wn}");
            tooltip.AppendLine("\nVertices:");

            var pathData = new StringBuilder();
            bool first = true;
            foreach (var he in face.Boundary)
            {
                var origin = he.Origin;
                var (x, y) = XandY(origin);
                if (first) { pathData.Append($"M{x} {y}"); first = false; }
                else pathData.Append($" L{x} {y}");
                tooltip.AppendLine($"  {origin.Id}: {FormatWorldCoord(origin)}");
            }
            pathData.Append(" Z");

            sb.AppendLine($"        <path class=\"face\" fill=\"{fill}\" d=\"{pathData}\"><title>{tooltip}</title></path>");
        }
        sb.AppendLine("    </g>");

        // Edges
        sb.AppendLine("    <g id=\"edges\" fill=\"none\">");

        int constraintCount = 0;
        int boundaryCount = 0;

        for (int i = 0; i < SubHalfEdges.Count; i += 2)
        {
            var he = SubHalfEdges[i];
            var twin = he.Twin;
            var origin = he.Origin;
            var dest = twin.Origin;
            var (ox, oy) = XandY(origin);
            var (dx, dy) = XandY(dest);

            bool isBoundary = he.Face == Exterior || twin.Face == Exterior;
            bool isConstrained = he.IsFixed || twin.IsFixed;

            if (isConstrained) constraintCount++;
            if (isBoundary) boundaryCount++;

            string edgeClass = isConstrained ? "edge-constrained"
                             : isBoundary ? "edge-boundary"
                             : "edge";

            var tooltip = new StringBuilder();
            tooltip.AppendLine($"Edge (HalfEdge #{i} / #{i + 1})");
            tooltip.AppendLine("─────────────────");
            tooltip.AppendLine($"IsConstrained: {isConstrained}");
            tooltip.AppendLine($"\nVertices:");
            tooltip.AppendLine($"  {origin.Id}: {FormatWorldCoord(origin)} → {dest.Id}: {FormatWorldCoord(dest)}");
            var hePos = he.Position;
            var twinPos = twin.Position;
            tooltip.AppendLine($"\nPosition:");
            tooltip.AppendLine($"  HE #{i}: {hePos.ToString()}");
            tooltip.AppendLine($"  HE #{i + 1}: {twinPos.ToString()}");

            sb.AppendLine($"        <line class=\"{edgeClass}\" x1=\"{ox}\" y1=\"{oy}\" x2=\"{dx}\" y2=\"{dy}\"><title>{tooltip}</title></line>");
        }
        sb.AppendLine("    </g>");

        // VertexSums
        sb.AppendLine("    <g id=\"vertices\">");

        int exactCount = 0, inexactCount = 0;

        for (int i = 0; i < SubVertices.Count; i++)
        {
            var v = SubVertices[i];
            var (x, y) = XandY(v);
            bool isExact = i < Vertices.Count;

            string vertexClass = isExact ? "vId vId-exact" : "vId vId-inexact";
            double radius = isExact ? vertexRadius : inexactVertexRadius;

            if (isExact) exactCount++; else inexactCount++;

            var tooltip = new StringBuilder();
            tooltip.AppendLine($"Vertex #{v.Id}");
            tooltip.AppendLine("─────────────────");
            tooltip.AppendLine($"Coordinate: {FormatWorldCoord(v)}");
            if(v.Vertex != null)
            tooltip.AppendLine($"Grid: ({v.Vertex.Coordinate.X()}, {v.Vertex.Coordinate.Y()})");
            tooltip.AppendLine($"IsExact: {isExact}");

            sb.AppendLine($"        <circle class=\"{vertexClass}\" cx=\"{x}\" cy=\"{y}\" r=\"{radius.ToString(inv)}\"><title>{tooltip}</title></circle>");
        }
        sb.AppendLine("    </g>");

        // Legend (positioned to the right of the mesh)
        double legendX = viewWidth + (margin * 1.2);
        double legendY = -viewHeight - (margin * 0.85);
        double legendLineHeight = scale * 0.022;
        double legendBoxSize = scale * 0.012;

        sb.AppendLine($"""
            <g id="legend" transform="translate({legendX.ToString(inv)}, {legendY.ToString(inv)})">
                <rect class="legend-bg" x="-{(legendBoxSize * 0.5).ToString(inv)}" y="-{(legendBoxSize * 0.8).ToString(inv)}" 
                      width="{legendWidth.ToString(inv)}" height="{legendHeight.ToString(inv)}"/>

                <text class="legend legend-title" x="0" y="0">Debug Statistics</text>
                <text class="legend legend-item" x="0" y="{legendLineHeight.ToString(inv)}">Faces: {Faces.Count - 1}</text>
                <text class="legend legend-item" x="0" y="{(legendLineHeight * 2).ToString(inv)}">Edges: {SubHalfEdges.Count / 2}</text>
                <text class="legend legend-item" x="0" y="{(legendLineHeight * 3).ToString(inv)}">Vertices: {SubVertices.Count} ({exactCount} exact, {inexactCount} inexact)</text>

                <text class="legend legend-title" x="0" y="{(legendLineHeight * 5).ToString(inv)}">Legend</text>

                <rect x="0" y="{(legendLineHeight * 5.8).ToString(inv)}" width="{legendBoxSize.ToString(inv)}" height="{(legendBoxSize * 0.4).ToString(inv)}" fill="#555"/>
                <text class="legend legend-item" x="{(legendBoxSize * 1.5).ToString(inv)}" y="{(legendLineHeight * 6.2).ToString(inv)}">Interior edge</text>

                <rect x="0" y="{(legendLineHeight * 6.8).ToString(inv)}" width="{legendBoxSize.ToString(inv)}" height="{(legendBoxSize * 0.4).ToString(inv)}" fill="#27ae60"/>
                <text class="legend legend-item" x="{(legendBoxSize * 1.5).ToString(inv)}" y="{(legendLineHeight * 7.2).ToString(inv)}">Boundary ({boundaryCount})</text>

                <rect x="0" y="{(legendLineHeight * 7.8).ToString(inv)}" width="{legendBoxSize.ToString(inv)}" height="{(legendBoxSize * 0.4).ToString(inv)}" fill="#e67e22"/>
                <text class="legend legend-item" x="{(legendBoxSize * 1.5).ToString(inv)}" y="{(legendLineHeight * 8.2).ToString(inv)}">Constrained ({constraintCount})</text>

                <circle cx="{(legendBoxSize * 0.5).ToString(inv)}" cy="{(legendLineHeight * 9.2).ToString(inv)}" r="{(legendBoxSize * 0.35).ToString(inv)}" fill="#2c3e50"/>
                <text class="legend legend-item" x="{(legendBoxSize * 1.5).ToString(inv)}" y="{(legendLineHeight * 9.4).ToString(inv)}">Exact vId</text>

                <circle cx="{(legendBoxSize * 0.5).ToString(inv)}" cy="{(legendLineHeight * 10.2).ToString(inv)}" r="{(legendBoxSize * 0.45).ToString(inv)}" fill="#3498db" stroke="#2980b9" stroke-width="{(strokeWidth * 0.3).ToString(inv)}"/>
                <text class="legend legend-item" x="{(legendBoxSize * 1.5).ToString(inv)}" y="{(legendLineHeight * 10.4).ToString(inv)}">Inexact vId</text>

                <text class="legend" x="0" y="{(legendLineHeight * 12).ToString(inv)}" style="font-size: {(scale * 0.012).ToString(inv)}px; fill: #666;">
                    ⚙ Debug Mode: Hover for details
                </text>
                <text class="legend" x="0" y="{(legendLineHeight * 12.8).ToString(inv)}" style="font-size: {(scale * 0.012).ToString(inv)}px; fill: #666;">
                    🖱 Scroll: Zoom | Drag: Pan | Dbl-click: Reset
                </text>
            </g>
            """);

        sb.AppendLine("</svg>");

        string outputPath = filename.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)
            ? filename
            : filename + ".svg";
        File.WriteAllText(outputPath, sb.ToString());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int SideSign(SubHalfEdge subHalfEdge, Vector128<long> point)
    {
        return DeterminantSign(subHalfEdge.Source, subHalfEdge.Target, point);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int SideSign(HalfEdge halfEdge, Vector128<long> point)
    {
        return DeterminantSign(halfEdge.Origin.Coordinate, halfEdge.Destination.Coordinate, point);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal int SideSign(Vertex vertex, Vector128<long> src, Vector128<long> tgt)
    {
        return DeterminantSign(vertex.Coordinate, src, tgt);
    }

    /// <summary>
    /// Finds the rightmost incident half-edge at a vId relative to a segment direction.
    /// Used during triangulation to locate edges for point insertion.
    /// </summary>
    /// <param name="vertex">The vId to query.</param>
    /// <param name="src">The reference segment source for orientation.</param>
    /// <param name="tgt">The reference segment target for orientation.</param>
    /// <param name="right">Output: the rightmost half-edge, or collinear edge in same direction if found.</param>
    /// <returns>
    /// <c>true</c> if a collinear edge in the same direction as the segment was found;
    /// <c>false</c> if only the rightmost edge was found.
    /// </returns>
    /// <exception cref="InvalidOperationException">Thrown if no valid incident half-edge exists (topology corruption).</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool RightIncident(Vertex vertex, Vector128<long> src, Vector128<long> tgt, out HalfEdge right)
    {
        bool result = RightIncident(vertex.SubVertex, src, tgt, out SubHalfEdge subRight);
        right = subRight.Parent;
        return result;
    }


    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool RightIncident(SubVertex v, Vector128<long> src, Vector128<long> tgt, out SubHalfEdge right)
    {
        var start = v.Incident;
        var curr = start;
        var (currSrc, currTgt) = curr.Segment;
        int startOrientation = GetOrientation(src, tgt, currSrc, currTgt, out bool startSameDir);

        // Priority: collinear with same direction
        if (startOrientation == 0 && startSameDir)
        {
            right = start;
            return true;
        }

        // Clockwise sweep through incident ring
        int lastOrientation = startOrientation;
        do
        {
            curr = curr.Right;
            (currSrc, currTgt) = curr.Segment;
            int currOrientation = GetOrientation(src, tgt, currSrc, currTgt, out bool sameDirection);
            if (currOrientation == 0 && sameDirection)
            {
                right = curr;
                return true;
            }
            // Detect transition: left (>0) ? right/collinear-opposite (=0)
            if (lastOrientation > 0 && currOrientation <= 0)
            {
                right = curr;
                return false;
            }
            lastOrientation = currOrientation;
        } while (curr != start);

        // Wrap-around transition check
        if (lastOrientation > 0 && startOrientation <= 0)
        {
            right = start;
            return false;
        }

        throw new InvalidOperationException(
            $"RightIncident: No right half-edge found for vertex {v}. " +
            $"This indicates topology corruption (incident ring may be broken).");
    }

    //public void RemoveBoundingBox()
    //{
    //    var facesToRemove = new HashSet<Face>();
    //    var verticesToRemove = new List<int>(4);
    //    var boundaryVertices = new HashSet<SubVertex> { SubVertices[0], SubVertices[1], SubVertices[2], SubVertices[3] };
    //    for (int i = 3; i >= 0; i--)
    //    {
    //        if ((_removeBoundingBox & (1 << i)) == 0) continue;
    //        verticesToRemove.Add(i);
    //        var sv = SubVertices[i];
    //        foreach (var she in sv.IncidentSubHalfEdges)
    //        {
    //            facesToRemove.Add(she.Face);
    //            var stw = she.Twin;
    //            var dest = stw.Origin;
    //            if (!boundaryVertices.Contains(dest) && dest.Incident == stw)
    //            {
    //                // change incident
    //                var curr = stw.Right;
    //                while (curr != stw)
    //                {
    //                    curr.Origin = SubVertices[verticesToRemove[^1]];
    //                    curr = curr.Right;
    //                }
    //            }
    //        }
            
    //    }
    //    facesToRemove.Remove(Exterior);
    //    _removeBoundingBox = 0;
    //}

}
