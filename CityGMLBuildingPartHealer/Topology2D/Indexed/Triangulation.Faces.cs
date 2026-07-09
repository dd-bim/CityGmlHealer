using CityGMLBuildingPartHealer.Topology2D.Core;

using CityGmlGeometry;

using System.Runtime.Intrinsics;

using static CityGmlGeometry.VectorExtensions;

namespace CityGMLBuildingPartHealer.Topology2D.Indexed;

public sealed partial class Triangulation
{
    private int[] _windingByTriangle = [];
    private int[] _nextWindingByTriangle = [];
    private readonly List<int> _faceLevelList = new(16);
    private readonly List<int> _faceNextLevelList = new(16);
    private readonly List<int> _faceTouchedIds = new(16);
    private readonly Queue<int> _floodQueue = new(16);
    private readonly BitSet _finalizedTriangles = new();
    private readonly BitSet _nextLevelTriangles = new();
    private readonly BitSet _componentTriangles = new();
    private readonly BitSet _boundaryEdgeSet = new();
    private List<int> _dominantComponentList = new(16);
    private List<int> _currentComponentList = new(16);

    /// <summary>
    /// Versucht, aus der aktuellen (bereits vollständig, schnittfrei constrained) Triangulation die
    /// bereinigte Randkontur zu lesen: Winding-Number-Klassifizierung (<see cref="ClassifyFaces"/>,
    /// Array-Portierung von <c>Partition.ClassifyFaces</c>), gefolgt vom Ringexport der
    /// ausgewählten Komponente (Array-Portierung von <c>Partition.GetComponentRings</c>,
    /// ohne dessen Kollinear-Bereinigung/Rebuild-Schleife). Liefert <c>false</c>, sobald irgendeine
    /// Bedingung nicht dem einfachen Normalfall entspricht — der Aufrufer fällt dann auf den
    /// bestehenden <c>Partition</c>-Pfad zurück, statt hier eine eigene Bereinigungslogik zu
    /// duplizieren:
    /// <list type="bullet">
    /// <item>keine oder mehr als eine zusammenhängende Komponente mit Winding-Number ≠ 0,</item>
    /// <item>bei <paramref name="requireUniformWinding"/> (Union-Fall, siehe
    /// <c>Partition.GetPolygonFaces</c> mit <c>doUnion=true</c>): gemischte
    /// Winding-Number-Vorzeichen,</item>
    /// <item>ein geometrisch kollinearer Punkt entlang eines Rings (statt ihn stillschweigend zu
    /// entfernen und neu aufzubauen),</item>
    /// <item>ein topologischer Abriss beim Ringlauf.</item>
    /// </list>
    /// </summary>
    public bool TryGetBoundaryContour(
        in Precision precision,
        Vector128<double> min,
        Vector128<double> scaleToDouble,
        bool requireUniformWinding,
        out BitSet usedVertices,
        out OrientedEdge[] boundaryEdges,
        out double area)
    {
        usedVertices = new BitSet();
        boundaryEdges = [];
        area = 0;

        var winding = ClassifyFaces();

        _componentTriangles.Clear();
        bool hasPositive = false, hasNegative = false;
        int triCount = TriangleCount;
        for (int t = 0; t < triCount; t++)
        {
            if (_deletedTriangles.Contains(t) || IsGhostTriangle(t)) continue;
            int w = winding[t];
            if (w == 0) continue;
            if (w > 0) hasPositive = true;
            else hasNegative = true;
            _componentTriangles.Add(t);
        }

        if (requireUniformWinding && hasPositive && hasNegative)
        {
#if DEBUG
            ContourDiagnostics.MixedSignFail++;
#endif
            return false;
        }

        if (_componentTriangles.IsEmpty)
        {
#if DEBUG
            ContourDiagnostics.EmptyFail++;
#endif
            return false;
        }
        if (!IsSingleComponent(_componentTriangles))
        {
#if DEBUG
            ContourDiagnostics.MultiComponentFail++;
#endif
            return false;
        }

        _boundaryEdgeSet.Clear();
        foreach (int t in _componentTriangles)
        {
            int baseE = t * 3;
            for (int c = 0; c < 3; c++)
            {
                int e = baseE + c;
                int nt = TriangleOf(Twin(e));
                if (!_componentTriangles.Contains(nt))
                {
                    _boundaryEdgeSet.Add(e);
                }
            }
        }

        int totalEdgesCount = _boundaryEdgeSet.Count;
        if (totalEdgesCount < 3) return false;

        var edgesOut = new OrientedEdge[totalEdgesCount];
        int edgeWriteIdx = 0;
        Span<int> ringBuf = totalEdgesCount <= 256 ? stackalloc int[totalEdgesCount] : new int[totalEdgesCount];
        double maxDistance = precision.PointThreshold;

        while (_boundaryEdgeSet.TryGetFirst(out int startEdge))
        {
            int firstVertex = Origin(startEdge);
            int currentEdge = startEdge;
            int ringCount = 0;

            while (true)
            {
                if (!_boundaryEdgeSet.Remove(currentEdge))
                {
                    currentEdge = startEdge;
                    break;
                }

                int currentVertexId = Origin(currentEdge);

                // Kollinearer Zwischenpunkt: der bisher letzte Ringpunkt war redundant (der Rand
                // verläuft dort gerade durch) -- ersetzen statt einen neuen Punkt anzuhängen, analog
                // Partition.GetComponentRings Stufe 2. ringCount bleibt dabei unverändert, deckt so
                // auch Ketten mehrerer aufeinanderfolgender kollinearer Punkte korrekt ab, weil der
                // nächste Vergleich wieder gegen die (jetzt aktualisierten) letzten zwei Einträge läuft.
                if (ringCount >= 2 && IsGeometricallyCollinear(
                        ringBuf[ringCount - 2], ringBuf[ringCount - 1], currentVertexId,
                        maxDistance, min, scaleToDouble))
                {
                    ringBuf[ringCount - 1] = currentVertexId;
                }
                else
                {
                    ringBuf[ringCount++] = currentVertexId;
                }

                if (Dest(currentEdge) == firstVertex)
                {
                    currentEdge = startEdge;
                    break;
                }

                int breakEdge = Twin(currentEdge);
                int nextEdge = LeftOf(breakEdge);
                while (nextEdge != breakEdge)
                {
                    if (_boundaryEdgeSet.Contains(nextEdge)) break;
                    nextEdge = LeftOf(nextEdge);
                }

                if (nextEdge == breakEdge)
                {
                    return false;
                }
                currentEdge = nextEdge;
            }

            if (ringCount < 3 || currentEdge != startEdge)
                return false;

            // Ringschluss-Naht bereinigen (Verschmelzungsnähte können exakt auf dem Start-/Endpunkt
            // liegen, siehe Stufe 3 in Partition.GetComponentRings): abwechselnd prüfen, ob der
            // letzte Ringpunkt kollinear zum Übergang auf den ersten ist (dann entfällt er) bzw. ob
            // der erste Ringpunkt kollinear zum Übergang auf den zweiten ist (dann rückt der Ring um
            // eins nach links), bis sich nichts mehr ändert.
            bool ringChanged;
            do
            {
                ringChanged = false;
                if (ringCount < 3) break;

                if (IsGeometricallyCollinear(ringBuf[ringCount - 2], ringBuf[ringCount - 1], ringBuf[0], maxDistance, min, scaleToDouble))
                {
                    ringCount--;
                    ringChanged = true;
                }

                if (ringCount >= 3 && IsGeometricallyCollinear(ringBuf[ringCount - 1], ringBuf[0], ringBuf[1], maxDistance, min, scaleToDouble))
                {
                    ringBuf[1..ringCount].CopyTo(ringBuf[..]);
                    ringCount--;
                    ringChanged = true;
                }
            } while (ringChanged);

            if (ringCount < 3)
                return false;

            int startVertexId = ringBuf[0];
            usedVertices.Add(startVertexId);
            int prevVertexId = startVertexId;
            for (int j = 1; j < ringCount; j++)
            {
                int currentVertexId = ringBuf[j];
                usedVertices.Add(currentVertexId);
                area += _points[prevVertexId].ToGlobalDouble(min, scaleToDouble)
                    .Area2(_points[currentVertexId].ToGlobalDouble(min, scaleToDouble));
                edgesOut[edgeWriteIdx++] = new OrientedEdge(prevVertexId, currentVertexId);
                prevVertexId = currentVertexId;
            }
            area += _points[prevVertexId].ToGlobalDouble(min, scaleToDouble)
                .Area2(_points[startVertexId].ToGlobalDouble(min, scaleToDouble));
            edgesOut[edgeWriteIdx++] = new OrientedEdge(prevVertexId, startVertexId);
        }

        if (edgeWriteIdx < totalEdgesCount)
        {
            Array.Resize(ref edgesOut, edgeWriteIdx);
        }
        area *= 0.5;
        boundaryEdges = edgesOut;
        return true;
    }

#if DEBUG
    /// <summary>Temporäre Batch-Diagnose: warum TryGetBoundaryContour scheitert (Aufschlüsselung des ContourFail-Blocks der Aufrufer).</summary>
    public static class ContourDiagnostics
    {
        public static int MixedSignFail;
        public static int EmptyFail;
        public static int MultiComponentFail;
        public static int DominantComponentRecovered;
        public static int DominantComponentRejected;
        public static int InteriorEmptyFail;

