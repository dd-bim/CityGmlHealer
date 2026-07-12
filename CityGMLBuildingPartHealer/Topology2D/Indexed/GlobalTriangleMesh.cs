using CityGmlGeometry;

namespace CityGMLBuildingPartHealer.Topology2D.Indexed;

/// <summary>
/// Design Break „Solid-weite Dreiecksstruktur" Stufe 3: EINE gemeinsame, GLOBAL vertex-indizierte
/// Dreiecks-Adjazenz (<see cref="TriVerts"/>/<see cref="TriOpp"/>) für alle Flächen eines
/// <see cref="BuildingPartSolid"/>, als Ersatz-Kandidat für N separate, LOKAL indizierte
/// <see cref="TriangulationTopology"/>-Schnappschüsse (Design Break „Triangulations-Endspiel",
/// Schritt T1). Jede Fläche belegt einen zusammenhängenden Dreiecks-Slot-Bereich
/// (<see cref="AppendTopology"/> liefert den Start-Index); <see cref="TriOpp"/> referenziert
/// weiterhin nur Positionen INNERHALB dieses gemeinsamen Arrays (identisches Adressierungsschema wie
/// heute: Dreieck×3+Ecke), sodass eine spätere flächenübergreifende Verknüpfung (Stufe 4: Geister-
/// Dreiecke an Flächengrenzen durch echte Nachbar-Twin-Verweise ersetzen) ohne weitere Übersetzung
/// auskommt. <see cref="TriVerts"/> enthält bewusst KEINE Koordinaten (wie <see cref="TriangulationTopology"/>) —
/// nur globale <see cref="BuildingPartSolid.Points"/>-Indizes bzw. den Geister-Sentinel.
/// </summary>
public sealed partial class GlobalTriangleMesh
{
    /// <summary>Sentinel für den Geister-Vertex im globalen Array (identisch zu <see cref="Triangulation"/>s privatem Pendant).</summary>
    public const int GhostVertex = -1;

    private readonly List<int> _triVerts = [];
    private readonly List<int> _triOpp = [];
    private readonly BitSet _fixedEdges = new();
    private readonly BitSet _deletedTriangles = new();

    /// <summary>3 Einträge pro Dreiecks-Slot (inkl. Geister-Dreiecke), Vertexindizes GLOBAL (Geister-Vertex = -1).</summary>
    public IReadOnlyList<int> TriVerts => _triVerts;

    /// <summary>3 Einträge pro Dreiecks-Slot: Halbkanten-Index (Dreieck×3+Ecke) der jeweiligen Twin-Kante, INNERHALB dieses gemeinsamen Arrays.</summary>
    public IReadOnlyList<int> TriOpp => _triOpp;

    /// <summary>Als Constraint fixierte Halbkanten-Indizes (Dreieck×3+Ecke), INNERHALB dieses gemeinsamen Arrays.</summary>
    public BitSet FixedEdges => _fixedEdges;

    /// <summary>Gelöschte (wiederverwendbare) Dreiecks-Slots, INNERHALB dieses gemeinsamen Arrays.</summary>
    public BitSet DeletedTriangles => _deletedTriangles;

    /// <summary>Anzahl Dreiecks-Slots insgesamt (über alle bisher angehängten Flächen hinweg, inklusive gelöschter Slots).</summary>
    public int TriangleCount => _triVerts.Count / 3;

    /// <summary>
    /// Hängt die Dreiecke eines <see cref="TriangulationTopology"/>-Schnappschusses (lokal indiziert,
    /// mit eigener Vertex→Global-Abbildung) an das Ende des gemeinsamen Arrays an: lokale Vertex-
    /// Indizes werden über <see cref="TriangulationTopology.VertexToGlobal"/> in globale
    /// <see cref="BuildingPartSolid.Points"/>-Indizes übersetzt, alle Halbkanten-Referenzen
    /// (<see cref="TriangulationTopology.TriOpp"/>/<see cref="TriangulationTopology.FixedEdges"/>) und
    /// Dreiecks-Referenzen (<see cref="TriangulationTopology.DeletedTriangles"/>) um den aktuellen
    /// Offset in diesem gemeinsamen Array verschoben. Liefert den Start-Dreiecksindex dieses Blocks
    /// (für spätere Slice-Zugriffe, z. B. <c>[start, start + topo.TriangleCount)</c>).
    /// </summary>
    public int AppendTopology(TriangulationTopology topo)
    {
        int triangleOffset = TriangleCount;
        int edgeOffset = triangleOffset * 3;

        foreach (int localVertex in topo.TriVerts)
        {
            _triVerts.Add(localVertex < 0 ? GhostVertex : topo.VertexToGlobal[localVertex]);
        }
        foreach (int localOpp in topo.TriOpp)
        {
            _triOpp.Add(localOpp + edgeOffset);
        }
        foreach (int localFixedEdge in topo.FixedEdges)
        {
            _fixedEdges.Add(localFixedEdge + edgeOffset);
        }
        foreach (int localDeletedTriangle in topo.DeletedTriangles)
        {
            _deletedTriangles.Add(localDeletedTriangle + triangleOffset);
        }

        return triangleOffset;
    }
}
