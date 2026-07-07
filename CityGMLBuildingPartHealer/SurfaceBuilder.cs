using CityGMLBuildingPartHealer.Topology2D;
using CityGMLBuildingPartHealer.Topology2D.Core;

using CityGmlElements.Elements;
using CityGmlElements.Errors;

using CityGmlGeometry;
using CityGmlGeometry.Plane;

using System.Buffers;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

using static CityGmlGeometry.VectorExtensions;

namespace CityGMLBuildingPartHealer;

/// <summary>
/// Wandelt einzelne CityGML-<see cref="Surface"/>s in die interne planare Repräsentation um:
/// Rohpunkte auf die global deduplizierten Punkte abbilden, Best-Fit-Ebene bestimmen, Ringe in
/// die Ebene projizieren und lokal bereinigen (<see cref="PolygonPure2DCleaner"/>), dann über
/// <see cref="SurfaceCheck.TryCreatePolygonPatch"/> zu einer topologisch sauberen Contour
/// zusammensetzen (constrained Delaunay, Winding-Number-Klassifizierung, Kollinear-Bereinigung).
/// </summary>
public static class SurfaceBuilder
{

    #region Public build entry

    /// <summary>
    /// Verarbeitet eine einzelne CityGML-Surface: sammelt ihre Ring-Punkte über das globale
    /// Dedup-Mapping, bestimmt die Best-Fit-Ebene, bereinigt jeden Ring lokal (aufeinanderfolgende
    /// Duplikate/kollineare Punkte) und baut daraus über die 2D-Topologie eine <see cref="SurfaceContour"/> auf.
    /// </summary>
    /// <param name="buildingPartSolid">Target solid; <see cref="BuildingPartSolid.Points"/> enthält bereits
    /// die global dedupizierten, Anchor-relativen Punkte.</param>
    /// <param name="surface">Die zu verarbeitende CityGML-Surface.</param>
    /// <param name="mapping">
    /// Globales Mapping Rohpunkt-Index → deduplizierter Index in <see cref="BuildingPartSolid.Points"/>,
    /// wie es <see cref="Deduplication.Deduplicate3d"/> liefert.
    /// </param>
    /// <param name="pointOffset">
    /// Startposition dieser Surface im flachen Rohpunkt-Puffer aus Phase 1 von
    /// <see cref="BuildingPartSolid.TryHeal"/>; zusammen mit <paramref name="mapping"/> ergibt sich
    /// der globale deduplizierte Index jedes Ring-Punktes.
    /// </param>
    internal static bool TryAddSurface(
        BuildingPartSolid buildingPartSolid,
        Surface surface,
        ReadOnlySpan<int> mapping,
        int pointOffset)
    {
        ArgumentNullException.ThrowIfNull(buildingPartSolid);
        ArgumentNullException.ThrowIfNull(surface);

        if (surface.SurfaceErrors != SurfaceError.None)
        {
            buildingPartSolid.InvalidSurfaces.Add(surface);
            return false;
        }

        // globalPoints ist ein Snapshot des Backing-Arrays; es wird nur während der
        // Ring-Schleife (vor AddRange) gelesen, sodass kein Stale-Span entsteht.
        var globalPoints = CollectionsMarshal.AsSpan(buildingPartSolid.Points);

        var ringOffsets = new List<int>(surface.RingCount + 1) { 0 };
        // vertices3d wird direkt mit Anchor-relativen Punkten aus dem globalen Puffer befüllt –
        // kein gesonderter Anchor-Abzug mehr nötig.
        var vertices3d = new List<Vector256<double>>(surface.PointCount);
        // candidateIndices: globale Dedup-Indizes der Fit-Kandidaten; das BitSet
        // dedupliziert mehrfach referenzierte Punkte (z. B. gemeinsame Ringecken) automatisch
        var candidateIndices = new BitSet(buildingPartSolid.Points.Count);

        int validPolygonCount = 0;

        // rawIdx zählt die Position im flachen Rohpunkt-Puffer dieser Surface (= Phase 1 von TryHeal).
        // Er muss für JEDEN Ring (auch fehlerhafte) weitergeschaltet werden, damit das Mapping stimmt.
        int rawIdx = 0;

        foreach (var polygon in surface.Polygons)
        {
            bool polygonHasErrors = polygon.PolygonErrors != PolygonError.None;
            bool isFirstRing = true;
            bool exteriorInvalid = false;

            foreach (var ring in polygon.LinearRings)
            {
                int ringPointCount = ring.Points.Length;
                bool ringInvalid = ring.LinearRingErrors != LinearRingError.None || ringPointCount < 3;

                // Ungültige Ringe, Fehler-Polygone oder nach einem ungültigen Außenring:
                // rawIdx weiterschalten, aber keine Punkte sammeln.
                if (polygonHasErrors || exteriorInvalid || ringInvalid)
                {
                    rawIdx += ringPointCount;
                    // Außenring-Fehler nur beim ersten Ring setzen
                    if (!polygonHasErrors && isFirstRing && ringInvalid)
                        exteriorInvalid = true;
                    isFirstRing = false;
                    continue;
                }

                isFirstRing = false;
                for (int k = 0; k < ringPointCount; k++)
                {
                    // Anchor-relativer, deduplizierter Punkt direkt aus dem globalen Puffer
                    int globalIdx = mapping[pointOffset + rawIdx];
                    vertices3d.Add(globalPoints[globalIdx]);
                    candidateIndices.Set(globalIdx);
                    rawIdx++;
                }
                ringOffsets.Add(vertices3d.Count);
            }

            if (!polygonHasErrors && !exteriorInvalid)
                validPolygonCount++;
        }

        SurfaceError surfaceErrors;
        if (validPolygonCount == 0)
        {
            surfaceErrors = SurfaceError.NoValidPolygons;
            goto Failed;
        }

        var planeKind = GetPlaneKind(surface.SurfaceType);
        var points3d = CollectionsMarshal.AsSpan(vertices3d);
        if (!TryCreatePlane(buildingPartSolid.Precision, planeKind,
                CollectionsMarshal.AsSpan(buildingPartSolid.Points),
                candidateIndices,
                out var plane, out surfaceErrors) || plane is null)
        {
            goto Failed;
        }

        var points2d = plane.ProjectToLocal(points3d).AsSpan();
        int writePtr = 0; // Zeigt immer auf die nächste freie Stelle im Ziel-Array

        // OPTIMIERUNG 1: ArrayPool statt List<T>, um Heap-Allokationen zu vermeiden
        // Maximal werden points2d.Length Edges benötigt
        OrientedEdge[]? pooledEdges = ArrayPool<OrientedEdge>.Shared.Rent(points2d.Length);
        Span<OrientedEdge> boundaryEdges = pooledEdges.AsSpan(0, points2d.Length);
        int edgeCount = 0;

        // Bounds-Initialisierung für die Inline-Berechnung
        Vector128<double> min = Vector128.Create(double.MaxValue);
        Vector128<double> max = Vector128.Create(double.MinValue);
        bool hasValidPoints = false;

        try
        {
            for (var i = 0; i < ringOffsets.Count - 1; i++)
            {
                int origStart = ringOffsets[i];
                int origEnd = ringOffsets[i + 1];

                var source2d = points2d[origStart..origEnd];
                var target2d = points2d[writePtr..(writePtr + source2d.Length)];

                // OPTIMIERUNG 2: Wir übergeben min/max per 'ref' direkt in die Methode
                if (!PolygonPure2DCleaner.CleanPolygon2D(
                    buildingPartSolid.Precision,
                    source2d,
                    target2d,
                    ref min,
                    ref max,
                    ref hasValidPoints,
                    out int finalCount))
                {
                    if (i == 0)
                    {
                        surfaceErrors = SurfaceError.NoValidPolygons;
                        goto Failed;
                    }
                    continue; // Ein fehlerhaftes Loch wird übersprungen
                }

                // OPTIMIERUNG 3: Edges direkt im Span erzeugen (Vermeidung von List.Add-Overhead)
                for (int j = 0; j < finalCount - 1; j++)
                {
                    boundaryEdges[edgeCount++] = new OrientedEdge { Source = writePtr + j, Target = writePtr + j + 1 };
                }
                boundaryEdges[edgeCount++] = new OrientedEdge { Source = writePtr + finalCount - 1, Target = writePtr };

                writePtr += finalCount;
            }

            points2d = points2d[..writePtr];

            // TryGetBounds wurde komplett wegrationalisiert
            if (!hasValidPoints)
            {
                surfaceErrors = SurfaceError.NoValidPolygons;
                goto Failed;
            }

            // Wir schneiden den Edge-Span exakt auf die geschriebene Länge zu
            var validEdgesSpan = boundaryEdges[..edgeCount];

            // Die Contour referenziert direkt die globalen Dedup-Indizes; nur wirklich
            // neue Punkte (z. B. Schnittpunkte) werden an die globale Liste angehängt.
            if (!SurfaceCheck.TryCreatePolygonPatch(surface.GmlId, buildingPartSolid.Precision, plane,
                CollectionsMarshal.AsSpan(buildingPartSolid.Points), min, max, points2d,
                validEdgesSpan, // Übergabe direkt als Span
                out var newPoints3d, out var surfaceContour, out surfaceErrors) || surfaceContour is null)
            {
                goto Failed;
            }
            if (newPoints3d.Length > 0)
            {
                buildingPartSolid.Points.AddRange(newPoints3d);
            }
            buildingPartSolid.SurfaceContours.Add(surfaceContour);
            buildingPartSolid.SurfaceTypes.Add(surface.SurfaceType);
            buildingPartSolid.SurfaceGmlIds.Add(surface.GmlId);
            buildingPartSolid.SurfaceAttributes.Add(surface.Attributes);
            buildingPartSolid.SurfaceErrors.Add(SurfaceError.None);
            buildingPartSolid.SurfaceCorrections.Add(surface.SurfaceCorrections);
            buildingPartSolid.SurfacePlanes.Add(plane);
            buildingPartSolid.SurfaceTriangleIndices.Add([]); // Wird später gefüllt, wenn die Dreiecksvermaschung stattfindet
        }
        finally
        {
            // Speicher sicher zurückgeben
            if (pooledEdges != null) ArrayPool<OrientedEdge>.Shared.Return(pooledEdges);
        }

        return true;
    Failed:
        buildingPartSolid.InvalidSurfaces.Add(surface with { SurfaceErrors = surfaceErrors, Polygons = [] });
        return false;
    }