        public static void PrintSummary()
        {
            Console.WriteLine("=== Triangulation.TryGetBoundaryContour Diagnostics ===");
            Console.WriteLine($"  Gemischte Winding-Vorzeichen (nur Union-Fall geprüft): {MixedSignFail}");
            Console.WriteLine($"  Keine Interior-Dreiecke: {EmptyFail}");
            Console.WriteLine($"  Mehrere Komponenten: {MultiComponentFail}");
            Console.WriteLine("=== Triangulation.TryGetInteriorTriangles Diagnostics ===");
            Console.WriteLine($"  Mehrkomponenten per dominanter Komponente (>= 90 % Fläche) aufgelöst: {DominantComponentRecovered}");
            Console.WriteLine($"  Mehrkomponenten abgelehnt (keine dominante Komponente): {DominantComponentRejected}");
            Console.WriteLine($"  Keine Interior-Dreiecke (Winding überall 0): {InteriorEmptyFail}");
        }
    }
#endif

    /// <summary>
    /// Schwellwert für <see cref="TryGetInteriorTriangles"/> (übernommen vom DCEL-Original
    /// <c>Partition.AreaRatioTolerance</c>): bei mehreren zusammenhängenden Interior-Komponenten
    /// muss die größte mindestens diesen Anteil der Gesamtfläche halten, um die übrigen als
    /// vernachlässigbare Splitter (statt als echte, nicht automatisch reparierbare
    /// Fragmentierung) zu verwerfen.
    /// </summary>
    public const double AreaRatioTolerance = 0.9;

