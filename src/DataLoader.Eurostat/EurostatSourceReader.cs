using System.Data;
using System.Diagnostics;
using System.Text.Json;
using DataLoader.Core.Sinks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace DataLoader.Eurostat;

/// <summary>What one unit did.</summary>
internal sealed class EurostatUnitOutcome
{
    public required long ValuedRows { get; init; }
    public required long StatusOnlyRows { get; init; }
    public required int Codes { get; init; }
    public required int BodyBytes { get; init; }
    public required int AsyncResends { get; init; }
    public required TimeSpan AsyncWait { get; init; }
    public required StagedScopeApplyResult Applied { get; init; }
    public required EurostatReleaseToken Token { get; init; }
}

/// <summary>
/// One unit's read (design §7.2): GET the whole dataset (running the 413 loop and the status matrix of
/// §4.2), validate the structure (§3.5), stream every cell into the unit's own stage slice in batches,
/// prove completeness, then apply ONCE through the shared <see cref="IStagedScopeWriter"/> (P1).
///
/// <list type="bullet">
///   <item><b>413</b> ASYNCHRONOUS_RESPONSE (or any 413 but EXTRACTION_TOO_BIG): resend the IDENTICAL URL
///     every <c>AsyncRetryDelaySeconds</c>, for up to <c>AsyncMaxWaitSeconds</c>, then fail as transient.
///     Never counted as a failed or empty read; each resend is logged with its elapsed time.</item>
///   <item><b>200 HTML / not JSON</b>: re-requested <c>RetryCount</c> times with backoff, then the unit
///     fails and the RUN STOPS, so the other datasets are not hammered. A body that starts as JSON but
///     does not parse (truncated, corrupt) is re-requested the same way, then fails THIS unit only.</item>
///   <item><b>The download has its own deadline</b> (<c>DownloadBudgetSeconds</c>): when the loops above
///     outlast it, the unit fails naming the last answer rather than a generic unit timeout.</item>
///   <item><b>200 with a root <c>error</c></b>: classified by the inner status, as if it were the HTTP status.</item>
///   <item><b>401/403/407/429</b>: run stop. <b>400/404/3xx/EXTRACTION_TOO_BIG</b>: fail, no retry.
///     <b>408/5xx/timeouts/DNS/TLS/reset</b>: the client policy's retries, then fail (the next slot retries).</item>
///   <item><b>Completeness</b>: valued cells = the payload's <c>OBS_COUNT</c> = the dataflow's (when the
///     primary probe gave the token). Zero values is never a success.</item>
///   <item><b>Failure</b>: the stage is discarded (best effort; swept after <c>StaleStageHours</c>), EXCEPT
///     after a withdrawal-guard trip (51603), whose stage is kept for diagnosis.</item>
/// </list>
/// </summary>
internal sealed class EurostatSourceReader
{
    private readonly EurostatDatasetDescriptor _dataset;
    private readonly EurostatApiClient _api;
    private readonly IStagedScopeWriter _writer;
    private readonly EurostatSettings _settings;
    private readonly ILogger _logger;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly TimeSpan? _downloadBudget;

    /// <param name="downloadBudget">
    /// Overrides <see cref="EurostatSettings.DownloadBudgetSeconds"/> (a test seam); null = the setting.
    /// </param>
    public EurostatSourceReader(
        EurostatDatasetDescriptor dataset,
        EurostatApiClient api,
        IStagedScopeWriter writer,
        EurostatSettings settings,
        ILogger logger,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        TimeSpan? downloadBudget = null)
    {
        _dataset = dataset;
        _api = api;
        _writer = writer;
        _settings = settings;
        _logger = logger;
        _delay = delay ?? Task.Delay;
        _downloadBudget = downloadBudget ??
                          (settings.DownloadBudgetSeconds > 0 ? TimeSpan.FromSeconds(settings.DownloadBudgetSeconds) : null);
    }

    public EurostatDatasetDescriptor Dataset => _dataset;

