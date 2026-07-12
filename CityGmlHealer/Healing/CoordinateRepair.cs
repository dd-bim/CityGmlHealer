using CityGmlGeometry;
using CityGmlGeometry.Plane2;

using CityGmlHealer.Mesh;

namespace CityGmlHealer.Healing;

/// <summary>
/// Phase 7 (Ende): letzte Stelle, an der 3D-Punkte bewegt werden. Vertices, an denen ≥3 Flächen mit
/// unterschiedlichen Ebenen zusammentreffen, werden per <see cref="Plane.TryIntersectThree"/> neu
/// berechnet -- reine Operation auf <see cref="SolidMesh.Points"/>, da alle beteiligten Flächen
/// dieselbe Punktidentität teilen (kein Re-Mapping zwischen Strukturen nötig, anders als im
/// Vorgängerprojekt).
///
/// NOCH NICHT IMPLEMENTIERT.
/// </summary>
public static class CoordinateRepair
{
    public static void RecalculateMultiPlanePoints(in Precision precision, SolidMesh mesh)
    {
        // TODO: je Vertex die Menge der anliegenden, unterschiedlichen SurfaceBlock.Plane-Instanzen
        // sammeln (>=3 Faelle: TryIntersectThree, genau 2 mit einem dritten Referenzpunkt: TryIntersectTwo,
        // <=1: unveraendert lassen), Punkt in mesh.Points ersetzen.
    }
}
