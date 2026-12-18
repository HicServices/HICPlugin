// Copyright (c) The University of Dundee 2026
// This file is part of the RDMP linked-server cohort SQL plugin.
// Licensed under the GNU General Public License v3 or later, as RDMP itself. See <https://www.gnu.org/licenses/>.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RdmpLinkedServerCohortSql;
using NUnit.Framework;
using Rdmp.Core.Curation.Data;
using Rdmp.Core.Curation.Data.Aggregation;
using Rdmp.Core.Curation.Data.Cohort;
using Rdmp.Core.Repositories;
using Tests.Common;

namespace HICPluginTests;

/// <summary>
/// Tests of the staged script's text, without a database. <see cref="LoopbackDatabaseTests"/> runs the staged script against
/// SQL Server. The staged script copies each set into a temp table and then combines the tables; the script for inspection
/// (the composite) is RDMP's one-statement SQL.
/// </summary>
[NonParallelizable]
public sealed class StagedTests : UnitTests
{
    private CohortFixture _f;

    [SetUp]
    protected override void SetUp()
    {
        Repository = new MemoryDataExportRepository();
        _f = new CohortFixture(Repository);
    }

    private static int Index(string text, string value)
    {
        var index = text.IndexOf(value, StringComparison.Ordinal);
        Assert.That(index, Is.GreaterThanOrEqualTo(0), $"missing: {value}");
        return index;
    }

    private (AggregateConfiguration Home, AggregateConfiguration Remote, AggregateConfiguration Pit, AggregateConfiguration Consumer) Mixed()
    {
        var home = _f.Set("A");
        var remote = _f.Set("R", "remote");
        var pit = _f.Set("P", "remote", addToRoot: false);
        var consumer = _f.Set("B");
        var second = _f.Set("C");
        _f.Join(consumer, pit); _f.Join(second, pit);
        return (home, remote, pit, consumer);
    }

    [Test]
    public void BothScriptsShareOneHeaderExceptTheLinesAboutTheirOwnType()
    {
        Mixed();
        var rendered = new LinkedServerCohortSqlBuilder().Render(_f.Cic, staged: true);
        var composite = CompositeScriptWriter.Write(rendered).HeaderLines;
        var staged = StagedScriptWriter.Write(rendered).HeaderLines;
        Assert.That(composite[1], Is.EqualTo("-- Script type: for inspection only."));
        Assert.That(staged[1], Does.StartWith("-- Script type: staged, to run."));
        Assert.That(composite[3], Is.EqualTo("-- " + RenderedCohort.InspectionLine));
        Assert.That(staged[^1], Is.EqualTo("-- " + RenderedCohort.TempTablesLine));
        Assert.That(composite, Has.One.Contains("repeats the query for patient index table P 2 times"));
        Assert.That(staged, Has.One.Match("copies patient index table P once into #rdmp_pit\\d+, and 2 sets on the home server read it from there\\.$"));
        static bool TypeSpecific(string l) => l.Contains("Script type:") || l.Contains("for inspection only. Do not run") ||
                                              l.Contains("patient index table") || l.Contains("keeps its temp tables");
        Assert.That(staged.Where(l => !TypeSpecific(l)), Is.EqualTo(composite.Where(l => !TypeSpecific(l))));
        Assert.That(staged.Count, Is.EqualTo(composite.Count));
    }

    // RDMP's cache throws away the rows of a set that have no patient identifier (NULL). The staged script does the same
    // with a DELETE right after it fills the set's temp table. A patient index table keeps all its rows.
    [Test]
    public void EachSetLosesItsRowsWithoutAnIdentifierRightAfterItsTempTableIsFilled()
    {
        var (home, remote, _, consumer) = Mixed();
        var sql = _f.BuildStaged().Sql;
        var combine = Index(sql, "SELECT * INTO #rdmp_cohort FROM");
        foreach (var table in new[] { $"#rdmp_r{remote.ID}", $"#rdmp_s{home.ID}", $"#rdmp_s{consumer.ID}" })
        {
            var delete = Index(sql, $"DELETE FROM {table} WHERE [id] IS NULL;");
            Assert.That(Index(sql, $"INTO {table}"), Is.LessThan(delete), $"{table} is filled before the DELETE");
            Assert.That(delete, Is.LessThan(combine), $"the DELETE on {table} runs before the sets are combined");
        }
        Assert.That(sql, Does.Not.Contain("DELETE FROM #rdmp_pit"));
        Assert.That(sql.Split("DELETE FROM").Length - 1, Is.EqualTo(4), "one DELETE for each of the four sets");
        Assert.That(sql, Does.Contain("removes rows without a patient identifier (NULL), as RDMP's cache does."));
        Assert.That(_f.Build().Sql, Does.Not.Contain("DELETE"), "the script for inspection shows RDMP's SQL");
    }

