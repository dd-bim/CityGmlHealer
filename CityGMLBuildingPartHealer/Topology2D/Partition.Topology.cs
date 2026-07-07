using CityGMLBuildingPartHealer.Topology2D.Core;

using CityGmlElements.Errors;

using CityGmlGeometry;

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace CityGMLBuildingPartHealer.Topology2D;


public sealed partial class Partition
{
    /// <summary>
    /// Schwellwert für <see cref="GetPolygonFaces"/>: eine Nebenkomponente muss mindestens diesen
    /// Anteil der Gesamtfläche verfehlen, um als vernachlässigbar (statt als echte, nicht
    /// automatisch reparierbare Fragmentierung) zu gelten.
    /// </summary>
    public const double AreaRatioTolerance = 0.9;

    /// <summary>
    /// Bestimmt anhand der Winding-Numbers (<see cref="ClassifyFaces"/>), welche Faces zum
    /// "Inneren" der eingefügten Randkanten gehören, und liefert die größte zusammenhängende
    /// Komponente zurück. Mehrere große Komponenten (siehe <see cref="AreaRatioTolerance"/>)
    /// deuten auf eine Selbstüberschneidung hin, die nicht automatisch behebbar ist
    /// (<see cref="SurfaceError.Decomposed"/>). Bei <paramref name="doUnion"/><c>=true</c>
    /// (Vereinigung zweier bereits gemergter Surfaces) wird stattdessen strikt verlangt, dass
    /// nur eine Vorzeichenrichtung an Komponenten existiert.
    /// </summary>
    public SurfaceError GetPolygonFaces(out List<Face> polygonFaces, bool doUnion = false)
    {
        var windingNumbers = ClassifyFaces();
#if false
        WriteSvg("debug_winding.svg", windingNumbers);
#endif
        var (neg, pos) = SplitByWindingNumber(windingNumbers);
        bool hasNegative = neg.Count > 0;
        bool hasPositive = pos.Count > 0;

        var surfaceError = SurfaceError.None;
        if (!(hasNegative || hasPositive) || (doUnion && hasPositive && hasNegative))
        {
            surfaceError = SurfaceError.InvalidTopology;
            goto Failure;
        }

        var components = new List<List<Face>>();
        if (hasNegative)
        {
            components.AddRange(GetComponents(neg));
        }
        if (hasPositive)
        {
            components.AddRange(GetComponents(pos));
        }

        if (components.Count != 1)
        {
            if (doUnion)
            {
                // Mehrere Komponenten deuten auf eine komplexe Fragmentierung hin, die wir nicht automatisch reparieren können
                surfaceError = SurfaceError.Decomposed;
                goto Failure;
            }

            double totalArea = Face.CombinedArea(components[0]);
            double maxArea = totalArea;
            int maxAreaIndex = 0;
            for (int i = 1; i < components.Count; i++)
            {
                double area = Face.CombinedArea(components[i]);
                totalArea += area;
                if (area > maxArea)
                {
                    maxArea = area;
                    maxAreaIndex = i;
                }
            }
            if (maxArea < totalArea * AreaRatioTolerance)
            {
                // Mehrere große Komponenten deuten auf eine komplexe Selbstüberschneidung hin, die wir nicht automatisch reparieren können
                surfaceError = SurfaceError.Decomposed;
                goto Failure;
            }
            components[0] = components[maxAreaIndex];
        }
        polygonFaces = components[0];
        if (polygonFaces.Count == 0)
        {
            surfaceError = SurfaceError.NoValidPolygons;
            goto Failure;
        }

        return surfaceError;
    Failure:
        polygonFaces = [];
        return surfaceError;
    }

