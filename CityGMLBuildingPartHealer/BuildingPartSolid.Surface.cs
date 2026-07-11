using CityGMLBuildingPartHealer.Topology2D;
using CityGMLBuildingPartHealer.Topology2D.Core;

using CityGmlElements.Elements;
using CityGmlElements.Errors;

using CityGmlGeometry;
using CityGmlGeometry.Plane;

using System.Runtime.InteropServices;

namespace CityGMLBuildingPartHealer;

public sealed partial class BuildingPartSolid
{

    /// <summary>
    /// Verschmilzt die Contour von <paramref name="sourceSurfaceIndex"/> in
    /// <paramref name="targetSurfaceIndex"/> auf Basis der bereits gefitteten gemeinsamen Ebene
    /// <paramref name="mergedPlane"/> (via <see cref="SurfaceCheck.TryMergePolygonEdges"/>).
    /// Die Source-Surface wird danach als <see cref="SurfaceError.RemovedDueMerging"/> markiert
    /// und mit leerer Contour geführt, nicht gelöscht — so bleiben Indizes in allen Listen stabil.
    /// </summary>
    private bool TryMergeSurfacePair(
        int sourceSurfaceIndex,
        int targetSurfaceIndex,
        SurfaceContour source,
        SurfaceContour target,
        IPlane mergedPlane)
    {
        var points3d = CollectionsMarshal.AsSpan(Points);
        var merged = source.Merge(Precision, points3d, target);

        if (!SurfaceCheck.TryMergePolygonEdges(
                $"{SurfaceGmlIds[targetSurfaceIndex]}_{SurfaceGmlIds[sourceSurfaceIndex]}",
                Precision,
                mergedPlane,
                points3d,
                merged,
                out var newPoints,
                out var output) || output is null)
        {
            return false;
        }
        if (newPoints.Length > 0)
        {
            // Points.AddRange kann das Backing-Array reallozieren -- der oben erfasste points3d-Span
            // waere danach veraltet, wird hier aber nicht mehr benutzt. RefreshSurfaceGlobalStructures
            // unten braucht zwingend einen FRISCHEN Span.
            Points.AddRange(newPoints);
        }

        SurfaceContours[targetSurfaceIndex] = output;
        SurfaceContours[sourceSurfaceIndex] = SurfaceContour.Empty;
        SurfaceErrors[sourceSurfaceIndex] |= SurfaceError.RemovedDueMerging | SurfaceError.Removed;
        SurfacePlanes[targetSurfaceIndex] = mergedPlane;

        // Design Break „Solid-weite Dreiecksstruktur": TryMergeSurfacePair ersetzt SurfaceContours[s]
        // NICHT ueber ReplaceTopology, sondern direkt -- war bisher NICHT von der Stufe-5-Verdrahtung
        // (RefreshSurfaceGlobalStructures nach jedem ReplaceTopology) abgedeckt. Ohne diesen Aufruf
        // bliebe SurfaceTopologies[targetSurfaceIndex]/GlobalMesh nach einem Merge auf dem VORHERIGEN,
        // nicht mehr zur Kontur passenden Stand -- kritisch fuer jeden produktiven GlobalMesh-Leser.
        RefreshSurfaceGlobalStructures(targetSurfaceIndex, CollectionsMarshal.AsSpan(Points));

        return true;
    }


