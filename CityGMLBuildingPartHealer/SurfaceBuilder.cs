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
/// Wandelt einzelne CityGML-<see cref="Surface"/>s in die interne planare Repräsentation um.
/// Zwei Phasen (bewusst getrennt, siehe <see cref="BuildingPartSolid.TryHeal"/>: Phase 1 läuft für
/// ALLE Surfaces, danach wird das Rohring-<see cref="Topology2D.Core.HalfEdgeMesh"/> als
/// verbindliche Quelle der Randfolgen aufgebaut, erst dann beginnt Phase 2):
/// <see cref="TryCollectRawSurface"/> bildet Rohpunkte auf die global deduplizierten Punkte ab und
/// bestimmt die Best-Fit-Ebene; <see cref="TryRepairSurface"/> projiziert die konformen MESH-Ringe
/// in die Ebene und baut über <see cref="SurfaceCheck.TryCreatePolygonPatch"/> eine topologisch
/// saubere Contour (constrained Delaunay, Winding-Number-Klassifizierung).
/// </summary>
public static class SurfaceBuilder
{

    #region Public build entry

    /// <summary>
    /// Ergebnis von <see cref="TryCollectRawSurface"/>: die Rohring-Punkte einer Surface, bereits in
    /// globale, deduplizierte Indizes aufgelöst (<see cref="GlobalIndices"/>, parallel zu
    /// <see cref="Vertices3d"/>), plus die daraus gefittete Best-Fit-Ebene. Dient als Übergabe an
    /// <see cref="TryRepairSurface"/>; <see cref="GlobalIndices"/> wird zusätzlich für ein früh,
    /// direkt aus den Rohringen aufgebautes <see cref="Topology2D.Core.HalfEdgeMesh"/> genutzt
    /// (rein additiv/DEBUG, siehe <see cref="BuildingPartSolid.TryHeal"/>).
    /// </summary>
    internal readonly record struct RawSurfaceData(
        List<Vector256<double>> Vertices3d,
        List<int> GlobalIndices,
        List<int> RingOffsets,
        IPlane Plane);

    /// <summary>
    /// Phase 1 von <see cref="TryAddSurface"/>s früherem Ablauf (Aufteilung für den Design-Break-
    /// Schritt: früh gebautes Halbkantenmesh direkt aus den Rohringen, vor jeder Reparatur): sammelt
    /// die Ring-Punkte einer Surface über das globale Dedup-Mapping und fittet die Best-Fit-Ebene —
    /// unverändert dieselbe Logik wie zuvor, nur ohne die anschließende 2D-Reparatur. Rein lesend
    /// gegenüber <see cref="BuildingPartSolid.Points"/> (hängt nichts an), daher unabhängig davon, in
    /// welcher Reihenfolge andere Surfaces bereits repariert wurden.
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
    internal static bool TryCollectRawSurface(
        BuildingPartSolid buildingPartSolid,
        Surface surface,
        ReadOnlySpan<int> mapping,
        int pointOffset,
        out RawSurfaceData data)
    {
        data = default;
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
        // globalIndices: dieselbe Ring-Punktfolge wie vertices3d, aber als globale Dedup-Indizes —
        // für die eigentliche Reparatur nicht gebraucht, aber Grundlage für das früh gebaute,
        // additive Rohring-Halbkantenmesh (HalfEdgeMesh.TryBuildFromRawRings).
        var globalIndices = new List<int>(surface.PointCount);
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
                    globalIndices.Add(globalIdx);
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
        if (!TryCreatePlane(buildingPartSolid.Precision, planeKind,
                CollectionsMarshal.AsSpan(buildingPartSolid.Points),
                candidateIndices,
                out var plane, out surfaceErrors) || plane is null)
        {
            goto Failed;
        }

        data = new RawSurfaceData(vertices3d, globalIndices, ringOffsets, plane);
        return true;
    Failed:
        buildingPartSolid.InvalidSurfaces.Add(surface with { SurfaceErrors = surfaceErrors, Polygons = [] });
        return false;
    }

