using CityGMLBuildingPartHealer.Topology2D.Core;

using CityGmlGeometry;

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Text;

using static CityGmlGeometry.VectorExtensions;

namespace CityGMLBuildingPartHealer.Topology2D;

public sealed partial class Partition
{
    /// <summary>Vorzeichen der Position von <paramref name="point"/> relativ zur gerichteten Kante: +1 links, -1 rechts, 0 auf der Geraden.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int SideSign(SubHalfEdge subHalfEdge, Vector128<long> point)
    {
        return DeterminantSign(subHalfEdge.Source, subHalfEdge.Target, point);
    }

    /// <summary>Wie <see cref="SideSign(SubHalfEdge, Vector128{long})"/>, aber für eine ganze <see cref="HalfEdge"/> (Ganzzahl-Endpunkte).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int SideSign(HalfEdge halfEdge, Vector128<long> point)
    {
        return DeterminantSign(halfEdge.Origin.Coordinate, halfEdge.Destination.Coordinate, point);
    }

    /// <summary>Wie <see cref="SideSign(SubHalfEdge, Vector128{long})"/>, aber mit dem zu prüfenden Vertex als erstem Parameter und der Kante als src/tgt.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int SideSign(Vertex vertex, Vector128<long> src, Vector128<long> tgt)
    {
        return DeterminantSign(vertex.Coordinate, src, tgt);
    }

    /// <summary>
    /// Findet die im Uhrzeigersinn am weitesten rechts liegende, von <paramref name="vertex"/>
    /// ausgehende Halbkante relativ zur Richtung src→tgt — der Einstiegspunkt für die
    /// Constraint-Einfügung (<see cref="TryConstraintSegment"/>/<see cref="InsertConstraintSegment"/>),
    /// um von einem Vertex aus in Richtung des Zielsegments loszulaufen.
    /// </summary>
    /// <param name="vertex">Der zu untersuchende Vertex.</param>
    /// <param name="src">Quellpunkt des Referenzsegments für die Orientierung.</param>
    /// <param name="tgt">Zielpunkt des Referenzsegments für die Orientierung.</param>
    /// <param name="right">Ausgabe: die am weitesten rechts liegende Halbkante, oder eine kollineare Kante in derselben Richtung, falls gefunden.</param>
    /// <returns>
    /// <c>true</c>, wenn eine kollineare Kante in derselben Richtung wie das Segment gefunden wurde;
    /// <c>false</c>, wenn nur die am weitesten rechts liegende Kante gefunden wurde.
    /// </returns>
    /// <exception cref="InvalidOperationException">Wird geworfen, wenn keine gültige inzidente Halbkante existiert (korrupte Topologie).</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool RightIncident(Vertex vertex, Vector128<long> src, Vector128<long> tgt, out HalfEdge right)
    {
        bool result = RightIncident(vertex.SubVertex, src, tgt, out SubHalfEdge subRight);
        right = subRight.Parent;
        return result;
    }

    /// <summary>SubVertex-Variante von <see cref="RightIncident(Vertex, Vector128{long}, Vector128{long}, out HalfEdge)"/>; rotiert über den Inzidenz-Ring (<c>Incident</c>/<c>Right</c>) statt über Ganzzahl-Halbkanten.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool RightIncident(SubVertex v, Vector128<long> src, Vector128<long> tgt, out SubHalfEdge right)
    {
        var start = v.Incident;
        var curr = start;
        var (currSrc, currTgt) = curr.Segment;
        int startOrientation = GetOrientation(src, tgt, currSrc, currTgt, out bool startSameDir);

        if (startOrientation == 0 && startSameDir)
        {
            right = start;
            return true;
        }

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
            if (lastOrientation > 0 && currOrientation <= 0)
            {
                right = curr;
                return false;
            }
            lastOrientation = currOrientation;
        } while (curr != start);

        if (lastOrientation > 0 && startOrientation <= 0)
        {
            right = start;
            return false;
        }