    [Test]
    public void StagedScriptDropsDeclaresCopiesCombinesAndCountsInThatOrder()
    {
        var (home, remote, pit, consumer) = Mixed();
        home.Name = $"cic_{_f.Cic.ID}_O'Neil é"; home.SaveToDatabase();
        _f.Parameter(home, "@p", "1"); _f.Filter(home, "id = @p");
        var result = _f.BuildStaged();
        var sql = result.Sql;
        Assert.That(result.Shape, Is.EqualTo(CohortSqlShape.Staged));
        var jid = pit.JoinableCohortAggregateConfiguration.ID;
        Assert.That(sql, Does.StartWith("USE [HomeDb];"));
        var drops = Index(sql, "IF OBJECT_ID('tempdb..#rdmp_cohort') IS NOT NULL DROP TABLE #rdmp_cohort;");
        foreach (var table in new[] { $"#rdmp_r{remote.ID}", $"#rdmp_pit{jid}", $"#rdmp_s{home.ID}", $"#rdmp_s{consumer.ID}" })
            Assert.That(Index(sql, $"IF OBJECT_ID('tempdb..{table}') IS NOT NULL DROP TABLE {table};"), Is.LessThan(drops));
        var xact = Index(sql, "SET XACT_ABORT ON;");
        Assert.That(drops, Is.LessThan(xact));
        var declare = Index(sql, "DECLARE @p");
        var tryAt = Index(sql, "BEGIN TRY");
        Assert.That(xact, Is.LessThan(declare)); Assert.That(declare, Is.LessThan(tryAt));
        Assert.That(sql.Split("DECLARE @p").Length, Is.EqualTo(2), "the script declares each parameter once");
        var farRemote = Index(sql, $"INTO #rdmp_r{remote.ID} FROM OPENQUERY(");
        var farPit = Index(sql, $"INTO #rdmp_pit{jid} FROM OPENQUERY(");
        Assert.That(sql.Split($"INTO #rdmp_pit{jid} FROM").Length, Is.EqualTo(2), "the script copies each remote patient index table once");
        var firstHome = Index(sql, $"INTO #rdmp_s{home.ID}");
        Assert.That(Math.Max(farRemote, farPit), Is.LessThan(firstHome), "the script copies linked-server data before it runs any home set");
        foreach (var set in new[] { home, consumer }) Assert.That(sql.Split($"INTO #rdmp_s{set.ID}").Length, Is.EqualTo(2));
        Assert.That(sql, Does.Contain($"#rdmp_pit{jid}").And.Not.Contain("/*LINKED_"));
        Assert.That(home.ToString(), Is.EqualTo("O'Neil é"), "the set's ToString is the name the cohort builder tree shows");
        var into = Index(sql, "SELECT * INTO #rdmp_cohort FROM");
        var grid = Index(sql, $"SELECT 1 AS [n], N'O''Neil é' AS [set], {home.ID} AS [id], N'#rdmp_s{home.ID}' AS [table], COUNT(*) AS [rows] FROM #rdmp_s{home.ID}");
        var total = Index(sql, "AS [n], N'Final cohort' AS [set], NULL AS [id], N'#rdmp_cohort' AS [table], COUNT(*) AS [rows] FROM #rdmp_cohort" +
                               Environment.NewLine + "ORDER BY [n]");
        var select = Index(sql, "SELECT * FROM #rdmp_cohort" + Environment.NewLine + ";");
        Assert.That(firstHome, Is.LessThan(into)); Assert.That(into, Is.LessThan(grid)); Assert.That(grid, Is.LessThan(total));
        Assert.That(total, Is.LessThan(select));
        var nl = Environment.NewLine;
        var endTry = Index(sql, "SET XACT_ABORT OFF;" + nl + "SET NOCOUNT OFF;" + nl + "END TRY" + nl + "BEGIN CATCH" + nl +
                                "SET XACT_ABORT OFF;" + nl + "SET NOCOUNT OFF;" + nl + "THROW;" + nl + "END CATCH;");
        Assert.That(select, Is.LessThan(endTry));
        var dropBlock = Index(sql, "-- To clear the temp tables in this window, uncomment and run:");
        Assert.That(sql[dropBlock..].TrimEnd(), Does.EndWith("-- DROP TABLE #rdmp_cohort;"));
        Assert.That(result.ToScript(), Does.Contain("Before you run the script again, close this window"));
    }

    [TestCase("/*x*/ SELECT a FROM t", "FROM t")]
    [TestCase("/* a /* FROM */ b FROM */ SELECT a FROM t", "FROM t")]
    [TestCase("SELECT N'x FROM y' AS a, 'it''s FROM' AS b FROM t", "FROM t")]
    [TestCase("SELECT [FROM], [a]]FROM] FROM t", "FROM t")]
    [TestCase("SELECT \"FROM\", \"a\"\"FROM\" FROM t", "FROM t")]
    [TestCase("SELECT FROMAGE, xFROM, éFROM, FROMé, @FROM, #FROM, $FROM FROM t", "FROM t")]
    [TestCase("SELECT (SELECT 1 FROM x) AS a\r\n-- FROM comment\r\nFROM t", "FROM t")]
    [TestCase("SELECT a\r\nfrom t", "from t")]
    [TestCase("SELECT [a]FROM t", "FROM t")]
    public void ScannerFindsTheFirstWholeWordFromOutsideAllBrackets(string sql, string tail) =>
        Assert.That(sql[StagedScriptWriter.FindTopLevelFrom(sql)..], Is.EqualTo(tail));

    [TestCase("SELECT 1 -- FROM t")]
    [TestCase("SELECT (SELECT a FROM t) AS b")]
    [TestCase("SELECT 'FROM' AS x")]
    public void ScannerThrowsWhenNoFromIsOutsideAllBrackets(string sql) =>
        Assert.Throws<InvalidOperationException>(() => StagedScriptWriter.FindTopLevelFrom(sql));

    [Test]
    public void IntoGoesBeforeTheMainFromInEveryKindOfSetRdmpWrites()
    {
        var plain = _f.Set("Plain");
        var filtered = _f.Set("Filtered"); _f.Filter(filtered, "id > 1 -- trailing comment");
        var counted = _f.Set("Counted"); counted.CountSQL = "COUNT(*) AS n"; counted.HavingSQL = "COUNT(*) > 1"; counted.SaveToDatabase();
        var pit = _f.Set("P", addToRoot: false); var user = _f.Set("U"); _f.Join(user, pit);
        var sql = _f.BuildStaged().Sql;
        foreach (var set in new[] { plain, filtered, counted, user })
            Assert.That(sql, Does.Match($"INTO #rdmp_s{set.ID}\\r?\\nFROM"), set.Name);
    }

    /// <summary>Checks that the script for inspection is still written, that the staged script is refused for
    /// <paramref name="reason"/>, and that the message names its set and hides the reason code.</summary>
    private LinkedServerRenderException Refused(LinkedServerRenderReason reason)
    {
        Assert.That(_f.Build().Sql, Does.StartWith("USE"), "the script for inspection is still written");
        var ex = Assert.Throws<LinkedServerRenderException>(() => _f.BuildStaged());
        Assert.That(ex!.Reason, Is.EqualTo(reason), ex.Message);
        Assert.That(ex.Message, Does.StartWith("Cannot write linked-server SQL for set ").And.Not.Contain(reason.ToString()));
        return ex;
    }

    private AggregateConfiguration CountedWithMarker(int idOrder, int markerOrder, string countSql = "COUNT(*) AS n", string having = null)
    {
        var set = _f.Set("A");
        var id = set.AggregateDimensions.Single(); id.Order = idOrder; id.SaveToDatabase();
        _f.AddDimension(set, "marker", "int", markerOrder);
        set.CountSQL = countSql; set.HavingSQL = having; set.SaveToDatabase();
        return set;
    }

    [TestCase(1, 1, "COUNT(*) AS n", null)]                  // two columns have the same Order
    [TestCase(1, int.MaxValue, "COUNT(*) AS n", null)]       // a column has the count column's Order, int.MaxValue
    [TestCase(1, -1, "COUNT(*) AS n", null)]                 // a negative Order next to the count overflows RDMP's subtraction
    [TestCase(int.MinValue, 1, null, "COUNT(*) > 0")]        // HAVING without a count still sorts, and the gap still overflows
    public void StagedScriptRefusesAnUncertainColumnOrderUntilTheOrdersAreFixed(int idOrder, int markerOrder, string countSql, string having)
    {
        var set = CountedWithMarker(idOrder, markerOrder, countSql, having);
        Assert.That(Refused(LinkedServerRenderReason.StagedColumnOrderAmbiguous).Message,
            Does.Contain("The staged script needs the exact order of this set's columns.")
                .And.Contain("To see this cohort's SQL, open \"Query Builder SQL (Linked Servers, for inspection only)\""));
        // The remedy works: with small, different Orders, the staged script is written.
        var id = set.AggregateDimensions.Single(d => d.IsExtractionIdentifier); id.Order = 0; id.SaveToDatabase();
        var marker = set.AggregateDimensions.Single(d => !d.IsExtractionIdentifier); marker.Order = 1; marker.SaveToDatabase();
        set.ClearAllInjections();
        Assert.That(_f.BuildStaged().Sql, Does.Contain($"[marker] AS [marker]"));
    }

