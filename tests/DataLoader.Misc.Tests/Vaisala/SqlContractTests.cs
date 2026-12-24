using System.Data;
using System.Text.RegularExpressions;
using DataLoader.Misc.Vaisala;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataLoader.Misc.Tests.Vaisala;

/// <summary>
/// tvp-contract-check. A TVP binds BY POSITION, so a DataTable and a <c>CREATE TYPE</c> that disagree on
/// order or type write every row into the wrong columns without an error. These tests PARSE THE REAL
/// sql/Vaisala files and compare them with the DataTable each sink builds and with design §2's literal
/// lists, so drift on any side fails the build.
/// </summary>
public sealed class SqlContractTests
{
    private static string Load(string file) => TvpParser.StripComments(File.ReadAllText(RepoPaths.Sql(file)));

    private static readonly Lazy<string> Schema = new(() => Load("001_CreateVaisalaSchema.sql"));
    private static readonly Lazy<string> Tvp = new(() => Load("002_CreateVaisalaTvpTypes.sql"));
    private static readonly Lazy<string> Procs = new(() => Load("003_CreateVaisalaProcedures.sql"));
    private static readonly Lazy<string> Drop = new(() => Load("999_DropVaisalaObjects.sql"));

    private const string Dto = "DATETIMEOFFSET(0)";
    private const string F = "FLOAT";

    private static (string, string, bool, Type)[] Times() => new[]
    {
        ("CreationTime", Dto, true, typeof(DateTimeOffset)),
        ("InitializationTime", Dto, true, typeof(DateTimeOffset)),
        ("HourEndingAt", Dto, true, typeof(DateTimeOffset)),
    };

    private static IEnumerable<(string, string, bool, Type)> Floats(params string[] names) => names.Select(n => (n, F, false, typeof(double)));

    /// <summary>Design §2.1 / §2.2 literal lists: (name, SQL type, NOT NULL, CLR type), in TVP order.</summary>
    private static readonly Dictionary<string, (VaisalaApiDescriptor D, string[] Key, (string Name, string Sql, bool NotNull, Type Clr)[] Contract, Func<VaisalaForecastSqlSinkBase> Sink)> All = new()
    {
        ["3tier"] = (VaisalaApis.ThreeTier, new[] { "Project", "CreationTime", "HourEndingAt" },
            new[] { ("Project", "NVARCHAR(100)", true, typeof(string)) }.Concat(Times())
                .Concat(Floats("PowerMW", "PowerP5MW", "PowerP10MW", "PowerP50MW", "PowerP90MW", "PowerP95MW", "PowerCapacityMW",
                    "RelativePower", "GlobalTiltedIrradianceWm2", "AirTemperatureC", "AirPressurePa", "WindSpeedMps", "WindDirectionDeg", "PrecipitationM"))
                .ToArray(),
            () => new Vaisala3TierBlendSqlSink(new Vaisala3TierSettings(), NullLogger<Vaisala3TierBlendSqlSink>.Instance)),
        ["xweather"] = (VaisalaApis.Xweather, new[] { "ProjectId", "CreationTime", "HourEndingAt" },
            new[] { ("ProjectId", "UNIQUEIDENTIFIER", true, typeof(Guid)), ("ProjectName", "NVARCHAR(100)", true, typeof(string)) }.Concat(Times())
                .Concat(Floats("PowerMW", "PowerCapacityMW", "RelativePower", "AirTemperatureC", "AirPressurePa", "WindSpeedMps", "WindDirectionDeg", "PrecipitationM"))
                .Append(("PrecipitationType", "TINYINT", false, typeof(byte)))
                .ToArray(),
            () => new VaisalaXweatherSqlSink(new VaisalaXweatherSettings(), NullLogger<VaisalaXweatherSqlSink>.Instance)),
    };

    public static IEnumerable<object[]> Sinks() => All.Keys.Select(k => new object[] { k });

    /// <summary>The SQL→CLR mapping SqlClient's DataTable TVP binding uses for these types.</summary>
    private static Type ClrFor(string sqlType)
    {
        var t = sqlType.ToUpperInvariant().Replace(" ", "");
        if (t.StartsWith("DATETIMEOFFSET")) return typeof(DateTimeOffset);
        if (t.StartsWith("NVARCHAR") || t.StartsWith("VARCHAR")) return typeof(string);
        if (t == "UNIQUEIDENTIFIER") return typeof(Guid);
        if (t == "FLOAT") return typeof(double);
        if (t == "TINYINT") return typeof(byte);
        throw new InvalidOperationException($"unmapped SQL type {sqlType}");
    }

    private static DataTable EmptyTable(string which) => All[which].Sink().BuildTableForTests(Array.Empty<VaisalaForecastRow>());

