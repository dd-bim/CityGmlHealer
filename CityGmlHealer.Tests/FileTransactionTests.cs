using CityGmlElements;
using CityGmlGeometry;

using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CityGmlHealer.Tests;

[TestClass]
public sealed class FileTransactionTests
{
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
            bool succeeded = citygml2sqlite.Program.ProcessFile(in precision, connection,
                gmlPath, temporary.Path, ["1000"], null, out int healed, out int failed);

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

    private static long Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }
}
