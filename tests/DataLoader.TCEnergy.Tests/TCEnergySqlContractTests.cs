using System.Data;
using DataLoader.Core.Sinks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataLoader.TCEnergy.Tests;

/// <summary>
/// The SQL contract (design §7.4, §8; <c>sql/TCEnergy/002</c>, <c>003</c>). Core's writer binds a TVP BY
/// POSITION, so each <see cref="StagedScopeTable"/> must match its <c>CREATE TYPE</c> by NAME + ORDER + TYPE.
/// The apply parameters are checked against what the REAL Core writer sends for each reader's REAL request
/// (built from captured vendor bodies), so a renamed scope parameter fails here instead of on the server.
/// </summary>
public class TCEnergySqlContractTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTime Start = new(2026, 12, 16, 11, 5, 0);   // Central; today = 2026-12-16

    public static TheoryData<string, int> Tables => new()
    {
        { "arm.GdsrValue_Type", 8 },
        { "arm.DopValue_Type", 9 },
        { "arm.ChartDay_Type", 27 }
    };

    private static StagedScopeTable TableFor(string type) =>
        new[] { TCEnergyEndpoints.GdsrTable, TCEnergyEndpoints.DopTable, TCEnergyEndpoints.ChartTable }
            .Single(t => t.TableValuedParameterType == type);

    private static Type ClrFor(string sqlType) => sqlType switch
    {
        "DATE" => typeof(DateTime),
        "BIT" => typeof(bool),
        "SMALLINT" => typeof(short),
        "BINARY(32)" => typeof(byte[]),
        _ when sqlType.StartsWith("DECIMAL(", StringComparison.Ordinal) => typeof(decimal),
        _ when sqlType.StartsWith("VARCHAR(", StringComparison.Ordinal) || sqlType.StartsWith("NVARCHAR(", StringComparison.Ordinal) => typeof(string),
        _ => throw new InvalidOperationException($"no CLR mapping for {sqlType}")
    };

    // ---- 002: the TVP types ---------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Tables))]
    public void Each_TVP_matches_its_descriptor_by_name_order_and_type(string type, int count)
    {
        var sql = SqlScript.ParseType(SqlScript.Types, type);
        var csharp = TableFor(type).Columns;

        Assert.Equal(count, sql.Count);
        Assert.Equal(count, csharp.Count);
        Assert.Equal(sql.Select(c => c.Name), csharp.Select(c => c.Name));   // ordinal, positional
        for (var i = 0; i < count; i++)
            Assert.True(ClrFor(sql[i].SqlType) == csharp[i].ClrType,
                $"{type} column {i} {sql[i].Name}: SQL {sql[i].SqlType} vs C# {csharp[i].ClrType.Name}");
    }

    [Fact]
    public void The_TVP_column_lists_are_exactly_the_design_lists()
    {
        Assert.Equal(new[] { "GasDay", "Field", "Volume", "Prorated", "Eight", "VolumeDifference", "ProratedDifference", "EightDifference" },
            TCEnergyEndpoints.GdsrTable.Columns.Select(c => c.Name));
        Assert.Equal(new[] { "ScheduledDate", "ContentHash", "HistoryOrdinal", "Area", "Metric", "RawText", "CanonicalText", "Value", "IsUnrestricted" },
            TCEnergyEndpoints.DopTable.Columns.Select(c => c.Name));
        Assert.Equal("GasDay", TCEnergyEndpoints.ChartTable.Columns[0].Name);
        Assert.Equal(TCEnergyEndpoints.ChartColumns.Select(c => c.TvpColumn), TCEnergyEndpoints.ChartTable.Columns.Select(c => c.Name));
    }

    [Theory]
    [MemberData(nameof(Tables))]
    public void No_TVP_carries_a_column_SQL_owns(string type, int _)
    {
        string[] forbidden = { "IsDeleted", "ModifiedAtUtc", "CreatedAtUtc", "LoadToken", "StagedAt", "StagedAtUtc", "Id" };
        foreach (var name in forbidden)
        {
            Assert.DoesNotContain(SqlScript.ParseType(SqlScript.Types, type), c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(TableFor(type).Columns, c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void Script_002_starts_with_its_database_and_declares_exactly_the_three_types()
    {
        var lines = SqlScript.Types.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        Assert.Equal("USE [TCEnergy];", lines[0].TrimStart('\uFEFF'));
        Assert.Equal("GO", lines[1]);
        Assert.Equal(new[] { "arm.GdsrValue_Type", "arm.DopValue_Type", "arm.ChartDay_Type" }, SqlScript.DeclaredTypeNames(SqlScript.Types));
    }

    [Fact]
    public void Widths_scales_and_key_nullability_match_the_builders()
    {
        var gdsr = SqlScript.ParseType(SqlScript.Types, "arm.GdsrValue_Type").ToDictionary(c => c.Name);
        Assert.Equal($"VARCHAR({TCEnergyEndpoints.GdsrFieldMaxLength})", gdsr["Field"].SqlType);
        foreach (var v in new[] { "Volume", "Prorated", "Eight", "VolumeDifference", "ProratedDifference", "EightDifference" })
        {
            Assert.Equal($"DECIMAL({TCEnergyEndpoints.GdsrPrecision},{TCEnergyEndpoints.GdsrScale})", gdsr[v].SqlType);
            Assert.False(gdsr[v].NotNull, $"{v} must be NULLable: the 8 absent fields are NULL, never 0 (L16-2)");
        }
        Assert.True(gdsr["GasDay"].NotNull && gdsr["Field"].NotNull);
        Assert.All(TCEnergyEndpoints.GdsrFields, f => Assert.True(f.Field.Length <= TCEnergyEndpoints.GdsrFieldMaxLength));

        var dop = SqlScript.ParseType(SqlScript.Types, "arm.DopValue_Type").ToDictionary(c => c.Name);
        Assert.Equal($"DECIMAL({TCEnergyEndpoints.DopPrecision},{TCEnergyEndpoints.DopScale})", dop["Value"].SqlType);
        Assert.Equal($"NVARCHAR({TCEnergyEndpoints.DopTextMaxLength})", dop["RawText"].SqlType);
        Assert.Equal($"NVARCHAR({TCEnergyEndpoints.DopTextMaxLength})", dop["CanonicalText"].SqlType);
        Assert.False(dop["HistoryOrdinal"].NotNull);   // NULL for a JSON version
        Assert.False(dop["Value"].NotNull);
        foreach (var key in new[] { "ScheduledDate", "ContentHash", "Area", "Metric", "RawText", "CanonicalText", "IsUnrestricted" })
            Assert.True(dop[key].NotNull, key);
        Assert.True(TCEnergyEndpoints.DopAreas.Max(a => a.Area.Length) <= int.Parse(dop["Area"].SqlType[8..^1]));
        Assert.True(TCEnergyEndpoints.DopMetrics.Max(m => m.Length) <= int.Parse(dop["Metric"].SqlType[8..^1]));

        var chart = SqlScript.ParseType(SqlScript.Types, "arm.ChartDay_Type").ToDictionary(c => c.Name);
        Assert.True(chart["GasDay"].NotNull);
        foreach (var c in TCEnergyEndpoints.ChartColumns.Skip(1))
        {
            var expected = c.Kind switch
            {
                ChartColumnKind.Decimal19 => $"DECIMAL(19,{TCEnergyEndpoints.ChartScale})",
                ChartColumnKind.Decimal9 => $"DECIMAL(9,{TCEnergyEndpoints.ChartScale})",
                _ => $"NVARCHAR({TCEnergyEndpoints.ChartDescriptionMaxLength})"
            };
            Assert.Equal(expected, chart[c.TvpColumn].SqlType);
            Assert.False(chart[c.TvpColumn].NotNull, $"{c.TvpColumn}: an empty cell is NULL");
            if (c.Kind != ChartColumnKind.Description)
                Assert.Equal(c.Kind == ChartColumnKind.Decimal9 ? 9 : 19, TCEnergyEndpoints.PrecisionOf(c.Kind));
        }
    }

    [Fact]
    public void The_descriptors_validate_and_the_catalog_has_the_design_shape()
    {
        TCEnergyEndpoints.Validate();
        Assert.Equal(24, TCEnergyEndpoints.GdsrFields.Count);
        Assert.Equal(15, TCEnergyEndpoints.GdsrFields.Count(f => f.InEightProrated));
        Assert.Equal("linepackChange", Assert.Single(TCEnergyEndpoints.GdsrFields, f => f.IsPseudo).Field);
        Assert.Equal(24, TCEnergyEndpoints.DopCells.Count);
        Assert.Equal(25, TCEnergyEndpoints.DopHistoryHeader.Count);
        Assert.Equal(new[] { "dop", "gdsr", "chart", "dop-history" }, TCEnergyEndpoints.All.Select(e => e.Name));   // run order (§5.7)
    }

    // ---- 003: stage, discard, apply ---------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Tables))]
    public void Stage_procedures_take_the_token_the_typed_TVP_and_the_sweep_horizon(string type, int _)
    {
        var table = TableFor(type);
        var p = SqlScript.ProcedureParameters(SqlScript.Procedures, table.StageProcedure);

        Assert.Equal(new[] { "@LoadToken", "@Records", "@StaleStageHours" }, p.Select(x => x.Name));
        Assert.Equal("UNIQUEIDENTIFIER", p[0].SqlType);
        Assert.Equal(type.ToUpperInvariant(), p[1].SqlType);
        Assert.True(p[1].ReadOnly);
        Assert.Equal("INT", p[2].SqlType);
        Assert.Equal("@StaleStageHours", table.StaleStageHoursParameter);
    }

    [Theory]
    [MemberData(nameof(Tables))]
    public void Discard_procedures_take_only_the_token(string type, int _)
    {
        var p = SqlScript.ProcedureParameters(SqlScript.Procedures, TableFor(type).DiscardProcedure);
        Assert.Equal("@LoadToken", Assert.Single(p).Name);
    }

    [Fact]
    public void Every_procedure_a_descriptor_names_exists_in_003()
    {
        var procs = SqlScript.ProcedureNames(SqlScript.Procedures);
        foreach (var t in new[] { TCEnergyEndpoints.GdsrTable, TCEnergyEndpoints.DopTable, TCEnergyEndpoints.ChartTable })
            foreach (var name in new[] { t.StageProcedure, t.ApplyProcedure, t.DiscardProcedure })
                Assert.Contains(name, procs);
        Assert.Contains("arm.usp_GetDopLatestEtag", procs);
        Assert.Contains("arm.usp_ValidateLoad", procs);
    }

    /// <summary>The apply command the REAL Core writer builds for a captured request (no connection is opened).</summary>
    private static SqlCommand ApplyCommand(StagedScopeTable table, StagedScopeApplyRequest request, int expectedRows)
    {
        var writer = new StagedScopeWriter(table, "Server=unit-test-no-such-host;Database=TCEnergy;Integrated Security=SSPI;",
            new StagedScopeWriterOptions(), NullLogger.Instance);
        return writer.CreateApplyCommand(new SqlConnection(), Guid.NewGuid(), expectedRows, request);
    }

    private static void AssertBindsToProcedure(StagedScopeTable table, StagedScopeApplyRequest request, int expectedRows)
    {
        using var cmd = ApplyCommand(table, request, expectedRows);
        var declared = SqlScript.ProcedureParameters(SqlScript.Procedures, table.ApplyProcedure).ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        var sent = cmd.Parameters.Cast<SqlParameter>().ToList();

        // Every parameter sent exists, with the declared type and width.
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
                var t when t.StartsWith("VARCHAR(", StringComparison.Ordinal) => (SqlDbType.VarChar, int.Parse(t[8..^1])),
                var t when t.StartsWith("NVARCHAR(", StringComparison.Ordinal) => (SqlDbType.NVarChar, int.Parse(t[9..^1])),
                var t when t.StartsWith("CHAR(", StringComparison.Ordinal) => (SqlDbType.Char, int.Parse(t[5..^1])),
                var t => throw new InvalidOperationException($"unmapped {t}")
            };
            Assert.True(expected.Item1 == p.SqlDbType, $"{table.ApplyProcedure} {p.ParameterName}: declared {d.SqlType}, sent {p.SqlDbType}");
            if (expected.Item2 > 0)
                Assert.True(expected.Item2 == p.Size, $"{table.ApplyProcedure} {p.ParameterName}: declared {d.SqlType}, sent size {p.Size}");
        }

        // Every parameter without a default is sent.
        foreach (var d in declared.Values.Where(d => !d.HasDefault))
            Assert.Contains(sent, p => string.Equals(p.ParameterName, d.Name, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task The_GDSR_apply_request_binds_to_usp_Apply_GdsrValue()
    {
        var rig = new Rig();
        var day = Kit.D("2026-12-14");
        rig.Http.Route(Urls.Gdsr(day), () => Res.Gdsr(day));

        await rig.Gdsr().ReadAsync(Rig.GdsrUnit(TCEnergyUnitKind.GdsrHot, day), rig.Run(Start), Ct);

        var session = rig.Writers.Gdsr.Session;
        Assert.Equal(new[] { "@GasDay", "@AsOf", "@AsOfText", "@ToleranceLastChanged", "@ToleranceLastChangedText" },
            session.ApplyRequest!.ScopeParameters.Select(p => p.Name));
        AssertBindsToProcedure(TCEnergyEndpoints.GdsrTable, session.ApplyRequest, session.StagedRows);
    }

    [Fact]
    public async Task Both_DOP_apply_requests_bind_to_usp_Apply_DopValue()
    {
        var json = new Rig();
        json.Http.Route(Urls.Dop, () => Res.Dop());
        var probe = await json.Probe().ProbeAsync(Ct);
        await json.Dop().ReadJsonAsync(TCEnergyWorkUnitProvider.BuildDop(probe, Kit.RunId)!, json.Run(Start), Ct);
        var j = json.Writers.Dop.Session;
        Assert.Equal(new[] { "@Source", "@ScheduledDate", "@PublishedAt", "@ETag", "@DashGasDay", "@DashMessage" },
            j.ApplyRequest!.ScopeParameters.Select(p => p.Name));
        AssertBindsToProcedure(TCEnergyEndpoints.DopTable, j.ApplyRequest, j.StagedRows);

        var history = new Rig();
        history.Http.Route(Urls.DopHistory, () => Res.History());
        await history.Dop().ReadHistoryAsync(Rig.Unit(TCEnergyEndpoints.DopHistory, TCEnergyUnitKind.DopHistory), history.Run(Start), Ct);
        var h = history.Writers.Dop.Session;
        Assert.Equal(new[] { "@Source", "@WindowFrom", "@WindowTo" }, h.ApplyRequest!.ScopeParameters.Select(p => p.Name));
        AssertBindsToProcedure(TCEnergyEndpoints.DopTable, h.ApplyRequest, h.StagedRows);
    }

    [Fact]
    public async Task The_chart_apply_request_binds_to_usp_Apply_ChartDay()
    {
        var rig = new Rig();
        rig.Http.Route(Urls.Chart, () => Res.Chart());

        await rig.Chart().ReadAsync(Rig.Unit(TCEnergyEndpoints.Chart, TCEnergyUnitKind.Chart), rig.Run(Start), Ct);

        var session = rig.Writers.Chart.Session;
        Assert.Equal(new[] { "@WindowFrom", "@WindowTo", "@RunId" }, session.ApplyRequest!.ScopeParameters.Select(p => p.Name));
        AssertBindsToProcedure(TCEnergyEndpoints.ChartTable, session.ApplyRequest, session.StagedRows);
    }

    [Fact]
    public async Task Real_rows_of_every_table_build_a_TVP_DataTable_with_no_NULL_key()
    {
        var rig = new Rig();
        var day = Kit.D("2026-12-14");
        rig.ServeHealthy();
        var run = rig.Run(Start);
        await rig.Gdsr().ReadAsync(Rig.GdsrUnit(TCEnergyUnitKind.GdsrHot, day), run, Ct);
        var gdsrRows = rig.Writers.Gdsr.Session.Rows;
        await rig.Dop().ReadHistoryAsync(Rig.Unit(TCEnergyEndpoints.DopHistory, TCEnergyUnitKind.DopHistory), run, Ct);
        var dopRows = rig.Writers.Dop.Session.Rows;
        await rig.Chart().ReadAsync(Rig.Unit(TCEnergyEndpoints.Chart, TCEnergyUnitKind.Chart), run, Ct);
        var chartRows = rig.Writers.Chart.Session.Rows;

        foreach (var (table, rows) in new[] { (TCEnergyEndpoints.GdsrTable, gdsrRows), (TCEnergyEndpoints.DopTable, dopRows), (TCEnergyEndpoints.ChartTable, chartRows) })
        {
            var writer = new StagedScopeWriter(table, "Server=x;", null, NullLogger.Instance);
            var dt = writer.BuildDataTable(rows);
            var sqlColumns = SqlScript.ParseType(SqlScript.Types, table.TableValuedParameterType);

            Assert.Equal(rows.Count, dt.Rows.Count);
            for (var c = 0; c < sqlColumns.Count; c++)
            {
                Assert.Equal(sqlColumns[c].Name, dt.Columns[c].ColumnName);
                if (!sqlColumns[c].NotNull) continue;
                Assert.All(dt.Rows.Cast<DataRow>(), r => Assert.False(r.IsNull(c), $"{table.TableValuedParameterType}.{sqlColumns[c].Name} is NULL"));
            }
        }

        Assert.All(dopRows, r => Assert.Equal(32, ((byte[])r[1]!).Length));   // BINARY(32)
    }

    [Fact]
    public void Error_51605_is_the_GDSR_older_version_refusal_and_only_GDSR_and_chart_can_trip_a_guard()
    {
        Assert.Equal(51605, TCEnergyStager.OlderVersionErrorNumber);
        var gdsr = SqlScript.ProcedureBody(SqlScript.Procedures, "arm.usp_Apply_GdsrValue");
        var dop = SqlScript.ProcedureBody(SqlScript.Procedures, "arm.usp_Apply_DopValue");
        var chart = SqlScript.ProcedureBody(SqlScript.Procedures, "arm.usp_Apply_ChartDay");

        Assert.Contains("THROW 51605", gdsr);
        Assert.Contains("THROW 51603", gdsr);
        Assert.Contains("THROW 51603", chart);
        Assert.DoesNotContain("THROW 51603", dop);   // the DOP apply never tombstones (§7.4)
        Assert.DoesNotContain("51605", dop + chart);

        var n = StagedScopeErrorNumbers.Default;
        Assert.Equal((51600, 51601, 51602, 51603, 51604), (n.InvalidParameters, n.ExpectedRowsMismatch, n.OutOfScope, n.ShrinkGuard, n.ApplyLockTimeout));
    }

    [Fact]
    public void The_chart_apply_scopes_its_merge_to_the_window_start()
    {
        var chart = SqlScript.ProcedureBody(SqlScript.Procedures, "arm.usp_Apply_ChartDay");
        Assert.Matches(@"WHERE\s+t\.GasDay\s*>=\s*@WindowFrom", chart);   // rows before WindowFrom are never touched (L25-3)
    }

    [Fact]
    public void The_ETag_procedure_returns_the_column_the_probe_reads()
    {
        Assert.Empty(SqlScript.ProcedureParameters(SqlScript.Procedures, "arm.usp_GetDopLatestEtag"));
        Assert.Contains("LastETag", SqlScript.ProcedureBody(SqlScript.Procedures, "arm.usp_GetDopLatestEtag"));
    }

    [Fact]
    public void The_validator_command_binds_to_usp_ValidateLoad_with_a_bounded_timeout()
    {
        var settings = Kit.Settings();
        var validator = new TCEnergyLoadValidator(settings, NullLogger.Instance);
        using var cmd = validator.CreateCommand(new SqlConnection(), Kit.Windows(settings, new DateTime(2026, 12, 16, 12, 20, 0)));

        var declared = SqlScript.ProcedureParameters(SqlScript.Procedures, "arm.usp_ValidateLoad").Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.All(cmd.Parameters.Cast<SqlParameter>(), p => Assert.Contains(p.ParameterName, declared));
        Assert.True(cmd.CommandTimeout >= 120, "never ADO.NET's 30 s default (the Criterion lesson)");
        Assert.Equal(Kit.D("2026-12-16"), cmd.Parameters["@Today"].Value);
        Assert.Equal(Kit.D("2026-12-07"), cmd.Parameters["@GdsrFrom"].Value);   // the provider's hot band (check 5)
        Assert.Equal(Kit.D("2026-12-14"), cmd.Parameters["@GdsrTo"].Value);
        Assert.Equal(true, cmd.Parameters["@DopDeadlinePassed"].Value);
    }
}
