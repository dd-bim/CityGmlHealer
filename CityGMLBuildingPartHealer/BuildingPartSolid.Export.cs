using CityGMLBuildingPartHealer.Topology2D;
using CityGMLBuildingPartHealer.Topology2D.Core;

using CityGmlElements.Corrections;
using CityGmlElements.Elements;
using CityGmlElements.Errors;

using CityGmlGeometry;

using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;

namespace CityGMLBuildingPartHealer;

public sealed partial class BuildingPartSolid
{
    /// <summary>
    /// Baut aus dem aktuellen internen Solid-Zustand das finale, geheilte <see cref="BuildingPart"/>
    /// auf. Es enthält ausschließlich das Endergebnis: unverändert übernommene alte Surfaces
    /// (<see cref="InvalidSurfaces"/>) stehen komplett, beim Heilen entfernte/geänderte Surfaces nur
    /// mit <see cref="SurfaceError"/> und leeren Daten (Audit-Trail, keine doppelten/veralteten
    /// Geometriedaten), und alle geheilten/neuen Surfaces mit ihrer vollen finalen Geometrie
    /// (Triangulierung via <see cref="SurfaceCheck.GetTriangles"/> plus Polygon-/Ring-Aufbau via
    /// <see cref="TryCreateHealedSurface"/>).
    /// </summary>
    /// <returns><c>true</c>, wenn der geheilte BuildingPart aufgebaut werden konnte; sonst enthält
    /// <paramref name="healedBuildingPart"/> weiterhin das unveränderte Original.</returns>
    internal bool TryCreateHealedBuildingPart(BuildingPart buildingPart, out BuildingPart healedBuildingPart)
    {
        healedBuildingPart = buildingPart;

        var surfaces = new List<Surface>(SurfaceAttributes.Count + InvalidSurfaces.Count);
        var points3d = CollectionsMarshal.AsSpan(Points);
        // Alte Surfaces, die nicht in die Heilung eingegangen sind: unverändert übernommene
        // stehen hier komplett, beim Aufbau verworfene bereits nur mit SurfaceError und leeren Daten
        surfaces.AddRange(InvalidSurfaces);
        var min = Vector256.Create(double.MaxValue);
        var max = Vector256.Create(double.MinValue);

        for (int surfaceIndex = 0; surfaceIndex < SurfaceAttributes.Count; surfaceIndex++)
        {
            if (SurfaceErrors[surfaceIndex] != SurfaceError.None)
            {
                // Beim Heilen veränderte/entfernte alte Surfaces: nur SurfaceError und leere Daten
                surfaces.Add(new Surface(
                    SurfaceTypes[surfaceIndex],
                    SurfaceGmlIds[surfaceIndex],
                    SurfaceAttributes[surfaceIndex],
                    SurfaceErrors[surfaceIndex],
                    SurfaceCorrections[surfaceIndex],
                    [],
                    -1,
                    -1));
                continue;
            }

            if (!SurfaceCheck.GetTriangles(SurfaceGmlIds[surfaceIndex], Precision, SurfacePlanes[surfaceIndex],
                    SurfaceContours[surfaceIndex], points3d, out int[] triangles, out bool degenerateContour))
            {
                // Kontur im Toleranzmodell flächenlos (typisch: eine schmaler als die
                // Punkttoleranz geratene Loch-Füllfläche, deren Ränder im Raster zusammenfallen):
                // trägt geometrisch nichts zum Solid bei — leer mit SurfaceError exportieren
                // (Audit-Trail wie bei anderen verworfenen Surfaces) statt den gesamten
                // BuildingPart zu verwerfen; der verbleibende Spalt ist schmaler als die Toleranz.
                if (degenerateContour)
                {
                    surfaces.Add(new Surface(
                        SurfaceTypes[surfaceIndex],
                        SurfaceGmlIds[surfaceIndex],
                        SurfaceAttributes[surfaceIndex],
                        SurfaceErrors[surfaceIndex] | SurfaceError.NoValidPolygons,
                        SurfaceCorrections[surfaceIndex],
                        [],
                        -1,
                        -1));
                    continue;
                }

                Errors |= BuildingPartError.HealingFailed;
                return false;
            }
            SurfaceTriangleIndices[surfaceIndex] = triangles;
            if (!TryCreateHealedSurface(surfaceIndex, out var surface, ref min, ref max))
            {
                Errors |= BuildingPartError.HealingFailed;
                return false;
            }
            surfaces.Add(surface);
        }

        healedBuildingPart = new BuildingPart(
            BuildingGmlId,
            GmlId,
            buildingPart.Attributes,
            Errors,
            buildingPart.BuildingPartCorrections | BuildingPartCorrection.SurfacesChanged,
            -1,
            -1,
            -1,
            min + Anchor,
            max + Anchor,
            [.. surfaces]);

        return true;
    }

