using System.Data;
using System.Text.RegularExpressions;
using DataLoader.Core.Sinks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataLoader.PGE.Tests;

/// <summary>
/// The SQL contract (design §7.4, §8; <c>sql/PGE/001</c>, <c>002</c>, <c>003</c>): TVPs by NAME + ORDER + TYPE, the
/// stage/apply/discard parameters as the REAL Core writer sends them for the readers' REAL requests, the 47-row seed,
/// and the Mako views that keep every placeholder (actual and forecast) away from Mako.
/// </summary>
public class PgeSqlContractTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTime T = Kit.D("2026-12-16");
    private static readonly DateTime Late = new(2026, 12, 16, 23, 7, 0);

    public static TheoryData<string, int> Tables => new()
    {
        { "arm.ActualValue_Type", 6 },
        { "arm.ForecastValue_Type", 7 }
    };

    private static StagedScopeTable TableFor(string type) =>
        new[] { PgeDescriptors.ActualTable, PgeDescriptors.ForecastTable }.Single(t => t.TableValuedParameterType == type);

    private static Type ClrFor(string sqlType) => sqlType switch
    {
        "DATE" => typeof(DateTime),
        "TINYINT" => typeof(byte),
        "BIT" => typeof(bool),
        _ when sqlType.StartsWith("DECIMAL(", StringComparison.Ordinal) => typeof(decimal),
        _ when sqlType.StartsWith("VARCHAR(", StringComparison.Ordinal) => typeof(string),
        _ => throw new InvalidOperationException($"no CLR mapping for {sqlType}")
    };

    [Theory]
    [MemberData(nameof(Tables))]
    public void Each_TVP_matches_its_descriptor_by_name_order_and_type(string type, int count)
    {
        var sql = SqlScript.ParseType(SqlScript.Types, type);
        var csharp = TableFor(type).Columns;
        Assert.Equal(count, sql.Count);
        Assert.Equal(sql.Select(c => c.Name), csharp.Select(c => c.Name));
        for (var i = 0; i < count; i++)
            Assert.True(ClrFor(sql[i].SqlType) == csharp[i].ClrType, $"{type} column {i} {sql[i].Name}: SQL {sql[i].SqlType} vs C# {csharp[i].ClrType.Name}");
    }

    [Fact]
    public void The_TVP_column_lists_are_exactly_the_design_lists_and_carry_nothing_SQL_owns()
    {
        Assert.Equal(new[] { "Endpoint", "GasDay", "RowOrdinal", "Value", "RawToken", "IsPlaceholder" }, PgeDescriptors.ActualTable.Columns.Select(c => c.Name));
        Assert.Equal(new[] { "Endpoint", "IssueDate", "GasDay", "RowOrdinal", "Value", "RawToken", "IsPlaceholder" }, PgeDescriptors.ForecastTable.Columns.Select(c => c.Name));
        string[] forbidden = { "LoadToken", "StagedAt", "VersionSeq", "IsDeleted", "ModifiedAtUtc", "CreatedAtUtc", "Id" };
        foreach (var t in new[] { PgeDescriptors.ActualTable, PgeDescriptors.ForecastTable })
            Assert.DoesNotContain(t.Columns, c => forbidden.Contains(c.Name, StringComparer.OrdinalIgnoreCase));
        foreach (var type in new[] { "arm.ActualValue_Type", "arm.ForecastValue_Type" })
            Assert.DoesNotContain(SqlScript.ParseType(SqlScript.Types, type), c => forbidden.Contains(c.Name, StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void Widths_scales_and_nullability_match_the_builders()
    {
        foreach (var type in new[] { "arm.ActualValue_Type", "arm.ForecastValue_Type" })
        {
            var c = SqlScript.ParseType(SqlScript.Types, type).ToDictionary(x => x.Name);
            Assert.Equal("VARCHAR(12)", c["Endpoint"].SqlType);
            Assert.Equal($"DECIMAL(19,{PgeDescriptors.ValueScale})", c["Value"].SqlType);
            Assert.Equal($"VARCHAR({PgeDescriptors.RawTokenMaxLength})", c["RawToken"].SqlType);
            Assert.False(c["Value"].NotNull);   // NULL only for N/A
            Assert.All(c.Values.Where(x => x.Name != "Value"), x => Assert.True(x.NotNull, $"{type}.{x.Name}"));
        }
        Assert.All(PgeDescriptors.All, e => Assert.True(e.Name.Length <= 12));
    }

    [Fact]
    public void Every_script_starts_with_its_database()
    {
        foreach (var file in new[] { "002_CreatePGETvpTypes.sql", "003_CreatePGEProcedures.sql" })
        {
            var lines = SqlScript.Read(file).Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
            Assert.Equal("USE [PGE];", lines[0].TrimStart('﻿'));
            Assert.Equal("GO", lines[1]);
        }
        Assert.Equal("USE [master];", SqlScript.Database.Split('\n')[0].TrimEnd('\r').TrimStart('﻿'));
        Assert.Equal(new[] { "arm.ActualValue_Type", "arm.ForecastValue_Type" }, SqlScript.DeclaredTypeNames(SqlScript.Types));
    }

    [Theory]
    [MemberData(nameof(Tables))]
    public void Stage_and_discard_procedures_have_the_P1_shape(string type, int _)
    {
        var table = TableFor(type);
        var stage = SqlScript.ProcedureParameters(SqlScript.Procedures, table.StageProcedure);
        Assert.Equal(new[] { "@LoadToken", "@Records", "@StaleStageHours" }, stage.Select(x => x.Name));
        Assert.Equal(type.ToUpperInvariant(), stage[1].SqlType);
        Assert.True(stage[1].ReadOnly);
        Assert.Equal("@LoadToken", Assert.Single(SqlScript.ProcedureParameters(SqlScript.Procedures, table.DiscardProcedure)).Name);
        Assert.Contains(table.ApplyProcedure, SqlScript.ProcedureNames(SqlScript.Procedures));
    }

    private static void AssertBindsToProcedure(StagedScopeTable table, StagedScopeApplyRequest request, int expectedRows)
    {
        var writer = new StagedScopeWriter(table, "Server=unit-test-no-such-host;Database=PGE;Integrated Security=SSPI;", new StagedScopeWriterOptions(), NullLogger.Instance);
        using var cmd = writer.CreateApplyCommand(new SqlConnection(), Guid.NewGuid(), expectedRows, request);
        var declared = SqlScript.ProcedureParameters(SqlScript.Procedures, table.ApplyProcedure).ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        var sent = cmd.Parameters.Cast<SqlParameter>().ToList();

        foreach (var p in sent)
        {
            Assert.True(declared.TryGetValue(p.ParameterName, out var d), $"{table.ApplyProcedure} has no parameter {p.ParameterName}");
            var expected = d.SqlType switch
            {
                "UNIQUEIDENTIFIER" => (SqlDbType.UniqueIdentifier, 0),
                "DATE" => (SqlDbType.Date, 0),
                "DATETIMEOFFSET(0)" => (SqlDbType.DateTimeOffset, 0),
                "INT" => (SqlDbType.Int, 0),
                "BIT" => (SqlDbType.Bit, 0),
                "DECIMAL(9,6)" => (SqlDbType.Decimal, 0),
                "BINARY(32)" => (SqlDbType.Binary, 32),
                var t when t.StartsWith("VARCHAR(", StringComparison.Ordinal) => (SqlDbType.VarChar, int.Parse(t[8..^1])),
                var t when t.StartsWith("CHAR(", StringComparison.Ordinal) => (SqlDbType.Char, int.Parse(t[5..^1])),
                var t => throw new InvalidOperationException($"unmapped {t}")
            };
            Assert.True(expected.Item1 == p.SqlDbType, $"{table.ApplyProcedure} {p.ParameterName}: declared {d.SqlType}, sent {p.SqlDbType}");
            if (expected.Item2 > 0)
                Assert.True(expected.Item2 == p.Size, $"{table.ApplyProcedure} {p.ParameterName}: declared {d.SqlType}, sent size {p.Size}");
        }

        foreach (var d in declared.Values.Where(d => !d.HasDefault))
            Assert.Contains(sent, p => string.Equals(p.ParameterName, d.Name, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task The_forecast_and_actual_apply_requests_bind_to_their_procedures()
    {
        var rig = new Rig().ServeHealthy();
        rig.Http.Route(Urls.Storage(T, T.AddDays(3)), () => Res.Archive(Body.KeepNewest(Kit.Text(Body.StorageVerify), 4)));
        var reader = rig.Reader();
        await reader.ReadAsync(Rig.Unit(PgeDescriptors.Storage, PgeUnitKind.Forecast, T, T.AddDays(3)), rig.Run(Late), Ct);
        await reader.ReadAsync(Rig.Unit(PgeDescriptors.Storage, PgeUnitKind.Recent, T.AddDays(-3), T.AddDays(-1)), rig.Run(Late), Ct);

        var f = rig.Writers.Forecast.Session;
        AssertBindsToProcedure(PgeDescriptors.ForecastTable, f.ApplyRequest!, f.StagedRows);
        var a = rig.Writers.Actual.Session;
        AssertBindsToProcedure(PgeDescriptors.ActualTable, a.ApplyRequest!, a.StagedRows);

        Assert.Equal(new[] { "@LoadToken", "@Endpoint", "@IssueDate", "@SeenAt", "@Horizon", "@ContentHash", "@PlanNum", "@PlanTimestamp",
            "@PlanTimestampText", "@ValueSource", "@ExpectedRows", "@MaxDeleteFraction", "@ShrinkExempt" },
            SqlScript.ProcedureParameters(SqlScript.Procedures, "arm.usp_Apply_ForecastValue").Select(p => p.Name));
        Assert.Equal(new[] { "@LoadToken", "@Endpoint", "@GasDayFrom", "@GasDayTo", "@ExpectedRows", "@MaxDeleteFraction", "@ShrinkExempt" },
            SqlScript.ProcedureParameters(SqlScript.Procedures, "arm.usp_Apply_ActualValue").Select(p => p.Name));

        // The forecast apply requires Horizon >= IssueDate + 3, exactly 4 gas days, and rejects N/A on a row that forbids it.
        var body = SqlScript.Body(SqlScript.Procedures, "PROCEDURE", "arm.usp_Apply_ForecastValue");
        Assert.Contains("@Horizon < DATEADD(DAY, 3, @IssueDate)", body);
        Assert.Contains("@Staged <> 4 * @Rows", body);
        Assert.Equal(T.AddDays(3), f.Parameter("@Horizon"));
    }

    [Fact]
    public async Task Real_rows_build_a_TVP_DataTable_with_no_NULL_in_a_NOT_NULL_column()
    {
        var rig = new Rig().ServeHealthy();
        rig.Http.Route(Urls.Storage(Kit.D("2014-12-01"), Kit.D("2014-12-31")), () => Res.Fixture("verify/stor_2014-12_31d.txt"));
        rig.Http.Route(Urls.Storage(T, T.AddDays(3)), () => Res.Archive(Body.KeepNewest(Kit.Text(Body.StorageVerify), 4)));
        var reader = rig.Reader();
        await reader.ReadAsync(Rig.Unit(PgeDescriptors.Storage, PgeUnitKind.Fill, Kit.D("2014-12-01"), Kit.D("2014-12-31")), rig.Run(Late), Ct);
        await reader.ReadAsync(Rig.Unit(PgeDescriptors.Storage, PgeUnitKind.Forecast, T, T.AddDays(3)), rig.Run(Late), Ct);

        foreach (var (table, rows) in new[] { (PgeDescriptors.ActualTable, rig.Writers.Actual.Session.Rows), (PgeDescriptors.ForecastTable, rig.Writers.Forecast.Session.Rows) })
        {
            var dt = new StagedScopeWriter(table, "Server=x;", null, NullLogger.Instance).BuildDataTable(rows);
            var sql = SqlScript.ParseType(SqlScript.Types, table.TableValuedParameterType);
            for (var c = 0; c < sql.Count; c++)
            {
                Assert.Equal(sql[c].Name, dt.Columns[c].ColumnName);
                if (sql[c].NotNull)
                    Assert.All(dt.Rows.Cast<DataRow>(), r => Assert.False(r.IsNull(c), $"{table.TableValuedParameterType}.{sql[c].Name}"));
            }
        }
    }

    [Fact]
    public void The_47_row_seed_in_001_is_the_descriptor_seed_field_for_field()
    {
        var rx = new Regex(@"\('(?<ep>storage|supplydemand)',\s*(?<ord>\d+),\s*'(?<sec>[^']*)',\s*N'(?<label>[^']*)',\s*'(?<unit>[^']*)',\s*(?<dec>[01]),\s*(?<na>[01]),\s*'(?<rule>\w+)',\s*(?<fz>[01]),");
        var sql = rx.Matches(SqlScript.Database).Select(m => (
            m.Groups["ep"].Value, byte.Parse(m.Groups["ord"].Value), m.Groups["sec"].Value, m.Groups["label"].Value,
            m.Groups["dec"].Value == "1", m.Groups["na"].Value == "1", m.Groups["rule"].Value, m.Groups["fz"].Value == "1")).ToList();

        Assert.Equal(47, sql.Count);
        Assert.Equal(
            PgeDescriptors.Rows.Select(r => (r.Endpoint, r.Ordinal, r.Section, r.Label, r.AllowsDecimal, r.AllowsNA, r.ActualRule.ToString(), r.ForecastZeroIsPlaceholder)),
            sql);
        PgeDescriptors.Validate();
    }

    [Fact]
    public void Neither_Mako_view_ever_carries_a_placeholder_an_N_A_or_a_tombstone()
    {
        var actual = SqlScript.Body(SqlScript.Procedures, "VIEW", "arm.vw_Mako_Actual");
        Assert.Matches(@"a\.IsPlaceholder\s*=\s*0", actual);
        Assert.Matches(@"a\.Value\s+IS\s+NOT\s+NULL", actual);
        Assert.Matches(@"a\.IsDeleted\s*=\s*0", actual);

        var forecast = SqlScript.Body(SqlScript.Procedures, "VIEW", "arm.vw_Mako_Forecast");
        Assert.Matches(@"f\.IsPlaceholder\s*=\s*0", forecast);
        Assert.Matches(@"f\.Value\s+IS\s+NOT\s+NULL", forecast);
        Assert.Contains("MAX(l.VersionSeq)", forecast);   // the issue day's latest version only
    }

    [Fact]
    public void The_validator_sends_only_parameters_usp_ValidateLoad_declares()
    {
        var declared = SqlScript.ProcedureParameters(SqlScript.Procedures, "arm.usp_ValidateLoad").ToDictionary(p => p.Name);
        var s = Kit.Settings();
        using var cmd = new PgeLoadValidator(s, new ListLogger()).CreateCommand(new SqlConnection(), Kit.Windows(s, Late));
        foreach (SqlParameter p in cmd.Parameters)
        {
            Assert.True(declared.TryGetValue(p.ParameterName, out var d), p.ParameterName);
            Assert.Equal(d.SqlType == "DATE" ? SqlDbType.Date : SqlDbType.Int, p.SqlDbType);
        }
        Assert.All(declared.Values, d => Assert.True(d.HasDefault, d.Name));
    }

    [Theory]
    [InlineData("act;ep=storage;m=201501", true)]
    [InlineData("act;ep=supplydemand;m=202611", true)]
    [InlineData("act;ep=storage;recent;run=2026121613", false)]
    [InlineData("act;ep=storage;hot;run=20261216", false)]
    [InlineData("act;ep=storage;audit;week=2026-W51;part=1", false)]
    [InlineData("fc;ep=storage;issue=20261216;slot=202612161312", false)]
    public void The_history_query_selects_exactly_the_month_keys(string key, bool selected)
    {
        Assert.Contains("WorkUnitKey LIKE 'act;ep=%;m=%'", SqlPgeLoadHistory.Query);
        var like = new Regex("^" + Regex.Escape("act;ep=%;m=%").Replace("%", ".*") + "$");
        Assert.Equal(selected, like.IsMatch(key));
    }

    [Fact]
    public void Error_numbers_are_the_P1_defaults_plus_51605_older_read()
    {
        Assert.Equal(51605, PgeStager.OlderReadErrorNumber);
        Assert.Contains("THROW 51605", SqlScript.Body(SqlScript.Procedures, "PROCEDURE", "arm.usp_Apply_ForecastValue"));
        Assert.Contains("THROW 51603", SqlScript.Body(SqlScript.Procedures, "PROCEDURE", "arm.usp_Apply_ActualValue"));
        Assert.Same(StagedScopeErrorNumbers.Default, PgeDescriptors.ActualTable.ErrorNumbers);
    }
}
