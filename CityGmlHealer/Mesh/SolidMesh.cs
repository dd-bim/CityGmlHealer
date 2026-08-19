using CityGmlGeometry;

using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace CityGmlHealer.Mesh;

/// <summary>
/// Die EINE solid-weite Datenstruktur, die den kompletten Healer trägt -- Dreiecke aller Flächen
/// leben von Anfang an in denselben Arrays, adressiert über GLOBALE Punktindizes. Es gibt keine
/// separate, pro-Fläche lokal indizierte Zwischenstruktur, die später übersetzt werden müsste (das
/// war der Konstruktionsfehler des Vorgängerprojekts, siehe Memory
/// <c>plan_solid_wide_triangle_structure</c>): Einfügen (<c>SolidMesh.Insert</c>), Stitching
/// (<c>SolidMesh.Stitch</c>) und Mutation (<c>SolidMesh.Mutate</c>) schreiben alle direkt hierher.
///
/// Halbkanten-Adressierung: Halbkantenindex = Dreieck*3+Ecke, aber -- anders als beim alten
/// C#-Referenzcode, dafür identisch zum Nutzer-Originalentwurf -- „Ecke i" meint hier die Kante
/// GEGENÜBER Ecke i (verbindet die beiden ANDEREN Ecken), nicht die von Ecke i ausgehende Kante.
/// D. h. für Ecke i gilt <c>Origin = Ecke (i+1)%3</c>, <c>Dest = Ecke (i+2)%3</c> (siehe
/// <see cref="OriginVertex"/>/<see cref="DestVertex"/>). <see cref="TriOpp"/> ist weiterhin rein
/// array-positionsbasiert (kein zweites Lookup nötig).
///
/// Ghost-Dreiecke markieren jeden Bereich, der NICHT zur eigentlichen Fläche gehört -- sowohl der
/// unbeschränkte Außenbereich als auch Polygonlöcher (bewusst keine Unterscheidung), beide über
/// denselben <see cref="GhostVertex"/>-Sentinel wie in der bewährten Vorgänger-Triangulation. Das
/// funktioniert für mehrere getrennte Ringe (Außenring + je ein Lochring), OBWOHL alle denselben
/// Vertexwert teilen: <c>Twin</c>/<c>Next</c> sind reine Halbkanten-Index-Navigation, unabhängig vom
/// Vertexwert; fixierte (echte) Kanten liegen per Definition immer zwischen zwei ECHTEN Vertices, der
/// Ghost-Vertex taucht nur in den nie fixierten "Speichen" jedes Fächers auf. Es gibt daher keine
/// "Vertex -> sein EINER Fächer"-Abfrage, die zwischen den Ringen kollidieren könnte -- jeder Ring
/// bleibt trotzdem einzeln ablaufbar, weil <see cref="SurfaceBlock.BoundaryRingStarts"/> pro Ring
/// einen eigenen Start-Halbkantenindex speichert.
///
/// STRIKTE Invariante im gesamten Netz: der Ghost-Vertex sitzt IMMER an Ecke 2 (<see cref="GhostCorner"/>),
/// bei jedem Dreieck, unabhängig davon, ob es aus der initialen Fächer-Konstruktion
/// (<see cref="AllocateGhostTriangle"/>) oder aus einer späteren Kavitäts-Füllung
/// (<c>SolidMesh.InsertPoint</c>) stammt -- Letztere rotiert das entstehende Fächer-Dreieck bei Bedarf
/// zyklisch, damit die Invariante nie verletzt wird (eine geerbte Randkante kann selbst schon eine
/// "Speiche" eines Ghost-Dreiecks gewesen sein, Ursprung ODER Ziel = Ghost -- die Rotation verschiebt
/// diesen Wert konsequent auf Ecke 2). <see cref="IsGhostTriangle"/> prüft deshalb NUR diese eine Ecke.
///
/// Alle fünf Identitäts-Arten (Vertex, Halbkante, Dreieck, Fläche, Originalpunkt) sind seit der
/// ID-Typ-Einführung eigene <c>readonly record struct</c>s (<see cref="VertexId"/>,
/// <see cref="HalfEdgeId"/>, <see cref="TriangleId"/>, <see cref="BlockId"/>,
/// <see cref="PointIndex"/>, siehe deren Typ-Doku) statt eines rohen, für den Compiler
/// ununterscheidbaren <c>int</c> -- ein vertauschter Parameter (z. B. ein Dreiecksindex, wo ein
/// Vertex erwartet wird) ist dadurch ein Kompilierfehler statt eines Laufzeitfehlers, ohne
/// zusätzliche Laufzeitkosten (JIT erzeugt für einen Wrapper um genau ein <c>int</c> identischen
/// Code). Nur die private Speicherung (<see cref="_triOpp"/>, <see cref="_fixedEdges"/>,
/// <see cref="_deletedTriangles"/>) bleibt aus Performancegründen roher <c>int</c>, da <see cref="BitSet"/>
/// generisch für alle vier Index-Arten wiederverwendet wird und die ID→int-Konvertierung an jeder
/// Aufrufstelle implizit greift.
/// </summary>
public sealed partial class SolidMesh
{
    public const int GhostVertex = -1;
    public const int NoSurface = -1;