    [Theory]
    [MemberData(nameof(Sinks))]
    public void DataTable_matches_the_parsed_002_TVP_by_name_order_type_and_nullability(string which)
    {
        var sql = TvpParser.Parse(Tvp.Value, All[which].D.TvpType);
        var table = EmptyTable(which);

        Assert.NotEmpty(sql);
        Assert.Equal(sql.Count, table.Columns.Count);
        for (var i = 0; i < sql.Count; i++)
        {
            var col = table.Columns[i];
            Assert.Equal(sql[i].Name, col.ColumnName);              // NAME + ORDER
            Assert.Equal(ClrFor(sql[i].SqlType), col.DataType);     // TYPE
            Assert.Equal(!sql[i].NotNull, col.AllowDBNull);         // NULLABILITY
        }
    }

    [Theory]
    [MemberData(nameof(Sinks))]
    public void Parsed_TVP_and_DataTable_equal_the_design_literal_list(string which)
    {
        var sql = TvpParser.Parse(Tvp.Value, All[which].D.TvpType);
        var contract = All[which].Contract;

        Assert.Equal(contract.Select(c => (c.Name, c.Sql.Replace(" ", ""), c.NotNull)),
            sql.Select(c => (c.Name, c.SqlType.Replace(" ", "").ToUpperInvariant(), c.NotNull)));
        Assert.Equal(contract.Select(c => (c.Name, c.Clr, !c.NotNull)),
            EmptyTable(which).Columns.Cast<DataColumn>().Select(c => (c.ColumnName, c.DataType, c.AllowDBNull)));
    }

    [Theory]
    [MemberData(nameof(Sinks))]
    public void Descriptor_variables_are_the_measure_columns_in_order(string which)
    {
        var (d, _, contract, _) = All[which];
        var keyWidth = contract.Length - d.Variables.Count;
        Assert.Equal(contract.Skip(keyWidth).Select(c => c.Name), d.Variables.Select(v => v.Column));
    }

    [Theory]
    [MemberData(nameof(Sinks))]
    public void The_TVP_carries_the_table_key(string which)
    {
        Assert.Equal(All[which].Key, TvpParser.TypePrimaryKey(Tvp.Value, All[which].D.TvpType));
    }

    [Fact]
    public void Exactly_the_two_Vaisala_types_are_declared()
    {
        Assert.Equal(All.Values.Select(v => v.D.TvpType), TvpParser.DeclaredTypeNames(Tvp.Value));
    }

    [Theory]
    [MemberData(nameof(Sinks))]
    public void Table_columns_are_the_TVP_columns_then_the_two_audit_columns(string which)
    {
        var (d, key, _, _) = All[which];
        var tableCols = TvpParser.ParseTable(Schema.Value, d.Table);
        var tvpCols = TvpParser.Parse(Tvp.Value, d.TvpType);

        Assert.Equal(tvpCols.Count + 2, tableCols.Count);
        Assert.Equal(tvpCols, tableCols.Take(tvpCols.Count));
        Assert.Equal(new[] { "CreatedAtUtc", "ModifiedAtUtc" }, tableCols.Skip(tvpCols.Count).Select(c => c.Name));
        Assert.DoesNotContain(tvpCols, c => c.Name is "CreatedAtUtc" or "ModifiedAtUtc");

        var flat = Regex.Replace(Schema.Value, @"\s+", " ");
        var stem = d.Table["vaisala.".Length..];
        Assert.Contains($"CONSTRAINT PK_{stem} PRIMARY KEY CLUSTERED ({string.Join(", ", key)})", flat);
    }

    [Theory]
    [MemberData(nameof(Sinks))]
    public void Proc_INSERT_and_VALUES_lists_follow_the_TVP_order(string which)
    {
        var d = All[which].D;
        var body = TvpParser.ProcedureBody(Procs.Value, d.StoredProcedure);
        var names = TvpParser.Parse(Tvp.Value, d.TvpType).Select(c => c.Name).ToList();

        var insert = Regex.Match(body, @"INSERT\s*\((?<cols>[^)]*)\)\s*VALUES\s*\((?<vals>[^)]*)\)", RegexOptions.IgnoreCase);
        Assert.True(insert.Success);
        Assert.Equal(names, insert.Groups["cols"].Value.Split(',').Select(s => s.Trim()));
        Assert.Equal(names.Select(n => "s." + n), insert.Groups["vals"].Value.Split(',').Select(s => s.Trim()));
        Assert.Contains("SELECT CAST(@@ROWCOUNT AS INT) AS RecordsProcessed", Regex.Replace(body, @"\s+", " "));
    }

    [Theory]
    [MemberData(nameof(Sinks))]
    public void Sinks_target_the_procs_and_types_the_SQL_declares(string which)
    {
        var d = All[which].D;
        Assert.Matches(new Regex($@"CREATE OR ALTER PROCEDURE {Regex.Escape(d.StoredProcedure)}\s+@Records {Regex.Escape(d.TvpType)} READONLY"),
            Regex.Replace(Procs.Value, @"[ \t]+", " "));

        var sink = All[which].Sink();
        const System.Reflection.BindingFlags np = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        Assert.Equal(d.StoredProcedure, typeof(VaisalaForecastSqlSinkBase).GetProperty("StoredProcedureName", np)!.GetValue(sink));
        Assert.Equal(d.TvpType, typeof(VaisalaForecastSqlSinkBase).GetProperty("TableValuedParameterType", np)!.GetValue(sink));
    }

