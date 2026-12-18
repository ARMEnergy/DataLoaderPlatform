using System.Data;
using System.Text.RegularExpressions;
using DataLoader.Core.Sinks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataLoader.Eurostat.Tests;

/// <summary>
/// CODER sanity checks: the TVP contract against sql/Eurostat/002 (NAME + ORDER + TYPE), the shipped
/// settings, and the key formats. CODE_TESTER owns and extends the suite.
/// </summary>
public class EurostatContractTests
{
    private static readonly Regex TypeBlock = new(
        @"CREATE\s+TYPE\s+arm\.(?<name>\w+)\s+AS\s+TABLE\s*\((?<body>.*?)\);", RegexOptions.Singleline | RegexOptions.IgnoreCase);

    private static readonly Regex ColumnLine = new(
        @"^\s*(?<col>\w+)\s+(?<type>[A-Z]+)(\([^)]*\))?\s+(NOT\s+)?NULL", RegexOptions.IgnoreCase);

    private static Dictionary<string, List<(string Name, string SqlType)>> TvpTypes()
    {
        var script = File.ReadAllText(TestSupport.TvpScript);
        var result = new Dictionary<string, List<(string, string)>>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in TypeBlock.Matches(script))
        {
            var columns = new List<(string, string)>();
            foreach (var line in m.Groups["body"].Value.Split('\n'))
            {
                var c = ColumnLine.Match(line);
                if (c.Success) columns.Add((c.Groups["col"].Value, c.Groups["type"].Value.ToUpperInvariant()));
            }
            result[m.Groups["name"].Value] = columns;
        }
        return result;
    }

    private static Type ClrFor(string sqlType) => sqlType switch
    {
        "VARCHAR" or "NVARCHAR" => typeof(string),
        "DATE" => typeof(DateTime),
        "DECIMAL" => typeof(decimal),
        "INT" => typeof(int),
        _ => throw new InvalidOperationException($"unmapped SQL type {sqlType}")
    };

    [Fact]
    public void Every_cell_TVP_matches_its_descriptor_by_name_order_and_type()
    {
        var types = TvpTypes();
        foreach (var dataset in EurostatDescriptors.All)
        {
            Assert.True(types.TryGetValue($"{dataset.Code}_Type", out var sql), $"{dataset.Code}_Type missing from 002");
            var columns = dataset.Columns;
            Assert.Equal(sql!.Select(c => c.Name), columns.Select(c => c.Name));
            Assert.Equal(sql.Select(c => ClrFor(c.SqlType)), columns.Select(c => c.ClrType));

            // The writer's DataTable is the one actually bound.
            var writer = new StagedScopeWriter(dataset.StagedTable, "Server=x;", null, NullLogger.Instance);
            var table = writer.BuildDataTable(Array.Empty<object?[]>());
            Assert.Equal(columns.Select(c => c.Name), table.Columns.Cast<DataColumn>().Select(c => c.ColumnName));
        }
    }

    [Fact]
    public void Label_TVPs_match_002()
    {
        var types = TvpTypes();
        AssertTable(types["DimensionCode_Type"], EurostatReleaseLayout.NewCodesTable());
        AssertTable(types["StatusLabel_Type"], EurostatReleaseLayout.NewStatusLabelsTable());

        static void AssertTable(List<(string Name, string SqlType)> sql, DataTable table)
        {
            Assert.Equal(sql.Select(c => c.Name), table.Columns.Cast<DataColumn>().Select(c => c.ColumnName));
            Assert.Equal(sql.Select(c => ClrFor(c.SqlType)), table.Columns.Cast<DataColumn>().Select(c => c.DataType));
        }
    }

    [Fact]
    public void Descriptors_are_consistent_and_in_run_order()
    {
        EurostatDescriptors.Validate();
        Assert.Equal(new[] { "nrg_chdd_m", "nrg_cb_gasm", "nrg_cb_pem", "nrg_ti_gasm", "nrg_te_gasm" },
            EurostatDescriptors.All.Select(d => d.Code));
        Assert.Equal("arm.usp_Discard_nrg_cb_gasmStage", EurostatDescriptors.CbGasm.DiscardProcedure);
    }

    [Fact]
    public void Shipped_settings_bind_validate_and_sit_in_the_platform_lists()
    {
        var config = new ConfigurationBuilder().AddJsonFile(TestSupport.AppSettings).Build();
        var settings = new EurostatSettings();
        config.GetSection("Loaders:Eurostat").Bind(settings);

        Assert.Empty(settings.Validate());
        Assert.Equal(5, settings.EnabledDatasets.Count);          // not doubled by the binder
        Assert.Empty(settings.AllowOlderReleaseFor);
        Assert.Equal(DayOfWeek.Saturday, settings.AuditDay);
        Assert.True(settings.UnitBudgetSeconds < settings.WorkUnitTimeoutSeconds,
            $"unit budget {settings.UnitBudgetSeconds}s >= WorkUnitTimeoutSeconds {settings.WorkUnitTimeoutSeconds}s");

        // Deployed 2026-12-18 with the release (design §11): enabled, watched at 13 h, run deadline 120 min.
        Assert.Contains("Eurostat", config.GetSection("Platform:EnabledLoaders").Get<string[]>() ?? []);
        Assert.Equal(13, config.GetValue<int>("Platform:Watchdog:Loaders:Eurostat:MaxGapHours"));
        Assert.Equal(120, config.GetValue<int>("Platform:RunDeadlineMinutes:Eurostat"));
    }

    [Fact]
    public void Audit_turns_off_with_a_null_day()
    {
        Assert.Null(TestSupport.Settings(s => s.AuditDayOfWeek = null).AuditDay);
        Assert.Null(TestSupport.Settings(s => s.AuditDayOfWeek = "").AuditDay);
        Assert.NotEmpty(TestSupport.Settings(s => s.AuditDayOfWeek = "Caturday").Validate());
    }

    [Fact]
    public void Keys_are_byte_for_byte_the_design()
    {
        var token = new EurostatReleaseToken(
            DateTimeOffset.Parse("2026-12-16T11:00:00+01:00"), DateTimeOffset.Parse("2026-12-15T23:00:00+01:00"));
        Assert.Equal("nrg_cb_gasm;data=20261216100000;struct=20261215220000;epoch=1",
            EurostatWorkUnitProvider.ReleaseKey("nrg_cb_gasm", token, 1));
        Assert.Equal("nrg_cb_gasm;data=20261216100000;struct=20261215220000;epoch=1;audit=20261219",
            EurostatWorkUnitProvider.AuditKey("nrg_cb_gasm", token, 1, new DateTime(2026, 12, 19)));
        Assert.Equal("nrg_cb_gasm;data=20261216100000;struct=none;epoch=2",
            EurostatWorkUnitProvider.ReleaseKey("nrg_cb_gasm", token with { UpdateStructure = null }, 2));

        var run = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");
        Assert.Equal("nrg_ti_gasm;probe=failed;run=0f8fad5bd9cb469fa16570867728950e",
            EurostatWorkUnitProvider.ProbeFailedKey("nrg_ti_gasm", run));
    }

    [Theory]
    [InlineData("2026-12-19T12:20:00Z", false, true)]   // Saturday 06:20 CST
    [InlineData("2026-12-19T12:20:00Z", true, false)]   // on-demand: never an audit
    [InlineData("2026-12-19T11:20:00Z", false, false)]  // Saturday 05:20 CST
    [InlineData("2026-12-18T12:20:00Z", false, false)]  // Friday
    public void Audit_gate_follows_the_slot_clock_in_Central(string slotUtc, bool onDemand, bool audit)
    {
        var provider = new EurostatWorkUnitProvider(TestSupport.Settings());
        var clock = new EurostatRunClock(Guid.NewGuid(), DateTime.Parse(slotUtc).ToUniversalTime(), onDemand);
        Assert.Equal(audit, provider.AuditDate(clock) is not null);
    }

    [Fact]
    public void Provider_builds_one_unit_per_dataset_and_a_failed_probe_unit()
    {
        var settings = TestSupport.Settings();
        var probes = EurostatDescriptors.All.Select(d =>
            d == EurostatDescriptors.TiGasm
                ? EurostatProbeResult.Failed(d.Code, "boom")
                : EurostatDataflowParser.Parse(d.Code, TestSupport.Fixture($"dataflow/{d.Code}.xml"))).ToList();

        var run = Guid.NewGuid();
        var units = new EurostatWorkUnitProvider(settings)
            .Build(probes, new EurostatRunClock(run, new DateTime(2026, 12, 16, 22, 20, 0, DateTimeKind.Utc), false), null);

        Assert.Equal(5, units.Count);
        Assert.Equal(5, units.Select(u => u.Dataset.Code).Distinct().Count());
        Assert.Equal(EurostatUnitKind.ProbeFailed, units.Single(u => u.Dataset == EurostatDescriptors.TiGasm).Kind);
        Assert.Equal("nrg_chdd_m;data=20260508090000;struct=20260420210000;epoch=1", units[0].Key);
        Assert.All(units.Where(u => u.Kind == EurostatUnitKind.Release), u => Assert.Equal("Release", u.LoadKind));
    }
}
