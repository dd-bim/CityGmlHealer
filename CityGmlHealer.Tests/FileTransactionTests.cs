using CityGmlElements;
using CityGmlElements.Elements;
using CityGmlElements.Quality;
using CityGmlGeometry;

using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using System.Runtime.Intrinsics;
using System.Text.Json;

namespace CityGmlHealer.Tests;

[TestClass]
public sealed class FileTransactionTests
{
    [TestMethod]
    public void ValidationMetadataRoundTripsAndIsEnforcedByVerify()
    {
        // Quality ADE-Integration Stufe C: jede fertige Datenbank traegt genau EINE Lauf-Metadaten-
        // Zeile (Tool/Version/Konfiguration/Toleranzen/Funktionsfilter) -- ohne sie sind die
        // Quality-Ergebnisse (alle Distanz-/Rasteraussagen!) nicht interpretierbar, deshalb erzwingt
        // ValidateSqlite ihre Existenz als eigene Invariante.
        using var temporary = new TemporaryDirectory();
        string databasePath = System.IO.Path.Combine(temporary.Path, "meta.db");
        Assert.IsTrue(WriteSqlite.WriteToSqlite(databasePath, out var connection));
        connection.Dispose();

        Assert.IsTrue(ValidateSqlite.TryValidate(databasePath, out var withoutMetadata));
        Assert.IsFalse(withoutMetadata.IsValid);
        Assert.AreEqual(1, withoutMetadata.Violations
            .Single(static violation => violation.Name == "MissingValidationMetadata").Count);

        var precision = new Precision(3, 0.05, 0.02);
        using (var reopened = new SqliteConnection($"Data Source={databasePath};Pooling=False"))
        {
            reopened.Open();
            WriteSqlite.WriteValidationMetadata(reopened, in precision, ["1000", "1100"],
                temporary.Path, toolName: "CityGmlHealer", toolVersion: "1.2.3",
                configuration: "Test");
        }

        Assert.IsTrue(ValidateSqlite.TryValidate(databasePath, out var withMetadata));
        Assert.IsTrue(withMetadata.IsValid, withMetadata.Error ?? withMetadata.IntegrityCheck);

        using var reader = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False");
        reader.Open();
        using var command = reader.CreateCommand();
        command.CommandText = "select ToolName,ToolVersion,Configuration,Decimals,PointThreshold," +
            "PlaneThreshold,BuildingFunctions,InputDirectory,CreatedAt from Validations";
        using var row = command.ExecuteReader();
        Assert.IsTrue(row.Read());
        Assert.AreEqual("CityGmlHealer", row.GetString(0));
        Assert.AreEqual("1.2.3", row.GetString(1));
        Assert.AreEqual("Test", row.GetString(2));
        Assert.AreEqual(3, row.GetInt32(3));
        Assert.AreEqual(0.05, row.GetDouble(4));
        Assert.AreEqual(0.02, row.GetDouble(5));
        Assert.AreEqual("1000,1100", row.GetString(6));
        Assert.AreEqual(temporary.Path, row.GetString(7));
        // Roundtrip-faehiger ISO-8601-Zeitstempel ("O"-Format).
        Assert.IsTrue(DateTimeOffset.TryParseExact(row.GetString(8), "O", null,
            System.Globalization.DateTimeStyles.RoundtripKind, out _));
        Assert.IsFalse(row.Read());
    }