    /// <summary>
    /// Flutet von einer an <paramref name="boundaryVertex"/> anliegenden fixierten (Constraint-)
    /// Kante aus alle Faces auf deren Innenseite, bis wieder eine fixierte Kante erreicht wird.
    /// Stößt die Flutung auf die <see cref="Exterior"/>-Face, ist die Randkette nicht geschlossen —
    /// dann wird abgebrochen und <c>false</c> zurückgegeben.
    /// </summary>
    public bool GetInnerFaces(SubVertex boundaryVertex, List<Face> innerFaces)
    {
        innerFaces.Clear();
        Face? startFace = null;
        foreach (var she in boundaryVertex.IncidentSubHalfEdges)
        {
            if (she.IsFixed)
            {
                startFace = she.Face;
                break;
            }
            if (she.Twin.IsFixed)
            {
                startFace = she.Twin.Face;
                break;
            }
        }

        if (startFace is null || startFace == Exterior)
        {
            return false;
        }

        var visited = new BitSet();

        var queue = _faceQueueCache;
        queue.Clear();

        visited.Add(startFace.Id);
        queue.Enqueue(startFace);
        innerFaces.Add(startFace);

        while (queue.TryDequeue(out var current))
        {
            if (IsTriangulation)
            {
                var she = current.Anchor;
                for (int i = 0; i < 3; i++)
                {
                    if (!(she.IsFixed || she.Twin.IsFixed))
                    {
                        var neighbor = she.Twin.Face;
                        if (neighbor == Exterior)
                        {
                            innerFaces.Clear();
                            return false;
                        }
                        if (visited.Add(neighbor.Id))
                        {
                            innerFaces.Add(neighbor);
                            queue.Enqueue(neighbor);
                        }
                    }
                    she = she.Next;
                }
            }
            else
            {
                foreach (var she in current.Boundary)
                {
                    if (she.IsFixed || she.Twin.IsFixed)
                    {
                        continue;
                    }

                    var neighbor = she.Twin.Face;
                    if (neighbor == Exterior)
                    {
                        innerFaces.Clear();
                        return false;
                    }
                    if (visited.Add(neighbor.Id))
                    {
                        innerFaces.Add(neighbor);
                        queue.Enqueue(neighbor);
                    }
                }
            }
        }

        return true;
    }
    /// <summary>
    /// Liest aus den Randkanten einer Face-Komponente (<see cref="GetFaceComponentBoundary"/>) die
    /// geschlossenen Randringe aus. Bereinigt dabei sowohl rein topologische Duplikate (innere,
    /// durch Constraint-Splits entstandene Punkte auf derselben ursprünglichen Kante) als auch
    /// geometrisch kollineare Punkte innerhalb der Toleranz (<see cref="IsGeometricallyCollinear"/>),
    /// inklusive Sonderbehandlung der Ringschluss-Naht (Übergang letzter→erster Punkt kann
    /// ebenfalls kollinear sein). <paramref name="removedCollinear"/>/<paramref name="hasNewVertices"/>
    /// signalisieren dem Aufrufer (<see cref="SurfaceCheck"/>), ob die Triangulation mit den
    /// bereinigten Punkten neu aufgebaut werden muss.
    /// </summary>
    public bool GetComponentRings(
        in Precision precision, // Die Toleranz wird nun für den geometrischen Check benötigt
        BitSet boundarySubHalfEdges,
        out BitSet subVertices,
        out OrientedEdge[] boundaryEdges,
        out bool removedCollinear,
        out bool hasNewVertices,
        out double area)
    {
        hasNewVertices = false;
        removedCollinear = false;
        subVertices = new BitSet();

        int totalEdgesCount = boundarySubHalfEdges.Count;
        boundaryEdges = new OrientedEdge[totalEdgesCount];
        int edgeWriteIdx = 0;

        double maxDistance = precision.PointThreshold;
        area = 0;

        // Temporärer Buffer für die Ecken des aktuellen Rings
        Span<int> currentRingVertices = totalEdgesCount <= 256 ? stackalloc int[totalEdgesCount] : new int[totalEdgesCount];

        while (boundarySubHalfEdges.TryGetFirst(out int startEdge))
        {
            var firstVertex = SubHalfEdges[startEdge].Origin;
            var currentEdge = startEdge;

            int ringVerticesCount = 0;
            int lastParent = -1;// SubHalfEdges[startEdge].Parent;

            // 1. Schritt: Ring topologisch ablaufen
            while (true)
            {
                if (!boundarySubHalfEdges.Remove(currentEdge))
                {
                    // Erfolg: Die Schleife ist sauber ausgelaufen und hat sich geschlossen
                    currentEdge = startEdge;
                    break;
                }
                var ce = SubHalfEdges[currentEdge];
                int currentParent = ce.Parent.Id;
                int currentVertexId = ce.Origin.Id;

                // --- STUFE 1: REIN TOPOLOGISCHER FILTER ---
                // Wenn der Parent identisch ist, ist es ein innerer Split -> sofort überspringen
                if (currentParent == lastParent)
                {
                    removedCollinear = true;
                    if (ce.Destination == firstVertex)
                    {
                        currentEdge = startEdge;
                        break;
                    }

                    // Nächste Kante suchen und weiterrotieren
                    goto FindNextEdge;
                }

                // --- STUFE 2: GEOMETRISCHER KOLINEARITÄTS-CHECK ---
                if (ringVerticesCount >= 2)
                {
                    int vIdPrevPrev = currentRingVertices[ringVerticesCount - 2];
                    int vIdPrev = currentRingVertices[ringVerticesCount - 1];

                    if (IsGeometricallyCollinear(vIdPrevPrev, vIdPrev, currentVertexId, maxDistance))
                    {
                        currentRingVertices[ringVerticesCount - 1] = currentVertexId;
                        lastParent = currentParent;
                        removedCollinear = true;

                        if (ce.Destination == firstVertex)
                        {
                            currentEdge = startEdge;
                            break;
                        }
                        goto FindNextEdge;
                    }
                }

                // Punkt als valide Ecke sichern
                currentRingVertices[ringVerticesCount++] = currentVertexId;
                lastParent = currentParent;

                if (ce.Destination == firstVertex)
                {
                    if (SubHalfEdges[startEdge].Parent.Id == currentParent && ringVerticesCount > 0)
                    {
                        currentRingVertices[1..ringVerticesCount].CopyTo(currentRingVertices[..]);
                        ringVerticesCount--;
                        removedCollinear = true;
                    }
                    currentEdge = startEdge;
                    break;
                }

            FindNextEdge:
                // Nächste Rand-Halbkante über Rotation ermitteln
                var breakEdge = ce.Twin;
                var nextEdge = breakEdge.Left;
                while (nextEdge != breakEdge)
                {
                    if (boundarySubHalfEdges.Contains(nextEdge.Id)) break;
                    nextEdge = nextEdge.Left;
                }

                if (nextEdge == breakEdge)
                {
                    // Sackgassen-Schutz: Wenn keine Kante mehr im BitSet ist, aber wir am firstVertex stehen,
                    // war das der erfolgreiche letzte Schritt.
                    if (ce.Destination == firstVertex)
                    {
                        currentEdge = startEdge;
                        break;
                    }
                    goto Failure; // Echter topologischer Abriss
                }
                currentEdge = nextEdge.Id;
            }
            // --- STUFE 3: REINIGUNG DER NAHTSTELLEN AM RINGSCHLUSS ---
            // Nach dem vollständigen Umlauf müssen wir Anfang und Ende des Rings geometrisch prüfen,
            // da Verschmelzungsnähte exakt auf dem Start-/Endpunkt liegen können.
            bool ringChanged;
            do
            {
                ringChanged = false;
                if (ringVerticesCount < 3) break;

                // Check am Ende des Rings (Umlauf auf den Anfang)
                if (IsGeometricallyCollinear(currentRingVertices[ringVerticesCount - 2], currentRingVertices[ringVerticesCount - 1], currentRingVertices[0], maxDistance))
                {
                    ringVerticesCount--;
                    ringChanged = true;
                    removedCollinear = true;
                }
                // Check am Anfang des Rings (Umlauf vom Ende her)
                if (ringVerticesCount >= 3 && IsGeometricallyCollinear(currentRingVertices[ringVerticesCount - 1], currentRingVertices[0], currentRingVertices[1], maxDistance))
                {
                    currentRingVertices[1..ringVerticesCount].CopyTo(currentRingVertices[..]);
                    ringVerticesCount--;
                    ringChanged = true;
                    removedCollinear = true;
                }
            } while (ringChanged);

            if (ringVerticesCount < 3 || startEdge != currentEdge)
            {
                goto Failure;
            }

            // 2. Schritt: Strukturierte Daten (Edges & BitSets) fehlerfrei befüllen
            int startVertexId = currentRingVertices[0];
            subVertices.Add(startVertexId);

            if (SubVertices[startVertexId].Vertex is null)
                hasNewVertices = true;

            int prevVertexId = startVertexId;
            for (int j = 1; j < ringVerticesCount; j++)
            {
                int currentVertexId = currentRingVertices[j];
                subVertices.Add(currentVertexId);

                if (SubVertices[currentVertexId].Vertex is null)
                    hasNewVertices = true;
                area += SubVertices[prevVertexId].Point.Area2(SubVertices[currentVertexId].Point);
                boundaryEdges[edgeWriteIdx++] = new OrientedEdge(prevVertexId, currentVertexId);
                prevVertexId = currentVertexId;
            }
            area += SubVertices[prevVertexId].Point.Area2(SubVertices[startVertexId].Point);
            boundaryEdges[edgeWriteIdx++] = new OrientedEdge(prevVertexId, startVertexId);
        }

        if (edgeWriteIdx < totalEdgesCount)
        {
            Array.Resize(ref boundaryEdges, edgeWriteIdx);
        }
        area *= 0.5;
        return true;

    Failure:
        boundaryEdges = [];
        area = 0;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    /// <summary>Prüft, ob vId2 innerhalb von <paramref name="threshold"/> auf der Geraden vId1-vId3 liegt (Abstand Punkt-zu-Gerade über die Parallelogrammfläche).</summary>
    private bool IsGeometricallyCollinear(int vId1, int vId2, int vId3, double threshold)
    {
        var p1 = Vertices[vId1].Point;
        var p2 = Vertices[vId2].Point;
        var p3 = Vertices[vId3].Point;

        var v1 = p2 - p1;
        var v2 = p3 - p2;

        double len1Sq = Vector128.Dot(v1, v1);
        double len2Sq = Vector128.Dot(v2, v2);

        if (len1Sq < 1e-20 || len2Sq < 1e-20) return true;

        // Abstand von p2 zur unendlichen Verbindungslinie p1 -> p3 (Fläche des Parallelogramms)
        double area = (v1.GetElement(0) * v2.GetElement(1)) - (v1.GetElement(1) * v2.GetElement(0));
        double baseLenSq = Vector128.Dot(p3 - p1, p3 - p1);

        if (baseLenSq < 1e-20) return true; // Reiner Spike

        double distance = Math.Abs(area) / Math.Sqrt(baseLenSq);
        return distance <= threshold;
    }

    /// <summary>Sammelt alle SubHalfEdges einer Face-Menge, deren Twin außerhalb der Menge liegt — also deren äußeren Rand.</summary>
    public void GetFaceComponentBoundary(ReadOnlySpan<Face> faces, out BitSet boundarySubHalfEdges)
    {
        var faceSet = new BitSet();
        for (var i = 0; i < faces.Length; i++)
        {
            var face = faces[i];
            faceSet.Add(face.Id);
        }

        // Step 1: Collect boundary edges (subHalfEdges)
        boundarySubHalfEdges = new BitSet();

        if (IsTriangulation)
        {
            foreach (var face in faces)
            {
                SubHalfEdge she = face.Anchor, twin = she.Twin;
                if (!faceSet.Contains(twin.Face.Id))
                {
                    boundarySubHalfEdges.Add(she.Id);
                }
                she = she.Next; twin = she.Twin;
                if (!faceSet.Contains(twin.Face.Id))
                {
                    boundarySubHalfEdges.Add(she.Id);
                }
                she = she.Next; twin = she.Twin;
                if (!faceSet.Contains(twin.Face.Id))
                {
                    boundarySubHalfEdges.Add(she.Id);
                }
            }
        }
        else
        {
            foreach (var face in faces)
            {
                foreach (var she in face.Boundary)
                {
                    var twin = she.Twin;
                    if (!faceSet.Contains(twin.Face.Id))
                    {
                        boundarySubHalfEdges.Add(she.Id);
                    }
                }
            }
        }
    }

    /// <summary>Zerlegt eine Face-Menge per Flood-Fill (über die reine Face-Nachbarschaft, unabhängig von Constraint-Kanten) in ihre zusammenhängenden Inseln.</summary>
    private List<List<Face>> GetComponents(List<Face> allFaces)
    {
        var components = new List<List<Face>>();
        // Wir arbeiten auf einer Kopie, da wir Bits "abgrasen"
        var queue = _faceQueueCache;
        var remaining = new BitSet();
        remaining.Clear();
        foreach (var face in allFaces) remaining.Add(face.Id);

        foreach (var seed in allFaces)
        {
            // Flood-Fill für eine zusammenhängende Insel
            if (!remaining.Remove(seed.Id)) continue; // Schon besucht
            var component = new List<Face>(8);
            queue.Clear();
            queue.Enqueue(seed);
            component.Add(seed);

            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                foreach (var she in current.Boundary)
                {
                    var neighbor = she.Twin.Face;
                    // Wichtig: Hier ignorieren wir 'IsFixed', da wir 
                    // die innere Verbundenheit der Insel suchen!
                    if (remaining.Remove(neighbor.Id))
                    {
                        component.Add(neighbor);
                        queue.Enqueue(neighbor);
                    }
                }
            }
            components.Add(component);
        }
        return components;
    }