    /// <summary>Ecke, an der JEDES Ghost-Dreieck seinen <see cref="GhostVertex"/> trägt -- strikte Invariante, siehe Typ-Doku.</summary>
    public const int GhostCorner = 2;

    private readonly ReadOnlyMemory<Vector256<double>> _originalPoints;
    private VertexMap _vertexMap = null!;
    private Vector256<double>[] _searchPoints = [];
    private readonly List<Vector256<double>> _generatedPoints = [];
    private Vector256<double>[] _resolvedPoints = [];
    private readonly BitSet _resolvedVertices = new();

    public ReadOnlySpan<Vector256<double>> OriginalPoints => _originalPoints.Span;
    public int VertexCount => (_vertexMap?.VertexCount ?? 0) + _generatedPoints.Count;
    internal int GeneratedVertexCount => _generatedPoints.Count;

    /// <summary>Read-only-Zugriff auf die globale Dedup-Abbildung (für die Heilungsdokumentation:
    /// welche Vertices verschmelzen Punkte mit ECHTEM Abstand &gt; 0). Null vor <see cref="SetVertexMap"/>.</summary>
    internal VertexMap? VertexMap => _vertexMap;

    /// <summary>
    /// Absolute Bounding-Box-Mitte des BuildingParts. Sie wird bereits beim Import bestimmt und
    /// unverändert durch die gesamte Pipeline gereicht; jeder Originalpunkt ist bereits
    /// <c>absolut - Anchor</c>. Grund: reale CityGML-Koordinaten liegen im
    /// UTM-Bereich (~4e6/5.6e6), Ebenen-Fitting (<see cref="CityGmlGeometry.Planes.PlaneFit"/>) bildet
    /// dabei Summen von Quadraten -- ohne Anker loeschen sich bei der Kovarianzberechnung fast gleich
    /// grosse ~1e13-Zahlen gegeneinander aus (katastrophische Ausloeschung), was bei exakt planaren,
    /// unverrauschten Waenden zu einer Schein-Restabweichung von mehreren Zentimetern fuehrte und
    /// PlaneFit grundlos scheitern liess. Nur externe Ausgabeformate addieren den Anchor wieder.
    /// </summary>
    public Vector256<double> Anchor;

    /// <summary>
    /// Hält ausschließlich die unveränderte Koordinatenquelle. Virtuelle Vertex-IDs entstehen erst
    /// durch <see cref="SetVertexMap"/> und sind ausdrücklich keine Indizes in diesem Array.
    /// </summary>
    public SolidMesh(ReadOnlyMemory<Vector256<double>> sourcePoints, Vector256<double> anchor)
    {
        _originalPoints = sourcePoints;
        Anchor = anchor;
    }