    [TestCase(int.MinValue, -1, null, "COUNT(*) > 0")]       // the gap between the Orders fits in an int, so the sort works
    [TestCase(0, 5, "COUNT(*) AS n", null)]
    public void StagedScriptAcceptsACertainColumnOrder(int idOrder, int markerOrder, string countSql, string having)
    {
        var set = CountedWithMarker(idOrder, markerOrder, countSql, having);
        var expected = countSql == null ? "SELECT [id] AS [id], [marker] AS [marker] FROM #rdmp_s" : "SELECT [id] AS [id], [marker] AS [marker], [n] AS [n] FROM #rdmp_s";
        Assert.That(_f.BuildStaged().Sql, Does.Contain(expected + set.ID));
    }

    [Test]
    public void WithoutCountOrHavingTheStagedScriptKeepsTheListedOrderOfEveryDimension()
    {
        var set = CountedWithMarker(9, 1, countSql: null);
        Assert.That(_f.BuildStaged().Sql, Does.Contain($"SELECT [id] AS [id], [marker] AS [marker] FROM #rdmp_s{set.ID}"));
    }

    [Test]
    public void StagedScriptRefusesUnnamedColumnsAndNamesThatDifferOnlyByCase()
    {
        var set = _f.Set("A");
        var id = set.AggregateDimensions.Single(); id.SelectSQL = "CAST([HomeDb].[dbo].[A].[id] AS bigint)"; id.SaveToDatabase();
        set.ClearAllInjections();
        Assert.That(Refused(LinkedServerRenderReason.ExpressionIdentifierNeedsAlias).Message,
            Does.Contain("has no name").And.Contain("Give the column an alias, for example CAST([HomeDb].[dbo].[A].[id] AS bigint) AS name."));
        id.Alias = "id"; id.SaveToDatabase(); set.ClearAllInjections();
        Assert.That(_f.BuildStaged().Sql, Does.Contain("SELECT [id] AS [id] FROM"));
        set.CountSQL = "COUNT(*)"; set.SaveToDatabase();
        Refused(LinkedServerRenderReason.ExpressionIdentifierNeedsAlias);
        set.CountSQL = "COUNT(*) AS ID"; set.SaveToDatabase();
        Assert.That(Refused(LinkedServerRenderReason.ExpressionIdentifierNeedsAlias).Message, Does.Contain("SQL Server ignores case in column names"));
    }

    [TestCase("CASE WHEN [HomeDb].[dbo].[A].[label] = 'x' THEN 'a' ELSE 'b' END", false)]
    [TestCase("CAST([HomeDb].[dbo].[A].[number] AS varchar(10))", false)]
    [TestCase("CAST([HomeDb].[dbo].[A].[label] COLLATE Latin1_General_CS_AS AS varchar(10))", false)]
    [TestCase("MIN([HomeDb].[dbo].[A].[label] COLLATE Latin1_General_CS_AS)", false)]
    [TestCase("CASE WHEN [HomeDb].[dbo].[A].[label] = 'x' THEN 'a' ELSE 'b' END COLLATE Latin1_General_CI_AS", true)]
    [TestCase("CAST([HomeDb].[dbo].[A].[number] AS varchar(10)) COLLATE Latin1_General_CI_AS", true)]
    [TestCase("MIN([HomeDb].[dbo].[A].[label])", true)]
    [TestCase("SYSTEM_USER", false)]
    [TestCase("CAST([HomeDb].[dbo].[A].[label] AS varchar(10))", true)]
    [TestCase("[HomeDb].[dbo].[A].[label]", true)]
    public void HomeTextColumnsMustKeepTheirCollationInATempTable(string expression, bool accepted)
    {
        var set = _f.Set("A");
        var table = CohortFixture.Table(set);
        _f.Dimension(set, table, "label", "varchar(20)", "Latin1_General_CS_AS");
        _f.Dimension(set, table, "number", "int");
        foreach (var extra in set.AggregateDimensions.Where(d => !d.IsExtractionIdentifier).ToArray()) extra.DeleteInDatabase();
        set.ClearAllInjections();
        var marker = _f.AddDimension(set, "marker", "varchar(20)", 1, "Latin1_General_CS_AS");
        marker.SelectSQL = expression; marker.Alias = "marker"; marker.SaveToDatabase(); set.ClearAllInjections();
        if (!accepted)
        {
            var message = Refused(LinkedServerRenderReason.StagedCollationUnknown).Message;
            Assert.That(message, SqlServerResultColumnResolver.HasInnerCollate(expression)
                ? Does.Contain($"Column {expression} has a COLLATE inside the expression").And.Contain("Adding another COLLATE at the end does not help.")
                : Does.Contain($"The plugin cannot verify that column {expression} compares the same way after it is copied into a temp table.")
                    .And.Contain("Add COLLATE <collation name> at the end of the column's SQL").And.Contain("that script is for inspection only"));
            return;
        }
        var collation = CoreSelectList.TrailingCollation(expression, out _);
        Assert.That(_f.BuildStaged().Sql, Does.Contain(collation == null ? "[marker] AS [marker]" : $"[marker] COLLATE {collation} AS [marker]"));
    }

    // A plain text column is staged whatever the catalogue records about it, because SELECT INTO keeps the column's own
    // collation. LoopbackDatabaseTests.PlainColumnsWithoutCollationMetadataStageAndMatchRdmp runs this against SQL Server.
    [TestCase("collation")] [TestCase("type")] [TestCase("ambiguous")] [TestCase("min")]
    public void PlainHomeColumnsStageWithoutCatalogueMetadata(string missing)
    {
        var set = _f.Set("A", idType: "varchar(10)", collation: "Latin1_General_CI_AS");
        _f.Set("B", idType: "varchar(10)", collation: "Latin1_General_CI_AS");
        var id = set.AggregateDimensions.Single();
        var column = id.ColumnInfo;
        switch (missing)
        {
            case "collation": column.Collation = null; column.SaveToDatabase(); break;
            case "type": column.Data_type = null; column.SaveToDatabase(); break;
            case "ambiguous":
                var other = new TableInfo(Repository, "[HomeDb].[dbo].[A2]") { Server = "home", Database = "[HomeDb]", Schema = "dbo" };
                other.SaveToDatabase();
                var otherId = new ColumnInfo(Repository, "[HomeDb].[dbo].[A2].[id]", "int", other);
                _ = new ExtractionInformation(Repository, new CatalogueItem(Repository, set.Catalogue, "id2"), otherId, otherId.Name);
                set.Catalogue.ClearAllInjections();
                break;
            case "min":
                var marker = _f.AddDimension(set, "label", "varchar(20)", 1);
                marker.SelectSQL = "MIN([HomeDb].[dbo].[A].[label])"; marker.Alias = "marker"; marker.SaveToDatabase();
                break;
        }
        set.ClearAllInjections();
        Assert.That(_f.BuildStaged().Sql, Does.Contain(missing == "min" ? "[marker] AS [marker]" : $"SELECT [id] AS [id] FROM #rdmp_s{set.ID}"));
    }