    public async Task<EurostatUnitOutcome> ReadAsync(EurostatWorkUnit unit, Guid runId, CancellationToken ct)
    {
        if (unit.Kind == EurostatUnitKind.ProbeFailed || unit.Probe.Token is null)
            throw new InvalidOperationException($"{unit.Key}: a probe-failed unit downloads nothing.");

        var download = await DownloadWithinBudgetAsync(unit, ct).ConfigureAwait(false);

        EurostatReleaseLayout layout;
        try
        {
            layout = EurostatReleaseLayout.Create(_dataset, download.Structure, unit.Probe);
        }
        catch (JsonStatFormatException ex)
        {
            throw new EurostatUnitException($"{_dataset.Code}: {ex.Message}. Nothing was staged.", ex);
        }

        foreach (var warning in layout.Warnings)
            _logger.LogWarning("Eurostat {Warning}", warning);

        var session = _writer.BeginSession();
        try
        {
            var builder = await StageAllAsync(download.Body, layout, session, ct).ConfigureAwait(false);

            var applied = await session.ApplyAsync(ApplyRequest(unit, layout, builder, runId), ct).ConfigureAwait(false);

            return new EurostatUnitOutcome
            {
                ValuedRows = builder.ValuedRows,
                StatusOnlyRows = builder.StatusOnlyRows,
                Codes = layout.CodeCount,
                BodyBytes = download.Body.Length,
                AsyncResends = download.AsyncResends,
                AsyncWait = download.AsyncWait,
                Applied = applied,
                Token = layout.Token
            };
        }
        catch (Exception ex)
        {
            // Keeps a withdrawal-guard stage (51603); discards everything else, 51605 included.
            await session.TryDiscardAsync(ex).ConfigureAwait(false);

            switch (ex)
            {
                case StagedScopeApplyException apply:
                    throw new EurostatUnitException(DescribeApplyFailure(apply), apply);

                case SqlException { Number: 51605 } older:
                    throw new EurostatUnitException(
                        $"{_dataset.Code}: the release is OLDER than the loaded one: {older.Message} If Eurostat really rolled " +
                        $"back, set Loaders:Eurostat:AllowOlderReleaseFor: [\"{_dataset.Code}\"] for one release, then remove it " +
                        "(docs/runbooks/eurostat.md). The stage was discarded.", older);

                case JsonStatFormatException format:
                    throw new EurostatUnitException(
                        $"{_dataset.Code}: {format.Message}. Nothing was applied; the stage was discarded.", format);

                case JsonException json:
                    throw new EurostatUnitException(
                        $"{_dataset.Code}: the body stopped being valid JSON inside 'value' ({json.Message}). Nothing was " +
                        "applied; the stage was discarded.", json);
            }

            throw;
        }
    }

    // ---- download -----------------------------------------------------------------------------

    private sealed record Download(ReadOnlyMemory<byte> Body, JsonStatStructure Structure, int AsyncResends, TimeSpan AsyncWait);

    /// <summary>What the download loop has been through, so a deadline can name the real cause.</summary>
    private sealed class DownloadProgress
    {
        public int Requests { get; set; }
        public int AsyncResends { get; set; }
        public int ContentRetries { get; set; }
        public string? LastProblem { get; set; }
    }