    [TestMethod]
    public void LateXmlFailureRollsBackAllBuildingsAndKeepsOnlyFileError()
    {
        using var temporary = new TemporaryDirectory();
        string firstBuilding = TestData.Building("first", string.Empty, "1000");
        string malformed = TestData.CityModel(firstBuilding)
            .Replace("</core:CityModel>",
                "<core:cityObjectMember><bldg:Building gml:id=\"late\"><bldg:function>1000</bldg:function>",
                StringComparison.Ordinal);
        string gmlPath = temporary.Write("late-failure.gml", malformed);
        string databasePath = System.IO.Path.Combine(temporary.Path, "test.db");
        Assert.IsTrue(WriteSqlite.WriteToSqlite(databasePath, out var connection));

        using (connection)
        {
            var precision = new Precision(3, 0.05, 0.02);
            bool succeeded = CityGmlHealerApp.Program.ProcessFile(in precision, connection,
                gmlPath, temporary.Path, ["1000"], null, false, out int healed, out int failed,
                out _, out _);

            Assert.IsFalse(succeeded);
            Assert.AreEqual(0, healed);
            Assert.AreEqual(0, failed);
            Assert.AreEqual(1L, Scalar(connection, "select count(*) from CityGmlFiles"));
            Assert.AreEqual(0L, Scalar(connection, "select count(*) from Buildings"));
            Assert.AreEqual(0L, Scalar(connection, "select count(*) from BuildingParts"));
            Assert.AreEqual(0L, Scalar(connection, "select IsValid from CityGmlFiles limit 1"));
            Assert.AreEqual(1L, Scalar(connection,
                "select count(*) from QualityIssues where OwnerType='CityGmlFile' and Code='XML_READ_FAILED'"));
        }
    }

    [TestMethod]
    public void WriteContextPreservesHierarchyIdsAndQualityJson()
    {
        using var temporary = new TemporaryDirectory();
        string databasePath = System.IO.Path.Combine(temporary.Path, "writer.db");
        Assert.IsTrue(WriteSqlite.WriteToSqlite(databasePath, out var connection));

        var issue = new QualityIssue("TEST_ISSUE", QualitySeverity.Warning, QualityStage.Healing,
            new GeometryTarget(GeometryTargetKind.Edge, "edge-1", 2, 3, 4, 5),
            [new("same", "first"), new("other", "value"), new("same", "last")]);
        var repair = new RepairAction("TEST_REPAIR", RepairOutcome.Applied, QualityStage.Export,
            new GeometryTarget(GeometryTargetKind.Surface, "surface-1"), ["A", "B"],
            [new("distance", "0.125")]);
        var quality = new QualityResult(ValidationStatus.Invalid, [issue], [repair]);

        using (connection)
        using (var transaction = connection.BeginTransaction())
        {
            using (var context = new WriteSqlite.SqliteWriteContext(connection, transaction))
            {
                int fileId = context.InsertFile(new CityGmlFile("test.gml", [], QualityResult.Valid));
                Assert.AreEqual(1, fileId);

                int firstBuildingId = context.InsertBuilding(fileId,
                    new Building("building-1", new() { ["kind"] = "roof & wall", ["quote"] = "\"value\"" }, quality,
                        Vector256<double>.Zero, Vector256<double>.Zero, Vector256<double>.Zero,
                        Array.Empty<Vector256<double>>(), [0], []));
                int secondBuildingId = context.InsertBuilding(fileId,
                    new Building("building-2", [], QualityResult.Valid,
                        Vector256<double>.Zero, Vector256<double>.Zero, Vector256<double>.Zero,
                        Array.Empty<Vector256<double>>(), [0], []));
                Assert.AreEqual(1, firstBuildingId);
                Assert.AreEqual(2, secondBuildingId,
                    "Quality rows must not become hierarchy IDs through last_insert_rowid().");

                var part = new BuildingPart("building-2", "part-1", [], QualityResult.Valid,
                    Vector256<double>.Zero, Vector256<double>.Zero, Vector256<double>.Zero,
                    Array.Empty<Vector256<double>>(), [0, 0], [0], [0], []);
                int partId = context.InsertPart(secondBuildingId, part);
                var surface = new Surface(SurfaceType.Roof, "surface-1", [],
                    QualityResult.Valid, [new SurfaceGeometry("polygon-1", QualityResult.Valid, GeometryType.Polygon, [])]);
                int surfaceId = context.InsertSurface(partId, surface);
                int geometryId = context.InsertGeometry(surfaceId, surface.Geometries[0]);
                context.InsertPosList(geometryId, 0, new PosList(QualityResult.Valid),
                    "0 0 0 1 0 0 0 1 0");
                Assert.AreEqual(1, partId);
                Assert.AreEqual(1, surfaceId);
                Assert.AreEqual(1, geometryId);
            }
            transaction.Commit();

            using (JsonDocument attributes = JsonDocument.Parse(Text(connection,
                "select Attributes from Buildings where Id=1")))
            {
                Assert.AreEqual("roof & wall", attributes.RootElement.GetProperty("kind").GetString());
                Assert.AreEqual("\"value\"", attributes.RootElement.GetProperty("quote").GetString());
            }
            using (JsonDocument parameters = JsonDocument.Parse(Text(connection,
                "select Parameters from QualityIssues where Code='TEST_ISSUE'")))
            {
                Assert.AreEqual("last", parameters.RootElement.GetProperty("same").GetString());
                Assert.AreEqual("value", parameters.RootElement.GetProperty("other").GetString());
                Assert.AreEqual(2, parameters.RootElement.EnumerateObject().Count());
            }

            string log = Text(connection, "select Log from Buildings where Id=1");
            StringAssert.Contains(log, "TEST_ISSUE [Warning, Healing, Edge:edge-1");
            StringAssert.Contains(log, "same=last");
            StringAssert.Contains(log, "TEST_REPAIR [Applied, Export, Surface:surface-1");
            StringAssert.Contains(log, "resolves=A,B");

            Assert.AreEqual("Warning|Healing|Edge|edge-1|2|3|4|5", Text(connection,
                "select Severity||'|'||Stage||'|'||TargetKind||'|'||TargetGmlId||'|'||SurfaceIndex||'|'||GeometryIndex||'|'||PosListIndex||'|'||ElementIndex from QualityIssues where Code='TEST_ISSUE'"));
            Assert.AreEqual("Applied|Export|Surface|A,B", Text(connection,
                "select Outcome||'|'||Stage||'|'||TargetKind||'|'||ResolvedIssueCodes from RepairActions where Code='TEST_REPAIR'"));
            Assert.AreEqual(1L, Scalar(connection, "select count(*) from PosLists"));
        }
    }

