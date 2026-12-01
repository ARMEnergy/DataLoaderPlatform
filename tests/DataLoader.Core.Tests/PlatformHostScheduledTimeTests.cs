using System.Collections.Concurrent;
using System.Globalization;
using DataLoader.Core.Abstractions;
using DataLoader.Core.Configuration;
using DataLoader.Core.Hosting;
using DataLoader.Core.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace DataLoader.Core.Tests;

/// <summary>The host reads DLP_SCHEDULED_AT once per run and puts it on every loader's context.</summary>
public class PlatformHostScheduledTimeTests
{
    private sealed class CapturingModule : ILoaderModule
    {
        public CapturingModule(string id, ConcurrentDictionary<string, LoaderRunContext> seen)
        {
            LoaderId = id;
            _seen = seen;
        }

        private readonly ConcurrentDictionary<string, LoaderRunContext> _seen;
        public string LoaderId { get; }
        public string DisplayName => LoaderId;
        public void RegisterServices(IServiceCollection services, IConfiguration configuration) { }

        public Task<LoaderRunResult> RunAsync(IServiceProvider services, LoaderRunContext context)
        {
            _seen[LoaderId] = context;
            return Task.FromResult(new LoaderRunResult { LoaderId = LoaderId, Success = true });
        }
    }