    public void SetVertexMap(VertexMap vertexMap)
    {
        if (_vertexMap is not null) throw new InvalidOperationException("Vertex map is already initialized.");
        _vertexMap = vertexMap;
        _searchPoints = new Vector256<double>[vertexMap.VertexCount];
        for (int vertex = 0; vertex < vertexMap.VertexCount; vertex++)
        {
            var sum = Vector256<double>.Zero;
            var members = vertexMap.GetOriginalPoints(vertex);
            foreach (int point in members) sum += _originalPoints.Span[point];
            _searchPoints[vertex] = sum / members.Length;
        }
    }

    public VertexId AddGeneratedVertex(Vector256<double> point)
    {
        int vertex = _vertexMap.VertexCount + _generatedPoints.Count;
        _generatedPoints.Add(point);
        return new VertexId(vertex);
    }

    internal void TruncateGeneratedVertices(int count)
    {
        if ((uint)count > (uint)_generatedPoints.Count)
            throw new ArgumentOutOfRangeException(nameof(count));
        if (count == _generatedPoints.Count) return;
        int oldVertexCount = VertexCount;
        int firstRemovedVertex = _vertexMap.VertexCount + count;
        _generatedPoints.RemoveRange(count, _generatedPoints.Count - count);
        for (int vertex = firstRemovedVertex; vertex < oldVertexCount; vertex++)
            _resolvedVertices.Unset(vertex);
    }

    public Vector256<double> GetSearchPoint(VertexId vertex)
    {
        if (_resolvedVertices.Contains(vertex)) return _resolvedPoints[vertex];
        return GetInitialSearchPoint(vertex);
    }

    internal Vector256<double> GetInitialSearchPoint(VertexId vertex)
    {
        return vertex.Value < _vertexMap.VertexCount
            ? _searchPoints[vertex]
            : _generatedPoints[vertex.Value - _vertexMap.VertexCount];
    }

    /// <summary>
    /// Aktualisiert den Search-Punkt (vor CR). Resolved-Vertices bleiben unangetastet.
    /// Genutzt von <c>BlockPlaneRefit</c>, um Vertices vor dem Raster-Snap an Blockebenen anzugleichen.
    /// </summary>
    internal void SetSearchPoint(VertexId vertex, Vector256<double> point)
    {
        if (_resolvedVertices.Contains(vertex))
            return;
        if (vertex.Value < _vertexMap.VertexCount)
            _searchPoints[vertex] = point;
        else
        {
            int gen = vertex.Value - _vertexMap.VertexCount;
            if ((uint)gen < (uint)_generatedPoints.Count)
                _generatedPoints[gen] = point;
        }
    }

    public Vector256<double> GetSurfacePoint(SurfaceBlock block, VertexId vertex)
        => block.OriginalPointOfVertex.TryGetValue(vertex, out var original)
            ? _originalPoints.Span[original]
            : GetSearchPoint(vertex);

    public Vector256<double> GetFinalPoint(SurfaceBlock block, VertexId vertex)
        => _resolvedVertices.Contains(vertex) ? _resolvedPoints[vertex] : GetSurfacePoint(block, vertex);

    public void SetResolvedPoint(VertexId vertex, Vector256<double> point)
    {
        if (_resolvedPoints.Length < VertexCount)
            Array.Resize(ref _resolvedPoints, VertexCount);
        _resolvedPoints[vertex] = point;
        _resolvedVertices.Set(vertex);
    }

    public PointIndex GetOriginalPointIndex(SurfaceBlock block, VertexId vertex)
        => block.OriginalPointOfVertex.TryGetValue(vertex, out var original) ? new PointIndex(original) : PointIndex.None;

    private readonly List<int> _triVerts = [];   // 3 Eintraege je Dreieck, globale Punktindizes (VertexId) ODER GhostVertex
    private readonly List<int> _triOpp = [];      // 3 Eintraege je Dreieck, Halbkantenindex (HalfEdgeId) des Twins
    private readonly List<int> _triSurface = [];   // 1 Eintrag je Dreieck: Eigentuemer-Flaechenindex (BlockId, NoSurface = noch keiner)