    /// <summary>
    /// Array-Äquivalent zu <c>Partition.GetPolygonFaces</c> im Nicht-Union-Fall (finale
    /// Export-Triangulierung, siehe <see cref="SurfaceCheck.GetTriangles"/>): klassifiziert
    /// die Dreiecke per Winding-Number (<see cref="ClassifyFaces"/>) und liefert die Vertex-Tripel
    /// (CCW, Triangulation-Vertexindizes) aller Dreiecke mit Winding-Number ≠ 0. Bilden diese
    /// mehr als eine zusammenhängende Komponente, wird wie im DCEL-Original die größte gewählt,
    /// sofern sie mindestens <see cref="AreaRatioTolerance"/> der Gesamtfläche hält
    /// (<see cref="TryReduceToDominantComponent"/>) — sonst, und wenn gar keine
    /// Interior-Dreiecke existieren, <c>false</c>.
    /// </summary>
    /// <param name="emptyInterior">
    /// <c>true</c>, wenn die Klassifizierung überhaupt keine Interior-Dreiecke fand (Winding
    /// überall 0): die constrained Kanten heben sich vollständig paarweise auf — die Kontur ist
    /// im Toleranzmodell flächenlos (typisch: eine schmaler als die Punkttoleranz geratene
    /// Loch-Füllfläche, deren Ränder beim Grid-Dedup zusammenfallen). Der Aufrufer kann solche
    /// Flächen gefahrlos leer exportieren statt die Heilung abzubrechen.
    /// </param>
    public bool TryGetInteriorTriangles(out int[] triangles, out bool emptyInterior)
    {
        triangles = [];
        emptyInterior = false;
        var winding = ClassifyFaces();

        _componentTriangles.Clear();
        int triCount = TriangleCount;
        for (int t = 0; t < triCount; t++)
        {
            if (_deletedTriangles.Contains(t) || IsGhostTriangle(t)) continue;
            if (winding[t] != 0) _componentTriangles.Add(t);
        }

        if (_componentTriangles.IsEmpty)
        {
#if DEBUG
            ContourDiagnostics.InteriorEmptyFail++;
#endif
            emptyInterior = true;
            return false;
        }

        if (!IsSingleComponent(_componentTriangles) && !TryReduceToDominantComponent(winding))
            return false;

        triangles = new int[_componentTriangles.Count * 3];
        int writeIdx = 0;
        foreach (int t in _componentTriangles)
        {
            int baseE = t * 3;
            triangles[writeIdx++] = _triVerts[baseE];
            triangles[writeIdx++] = _triVerts[baseE + 1];
            triangles[writeIdx++] = _triVerts[baseE + 2];
        }
        return true;
    }