    private sealed class NoopRunLog : ILoadLogRepository
    {
        public Task BeginRunAsync(Guid runId, CancellationToken ct) => Task.CompletedTask;
        public Task CompleteRunAsync(Guid runId, bool success, CancellationToken ct) => Task.CompletedTask;
        public Task<LoadLogHandle?> BeginAsync(string l, Guid r, string k, string d, CancellationToken ct) =>
            Task.FromResult<LoadLogHandle?>(null);
        public Task CompleteSuccessAsync(LoadLogHandle h, int n, CancellationToken ct) => Task.CompletedTask;
        public Task CompleteFailureAsync(LoadLogHandle h, string m, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class NoopLock : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class NoopGuard : ILoaderOverlapGuard
    {
        public Task<IAsyncDisposable?> TryAcquireAsync(string loaderId, CancellationToken ct) =>
            Task.FromResult<IAsyncDisposable?>(new NoopLock());
    }

    private sealed class NoopHook : IAdditionalProcessRunner
    {
        public Task<AdditionalProcessFailure?> RunAsync(string loaderId, Guid runId, CancellationToken ct) => Task.FromResult<AdditionalProcessFailure?>(null);
    }

    private sealed class CapturingLogger : ILogger<PlatformHost>
    {
        public readonly ConcurrentBag<(LogLevel Level, string Message)> Lines = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Add((logLevel, formatter(state, exception)));
    }

    private static Task<(ConcurrentDictionary<string, LoaderRunContext> Seen, CapturingLogger Log)> RunAsync(
        string? raw, string? requestId, params string[] loaders) => RunWithTypeAsync(null, raw, requestId, loaders);

    private static async Task<(ConcurrentDictionary<string, LoaderRunContext> Seen, CapturingLogger Log)> RunWithTypeAsync(
        string? requestType, string? raw, string? requestId, params string[] loaders)
    {
        var seen = new ConcurrentDictionary<string, LoaderRunContext>();
        var logger = new CapturingLogger();
        var host = new PlatformHost(
            new ServiceCollection().BuildServiceProvider(),
            loaders.Select(l => (ILoaderModule)new CapturingModule(l, seen)).ToList(),
            new NoopRunLog(), new NoopGuard(), new NoopHook(),
            Options.Create(new PlatformSettings { MaxConcurrentLoaders = 2, AbandonStaleLoadLogs = false }),
            logger)
        {
            ReadEnvironment = name => name == ScheduledTime.VariableName ? raw
                : name == ScheduledTime.RequestIdVariableName ? requestId
                : name == ScheduledTime.RequestTypeVariableName ? requestType : null
        };
        await host.RunAsync(default);
        return (seen, logger);
    }

    [Fact]
    public async Task ValidSlot_IsOnTheModuleContext()
    {
        var slot = DateTimeOffset.UtcNow.AddMinutes(-35).ToOffset(TimeSpan.FromHours(-6));
        var raw = slot.ToString(ScheduledTime.Format, CultureInfo.InvariantCulture);

        var (seen, log) = await RunAsync(raw, "7", "Platts");

        var ctx = Assert.Single(seen).Value;
        Assert.NotNull(ctx.ScheduledAt);
        Assert.Equal(slot.ToUnixTimeSeconds(), ctx.ScheduledAt!.Value.ToUnixTimeSeconds());
        Assert.Equal(ctx.ScheduledAt.Value.UtcDateTime, ctx.ScheduleClockUtc);
        Assert.DoesNotContain(log.Lines, l => l.Level == LogLevel.Warning && l.Message.Contains("DLP_SCHEDULED_AT"));
    }

    [Fact]
    public async Task SlotWithoutRequestId_IsIgnored_WithOneWarning()
    {
        var slot = DateTimeOffset.UtcNow.AddMinutes(-35).ToOffset(TimeSpan.FromHours(-6));
        var raw = slot.ToString(ScheduledTime.Format, CultureInfo.InvariantCulture);

        var (seen, log) = await RunAsync(raw, null, "Platts");

        Assert.Null(Assert.Single(seen).Value.ScheduledAt);
        var warning = Assert.Single(log.Lines, l => l.Level == LogLevel.Warning && l.Message.Contains("DLP_SCHEDULED_AT"));
        Assert.Contains("DLP_REQUEST_ID", warning.Message);
    }

    [Fact]
    public async Task SlotLog_NamesTheRequest_AndShowsCentral_EvenForAUtcValue()
    {
        var slotUtc = DateTimeOffset.UtcNow.AddMinutes(-35);
        var raw = slotUtc.ToString(ScheduledTime.Format, CultureInfo.InvariantCulture); // +00:00, as set by hand

        var (_, log) = await RunAsync(raw, "7", "Platts");

        var line = Assert.Single(log.Lines, l => l.Level == LogLevel.Information && l.Message.Contains("for request 7"));
        var central = DataLoader.Core.Dispatcher.CentralTime.ToCentral(slotUtc);
        Assert.Contains(central.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " Central", line.Message);
    }

    [Fact]
    public async Task NotSet_FallsBackToStartTime()
    {
        var (seen, _) = await RunAsync(null, null, "Platts");

        var ctx = Assert.Single(seen).Value;
        Assert.Null(ctx.ScheduledAt);
        Assert.Equal(ctx.StartedAtUtc, ctx.ScheduleClockUtc);
    }

    [Fact]
    public async Task Garbage_IsIgnored_WithOneWarning()
    {
        var (seen, log) = await RunAsync("garbage", "7", "Platts");

        Assert.Null(Assert.Single(seen).Value.ScheduledAt);
        var warning = Assert.Single(log.Lines, l => l.Level == LogLevel.Warning && l.Message.Contains("DLP_SCHEDULED_AT"));
        Assert.Contains("not a valid", warning.Message);
    }

    // ------------------------------------------------------------------ DLP_REQUEST_TYPE

    [Fact]
    public async Task OnDemandLaunch_SetsIsOnDemandRequest_AndLogsTheRequest()
    {
        var (seen, log) = await RunWithTypeAsync("OnDemand", null, "42", "IHSPointLogic");

        var ctx = Assert.Single(seen).Value;
        Assert.True(ctx.IsOnDemandRequest);
        Assert.Null(ctx.ScheduledAt);
        var line = Assert.Single(log.Lines, l => l.Level == LogLevel.Information && l.Message.Contains("on-demand request"));
        Assert.Matches(@"^Run [0-9a-f-]{36} is for on-demand request 42$", line.Message);
        Assert.DoesNotContain(log.Lines, l => l.Level == LogLevel.Warning);
    }

    // Task Scheduler / console runs (nothing set) and slot launches (request id + slot, no type) are not on demand.
    [Fact]
    public async Task NoRequestType_IsNotOnDemand()
    {
        var (seen, log) = await RunAsync(null, null, "ICE");
        Assert.False(Assert.Single(seen).Value.IsOnDemandRequest);

        var slot = DateTimeOffset.UtcNow.AddMinutes(-35).ToOffset(TimeSpan.FromHours(-6));
        (seen, log) = await RunAsync(slot.ToString(ScheduledTime.Format, CultureInfo.InvariantCulture), "7", "ICE");
        var ctx = Assert.Single(seen).Value;
        Assert.False(ctx.IsOnDemandRequest);
        Assert.NotNull(ctx.ScheduledAt);
        Assert.DoesNotContain(log.Lines, l => l.Message.Contains("on-demand"));
    }

    // A type left over with a slot, without a request id, or for a several-loader run is ignored with ONE warning.
    [Theory]
    [InlineData(true, "7", 1)]
    [InlineData(false, null, 1)]
    [InlineData(false, "7", 2)]
    public async Task InconsistentRequestType_IsNotOnDemand_WithOneWarning(bool withSlot, string? requestId, int loaders)
    {
        var slot = DateTimeOffset.UtcNow.AddMinutes(-35).ToOffset(TimeSpan.FromHours(-6));
        var raw = withSlot ? slot.ToString(ScheduledTime.Format, CultureInfo.InvariantCulture) : null;

        var (seen, log) = await RunWithTypeAsync("OnDemand", raw, requestId, new[] { "ICE", "Platts" }.Take(loaders).ToArray());

        Assert.All(seen.Values, c => Assert.False(c.IsOnDemandRequest));
        Assert.Single(log.Lines, l => l.Level == LogLevel.Warning && l.Message.Contains("DLP_REQUEST_TYPE"));
        Assert.DoesNotContain(log.Lines, l => l.Level == LogLevel.Information && l.Message.Contains("on-demand request"));
    }

    [Fact]
    public async Task SeveralLoaders_IgnoreTheSlot_WithOneWarning()
    {
        var slot = DateTimeOffset.UtcNow.AddMinutes(-35).ToOffset(TimeSpan.FromHours(-6));
        var raw = slot.ToString(ScheduledTime.Format, CultureInfo.InvariantCulture);

        var (seen, log) = await RunAsync(raw, "7", "Platts", "Vulcan");

        Assert.Equal(2, seen.Count);
        Assert.All(seen.Values, c => Assert.Null(c.ScheduledAt));
        var warning = Assert.Single(log.Lines, l => l.Level == LogLevel.Warning && l.Message.Contains("DLP_SCHEDULED_AT"));
        Assert.Contains("2 loaders", warning.Message);
    }
}