    /// <summary>Teilt die Faces nach dem Vorzeichen ihrer Winding-Number auf (negativ/positiv); Faces mit Winding-Number 0 (außerhalb aller Ringe) fallen komplett heraus.</summary>
    private (List<Face> neg, List<Face> pos) SplitByWindingNumber(ReadOnlySpan<int> windingNumber)
    {
        var neg = new List<Face>(Faces.Count);
        var pos = new List<Face>(Faces.Count);
        for (int i = 0; i < Faces.Count; i++)
        {
            int w = windingNumber[i];
            var face = Faces[i];
            if (w < 0)
            {
                neg.Add(face);
            }
            else if (w > 0)
            {
                pos.Add(face);
            }
        }
        return (neg, pos);
    }

    /// <summary>
    /// Berechnet für jede Face ihre Winding-Number relativ zu allen als <c>IsFixed</c> markierten
    /// Constraint-Kanten: startet bei der <see cref="Exterior"/>-Face (Winding-Number 0) und
    /// flutet levelweise über die Nachbarschaft, wobei jede überquerte Constraint-Kante die
    /// Winding-Number je nach Richtung um ±1 ändert. Ergebnis ist die Grundlage für
    /// <see cref="GetPolygonFaces"/> (innen = Winding-Number ≠ 0). Läuft in Runden statt strikt
    /// BFS, weil eine Face von mehreren Seiten mit unterschiedlichen Winding-Numbers erreicht
    /// werden kann — es gewinnt jeweils der betragsmäßig größte Wert.
    /// </summary>
    public ReadOnlySpan<int> ClassifyFaces()
    {
        int faceCount = Faces.Count;
        var windingById = _faceWindingCache;
        if (windingById.Length < faceCount)
        {
            Array.Resize(ref _faceWindingCache, faceCount);
            windingById = _faceWindingCache;
        }
        Array.Fill(windingById, int.MinValue);

        var nextWindingById = _faceNextWindingCache;
        if (nextWindingById.Length < faceCount)
        {
            Array.Resize(ref _faceNextWindingCache, faceCount);
            nextWindingById = _faceNextWindingCache;
        }
        Array.Fill(nextWindingById, int.MinValue);

        var finalizedFaces = new BitSet();
        var nextLevelFaces = new BitSet();
        var touchedNextLevel = _faceTouchedIdsCache;
        var currentLevel = _faceLevelListCache;
        var nextLevel = _faceNextLevelListCache;
        currentLevel.Clear();
        currentLevel.Add(Exterior);
        nextLevel.Clear();
        touchedNextLevel.Clear();
        var floodQueue = _faceQueueCache;

        windingById[Exterior.Id] = 0;

        while (currentLevel.Count > 0)
        {
            nextLevelFaces.Clear();
            nextLevel.Clear();

            foreach (var seedFace in currentLevel)
            {
                int seedId = seedFace.Id;
                if (!finalizedFaces.Add(seedId))
                    continue;

                floodQueue.Clear();
                floodQueue.Enqueue(seedFace);

                while (floodQueue.TryDequeue(out var fA))
                {
                    int wA = windingById[fA.Id];

                    foreach (var she in fA.Boundary)
                    {
                        var stw = she.Twin;
                        var fB = stw.Face;
                        int faceIdB = fB.Id;
                        if (finalizedFaces.Contains(faceIdB))
                            continue;

                        int delta = 0;
                        if (she.IsFixed) delta--; // Wir gehen GEGEN die Ring-Richtung
                        if (stw.IsFixed) delta++; // Wir gehen MIT der Ring-Richtung

                        if (delta == 0)
                        {
                            windingById[faceIdB] = wA;
                            finalizedFaces.Add(faceIdB);
                            floodQueue.Enqueue(fB);
                            continue;
                        }

                        int targetW = wA + delta;
                        int currentW = nextWindingById[faceIdB];
                        if (currentW == int.MinValue)
                        {
                            nextWindingById[faceIdB] = targetW;
                            touchedNextLevel.Add(faceIdB);
                            if (nextLevelFaces.Add(faceIdB))
                            {
                                nextLevel.Add(fB);
                            }
                        }
                        else if (Math.Abs(targetW) > Math.Abs(currentW))
                        {
                            nextWindingById[faceIdB] = targetW;
                        }
                    }
                }
            }

            currentLevel.Clear();
            foreach (var face in nextLevel)
            {
                if (!finalizedFaces.Contains(face.Id))
                {
                    windingById[face.Id] = nextWindingById[face.Id];
                    currentLevel.Add(face);
                }
            }
            nextLevel.Clear();

            foreach (int faceId in touchedNextLevel)
            {
                nextWindingById[faceId] = int.MinValue;
            }
            touchedNextLevel.Clear();
        }

        return windingById.AsSpan(0, faceCount);
    }

}
