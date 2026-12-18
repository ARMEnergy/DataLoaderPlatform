using System.Data;
using DataLoader.Core.Sinks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataLoader.Eurostat.Tests;

/// <summary>
/// The TVP and procedure contract gate (design §8.3, §12 "the TVP contract against 002"). A TVP binds BY
/// POSITION, so a DataTable that disagrees with <c>CREATE TYPE</c> on order or type writes values into the
/// wrong columns with no error. The apply binds BY NAME, so a misspelt parameter fails only at run time.
/// Every test here parses the REAL scripts under sql/Eurostat and compares them with what the C# builds.
/// </summary>
public class EurostatSqlContractTests
{
    public static TheoryData<string> Datasets()
    {
        var data = new TheoryData<string>();
        foreach (var d in EurostatDescriptors.All) data.Add(d.Code);
        return data;
    }

    private static EurostatDatasetDescriptor D(string code) => EurostatDescriptors.Find(code)!;

    /// <summary>The SQL type each TVP column must have, by its position in the descriptor.</summary>
    private static string ExpectedSqlType(EurostatDatasetDescriptor d, int i) =>
        i < d.NonTimeDimensionCount ? "VARCHAR(20)" : (i - d.NonTimeDimensionCount) switch
        {
            0 => "DATE",
            1 => "DECIMAL(19,6)",
            2 => "VARCHAR(10)",
            3 => "VARCHAR(4)",
            _ => throw new InvalidOperationException()
        };

    private static Type ClrFor(string sqlType) => sqlType switch
    {
        _ when sqlType.StartsWith("VARCHAR", StringComparison.Ordinal) || sqlType.StartsWith("NVARCHAR", StringComparison.Ordinal) => typeof(string),
        "DATE" => typeof(DateTime),
        _ when sqlType.StartsWith("DECIMAL", StringComparison.Ordinal) => typeof(decimal),
        "INT" => typeof(int),
        _ => throw new NotSupportedException(sqlType)
    };

    // ---- 002: cell TVPs ---------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Datasets))]
    public void Cell_tvp_matches_the_descriptor_by_name_order_type_and_nullability(string code)
    {
        var d = D(code);
        var sql = SqlScript.ParseType(SqlScript.Types, d.TableValuedParameterType);

        Assert.Equal(d.NonTimeDimensionCount + 4, sql.Count);
        Assert.Equal(d.Columns.Select(c => c.Name), sql.Select(c => c.Name));
        for (var i = 0; i < sql.Count; i++)
        {
            Assert.True(ExpectedSqlType(d, i) == sql[i].SqlType, $"{code} column {i} {sql[i].Name}: 002 says {sql[i].SqlType}");
            Assert.True(ClrFor(sql[i].SqlType) == d.Columns[i].ClrType, $"{code} column {i} {sql[i].Name}: CLR {d.Columns[i].ClrType}");
            // Key columns (codes + Period) are NOT NULL; ObsValue/ObsFlag/ConfStatus are NULL (status-only cells, U2).
            Assert.True((i <= d.PeriodOrdinal) == sql[i].NotNull, $"{code} column {i} {sql[i].Name}: NOT NULL={sql[i].NotNull}");
        }
    }

    [Theory]
    [MemberData(nameof(Datasets))]
    public void Dimension_columns_are_the_cube_order_with_period_and_measures_last(string code)
    {
        var d = D(code);
        var expected = d.DimensionColumns.Concat(new[] { "Period", "ObsValue", "ObsFlag", "ConfStatus" });
        Assert.Equal(expected, SqlScript.ParseType(SqlScript.Types, d.TableValuedParameterType).Select(c => c.Name));
        Assert.Equal(EurostatDatasetDescriptor.FreqDimension, d.DimensionIds[0]);
        Assert.Equal(EurostatDatasetDescriptor.TimeDimension, d.DimensionIds[^1]);
    }

    /// <summary>The object that crosses the wire: the shared writer's DataTable for this table definition.</summary>
    [Theory]
    [MemberData(nameof(Datasets))]
    public void The_writers_DataTable_matches_002_by_name_order_and_clr_type(string code)
    {
        var d = D(code);
        var sql = SqlScript.ParseType(SqlScript.Types, d.TableValuedParameterType);
        var writer = new StagedScopeWriter(d.StagedTable, "Server=unit-test;", null, NullLogger.Instance);

        using var table = writer.BuildDataTable(Array.Empty<object?[]>());

        Assert.Equal(sql.Select(c => c.Name), table.Columns.Cast<DataColumn>().Select(c => c.ColumnName));
        Assert.Equal(sql.Select(c => ClrFor(c.SqlType)), table.Columns.Cast<DataColumn>().Select(c => c.DataType));
    }

