using System.Diagnostics;
using DataLoader.Core.Abstractions;
using DataLoader.Core.Configuration;
using DataLoader.Core.Dispatcher;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DataLoader.NUCORE;

/// <summary>
/// The intraday NUCORE load: every 10 minutes, NuCore's CURRENT System Date for the Power P&amp;L
/// Dashboard, which reads the NUCORE database instead of calling the NuCore API.
///
/// <para>
/// A separate loader (<c>NUCORE_Intraday</c>), not a mode of <see cref="NucoreModule"/>, for three
/// reasons, each a requirement:
/// </para>
/// <list type="number">
///   <item><b>Its own lock.</b> The dispatcher skips a slot while <c>DataLoader:&lt;name&gt;</c> is held,
///   so sharing the name NUCORE would let an intraday run still going at 06:03 skip the daily run.</item>
///   <item><b>Its own resume keys.</b> <c>core.usp_BeginLoadLog</c> decides "already loaded" on
///   (loader, key), so nothing recorded here can make the daily run skip or settle a unit.</item>
///   <item><b>Its own schedule, launcher, settings, watchdog cadence and e-mail rule.</b></item>
/// </list>
/// <para>
/// It reuses the daily loader's descriptors, reader, sink and pipeline; what is new is the window
/// (from the detected System Date, see <see cref="NucoreSystemDateDetector"/>), the keys
/// (<see cref="NucoreIntradayWindow"/>) and the yielding: it never runs while the daily run does,
/// and the two never write one table at the same time (<see cref="NucoreWriteLockPolicy"/>).
/// </para>
/// <para>See <c>docs/design/NUCORE.md</c> §8.</para>
/// </summary>
public sealed class NucoreIntradayModule : ILoaderModule
{
    public const string Id = "NUCORE_Intraday";

    /// <summary>Named <c>HttpClient</c>: same base URL and key as the daily one, shorter budgets.</summary>
    public const string HttpClientName = "NUCORE_Intraday";

    public string LoaderId => Id;
    public string DisplayName => "NUCORE intraday - the current System Date every 10 minutes";

    public void RegisterServices(IServiceCollection services, IConfiguration configuration)
    {
        // NucoreSettings (Loaders:NUCORE, with SEE_DB resolution) is registered by NucoreModule,
        // which lives in this same assembly and is always discovered with this module.
        services.Configure<NucoreIntradaySettings>(configuration.GetSection(NucoreIntradaySettings.SectionName));

        services.AddHttpClient(HttpClientName, (sp, client) =>
        {
            var s = sp.GetRequiredService<IOptions<NucoreSettings>>().Value;

            // ⚠ INFINITE on purpose - the per-attempt budget lives in the Polly policy below. See
            // NucoreModule for why a finite HttpClient.Timeout would hide a vendor 504.
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.Add("Accept", "application/json");

            // 🔒 A header, never logged; see NucoreHttp.Redact.
            if (!string.IsNullOrWhiteSpace(s.ApiKey))
                client.DefaultRequestHeaders.Add("X-Api-Key", s.ApiKey);
        })
        .AddPolicyHandler((sp, _) =>
        {
            var s = sp.GetRequiredService<IOptions<NucoreSettings>>().Value;
            var i = sp.GetRequiredService<IOptions<NucoreIntradaySettings>>().Value;
            var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("NUCORE_Intraday.Http");
            return NucoreHttp.Build(i.RetryCount, s.RetryDelayMs, i.HttpTimeoutSeconds, log);
        });
    }