    /// <summary>
    /// Verschiebt jeden Vertex exakt auf den Schnittpunkt seiner beteiligten Ebenen
    /// (<see cref="PointSurfaces"/>, aus <see cref="FindHolesAndOrientSurfaces"/>), um Planarität
    /// innerhalb der Rundungstoleranz zu garantieren. Ein Vertex mit nur einer beteiligten Fläche
    /// ist topologisch inkonsistent (jeder Randpunkt gehört mindestens zwei Flächen) und lässt die
    /// gesamte Heilung fehlschlagen.
    /// </summary>
    private bool RecalculatePoints()
    {
        for(int vertex = 0; vertex < Points.Count; vertex++)
        {
            var incidentSurfaces = PointSurfaces[vertex];
            if(incidentSurfaces.Count == 0)
                continue;
            if (incidentSurfaces.Count == 1)
                return false;
            if (!TryRecalculateVertex(vertex, incidentSurfaces))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Berechnet die neue Position eines Vertex aus seinen beteiligten Ebenen. Bei 2 oder 3
    /// Ebenen ist die Schnittgeometrie eindeutig (Schnittgerade bzw. -punkt). Bei 4 oder mehr
    /// Ebenen ist ein exakter gemeinsamer Schnittpunkt aller Ebenen im Allgemeinen nicht möglich
    /// (Planaritätsgarantie gilt nur für ≤3 Ebenen) — deshalb werden "unverzichtbare" Ebenen
    /// (Wände/Grounds, <paramref name="incidentSurfaces"/> ohne Roofs/bereits-Dreiecke) von
    /// verzichtbaren getrennt: Passen genau 3 unverzichtbare Ebenen, wird auf deren Schnittpunkt
    /// projiziert und alle übrigen Ebenen zur Dreiecksvermaschung markiert (jedes Dreieck ist
    /// automatisch planar). Bleiben mehr als 3 unverzichtbare Ebenen übrig, ist der Vertex nicht
    /// heilbar. Andernfalls wird kombinatorisch die beste 3er-Kombination gesucht (via
    /// <see cref="IPlane.ComputeIntersectionQuality"/>), die mindestens so viele unverzichtbare
    /// Ebenen wie möglich einschließt.
    /// </summary>
    private bool TryRecalculateVertex(int vertex, BitSet incidentSurfaces)
    {
        Span<int> selectedSurfaceIndices = stackalloc int[3];
        if (incidentSurfaces.Count == 2)
        {
            int write = 0;
            foreach (int surfaceIndex in incidentSurfaces)
            {
                selectedSurfaceIndices[write++] = surfaceIndex;
            }

            return TryProjectVertex(vertex, selectedSurfaceIndices[..2]);
        }
        if (incidentSurfaces.Count == 3)
        {
            int write = 0;
            foreach (int surfaceIndex in incidentSurfaces)
            {
                selectedSurfaceIndices[write++] = surfaceIndex;
            }
            return TryProjectVertex(vertex, selectedSurfaceIndices[..3]);
        }


        var candidates = new List<PointPlaneCandidate>(incidentSurfaces.Count);
        var keep = new BitSet();
        foreach (int surfaceIndex in incidentSurfaces)
        {
            candidates.Add(new PointPlaneCandidate(
                surfaceIndex, 
                SurfacePlanes[surfaceIndex], 
                SurfaceContours[surfaceIndex].Area));
            if (!(SurfaceContours[surfaceIndex].IsTriangle || SurfaceTypes[surfaceIndex] == SurfaceType.Roof))
            {
                keep.Add(surfaceIndex);
            }
        }
        if (keep.Count > 3)
        {
            return false;
        }
        if (keep.Count == 3)
        {
            int write = 0;
            foreach (int surfaceIndex in keep)
            {
                selectedSurfaceIndices[write++] = surfaceIndex;
            }
            if (!TryProjectVertex(vertex, selectedSurfaceIndices[..3]))
            {
                return false;
            }
            // Alle übrigen, an diesem Vertex beteiligten Ebenen (Roofs/Dreiecke außerhalb von
            // "keep") wurden gerade nicht mitverschoben, sondern liegen jetzt ggf. nicht mehr
            // exakt auf ihrer ursprünglichen Ebene. Wie im kombinatorischen Fall unten müssen sie
            // daher zur Dreiecksvermaschung markiert werden, statt unverändert als planare
            // Surface exportiert zu werden.
            foreach (int surfaceIndex in incidentSurfaces)
            {
                if (!keep.Contains(surfaceIndex))
                {
                    TriangleMeshSurfaces.Add(surfaceIndex);
                }
            }
            return true;
        }
        var results = new List<(double q, int s1, int s2, int s3)>(candidates.Count);
        for (int i = 0; i < candidates.Count - 2; i++)
        {
            var ci = candidates[i];
            for (int j = i + 1; j < candidates.Count - 1; j++)
            {
                var cj = candidates[j];
                for (int k = j + 1; k < candidates.Count; k++)
                {
                    var ck = candidates[k];
                    selectedSurfaceIndices[0] = ci.SurfaceIndex;
                    selectedSurfaceIndices[1] = cj.SurfaceIndex;
                    selectedSurfaceIndices[2] = ck.SurfaceIndex;
                    if (TryProjectVertex(vertex, selectedSurfaceIndices))
                    {
                        results.Add((IPlane.ComputeIntersectionQuality(
                            ci.SurfacePlane, cj.SurfacePlane, ck.SurfacePlane,
                            ci.Area, cj.Area, ck.Area),
                            ci.SurfaceIndex, cj.SurfaceIndex, ck.SurfaceIndex));
                    }
                }
            }
        }
        // take best result with at least as many kept surfaces as possible
        results.Sort((a, b) => b.q.CompareTo(a.q));
        foreach (var (q, s1, s2, s3) in results)
        {
            int used = keep.Contains(s1) ? 1 : 0;
            used += keep.Contains(s2) ? 1 : 0;
            used += keep.Contains(s3) ? 1 : 0;
            if (used >= keep.Count)
            {
                keep.Add(s1);
                keep.Add(s2);
                keep.Add(s3);
                foreach (var c in candidates)
                {
                    if (!keep.Contains(c.SurfaceIndex))
                    {
                        TriangleMeshSurfaces.Add(c.SurfaceIndex);
                    }
                }
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Projiziert einen Vertex exakt auf die Schnittgerade (2 Ebenen) bzw. den Schnittpunkt
    /// (3 Ebenen) der übergebenen Ebenen. Lehnt die Korrektur ab (<c>false</c>), wenn die nötige
    /// Verschiebung die Punkttoleranz deutlich übersteigt (2× bzw. 3× <see cref="Precision.PointThresholdSquared"/>,
    /// proportional zur Anzahl beteiligter Ebenen) — das wäre ein Indiz für grob fehlerhafte
    /// Eingabegeometrie statt für normales Rundungsrauschen. Verschiebungen unterhalb der
    /// Dezimalstellen-Auflösung werden gar nicht erst angewendet, um unnötiges Koordinaten-Rauschen zu vermeiden.
    /// </summary>
    private bool TryProjectVertex(int vertex, ReadOnlySpan<int> surfaceIndices)
    {
        switch (surfaceIndices.Length)
        {
            case 2:
                {
                    var planeA = SurfacePlanes[surfaceIndices[0]];
                    var planeB = SurfacePlanes[surfaceIndices[1]];
                    var currentPoint = Points[vertex];
                    if (!IPlane.ProjectToIntersectionLine(planeA, planeB, currentPoint,
                        out var adjusted, out double differenceSquared)
                        || differenceSquared > 2 * Precision.PointThresholdSquared)
                    {
                        return false;
                    }

                    if (differenceSquared > Precision.DecimalsThresholdSquared)
                    {
                        Points[vertex] = adjusted;
                    }

                    return true;
                }
            case 3:
                {
                    var planeA = SurfacePlanes[surfaceIndices[0]];
                    var planeB = SurfacePlanes[surfaceIndices[1]];
                    var planeC = SurfacePlanes[surfaceIndices[2]];

                    var currentPoint = Points[vertex];
                    if (!IPlane.IntersectThreePlanes(planeA, planeB, planeC, currentPoint,
                        out var adjusted, out double differenceSquared)
                        || differenceSquared > 3 * Precision.PointThresholdSquared)
                    {
                        return false;
                    }

                    if (differenceSquared > Precision.DecimalsThresholdSquared)
                    {
                        Points[vertex] = adjusted;
                    }

                    return true;
                }
            default:
                return false;
        }
    }
}