    [Test]
    public void RefusalSaysWhyThePluginCannotTellTheCollation()
    {
        var set = _f.Set("A");
        var marker = _f.AddDimension(set, "number", "int", 1);
        marker.SelectSQL = "CAST([HomeDb].[dbo].[A].[number] AS varchar(10))"; marker.Alias = "marker"; marker.SaveToDatabase();
        set.ClearAllInjections();
        Assert.That(Refused(LinkedServerRenderReason.StagedCollationUnknown).Message,
            Does.Contain("A number cast to text takes the database's default collation, which the catalogue does not record."));
    }

    // The message says that a COLLATE at the end does not help when the expression already has one inside it. This checks
    // that it is true.
    [Test]
    public void ACollateInsideTheExpressionStaysRefusedAfterACollateIsAddedAtTheEnd()
    {
        var set = _f.Set("A");
        var marker = _f.AddDimension(set, "label", "varchar(20)", 1, "Latin1_General_CS_AS");
        marker.SelectSQL = "MIN([HomeDb].[dbo].[A].[label] COLLATE Latin1_General_CI_AS)"; marker.Alias = "marker"; marker.SaveToDatabase();
        set.ClearAllInjections();
        Refused(LinkedServerRenderReason.StagedCollationUnknown);
        marker.SelectSQL += " COLLATE Latin1_General_CI_AS"; marker.SaveToDatabase(); set.ClearAllInjections();
        Assert.That(Refused(LinkedServerRenderReason.StagedCollationUnknown).Message, Does.Contain("Adding another COLLATE at the end does not help."));
    }

    [Test]
    public void ANumberCastToTextIsRefusedUntilACollateIsAddedAtTheEnd()
    {
        var set = _f.Set("A"); set.CountSQL = "CAST(COUNT(*) AS varchar(10)) AS n"; set.SaveToDatabase();
        var message = Refused(LinkedServerRenderReason.StagedCollationUnknown).Message;
        Assert.That(message, Does.Contain(set.ToString()).And.Contain("CAST(COUNT(*) AS varchar(10))"));
        set.CountSQL = "CAST(COUNT(*) AS varchar(10)) COLLATE Latin1_General_CI_AS AS n"; set.SaveToDatabase();
        Assert.That(_f.BuildStaged().Sql, Does.Contain("[n] COLLATE Latin1_General_CI_AS AS [n]"));
    }

    [Test]
    public void TopXGivesAWarningInBothScripts()
    {
        var set = _f.Set("A"); _f.Set("B");
        _ = new AggregateTopX(Repository, set, 5);
        set.ClearAllInjections();
        foreach (var result in new[] { _f.Build(), _f.BuildStaged() })
            Assert.That(result.ToScript(), Does.Contain($"-- WARNING: Set {set} keeps only 5 rows (TOP 5) but has no ORDER BY, so SQL Server may pick different rows on each run."));
    }

    [Test]
    public void ARemoteSetDeclaresEveryDimension()
    {
        _f.Set("A");
        var remote = _f.Set("R", "remote");
        _f.AddDimension(remote, "marker", "int", 1);
        var script = _f.Build().ToScript();
        Assert.That(script, Does.Contain("returns these columns: [id] int, [marker] int."));
        Assert.That(_f.BuildStaged().Sql, Does.Contain($"SELECT [id], [marker] INTO #rdmp_r{remote.ID} FROM OPENQUERY("));
    }

    // RDMP writes each filter on one line, so a string that spans several lines can only reach a set's SQL through HAVING
    // or a dimension's SQL, which RDMP writes as typed.
    [Test]
    public void NeitherScriptIndentsTheInsideOfAStringInANestedSet()
    {
        _f.Set("A");
        var nested = _f.Set("B", addToRoot: false);
        var literal = "'a" + Environment.NewLine + "b'";
        nested.HavingSQL = "MIN(label) = " + literal; nested.SaveToDatabase();
        var sub = new CohortAggregateContainer(Repository, SetOperation.UNION);
        _f.Root.AddChild(sub); sub.AddChild(nested, 1);
        Assert.That(new Rdmp.Core.QueryBuilding.CohortQueryBuilder(_f.Cic, null).SQL, Does.Contain("'a" + Environment.NewLine + "\tb'"),
            "RDMP's own query indents the inside of the string");
        Assert.That(_f.Build().Sql, Does.Contain(literal));
        Assert.That(_f.BuildStaged().Sql, Does.Contain(literal));
    }

    // A leading COUNT(, MIN( or CAST( is the whole expression only if its closing bracket is the last character.
    [TestCase("COUNT(*) * 1.0 / NULLIF(COUNT(*) + 1, 0)")]
    [TestCase("CAST([HomeDb].[dbo].[P].[id] AS varchar(5)) + CAST([HomeDb].[dbo].[P].[id] AS varchar(5))")]
    [TestCase("MIN([HomeDb].[dbo].[P].[id]) + MAX([HomeDb].[dbo].[P].[id])")]
    [TestCase("COUNT(*) + 1")]
    public void ExpressionsThatCombineCallsUseTheCheckedForm(string expression)
    {
        var home = _f.Set("A");
        var pit = _f.Set("P", "remote", addToRoot: false);
        pit.CountSQL = expression + " AS ratio"; pit.SaveToDatabase();
        _f.Join(home, pit);
        Assert.That(Assert.Throws<LinkedServerRenderException>(() => new SqlServerResultColumnResolver(pit).Resolve())!.Reason,
            Is.EqualTo(LinkedServerRenderReason.RemoteResultTypeUnknown));
        Assert.That(_f.Build().Warnings, Has.One.Contains("the plugin could not describe its columns"));
    }

    [TestCase("COUNT(*)", "int")]
    [TestCase("COUNT( DISTINCT [HomeDb].[dbo].[P].[id] )", "int")]
    [TestCase("CAST(COUNT(*) * 1.0 / 3 AS decimal(10,4))", "decimal(10,4)")]
    [TestCase("MAX([HomeDb].[dbo].[P].[id])", "int")]
    public void ThePluginWorksOutTheTypeOfASingleCall(string expression, string type)
    {
        var pit = _f.Set("P", "remote", addToRoot: false);
        pit.CountSQL = expression + " AS result"; pit.SaveToDatabase();
        Assert.That(new SqlServerResultColumnResolver(pit).Resolve().Last(), Is.EqualTo(new ResultColumn("result", type)));
    }

