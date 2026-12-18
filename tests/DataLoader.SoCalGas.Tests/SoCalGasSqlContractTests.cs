using System.Data;
using System.Text.RegularExpressions;
using DataLoader.Core.Sinks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataLoader.SoCalGas.Tests;

/// <summary>
/// The SQL contract (design §7.4, §8; <c>sql/SoCalGas/001</c>, <c>002</c>, <c>003</c>). Core's writer binds a TVP BY
/// POSITION, so each <see cref="StagedScopeTable"/> must match its <c>CREATE TYPE</c> by NAME + ORDER + TYPE. The apply
/// parameters are checked against what the REAL Core writer sends for each reader's REAL request (built from saved
/// vendor bodies), so a renamed scope parameter fails here instead of on the server.
/// </summary>
public class SoCalGasSqlContractTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTime Day = Kit.D("2026-12-16");
    private static readonly DateTime Morning = new(2026, 12, 16, 8, 7, 0);

    public static TheoryData<string, int> Tables => new()
    {
        { "arm.DailyOpsValue_Type", 6 },
        { "arm.LedgerCell_Type", 9 }
    };

    private static StagedScopeTable TableFor(string type) =>
        new[] { SoCalGasDescriptors.DailyOpsTable, SoCalGasDescriptors.LedgerTable }.Single(t => t.TableValuedParameterType == type);

    private static Type ClrFor(string sqlType) => sqlType switch
    {
        "DATE" => typeof(DateTime),
        "TINYINT" => typeof(byte),
        _ when sqlType.StartsWith("DECIMAL(", StringComparison.Ordinal) => typeof(decimal),
        _ when sqlType.StartsWith("VARCHAR(", StringComparison.Ordinal) || sqlType.StartsWith("NVARCHAR(", StringComparison.Ordinal)
                                                                         || sqlType.StartsWith("CHAR(", StringComparison.Ordinal) => typeof(string),
        _ => throw new InvalidOperationException($"no CLR mapping for {sqlType}")
    };

    // ---- 002: the TVP types --------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Tables))]
    public void Each_TVP_matches_its_descriptor_by_name_order_and_type(string type, int count)
    {
        var sql = SqlScript.ParseType(SqlScript.Types, type);
        var csharp = TableFor(type).Columns;

        Assert.Equal(count, sql.Count);
        Assert.Equal(count, csharp.Count);
        Assert.Equal(sql.Select(c => c.Name), csharp.Select(c => c.Name));
        for (var i = 0; i < count; i++)
            Assert.True(ClrFor(sql[i].SqlType) == csharp[i].ClrType, $"{type} column {i} {sql[i].Name}: SQL {sql[i].SqlType} vs C# {csharp[i].ClrType.Name}");
    }

    [Fact]
    public void The_TVP_column_lists_are_exactly_the_design_lists()
    {
        Assert.Equal(new[] { "EstimateDate", "RowId", "ColumnRole", "ColumnDate", "Value", "DisplayText" },
            SoCalGasDescriptors.DailyOpsTable.Columns.Select(c => c.Name));
        Assert.Equal(new[] { "Kind", "FlowDate", "PointNo", "EventId", "FirmCapacity", "AvailableFirmCapacity", "CapacityReduction", "EventReduction", "Description" },
            SoCalGasDescriptors.LedgerTable.Columns.Select(c => c.Name));
    }

    [Theory]
    [MemberData(nameof(Tables))]
    public void No_TVP_carries_a_column_SQL_owns(string type, int _)
    {
        string[] forbidden = { "LoadToken", "StagedAt", "VersionSeq", "ValidFrom", "ValidTo", "IsClamped", "IsDeleted", "ModifiedAtUtc", "CreatedAtUtc", "Id" };
        foreach (var name in forbidden)
        {
            Assert.DoesNotContain(SqlScript.ParseType(SqlScript.Types, type), c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(TableFor(type).Columns, c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void Widths_scales_and_key_nullability_match_the_builders()
    {
        var ops = SqlScript.ParseType(SqlScript.Types, "arm.DailyOpsValue_Type").ToDictionary(c => c.Name);
        Assert.Equal($"VARCHAR({SoCalGasDescriptors.RowIdMaxLength})", ops["RowId"].SqlType);
        Assert.Equal("CHAR(4)", ops["ColumnRole"].SqlType);
        Assert.All(SoCalGasDescriptors.Roles, r => Assert.True(r.Role.Length <= 4));
        Assert.Equal($"DECIMAL({SoCalGasDescriptors.ValuePrecision},{SoCalGasDescriptors.ValueScale})", ops["Value"].SqlType);
        Assert.Equal($"NVARCHAR({SoCalGasDescriptors.DisplayTextMaxLength})", ops["DisplayText"].SqlType);
        foreach (var key in new[] { "EstimateDate", "RowId", "ColumnRole", "ColumnDate" }) Assert.True(ops[key].NotNull, key);
        Assert.False(ops["Value"].NotNull);
        Assert.False(ops["DisplayText"].NotNull);
        Assert.All(SoCalGasDescriptors.Rows, r => Assert.True(r.RowId.Length <= SoCalGasDescriptors.RowIdMaxLength));

        var ledger = SqlScript.ParseType(SqlScript.Types, "arm.LedgerCell_Type").ToDictionary(c => c.Name);
        Assert.Equal("CHAR(1)", ledger["Kind"].SqlType);
        Assert.Equal($"VARCHAR({SoCalGasDescriptors.EventIdMaxLength})", ledger["EventId"].SqlType);
        Assert.Equal($"NVARCHAR({SoCalGasDescriptors.DescriptionMaxLength})", ledger["Description"].SqlType);
        foreach (var v in new[] { "FirmCapacity", "AvailableFirmCapacity", "CapacityReduction", "EventReduction" })
        {
            Assert.Equal("DECIMAL(19,3)", ledger[v].SqlType);
            Assert.False(ledger[v].NotNull, v);
        }
        foreach (var key in new[] { "Kind", "FlowDate", "PointNo", "EventId" }) Assert.True(ledger[key].NotNull, key);
    }

    [Fact]
    public void Every_script_starts_with_its_database_and_002_declares_exactly_the_two_types()
    {
        foreach (var file in new[] { "002_CreateSoCalGasTvpTypes.sql", "003_CreateSoCalGasProcedures.sql" })
        {
            var lines = SqlScript.Read(file).Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
            Assert.Equal("USE [SoCalGas];", lines[0].TrimStart('﻿'));
            Assert.Equal("GO", lines[1]);
        }
        var first = SqlScript.Database.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        Assert.Equal("USE [master];", first[0].TrimStart('﻿'));   // the database-creating script
        Assert.Equal("GO", first[1]);
        Assert.Equal(new[] { "arm.DailyOpsValue_Type", "arm.LedgerCell_Type" }, SqlScript.DeclaredTypeNames(SqlScript.Types));
    }

    // ---- 003: stage, discard, apply -----------------------------------------------------------------------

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
    public void Every_procedure_a_descriptor_or_a_seam_names_exists_in_003()
    {
        var procs = SqlScript.ProcedureNames(SqlScript.Procedures);
        Assert.Equal("arm.usp_Apply_DailyOpsValue", SoCalGasDescriptors.DailyOpsTable.ApplyProcedure);
        Assert.Equal("arm.usp_Apply_LedgerCell", SoCalGasDescriptors.LedgerTable.ApplyProcedure);
        foreach (var t in new[] { SoCalGasDescriptors.DailyOpsTable, SoCalGasDescriptors.LedgerTable })
            foreach (var name in new[] { t.StageProcedure, t.ApplyProcedure, t.DiscardProcedure })
                Assert.Contains(name, procs);
        foreach (var name in new[] { "arm.usp_GetVendorFloor", "arm.usp_SetVendorFloor", "arm.usp_ValidateLoad", "arm.usp_ValidateIntegrity", "arm.usp_RestampForMako" })
            Assert.Contains(name, procs);
    }

    /// <summary>The apply command the REAL Core writer builds for a captured request (no connection is opened).</summary>
    private static void AssertBindsToProcedure(StagedScopeTable table, StagedScopeApplyRequest request, int expectedRows)
    {
        var writer = new StagedScopeWriter(table, "Server=unit-test-no-such-host;Database=SoCalGas;Integrated Security=SSPI;",
            new StagedScopeWriterOptions(), NullLogger.Instance);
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
    public async Task The_Daily_Operations_apply_request_binds_to_usp_Apply_DailyOpsValue()
    {
        var rig = new Rig();
        rig.Http.Route(Urls.Ops(Day), () => Res.Html(Kit.Fixture("ops/final_2026-12-16.html.gz")));

        await rig.OpsReader().ReadAsync(Rig.OpsUnit(SoCalGasUnitKind.OpsLive, Day), rig.Run(Morning), Ct);

        var session = rig.Writers.Ops.Session;
        AssertBindsToProcedure(SoCalGasDescriptors.DailyOpsTable, session.ApplyRequest!, session.StagedRows);

        var declared = SqlScript.ProcedureParameters(SqlScript.Procedures, "arm.usp_Apply_DailyOpsValue").Select(p => p.Name);
        Assert.Equal(new[] { "@LoadToken", "@EstimateDate", "@SeenAt", "@SeenBy", "@ContentHash", "@LastUpdatedText", "@LastUpdatedAt",
            "@ExpectedRows", "@MaxDeleteFraction", "@ShrinkExempt" }, declared);
        Assert.DoesNotContain("@RunId", declared);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_ledger_apply_request_binds_to_usp_Apply_LedgerCell_with_the_optional_RunId_and_ShrinkExempt(bool allowEmpty)
    {
        var rig = new Rig(s => s.AllowEmptyLedger = allowEmpty);
        rig.Http.Route(Urls.Ledger(Day, Day), () => Res.Ledger(Kit.Fixture(Kit.LedgerFile(Day, Day))));

        await rig.LedgerReader().ReadAsync(Rig.LedgerUnit(SoCalGasUnitKind.MaintWindow, Day, Day), rig.Run(Morning), Ct);

        var session = rig.Writers.Ledger.Session;
        AssertBindsToProcedure(SoCalGasDescriptors.LedgerTable, session.ApplyRequest!, session.StagedRows);

        var declared = SqlScript.ProcedureParameters(SqlScript.Procedures, "arm.usp_Apply_LedgerCell").ToDictionary(p => p.Name);
        Assert.True(declared["@RunId"].HasDefault);                          // optional: NULL when not sent
        Assert.Equal("NULL", declared["@RunId"].Default);
        Assert.Equal("UNIQUEIDENTIFIER", declared["@RunId"].SqlType);
        Assert.Equal("0", declared["@ShrinkExempt"].Default);

        var writer = new StagedScopeWriter(SoCalGasDescriptors.LedgerTable, "Server=x;", null, NullLogger.Instance);
        using var cmd = writer.CreateApplyCommand(new SqlConnection(), Guid.NewGuid(), session.StagedRows, session.ApplyRequest!);
        Assert.Equal(allowEmpty, cmd.Parameters["@ShrinkExempt"].Value);   // AllowEmptyLedger -> @ShrinkExempt
        Assert.Equal(Kit.RunId, cmd.Parameters["@RunId"].Value);
        Assert.Equal(session.StagedRows, cmd.Parameters["@ExpectedRows"].Value);
    }

    [Fact]
    public void ShrinkExempt_releases_only_the_ledger_event_guard_and_the_ops_apply_never_deletes()
    {
        var ledger = SqlScript.ProcedureBody(SqlScript.Procedures, "arm.usp_Apply_LedgerCell");
        var ops = SqlScript.ProcedureBody(SqlScript.Procedures, "arm.usp_Apply_DailyOpsValue");

        Assert.Contains("THROW 51603", ledger);
        Assert.Matches(@"IF\s*\(\s*@ShrinkExempt\s*=\s*0\s+AND\s+@EvStaged\s*=\s*0", ledger);    // 1 = release the empty-event guard
        Assert.DoesNotContain("@ShrinkExempt", ops[Regex.Match(ops, @"\bAS\s+BEGIN\b").Index..]); // accepted and ignored
        Assert.DoesNotContain("THROW 51603", ops);
        Assert.Contains("THROW 51605", ops);
        Assert.Contains("THROW 51605", ledger);
        Assert.DoesNotMatch(@"\bDELETE\s+FROM\s+arm\.DailyOpsValue\b(?!_Stage)", ops);
        Assert.Equal(51605, SoCalGasStager.OlderReadErrorNumber);

        var n = StagedScopeErrorNumbers.Default;
        Assert.Equal((51600, 51601, 51602, 51603, 51604), (n.InvalidParameters, n.ExpectedRowsMismatch, n.OutOfScope, n.ShrinkGuard, n.ApplyLockTimeout));
        Assert.Same(StagedScopeErrorNumbers.Default, SoCalGasDescriptors.DailyOpsTable.ErrorNumbers);
        Assert.Same(StagedScopeErrorNumbers.Default, SoCalGasDescriptors.LedgerTable.ErrorNumbers);
    }

    [Fact]
    public async Task Real_rows_of_both_tables_build_a_TVP_DataTable_with_no_NULL_key()
    {
        var rig = new Rig();
        rig.Http.Route(Urls.Ops(Day), () => Res.Html(Kit.Fixture("ops/final_2026-12-16.html.gz")));
        var dec = Kit.D("2014-12-01");
        rig.Http.Route(Urls.Ledger(dec, dec.AddDays(30)), () => Res.Ledger(Kit.Fixture(Kit.LedgerFile(dec, dec.AddDays(30)))));
        await rig.OpsReader().ReadAsync(Rig.OpsUnit(SoCalGasUnitKind.OpsLive, Day), rig.Run(Morning), Ct);
        await rig.LedgerReader().ReadAsync(Rig.LedgerUnit(SoCalGasUnitKind.MaintFill, dec, dec.AddDays(30), 'S'), rig.Run(Morning), Ct);

        foreach (var (table, rows) in new[] { (SoCalGasDescriptors.DailyOpsTable, rig.Writers.Ops.Session.Rows), (SoCalGasDescriptors.LedgerTable, rig.Writers.Ledger.Session.Rows) })
        {
            var dt = new StagedScopeWriter(table, "Server=x;", null, NullLogger.Instance).BuildDataTable(rows);
            var sql = SqlScript.ParseType(SqlScript.Types, table.TableValuedParameterType);
            Assert.Equal(rows.Count, dt.Rows.Count);
            for (var c = 0; c < sql.Count; c++)
            {
                Assert.Equal(sql[c].Name, dt.Columns[c].ColumnName);
                if (!sql[c].NotNull) continue;
                Assert.All(dt.Rows.Cast<DataRow>(), r => Assert.False(r.IsNull(c), $"{table.TableValuedParameterType}.{sql[c].Name} is NULL"));
            }
        }
    }

    [Fact]
    public void The_vendor_floor_procedures_have_the_shape_the_store_uses()
    {
        var set = SqlScript.ProcedureParameters(SqlScript.Procedures, "arm.usp_SetVendorFloor");
        Assert.Equal(new[] { ("@FloorDate", "DATE"), ("@ProbedAt", "DATETIMEOFFSET(0)") }, set.Select(p => (p.Name, p.SqlType)));
        Assert.Empty(SqlScript.ProcedureParameters(SqlScript.Procedures, "arm.usp_GetVendorFloor"));
        var get = SqlScript.ProcedureBody(SqlScript.Procedures, "arm.usp_GetVendorFloor");
        Assert.Contains("FloorDate", get);
        Assert.Contains("ProbedAt", get);
    }

    [Fact]
    public void The_validator_sends_only_parameters_usp_ValidateLoad_declares_with_the_declared_types()
    {
        var declared = SqlScript.ProcedureParameters(SqlScript.Procedures, "arm.usp_ValidateLoad").ToDictionary(p => p.Name);
        var s = Kit.Settings();
        using var cmd = new SoCalGasLoadValidator(s, new ListLogger()).CreateCommand(new SqlConnection(), Kit.Windows(s, Morning));
        foreach (SqlParameter p in cmd.Parameters)
        {
            Assert.True(declared.TryGetValue(p.ParameterName, out var d), p.ParameterName);
            Assert.Equal(d.SqlType == "DATE" ? SqlDbType.Date : SqlDbType.Int, p.SqlDbType);
        }
        Assert.All(declared.Values, d => Assert.True(d.HasDefault, d.Name));
    }

    // ---- 001: the seeds the parser checks against ---------------------------------------------------------

    [Fact]
    public void The_Daily_Operations_seed_in_001_is_the_descriptor_seed()
    {
        var ddl = SqlScript.Database;
        foreach (var r in SoCalGasDescriptors.Rows)
        {
            var label = r.RowId == "cwa_temp" ? null : Regex.Escape(r.Label.Replace("'", "''"));
            var pattern = $@"\(\s*'{Regex.Escape(r.RowId)}',\s*N'{label ?? "[^']*'[^,]*"}'?,\s*'{Regex.Escape(r.Section)}',\s*'{Regex.Escape(r.GroupAttr)}',{(r.RowId == "cwa_temp" ? @"[\s\S]*?" : @"[^\n]*?")}\b{r.SortOrder}\)";
            Assert.True(Regex.IsMatch(ddl, pattern, RegexOptions.Singleline), $"001 has no seed row matching {r.RowId} / {r.Section} / '{r.GroupAttr}' / {r.SortOrder}");
        }
        Assert.Contains("N'Composite Weighted Average Temperature (' + NCHAR(176) + N' F)'", ddl);
        Assert.Equal("Composite Weighted Average Temperature (° F)", SoCalGasDescriptors.FindRow("cwa_temp")!.Label);
    }

    [Fact]
    public void The_maintenance_point_and_column_role_seeds_in_001_are_the_descriptor_seeds()
    {
        var ddl = SqlScript.Database;
        foreach (var p in SoCalGasDescriptors.Points)
        {
            var pattern = $@"\(\s*{p.PointNo},\s*'{p.PointNo:000}',\s*N'{Regex.Escape(p.Label)}',\s*{(p.IsHeader ? 1 : 0)},";
            Assert.True(Regex.IsMatch(ddl, pattern), $"001 has no point row {p.PointNo} '{p.Label}' header={p.IsHeader}");
        }
        foreach (var r in SoCalGasDescriptors.Roles)
            Assert.Matches($@"\('{r.Role}',\s*{r.DayOffset},\s*'{Regex.Escape(r.HeaderLabel)}'\)", ddl);
    }

    // ---- the load-history query selects exactly the keys the provider builds ---------------------------------

    private static bool Like(string value, string pattern) =>
        Regex.IsMatch(value, "^" + Regex.Escape(pattern).Replace("%", ".*").Replace("_", ".") + "$", RegexOptions.Singleline);

    [Theory]
    [InlineData("ops;day=20261206", true)]                                // settled / fill
    [InlineData("maint;m=202611", true)]                                  // settled / fill month
    [InlineData("ops;day=20261216;slot=202612161307", false)]             // live: never a fill key
    [InlineData("ops;day=20261215;run=20261216", false)]                  // hot
    [InlineData("maint;past;run=20261216", false)]
    [InlineData("maint;audit;week=2026-W51;part=1", false)]
    public void The_history_query_keeps_only_the_settled_keys_from_every_day(string key, bool kept)
    {
        var settled = (Like(key, "ops;day=%") && !Like(key, "ops;day=%;%")) || Like(key, "maint;m=%");
        Assert.Equal(kept, settled);
        Assert.Contains("WorkUnitKey LIKE 'ops;day=%' AND WorkUnitKey NOT LIKE 'ops;day=%;%'", SqlSoCalGasLoadHistory.Query);
        Assert.Contains("WorkUnitKey LIKE 'maint;m=%'", SqlSoCalGasLoadHistory.Query);
        Assert.Contains("(WorkUnitKey LIKE 'maint;day=%' OR WorkUnitKey LIKE 'maint;win;%') AND CompletedAtUtc >= @HourStartUtc", SqlSoCalGasLoadHistory.Query);
        Assert.True(Like(SoCalGasWorkUnitProvider.ProbeKey(Day, Morning), "maint;day=%"));
        Assert.True(Like(SoCalGasWorkUnitProvider.WindowKey(Day, null, Kit.RunId), "maint;win;%"));
    }
}