    public Task<LoaderRunResult> RunAsync(IServiceProvider services, LoaderRunContext context)
    {
        var daily = services.GetRequiredService<IOptions<NucoreSettings>>().Value;
        var intraday = services.GetRequiredService<IOptions<NucoreIntradaySettings>>().Value;
        var platform = services.GetRequiredService<IOptions<PlatformSettings>>().Value;
        var loadLog = services.GetRequiredService<ILoadLogRepository>();
        var loggerFactory = services.GetRequiredService<ILoggerFactory>();
        var http = services.GetRequiredService<IHttpClientFactory>();

        var settings = intraday.ApplyTo(daily);
        var store = new SqlNucoreIntradayStore(settings.ConnectionString, platform.LoadLogConnectionString);
        var probe = new SqlNucoreDailyRunProbe(platform.LoadLogConnectionString);

        NucoreSourceReader ReaderFor(NucoreEndpoint endpoint) => new(
            endpoint, http.CreateClient(HttpClientName), settings,
            loggerFactory.CreateLogger($"NUCORE_Intraday.{endpoint.Name}.Reader"),
            NucoreDoubledReadGuard.For(endpoint, intraday.DoubledReadMaxRepeatPercent));

        NucorePipeline PipelineFor(NucoreEndpoint endpoint, NucoreYieldGate gate) => new(
            endpoint,
            new NucoreWorkUnitProvider(endpoint, settings, loggerFactory.CreateLogger($"NUCORE_Intraday.{endpoint.Name}.Units")),
            ReaderFor(endpoint),
            new NucoreTableSink(endpoint, settings.ConnectionString,
                loggerFactory.CreateLogger($"NUCORE_Intraday.{endpoint.Name}.Sink"),
                NucoreWriteLockPolicy.Intraday(gate)),
            new NucoreWatermarkStore(settings.ConnectionString,
                loggerFactory.CreateLogger($"NUCORE_Intraday.{endpoint.Name}.Watermark")),
            loadLog, settings,
            loggerFactory.CreateLogger($"NUCORE_Intraday.{endpoint.Name}.Pipeline"),
            Id, gate);

        var runner = new NucoreIntradayRunner(
            intraday, loadLog, probe,
            new NucoreSystemDateDetector(
                ReaderFor(NucoreDescriptors.Find(NucoreDescriptors.PositionSummary)!), store,
                intraday.ProbeMaxSteps, intraday.PostRollGraceMinutes,
                loggerFactory.CreateLogger("NUCORE_Intraday.SystemDate")),
            PipelineFor,
            loggerFactory.CreateLogger("NUCORE_Intraday.Module"));

        return runner.RunAsync(context);
    }
}

/// <summary>One intraday run, with every dependency injectable so it is tested without SQL or HTTP.</summary>
internal sealed class NucoreIntradayRunner
{
    /// <summary>The result message of a run that yielded before starting.</summary>
    public const string SkippedDailyRunning = "Skipped: daily NUCORE run in progress";

    private readonly NucoreIntradaySettings _settings;
    private readonly ILoadLogRepository _loadLog;
    private readonly INucoreDailyRunProbe _dailyRun;
    private readonly NucoreSystemDateDetector _detector;
    private readonly Func<NucoreEndpoint, NucoreYieldGate, NucorePipeline> _pipelineFor;
    private readonly ILogger _logger;

    /// <summary>Today's date in US Central. A seam for tests.</summary>
    internal Func<DateTime> TodayCentral { get; init; } = () => CentralTime.ToCentral(DateTimeOffset.UtcNow).Date;

    /// <summary>Now in UTC. A seam for tests.</summary>
    internal Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;

    public NucoreIntradayRunner(
        NucoreIntradaySettings settings,
        ILoadLogRepository loadLog,
        INucoreDailyRunProbe dailyRun,
        NucoreSystemDateDetector detector,
        Func<NucoreEndpoint, NucoreYieldGate, NucorePipeline> pipelineFor,
        ILogger logger)
    {
        _settings = settings;
        _loadLog = loadLog;
        _dailyRun = dailyRun;
        _detector = detector;
        _pipelineFor = pipelineFor;
        _logger = logger;
    }

    /// <summary>The endpoints this run reads, in run order, after dropping (and warning about) unknown ones.</summary>
    internal IReadOnlyList<NucoreEndpoint> EnabledEndpoints()
    {
        foreach (var name in _settings.EnabledEndpoints)
            if (!NucoreIntradayWindow.Supported.ContainsKey(name))
                _logger.LogWarning(
                    "NUCORE_Intraday: EnabledEndpoints contains '{Endpoint}', which has no intraday window - ignored. " +
                    "Supported: {Supported}", name, string.Join(", ", NucoreIntradayWindow.RunOrder));

        return NucoreIntradayWindow.RunOrder
            .Where(n => _settings.EnabledEndpoints.Contains(n, StringComparer.OrdinalIgnoreCase))
            .Select(n => NucoreDescriptors.Find(n)!)
            .ToList();
    }