    private readonly BitSet _fixedEdges = new();       // Halbkantenindex: echte Polygonkante (Aussen-, Loch- oder bereits gestitchte Naht)
    private readonly BitSet _deletedTriangles = new();  // Dreiecksindex: wiederverwendbarer Slot

    public readonly List<SurfaceBlock> Blocks = [];

    public int TriangleCount => _triVerts.Count / 3;

    /// <summary>Rohe, ungetypte Sicht auf die Vertex-Slots -- nur für performancekritische
    /// Aufrufer, die einen Vertexwert direkt (ohne <see cref="OriginVertex"/>/<see cref="DestVertex"/>)
    /// an Ecke <c>Dreieck*3+Ecke</c> lesen müssen (z. B. den dritten, nicht über die Kante
    /// adressierten Eckpunkt). Werte sind <see cref="VertexId"/> bzw. <see cref="GhostVertex"/>.</summary>
    public IReadOnlyList<int> TriVerts => _triVerts;
    public IReadOnlyList<int> TriOpp => _triOpp;

    /// <summary>Eigentümer-<see cref="BlockId"/> je Dreiecks-Slot (<see cref="NoSurface"/> = keiner).</summary>
    public IReadOnlyList<int> TriSurface => _triSurface;
    public BitSet FixedEdges => _fixedEdges;
    public BitSet DeletedTriangles => _deletedTriangles;

