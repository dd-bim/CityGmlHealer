namespace CityGmlHealer.Mesh;

/// <summary>
/// Ein Transaktionsklammer für Heilungsschritte, die über TEMPORÄRE <see cref="SurfaceBlock"/>s
/// arbeiten: Block anlegen, hineintriangulieren, prüfen, und erst bei Erfolg gegen die
/// Original-Blöcke tauschen.
///
/// <b>Warum zentral:</b> <see cref="Healing.SurfaceMerge"/>, <see cref="Healing.CoplanarUnion"/>,
/// <see cref="Healing.CollinearCleanup"/> und beide Pfade von <see cref="Healing.HoleClosing"/>
/// hatten dafür je eine EIGENE, handgeschriebene Rollback-Methode -- fünf Kopien derselben
/// Operation (seit einer Wassermarke angehängte Blöcke samt Dreiecken entfernen, danach die
/// Generated-Vertex-Wassermarke zurücksetzen), verteilt auf 14 Aufrufstellen. Jede dieser Stellen
/// musste von Hand daran denken, vor ihrem <c>return false</c> aufzuräumen; ein übersehener
/// Ausstiegspfad hätte ein halb mutiertes Mesh hinterlassen (Nutzer-Invariante 9). Mit
/// <c>using</c> ist genau das strukturell ausgeschlossen: wer nicht committet, rollt zurück.
///
/// <b>Was zurückgerollt wird:</b> ausschließlich das, was diese Klammer selbst hinzugefügt haben
/// kann -- angehängte Blöcke und neu erzeugte (Steiner-)Vertices. Das ist bewusst KEIN vollständiger
/// <see cref="SolidMesh.TopologySnapshot"/>: der kopiert das gesamte Netz und wäre für Schritte, die
/// in Schleifen je Kandidatenpaar laufen, viel zu teuer. Der Snapshot bleibt dem einen Schritt
/// vorbehalten, der wirklich beliebige Topologie verändert (<see cref="Healing.EmbeddedAppendageMerge"/>).
///
/// <b>Reihenfolge:</b> wer nach dem Zurückrollen noch weitere Wiederherstellung braucht (z. B.
/// <see cref="Healing.CoplanarUnion"/>, das seine Original-Blöcke VOR dem Versuch leert und danach
/// neu einfügt), ruft <see cref="Rollback"/> explizit auf -- sonst liefe das <c>Dispose</c> ERST
/// NACH dieser Wiederherstellung und würde deren frisch erzeugte Vertices wieder abschneiden.
/// </summary>
internal ref struct MeshBlockTransaction
{
    private readonly SolidMesh _mesh;
    private readonly int _blockCount;
    private readonly int _generatedVertexCount;
    private bool _finished;

    internal MeshBlockTransaction(SolidMesh mesh)
    {
        _mesh = mesh;
        _blockCount = mesh.Blocks.Count;
        _generatedVertexCount = mesh.GeneratedVertexCount;
        _finished = false;
    }

    /// <summary>Übernimmt alles seit Beginn Angelegte dauerhaft. Muss auf JEDEM Erfolgspfad
    /// aufgerufen werden -- ohne ihn schneidet <see cref="Dispose"/> die inzwischen legitim erzeugten
    /// Steiner-Vertices wieder ab.</summary>
    public void Commit() => _finished = true;

    /// <summary>Rollt sofort zurück, statt es <see cref="Dispose"/> zu überlassen. Nur nötig, wenn
    /// danach im selben Gültigkeitsbereich noch weitere Wiederherstellung folgt (siehe Typ-Doku).</summary>
    public void Rollback()
    {
        if (_finished) return;
        RollbackCore();
        _finished = true;
    }

    public void Dispose()
    {
        if (_finished) return;
        RollbackCore();
        _finished = true;
    }

    private readonly void RollbackCore()
    {
        // Temporäre Blöcke werden immer ANGEHÄNGT (Index = Blocks.Count), deshalb ist "alles ab der
        // Wassermarke" exakt die Menge, die dieser Schritt selbst erzeugt hat.
        for (int index = _mesh.Blocks.Count - 1; index >= _blockCount; index--)
        {
            var block = _mesh.Blocks[index];
            foreach (var triangle in block.TriangleIndices.ToArray())
                _mesh.DeleteTriangle(triangle);
            _mesh.Blocks.RemoveAt(index);
        }
        _mesh.TruncateGeneratedVertices(_generatedVertexCount);
    }
}