    [TestMethod]
    public void TriangulatedSurfaceRoundTripsAsSingleFlaggedGeometryWithMultiplePosLists()
    {
        // Eine gelockerte/importierte TriangulatedSurface bleibt EINE SurfaceGeometries-Zeile mit
        // GeometryTypeId=TriangulatedSurface -- keine eigene Zeile je Dreieck (Ziel: kompakte Ausgabe).
        using var temporary = new TemporaryDirectory();
        string databasePath = System.IO.Path.Combine(temporary.Path, "triangulated.db");
        Assert.IsTrue(WriteSqlite.WriteToSqlite(databasePath, out var connection));

        var precision = new Precision(3, 0.05, 0.02);
        using (connection)
        using (var transaction = connection.BeginTransaction())
        {
            using (var context = new WriteSqlite.SqliteWriteContext(connection, transaction))
            {
                int fileId = context.InsertFile(new CityGmlFile("triangulated.gml", [], QualityResult.Valid));
                int buildingId = context.InsertBuilding(fileId, new Building("building-1", [], QualityResult.Valid,
                    Vector256<double>.Zero, Vector256<double>.Zero, Vector256<double>.Zero,
                    Array.Empty<Vector256<double>>(), [0], []));

                var posLists = new PosList[] { new(QualityResult.Valid), new(QualityResult.Valid) };
                var geometry = new SurfaceGeometry("geometry-1", QualityResult.Valid, GeometryType.TriangulatedSurface, posLists);
                var surface = new Surface(SurfaceType.Roof, "surface-1", [], QualityResult.Valid, [geometry]);
                var part = new BuildingPart("building-1", "part-1", [], QualityResult.Valid,
                    Vector256<double>.Zero, Vector256<double>.Zero, Vector256<double>.Zero,
                    new Vector256<double>[]
                    {
                        Vector256.Create(0.0, 0.0, 5.0, 0.0), Vector256.Create(2.0, 0.0, 5.0, 0.0), Vector256.Create(2.0, 2.0, 5.0, 0.0),
                        Vector256.Create(3.0, 0.0, 5.0, 0.0), Vector256.Create(5.0, 0.0, 5.0, 0.0), Vector256.Create(5.0, 2.0, 5.0, 0.0),
                    },
                    [0, 1], [0, 2], [0, 3, 6], [surface]);
                Assert.IsTrue(part.HasValidLayout());

                Assert.IsTrue(WriteSqlite.WriteToSqlite(in precision, context, buildingId, part));
            }
            transaction.Commit();

            Assert.AreEqual(0L, Scalar(connection,
                "select count(*) from SurfaceGeometries g join GeometryTypes t on t.Id=g.GeometryTypeId where t.Name='Polygon'"));
            Assert.AreEqual(1L, Scalar(connection,
                "select count(*) from SurfaceGeometries g join GeometryTypes t on t.Id=g.GeometryTypeId where t.Name='TriangulatedSurface'"));
            Assert.AreEqual("geometry-1", Text(connection, "select GeometryIdGml from SurfaceGeometries limit 1"));
            Assert.AreEqual(2L, Scalar(connection, "select count(*) from PosLists"));
        }
    }