    // -----------------------------------------------------------------
    // Halbkanten-Grundnavigation (Dreieck*3+Ecke-Schema, wie die bewaehrte Vorgaenger-Triangulation)
    // -----------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TriangleId TriangleOf(HalfEdgeId halfEdge) => halfEdge.Triangle;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CornerOf(HalfEdgeId halfEdge) => halfEdge.Corner;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static HalfEdgeId NextInTriangle(HalfEdgeId halfEdge)
        => new(halfEdge.Corner == 2 ? halfEdge.Value - 2 : halfEdge.Value + 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static HalfEdgeId PrevInTriangle(HalfEdgeId halfEdge)
        => new(halfEdge.Corner == 0 ? halfEdge.Value + 2 : halfEdge.Value - 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public HalfEdgeId Twin(HalfEdgeId halfEdge) => new(_triOpp[halfEdge]);

    /// <summary>Ursprung der Kante GEGENÜBER dieser Ecke -- Ecke (i+1)%3, siehe Typ-Doku.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public VertexId OriginVertex(HalfEdgeId halfEdge) => new(_triVerts[NextInTriangle(halfEdge)]);

    /// <summary>Ziel der Kante GEGENÜBER dieser Ecke -- Ecke (i+2)%3, siehe Typ-Doku.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public VertexId DestVertex(HalfEdgeId halfEdge) => new(_triVerts[PrevInTriangle(halfEdge)]);

    /// <summary>Ein Dreieck ist Ghost, wenn seine Ghost-Ecke (<see cref="GhostCorner"/>) <see cref="GhostVertex"/> ist -- strikte Invariante, siehe Typ-Doku.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsGhostTriangle(TriangleId triangle) => _triVerts[triangle.Edge(GhostCorner)] == GhostVertex;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsFixed(HalfEdgeId halfEdge) => _fixedEdges.Contains(halfEdge);

    /// <summary>
    /// Läuft von einer realen Randkante über die beiden Ghost-Speichen zur nächsten realen
    /// Randkante DESSELBEN Ghost-Fächers. Anders als ein Origin→Kante-Index bleibt dieser Walk auch
    /// eindeutig, wenn mehrere Polygonringe denselben virtuellen Vertex berühren.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public HalfEdgeId NextBoundaryHalfEdge(HalfEdgeId boundaryHalfEdge)
    {
        var ghostBoundary = Twin(boundaryHalfEdge);
        var outgoingSpoke = PrevInTriangle(ghostBoundary);
        var incomingSpoke = Twin(outgoingSpoke);
        var nextGhostBoundary = PrevInTriangle(incomingSpoke);
        return Twin(nextGhostBoundary);
    }

    // -----------------------------------------------------------------
    // Rohes Dreiecks-Slot-Management -- wird von SolidMesh.Insert genutzt, hier nur die
    // Buchhaltung (Anlegen/Wiederverwenden von Slots), keine geometrische Logik.
    // -----------------------------------------------------------------

    /// <summary>
    /// Legt ein neues Dreieck an (oder recycelt einen gelöschten Slot, MESH-WEIT, nicht auf die
    /// aktuelle Sitzung beschränkt -- siehe <see cref="SurfaceBlock.Start"/>-Doku) und liefert dessen
    /// Basis-Halbkantenindex. Ghost-Status ergibt sich allein daraus, ob va/vb/vc negativ sind (siehe
    /// Typ-Doku). Pflegt <see cref="SurfaceBlock.TriangleIndices"/> der Eigentümerfläche mit, damit
    /// diese unabhängig vom (potenziell nicht mehr exklusiven) [Start,Count)-Bereich verlässlich bleibt.
    /// </summary>
    internal HalfEdgeId AllocateTriangle(
        VertexId va, VertexId vb, VertexId vc,
        HalfEdgeId oppA, HalfEdgeId oppB, HalfEdgeId oppC, BlockId surface)
    {
        int slot;
        if (_deletedTriangles.TryGetAndRemoveFirst(out int reused))
        {
            slot = reused;
            int baseIdx = slot * 3;
            SetFixed(new HalfEdgeId(baseIdx), false);
            SetFixed(new HalfEdgeId(baseIdx + 1), false);
            SetFixed(new HalfEdgeId(baseIdx + 2), false);
            _triVerts[baseIdx] = va.Value; _triVerts[baseIdx + 1] = vb.Value; _triVerts[baseIdx + 2] = vc.Value;
            _triOpp[baseIdx] = oppA.Value; _triOpp[baseIdx + 1] = oppB.Value; _triOpp[baseIdx + 2] = oppC.Value;
            _triSurface[slot] = surface.Value;
        }
        else
        {
            slot = TriangleCount;
            _triVerts.Add(va.Value); _triVerts.Add(vb.Value); _triVerts.Add(vc.Value);
            _triOpp.Add(oppA.Value); _triOpp.Add(oppB.Value); _triOpp.Add(oppC.Value);
            _triSurface.Add(surface.Value);
        }

        if (!surface.IsNone && surface.Value < Blocks.Count)
            Blocks[surface].TriangleIndices.Add(new TriangleId(slot));

        return new TriangleId(slot).Edge(0);
    }

    /// <summary>Legt ein Ghost-Dreieck an -- reiner Komfort-Wrapper, der den Ghost-Vertex an Ecke 2 erzwingt (siehe Typ-Doku).</summary>
    internal HalfEdgeId AllocateGhostTriangle(
        VertexId cornerA, VertexId cornerB, HalfEdgeId oppA, HalfEdgeId oppB, HalfEdgeId oppC, BlockId surface)
        => AllocateTriangle(cornerA, cornerB, VertexId.Ghost, oppA, oppB, oppC, surface);

    /// <summary>Löscht einen Dreiecks-Slot und entfernt ihn aus der <see cref="SurfaceBlock.TriangleIndices"/>-Liste seiner (bisherigen) Eigentümerfläche.</summary>
    internal void DeleteTriangle(TriangleId triangle)
    {
        var owner = new BlockId(_triSurface[triangle]);
        if (!owner.IsNone && owner.Value < Blocks.Count)
            Blocks[owner].TriangleIndices.Remove(triangle);

        _deletedTriangles.Set(triangle);
        _triSurface[triangle] = NoSurface;
    }

    /// <summary>
    /// Hängt ein bestehendes Dreieck von seinem bisherigen Eigentümer-Block auf einen anderen um --
    /// keine Topologie-Änderung, nur Buchhaltung (<c>_triSurface</c> + beide
    /// <see cref="SurfaceBlock.TriangleIndices"/>-Listen). Für <see cref="Healing.SurfaceMerge"/>:
    /// verschmilzt zwei koplanare Nachbarblöcke, indem alle Dreiecke des einen dem anderen
    /// zugeschlagen werden.
    /// </summary>
    internal void ReassignTriangleSurface(TriangleId triangle, BlockId newSurface)
    {
        var owner = new BlockId(_triSurface[triangle]);
        if (owner == newSurface)
            return;
        if (!owner.IsNone && owner.Value < Blocks.Count)
            Blocks[owner].TriangleIndices.Remove(triangle);
        _triSurface[triangle] = newSurface.Value;
        if (!newSurface.IsNone)
            Blocks[newSurface].TriangleIndices.Add(triangle);
    }

    /// <summary>
    /// Öffnet eine Transaktionsklammer für einen Heilungsschritt, der über temporäre
    /// <see cref="SurfaceBlock"/>s arbeitet -- siehe <see cref="MeshBlockTransaction"/> für die
    /// Semantik und die Abgrenzung zum vollständigen <see cref="TopologySnapshot"/>.
    /// </summary>
    internal MeshBlockTransaction BeginBlockTransaction() => new(this);

    internal void SetOpp(HalfEdgeId halfEdge, HalfEdgeId opp) => _triOpp[halfEdge] = opp;

    internal void SetFixed(HalfEdgeId halfEdge, bool value)
    {
        if (value) _fixedEdges.Set(halfEdge); else _fixedEdges.Unset(halfEdge);
    }

    /// <summary>
    /// Ersetzt die verworfenen Bereiche einer fertig constrained triangulierten Surface durch je
    /// einen Ghost-Fächer. Die übergebenen Halbkanten liegen auf der realen Seite. Wegen des
    /// Gegenüber-Ecke-Schemas wird ihr Ghost-Twin als <c>(Dest, Origin, Ghost)</c> angelegt.
    /// </summary>
    internal void ReplaceDiscardedTrianglesWithGhostFans(
        SurfaceBlock block, BitSet keptTriangles, List<HalfEdgeId[]> realBoundaryRings)
    {
        // Ab hier haben Fixed-Flags nur noch die dauerhafte Bedeutung "echter Surface-Rand".
        // Die temporären CDT-Constraints im Inneren der Fläche dürfen nicht weiterleben.
        foreach (int triangle in block.TriangleIndices)
        {
            var t = new TriangleId(triangle);
            SetFixed(t.Edge(0), false);
            SetFixed(t.Edge(1), false);
            SetFixed(t.Edge(2), false);
        }

        foreach (int triangle in block.TriangleIndices.ToArray())
        {
            if (!keptTriangles.Contains(triangle))
                DeleteTriangle(new TriangleId(triangle));
        }

        foreach (var ring in realBoundaryRings)
        {
            var ghostBases = new HalfEdgeId[ring.Length];
            for (int i = 0; i < ring.Length; i++)
            {
                var real = ring[i];
                var ghost = AllocateGhostTriangle(
                    DestVertex(real), OriginVertex(real), HalfEdgeId.None, HalfEdgeId.None, real, block.Index);
                ghostBases[i] = ghost;
                SetOpp(real, ghost.Triangle.Edge(GhostCorner));

                // Nur die reale Seite ist semantischer Surface-Rand. Beide Richtungen als fixed
                // würden dem bisherigen Ring-Walk an jedem Vertex einen zweiten Kandidaten geben.
                SetFixed(real, true);
                SetFixed(ghost.Triangle.Edge(GhostCorner), false);
            }

            for (int i = 0; i < ghostBases.Length; i++)
            {
                var current = ghostBases[i];
                var next = ghostBases[(i + 1) % ghostBases.Length];
                SetOpp(current.Triangle.Edge(1), next);
                SetOpp(next, current.Triangle.Edge(1));
            }
        }
    }

    /// <summary>
    /// Kehrt die Windung ALLER Dreiecke von <paramref name="block"/> um (Nutzer-Vorgabe: ein Dreieck
    /// ist IMMER CCW -- ein Ebenen-Flip allein, ohne die Dreiecke mitzudrehen, würde diese Invariante
    /// verletzen, da <c>AxisY</c> beim Ebenen-Flip das Vorzeichen wechselt/spiegelt). Vertauscht dazu
    /// durchgehend Ecke 0↔1 (nie 1↔2) -- jede Transposition kehrt die Windung um, aber nur diese
    /// Wahl lässt <see cref="GhostCorner"/> (Ecke 2) unangetastet, die strikte Ghost-Invariante bleibt
    /// also erhalten. Twin-Referenzen werden mit derselben Permutation umgerechnet (Ziel bleibt
    /// dieselbe physische Kante, jetzt nur an der jeweils anderen Ecke desselben Dreiecks). Nur
    /// innerhalb des Blocks -- vor jeder Cross-Block-Verknüpfung unkritisch (Nutzer-Anmerkung).
    /// </summary>
    internal void FlipBlockWinding(SurfaceBlock block)
    {
        // TriangleIndices statt [Start,Count)-Bereich -- siehe SurfaceBlock.Start-Doku, warum ein
        // reiner Zahlenbereich nach mesh-weitem Slot-Recycling nicht mehr verlässlich ist.
        foreach (int t in block.TriangleIndices)
        {
            int baseE = t * 3;
            int v0 = _triVerts[baseE], v1 = _triVerts[baseE + 1], v2 = _triVerts[baseE + 2];
            int o0 = _triOpp[baseE], o1 = _triOpp[baseE + 1], o2 = _triOpp[baseE + 2];
            bool f0 = IsFixed(new HalfEdgeId(baseE)), f1 = IsFixed(new HalfEdgeId(baseE + 1)), f2 = IsFixed(new HalfEdgeId(baseE + 2));

            _triVerts[baseE] = v1; _triVerts[baseE + 1] = v0; _triVerts[baseE + 2] = v2;

            _triOpp[baseE] = RemapAfterFlip(new HalfEdgeId(o1));
            _triOpp[baseE + 1] = RemapAfterFlip(new HalfEdgeId(o0));
            _triOpp[baseE + 2] = RemapAfterFlip(new HalfEdgeId(o2));

            SetFixed(new HalfEdgeId(baseE), f1);
            SetFixed(new HalfEdgeId(baseE + 1), f0);
            SetFixed(new HalfEdgeId(baseE + 2), f2);
        }

        // Ein Ringstart adressiert ebenfalls eine konkrete Gegenüber-Ecke. Nach Ecke 0↔1 muss
        // deshalb nicht nur TriOpp, sondern jede dauerhaft gespeicherte Start-Halbkante dieselbe
        // Permutation erhalten; andernfalls würde der nächste Ring-Walk auf einer anderen Kante
        // beginnen.
        RemapRingStarts(block.BoundaryRingStarts);
        RemapRingStarts(block.ExteriorBoundaryRingStarts);
        RemapRingStarts(block.InteriorBoundaryRingStarts);
    }

    private static void RemapRingStarts(List<HalfEdgeId> starts)
    {
        for (int i = 0; i < starts.Count; i++)
            starts[i] = RemapAfterFlip(starts[i]);
    }

    /// <summary>
    /// Rechnet einen Halbkantenindex durch dieselbe Ecke0↔1-Permutation um, die
    /// <see cref="FlipBlockWinding"/> auf die Dreiecke seines Blocks anwendet. Jeder VOR einem Flip
    /// gemerkte Halbkantenindex eines seither geflippten Blocks (z. B. <c>Stitching</c>s
    /// <c>openHalfEdges</c>, die bereits in Schritt 3 -- vor der Flip-Anwendung in Schritt 5 --
    /// gesammelt werden) muss dieselbe Permutation erhalten, sonst zeigt er auf die falsche Ecke
    /// desselben Dreiecks (Nutzer-Fund: genau das verursachte scheinbar unzusammenhängende offene
    /// Randkanten bei tatsächlich geschlossenen Löchern).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static HalfEdgeId RemapAfterFlip(HalfEdgeId halfEdge)
    {
        int corner = halfEdge.Corner;
        int remappedCorner = corner == 2 ? 2 : 1 - corner;
        return halfEdge.Triangle.Edge(remappedCorner);
    }
}
