using CityGmlElements;
using CityGmlElements.Elements;
using CityGmlGeometry;
using CityGmlHealer.Export;
using CityGmlHealer.Healing;
using CityGmlHealer.Mesh;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using System.Runtime.Intrinsics;

namespace CityGmlHealer.Tests;

[TestClass]
public sealed class SurfaceExportTests
{
    private static readonly Precision Precision = new(3, 0.05, 0.02);

    [TestMethod]
    public void PolygonAreaUsesNewellWhenProjectionWouldBeEdgeOn()
    {
        // Regression DDn rounded-ring-area-collapsed (z. B. DESNALK0q80024O3):
        // Vertikale Wand, Endpunkte nach CR auf X=const, gespeicherte Ebene Y-dominant.
        // Alte dominante-Achsen-Projektion (drop Y → XZ) lieferte Fläche 0 trotz echter 3D-Fläche.
        Vector256<double>[] points =
        [
            Vector256.Create(3.040, -5.814, 0.392, 0.0),
            Vector256.Create(3.040, -5.815, 0.391, 0.0),
            Vector256.Create(3.040, -5.814, -5.020, 0.0),
        ];
        // Gespeicherte Ebene fast Y-normal (wie im realen Fall) — darf die Fläche nicht vernichten.
        var staleNormal = Vector256.Create(0.15, 0.99, 0.0, 0.0);
        double area = VectorExtensions.CalculatePolygonArea(points, staleNormal);
        Assert.IsGreaterThan(Precision.DecimalsThresholdSquared, area);
        Assert.AreEqual(0.002706, area, 1e-6);
    }

    [TestMethod]
    public void ExportsUnconnectedBlocksOfOneSourceSurfaceAsSeparateSurfaces()
    {
        // Solid-Validierungs-Invariante 4: zwei nicht zusammenhängende Winding-Komponenten derselben
        // Ursprungs-Surface im selben Solid dürfen NICHT als ein Surface mit zwei Polygonen exportiert
        // werden. Jede Komponente wird eine eigene Surface; die erste behält GmlId/Attribute, die
        // zweite ist ein neu erzeugtes Element und bekommt die eigene Id
        // "{BuildingGmlId}_{PartIndex}_{SurfaceIndex}_Face" ohne Attribute (siehe
        // SurfaceExport.ResolveComponentIdentity).
        // Zwei disjunkte Dreiecke EINER TriangulatedSurface -- unter dem neuen Importmodell (eine
        // Geometrie je Surface) ist das der einzige realistische GML-Weg zu zwei nicht zusammen-
        // hängenden Winding-Komponenten derselben Ursprungs-Surface: mehrere gml:Polygon-Elemente
        // würden bereits beim Import auf das erste reduziert (siehe
        // ReadCityGmlTests.MultiplePolygonsKeepOnlyTheFirstAndReportAnIssue).
        const string geometry = """
            <bldg:boundedBy><bldg:RoofSurface gml:id="multi-roof">
              <gen:stringAttribute name="surface-class"><gen:value>keep-me</gen:value></gen:stringAttribute>
              <bldg:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember>
                <gml:TriangulatedSurface gml:id="multi-roof_triangulated">
                  <gml:trianglePatches>
                    <gml:Triangle><gml:exterior><gml:LinearRing><gml:posList>0 0 5 2 0 5 2 2 5 0 0 5</gml:posList></gml:LinearRing></gml:exterior></gml:Triangle>
                    <gml:Triangle><gml:exterior><gml:LinearRing><gml:posList>3 0 5 5 0 5 5 2 5 3 0 5</gml:posList></gml:LinearRing></gml:exterior></gml:Triangle>
                  </gml:trianglePatches>
                </gml:TriangulatedSurface>
              </gml:surfaceMember></gml:MultiSurface></bldg:lod2MultiSurface>
            </bldg:RoofSurface></bldg:boundedBy>
            """;
        using var temporary = new TemporaryDirectory();
        string path = temporary.Write("multi-export.gml", TestData.CityModel(
            TestData.Building("multi-export", TestData.BuildingPart(geometry, "part"), "1000")));
        BuildingPart original = ReadPart(path);
        var building = Building.FromSingleBuildingPart(original);
        var mesh = new SolidMesh(original.Points, original.Anchor);

        Assert.IsTrue(InitialGeometry.TryPrepare(in Precision, building, mesh, out var rings));
        Assert.IsTrue(SurfaceIngest.TryIngestAll(in Precision, mesh, building, rings));
        Assert.HasCount(2, mesh.Blocks);
        Assert.IsTrue(mesh.Blocks.All(static block => block.ExteriorBoundaryRingStarts.Count == 1));
        foreach (var block in mesh.Blocks)
            block.ComponentId = 0;
        Assert.IsTrue(CoordinateRepair.TryRecalculateMultiPlanePoints(in Precision, mesh));

        Assert.IsTrue(SurfaceExport.TryCreateHealedBuildingParts(
            in Precision, building, mesh, out var exported));
        Assert.HasCount(1, exported);
        Assert.HasCount(2, exported[0].Surfaces);
        var first = exported[0].Surfaces[0];
        var componentSurface = exported[0].Surfaces[1];
        Assert.AreEqual("multi-roof", first.GmlId);
        Assert.AreEqual("keep-me", first.Attributes["surface-class"]);
        Assert.AreEqual("multi-export_0_1_Face", componentSurface.GmlId);
        Assert.HasCount(0, componentSurface.Attributes);
        Assert.AreEqual(GeometryType.Polygon, first.Geometry.GeometryType);
        Assert.AreEqual(GeometryType.Polygon, componentSurface.Geometry.GeometryType);
        Assert.HasCount(1, first.Geometry.PosLists);
        Assert.HasCount(1, componentSurface.Geometry.PosLists);
        CollectionAssert.AreEqual(new[] { 0, 1, 2 }, exported[0].SurfacePosListIndices);
        Assert.IsTrue(exported[0].HasValidLayout());
    }