    [TestMethod]
    public void ProgramPersistsStructuredHealingPhaseAndReason()
    {
        using var temporary = new TemporaryDirectory();
        string gmlPath = temporary.Write("oversized.gml", TestData.CityModel(
            TestData.Building("oversized", TestData.BuildingPart(
                TestData.OversizedClosedBoxGeometry(), "oversized-part"), "1000")));
        string databasePath = System.IO.Path.Combine(temporary.Path, "structured.db");
        Assert.IsTrue(WriteSqlite.WriteToSqlite(databasePath, out var connection));

        using (connection)
        {
            var precision = new Precision(3, 0.05, 0.02);
            Assert.IsTrue(CityGmlHealerApp.Program.ProcessFile(in precision, connection,
                gmlPath, temporary.Path, ["1000"], null, false, out int healed, out int failed,
                out _, out _));
            Assert.AreEqual(0, healed);
            Assert.AreEqual(1, failed);

            string parametersJson = Text(connection,
                "select Parameters from QualityIssues where OwnerType='BuildingPart' and Code='GE_BP_HEALING_FAILED'");
            using JsonDocument parameters = JsonDocument.Parse(parametersJson);
            Assert.AreEqual("SurfaceIngest", parameters.RootElement.GetProperty("phase").GetString());
            Assert.AreEqual("grid-unavailable", parameters.RootElement.GetProperty("reason").GetString());
            Assert.AreEqual("Surface|ground|0", Text(connection,
                "select TargetKind||'|'||TargetGmlId||'|'||SurfaceIndex from QualityIssues where OwnerType='BuildingPart' and Code='GE_BP_HEALING_FAILED'"));

            // BuildingParts.Log ist die Kurzfassung (nur Code-Bezeichnungen, siehe
            // QualityResult.ToShortLogString) -- Phase/Grund/Target sind bereits oben strukturiert aus
            // QualityIssues verifiziert, die Log-Spalte dupliziert das bewusst nicht mehr.
            string partLog = Text(connection, "select Log from BuildingParts limit 1");
            Assert.AreEqual("GE_BP_HEALING_FAILED", partLog);
            string buildingLog = Text(connection, "select Log from Buildings limit 1");
            StringAssert.Contains(buildingLog, "Building oversized:");
            StringAssert.Contains(buildingLog, "phase=SurfaceIngest");
        }
    }

    private static long Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string Text(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture)!;
    }
}
