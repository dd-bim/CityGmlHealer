using CityGmlGeometry;

namespace CityGMLBuildingPartHealer.Topology2D.Indexed;

/// <summary>
/// Schlanker, rein kombinatorischer Schnappschuss einer fertig constrainten <see cref="Triangulation"/>
/// (Design Break „Triangulations-Endspiel", Schritt T1): hält NUR die Dreiecks-/Twin-/Fixed-Edge-
/// Topologie plus die Abbildung lokaler Vertex-Index → globaler 3D-Punktindex
/// (<see cref="BuildingPartSolid.Points"/>) — bewusst KEINE Integer-Gitter-Koordinaten. Die
/// Koordinaten sind damit jederzeit aus den (ggf. inzwischen mutierten) globalen 3D-Punkten neu
/// quantisierbar (<see cref="Triangulation.TryRehost"/>), ohne die kombinatorische Struktur (welches
/// Dreieck grenzt an welches, welche Kante ist fixiert) neu aufbauen zu müssen — diese hängt nur von
/// der relativen Punktordnung ab, nicht von den konkreten Ganzzahlwerten.
/// </summary>
public sealed class TriangulationTopology(
    int[] triVerts,
    int[] triOpp,
    BitSet fixedEdges,
    BitSet deletedTriangles,
    int[] vertexToGlobal)
{
    /// <summary>3 Einträge pro Dreiecks-Slot (inkl. Ghost-Dreiecke), Vertexindizes lokal (Ghost-Vertex = -1).</summary>
    public int[] TriVerts { get; } = triVerts;

    /// <summary>3 Einträge pro Dreiecks-Slot: globale Kanten-ID der jeweiligen Twin-Kante.</summary>
    public int[] TriOpp { get; } = triOpp;

    /// <summary>Globale Kanten-IDs, die als Constraint fixiert sind.</summary>
    public BitSet FixedEdges { get; } = fixedEdges;

    /// <summary>Wiederverwendbare, gelöschte Dreiecks-Slots (Lücken in <see cref="TriVerts"/>/<see cref="TriOpp"/>).</summary>
    public BitSet DeletedTriangles { get; } = deletedTriangles;

    /// <summary>Lokaler Triangulation-Vertexindex → globaler 3D-Punktindex in <c>BuildingPartSolid.Points</c>.</summary>
    public int[] VertexToGlobal { get; } = vertexToGlobal;

    /// <summary>Anzahl echter (Nicht-Ghost-)Vertices.</summary>
    public int VertexCount => VertexToGlobal.Length;

    /// <summary>Anzahl Dreiecks-Slots (inklusive gelöschter, wiederverwendbarer Slots).</summary>
    public int TriangleCount => TriVerts.Length / 3;
}
