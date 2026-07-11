namespace CityGMLBuildingPartHealer.Topology2D.Core;

/// <summary>
/// Gemeinsame, inkrementell gepflegte Sicht auf die offene Randkantenmenge eines <c>BuildingPart</c>
/// (aus <c>BuildingPartSolid.FindHolesAndOrientSurfaces</c>, Design Break Schritt 7) — ersetzt das
/// frühere lose <c>Dictionary&lt;OrientedEdge,int&gt; edges</c> als gemeinsames Austauschformat
/// zwischen dem initialen Befüllen aus dem <see cref="Indexed.GlobalTriangleMesh"/> (Design Break M5), der
/// Pinch-Vertex-Trennung (D3, <c>BuildingPartSolid.TrySeparatePinchLoops</c>) und der
/// Ring-Extraktion (<see cref="RingFinder"/>). Intern weiterhin ein
/// <c>Dictionary&lt;OrientedEdge,int&gt;</c> als Speicher (identischer Inhalt zum früheren
/// <c>edges</c>), zusätzlich bei jedem <see cref="Add"/>/<see cref="Remove"/> inkrementell
/// mitgeführte Grad-Indizes — erspart <see cref="RingFinder"/> die vollständige Neukonstruktion
/// seiner Adjazenz. D3s eigener, bewusst pro Durchlauf eingefrorener Grad-Snapshot
/// (<c>TrySeparatePinchLoopsPass</c>) bleibt davon unberührt: er liest <see cref="Entries"/> nur als
/// Quelle für seinen eigenen, weiterhin lokalen Snapshot, nicht die hier live geführten Indizes.
/// </summary>
public sealed class BoundaryGraph
{
    private readonly Dictionary<OrientedEdge, int> _surfaceOf = [];
    private readonly Dictionary<int, List<OrientedEdge>> _outBySource = [];
    private readonly Dictionary<int, int> _inDegree = [];
    private readonly Dictionary<int, int> _degree = [];

    public int Count => _surfaceOf.Count;

    /// <summary>Alle aktuell offenen Randkanten mit ihrer besitzenden Surface (Wert).</summary>
    public IReadOnlyDictionary<OrientedEdge, int> Entries => _surfaceOf;

    /// <summary>Alle Vertices, die aktuell an mindestens einer offenen Randkante beteiligt sind.</summary>
    public IEnumerable<int> TouchedVertices => _degree.Keys;

    public int InDegree(int vertex) => _inDegree.GetValueOrDefault(vertex);
    public int OutDegree(int vertex) => _outBySource.TryGetValue(vertex, out var list) ? list.Count : 0;
    public int Degree(int vertex) => _degree.GetValueOrDefault(vertex);

    /// <summary>Liefert die ausgehenden Kanten von <paramref name="vertex"/> (roh, unsortiert) oder <c>null</c>, falls keine.</summary>
    public List<OrientedEdge>? OutgoingEdges(int vertex) => _outBySource.TryGetValue(vertex, out var list) ? list : null;

    /// <summary>Liefert die einzige ausgehende Kante von <paramref name="vertex"/>, falls <see cref="OutDegree"/> exakt 1 ist.</summary>
    public bool TryGetSingleOutgoing(int vertex, out OrientedEdge edge)
    {
        if (_outBySource.TryGetValue(vertex, out var list) && list.Count == 1)
        {
            edge = list[0];
            return true;
        }
        edge = default;
        return false;
    }

    public void Add(int source, int target, int surface)
    {
        var edge = new OrientedEdge(source, target);
        _surfaceOf[edge] = surface;

        if (!_outBySource.TryGetValue(source, out var list))
        {
            list = new List<OrientedEdge>(2);
            _outBySource[source] = list;
        }
        list.Add(edge);

        _inDegree.TryGetValue(target, out int inCount);
        _inDegree[target] = inCount + 1;

        _degree.TryGetValue(source, out int sourceDegree);
        _degree[source] = sourceDegree + 1;
        _degree.TryGetValue(target, out int targetDegree);
        _degree[target] = targetDegree + 1;
    }

    /// <summary>Entfernt <paramref name="edge"/>, falls vorhanden, und liefert die besitzende Surface. Pflegt alle Grad-Indizes, entfernt auf 0 gefallene Einträge.</summary>
    public bool Remove(OrientedEdge edge, out int surface)
    {
        if (!_surfaceOf.Remove(edge, out surface))
            return false;

        if (_outBySource.TryGetValue(edge.Source, out var list))
        {
            list.Remove(edge);
            if (list.Count == 0)
                _outBySource.Remove(edge.Source);
        }

        int inCount = _inDegree.GetValueOrDefault(edge.Target) - 1;
        if (inCount <= 0)
            _inDegree.Remove(edge.Target);
        else
            _inDegree[edge.Target] = inCount;

        int sourceDegree = _degree.GetValueOrDefault(edge.Source) - 1;
        if (sourceDegree <= 0)
            _degree.Remove(edge.Source);
        else
            _degree[edge.Source] = sourceDegree;

        int targetDegree = _degree.GetValueOrDefault(edge.Target) - 1;
        if (targetDegree <= 0)
            _degree.Remove(edge.Target);
        else
            _degree[edge.Target] = targetDegree;

        return true;
    }
}