    #endregion

    #region Helpers

    /// <summary>
    /// Fittet die Best-Fit-Ebene für eine Surface anhand ihrer globalen, deduplizierten
    /// Punktindizes (<paramref name="candidateIndices"/>). Benötigt mindestens 3 Kandidatenpunkte.
    /// </summary>
    private static bool TryCreatePlane(
        in Precision precision,
        PlaneKind planeKind,
        ReadOnlySpan<Vector256<double>> allPoints,
        BitSet candidateIndices,
        out IPlane? plane,
        out SurfaceError surfaceError)
    {
        if (candidateIndices.Count < 3)
        {
            plane = null;
            surfaceError = SurfaceError.NotPlanar;
            return false;
        }
        if (!IPlane.TryCreate(planeKind, precision, allPoints, candidateIndices, out plane))
        {
            surfaceError = SurfaceError.NotPlanar;
            return false;
        }

        surfaceError = SurfaceError.None;
        return true;
    }



    /// <summary>
    /// Ordnet einer Surface die für ihren Typ bevorzugte Ebenenart zu: Ground → horizontale Ebene
    /// (Normale fix (0,0,±1)), Wall → vertikale Ebene (Normale fix in der XY-Ebene), Roof →
    /// allgemeine Ebene (freie Normale) — jeweils die Ebenenart, die für die typische
    /// Ausrichtung dieses Surface-Typs am robustesten fittet.
    /// </summary>
    private static PlaneKind GetPlaneKind(SurfaceType surfaceType)
        => surfaceType switch
        {
            SurfaceType.Ground => PlaneKind.Horizontal,
            SurfaceType.Wall => PlaneKind.Vertical,
            _ => PlaneKind.General
        };

    #endregion



}