    [TestMethod]
    public void StructuralWallOrGroundWithExportAsTrianglesFailsExport()
    {
        // Policy: Wall/Ground duerfen nicht als TIN/Dreiecksfragment exportiert werden —
        // Export schlaegt hart fehl statt still umzudeuten.
        using var temporary = new TemporaryDirectory();
        string path = temporary.Write("wall-box.gml", TestData.CityModel(
            TestData.Building("wall-box", TestData.BuildingPart(
                TestData.ClosedBoxWithCollinearEdgeGeometry(), "box-part"), "1000")));
        BuildingPart original = ReadPart(path);
        var building = Building.FromSingleBuildingPart(original);
        var mesh = new SolidMesh(original.Points, original.Anchor);

        Assert.IsTrue(InitialGeometry.TryPrepare(in Precision, building, mesh, out var rings));
        Assert.IsTrue(SurfaceIngest.TryIngestAll(in Precision, mesh, building, rings));
        foreach (var block in mesh.Blocks)
            block.ComponentId = 0;

        Assert.IsTrue(CoordinateRepair.TryRecalculateMultiPlanePoints(in Precision, mesh));
        foreach (var block in mesh.Blocks)
        {
            if (block.SurfaceType != SurfaceType.Wall)
                continue;
            block.ExportAsTriangles = true;
        }

        Assert.IsFalse(SurfaceExport.TryCreateHealedBuildingParts(
            in Precision, building, mesh, out _));
    }

    [TestMethod]
    public void CoordinateRepairDoesNotMarkWallOrGroundForTriangleExport()
    {
        using var temporary = new TemporaryDirectory();
        string path = temporary.Write("wall-coord.gml", TestData.CityModel(
            TestData.Building("wall-coord", TestData.BuildingPart(
                TestData.ClosedBoxWithCollinearEdgeGeometry(), "box-part"), "1000")));
        BuildingPart original = ReadPart(path);
        var building = Building.FromSingleBuildingPart(original);
        var mesh = new SolidMesh(original.Points, original.Anchor);

        Assert.IsTrue(InitialGeometry.TryPrepare(in Precision, building, mesh, out var rings));
        Assert.IsTrue(SurfaceIngest.TryIngestAll(in Precision, mesh, building, rings));
        foreach (var block in mesh.Blocks)
            block.ComponentId = 0;

        Assert.IsTrue(CoordinateRepair.TryRecalculateMultiPlanePoints(in Precision, mesh));

        foreach (var block in mesh.Blocks)
        {
            if (block.SurfaceType is not (SurfaceType.Wall or SurfaceType.Ground))
                continue;
            Assert.IsFalse(block.ExportAsTriangles, $"block {block.Index} type={block.SurfaceType}");
            Assert.IsFalse(block.PlaneConstraintRelaxed, $"block {block.Index} type={block.SurfaceType}");
        }
    }

    private static BuildingPart ReadPart(string path)
    {
        Assert.IsTrue(ReadCityGml.TryOpenCityGmlFile(
            in Precision, path, [], out var reader, out _));
        using (reader)
        {
            Assert.IsTrue(reader.TryReadNext(out var building));
            Assert.IsFalse(reader.TryReadNext(out _));
            Assert.IsTrue(reader.Succeeded, reader.Result.Log);
            return building.BuildingParts[0];
        }
    }
}