    /// <summary>
    /// The download under its OWN deadline (<see cref="EurostatSettings.DownloadBudgetSeconds"/>: the
    /// unit budget minus the staging allowance and the apply). The 413 resends and the maintenance-page
    /// re-requests are loops whose sum the unit budget cannot bound; without this, a long loop would end
    /// as a generic "work unit timed out" and hide what Eurostat actually answered. When the deadline
    /// fires, the unit fails naming the last answer; the run and the unit budget are untouched.
    /// </summary>
    private async Task<Download> DownloadWithinBudgetAsync(EurostatWorkUnit unit, CancellationToken ct)
    {
        var progress = new DownloadProgress();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (_downloadBudget is { } budget) deadline.CancelAfter(budget);

        try
        {
            return await DownloadAsync(unit, progress, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new EurostatUnitException(
                $"{_dataset.Code} download: not finished within its {_downloadBudget!.Value.TotalSeconds:N0}s budget " +
                "(WorkUnitTimeoutSeconds minus the staging allowance and ApplyCommandTimeoutSeconds) after " +
                $"{progress.Requests} request(s), {progress.AsyncResends} async resend(s) and {progress.ContentRetries} " +
                $"re-request(s). Last problem: {progress.LastProblem ?? "the request in flight had not finished"}. " +
                "Nothing was staged. Transient; the next slot retries.", ex);
        }
    }

    /// <summary>The GET loop of design §3.4 and §4.2. Returns a parsed (pass 1) dataset body, or throws.</summary>
    private async Task<Download> DownloadAsync(EurostatWorkUnit unit, DownloadProgress progress, CancellationToken ct)
    {
        var uri = _api.DataUri(_dataset.Code);
        var what = $"{_dataset.Code} download";
        var contentFailures = 0;
        var resends = 0;
        var maxResends = _settings.AsyncMaxWaitSeconds / Math.Max(1, _settings.AsyncRetryDelaySeconds);
        Stopwatch? asyncClock = null;

        _logger.LogInformation("Eurostat {Unit}: downloading {Uri}", unit.DisplayName, uri);

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            progress.Requests++;

            EurostatResponse response;
            try
            {
                response = await _api.GetDataAsync(uri, ct).ConfigureAwait(false);
            }
            catch (EurostatBodyTooLargeException ex)
            {
                throw new EurostatUnitException(
                    $"{what}: {ex.Message}. Not retried; raise MaxBodyMegabytes only if the dataset really grew.", ex);
            }
            catch (Exception ex) when (EurostatHttp.IsTransport(ex) && !ct.IsCancellationRequested)
            {
                var reason = ex is Polly.Timeout.TimeoutRejectedException
                    ? $"no complete response within {_settings.HttpTimeoutSeconds}s per attempt"
                    : EurostatHttp.Quote(ex.Message);
                throw new EurostatUnitException(
                    $"{what}: {reason}, after {_settings.RetryCount} retr(ies). Transient; the next slot retries.", ex);
            }

            var status = response.StatusCode;
            string? label = null;
            JsonStatStructure? structure = null;
            string? notJson = null;
            var brokenJson = false;

            if (status == 200)
            {
                if (!EurostatHttp.LooksLikeJsonObject(response.Body.Span))
                {
                    notJson = $"a body that is not JSON (media type {response.MediaType ?? "none"}): " +
                              EurostatHttp.Quote(EurostatHttp.Snippet(response.Body));
                }
                else
                {
                    try
                    {
                        structure = JsonStatDecoder.ReadStructure(response.Body);
                    }
                    catch (JsonException ex)
                    {
                        // Starts as JSON but does not parse or complete: a truncated or corrupt body.
                        brokenJson = true;
                        notJson = $"a JSON body that does not parse or ends early ({EurostatHttp.Quote(ex.Message)})";
                    }
                    catch (JsonStatFormatException ex)
                    {
                        throw new EurostatUnitException($"{what}: {ex.Message}. Nothing was staged.", ex);
                    }
                }

                if (notJson is not null)
                {
                    contentFailures++;
                    progress.LastProblem = $"HTTP 200 with {notJson}";

                    if (contentFailures > Math.Max(0, _settings.RetryCount))
                    {
                        // A truncated body fails the UNIT (design §4.2: truncation); only a maintenance
                        // page (HTML / not JSON at all) means the API is down for everyone and stops the run.
                        if (brokenJson)
                            throw new EurostatUnitException(
                                $"{what}: HTTP 200 with {notJson}, {contentFailures} time(s). A truncated or corrupt body: " +
                                "this unit fails and nothing was staged; the other datasets still run. The next slot retries.");

                        throw new EurostatRunStopException(
                            $"{what}: HTTP 200 with {notJson}, {contentFailures} time(s). Treated as a maintenance page: the unit " +
                            "fails and the run is STOPPED so the other datasets are not hammered. The next slot retries.");
                    }

                    progress.ContentRetries++;
                    var delay = EurostatHttp.Backoff(contentFailures, _settings.RetryDelayMs);
                    _logger.LogWarning("Eurostat {What}: HTTP 200 with {Problem}; re-requesting in {Delay}ms",
                        what, notJson, delay.TotalMilliseconds);
                    await _delay(delay, ct).ConfigureAwait(false);
                    continue;
                }

                if (structure!.Error is not { } error)
                    return new Download(response.Body, structure, resends, asyncClock?.Elapsed ?? TimeSpan.Zero);

                // An error delivered under 200 (not observed): classify by the inner status, as if it were HTTP.
                status = error.Status ?? 0;
                label = error.Label;
                _logger.LogWarning("Eurostat {What}: HTTP 200 carrying an error (status {Status}): {Label}",
                    what, status, EurostatHttp.Quote(label));
            }
            else
            {
                label = EurostatHttp.TryReadJsonError(response.Body)?.Label;
            }

            var quoted = label is not null ? EurostatHttp.Quote(label) : EurostatHttp.Describe(response.Body);

            switch (EurostatHttp.Classify(status, label))
            {
                case EurostatStatusAction.AsyncResend:
                    asyncClock ??= Stopwatch.StartNew();
                    if (resends >= maxResends ||
                        asyncClock.Elapsed + TimeSpan.FromSeconds(_settings.AsyncRetryDelaySeconds) >
                        TimeSpan.FromSeconds(_settings.AsyncMaxWaitSeconds))
                        throw new EurostatUnitException(
                            $"{what}: still asynchronous (413) after {resends} resend(s) over {asyncClock.Elapsed.TotalSeconds:N0}s " +
                            $"(AsyncMaxWaitSeconds {_settings.AsyncMaxWaitSeconds}). Transient; the next slot retries. Last answer: {quoted}");

                    resends++;
                    progress.AsyncResends = resends;
                    progress.LastProblem = $"HTTP {status} asynchronous extraction ({quoted})";
                    _logger.LogInformation(
                        "Eurostat {What}: 413 asynchronous extraction ({Label}); resend {Resend} of the identical URL in " +
                        "{Delay}s ({Elapsed:N0}s elapsed since the first 413)",
                        what, quoted, resends, _settings.AsyncRetryDelaySeconds, asyncClock.Elapsed.TotalSeconds);
                    await _delay(TimeSpan.FromSeconds(_settings.AsyncRetryDelaySeconds), ct).ConfigureAwait(false);
                    continue;

                case EurostatStatusAction.ExtractionTooBig:
                    throw new EurostatUnitException(
                        $"{what}: HTTP 413 EXTRACTION_TOO_BIG ({quoted}): {_dataset.Code} exceeds Eurostat's 5M-cell limit. Not " +
                        "retried. The slicing contingency (design §3.4: one siec code at a time, staged under one token, " +
                        "applied once) is not built in V1; see docs/runbooks/eurostat.md.");

                case EurostatStatusAction.RunStop:
                    throw new EurostatRunStopException(
                        $"{what}: HTTP {status} ({quoted}). A public API refused us (proxy, firewall or fair use); the run is " +
                        "stopped and nothing is retried.");

                case EurostatStatusAction.Transient:
                    throw new EurostatUnitException(
                        $"{what}: HTTP {status} ({quoted}) after {_settings.RetryCount} retr(ies). Transient; the next slot retries.");

                case EurostatStatusAction.Ok:
                    throw new EurostatUnitException($"{what}: HTTP 200 carrying an error with status 200 ({quoted}).");

                default:
                    throw new EurostatUnitException(
                        status is >= 300 and < 400
                            ? $"{what}: HTTP {status} redirect, not followed. Not retried."
                            : $"{what}: HTTP {status} ({quoted}). A deterministic refusal (404 = not disseminated, 400 = " +
                              "malformed request); not retried.");
            }
        }
    }