    /// <summary>Baut die finale <see cref="Surface"/> für eine erfolgreich geheilte Fläche auf, inklusive ihrer Polygone (Bounding-Box wird dabei mitgeführt).</summary>
    private bool TryCreateHealedSurface(int surfaceIndex, out Surface surface, ref Vector256<double> min, ref Vector256<double> max)
    {
        if ((SurfaceErrors[surfaceIndex] != SurfaceError.None))
        {
            surface = CreateInvalidSurface(surfaceIndex, SurfaceErrors[surfaceIndex]);
            return true;
        }
        var polygons = new List<Polygon>(1);
        if (!TryCreateHealedSurfacePolygon(surfaceIndex, polygons, ref min, ref max))
        {
            surface = CreateInvalidSurface(surfaceIndex, SurfaceErrors[surfaceIndex] | SurfaceError.InvalidTopology);
            return true;
        }

        surface = new Surface(
            SurfaceTypes[surfaceIndex],
            SurfaceGmlIds[surfaceIndex],
            SurfaceAttributes[surfaceIndex],
            SurfaceErrors[surfaceIndex],
            SurfaceCorrections[surfaceIndex] | SurfaceCorrection.PolygonsChanged,
            [.. polygons],
            -1,
            -1);
        return true;
    }

    /// <summary>
    /// Erzeugt entweder ein einzelnes Polygon aus der finalen Randkontur der Surface
    /// (<see cref="SurfaceContour.GetSurfacePolygon"/>), oder — falls die Surface in
    /// <see cref="TriangleMeshSurfaces"/> markiert ist (siehe <see cref="TryRecalculateVertex"/>,
    /// mehr als 3 Ebenen an einem Vertex) — ein Polygon pro Dreieck, da nur einzelne Dreiecke
    /// bei mehr als 3 beteiligten Ebenen garantiert planar bleiben.
    /// </summary>
    private bool TryCreateHealedSurfacePolygon(int surfaceIndex, List<Polygon> polygons,
        ref Vector256<double> min,
        ref Vector256<double> max)
    {
        var triangles = SurfaceTriangleIndices[surfaceIndex];
        if (triangles == null)
            return false;

        if (TriangleMeshSurfaces.Contains(surfaceIndex))
        {
            return TryCreateTrianglePolygons(surfaceIndex, polygons, triangles, ref min, ref max);
        }

        if (!SurfaceContours[surfaceIndex].GetSurfacePolygon(CollectionsMarshal.AsSpan(Points), SurfacePlanes[surfaceIndex].Normal, out int[] ringPointIndices, out int[] ringOffsets))
        {
            return false;
        }
#if DEBUG
        ClassifyRingMismatch(SurfaceContours[surfaceIndex], ringPointIndices, ringOffsets);
#endif

        var linearRings = new List<LinearRing>(ringOffsets.Length - 1);
        var indices = ringPointIndices.AsSpan();
        for (int i = 0; i < ringOffsets.Length - 1; i++)
        {
            int start = ringOffsets[i];
            int end = ringOffsets[i + 1];
            var ring = indices[start..end];
            if (ring.Length < 3)
            {
                return false;
            }

            var points = GetRingPoints(ring, ref min, ref max);
            var posList = GetRingPosList(Precision, points);
            linearRings.Add(new LinearRing(LinearRingError.None, LinearRingCorrection.CoordinatesChanged, posList, []));
        }

        polygons.Add(new Polygon(
            GetPolygonGmlId(surfaceIndex, polygons.Count),
            PolygonError.None,
            PolygonCorrection.NewPolygon | PolygonCorrection.RingsChanged,
            [.. linearRings],
            -1));
        return true;
    }

