using DataLoader.Core.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DataLoader.IHSPointLogic.Tests;

/// <summary>
/// A dispatcher-started run does its SLOT's work even when it starts late: the RunHoursCST gate and the
/// clock hot keys follow <see cref="LoaderRunContext.ScheduleClockUtc"/>. The gate is driven through
/// <see cref="IHSPointLogicModule.RunAsync"/> (the call site) with in-memory fakes — no network, no database.
/// </summary>
public class ScheduledSlotTests
{
    // 22:05 Central (CST, UTC-6) on 2026-11-09 = 04:05Z on 11-10; the slot was 21:00 Central = 03:00Z.
    private static readonly DateTime LateStart = new(2026, 11, 10, 4, 5, 0, DateTimeKind.Utc);
    private static readonly DateTimeOffset Slot21 = new(2026, 11, 9, 21, 0, 0, TimeSpan.FromHours(-6));

    private static LoaderRunContext Context(DateTime startedAtUtc, DateTimeOffset? scheduledAt = null, bool onDemand = false) => new()
    {
        IsOnDemandRequest = onDemand,
        RunId = Guid.Parse("11112222-3333-4444-5555-666677778888"),
        StartedAtUtc = startedAtUtc,
        ScheduledAt = scheduledAt,
        CancellationToken = CancellationToken.None
    };

    /// <summary>Gate for an endpoint with RunHoursCST = 21 (Central, fixed UTC-6 for the November test date).</summary>
    private sealed class FakeSchedule : IPlEndpointSchedule
    {
        public List<DateTime> Asked { get; } = new();

        public Task<bool> ShouldRunAsync(string endpointId, DateTime runStartedUtc, CancellationToken cancellationToken)
        {
            Asked.Add(runStartedUtc);
            return Task.FromResult(runStartedUtc.AddHours(-6).Hour == 21);
        }
    }

    private sealed class FakePipeline : IPlPipeline
    {
        public string EndpointId => "Region";
        public int Tier => 0;
        public int Executions { get; private set; }

        public Task<LoaderRunResult> ExecuteAsync(LoaderRunContext context)
        {
            Executions++;
            return Task.FromResult(new LoaderRunResult { LoaderId = IHSPointLogicModule.Id, Success = true });
        }
    }

    private static async Task<(FakePipeline Pipeline, FakeSchedule Schedule)> RunAsync(LoaderRunContext context)
    {
        var pipeline = new FakePipeline();
        var schedule = new FakeSchedule();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IOptions<IHSPointLogicSettings>>(Options.Create(new IHSPointLogicSettings
        {
            ClientId = "test-id",
            ClientSecret = "test-secret",
            EnabledEndpoints = new[] { "Region" },
            ConnectionString = string.Empty // the post-load validator fails fast and is non-fatal: no DB is touched
        }));
        services.AddSingleton<IPlEndpointSchedule>(schedule);
        services.AddSingleton<IPlPipeline>(pipeline);
        services.AddSingleton<IHSPointLogicLoadValidator>();

        using var provider = services.BuildServiceProvider();
        await new IHSPointLogicModule().RunAsync(provider, context);
        return (pipeline, schedule);
    }

    [Fact]
    public async Task A_late_start_for_the_21_Central_slot_still_runs_the_endpoint()
    {
        var (pipeline, schedule) = await RunAsync(Context(LateStart, Slot21));

        Assert.Equal(1, pipeline.Executions);
        Assert.Equal(Slot21.UtcDateTime, Assert.Single(schedule.Asked));
    }

    [Fact]
    public async Task The_same_late_start_without_a_slot_is_skipped()
    {
        var (pipeline, schedule) = await RunAsync(Context(LateStart));

        Assert.Equal(0, pipeline.Executions);
        Assert.Equal(LateStart, Assert.Single(schedule.Asked));
    }

    [Fact]
    public async Task An_on_demand_request_at_an_off_schedule_hour_runs_the_enabled_endpoint()
    {
        var (pipeline, _) = await RunAsync(Context(LateStart, onDemand: true));

        Assert.Equal(1, pipeline.Executions);
    }

    // ------------------------------------------------------------ hot keys

    private static IHSPointLogicSettings Settings(PlHotKeyStrategy strategy) => new()
    {
        DaysBack = 21,
        SettledAfterDays = 7,
        HotZoneKeyStrategy = strategy,
        PointVolumeBatchSize = 50
    };

    private static async Task<string> SnapshotKey(PlHotKeyStrategy strategy, LoaderRunContext context)
    {
        var provider = new PlSnapshotWorkUnitProvider(PlDescriptors.Region, Settings(strategy), NullLogger.Instance);
        return Assert.Single(await provider.GetWorkUnitsAsync(context)).Key;
    }

    [Fact]
    public async Task RunHour_hot_key_follows_the_scheduled_hour()
    {
        // Started 04:05Z, slot 03:00Z.
        var slot = new DateTimeOffset(2026, 11, 9, 21, 0, 0, TimeSpan.FromHours(-6));

        Assert.Equal("pl:Region:run=2026111003", await SnapshotKey(PlHotKeyStrategy.RunHour, Context(LateStart, slot)));
        Assert.Equal("pl:Region:run=2026111004", await SnapshotKey(PlHotKeyStrategy.RunHour, Context(LateStart)));
    }

    [Fact]
    public async Task RunDate_hot_key_follows_the_scheduled_utc_date_across_midnight()
    {
        // Slot 17:30 Central = 23:30Z on 11-09; the run started after midnight UTC.
        var slot = new DateTimeOffset(2026, 11, 9, 17, 30, 0, TimeSpan.FromHours(-6));

        Assert.Equal("pl:Region:run=20261109", await SnapshotKey(PlHotKeyStrategy.RunDate, Context(LateStart, slot)));
        Assert.Equal("pl:Region:run=20261110", await SnapshotKey(PlHotKeyStrategy.RunDate, Context(LateStart)));
    }

    [Fact]
    public void HotToken_uses_ScheduleClockUtc()
    {
        var ctx = Context(LateStart, Slot21);

        Assert.Equal("2026111003", PlResumeKey.HotToken(PlHotKeyStrategy.RunHour, ctx));
        Assert.Equal("20261110", PlResumeKey.HotToken(PlHotKeyStrategy.RunDate, ctx));
    }
}