    /// <summary>
    /// Mehrkomponenten-Auflösung für <see cref="TryGetInteriorTriangles"/>, Nachbildung der
    /// Nebenkomponenten-Toleranz aus <c>Partition.GetPolygonFaces</c> (Nicht-Union): zerlegt
    /// <see cref="_componentTriangles"/> per Flood in zusammenhängende Komponenten — wie im
    /// DCEL-Original (dort getrennte <c>GetComponents</c>-Läufe über negative und positive
    /// Winding-Numbers) wird dabei nicht über einen Vorzeichenwechsel der Winding-Number
    /// hinweg geflutet — und reduziert die Menge auf die flächengrößte Komponente, wenn diese
    /// mindestens <see cref="AreaRatioTolerance"/> der Gesamtfläche hält. Sonst <c>false</c>
    /// (echte Fragmentierung/Selbstüberschneidung, nicht automatisch reparierbar). Der
    /// Flächenvergleich läuft in Gittereinheiten (einheitliche Skalierung, für das
    /// Verhältnis irrelevant); die Kreuzprodukt-Faktoren werden vor der Multiplikation nach
    /// <c>double</c> konvertiert, weil das Produkt zweier Koordinaten-Differenzen den
    /// <c>long</c>-Bereich überschreiten kann.
    /// </summary>
    private bool TryReduceToDominantComponent(ReadOnlySpan<int> winding)
    {
        var remaining = _componentTriangles.Clone();
        double totalArea = 0;
        double maxArea = -1;

        _dominantComponentList.Clear();
        while (remaining.TryGetFirst(out int seed))
        {
            _currentComponentList.Clear();
            _floodQueue.Clear();
            int seedSign = Math.Sign(winding[seed]);
            remaining.Remove(seed);
            _floodQueue.Enqueue(seed);
            _currentComponentList.Add(seed);
            double area = TriangleArea2(seed);

            while (_floodQueue.TryDequeue(out int t))
            {
                int baseE = t * 3;
                for (int c = 0; c < 3; c++)
                {
                    int nt = TriangleOf(Twin(baseE + c));
                    if (!remaining.Contains(nt) || Math.Sign(winding[nt]) != seedSign) continue;
                    remaining.Remove(nt);
                    _floodQueue.Enqueue(nt);
                    _currentComponentList.Add(nt);
                    area += TriangleArea2(nt);
                }
            }

            totalArea += area;
            if (area > maxArea)
            {
                maxArea = area;
                (_dominantComponentList, _currentComponentList) = (_currentComponentList, _dominantComponentList);
            }
        }

        if (maxArea < totalArea * AreaRatioTolerance)
        {
#if DEBUG
            ContourDiagnostics.DominantComponentRejected++;
#endif
            return false;
        }

#if DEBUG
        ContourDiagnostics.DominantComponentRecovered++;
#endif
        _componentTriangles.Clear();
        foreach (int t in _dominantComponentList)
        {
            _componentTriangles.Add(t);
        }
        return true;
    }