    /// <summary>A row the row builder produced (valued and status-only) loads into that DataTable value for value.</summary>
    [Theory]
    [MemberData(nameof(Datasets))]
    public async Task Built_rows_load_into_the_writers_DataTable(string code)
    {
        var d = D(code);
        var body = new JsonStat(d);
        body.Status[0] = "p";
        body.Values.Remove(1);
        body.Status[1] = "|C";
        var writer = await Read(body);
        var rows = writer.Session.Rows;

        using var table = new StagedScopeWriter(d.StagedTable, "Server=unit-test;", null, NullLogger.Instance).BuildDataTable(rows);

        Assert.Equal(rows.Count, table.Rows.Count);
        for (var r = 0; r < rows.Count; r++)
            for (var i = 0; i < rows[r].Length; i++)
                Assert.Equal(rows[r][i] ?? DBNull.Value, table.Rows[r][i]);
        Assert.Contains(rows, row => row[d.PeriodOrdinal + 1] is null && (string?)row[d.PeriodOrdinal + 3] == "C");
    }

    [Theory]
    [MemberData(nameof(Datasets))]
    public void Cell_tvp_never_carries_audit_or_identity_columns(string code)
    {
        var forbidden = new[]
        {
            "ReleaseUpdatedAt", "WithdrawnReason", "IsDeleted", "ModifiedAtUtc", "CreatedAtUtc", "LoadToken", "StagedAt",
            "Id", "RecordDate", "API_Log_Id", "TimeYear", "TimeMonth", "Value"
        };
        var d = D(code);
        var sql = SqlScript.ParseType(SqlScript.Types, d.TableValuedParameterType);
        foreach (var f in forbidden)
        {
            Assert.DoesNotContain(sql, c => c.Name.Equals(f, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(d.Columns, c => c.Name.Equals(f, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void Script_002_declares_exactly_the_seven_types()
    {
        var expected = EurostatDescriptors.All.Select(d => d.TableValuedParameterType)
            .Append("arm.DimensionCode_Type").Append("arm.StatusLabel_Type")
            .OrderBy(n => n, StringComparer.Ordinal);
        Assert.Equal(expected, SqlScript.DeclaredTypeNames(SqlScript.Types).OrderBy(n => n, StringComparer.Ordinal));
    }

    // ---- 002: label TVPs and the widths the C# enforces ---------------------------------------------

    [Fact]
    public void Label_tvps_match_002_including_widths()
    {
        var codes = SqlScript.ParseType(SqlScript.Types, "arm.DimensionCode_Type");
        Assert.Equal(new[] { "DimensionId", "Code", "LabelEn", "Position" }, codes.Select(c => c.Name));
        Assert.Equal(new[] { "VARCHAR(20)", $"VARCHAR({EurostatReleaseLayout.MaxCodeLength})",
                             $"NVARCHAR({EurostatReleaseLayout.MaxLabelLength})", "INT" }, codes.Select(c => c.SqlType));
        Assert.All(codes, c => Assert.True(c.NotNull));
        Assert.Equal(codes.Select(c => ClrFor(c.SqlType)),
            EurostatReleaseLayout.NewCodesTable().Columns.Cast<DataColumn>().Select(c => c.DataType));
        Assert.Equal(codes.Select(c => c.Name),
            EurostatReleaseLayout.NewCodesTable().Columns.Cast<DataColumn>().Select(c => c.ColumnName));

        var labels = SqlScript.ParseType(SqlScript.Types, "arm.StatusLabel_Type");
        Assert.Equal(new[] { "Status", "LabelEn" }, labels.Select(c => c.Name));
        Assert.Equal(new[] { $"VARCHAR({EurostatReleaseLayout.MaxStatusKeyLength})", $"NVARCHAR({EurostatReleaseLayout.MaxStatusLabelLength})" },
            labels.Select(c => c.SqlType));
        Assert.Equal(labels.Select(c => c.Name),
            EurostatReleaseLayout.NewStatusLabelsTable().Columns.Cast<DataColumn>().Select(c => c.ColumnName));

        // The longest dimension id the descriptors pass fits DimensionId.
        Assert.True(EurostatDescriptors.All.SelectMany(d => d.DimensionIds).Max(id => id.Length) <= 20);
    }

    [Fact]
    public void The_C_sharp_field_limits_equal_the_SQL_widths()
    {
        var gasm = SqlScript.ParseType(SqlScript.Types, "arm.nrg_cb_gasm_Type").ToDictionary(c => c.Name);
        Assert.Equal($"VARCHAR({EurostatReleaseLayout.MaxCodeLength})", gasm["Geo"].SqlType);
        Assert.Equal($"VARCHAR({EurostatReleaseLayout.MaxFlagLength})", gasm["ObsFlag"].SqlType);
        Assert.Equal($"VARCHAR({EurostatReleaseLayout.MaxConfStatusLength})", gasm["ConfStatus"].SqlType);

        // Mako's label columns are NVARCHAR(150) (design §13a item 1): arm must not accept a longer label.
        Assert.Equal(150, EurostatReleaseLayout.MaxLabelLength);
    }

    // ---- 001: tables ------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Datasets))]
    public void The_arm_table_leads_with_the_tvp_columns_and_keys_on_codes_plus_period_in_cube_order(string code)
    {
        var d = D(code);
        var tvp = SqlScript.ParseType(SqlScript.Types, d.TableValuedParameterType);
        var table = SqlScript.ParseTable(SqlScript.Database, d.TableName);

        for (var i = 0; i < tvp.Count; i++)
        {
            Assert.Equal(tvp[i].Name, table.Columns[i].Name);
            Assert.Equal(tvp[i].SqlType, table.Columns[i].SqlType);
        }

        Assert.Equal(d.DimensionColumns.Append("Period"), table.PrimaryKey);
        foreach (var audit in new[] { "ReleaseUpdatedAt", "WithdrawnReason", "IsDeleted", "ModifiedAtUtc", "CreatedAtUtc" })
            Assert.Contains(table.Columns, c => c.Name == audit);
    }

    [Theory]
    [MemberData(nameof(Datasets))]
    public void The_stage_table_is_the_token_plus_the_tvp_and_rejects_a_duplicate_cell(string code)
    {
        var d = D(code);
        var tvp = SqlScript.ParseType(SqlScript.Types, d.TableValuedParameterType);
        var stage = SqlScript.ParseTable(SqlScript.Database, $"{d.TableName}_Stage");

        Assert.Equal(new[] { "LoadToken" }.Concat(tvp.Select(c => c.Name)).Append("StagedAt"), stage.Columns.Select(c => c.Name));
        Assert.Equal("UNIQUEIDENTIFIER", stage.Columns[0].SqlType);
        Assert.Equal(new[] { "LoadToken" }.Concat(d.DimensionColumns).Append("Period"), stage.PrimaryKey);
    }

    [Fact]
    public void Dataset_table_has_the_token_columns_the_state_reader_reads()
    {
        var table = SqlScript.ParseTable(SqlScript.Database, "arm.Dataset");
        var columns = table.Columns.ToDictionary(c => c.Name);
        Assert.Equal(new[] { "DatasetCode" }, table.PrimaryKey);
        Assert.StartsWith("DATETIMEOFFSET", columns["UpdateData"].SqlType);
        Assert.StartsWith("DATETIMEOFFSET", columns["UpdateStructure"].SqlType);
    }

    // ---- 003: procedures ------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Datasets))]
    public void Stage_procedure_takes_the_token_the_tvp_and_the_sweep_horizon(string code)
    {
        var t = D(code).StagedTable;
        var p = SqlScript.ProcedureParameters(SqlScript.Procedures, t.StageProcedure);

        Assert.Equal(new[] { StagedScopeWriter.LoadTokenParameter, "@Records", t.StaleStageHoursParameter }, p.Select(x => x.Name));
        Assert.Equal("UNIQUEIDENTIFIER", p[0].SqlType);
        Assert.Equal(t.TableValuedParameterType.ToUpperInvariant(), p[1].SqlType);
        Assert.True(p[1].ReadOnly);
        Assert.Equal("INT", p[2].SqlType);
        Assert.Contains("AS StagedRows", SqlScript.ProcedureBody(SqlScript.Procedures, t.StageProcedure), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [MemberData(nameof(Datasets))]
    public void Discard_procedure_takes_only_the_token(string code)
    {
        var t = D(code).StagedTable;
        var p = SqlScript.ProcedureParameters(SqlScript.Procedures, t.DiscardProcedure);
        Assert.Equal(new[] { StagedScopeWriter.LoadTokenParameter }, p.Select(x => x.Name));
        Assert.Equal("UNIQUEIDENTIFIER", p[0].SqlType);
    }

    /// <summary>
    /// The REAL apply command (the shared writer's <c>CreateApplyCommand</c> over the reader's request, no
    /// connection opened) against 003's parameter list: every name sent is declared with a matching type,
    /// every parameter without a default is sent, and the only one left to its default is
    /// <c>@MaxCellWithdrawFraction</c> (NULL → the cell cap falls back to <c>@MaxDeleteFraction</c>).
    /// </summary>
    [Theory]
    [MemberData(nameof(Datasets))]
    public async Task Apply_command_binds_by_name_to_003(string code)
    {
        var d = D(code);
        var writer = await Read(new JsonStat(d));
        var request = writer.Session.ApplyRequest!;
        var declared = SqlScript.ProcedureParameters(SqlScript.Procedures, d.ApplyProcedure).ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);

        using var cmd = new StagedScopeWriter(d.StagedTable, "Server=unit-test;", null, NullLogger.Instance)
            .CreateApplyCommand(new SqlConnection("Server=unit-test;"), Guid.NewGuid(), writer.Session.StagedRows, request);

        Assert.Equal(d.ApplyProcedure, cmd.CommandText);
        var sent = cmd.Parameters.Cast<SqlParameter>().ToList();
        Assert.Equal(sent.Count, sent.Select(p => p.ParameterName).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        foreach (var p in sent)
        {
            Assert.True(declared.TryGetValue(p.ParameterName, out var sql), $"{d.ApplyProcedure} declares no {p.ParameterName}");
            AssertTypeMatches(p, sql);
        }

        foreach (var required in declared.Values.Where(p => !p.HasDefault))
            Assert.Contains(sent, p => p.ParameterName.Equals(required.Name, StringComparison.OrdinalIgnoreCase));

        var defaulted = declared.Keys.Except(sent.Select(p => p.ParameterName), StringComparer.OrdinalIgnoreCase).ToList();
        Assert.Equal(new[] { "@MaxCellWithdrawFraction" }, defaulted);
        Assert.Equal("NULL", declared["@MaxCellWithdrawFraction"].Default);
    }

    private static void AssertTypeMatches(SqlParameter p, SqlScript.Parameter sql)
    {
        var expected = p.SqlDbType switch
        {
            SqlDbType.UniqueIdentifier => "UNIQUEIDENTIFIER",
            SqlDbType.Int => "INT",
            SqlDbType.Bit => "BIT",
            SqlDbType.Date => "DATE",
            SqlDbType.DateTimeOffset => "DATETIMEOFFSET(0)",
            SqlDbType.Decimal => $"DECIMAL({p.Precision},{p.Scale})",
            SqlDbType.VarChar => $"VARCHAR({p.Size})",
            SqlDbType.NVarChar => $"NVARCHAR({p.Size})",
            SqlDbType.Structured => p.ParameterName switch
            {
                "@Codes" => "ARM.DIMENSIONCODE_TYPE",
                "@StatusLabels" => "ARM.STATUSLABEL_TYPE",
                _ => "?"
            },
            _ => $"unmapped {p.SqlDbType}"
        };
        Assert.True(expected == sql.SqlType, $"{p.ParameterName}: C# sends {expected}, 003 declares {sql.SqlType}");
        if (p.SqlDbType == SqlDbType.Structured) Assert.True(sql.ReadOnly, $"{p.ParameterName} must be READONLY");
    }

    /// <summary>The cell cap is @MaxDeleteFraction unless @MaxCellWithdrawFraction is given (it never is), in every apply.</summary>
    [Theory]
    [MemberData(nameof(Datasets))]
    public void Apply_falls_back_to_MaxDeleteFraction_for_the_cell_cap_and_refuses_ShrinkExempt(string code)
    {
        var body = SqlScript.ProcedureBody(SqlScript.Procedures, D(code).ApplyProcedure);
        Assert.Matches(@"SET\s+@CellCap\s*=\s*ISNULL\(\s*@MaxCellWithdrawFraction\s*,\s*@MaxDeleteFraction\s*\)", body);
        Assert.Matches(@"ISNULL\(\s*@ShrinkExempt\s*,\s*0\s*\)\s*<>\s*0", body);
        Assert.Contains("THROW 51603", body);
        Assert.Contains("THROW 51605", body);
        Assert.Matches(@"AS\s+Inserted\s*,\s*@Updated\s+AS\s+Updated\s*,\s*@Tombstoned\s+AS\s+Tombstoned", body);
    }

    [Theory]
    [MemberData(nameof(Datasets))]
    public void Apply_assertion_lists_exactly_the_descriptors_non_time_dimensions(string code)
    {
        var d = D(code);
        var body = SqlScript.ProcedureBody(SqlScript.Procedures, d.ApplyProcedure);
        var dims = d.DimensionIds.Take(d.NonTimeDimensionCount).Select(id => $"('{id}')");
        Assert.Contains("VALUES " + string.Join(", ", dims), body);
        Assert.Contains($"'{d.DimensionOrder}'", body);
    }

    [Fact]
    public void Error_numbers_map_as_003_documents()
    {
        var writer = new StagedScopeWriter(EurostatDescriptors.CbGasm.StagedTable, "Server=unit-test;", null, NullLogger.Instance);
        Assert.Equal(StagedScopeFailureKind.InvalidParameters, writer.Classify(51600));
        Assert.Equal(StagedScopeFailureKind.ExpectedRowsMismatch, writer.Classify(51601));
        Assert.Equal(StagedScopeFailureKind.OutOfScope, writer.Classify(51602));
        Assert.Equal(StagedScopeFailureKind.ShrinkGuard, writer.Classify(51603));
        Assert.Equal(StagedScopeFailureKind.ApplyLockTimeout, writer.Classify(51604));
        Assert.Null(writer.Classify(51605));   // Eurostat's own: a plain SqlException, discarded
    }

    [Fact]
    public void Validator_command_binds_to_usp_ValidateLoad_with_a_bounded_but_generous_timeout()
    {
        var settings = TestSupport.Settings(s => s.ValidationCommandTimeoutSeconds = 30);
        using var cmd = new EurostatLoadValidator(settings, new FakeDatasetState(), NullLogger.Instance)
            .CreateCommand(new SqlConnection("Server=unit-test;"));

        Assert.Equal("arm.usp_ValidateLoad", cmd.CommandText);
        Assert.True(cmd.CommandTimeout >= 300, "the Criterion rule: never the 30 s default");
        var declared = SqlScript.ProcedureParameters(SqlScript.Procedures, "arm.usp_ValidateLoad").Select(p => p.Name);
        Assert.Equal(declared, cmd.Parameters.Cast<SqlParameter>().Select(p => p.ParameterName));
    }

    // ---- scripts as a whole -------------------------------------------------------------------------

    [Fact]
    public void Every_Eurostat_script_starts_with_its_USE_database()
    {
        foreach (var file in Directory.EnumerateFiles(TestSupport.SqlDirectory, "*.sql", SearchOption.AllDirectories))
        {
            var lines = File.ReadAllLines(file);
            Assert.True(lines.Length > 2, file);
            Assert.Matches(@"^USE \[(Eurostat|master|Mako)\];$", lines[0].TrimStart('﻿'));
            Assert.Equal("GO", lines[1].Trim());
        }
    }

    [Fact]
    public void The_drop_script_drops_arm_objects_only()
    {
        var code = SqlScript.StripComments(SqlScript.Read("999_DropEurostatObjects.sql"));
        var drops = System.Text.RegularExpressions.Regex.Matches(code, @"\bDROP\s+(TABLE|TYPE|PROCEDURE|VIEW|FUNCTION)\s+(IF\s+EXISTS\s+)?(?<o>[\w\.\[\]]+)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        Assert.NotEmpty(drops);
        Assert.All(drops, m => Assert.StartsWith("arm.", m.Groups["o"].Value.Replace("[", string.Empty).Replace("]", string.Empty)));
    }

    // ---- helpers ------------------------------------------------------------------------------------

    private static async Task<FakeScopeWriter> Read(JsonStat body)
    {
        var rig = ReaderRig.For(body);
        await rig.ReadAsync();
        return rig.Writer;
    }
}
