using System.Data;
using DataLoader.Core.Sinks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataLoader.ERCOT.Tests;

/// <summary>
/// §11 settings as shipped, and the TVP contract (tvp-contract-check): every StagedScopeColumn list against
/// <c>sql/ERCOT/002</c> by NAME + ORDER + TYPE + NOT NULL, the writer's DataTable, the apply parameters in 003,
/// and arm widths against Mako's.
/// </summary>
public class ErcotSettingsAndContractTests
{
    private static IConfigurationRoot Shipped() =>
        new ConfigurationBuilder().AddJsonFile(RepoPaths.AppSettings, optional: false).Build();

    private static ErcotSettings Bound()
    {
        var s = new ErcotSettings();
        Shipped().GetSection("Loaders:ERCOT").Bind(s);
        return s;
    }

    [Fact]
    public void ClassDefaults_CorrectionHorizon10_10_AndEveryListEmpty()
    {
        var s = new ErcotSettings();
        Assert.Equal(10, s.DaysBack);
        Assert.Equal(10, s.SettledAfterDays);
        Assert.Empty(s.EnabledReports);
        Assert.Empty(s.CorrectionsEndpoints);
        Assert.Empty(s.FillBlackoutHoursCentral);
        Assert.Empty(s.KnownVendorGaps);
        Assert.Empty(s.FillFrom);
        Assert.Empty(s.FillMaxUnitsPerRun);
        Assert.Empty(s.AllowedExtraFields);
        Assert.Equal("SEE_DB", s.TokenUrl);
        Assert.Equal("SEE_DB", s.SubscriptionKey);
        Assert.Equal(300, s.HttpTimeoutSeconds);
        Assert.Equal(2400, s.WorkUnitTimeoutSeconds);
        Assert.Equal(2, s.MaxConcurrentWorkUnits);
        Assert.Equal(0m, s.MaxDeleteFraction);
    }