    /// <summary>Erzeugt für jedes Dreieck der Triangulierung ein eigenes 3-Punkt-Polygon (siehe <see cref="TryCreateHealedSurfacePolygon"/>).</summary>
    private bool TryCreateTrianglePolygons(int surfaceIndex, List<Polygon> polygons,
        ReadOnlySpan<int> triangles,
        ref Vector256<double> min,
        ref Vector256<double> max)
    {
        var points3d = CollectionsMarshal.AsSpan(Points);
        for(int i = 0; i < triangles.Length; i+=3)
        {
            var p0 = points3d[triangles[i + 0]];
            var p1 = points3d[triangles[i + 1]];
            var p2 = points3d[triangles[i + 2]];
            min = Vector256.Min(min, p0);
            min = Vector256.Min(min, p1);
            min = Vector256.Min(min, p2);
            max = Vector256.Max(max, p0);
            max = Vector256.Max(max, p1);
            max = Vector256.Max(max, p2);
            var points = new[]
            {
                p0 + Anchor,
                p1 + Anchor,
                p2 + Anchor
            };
            polygons.Add(new Polygon(
                GetPolygonGmlId(surfaceIndex, polygons.Count),
                PolygonError.None,
                PolygonCorrection.NewPolygon,
                [new LinearRing(LinearRingError.None,
                LinearRingCorrection.NewLinearRing | LinearRingCorrection.CoordinatesChanged,
                GetRingPosList(Precision, points), [])],
                3));
        }

        return polygons.Count > 0;
    }

    /// <summary>Liest die globalen Koordinaten (Anchor wieder addiert) für einen Ring von Punktindizes aus und aktualisiert die laufende Bounding-Box.</summary>
    private Vector256<double>[] GetRingPoints(ReadOnlySpan<int> ring,
        ref Vector256<double> min,
        ref Vector256<double> max)
    {
        var points = new Vector256<double>[ring.Length];
        for (int i = 0; i < ring.Length; i++)
        {
            var p = Points[ring[i]];
            min = Vector256.Min(min, p);
            max = Vector256.Max(max, p);
            points[i] = p + Anchor;
        }

        return points;
    }

    /// <summary>Formatiert einen Punktering als GML-<c>posList</c>-Text (Startpunkt wird am Ende wiederholt, um den Ring explizit zu schließen).</summary>
    private static string? GetRingPosList(in Precision precision, ReadOnlySpan<Vector256<double>> points)
    {
        if (points.IsEmpty) return null;
        var sb = new StringBuilder(points.Length * 32);
        string first = precision.FormatXYZ(points[0]);
        sb.Append(first).Append(' ');
        for (int i = 1; i < points.Length; i++)
        {
            var p = points[i];
            sb.Append(precision.FormatXYZ(p)).Append(' ');
        }
        sb.Append(first);
        return sb.ToString();
    }

    /// <summary>Erzeugt den Audit-Trail-Eintrag für eine entfernte/geänderte Surface: Typ/GmlId/Attribute bleiben erhalten, Geometrie ist leer.</summary>
    private Surface CreateInvalidSurface(int surfaceIndex, SurfaceError surfaceError)
    {
        return new Surface(
            SurfaceTypes[surfaceIndex],
            SurfaceGmlIds[surfaceIndex],
            SurfaceAttributes[surfaceIndex],
            surfaceError,
            SurfaceCorrection.HasInvalidPolygons,
            [],
            0,
            0);
    }

