using CityGmlElements.Elements;

using CityGmlGeometry;
using CityGmlGeometry.Planes;

using CityGmlHealer.Mesh;

using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace CityGmlHealer.Healing;

/// <summary>
/// Phase 4: koplanare, bereits gestitchte Nachbarflächen verschmelzen -- reine Netzoperation
/// (gemeinsame fixierte Kante entfixieren, Dreiecke dem überlebenden Block zuschlagen), OHNE
/// Punktbewegung (Nutzer-Vorgabe: 3D-Punkte bleiben zwischen Phase 1 und Phase 7 unverändert). Die
/// gefittete <see cref="Plane"/> der verschmolzenen Fläche wird neu bestimmt, die 3D-Punkte selbst
/// nicht.
///
/// Nutzer-Vorgabe: Merge passiert NUR innerhalb EINES Solids (<see cref="SurfaceBlock.ComponentId"/>)
/// -- zwei Blöcke unterschiedlicher Komponenten dürfen nie verschmelzen, selbst wenn sie zufällig
/// koplanar sind (das wäre exakt der "kissing volumes"-Fall aus <see cref="Stitching"/>, den zwei
/// getrennte Solids bewusst nicht überbrücken sollen).
///
/// Merge-Berechtigung für ein Kandidatenpaar (gemeinsame, fixierte Kante mit GENAU 2 Eigentümern):
/// gleicher <see cref="SurfaceType"/> ODER mindestens einer davon <see cref="SurfaceType.None"/>
/// (Lochfläche aus <see cref="HoleClosing"/> -- darf mit JEDEM Nachbarn verschmelzen, fällt dabei
/// selbst weg, der Nachbar behält seinen Typ), UND (fast) exakt gleiche Ebenennormale (nicht nur
/// paralleler Betrag -- die beiden Flächen müssen in dieselbe Richtung zeigen, sonst wären es zwei
/// entgegengesetzt orientierte Flächen, kein legitimer Merge-Kandidat).
/// </summary>
public static class SurfaceMerge
{
    private const double CoplanarDotThreshold = 1.0 - 1e-6;

    public static void MergeCoplanarNeighbors(in Precision precision, SolidMesh mesh)
    {
        var candidatePairs = CollectCandidatePairs(mesh);

        // Redirect-Map: urspruenglicher Blockindex -> aktueller Primaerblock nach evtl. Ketten-Merges
        // (A verschmilzt mit B, spaeter taucht B in einem weiteren Paar auf -- muss auf A umgeleitet
        // werden). Die in candidatePairs gespeicherten Halbkantenindizes bleiben ueber Merges hinweg
        // gueltig (kein Re-Triangulieren, nur Eigentuemer-Umhaengen + Entfixieren).
        var redirect = new int[mesh.Blocks.Count];
        for (int i = 0; i < redirect.Length; i++) redirect[i] = i;
        int Resolve(int b) { while (redirect[b] != b) b = redirect[b]; return b; }

        foreach (var (b1raw, b2raw, sharedHalfEdges) in candidatePairs)
        {
            int b1 = Resolve(b1raw), b2 = Resolve(b2raw);
            if (b1 == b2)
                continue;

            var block1 = mesh.Blocks[b1];
            var block2 = mesh.Blocks[b2];
            if (block1.TriangleIndices.Count == 0 || block2.TriangleIndices.Count == 0)
                continue;
            if (block1.ComponentId != block2.ComponentId)
                continue;
            if (!TypesCompatible(block1.SurfaceType, block2.SurfaceType, out var commonType))
                continue;
            if (block1.Plane.NormalDot(block2.Plane) <= CoplanarDotThreshold)
                continue;

            bool block1IsNone = block1.SurfaceType == SurfaceType.None;
            bool block2IsNone = block2.SurfaceType == SurfaceType.None;
            SurfaceBlock primary, secondary;
            if (block1IsNone && !block2IsNone) (primary, secondary) = (block2, block1);
            else if (block2IsNone && !block1IsNone) (primary, secondary) = (block1, block2);
            else (primary, secondary) = b1 <= b2 ? (block1, block2) : (block2, block1);
            var kind = commonType switch
            {
                SurfaceType.Ground => PlaneKind.Horizontal,
                SurfaceType.Wall => PlaneKind.Vertical,
                _ => PlaneKind.General,
            };
            if (!PlaneFit.TryMergePlanes(mesh.OriginalPoints, in precision, primary.Plane, secondary.Plane, kind, out var refitted))
                continue;

            if (!MergeInto(in precision, mesh, primary, secondary, sharedHalfEdges, refitted))
                continue; // Ebene liess sich nach dem Merge nicht mehr sauber fitten -- Merge verworfen, beide Bloecke bleiben unveraendert getrennt

            redirect[secondary.Index] = primary.Index;
#if DEBUG
            HealerDiagnostics.SurfaceMerges++;
#endif
        }
    }