        throw new InvalidOperationException(
            $"RightIncident: No right half-edge found for vertex {v}. " +
            "This indicates topology corruption (incident ring may be broken).");
    }

    private static readonly System.Collections.Immutable.ImmutableArray<string> ColorPalette = ["#0057d9", "#4aa3ff", "#ffd6a5", "#ff9a3c"];

    /// <summary>
    /// Debug-Export: rendert den aktuellen Topologie-Zustand als interaktives SVG (Faces nach
    /// Winding-Number eingefärbt, Constraint-/Randkanten hervorgehoben, Zoom/Pan/Tooltips per
    /// eingebettetem JavaScript). Nicht Teil des regulären Heilungspfads, nur über auskommentierte
    /// Aufrufe (<c>#if false</c>) an diversen Stellen aktivierbar.
    /// </summary>
    public void WriteSvg(string filename, ReadOnlySpan<int> windingNumbers)
    {
        var inv = CultureInfo.InvariantCulture;
        var range = MaxVector - MinVector;
        double viewWidth = range[0];
        double viewHeight = range[1];
        double scale = Math.Max(viewWidth, viewHeight);
        double margin = Math.Max(1e-6, scale * 0.05);

        (string x, string y) XandY(SubVertex v)
        {
            var pt = v.Point - MinVector;
            double vx = pt[0];
            double vy = -pt[1];
            return (vx.ToString("F2", inv), vy.ToString("F2", inv));
        }

        string FormatWorldCoord(SubVertex v)
        {
            var pt = v.Point;
            return FormattableString.Invariant($"({pt[0]}, {pt[1]})");
        }

        double legendWidth = scale * 0.35;
        double legendHeight = scale * 0.45;
        double legendMargin = margin * 0.5;

        int vertexCount = SubVertices.Count;
        double densityFactor = Math.Max(0.3, Math.Min(1.0, 100.0 / Math.Sqrt(Math.Max(1, vertexCount))));

        double strokeWidth = Math.Max(1e-6, scale * 0.001 * densityFactor);
        double constraintStrokeWidth = strokeWidth * 2.5;
        double boundaryStrokeWidth = strokeWidth * 2;
        double vertexRadius = Math.Max(0.001, scale * 0.004 * densityFactor);
        double inexactVertexRadius = vertexRadius * 1.3;
        double hoverStrokeWidth = strokeWidth * 4;
        double hoverRadius = vertexRadius * 2;

        double totalWidth = viewWidth + (2 * margin) + legendWidth + legendMargin;
        double totalHeight = viewHeight + (2 * margin);

        string vbX = (-margin).ToString(inv);
        string vbY = (-(viewHeight + margin)).ToString(inv);
        string vbW = totalWidth.ToString(inv);
        string vbH = totalHeight.ToString(inv);

        var sb = new StringBuilder(16384);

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

                    svg.addEventListener('dblclick', function() {
                        const vb = svg.getAttribute('viewBox').split(' ').map(Number);
                        viewBox.x = vb[0]; viewBox.y = vb[1];
                        viewBox.width = vb[2]; viewBox.height = vb[3];
                        scale = 1;
                    });
                });
            ]]></script>
            """);

        const string neutralFaceColor = "#f6f7fb";
        sb.AppendLine("    <g id=\"faces\">");

        for (int i = 1; i < Faces.Count; i++)
        {
            var face = Faces[i];
            int wn = i < windingNumbers.Length ? windingNumbers[i] : 0;
            string fill = wn == 0 ? neutralFaceColor 
                : wn == 1 ? ColorPalette[1] 
                : wn > 1 ? "#00308f" 
                : wn == -1 ? ColorPalette[2] : "#b33a00";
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
            if (v.Vertex != null)
                tooltip.AppendLine($"Grid: ({v.Vertex.Coordinate.X()}, {v.Vertex.Coordinate.Y()})");
            tooltip.AppendLine($"IsExact: {isExact}");

            sb.AppendLine($"        <circle class=\"{vertexClass}\" cx=\"{x}\" cy=\"{y}\" r=\"{radius.ToString(inv)}\"><title>{tooltip}</title></circle>");
        }
        sb.AppendLine("    </g>");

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
}