    [TestCase("[patient id]")] [TestCase("\"patient id\"")] [TestCase("  [patient id]  ")] [TestCase("patient_id")]
    public void AliasesGetTheNameSqlServerGivesThem(string alias)
    {
        var set = _f.Set("A"); var remote = _f.Set("R", "remote");
        foreach (var s in new[] { set, remote })
        {
            var id = s.AggregateDimensions.Single(); id.Alias = alias; id.SaveToDatabase(); s.ClearAllInjections();
        }
        var name = alias.Trim().Trim('[', ']', '"');
        Assert.That(CoreSelectList.NameOf(set.AggregateDimensions.Single()), Is.EqualTo(name));
        var sql = _f.BuildStaged().Sql;
        Assert.That(sql, Does.Contain($"SELECT [{name}] AS [{name}] FROM #rdmp_s{set.ID}").And.Contain($"SELECT [{name}] AS [{name}] FROM #rdmp_r{remote.ID}"));
        Assert.That(sql, Does.Not.Contain("[[").And.Not.Contain("[\""));
    }

    [Test]
    public void QuotedAliasesThatDifferOnlyByCaseAreRefused()
    {
        var set = _f.Set("A");
        var id = set.AggregateDimensions.Single(); id.Alias = "[Chi]"; id.SaveToDatabase(); set.ClearAllInjections();
        set.CountSQL = "COUNT(*) AS \"CHI\""; set.SaveToDatabase();
        Assert.That(Refused(LinkedServerRenderReason.ExpressionIdentifierNeedsAlias).Message, Does.Contain("SQL Server ignores case in column names"));
    }

    // A -- comment also ends at a carriage return on its own, so the bracket after it is code.
    [Test]
    public void LineCommentEndingAtCarriageReturnDoesNotHideTheRestOfTheExpression()
    {
        var expression = "COUNT(* --comment\r) * 1.0 / NULLIF(\nCOUNT(*) + 1, 0)";
        Assert.That(SqlText.IsSingleCall(expression), Is.False);
        Assert.That(SqlText.IsSingleCall("COUNT(* --comment )\r)"), Is.True);
        var pit = _f.Set("P", "remote", addToRoot: false);
        pit.CountSQL = expression + " AS ratio"; pit.SaveToDatabase();
        Assert.That(Assert.Throws<LinkedServerRenderException>(() => new SqlServerResultColumnResolver(pit).Resolve())!.Reason,
            Is.EqualTo(LinkedServerRenderReason.RemoteResultTypeUnknown));
    }

    [TestCase("'patient_id'", "patient_id")] [TestCase("'it''s id'", "it's id")] [TestCase(" 'patient id' ", "patient id")]
    public void SingleQuotedAliasesLoseTheirQuotes(string alias, string name)
    {
        var set = _f.Set("A");
        var id = set.AggregateDimensions.Single(); id.Alias = alias; id.SaveToDatabase(); set.ClearAllInjections();
        Assert.That(CoreSelectList.NameOf(set.AggregateDimensions.Single()), Is.EqualTo(name));
        var quoted = "[" + name + "]";
        Assert.That(_f.BuildStaged().Sql, Does.Contain($"SELECT {quoted} AS {quoted} FROM #rdmp_s{set.ID}"));
    }

    // The count table lists the sets in the order the cohort tree combines them, not the order the script runs them.
    [Test]
    public void CountTableFollowsTheCohortTree()
    {
        var a = _f.Set("A"); var b = _f.Set("B", addToRoot: false); var c = _f.Set("C");
        var sub = new CohortAggregateContainer(Repository, SetOperation.UNION);
        _f.Root.AddChild(sub); sub.AddChild(b, 1);
        a.Order = 9; a.SaveToDatabase(); // the script runs A last, but the tree combines it first
        var expected = LinkedServerCohortSqlBuilder.TreeOrder(_f.Root).Select(s => s.ID).ToArray();
        var sql = _f.BuildStaged().Sql;
        var positions = expected.Select(id => Index(sql, $"AS [id], N'#rdmp_s{id}' AS [table]")).ToArray();
        Assert.That(positions, Is.Ordered);
        Assert.That(sql.IndexOf("SELECT 1 AS [n]", StringComparison.Ordinal), Is.LessThan(positions[0] + 1));
        Assert.That(sql, Does.Contain($"SELECT {expected.Length + 1} AS [n], N'Final cohort'"));
    }

    // The tests from here on are about the collation of the patient identifiers in the last statement, which combines the
    // temp tables. A temp table keeps each identifier's own collation, and SQL Server cannot combine two text columns
    // that have different collations (error 468).

    [Test]
    public void AHomeSetWhoseRecordedCollationDiffersFromTheFirstSetsIsReadUnderTheFirstSetsCollation()
    {
        var first = _f.Set("A", idType: "varchar(10)", collation: "Latin1_General_BIN");
        var other = _f.Set("B", idType: "varchar(11)", collation: "Latin1_General_CI_AS");
        var same = _f.Set("C", idType: "varchar(10)", collation: "latin1_general_bin");
        var unrecorded = _f.Set("D", idType: "varchar(10)");
        var result = _f.BuildStaged();
        Assert.That(result.Sql, Does.Contain($"SELECT [id] COLLATE Latin1_General_BIN AS [id] FROM #rdmp_s{other.ID}"));
        foreach (var set in new[] { first, same, unrecorded })
            Assert.That(result.Sql, Does.Contain($"SELECT [id] AS [id] FROM #rdmp_s{set.ID}"), $"{set} is read as it is");
        Assert.That(result.Warnings, Has.Count.EqualTo(2));
        Assert.That(result.Warnings[0], Does.Contain($"Latin1_General_BIN for set A (ID {first.ID}) and Latin1_General_CI_AS for set B (ID {other.ID})")
            .And.Contain("(error 468)")
            .And.Contain($"reads the identifier of set B (ID {other.ID}) under Latin1_General_BIN, the collation of the identifier of set A (ID {first.ID})")
            .And.Contain("This can change which identifiers match")
            .And.Contain("Compare the patient list with RDMP's cached build"));
        Assert.That(result.Warnings[1], Does.Contain($"For set D (ID {unrecorded.ID}), the catalogue records no collation.")
            .And.Contain("can still stop with error 468 (two text columns use different collations)"));
        Assert.That(result.Warnings[1], Does.Not.Contain("set C"), "set C has the first set's collation, so the plugin has checked it");
        Assert.That(result.ToScript(), Does.Contain("-- WARNING: The last statement of this script reads the identifier of set B"));
    }