    /// <summary>Doppelte (vorzeichenlose) Fläche des realen Dreiecks <paramref name="t"/> in Gittereinheiten.</summary>
    private double TriangleArea2(int t)
    {
        int baseE = t * 3;
        var a = _points[_triVerts[baseE]];
        var b = _points[_triVerts[baseE + 1]];
        var c = _points[_triVerts[baseE + 2]];
        Vector128<long> ab = b - a;
        Vector128<long> ac = c - a;
        return Math.Abs(((double)ab.GetElement(0) * ac.GetElement(1)) - ((double)ab.GetElement(1) * ac.GetElement(0)));
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private bool IsGeometricallyCollinear(int v1, int v2, int v3, double threshold, Vector128<double> min, Vector128<double> scaleToDouble)
    {
        var p1 = _points[v1].ToGlobalDouble(min, scaleToDouble);
        var p2 = _points[v2].ToGlobalDouble(min, scaleToDouble);
        var p3 = _points[v3].ToGlobalDouble(min, scaleToDouble);

        var v1v = p2 - p1;
        var v2v = p3 - p2;

        double len1Sq = Vector128.Dot(v1v, v1v);
        double len2Sq = Vector128.Dot(v2v, v2v);
        if (len1Sq < 1e-20 || len2Sq < 1e-20) return true;

        double area = (v1v.GetElement(0) * v2v.GetElement(1)) - (v1v.GetElement(1) * v2v.GetElement(0));
        double baseLenSq = Vector128.Dot(p3 - p1, p3 - p1);
        if (baseLenSq < 1e-20) return true;

        double distance = Math.Abs(area) / Math.Sqrt(baseLenSq);
        return distance <= threshold;
    }

    private bool IsSingleComponent(BitSet triangles)
    {
        if (!triangles.TryGetFirst(out int seed)) return false;

        var remaining = triangles.Clone();
        _floodQueue.Clear();
        remaining.Remove(seed);
        _floodQueue.Enqueue(seed);
        int visited = 1;

        while (_floodQueue.TryDequeue(out int t))
        {
            int baseE = t * 3;
            for (int c = 0; c < 3; c++)
            {
                int nt = TriangleOf(Twin(baseE + c));
                if (remaining.Remove(nt))
                {
                    visited++;
                    _floodQueue.Enqueue(nt);
                }
            }
        }

        return visited == triangles.Count;
    }

    /// <summary>
    /// Array-Portierung von <c>Partition.ClassifyFaces</c>: flutet levelweise von ALLEN
    /// Ghost-Dreiecken aus (Winding-Number 0 — sie übernehmen gemeinsam die Rolle der einzelnen
    /// <c>Partition.Exterior</c>-Face, da der unbeschränkte Rand hier über mehrere
    /// Ghost-Dreiecke statt eine einzelne Face modelliert ist), wobei jede überquerte fixierte Kante
    /// die Winding-Number je nach Richtung um ±1 ändert.
    /// </summary>
    private ReadOnlySpan<int> ClassifyFaces()
    {
        int triCount = TriangleCount;
        if (_windingByTriangle.Length < triCount)
        {
            Array.Resize(ref _windingByTriangle, triCount);
            Array.Resize(ref _nextWindingByTriangle, triCount);
        }
        Array.Fill(_windingByTriangle, int.MinValue, 0, triCount);
        Array.Fill(_nextWindingByTriangle, int.MinValue, 0, triCount);

        _finalizedTriangles.Clear();
        _nextLevelTriangles.Clear();
        _faceLevelList.Clear();
        _faceNextLevelList.Clear();
        _faceTouchedIds.Clear();

        for (int t = 0; t < triCount; t++)
        {
            if (_deletedTriangles.Contains(t)) continue;
            if (IsGhostTriangle(t))
            {
                _windingByTriangle[t] = 0;
                _faceLevelList.Add(t);
            }
        }

        while (_faceLevelList.Count > 0)
        {
            _nextLevelTriangles.Clear();
            _faceNextLevelList.Clear();

            foreach (int seed in _faceLevelList)
            {
                if (!_finalizedTriangles.Add(seed)) continue;

                _floodQueue.Clear();
                _floodQueue.Enqueue(seed);

                while (_floodQueue.TryDequeue(out int ta))
                {
                    int wa = _windingByTriangle[ta];
                    int baseE = ta * 3;
                    for (int c = 0; c < 3; c++)
                    {
                        int e = baseE + c;
                        int twinE = Twin(e);
                        int tb = TriangleOf(twinE);
                        if (_deletedTriangles.Contains(tb) || _finalizedTriangles.Contains(tb)) continue;

                        int delta = 0;
                        if (IsFixedEdge(e)) delta--;
                        if (IsFixedEdge(twinE)) delta++;

                        if (delta == 0)
                        {
                            _windingByTriangle[tb] = wa;
                            _finalizedTriangles.Add(tb);
                            _floodQueue.Enqueue(tb);
                            continue;
                        }

                        int targetW = wa + delta;
                        int currentW = _nextWindingByTriangle[tb];
                        if (currentW == int.MinValue)
                        {
                            _nextWindingByTriangle[tb] = targetW;
                            _faceTouchedIds.Add(tb);
                            if (_nextLevelTriangles.Add(tb))
                            {
                                _faceNextLevelList.Add(tb);
                            }
                        }
                        else if (Math.Abs(targetW) > Math.Abs(currentW))
                        {
                            _nextWindingByTriangle[tb] = targetW;
                        }
                    }
                }
            }

            _faceLevelList.Clear();
            foreach (int t in _faceNextLevelList)
            {
                if (!_finalizedTriangles.Contains(t))
                {
                    _windingByTriangle[t] = _nextWindingByTriangle[t];
                    _faceLevelList.Add(t);
                }
            }

            foreach (int id in _faceTouchedIds)
            {
                _nextWindingByTriangle[id] = int.MinValue;
            }
            _faceTouchedIds.Clear();
        }

        return _windingByTriangle.AsSpan(0, triCount);
    }
}
