using System.Globalization;

namespace CityGmlHealer.Mesh;

public sealed partial class SolidMesh
{
    /// <summary>
    /// Debug-Hilfe (analog <c>BuildingPartSolid.WriteObj</c> im Vorgänger, siehe CLAUDE.md): schreibt
    /// ALLE echten (nicht-Ghost) Dreiecke direkt aus dem Netz als Wavefront-OBJ, gruppiert je
    /// <see cref="SurfaceBlock"/> (<c>g</c>-Zeile). Bewusst OHNE Innen-/Außen-Klassifikation von
    /// Polygonlöchern -- ein Lochinneres würde mangels dieser (noch nicht gebauten) Klassifikation mit
    /// exportiert, siehe <see cref="Export.SurfaceExport"/>-Typ-Doku. Für echte LOD2-Daten praktisch
    /// irrelevant (kaum je echte Polygonlöcher), für schnelle visuelle Kontrolle der Triangulation aber
    /// ausreichend und -- dank der reinen Dreiecksstruktur -- trivial zu schreiben.
    /// </summary>
    public bool WriteObj(string name, string? directoryPath = null, string? suffix = null)
    {
        bool anyFace = false;
        foreach (var block in Blocks)
            foreach (int t in block.TriangleIndices)
                if (!IsGhostTriangle(t)) { anyFace = true; break; }
        if (!anyFace)
            return false;

        var filename = $"{name}{(string.IsNullOrEmpty(suffix) ? "_mesh" : $"_{suffix}")}.obj";
        var filePath = string.IsNullOrEmpty(directoryPath) ? filename : Path.Combine(directoryPath, filename);

        string? directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var culture = CultureInfo.InvariantCulture;
        using var writer = new StreamWriter(filePath, false, System.Text.Encoding.UTF8);
        writer.WriteLine("# CityGmlHealer SolidMesh export");
        writer.WriteLine($"o {name}");

        for (int i = 0; i < Points.Count; i++)
        {
            var p = Points[i] + Anchor;
            writer.Write("v ");
            writer.Write(p[0].ToString(culture));
            writer.Write(' ');
            writer.Write(p[1].ToString(culture));
            writer.Write(' ');
            writer.WriteLine(p[2].ToString(culture));
        }

        foreach (var block in Blocks)
        {
            bool wroteGroup = false;
            foreach (int t in block.TriangleIndices)
            {
                if (IsGhostTriangle(t))
                    continue;
                if (!wroteGroup)
                {
                    writer.WriteLine();
                    writer.WriteLine($"g solid{block.ComponentId}_{block.SurfaceType}_{block.Index}");
                    wroteGroup = true;
                }
                int baseIdx = t * 3;
                // OBJ-Indizes sind 1-basiert.
                writer.WriteLine($"f {_triVerts[baseIdx] + 1} {_triVerts[baseIdx + 1] + 1} {_triVerts[baseIdx + 2] + 1}");
            }
        }

        return true;
    }
}