    // The first set here is like one met at a site: its SQL names another column than the catalogue links it to, and the
    // catalogue records no collation for it. So the plugin cannot tell what the other identifiers should match.
    [Test]
    public void WithoutARecordedCollationForTheFirstSetEveryPlainTextIdentifierIsReadUnderTheHomeDatabasesCollation()
    {
        var first = _f.Set("A", idType: "char(10)");
        var id = first.AggregateDimensions.Single(); id.SelectSQL = "[HomeDb]..[A].[id]"; id.SaveToDatabase(); first.ClearAllInjections();
        var unrecorded = _f.Set("B", idType: "varchar(10)");
        var accent = _f.Set("C", idType: "varchar(11)", collation: "Latin1_General_CI_AS");
        var legacy = _f.Set("D", idType: "varchar(10)", collation: "SQL_Latin1_General_CP1_CI_AS");
        var result = _f.BuildStaged();
        foreach (var set in new[] { unrecorded, accent, legacy })
            Assert.That(result.Sql, Does.Contain($"SELECT [id] COLLATE DATABASE_DEFAULT AS [id] FROM #rdmp_s{set.ID}"), $"{set} is text");
        Assert.That(result.Sql, Does.Contain($"SELECT [id] AS [id] FROM #rdmp_s{first.ID}"), "the plugin cannot verify the first set's identifier");
        Assert.That(result.Warnings, Has.Count.EqualTo(2));
        Assert.That(result.Warnings[0], Does.Contain($"Latin1_General_CI_AS for set C (ID {accent.ID}) and SQL_Latin1_General_CP1_CI_AS for set D (ID {legacy.ID})")
            .And.Contain($"reads the identifiers of set B (ID {unrecorded.ID}), set C (ID {accent.ID}) and set D (ID {legacy.ID}) " +
                         "under the default collation of database HomeDb, " +
                         $"because the plugin cannot verify the collation of the identifier of set A (ID {first.ID})"));
        Assert.That(result.Warnings[1], Does.Contain($"For set A (ID {first.ID}), the identifier's SQL is not just the name of its catalogue column."));
    }

    [Test]
    public void ASetOnALinkedServerIsAlsoReadUnderTheHomeDatabasesCollation()
    {
        _f.Set("A", idType: "varchar(10)");
        var home = _f.Set("B", idType: "varchar(10)", collation: "Latin1_General_CS_AS");
        var remote = _f.Set("R", "remote", idType: "varchar(10)", collation: "Latin1_General_CI_AS");
        var sql = _f.BuildStaged().Sql;
        Assert.That(sql, Does.Contain($"SELECT [id] COLLATE DATABASE_DEFAULT AS [id] FROM #rdmp_s{home.ID}"));
        Assert.That(sql, Does.Contain($"SELECT [id] COLLATE DATABASE_DEFAULT AS [id] FROM #rdmp_r{remote.ID}"));
    }

    [TestCase("Latin1_General_BIN")] [TestCase(null)]
    public void TheStagedScriptAddsNoCollateWhenTheRecordedCollationsAgree(string firstCollation)
    {
        _f.Set("A", idType: "varchar(10)", collation: firstCollation);
        _f.Set("B", idType: "varchar(10)", collation: "Latin1_General_BIN");
        _f.Set("C", idType: "varchar(10)", collation: "LATIN1_GENERAL_BIN");
        _f.Set("D", idType: "varchar(10)");
        _f.Set("E");
        var result = _f.BuildStaged();
        Assert.That(result.Sql, Does.Not.Contain("COLLATE"));
        Assert.That(result.Warnings, Is.Empty);
    }

    // The cohort's author has chosen how the identifiers compare, and a second COLLATE with another collation would stop
    // the script with error 468.
    [Test]
    public void AnIdentifierWithItsOwnCollateKeepsTheStagedScriptAsItWas()
    {
        _f.Set("A", idType: "varchar(10)", collation: "Latin1_General_BIN");
        var other = _f.Set("B", idType: "varchar(10)", collation: "Latin1_General_CI_AS");
        var own = _f.Set("C", idType: "varchar(10)", collation: "Latin1_General_CI_AS");
        var id = own.AggregateDimensions.Single(); id.SelectSQL += " COLLATE Latin1_General_CS_AS"; id.Alias = "id"; id.SaveToDatabase();
        own.ClearAllInjections();
        var result = _f.BuildStaged();
        Assert.That(result.Sql, Does.Contain($"SELECT [id] AS [id] FROM #rdmp_s{other.ID}"));
        Assert.That(result.Sql, Does.Contain($"SELECT [id] COLLATE Latin1_General_CS_AS AS [id] FROM #rdmp_s{own.ID}"));
        Assert.That(result.Warnings, Is.Empty);
    }

    // The script already reads such a set under the first set's collation, so nothing new is written and no warning is added.
    [Test]
    public void WhenOnlyASetOnALinkedServerDiffersFromTheFirstSetTheStagedScriptStaysAsItWas()
    {
        var first = _f.Set("A", idType: "varchar(10)", collation: "Latin1_General_CI_AS");
        var same = _f.Set("B", idType: "varchar(10)", collation: "Latin1_General_CI_AS");
        var remote = _f.Set("R", "remote", idType: "varchar(10)", collation: "Latin1_General_CS_AS");
        var result = _f.BuildStaged();
        foreach (var set in new[] { first, same })
            Assert.That(result.Sql, Does.Contain($"SELECT [id] AS [id] FROM #rdmp_s{set.ID}"));
        Assert.That(result.Sql, Does.Contain($"SELECT [id] COLLATE Latin1_General_CI_AS AS [id] FROM #rdmp_r{remote.ID}"));
        Assert.That(result.Warnings, Has.None.Contain("different collations"));
    }

    [Test]
    public void TheScriptForInspectionKeepsRdmpsSqlWhenTheRecordedCollationsDiffer()
    {
        _f.Set("A", idType: "varchar(10)", collation: "Latin1_General_BIN");
        _f.Set("B", idType: "varchar(10)", collation: "Latin1_General_CI_AS");
        var result = _f.Build();
        Assert.That(result.Sql, Does.Not.Contain("COLLATE"));
        Assert.That(result.Warnings, Is.Empty);
    }

    private CohortAggregateContainer Sub(SetOperation operation, int order, params AggregateConfiguration[] sets)
    {
        var sub = new CohortAggregateContainer(Repository, operation) { Order = order };
        sub.SaveToDatabase();
        _f.Root.AddChild(sub);
        for (var i = 0; i < sets.Length; i++) sub.AddChild(sets[i], i + 1);
        return sub;
    }

    // The cohort is First UNION Linked UNION (Lower INTERSECT Upper). The set on the linked server already reads under the
    // first set's collation, and that COLLATE lets SQL Server combine all the sets. Lower and Upper are compared with each
    // other under their own collation, which ignores case. A COLLATE on them would make 'a' and 'A' two patients.
    [Test]
    public void AnIdentifierThatAlreadyHasACollateOnALinkedServerKeepsTheStagedScriptAsItWas()
    {
        var first = _f.Set("First", idType: "varchar(10)", collation: "Latin1_General_BIN");
        var linked = _f.Set("Linked", "remote", idType: "varchar(11)", collation: "Latin1_General_CI_AS");
        var lower = _f.Set("Lower", idType: "varchar(10)", collation: "Latin1_General_CI_AS", addToRoot: false);
        var upper = _f.Set("Upper", idType: "varchar(10)", collation: "Latin1_General_CI_AS", addToRoot: false);
        Sub(SetOperation.INTERSECT, 9, lower, upper);
        var result = _f.BuildStaged();
        Assert.That(result.Sql, Does.Contain($"SELECT [id] COLLATE Latin1_General_BIN AS [id] FROM #rdmp_r{linked.ID}"));
        foreach (var set in new[] { first, lower, upper })
            Assert.That(result.Sql, Does.Contain($"SELECT [id] AS [id] FROM #rdmp_s{set.ID}"), $"{set} is read as it is");
        Assert.That(result.Warnings, Has.None.Contain("different collations"));
    }