    /// <summary>Erzeugt eine GmlId für ein neu entstandenes Polygon, abgeleitet von der GmlId seiner Surface.</summary>
    private string GetPolygonGmlId(int surfaceIndex, int polygonIndex)
    {
        var surfaceGmlId = SurfaceGmlIds[surfaceIndex];
        return surfaceGmlId.StartsWith("Face")
            ? $"Poly{surfaceGmlId[4..]}_{polygonIndex}"
            : $"Poly_{surfaceGmlId}_{polygonIndex}";
    }

#if DEBUG
    /// <summary>
    /// Cross-Check-Diagnose (Design Break „SurfaceContour-Neugestaltung", Schritt S1): vergleicht
    /// <see cref="SurfaceContour.GetSurfacePolygon"/>s Ringergebnis (flacher <c>Dictionary&lt;int,int&gt;</c>-
    /// Ringwalk, kann bei einem Hub-Vertex — Out-Degree &gt; 1 innerhalb der Kontur, siehe
    /// <see cref="HalfEdgeMesh.TryBuild"/>, M4 — eine Kante stillschweigend überschreiben) mit dem
    /// neuen, Hub-sicheren <see cref="SurfaceContour.TryBuildRingArrays"/>. Rein additiv/lesend, kein
    /// Einfluss auf den Export selbst.
    /// </summary>
    public static class RingBuilderDiagnostics
    {
        public static int Compared;
        public static int Identical;
        public static int Mismatch;
        public static int NewBuilderFailed;

        public static void PrintSummary()
        {
            Console.WriteLine("=== SurfaceContour.TryBuildRingArrays Cross-Check (Design Break S1) ===");
            Console.WriteLine($"  Verglichen: {Compared}, identisch: {Identical}, abweichend: {Mismatch}, neuer Builder gescheitert: {NewBuilderFailed}");
        }
    }

    private static void ClassifyRingMismatch(SurfaceContour contour, int[] ringPointIndices, int[] ringOffsets)
    {
        RingBuilderDiagnostics.Compared++;
        if (!contour.TryBuildRingArrays(out var origin, out var next, out var ringStart))
        {
            RingBuilderDiagnostics.NewBuilderFailed++;
            return;
        }

        var oldRings = new List<HashSet<(int, int)>>(ringOffsets.Length - 1);
        for (int r = 0; r < ringOffsets.Length - 1; r++)
        {
            int start = ringOffsets[r];
            int end = ringOffsets[r + 1];
            var ringEdges = new HashSet<(int, int)>(end - start);
            for (int i = start; i < end; i++)
            {
                int a = ringPointIndices[i];
                int b = ringPointIndices[i + 1 == end ? start : i + 1];
                ringEdges.Add((a, b));
            }
            oldRings.Add(ringEdges);
        }

        var newRings = new List<HashSet<(int, int)>>(ringStart.Length);
        for (int r = 0; r < ringStart.Length; r++)
        {
            var ringEdges = new HashSet<(int, int)>();
            int he = ringStart[r];
            do
            {
                ringEdges.Add((origin[he], origin[next[he]]));
                he = next[he];
            } while (he != ringStart[r]);
            newRings.Add(ringEdges);
        }

        if (oldRings.Count != newRings.Count)
        {
            RingBuilderDiagnostics.Mismatch++;
            return;
        }

        // Jeder Ring aus dem alten Ergebnis muss (als Kantenmenge, reihenfolgeunabhängig) exakt im
        // neuen Ergebnis vorkommen.
        foreach (var oldRing in oldRings)
        {
            bool found = false;
            foreach (var newRing in newRings)
            {
                if (oldRing.SetEquals(newRing)) { found = true; break; }
            }
            if (!found)
            {
                RingBuilderDiagnostics.Mismatch++;
                return;
            }
        }
        RingBuilderDiagnostics.Identical++;
    }
#endif
}