    public async Task<LoaderRunResult> RunAsync(LoaderRunContext context)
    {
        var sw = Stopwatch.StartNew();
        var ct = context.CancellationToken;

        WarnAboutConfiguration();

        var endpoints = EnabledEndpoints();
        if (endpoints.Count == 0)
        {
            _logger.LogWarning("NUCORE_Intraday: no endpoints enabled (Loaders:NUCORE_Intraday:EnabledEndpoints) - nothing to do");
            return new LoaderRunResult { LoaderId = NucoreIntradayModule.Id, Success = true, Duration = sw.Elapsed };
        }

        // 1. Yield to the daily run before doing anything at all: no request, no load-log row.
        var gate = new NucoreYieldGate(_dailyRun);
        if (await gate.ShouldYieldAsync(ct).ConfigureAwait(false))
        {
            _logger.LogInformation("NUCORE_Intraday: {Message}; exiting without reading", SkippedDailyRunning);
            return new LoaderRunResult
            {
                LoaderId = NucoreIntradayModule.Id, Success = true, ErrorMessage = SkippedDailyRunning, Duration = sw.Elapsed
            };
        }

        // 2. The System Date. A failure here fails the run: nothing is read under a guessed date.
        NucoreSystemDates dates;
        try
        {
            dates = await _detector.DetectAsync(TodayCentral(), UtcNow(), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The run deadline (or an operator) stopped the probes - e.g. a slow vendor whose
            // attempts time out and retry. Still record the failed probe, so the run has a NAMED
            // load-log row: the e-mail streak rule and the watchdog see runs by loader name only.
            await RecordProbeAsync(NucoreIntradayWindow.FailedProbeKey(context.RunId), context.RunId, null,
                "System Date detection was cancelled (run deadline or operator) before a System Date was found")
                .ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var message = NucoreHttp.Redact($"System Date detection failed: {ex.Message}");
            _logger.LogError(ex, "NUCORE_Intraday: {Message}", message);
            await RecordProbeAsync(NucoreIntradayWindow.FailedProbeKey(context.RunId), context.RunId, null, message)
                .ConfigureAwait(false);

            return new LoaderRunResult
            {
                LoaderId = NucoreIntradayModule.Id,
                Success = false,
                WorkUnitsTotal = 1,
                WorkUnitsFailed = 1,
                ErrorMessage = message,
                FailedUnits = new[]
                {
                    new FailedWorkUnit(NucoreIntradayWindow.FailedProbeKey(context.RunId),
                        NucoreIntradayWindow.ProbeDisplay, message, ex.StackTrace)
                },
                Duration = sw.Elapsed
            };
        }

        // 3. Record what was found. The status view and later runs' grace check read this row.
        var probeRecorded = await RecordProbeAsync(
            NucoreIntradayWindow.ProbeKey(dates, context.RunId), context.RunId, dates.Probes, null).ConfigureAwait(false);

        var results = new List<LoaderRunResult>
        {
            new()
            {
                LoaderId = NucoreIntradayModule.Id,
                Success = probeRecorded,
                WorkUnitsTotal = 1,
                WorkUnitsSucceeded = probeRecorded ? 1 : 0,
                WorkUnitsFailed = probeRecorded ? 0 : 1,
                ErrorMessage = probeRecorded ? null : "the System Date was found but its load-log row could not be written",
            }
        };
        var failures = new List<string>();
        if (!probeRecorded) failures.Add(NucoreIntradayWindow.ProbeDisplay);

        // 4. The endpoints, one after another; up to MaxConcurrentWorkUnits units within each.
        var today = TodayCentral();
        foreach (var endpoint in endpoints)
        {
            ct.ThrowIfCancellationRequested();

            var units = NucoreIntradayWindow
                .DatesFor(NucoreIntradayWindow.Supported[endpoint.Name], dates, today)
                .Select(d => new NucoreWorkUnit
                {
                    Endpoint = endpoint,
                    Date = d,
                    IsHot = true,
                    ResumeKey = NucoreIntradayWindow.UnitKey(endpoint.Name, d, context.RunId)
                })
                .ToList();

            if (gate.HasYielded)
            {
                // The daily run started during an earlier endpoint: nothing more is read.
                results.Add(new LoaderRunResult
                {
                    LoaderId = NucoreIntradayModule.Id, Success = true,
                    WorkUnitsTotal = units.Count, WorkUnitsSkipped = units.Count
                });
                continue;
            }

            LoaderRunResult result;
            try
            {
                result = await _pipelineFor(endpoint, gate).ExecuteUnitsAsync(units, context).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "NUCORE_Intraday: endpoint {Endpoint} threw out of its pipeline", endpoint.Name);
                result = LoaderRunResult.Failed(NucoreIntradayModule.Id, $"{endpoint.Name}: {NucoreHttp.Redact(ex.Message)}", TimeSpan.Zero);
            }

            if (!result.Success) failures.Add(endpoint.Name);
            results.Add(result);
        }

        var errorMessage = failures.Count > 0
            ? $"Failed: {string.Join(", ", failures)}"
            // A success that did less than asked says so; the e-mail streak rule reads a success
            // with a message as neutral, neither a failure nor a recovery.
            : gate.HasYielded ? "Stopped early: the daily NUCORE run started" : null;

        var aggregate = LoaderRunResult.Aggregate(NucoreIntradayModule.Id, results, sw.Elapsed, errorMessage);

        _logger.LogInformation(
            "NUCORE_Intraday run complete for System Date {S:yyyy-MM-dd}{Prior} in {Elapsed}: {Succeeded} succeeded, " +
            "{Skipped} skipped, {Failed} failed, {Records} row(s) changed{Yield}",
            dates.Current, dates.ReadsPrior ? $" (+ prior {dates.Prior:yyyy-MM-dd})" : "", sw.Elapsed,
            aggregate.WorkUnitsSucceeded, aggregate.WorkUnitsSkipped, aggregate.WorkUnitsFailed,
            aggregate.RecordsProcessed, gate.HasYielded ? "; stopped early for the daily run" : "");

        return aggregate;
    }