    // The same holds in every position: the plugin does not work out how far one COLLATE reaches.
    [Test]
    public void AnIdentifierThatAlreadyHasACollateKeepsTheStagedScriptAsItWasAlsoInsideAnotherContainer()
    {
        _f.Set("A", idType: "varchar(10)", collation: "Latin1_General_BIN");
        var other = _f.Set("B", idType: "varchar(10)", collation: "Latin1_General_CI_AS");
        var own = _f.Set("C", idType: "varchar(10)", collation: "Latin1_General_CI_AS", addToRoot: false);
        var id = own.AggregateDimensions.Single(); id.SelectSQL += " COLLATE Latin1_General_CS_AS"; id.Alias = "id"; id.SaveToDatabase();
        own.ClearAllInjections();
        var inner = _f.Set("D", idType: "varchar(10)", collation: "SQL_Latin1_General_CP1_CI_AS", addToRoot: false);
        Sub(SetOperation.EXCEPT, 9, own, inner);
        var result = _f.BuildStaged();
        foreach (var set in new[] { other, inner })
            Assert.That(result.Sql, Does.Contain($"SELECT [id] AS [id] FROM #rdmp_s{set.ID}"), $"{set} is read as it is");
        Assert.That(result.Warnings, Is.Empty);
    }

    // Only a COLLATE that SQL Server reads counts. The word in a comment does not let SQL Server combine the sets.
    [Test]
    public void TheWordCollateInACommentDoesNotKeepTheStagedScriptAsItWas()
    {
        var first = _f.Set("A", idType: "varchar(10)", collation: "Latin1_General_BIN");
        var other = _f.Set("B", idType: "varchar(10)", collation: "Latin1_General_CI_AS");
        var remote = _f.Set("R", "remote", idType: "varchar(10)", collation: "Latin1_General_BIN");
        var id = remote.AggregateDimensions.Single(); id.SelectSQL += " /* no COLLATE */"; id.Alias = "id"; id.SaveToDatabase();
        remote.ClearAllInjections();
        var result = _f.BuildStaged();
        Assert.That(result.Sql, Does.Contain($"SELECT [id] AS [id] FROM #rdmp_s{first.ID}"));
        Assert.That(result.Sql, Does.Contain($"SELECT [id] COLLATE Latin1_General_BIN AS [id] FROM #rdmp_s{other.ID}"));
        Assert.That(result.Sql, Does.Contain($"SELECT [id] AS [id] FROM #rdmp_r{remote.ID}"));
        Assert.That(result.Warnings, Has.One.Contain($"For set R (ID {remote.ID}), the identifier's SQL is not just the name of its catalogue column."));
    }

    // Where a set of another type is compared with text, SQL Server converts the text, and the collations play no part. So
    // the cohort may run as it is, and the plugin leaves it alone. A user-defined type can be named like a character type
    // and still be a number, so only a whole type name counts.
    [TestCase("int")] [TestCase("bigint")] [TestCase("uniqueidentifier")] [TestCase("xml")] [TestCase("varchar_key")] [TestCase("charity")]
    public void AnIdentifierRecordedWithAnotherTypeKeepsTheStagedScriptAsItWas(string type)
    {
        _f.Set("A", idType: "varchar(10)", collation: "Latin1_General_BIN");
        _f.Set("B", idType: "varchar(10)", collation: "Latin1_General_CI_AS");
        _f.Set("X", idType: type);
        var result = _f.BuildStaged();
        Assert.That(result.Sql, Does.Not.Contain("COLLATE"));
        Assert.That(result.Warnings, Is.Empty);
    }

    // The catalogue records a collation only for text. So a type the plugin does not know, with a collation, is read as it
    // is and named in the second warning. Examples are a user-defined type over varchar, and text, which SQL Server cannot
    // combine anyway (error 5335).
    [TestCase("PatientKey")] [TestCase("text")]
    public void AnIdentifierOfAnUnknownTypeWithACollationIsReadAsItIsAndNamedInTheSecondWarning(string type)
    {
        _f.Set("A", idType: "varchar(10)", collation: "Latin1_General_BIN");
        var other = _f.Set("B", idType: "varchar(10)", collation: "Latin1_General_CI_AS");
        var alias = _f.Set("X", idType: type, collation: "Latin1_General_CI_AS");
        var result = _f.BuildStaged();
        Assert.That(result.Sql, Does.Contain($"SELECT [id] COLLATE Latin1_General_BIN AS [id] FROM #rdmp_s{other.ID}"));
        Assert.That(result.Sql, Does.Contain($"SELECT [id] AS [id] FROM #rdmp_s{alias.ID}"));
        Assert.That(result.Warnings[1], Does.Contain(
            $"For set X (ID {alias.ID}), the catalogue records a type that the plugin does not know as a character type ({type})."));
    }

    [TestCase("char", true)] [TestCase("char(10)", true)] [TestCase("VARCHAR(max)", true)] [TestCase(" nvarchar ( 20 ) ", true)]
    [TestCase("[nchar](5)", true)] [TestCase("sysname", true)]
    [TestCase("varchar_key", false)] [TestCase("charity", false)] [TestCase("varchar(10) NOT NULL", false)] [TestCase("text", false)]
    [TestCase("ntext", false)] [TestCase("xml", false)] [TestCase("int", false)] [TestCase("uniqueidentifier", false)]
    [TestCase("", false)] [TestCase(null, false)]
    public void OnlyAWholeCharacterTypeNameCountsAsACharacterType(string type, bool expected) =>
        Assert.That(CollationClause.IsCharacterType(type), Is.EqualTo(expected));

    // SQL Server compares columns by position. Here the identifier is the first column of one set and the second of the
    // other, so the two identifiers are never compared with each other, and their different collations do no harm.
    [Test]
    public void IdentifiersAtDifferentColumnPositionsKeepTheStagedScriptAsItWas()
    {
        var first = _f.Set("A", idType: "varchar(10)", collation: "Latin1_General_BIN");
        var second = _f.Set("B", idType: "varchar(10)", collation: "Latin1_General_CI_AS");
        foreach (var set in new[] { first, second })
        {
            var id = set.AggregateDimensions.Single(); id.Order = 2; id.SaveToDatabase();
            _f.AddDimension(set, "marker", "varchar(10)", set == first ? 3 : 1, set == first ? "Latin1_General_CI_AS" : "Latin1_General_BIN");
            set.HavingSQL = "COUNT(*) > 0"; set.SaveToDatabase();
        }
        var result = _f.BuildStaged();
        Assert.That(result.Sql, Does.Contain($"SELECT [id] AS [id], [marker] AS [marker] FROM #rdmp_s{first.ID}"));
        Assert.That(result.Sql, Does.Contain($"SELECT [marker] AS [marker], [id] AS [id] FROM #rdmp_s{second.ID}"));
        Assert.That(result.Warnings, Is.Empty);
    }

