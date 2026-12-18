using System.Data;
using DataLoader.Core.Sinks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataLoader.Gaslytics.Tests;

/// <summary>
/// The TVP contract gate (design §7.4, §11). A TVP binds BY POSITION: if the DataTable the
/// <see cref="StagedScopeWriter"/> builds and the <c>CREATE TYPE</c> in <c>sql/Gaslytics/002</c>
/// disagree on order or type, SQL Server writes every value into the wrong column without an
/// error. These tests parse the REAL scripts and compare them with the descriptors, which are
/// also what the writer builds its DataTable from.
/// </summary>
public class GaslyticsTvpContractTests
{
    private static readonly string TvpSql = File.ReadAllText(RepoPaths.TvpScript);
    private static readonly string ProcSql = File.ReadAllText(RepoPaths.ProceduresScript);
    private static readonly string DatabaseSql = File.ReadAllText(RepoPaths.DatabaseScript);

    public static TheoryData<string> Endpoints()
    {
        var data = new TheoryData<string>();
        foreach (var e in GaslyticsDescriptors.All) data.Add(e.Name);
        return data;
    }

    private static GaslyticsEndpoint Endpoint(string name) => GaslyticsDescriptors.Find(name)!;

    private static string Norm(string sqlType) => sqlType.Replace(" ", string.Empty).ToUpperInvariant();

    private static Type ClrFor(string sqlType)
    {
        var t = Norm(sqlType);
        if (t.StartsWith("NVARCHAR", StringComparison.Ordinal)) return typeof(string);
        if (t.StartsWith("DECIMAL", StringComparison.Ordinal)) return typeof(decimal);
        if (t.StartsWith("DATETIMEOFFSET", StringComparison.Ordinal)) return typeof(DateTimeOffset);
        if (t.StartsWith("DATETIME2", StringComparison.Ordinal)) return typeof(DateTime);
        return t switch
        {
            "DATE" => typeof(DateTime),
            "INT" => typeof(int),
            "BIGINT" => typeof(long),
            "BIT" => typeof(bool),
            _ => throw new NotSupportedException($"No CLR mapping for {sqlType}.")
        };
    }

    [Fact]
    public void DescriptorsAreInternallyConsistent() => GaslyticsDescriptors.Validate();

    [Theory]
    [MemberData(nameof(Endpoints))]
    public void TvpMatchesTheDescriptorByNameOrderTypeAndNullability(string name)
    {
        var endpoint = Endpoint(name);
        var sql = SqlText.ParseType(TvpSql, endpoint.StagedTable.TableValuedParameterType);

        Assert.True(sql.Count > 0, $"002 declares no {endpoint.StagedTable.TableValuedParameterType}.");
        Assert.Equal(endpoint.Columns.Count, sql.Count);

        for (var i = 0; i < sql.Count; i++)
        {
            var c = endpoint.Columns[i];
            Assert.True(c.Name == sql[i].Name, $"{name} column {i}: descriptor '{c.Name}', 002 '{sql[i].Name}'.");
            Assert.True(Norm(c.SqlType) == sql[i].SqlType,
                $"{name} column {i} {c.Name}: descriptor {c.SqlType}, 002 {sql[i].SqlType}.");
            Assert.True(c.IsKey == sql[i].NotNull,
                $"{name} column {i} {c.Name}: descriptor key={c.IsKey}, 002 NOT NULL={sql[i].NotNull}.");
        }
    }

    /// <summary>The object that actually crosses the wire: the writer's DataTable, built offline.</summary>
    [Theory]
    [MemberData(nameof(Endpoints))]
    public void TheWritersDataTableMatchesTheTvpByNameOrderAndClrType(string name)
    {
        var endpoint = Endpoint(name);
        var sql = SqlText.ParseType(TvpSql, endpoint.StagedTable.TableValuedParameterType);
        var writer = new StagedScopeWriter(endpoint.StagedTable, string.Empty, null, NullLogger.Instance);

        using var table = writer.BuildDataTable(Array.Empty<object?[]>());

        Assert.Equal(sql.Count, table.Columns.Count);
        for (var i = 0; i < sql.Count; i++)
        {
            Assert.Equal(sql[i].Name, table.Columns[i].ColumnName);
            Assert.True(ClrFor(sql[i].SqlType) == table.Columns[i].DataType,
                $"{name} column {i} {sql[i].Name}: 002 {sql[i].SqlType} needs {ClrFor(sql[i].SqlType)}, the DataTable has {table.Columns[i].DataType}.");
        }
    }