    /// <summary>
    /// Writes the probe's load-log row after the fact: its key records what was found, which is not
    /// known before probing. Returns false (and logs) if the row could not be written.
    /// </summary>
    private async Task<bool> RecordProbeAsync(string key, Guid runId, int? probes, string? error)
    {
        try
        {
            var handle = await _loadLog
                .BeginAsync(NucoreIntradayModule.Id, runId, key, NucoreIntradayWindow.ProbeDisplay, CancellationToken.None)
                .ConfigureAwait(false);
            if (handle is null) return true; // impossible: the key carries the run id

            if (error is null)
                await _loadLog.CompleteSuccessAsync(handle, probes ?? 0, CancellationToken.None).ConfigureAwait(false);
            else
                await _loadLog.CompleteFailureAsync(handle, error, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "NUCORE_Intraday: could not record the System Date probe ({Key})", key);
            return false;
        }
    }

    private void WarnAboutConfiguration()
    {
        var worstCase = (_settings.RetryCount + 1) * _settings.HttpTimeoutSeconds;
        if (_settings.WorkUnitTimeoutSeconds > 0 && worstCase > _settings.WorkUnitTimeoutSeconds)
            _logger.LogWarning(
                "NUCORE_Intraday timeout budgets are inconsistent: (RetryCount {Retries} + 1) x HttpTimeoutSeconds " +
                "{Http} = {Worst}s exceeds WorkUnitTimeoutSeconds {Unit}s, so a unit can be cancelled mid-retry and " +
                "reported as a unit timeout rather than the vendor error behind it",
                _settings.RetryCount, _settings.HttpTimeoutSeconds, worstCase, _settings.WorkUnitTimeoutSeconds);

        if (_settings.ProbeMaxSteps < 1)
            _logger.LogWarning("NUCORE_Intraday ProbeMaxSteps={Steps} is below 1; one probe (today) is made", _settings.ProbeMaxSteps);

        if (_settings.PostRollGraceMinutes <= 0)
            _logger.LogWarning(
                "NUCORE_Intraday PostRollGraceMinutes={Minutes}: the day NuCore just closed is never re-read after its " +
                "Date-Roll, so a Friday or pre-holiday day keeps its pre-roll copy", _settings.PostRollGraceMinutes);
    }
}