    // ---- stage ------------------------------------------------------------------------------

    /// <summary>
    /// Pass 2: every cell of <c>value</c>, then every status-only cell, staged in batches of
    /// <c>StageBatchRows</c>. Ends with the completeness proof (check 5); a failure throws and the
    /// caller discards the token, so nothing is ever applied from a short or inconsistent read.
    /// </summary>
    private async Task<EurostatRowBuilder> StageAllAsync(
        ReadOnlyMemory<byte> body, EurostatReleaseLayout layout, IStagedScopeSession session, CancellationToken ct)
    {
        var batchSize = Math.Max(1, _settings.StageBatchRows);
        var builder = new EurostatRowBuilder(layout);
        var cursor = new JsonStatCellReader(body);
        var cells = new JsonStatCell[batchSize];
        var batch = new List<object?[]>(batchSize);

        int read;
        while ((read = cursor.Read(cells)) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                batch.Add(builder.BuildValued(cells[i]));
                if (batch.Count >= batchSize)
                    await FlushAsync(session, batch, ct).ConfigureAwait(false);
            }
        }

        foreach (var row in builder.BuildStatusOnly())
        {
            batch.Add(row);
            if (batch.Count >= batchSize)
                await FlushAsync(session, batch, ct).ConfigureAwait(false);
        }

        await FlushAsync(session, batch, ct).ConfigureAwait(false);

        // ---- check 5: completeness, before anything is applied ----------------------------
        if (builder.ValuedRows == 0)
            throw new EurostatUnitException(
                $"{_dataset.Code}: HTTP 200 with no values (value: {{}}), the bad-filter shape (API §6.1). This loader sends no " +
                "filter, so it is vendor drift, and never an empty success. Nothing was applied.");