    // With the identifier at the same position in every set, the rule acts, and only the identifier gets the COLLATE.
    [Test]
    public void AnExtraColumnDoesNotStopTheRuleWhenTheIdentifiersAreAtTheSamePosition()
    {
        var first = _f.Set("A", idType: "varchar(10)", collation: "Latin1_General_BIN");
        var second = _f.Set("B", idType: "varchar(10)", collation: "Latin1_General_CI_AS");
        foreach (var set in new[] { first, second }) _f.AddDimension(set, "marker", "varchar(10)", 5, "Latin1_General_CI_AS");
        var result = _f.BuildStaged();
        Assert.That(result.Sql, Does.Contain($"SELECT [id] AS [id], [marker] AS [marker] FROM #rdmp_s{first.ID}"));
        Assert.That(result.Sql, Does.Contain($"SELECT [id] COLLATE Latin1_General_BIN AS [id], [marker] AS [marker] FROM #rdmp_s{second.ID}"));
    }

    // A long list of sets would hide the rest of the warning, so above five sets the warning gives their number.
    [Test]
    public void TheFirstWarningGivesTheNumberOfSetsWhenMoreThanFiveGotACollate()
    {
        _f.Set("A", idType: "varchar(10)", collation: "Latin1_General_BIN");
        for (var i = 0; i < 6; i++) _f.Set("B" + i, idType: "varchar(10)", collation: "Latin1_General_CI_AS");
        Assert.That(_f.BuildStaged().Warnings[0], Does.StartWith("The last statement of this script reads the identifiers of 6 sets under Latin1_General_BIN")
            .And.Contain("Each of those sets has COLLATE on its line in that statement."));
    }

    [TestCase("char(10)")] [TestCase("varchar(max)")] [TestCase("NVARCHAR(20)")] [TestCase("nchar")] [TestCase("[varchar](10)")] [TestCase("varchar (10)")] [TestCase("sysname")]
    public void AnIdentifierThatIsACharacterTypeGetsTheCollate(string type)
    {
        var first = _f.Set("A", idType: "varchar(10)");
        var id = first.AggregateDimensions.Single(); id.SelectSQL = "[HomeDb]..[A].[id]"; id.SaveToDatabase(); first.ClearAllInjections();
        _f.Set("C", idType: "varchar(11)", collation: "Latin1_General_CI_AS");
        _f.Set("D", idType: "varchar(10)", collation: "SQL_Latin1_General_CP1_CI_AS");
        var text = _f.Set("X", idType: type);
        Assert.That(_f.BuildStaged().Sql, Does.Contain($"SELECT [id] COLLATE DATABASE_DEFAULT AS [id] FROM #rdmp_s{text.ID}"));
    }

    // The cohort is (X INTERSECT Y) UNION C UNION D. X and Y write their column with two dots, not as the catalogue names
    // it, so the plugin cannot verify them. The warnings must not claim that every comparison uses one collation.
    [Test]
    public void TheWarningsNameTheSetsThatGotACollateAndTheSetsThePluginCouldNotCheck()
    {
        var x = _f.Set("X", idType: "varchar(10)", collation: "Latin1_General_CS_AS", addToRoot: false);
        var y = _f.Set("Y", idType: "varchar(10)", collation: "Latin1_General_CS_AS", addToRoot: false);
        foreach (var set in new[] { x, y })
        {
            var id = set.AggregateDimensions.Single(); id.SelectSQL = id.SelectSQL.Replace(".[dbo].", ".."); id.SaveToDatabase();
            set.ClearAllInjections();
        }
        Sub(SetOperation.INTERSECT, 0, x, y);
        var c = _f.Set("C", idType: "varchar(10)", collation: "Latin1_General_CI_AS");
        var d = _f.Set("D", idType: "varchar(10)", collation: "SQL_Latin1_General_CP1_CI_AS");
        var result = _f.BuildStaged();
        foreach (var set in new[] { x, y })
            Assert.That(result.Sql, Does.Contain($"SELECT [id] AS [id] FROM #rdmp_s{set.ID}"), $"{set} is read as it is");
        foreach (var set in new[] { c, d })
            Assert.That(result.Sql, Does.Contain($"SELECT [id] COLLATE DATABASE_DEFAULT AS [id] FROM #rdmp_s{set.ID}"));
        Assert.That(result.Warnings, Has.Count.EqualTo(2));
        Assert.That(result.Warnings[0], Does.Contain($"reads the identifiers of set C (ID {c.ID}) and set D (ID {d.ID}) under the default collation of database HomeDb")
            .And.Contain("Sets without COLLATE on their line keep their own collation when they are compared only with each other."));
        Assert.That(result.Warnings[0], Does.Not.Contain("compares the identifiers under"));
        Assert.That(result.Warnings[1], Does.Contain($"For set X (ID {x.ID}) and set Y (ID {y.ID}), the identifier's SQL is not just the name of its catalogue column."));
    }

    [Test]
    public void TheSecondWarningGivesEachReasonWhyTheScriptReadsAnIdentifierAsItIs()
    {
        _f.Set("A", idType: "varchar(10)", collation: "Latin1_General_BIN");
        _f.Set("B", idType: "varchar(10)", collation: "Latin1_General_CI_AS");
        var expression = _f.Set("E", idType: "varchar(10)", collation: "Latin1_General_CI_AS");
        var id = expression.AggregateDimensions.Single(); id.SelectSQL = "[HomeDb]..[E].[id]"; id.SaveToDatabase();
        expression.ClearAllInjections();
        var noType = _f.Set("N", idType: "varchar(10)");
        var column = noType.AggregateDimensions.Single().ColumnInfo; column.Data_type = null; column.SaveToDatabase(); noType.ClearAllInjections();
        var noCollation = _f.Set("U", idType: "varchar(10)");
        var same = _f.Set("S", idType: "varchar(10)", collation: "Latin1_General_BIN");
        var warning = _f.BuildStaged().Warnings[1];
        Assert.That(warning, Does.Contain($"For set E (ID {expression.ID}), the identifier's SQL is not just the name of its catalogue column.")
            .And.Contain($"For set N (ID {noType.ID}), the catalogue records no type.")
            .And.Contain($"For set U (ID {noCollation.ID}), the catalogue records no collation."));
        Assert.That(warning, Does.Not.Contain($"(ID {same.ID})"));
    }
}