    /// <summary>
    /// Phase 2 von <see cref="TryAddSurface"/>s früherem Ablauf: die eigentliche Reparatur (2D-
    /// Projektion, <see cref="SurfaceCheck.TryCreatePolygonPatch"/>) auf Basis der konformen
    /// MESH-Ringe (<see cref="Topology2D.Core.HalfEdgeMesh.TryGetSurfaceRings"/>, siehe
    /// <see cref="BuildingPartSolid.TryHeal"/>). Die frühere surface-lokale Randvereinfachung
    /// (<c>PolygonPure2DCleaner</c>) entfällt bewusst: sie entfernte kollineare Punkte pro Surface
    /// unabhängig (in unterschiedlichen 2D-Projektionen) und zerstörte damit die Randkonformität
    /// zwischen Nachbarflächen, die anschließend fehleranfällig rekonstruiert werden musste
    /// (<c>SynchronizeCollinearPoints</c>, D2/D7). Die Mesh-Ringe sind bereits Duplikat-kollabiert
    /// und werden verbatim übernommen; die Triangulation verarbeitet kollineare Randpunkte selbst
    /// (Kanten-Split-Vorpfad/Ghost-Aufnahme in <c>Triangulation.InsertPoint</c>).
    /// </summary>
    internal static bool TryRepairSurface(
        BuildingPartSolid buildingPartSolid,
        Surface surface,
        in RawSurfaceData rawData)
    {
        var plane = rawData.Plane;
        var ringOffsets = rawData.RingOffsets;
        var points3d = CollectionsMarshal.AsSpan(rawData.Vertices3d);
        SurfaceError surfaceErrors;

        if (ringOffsets.Count < 2)
        {
            surfaceErrors = SurfaceError.NoValidPolygons;
            goto Failed;
        }

        var points2d = plane.ProjectToLocal(points3d).AsSpan();

        // OPTIMIERUNG 1: ArrayPool statt List<T>, um Heap-Allokationen zu vermeiden
        // Maximal werden points2d.Length Edges benötigt
        OrientedEdge[]? pooledEdges = ArrayPool<OrientedEdge>.Shared.Rent(points2d.Length);
        Span<OrientedEdge> boundaryEdges = pooledEdges.AsSpan(0, points2d.Length);
        int edgeCount = 0;

        // Bounds-Initialisierung für die Inline-Berechnung
        Vector128<double> min = Vector128.Create(double.MaxValue);
        Vector128<double> max = Vector128.Create(double.MinValue);

        int writePtr = 0; // Kompaktierung: nur behaltene Ringe wandern (verbatim) nach vorn

        try
        {
            // Mesh-Ringe verbatim übernehmen (keine Punktentfernung innerhalb behaltener Ringe —
            // die zerstörte früher die Randkonformität zwischen Nachbarflächen). Einzig die
            // Verwerfungs-Semantik des früheren CleanPolygon2D bleibt erhalten: degenerierte
            // Sliver-Ringe (< 3 effektive Ecken nach Kollinear-Zusammenfassung,
            // PolygonPure2DCleaner.HasMinimumCorners) würden die Triangulation als flächenlose
            // Konturen scheitern lassen — Außenring degeneriert => Surface ungültig, Loch
            // degeneriert => nur das Loch überspringen (exakt wie zuvor).
            for (var i = 0; i < ringOffsets.Count - 1; i++)
            {
                int origStart = ringOffsets[i];
                int origEnd = ringOffsets[i + 1];
                int count = origEnd - origStart;

                var source2d = points2d[origStart..origEnd];
                if (!PolygonPure2DCleaner.HasMinimumCorners(buildingPartSolid.Precision, source2d))
                {
                    if (i == 0)
                    {
                        surfaceErrors = SurfaceError.NoValidPolygons;
                        goto Failed;
                    }
                    continue; // Ein degeneriertes Loch wird übersprungen
                }

                source2d.CopyTo(points2d[writePtr..(writePtr + count)]);

                for (int j = writePtr; j < writePtr + count; j++)
                {
                    min = Vector128.Min(min, points2d[j]);
                    max = Vector128.Max(max, points2d[j]);
                }

                for (int j = writePtr; j < writePtr + count - 1; j++)
                {
                    boundaryEdges[edgeCount++] = new OrientedEdge { Source = j, Target = j + 1 };
                }
                boundaryEdges[edgeCount++] = new OrientedEdge { Source = writePtr + count - 1, Target = writePtr };

                writePtr += count;
            }

            points2d = points2d[..writePtr];

            // Wir schneiden den Edge-Span exakt auf die geschriebene Länge zu
            var validEdgesSpan = boundaryEdges[..edgeCount];

            // Die Contour referenziert direkt die globalen Dedup-Indizes; nur wirklich
            // neue Punkte (z. B. Schnittpunkte) werden an die globale Liste angehängt.
            if (!SurfaceCheck.TryCreatePolygonPatch(surface.GmlId, buildingPartSolid.Precision, plane,
                CollectionsMarshal.AsSpan(buildingPartSolid.Points), min, max, points2d,
                validEdgesSpan, // Übergabe direkt als Span
                out var newPoints3d, out var surfaceContour, out var topology, out surfaceErrors) || surfaceContour is null)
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
            buildingPartSolid.SurfaceTopologies.Add(topology);
            // Design Break „Solid-weite Dreiecksstruktur" Stufe 2: dauerhafte feste 2D-Koordinaten
            // fuer die anfaengliche Kontur befuellen, siehe SurfaceLocalCoords2D-Doku.
            buildingPartSolid.SurfaceLocalCoords2D.Add(buildingPartSolid.BuildFixedLocalCoords2D(
                surfaceContour.PointIndices, plane, CollectionsMarshal.AsSpan(buildingPartSolid.Points)));
            buildingPartSolid.DebugEarlyNormal.Add(plane.Normal);
            // Design Break „Solid-weite Dreiecksstruktur" Stufe 3: Dreiecke in den gemeinsamen,
            // global indizierten Speicher uebernehmen, siehe GlobalTriangleMesh-Doku.
            buildingPartSolid.SurfaceGlobalMeshStartTriangle.Add(
                topology is null ? -1 : buildingPartSolid.GlobalMesh.AppendTopology(topology));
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
    /// Design-Break M3: projiziert alle Rohpunkte einer Surface (VOR der ersten globalen 3D-
    /// Deduplizierung, siehe <see cref="BuildingPartSolid.TryHeal"/>) IN PLACE auf eine aus ihnen
    /// selbst gewonnene Ebene. Rohpunkte sind an dieser Stelle noch nicht dedupliziert — ein naiver
    /// Ebenen-Fit direkt aus ihnen würde durch mehrfach digitalisierte (fast identische) Punkte
    /// verzerrt (jeder Duplikat-Punkt zählt im Least-Squares-Fit mit vollem Gewicht). Deshalb
    /// zweistufig: (1) grobe Ebene aus ALLEN Rohpunkten fitten, (2) deren 2D-Projektion lokal
    /// deduplizieren (<see cref="Deduplication.Deduplicate2d"/> — dieselbe Mittelungs-Strategie wie
    /// die globale 3D-Dedup, keine „erster gewinnt"-Logik), (3) aus den gemittelten 3D-Repräsentanten
    /// je Cluster eine verfeinerte Ebene NEU fitten, (4) mit dieser ALLE ursprünglichen Rohpunkte
    /// projizieren. Beide Ebenen werden danach verworfen — die maßgebliche, finale Ebene fittet
    /// weiterhin <see cref="TryCollectRawSurface"/> unverändert, jetzt nur auf besser vorbereiteten
    /// globalen Punkten (nach der anschließenden globalen Deduplizierung).
    /// Numerisch stabilisiert durch einen lokalen Referenzpunkt (erster Rohpunkt), der vor der
    /// Ebenen-Mathematik abgezogen und danach wieder addiert wird — Rohpunkte liegen an dieser
    /// Stelle noch in absoluten, UTM-artigen Koordinaten.
    /// Liefert <c>false</c> ohne jede Änderung, wenn nicht einmal die grobe Ebene gefittet werden
    /// kann (zu wenige/entartete Punkte) — Sicherheitsnetz: die Surface bleibt unangetastet und
    /// durchläuft die bestehende Fehlerbehandlung unverändert.
    /// </summary>
    internal static bool TryProjectRawPointsOntoOwnPlane(
        in Precision precision,
        SurfaceType surfaceType,
        Span<Vector256<double>> rawPoints)
    {
        if (rawPoints.Length < 3)
            return false;

        var reference = rawPoints[0];
        var local = new Vector256<double>[rawPoints.Length];
        for (int i = 0; i < local.Length; i++)
            local[i] = rawPoints[i] - reference;

        var planeKind = GetPlaneKind(surfaceType);
        var allIndices = new BitSet(local.Length);
        for (int i = 0; i < local.Length; i++)
            allIndices.Set(i);

        if (!IPlane.TryCreate(planeKind, precision, local, allIndices, out var roughPlane) || roughPlane is null)
            return false;

        var points2d = new Vector128<double>[local.Length];
        for (int i = 0; i < local.Length; i++)
            points2d[i] = roughPlane.ProjectToLocal(local[i]);

        var refinedPlane = roughPlane;
        if (Deduplication.Deduplicate2d(points2d, precision.Decimals, precision.PointThreshold,
                out _, out var uniquePoints2d, out var mapping2d)
            && uniquePoints2d.Length >= 3)
        {
            // Repräsentanten: Mittelwert der ORIGINALEN (referenz-relativen) 3D-Rohkoordinaten je
            // Cluster (nicht die 2D-projizierten) — jeder physische Punkt zählt genau einmal.
            var clusterSum = new Vector256<double>[uniquePoints2d.Length];
            var clusterCount = new int[uniquePoints2d.Length];
            for (int i = 0; i < local.Length; i++)
            {
                int c = mapping2d[i];
                clusterSum[c] += local[i];
                clusterCount[c]++;
            }
            var representatives = new Vector256<double>[uniquePoints2d.Length];
            for (int c = 0; c < representatives.Length; c++)
                representatives[c] = clusterSum[c] * (1.0 / clusterCount[c]);

            var repIndices = new BitSet(representatives.Length);
            for (int i = 0; i < representatives.Length; i++)
                repIndices.Set(i);

            if (IPlane.TryCreate(planeKind, precision, representatives, repIndices, out var refitPlane)
                && refitPlane is not null)
            {
                refinedPlane = refitPlane;
            }
        }

        for (int i = 0; i < rawPoints.Length; i++)
        {
            rawPoints[i] = refinedPlane.ProjectToGlobal(refinedPlane.ProjectToLocal(local[i])) + reference;
        }

        return true;
    }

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
    internal static PlaneKind GetPlaneKind(SurfaceType surfaceType)
        => surfaceType switch
        {
            SurfaceType.Ground => PlaneKind.Horizontal,
            SurfaceType.Wall => PlaneKind.Vertical,
            _ => PlaneKind.General
        };

    #endregion



}