    /// <summary>
    /// Sammelt für jede solid-weit fixierte Kante mit GENAU 2 Eigentümern deren Block-Paar. Mehrere
    /// gemeinsame Kanten desselben Paars (z. B. eine mit Zwischenpunkten digitalisierte Naht) werden
    /// zu einer Liste zusammengefasst -- alle müssen beim Merge entfixiert werden.
    /// </summary>
    private static List<(int b1, int b2, List<int> sharedHalfEdges)> CollectCandidatePairs(SolidMesh mesh)
    {
        var edgeOwners = new Dictionary<(int, int), List<(int block, int he)>>();
        for (int t = 0; t < mesh.TriangleCount; t++)
        {
            if (mesh.IsGhostTriangle(t))
                continue;
            int surf = mesh.TriSurface[t];
            if (surf == SolidMesh.NoSurface)
                continue;

            for (int c = 0; c < 3; c++)
            {
                int he = (t * 3) + c;
                if (!mesh.IsFixed(he))
                    continue;
                int a = mesh.OriginVertex(he), b = mesh.DestVertex(he);
                var key = a < b ? (a, b) : (b, a);
                if (!edgeOwners.TryGetValue(key, out var list))
                    edgeOwners[key] = list = [];
                list.Add((surf, he));
            }
        }

        var pairs = new Dictionary<(int, int), List<int>>();
        foreach (var owners in edgeOwners.Values)
        {
            if (owners.Count != 2)
                continue;
            var (b1, he1) = owners[0];
            var (b2, _) = owners[1];
            if (b1 == b2)
                continue;
            var key = b1 < b2 ? (b1, b2) : (b2, b1);
            if (!pairs.TryGetValue(key, out var list))
                pairs[key] = list = [];
            list.Add(he1);
        }

        var result = new List<(int, int, List<int>)>(pairs.Count);
        foreach (var (key, list) in pairs)
            result.Add((key.Item1, key.Item2, list));
        return result;
    }

    private static bool TypesCompatible(SurfaceType a, SurfaceType b, out SurfaceType common)
    {
        if (a == b) 
        {
            common = a;
        }
        else if(a == SurfaceType.None)
        {
            common = b;
        }
        else if(b == SurfaceType.None)
        {
            common = a;
        }
        else
        {
            common = SurfaceType.None;
            return false;
        }
        return true;
    }

    private static bool MergeInto(in Precision precision, SolidMesh mesh, 
        SurfaceBlock primary, SurfaceBlock secondary, List<int> sharedHalfEdges, Plane refitted)
    {
        // 1. Gemeinsame Kante(n) entfixieren (beide Halbkantenrichtungen).
        foreach (int he in sharedHalfEdges)
        {
            mesh.SetFixed(he, false);
            mesh.SetFixed(mesh.Twin(he), false);
        }

        // 2. Sekundaer-Dreiecke dem Primaerblock zuschlagen.
        foreach (int t in secondary.TriangleIndices.ToArray())
            mesh.ReassignTriangleSurface(t, primary.Index);
        foreach (var (vertex, original) in secondary.OriginalPointOfVertex)
            primary.OriginalPointOfVertex.TryAdd(vertex, original);

        // 3. Randringe des verschmolzenen Blocks neu ermitteln (Zahl/Reihenfolge der Ringe hat sich
        // durch das Entfixieren geaendert -- die alten BoundaryRingStarts beider Bloecke sind ungueltig).
        if (!RecomputeBoundaryRings(mesh, primary))
            return false;

        primary.Plane = refitted;

        secondary.BoundaryRingStarts.Clear();
        secondary.ExteriorBoundaryRingStarts.Clear();
        secondary.InteriorBoundaryRingStarts.Clear();
        return true;
    }

    /// <summary>
    /// Läuft alle fixierten Kanten der (jetzt zusammengelegten) Dreiecke ab und findet jeden
    /// geschlossenen Randring neu -- reihenfolge-sicher: der Ring mit der GRÖSSTEN Fläche (2D, in der
    /// aktuellen Blockebene projiziert) wird zuerst eingetragen (Index 0 = Außenring, GML-Konvention),
    /// alle anderen sind per Konstruktion kleiner und vollständig darin enthalten (Löcher).
    /// </summary>
    private static bool RecomputeBoundaryRings(SolidMesh mesh, SurfaceBlock block)
    {
        var visited = new HashSet<int>();
        var rings = new List<(int start, double signedArea)>();

        foreach (int t in block.TriangleIndices)
        {
            for (int c = 0; c < 3; c++)
            {
                int he = (t * 3) + c;
                if (!mesh.IsFixed(he) || visited.Contains(he))
                    continue;

                if (!Stitching.TryCollectFixedRing(mesh, block, he, out var ring))
                    return false;
                foreach (int rhe in ring)
                    visited.Add(rhe);

                double area = 0;
                for (int i = 0; i < ring.Length; i++)
                {
                    var p1 = block.Plane.ProjectToLocal(mesh.GetSurfacePoint(block, mesh.OriginVertex(ring[i])));
                    var p2 = block.Plane.ProjectToLocal(mesh.GetSurfacePoint(block, mesh.OriginVertex(ring[(i + 1) % ring.Length])));
                    area += (p1[0] * p2[1]) - (p2[0] * p1[1]);
                }
                rings.Add((he, area * 0.5));
            }
        }

        if (rings.Count == 0)
            return false;

        rings.Sort((x, y) => Math.Abs(y.signedArea).CompareTo(Math.Abs(x.signedArea)));
        block.BoundaryRingStarts.Clear();
        block.ExteriorBoundaryRingStarts.Clear();
        block.InteriorBoundaryRingStarts.Clear();
        foreach (var (start, signedArea) in rings)
        {
            block.BoundaryRingStarts.Add(start);
            if (signedArea > 0)
                block.ExteriorBoundaryRingStarts.Add(start);
            else
                block.InteriorBoundaryRingStarts.Add(start);
        }
        return true;
    }

}