    /// <summary>A row the row builder produced must fit the DataTable value for value.</summary>
    [Theory]
    [MemberData(nameof(Endpoints))]
    public void ABuiltRowLoadsIntoTheWritersDataTable(string name)
    {
        var endpoint = Endpoint(name);
        var json = System.Text.Json.JsonSerializer.Serialize(Vendor.Row(endpoint));
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var row = new GaslyticsRowBuilder(endpoint).Build(doc.RootElement);

        using var table = Make.Writer(endpoint, Make.Settings()).BuildDataTable(new[] { row });

        Assert.Single(table.Rows.Cast<DataRow>());
        for (var i = 0; i < row.Length; i++)
            Assert.Equal(row[i] ?? DBNull.Value, table.Rows[0][i]);
    }

    /// <summary>The token is a parameter and the stamps are set by SQL; carrying them would shift every column.</summary>
    [Theory]
    [MemberData(nameof(Endpoints))]
    public void TvpNeverCarriesForbiddenColumns(string name)
    {
        var forbidden = new[] { "IsDeleted", "ModifiedAtUtc", "CreatedAtUtc", "LoadToken", "StagedAt", "Id", "RecordDate", "API_Log_Id" };
        var endpoint = Endpoint(name);
        var sql = SqlText.ParseType(TvpSql, endpoint.StagedTable.TableValuedParameterType);

        foreach (var f in forbidden)
        {
            Assert.DoesNotContain(sql, c => c.Name.Equals(f, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(endpoint.Columns, c => c.Name.Equals(f, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void TheScriptDeclaresExactlyTheThreeTypes()
    {
        var declared = SqlText.DeclaredTypeNames(TvpSql).OrderBy(n => n, StringComparer.Ordinal).ToList();
        var expected = GaslyticsDescriptors.All.Select(e => e.StagedTable.TableValuedParameterType)
                                               .OrderBy(n => n, StringComparer.Ordinal).ToList();
        Assert.Equal(expected, declared);
    }

    [Theory]
    [InlineData("pipeline-flows", 50, "FlowDate,DateFrequency,NominationCycle,PipelineId,ComponentPointId,LocationTypeCode")]
    [InlineData("market-balances-data", 19, "FlowDate,DateFrequency,GeographyPovId,Concept,Category,RowOrderRanking")]
    [InlineData("modeled-demand-forecast", 21, "ForecastDate,FlowDate,ModelId")]
    public void KeyColumnsLeadTheTvpInPrimaryKeyOrder(string name, int columns, string key)
    {
        var endpoint = Endpoint(name);
        Assert.Equal(columns, endpoint.Columns.Count);
        Assert.Equal(key.Split(','), endpoint.KeyIndexes.Select(i => endpoint.Columns[i].Name));
        Assert.Equal(Enumerable.Range(0, key.Split(',').Length), endpoint.KeyIndexes);
    }

    /// <summary>
    /// The live table (001) starts with the TVP's columns in the same order and types, and its
    /// clustered PK is the descriptor's key. A TVP that agreed with the descriptor but not with the
    /// table would pass the TVP test and still fail (or mis-map) inside the apply.
    /// </summary>
    [Theory]
    [MemberData(nameof(Endpoints))]
    public void TheArmTableLeadsWithTheTvpColumnsAndKeysOnTheDescriptorKey(string name)
    {
        var endpoint = Endpoint(name);
        var table = SqlText.ParseTable(DatabaseSql, endpoint.StagedTable.Name);

        for (var i = 0; i < endpoint.Columns.Count; i++)
        {
            Assert.Equal(endpoint.Columns[i].Name, table.Columns[i].Name);
            Assert.Equal(Norm(endpoint.Columns[i].SqlType), table.Columns[i].SqlType);
        }

        Assert.Equal(endpoint.KeyIndexes.Select(i => endpoint.Columns[i].Name), table.PrimaryKey);
    }

    // ---- procedures (003) ----------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Endpoints))]
    public void StageProcedureTakesTheTokenTheTvpAndTheSweepHorizon(string name)
    {
        var t = Endpoint(name).StagedTable;
        var p = SqlText.ProcedureParameters(ProcSql, t.StageProcedure);

        Assert.Equal(new[] { StagedScopeWriter.LoadTokenParameter, "@Records", t.StaleStageHoursParameter }, p.Select(x => x.Name));
        Assert.Equal("UNIQUEIDENTIFIER", p[0].SqlType);
        Assert.Equal(t.TableValuedParameterType.ToUpperInvariant(), p[1].SqlType);
        Assert.True(p[1].ReadOnly, "@Records must be READONLY.");
        Assert.Equal("INT", p[2].SqlType);
        Assert.Contains("AS StagedRows", SqlText.ProcedureBody(ProcSql, t.StageProcedure), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [MemberData(nameof(Endpoints))]
    public void DiscardProcedureTakesOnlyTheToken(string name)
    {
        var t = Endpoint(name).StagedTable;
        var p = SqlText.ProcedureParameters(ProcSql, t.DiscardProcedure);

        Assert.Single(p);
        Assert.Equal(StagedScopeWriter.LoadTokenParameter, p[0].Name);
        Assert.Equal("UNIQUEIDENTIFIER", p[0].SqlType);
    }

    private static StagedScopeApplyRequest SampleRequest(GaslyticsEndpoint endpoint) => endpoint.Kind switch
    {
        GaslyticsEndpointKind.PipelineFlows => GaslyticsScope.FlowsThr(new DateTime(2026, 9, 17), new DateTime(2026, 11, 17))
            .ApplyRequest(0.01m, null),
        GaslyticsEndpointKind.MarketBalances => GaslyticsScope.Balances(new DateTime(2025, 11, 12), null, "Daily", 431)
            .ApplyRequest(0.01m, null),
        _ => GaslyticsScope.Forecast().ApplyRequest(0.01m, new DateTime(2026, 12, 16))
    };

    /// <summary>
    /// Every parameter the writer sends exists in 003 with the same type, and every 003 parameter
    /// without a default is sent. Parameters bind by NAME, so a typo silently binds nothing; a
    /// missing required one fails every apply.
    /// </summary>
    [Theory]
    [MemberData(nameof(Endpoints))]
    public void ApplyProcedureParametersMatchWhatTheWriterSends(string name)
    {
        var endpoint = Endpoint(name);
        var t = endpoint.StagedTable;
        var sqlParams = SqlText.ProcedureParameters(ProcSql, t.ApplyProcedure);
        var writer = new StagedScopeWriter(t, string.Empty, null, NullLogger.Instance);

        using var cmd = writer.CreateApplyCommand(new SqlConnection(), Guid.NewGuid(), 7, SampleRequest(endpoint));
        var sent = cmd.Parameters.Cast<SqlParameter>().ToList();

        Assert.Equal(t.ApplyProcedure, cmd.CommandText);
        Assert.Equal(CommandType.StoredProcedure, cmd.CommandType);

        Assert.Equal(sqlParams.Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal),
                     sent.Select(p => p.ParameterName).OrderBy(n => n, StringComparer.Ordinal));

        foreach (var p in sent)
        {
            var declared = sqlParams.Single(s => s.Name == p.ParameterName).SqlType;
            Assert.True(TypeMatches(p, declared), $"{t.ApplyProcedure} {p.ParameterName}: 003 says {declared}, the writer sends {p.SqlDbType} size {p.Size} ({p.Precision},{p.Scale}).");
        }
    }

    private static bool TypeMatches(SqlParameter p, string declared) => p.SqlDbType switch
    {
        SqlDbType.UniqueIdentifier => declared == "UNIQUEIDENTIFIER",
        SqlDbType.Date => declared == "DATE",
        SqlDbType.Int => declared == "INT",
        SqlDbType.Bit => declared == "BIT",
        SqlDbType.Decimal => declared == $"DECIMAL({p.Precision},{p.Scale})",
        SqlDbType.NVarChar => declared == $"NVARCHAR({p.Size})",
        _ => false
    };

    [Theory]
    [InlineData("pipeline-flows", "@FlowDateFrom,@FlowDateTo,@DateFrequency,@LocationTypeCode")]
    [InlineData("market-balances-data", "@FlowDateFrom,@FlowDateTo,@DateFrequency")]
    [InlineData("modeled-demand-forecast", "@ForecastDate")]
    public void ApplyScopeParametersAreTheDesignedOnes(string name, string scope)
    {
        var p = SqlText.ProcedureParameters(ProcSql, Endpoint(name).StagedTable.ApplyProcedure).Select(x => x.Name).ToList();
        var expected = new List<string> { "@LoadToken" };
        expected.AddRange(scope.Split(','));
        expected.AddRange(new[] { "@ExpectedRows", "@MaxDeleteFraction", "@ShrinkExempt" });
        Assert.Equal(expected, p);
        Assert.Equal(scope.Split(','), SampleRequest(Endpoint(name)).ScopeParameters.Select(s => s.Name));
    }

    /// <summary>The writer classifies by number; the procs must raise exactly those numbers, and return the result shape it reads.</summary>
    [Theory]
    [MemberData(nameof(Endpoints))]
    public void ApplyProcedureRaisesTheMappedErrorNumbersAndReturnsTheCounts(string name)
    {
        var t = Endpoint(name).StagedTable;
        var body = SqlText.ProcedureBody(ProcSql, t.ApplyProcedure);
        var n = t.ErrorNumbers;

        foreach (var number in new[] { n.InvalidParameters, n.ExpectedRowsMismatch, n.OutOfScope, n.ShrinkGuard, n.ApplyLockTimeout })
            Assert.Contains($"THROW {number},", body, StringComparison.Ordinal);

        Assert.Equal((51600, 51601, 51602, 51603, 51604),
            (n.InvalidParameters, n.ExpectedRowsMismatch, n.OutOfScope, n.ShrinkGuard, n.ApplyLockTimeout));

        foreach (var column in new[] { "AS Inserted", "AS Updated", "AS Tombstoned" })
            Assert.Contains(column, body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ObjectNamesFollowTheConventionAndAreDistinct()
    {
        foreach (var e in GaslyticsDescriptors.All)
        {
            var t = e.StagedTable;
            Assert.Equal($"arm.{e.Table}", t.Name);
            Assert.Equal($"arm.usp_Stage_{e.Table}", t.StageProcedure);
            Assert.Equal($"arm.usp_Apply_{e.Table}", t.ApplyProcedure);
            Assert.Equal($"arm.usp_Discard_{e.Table}Stage", t.DiscardProcedure);
            Assert.Equal($"arm.{e.Table}_Type", t.TableValuedParameterType);
        }

        Assert.Equal(3, GaslyticsDescriptors.All.Select(e => e.StagedTable.ApplyProcedure).Distinct().Count());
        Assert.Equal(3, GaslyticsDescriptors.All.Select(e => e.StagedTable.StageProcedure).Distinct().Count());
    }

    [Fact]
    public void EveryScriptStartsWithUseGaslytics()
    {
        foreach (var path in new[] { RepoPaths.TvpScript, RepoPaths.ProceduresScript })
        {
            var lines = File.ReadAllLines(path);
            Assert.Equal("USE [Gaslytics];", lines[0].TrimStart('﻿').Trim());
            Assert.Equal("GO", lines[1].Trim());
        }
    }
}