    [Theory]
    [InlineData("001_CreateVaisalaSchema.sql")]
    [InlineData("002_CreateVaisalaTvpTypes.sql")]
    [InlineData("003_CreateVaisalaProcedures.sql")]
    [InlineData("999_DropVaisalaObjects.sql")]
    public void Every_script_starts_with_USE_Misc_then_GO(string file)
    {
        // Raw text: nothing may precede the USE, not even a comment.
        Assert.Matches(new Regex(@"^USE\s+\[Misc\];\r?\nGO\r?\n"), File.ReadAllText(RepoPaths.Sql(file)).TrimStart('﻿'));
    }

    [Fact]
    public void The_drop_script_touches_only_vaisala_objects()
    {
        var drops = Regex.Matches(Drop.Value, @"\bDROP\s+(?<kind>PROCEDURE|TYPE|TABLE|VIEW|FUNCTION|SCHEMA|INDEX)\s+(IF\s+EXISTS\s+)?(?<name>[^\s;'(]+)", RegexOptions.IgnoreCase);
        Assert.NotEmpty(drops);
        Assert.All(drops, m =>
        {
            var name = m.Groups["name"].Value.Replace("[", "").Replace("]", "");
            Assert.True(name.StartsWith("vaisala.", StringComparison.OrdinalIgnoreCase) || name.Equals("vaisala", StringComparison.OrdinalIgnoreCase),
                $"999 drops {m.Value}");
        });
        Assert.DoesNotMatch(new Regex(@"\b(dbo|miso)\s*\.", RegexOptions.IgnoreCase), Drop.Value);
    }

    [Fact]
    public void Rows_land_in_the_right_columns()
    {
        var creation = Samples.T("2026-12-22T12:34:40-06:00");
        var init = Samples.T("2026-12-22T06:00:00-06:00");
        var hour = Samples.T("2026-12-22T15:00:00-06:00");

        var threeTierValues = Enumerable.Range(0, 14).Select(i => i == 4 ? (double?)null : i + 0.25).ToArray();
        var threeTier = All["3tier"].Sink().BuildTableForTests(new[]
        {
            new VaisalaForecastRow { ProjectName = "Aktina Solar", CreationTime = creation, InitializationTime = init, HourEndingAt = hour, Values = threeTierValues },
        }).Rows[0];
        Assert.Equal(new object[] { "Aktina Solar", creation, init, hour }
            .Concat(threeTierValues.Select(v => v is null ? (object)DBNull.Value : v.Value)), threeTier.ItemArray);

        var xValues = new double?[] { 100.5, 184, 0.5, 21.25, 98000, 7.5, 180, 0.0001, 3 };
        var x = All["xweather"].Sink().BuildTableForTests(new[]
        {
            new VaisalaForecastRow { ProjectName = "Lockett Wind", ProjectId = Samples.Lockett, CreationTime = creation, InitializationTime = init, HourEndingAt = hour, Values = xValues },
        }).Rows[0];
        Assert.Equal(new object[] { Samples.Lockett, "Lockett Wind", creation, init, hour, 100.5, 184d, 0.5, 21.25, 98000d, 7.5, 180d, 0.0001, (byte)3 }, x.ItemArray);
    }

    [Fact]
    public void A_row_whose_width_differs_from_the_TVP_is_refused()
    {
        var row = new VaisalaForecastRow
        {
            ProjectName = "Aktina Solar", CreationTime = default, InitializationTime = default, HourEndingAt = default, Values = new double?[9],
        };
        Assert.Throws<InvalidOperationException>(() => All["3tier"].Sink().BuildTableForTests(new[] { row }));
    }

    [Fact]
    public void Batches_hold_at_most_ten_runs_and_never_split_a_run()
    {
        var rows = Enumerable.Range(0, 23).SelectMany(r => Enumerable.Range(0, 5).Select(i => new VaisalaForecastRow
        {
            ProjectName = "p",
            CreationTime = Samples.T("2026-12-22T23:00:00-06:00").AddMinutes(-r),
            InitializationTime = default,
            HourEndingAt = Samples.T("2026-12-23T00:00:00-06:00").AddHours(i),
            Values = new double?[14],
        })).ToList();

        var batches = VaisalaRunBatchingSink.Batches(rows).ToList();
        Assert.Equal(new[] { 50, 50, 15 }, batches.Select(b => b.Count));
        Assert.Equal(rows.Count, batches.Sum(b => b.Count));
        var runsPerBatch = batches.Select(b => b.Select(r => r.CreationTime).ToHashSet()).ToList();
        Assert.All(runsPerBatch, s => Assert.InRange(s.Count, 1, 10));
        Assert.Empty(runsPerBatch[0].Intersect(runsPerBatch[1]));
    }
}