    [Fact]
    public void Shipped_ExplicitHorizon_SecretsSeeDb_ListsNotDoubled()
    {
        var s = Bound();
        Assert.NotNull(Shipped().GetSection("Loaders:ERCOT:DaysBack").Value);
        Assert.NotNull(Shipped().GetSection("Loaders:ERCOT:SettledAfterDays").Value);
        Assert.Equal(10, s.DaysBack);
        Assert.Equal(10, s.SettledAfterDays);
        Assert.Equal("SEE_DB", s.TokenUrl);
        Assert.Equal("SEE_DB", s.SubscriptionKey);
        Assert.Equal("Ocp-Apim-Subscription-Key", s.SubscriptionKeyHeader);
        Assert.Equal(300, s.HttpTimeoutSeconds);
        Assert.Equal(12, s.EnabledReports.Count);
        Assert.Equal(ErcotReports.All.Select(r => r.Name).OrderBy(x => x), s.EnabledReports.OrderBy(x => x));
        Assert.Equal(4, s.CorrectionsEndpoints.Count);
        Assert.Equal(new[] { 11, 12, 13 }, s.FillBlackoutHoursCentral);
        Assert.Equal(DayOfWeek.Saturday, s.AuditDayOfWeek);
        Assert.Contains("Database=ERCOT;", s.ConnectionString);
        Assert.Contains("Integrated Security=SSPI", s.ConnectionString);
        Assert.DoesNotContain("Password", s.ConnectionString, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Shipped_FillFloorsAndCaps_PerReport()
    {
        var s = Bound();
        Assert.Equal(new DateTime(2023, 12, 11), s.EffectiveFillFrom(ErcotReports.Asl));
        Assert.Equal(new DateTime(2023, 12, 13), s.EffectiveFillFrom(ErcotReports.DamSpp));
        Assert.Equal(new DateTime(2025, 6, 18), s.EffectiveFillFrom(ErcotReports.DamLmp));
        Assert.Equal(new DateTime(2025, 8, 1), s.EffectiveFillFrom(ErcotReports.Sced));
        Assert.Equal(40, s.EffectiveFillMax(ErcotReports.Wpp));
        Assert.Equal(4, s.EffectiveFillMax(ErcotReports.DamLmp));
        Assert.Equal(4, s.EffectiveFillMax(ErcotReports.Sced));
        Assert.Equal(24, s.EffectiveFillMax(ErcotReports.Corrections));
    }

    [Fact]
    public void Shipped_KnownVendorGaps_TheRtm2013Entry()
    {
        var gap = Assert.Single(Bound().KnownVendorGaps);
        Assert.Equal("rtm-hubzone", gap.Report);
        Assert.Equal(new DateTime(2013, 11, 3), gap.Date);
        Assert.Equal(2, gap.Hour);
        Assert.Equal(1, gap.Interval);
        Assert.False(gap.RepeatedHourFlag);
        Assert.False(string.IsNullOrWhiteSpace(gap.Reason));
    }

    [Fact]
    public void Shipped_ValidatesOnceTheSecretsResolve_AndTheTimeoutCouplingHolds()
    {
        var s = Bound();
        Assert.Contains(s.Validate(), e => e.Contains("TokenUrl") && e.Contains("SEE_DB"));
        s.TokenUrl = Make.SecretTokenUrl;
        s.SubscriptionKey = Make.SecretKey;
        Assert.Empty(s.Validate());
        Assert.True(ErcotHttp.WorstCaseUnitSeconds(s) < s.WorkUnitTimeoutSeconds);
        Assert.DoesNotContain(s.Validate(), e => e.Contains("SECRET"));
    }

    /// <summary>Deployed 2026-12-18 (design §11.3): enabled, watched at 3 h, run deadline 50 min.</summary>
    [Fact]
    public void ErcotIsDeployed_InEnabledLoaders_WithItsWatchdogGapAndDeadline()
    {
        var c = Shipped();
        var enabled = c.GetSection("Platform:EnabledLoaders").Get<string[]>() ?? Array.Empty<string>();
        Assert.Contains("ERCOT", enabled);
        Assert.Equal(3, c.GetValue<int>("Platform:Watchdog:Loaders:ERCOT:MaxGapHours"));
        Assert.Equal(50, c.GetValue<int>("Platform:RunDeadlineMinutes:ERCOT"));
    }

    [Fact]
    public void Validate_RefusesUnknownReportsEndpointsAndBadGaps()
    {
        var s = Make.Settings(x =>
        {
            x.EnabledReports.Add("nope");
            x.CorrectionsEndpoints.Add("rtm_price_corrections_eblmp");
            x.KnownVendorGaps.Add(new ErcotKnownVendorGap { Report = "wpp", Reason = "" });
            x.KnownVendorGaps.Add(new ErcotKnownVendorGap { Report = "sced", Date = new DateTime(2026, 1, 8), MaxGapMinutes = 65m, Reason = "no position" });
        });
        var errors = s.Validate();
        Assert.Contains(errors, e => e.Contains("'nope'"));
        Assert.Contains(errors, e => e.Contains("rtm_price_corrections_eblmp"));
        Assert.Contains(errors, e => e.Contains("PostedWall"));
        Assert.Contains(errors, e => e.Contains("no Reason"));
        Assert.Contains(errors, e => e.Contains("GapStart"));
        Assert.Contains(Make.Settings(x => x.EnabledReports.Clear()).Validate(), e => e.Contains("EnabledReports is empty"));
    }

    [Theory]
    [InlineData(60, 60, true)]    // equal: a timed-out attempt would never count as slow
    [InlineData(45, 60, true)]
    [InlineData(61, 60, false)]
    [InlineData(300, 60, false)]  // shipped values
    public void APerAttemptTimeoutAtOrBelowTheSlowThreshold_IsRefused(int httpTimeout, int slowFailure, bool refused)
    {
        var errors = Make.Settings(x =>
        {
            x.HttpTimeoutSeconds = httpTimeout;
            x.SlowFailureSeconds = slowFailure;
        }).Validate();

        Assert.Equal(refused, errors.Any(e => e.Contains("must exceed SlowFailureSeconds")));
    }

    [Fact]
    public void TheModuleIsDiscoverableAsERCOT()
    {
        Assert.Equal("ERCOT", new ErcotModule().LoaderId);
        ErcotReports.Validate();
    }

    // ---- TVP contract -------------------------------------------------------------------------------

    private static readonly string TvpSql = File.ReadAllText(RepoPaths.TvpScript);
    private static readonly string ProcSql = File.ReadAllText(RepoPaths.ProceduresScript);
    private static readonly string DbSql = File.ReadAllText(RepoPaths.DatabaseScript);

    public static TheoryData<string> Tables()
    {
        var d = new TheoryData<string>();
        foreach (var t in ErcotTables.All) d.Add(t.Name);
        return d;
    }

    private static StagedScopeTable T(string name) => ErcotTables.All.Single(t => t.Name == name);

    [Fact]
    public void TheScriptDeclaresExactlyTheThirteenTypes()
    {
        Assert.Equal(ErcotTables.All.Select(t => t.TableValuedParameterType).OrderBy(x => x, StringComparer.Ordinal),
            SqlText.DeclaredTypeNames(TvpSql).OrderBy(x => x, StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Tables))]
    public void TvpMatchesTheDescriptor_ByNameOrderTypeAndNullability(string name)
    {
        var table = T(name);
        var sql = SqlText.ParseType(TvpSql, table.TableValuedParameterType);
        var cols = ErcotTables.ColumnsOf(table);
        Assert.True(sql.Count > 0, $"002 declares no {table.TableValuedParameterType}");
        Assert.Equal(sql.Count, cols.Count);
        for (var i = 0; i < sql.Count; i++)
        {
            Assert.True(cols[i].Name == sql[i].Name, $"{name} column {i}: descriptor {cols[i].Name}, 002 {sql[i].Name}");
            Assert.True(cols[i].SqlType.Replace(" ", string.Empty).ToUpperInvariant() == sql[i].SqlType,
                $"{name} {cols[i].Name}: descriptor {cols[i].SqlType}, 002 {sql[i].SqlType}");
            Assert.True(cols[i].Nullable == !sql[i].NotNull, $"{name} {cols[i].Name}: descriptor nullable {cols[i].Nullable}, 002 NOT NULL {sql[i].NotNull}");
        }
    }

    [Theory]
    [MemberData(nameof(Tables))]
    public void TheWritersDataTableMatchesTheTvp_ByNameOrderAndClrType(string name)
    {
        var table = T(name);
        var sql = SqlText.ParseType(TvpSql, table.TableValuedParameterType);
        using var dt = new StagedScopeWriter(table, string.Empty, null, NullLogger.Instance).BuildDataTable(Array.Empty<object?[]>());
        Assert.Equal(sql.Count, dt.Columns.Count);
        for (var i = 0; i < sql.Count; i++)
        {
            Assert.Equal(sql[i].Name, dt.Columns[i].ColumnName);
            Assert.Equal(ErcotColumn.ClrFor(sql[i].SqlType), dt.Columns[i].DataType);
        }
    }

    [Theory]
    [MemberData(nameof(Tables))]
    public void TvpNeverCarriesForbiddenColumns(string name)
    {
        var forbidden = new[] { "IsDeleted", "ModifiedAtUtc", "CreatedAtUtc", "LoadToken", "StagedAt", "DocId", "LastUpdated", "Id" };
        var sql = SqlText.ParseType(TvpSql, T(name).TableValuedParameterType);
        foreach (var f in forbidden) Assert.DoesNotContain(sql, c => c.Name.Equals(f, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [MemberData(nameof(Tables))]
    public void TheProcsExist_StageTakesTheType_ApplyTakesTheP1Parameters(string name)
    {
        var table = T(name);
        var stage = SqlText.ProcedureParameters(ProcSql, table.StageProcedure);
        Assert.Equal("@LoadToken", stage[0].Name);
        Assert.Equal("@Records", stage[1].Name);
        Assert.Equal(table.TableValuedParameterType.ToUpperInvariant(), stage[1].SqlType);
        Assert.Contains(stage, p => p.Name == "@StaleStageHours");

        var apply = SqlText.ProcedureParameters(ProcSql, table.ApplyProcedure).Select(p => p.Name).ToList();
        foreach (var p in new[] { "@LoadToken", "@ExpectedRows", "@MaxDeleteFraction", "@ShrinkExempt" }) Assert.Contains(p, apply);
        Assert.Equal("@LoadToken", SqlText.ProcedureParameters(ProcSql, table.DiscardProcedure).Single().Name);
    }

    [Theory]
    [MemberData(nameof(Tables))]
    public void TheArmTableStartsWithTheTvpColumns(string name)
    {
        var table = T(name);
        var tvp = SqlText.ParseType(TvpSql, table.TableValuedParameterType);
        var armCols = SqlText.ParseTable(DbSql, table.Name).ToDictionary(c => c.Name, StringComparer.Ordinal);
        foreach (var c in tvp)
        {
            Assert.True(armCols.TryGetValue(c.Name, out var a), $"{name}: TVP column {c.Name} is not in the arm table (001)");
            Assert.Equal(c.SqlType, a.SqlType);
        }
    }

    [Fact]
    public void ArmWidthsNeverExceedMakos()
    {
        // Mako: settlement points varchar(50), bus names varchar(150), SCED points varchar(150), models varchar(50) (API §6.5).
        Assert.Equal(50, ErcotTables.DamSettlementPointPriceColumns.Single(c => c.Name == "SettlementPoint").MaxLength);
        Assert.Equal(150, ErcotTables.DamHourlyLmpColumns.Single(c => c.Name == "BusName").MaxLength);
        Assert.True(ErcotTables.ScedLmpColumns.Single(c => c.Name == "SettlementPoint").MaxLength <= 150);
        Assert.True(ErcotTables.LoadForecastWeatherZoneColumns.Single(c => c.Name == "Model").MaxLength <= 50);
        Assert.Equal(50, ErcotTables.RtmHubZonePriceColumns.Single(c => c.Name == "SettlementPointName").MaxLength);
        Assert.Equal(10, ErcotTables.RtmHubZonePriceColumns.Single(c => c.Name == "SettlementPointType").MaxLength);
    }

    [Fact]
    public void TheValidatorSendsOnlyParametersUspValidateLoadDeclares_WithAtLeast30sTimeout()
    {
        var s = Make.Settings();
        var w = Make.Windows(s, new DateTime(2026, 12, 17, 18, 7, 0));
        using var cmd = new ErcotLoadValidator(s, NullLogger.Instance).CreateCommand(new Microsoft.Data.SqlClient.SqlConnection(), w);
        var declared = SqlText.ProcedureParameters(ProcSql, "arm.usp_ValidateLoad").Select(p => p.Name).ToHashSet();
        foreach (Microsoft.Data.SqlClient.SqlParameter p in cmd.Parameters) Assert.Contains(p.ParameterName, declared);
        Assert.Equal(120, cmd.CommandTimeout);
        Assert.Equal(true, cmd.Parameters["@DamDeadlinePassed"].Value);
        Assert.Equal(new DateTime(2026, 12, 7), cmd.Parameters["@ForecastFrom"].Value);
        Assert.Equal(string.Join(",", ErcotCorrectionEndpoints.All.Select(e => e.Name)), cmd.Parameters["@CorrectionsEndpoints"].Value);
    }

    [Fact]
    public void TheLoadHistoryReadsStableKeysOnly()
    {
        Assert.Contains("NOT LIKE '%;run=%'", SqlErcotLoadHistory.Query);
        Assert.Contains("NOT LIKE '%;audit=%'", SqlErcotLoadHistory.Query);
        Assert.Contains("arm.AnnualDocument", SqlErcotAnnualState.Query);
        Assert.Equal(1.5, SqlErcotPointHistory.Median(new[] { 1, 2 }));
        Assert.Equal(3, SqlErcotPointHistory.Median(new[] { 5, 1, 3 }));
        Assert.Null(SqlErcotPointHistory.Median(Array.Empty<int>()));
    }

    [Fact]
    public void ABuiltRowLoadsIntoTheWritersDataTable()
    {
        var row = ErcotCompletenessTests.AslDay(new DateTime(2026, 11, 1))[2].ToTvp();
        using var dt = new StagedScopeWriter(ErcotTables.ActualSystemLoad, string.Empty, null, NullLogger.Instance).BuildDataTable(new[] { row });
        Assert.Single(dt.Rows.Cast<DataRow>());
        Assert.Equal(true, dt.Rows[0]["DSTFlag"]);
    }

    /// <summary>
    /// The two correction endpoints the 2026-12-17 outage hid were first read live on 2026-12-18; their point
    /// fields differ from the MIS CSV headers the design had guessed from (ElectricBusName, SettlementPoint).
    /// Pinned so nobody "corrects" them back from the CSV.
    /// </summary>
    [Fact]
    public void TheCorrectionPointFieldsAreTheOnesTheLiveApiServes()
    {
        var eblmp = ErcotCorrectionEndpoints.DamEblmp.Fields.Select(f => f.Name).ToArray();
        var splmp = ErcotCorrectionEndpoints.RtmSplmp.Fields.Select(f => f.Name).ToArray();

        Assert.Contains("electricalBus", eblmp);
        Assert.DoesNotContain("electricBusName", eblmp);
        Assert.Contains("settlementPointName", splmp);
        Assert.DoesNotContain("settlementPoint", splmp);
    }
}