        if (builder.ValuedRows != layout.ObsCount)
            throw new EurostatUnitException(
                $"{_dataset.Code}: the payload has {builder.ValuedRows:N0} value(s) but its OBS_COUNT is {layout.ObsCount:N0}" +
                (layout.ProbeObsCount is { } p ? $" (dataflow {p:N0})" : string.Empty) +
                ". A truncated or inconsistent body; nothing was applied.");

        var expected = builder.ValuedRows + builder.StatusOnlyRows;
        if (session.StagedRows != expected)
            throw new EurostatUnitException(
                $"{_dataset.Code}: {session.StagedRows:N0} row(s) staged for {expected:N0} decoded. Nothing was applied.");

        return builder;
    }

    private static async Task FlushAsync(IStagedScopeSession session, List<object?[]> batch, CancellationToken ct)
    {
        if (batch.Count == 0) return;
        await session.StageAsync(batch, ct).ConfigureAwait(false);
        batch.Clear();
    }

    // ---- apply ------------------------------------------------------------------------------

    /// <summary>
    /// The apply's scope parameters (bound BY NAME; <c>sql/Eurostat/003</c>). The writer adds
    /// <c>@LoadToken</c>, <c>@ExpectedRows</c> (= rows staged), <c>@MaxDeleteFraction</c> (here the CELL
    /// cap, <c>MaxCellWithdrawFraction</c>) and <c>@ShrinkExempt</c> (always 0: Eurostat has no exempt
    /// scope). <c>@MaxCellWithdrawFraction</c> is left NULL so <c>@MaxDeleteFraction</c> governs.
    /// </summary>
    internal StagedScopeApplyRequest ApplyRequest(
        EurostatWorkUnit unit, EurostatReleaseLayout layout, EurostatRowBuilder builder, Guid runId)
    {
        var parameters = new List<StagedScopeParameter>
        {
            new("@ExpectedValues", SqlDbType.Int, checked((int)builder.ValuedRows)),
            new("@UpdateData", SqlDbType.DateTimeOffset, layout.Token.UpdateData),
            new("@UpdateStructure", SqlDbType.DateTimeOffset, layout.Token.UpdateStructure),
            new("@PeriodOldest", SqlDbType.Date, layout.PeriodOldest),
            new("@PeriodLatest", SqlDbType.Date, layout.PeriodLatest),
            new("@DsdVersion", SqlDbType.VarChar, layout.DsdVersion, Size: EurostatReleaseLayout.MaxDsdVersionLength),
            new("@TitleEn", SqlDbType.NVarChar, layout.Title, Size: EurostatReleaseLayout.MaxTitleLength),
            new("@Codes", SqlDbType.Structured, layout.CodesTable),
            new("@StatusLabels", SqlDbType.Structured, layout.StatusLabelsTable),
            new("@LoadKind", SqlDbType.VarChar, unit.LoadKind, Size: 10),
            new("@RunId", SqlDbType.UniqueIdentifier, runId),
            new("@MaxStructuralWithdrawFraction", SqlDbType.Decimal, _settings.MaxStructuralWithdrawFraction, Precision: 9, Scale: 6),
            new("@AllowOlderRelease", SqlDbType.Bit, unit.AllowOlderRelease)
        };

        return new StagedScopeApplyRequest(
            parameters,
            MaxDeleteFraction: _settings.MaxCellWithdrawFraction,
            ShrinkExempt: false,
            ScopeDescription: $"{_dataset.Code} {unit.LoadKind} {layout.Token}");
    }

    private string DescribeApplyFailure(StagedScopeApplyException ex) => ex.Kind switch
    {
        StagedScopeFailureKind.ShrinkGuard =>
            $"{_dataset.Code}: WITHDRAWAL GUARD. {ex.Message} Nothing changed. The stage is KEPT for diagnosis " +
            "(arm.StageHold); see docs/runbooks/eurostat.md (withdrawal-guard trip). If the removal is real, raise " +
            "MaxCellWithdrawFraction / MaxStructuralWithdrawFraction for one release.",
        _ => $"{_dataset.Code}: the apply refused ({ex.Kind}, error {ex.SqlErrorNumber}): {ex.Message} Nothing changed; " +
             "the stage was discarded."
    };
}
