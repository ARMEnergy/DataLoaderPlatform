using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace DataLoader.Hyperion;

/// <summary>What one unit read and wrote.</summary>
internal sealed record HyperionReadResult(int RowsRead, int RowsChanged, bool EmptyRead, string? Note = null);

/// <summary>
/// Reads one work unit page by page (<c>pagination.start</c> offsets of the vendor's fixed
/// 10,000-row pages), converting and validating every row, and hands rows to the sink in
/// <c>BatchSize</c> batches AS THEY ARRIVE (docs/design/Hyperion.md §2–4).
///
/// <para>
/// <b>Streaming, unlike GridStatusIO.</b> A ProductionByWell month is up to ~1M rows and a
/// ShortTermForecast vintage month ~760k, so a unit is never held in memory. That is safe
/// because every merge is an upsert on the key: a unit that fails half-way leaves correct
/// rows behind and is retried whole. Paging is still checked over the WHOLE unit — a key
/// repeated on any page, or a row count that does not match the first page's
/// <c>total_count</c>, fails it.
/// </para>
/// </summary>
internal sealed class HyperionSourceReader
{
    private const int MaxDetailChars = 300;

    private readonly HyperionEndpoint _endpoint;
    private readonly HttpClient _http;
    private readonly HyperionSettings _settings;
    private readonly HyperionRequestThrottle _throttle;
    private readonly HyperionRowBuilder _builder;
    private readonly IHyperionVintageStore? _vintages;
    private readonly HyperionRunGuard? _guard;
    private readonly ILogger _logger;

    public HyperionSourceReader(
        HyperionEndpoint endpoint, HttpClient http, HyperionSettings settings, HyperionRequestThrottle throttle,
        ILogger logger, IHyperionVintageStore? vintages = null, HyperionRunGuard? guard = null)
    {
        _endpoint = endpoint;
        _http = http;
        _settings = settings;
        _throttle = throttle;
        _builder = new HyperionRowBuilder(endpoint.Table);
        _vintages = vintages;
        _guard = guard;
        _logger = logger;
    }

    public async Task<HyperionReadResult> ReadAsync(
        HyperionWorkUnit unit,
        Func<IReadOnlyList<HyperionRow>, CancellationToken, Task<int>> write,
        CancellationToken ct)
    {
        var columns = _endpoint.Table.Columns;
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var unknown = new SortedSet<string>(StringComparer.Ordinal);
        var buffer = new List<HyperionRow>(Math.Max(1, _settings.BatchSize));
        var maxPages = Math.Max(1, _settings.MaxPages);
        var batchSize = Math.Max(1, _settings.BatchSize);

        long total = -1;
        var read = 0;
        var changed = 0;
        DateTime? vintage = null;

        for (var page = 1; ; page++)
        {
            ct.ThrowIfCancellationRequested();

            if (page > maxPages)
                throw new HyperionContractException(
                    $"{unit.DisplayName}: {read:N0} of {total:N0} row(s) read after {maxPages} page(s) (MaxPages). " +
                    "Narrow the unit or raise MaxPages; the rows already merged are kept and the unit is retried.");

            using var document = await FetchPageAsync(unit, page, start: read, ct).ConfigureAwait(false);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
                throw Contract(unit, page, "response is not a JSON object");
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                throw Contract(unit, page, "response has no 'data' array");

            if (page == 1)
            {
                // ⚠ total_count is only meaningful at start=0 (at start=20000 the vendor answered
                // total_count: 1 for a 23,526-row query), so it is read here and never again.
                // ⚠ A malformed request answers 200 with "pagination": {} - not an empty window.
                total = ReadTotalCount(root, unit);
            }

            var present = new bool[columns.Length];
            var rowsOnPage = 0;
            var pageRows = new List<HyperionRow>(data.GetArrayLength());
            foreach (var element in data.EnumerateArray())
            {
                rowsOnPage++;
                var where = $"page {page} row {rowsOnPage}";
                var row = _builder.Build(element, _settings.FailOnUnknownColumns, unknown, where, present);

                EnsureInWindow(unit, row, where);

                if (_endpoint.Mode == HyperionMode.ForecastMonth)
                    vintage = EnsureOneVintage(unit, row, vintage, where);

                var key = _builder.KeyToken(row);
                if (!seenKeys.Add(key))
                    throw new HyperionContractException(
                        $"{unit.DisplayName} {where}: key " +
                        $"({string.Join(", ", _builder.KeyIndexes.Select(i => columns[i].Field))}) = " +
                        $"[{key.Replace('\u001F', '|')}] was already returned in this unit (compared as SQL compares: " +
                        "case-insensitive, trailing spaces ignored). Offset paging is unstable or the key is not " +
                        "unique; the unit is retried.");

                pageRows.Add(row);
            }

            // ⚠ A registry column the vendor stopped sending would arrive as NULL on every row and
            // the merge would overwrite stored values with NULL - silently. Absent from EVERY row of
            // a page = a contract change, not data.
            if (rowsOnPage > 0)
            {
                var missing = Enumerable.Range(0, columns.Length)
                    .Where(i => !present[i] && !columns[i].IsKey)
                    .Select(i => columns[i].Field)
                    .ToList();
                if (missing.Count > 0)
                    throw Contract(unit, page,
                        $"field(s) {string.Join(", ", missing)} absent from all {rowsOnPage} row(s). Merging would " +
                        "overwrite stored values with NULL; the vendor dropped or renamed a field (re-run " +
                        "scripts\\Generate-HyperionArmSchema.ps1)");
            }

            // ShortTermForecast: decide on page 1 whether this vintage needs reading at all.
            if (page == 1 && _endpoint.Mode == HyperionMode.ForecastMonth && vintage is { } v && total > 0)
            {
                var stop = await VintageDecisionAsync(unit, v, total, ct).ConfigureAwait(false);
                if (stop is not null) return stop;
            }

            read += rowsOnPage;
            buffer.AddRange(pageRows);
            while (buffer.Count >= batchSize)
            {
                var batch = buffer.GetRange(0, batchSize);
                buffer.RemoveRange(0, batchSize);
                changed += await write(batch, ct).ConfigureAwait(false);
            }

            if (read > total)
                throw Contract(unit, page,
                    $"{read:N0} row(s) returned, more than the first page's total_count {total:N0}; paging is unstable");
            if (read == total) break;
            if (rowsOnPage == 0)
                throw Contract(unit, page,
                    $"empty page at start={read:N0} before total_count {total:N0} was reached; paging is unstable");
        }

        if (buffer.Count > 0)
            changed += await write(buffer, ct).ConfigureAwait(false);

        if (unknown.Count > 0)
            _logger.LogWarning(
                "Hyperion {Unit}: ignored {Count} field(s) not in the registry ({Fields}) because " +
                "FailOnUnknownColumns=false. Re-run scripts\\Generate-HyperionArmSchema.ps1 to load them.",
                unit.DisplayName, unknown.Count, string.Join(", ", unknown));

        if (read == 0)
        {
            // ⚠ The vendor answers a window it has nothing for with 200 and total_count 0. For a
            // unit that must have data that is an outage, and recording it done would lose the
            // window (a settled unit is never re-read), so it fails and is retried.
            if (unit.EmptyFails)
                throw new HyperionContractException(
                    $"{unit.DisplayName}: the vendor returned no rows for a window that must have data " +
                    $"({Window(unit)}). Failing so the unit is retried rather than recorded as done.");
            return new HyperionReadResult(0, 0, EmptyRead: true);
        }

        return new HyperionReadResult(read, changed, EmptyRead: false);
    }

    /// <summary>
    /// ShortTermForecast, design §4: null = read every page; otherwise the unit succeeds now.
    /// </summary>
    private async Task<HyperionReadResult?> VintageDecisionAsync(
        HyperionWorkUnit unit, DateTime vintage, long total, CancellationToken ct)
    {
        var month = unit.From!.Value.Date;
        var cutoff = month.AddDays(Math.Max(1, _settings.VintageCutoffDays));

        // Vintages are stamped around month end, sometimes on the 1st (dbo: 2026-09-01 loaded for
        // September), and occasionally late. Only one dated past mid-month is next month's.
        if (vintage >= cutoff)
        {
            var note = $"vintage {HyperionTime.IsoDate(vintage)} is on/after the cutoff {HyperionTime.IsoDate(cutoff)}, " +
                       $"so it is the NEXT month's (published early); month {HyperionTime.Month(month)} keeps the " +
                       "vintage it already has. Nothing read";
            _logger.LogInformation("Hyperion {Unit}: {Note}", unit.DisplayName, note);
            return new HyperionReadResult(0, 0, EmptyRead: false, note);
        }

        if (_vintages is null) return null;

        var held = await _vintages.CountAsync(month, vintage, ct).ConfigureAwait(false);
        if (held < total) return null;

        var complete = $"vintage {HyperionTime.IsoDate(vintage)} already complete in arm ({held:N0} row(s), vendor " +
                       $"total_count {total:N0}); no further pages read";
        if (held > total)
            _logger.LogWarning("Hyperion {Unit}: arm holds MORE rows than the vendor now returns for vintage " +
                               "{Vintage} ({Held:N0} vs {Total:N0}); the extra rows are kept",
                unit.DisplayName, HyperionTime.IsoDate(vintage), held, total);
        _logger.LogInformation("Hyperion {Unit}: {Note}", unit.DisplayName, complete);
        return new HyperionReadResult(0, 0, EmptyRead: false, complete);
    }

    private DateTime EnsureOneVintage(HyperionWorkUnit unit, HyperionRow row, DateTime? vintage, string where)
    {
        if (row.Values[_builder.VintageIndex] is not DateTime v)
            throw new HyperionContractException($"{unit.DisplayName} {where}: {HyperionVintage.Field} is null");
        if (vintage is { } seen && seen != v)
            throw new HyperionContractException(
                $"{unit.DisplayName} {where}: {HyperionVintage.Field} {HyperionTime.IsoDate(v)} differs from " +
                $"{HyperionTime.IsoDate(seen)} earlier in this unit. The vendor served two vintages for one month " +
                "(only the latest was ever observed); the vintage rule cannot apply, so the unit fails.");
        return v;
    }

    private void EnsureInWindow(HyperionWorkUnit unit, HyperionRow row, string where)
    {
        if (_builder.WindowIndex < 0 || unit.From is null || unit.To is null) return;

        var value = row.Values[_builder.WindowIndex];
        if (value is not DateTime d)
            throw new HyperionContractException(
                $"{unit.DisplayName} {where}: window field {_endpoint.Table.WindowField} is null, so the row " +
                "cannot be checked against the requested window.");

        if (d.Date < unit.From.Value.Date || d.Date > unit.To.Value.Date)
            throw new HyperionContractException(
                $"{unit.DisplayName} {where}: {_endpoint.Table.WindowField} = {HyperionTime.IsoDate(d)} is outside " +
                $"the requested window {Window(unit)}. The vendor clamped or ignored the window; the unit fails.");
    }

    private static long ReadTotalCount(JsonElement root, HyperionWorkUnit unit)
    {
        if (!root.TryGetProperty("pagination", out var p) || p.ValueKind != JsonValueKind.Object ||
            !p.TryGetProperty("total_count", out var t) || t.ValueKind != JsonValueKind.Number ||
            !t.TryGetInt64(out var total) || total < 0)
            throw Contract(unit, 1,
                "first page has no numeric pagination.total_count. The vendor answers a MALFORMED request with " +
                "HTTP 200 and \"pagination\": {} - this is not an empty window");
        return total;
    }

    /// <summary>
    /// Fetches, downloads and parses ONE page, retrying the body half (the Polly policy covers
    /// status codes and the time to HEADERS only). Each attempt bounds the body read with
    /// <c>HttpTimeoutSeconds</c>; truncated or stalled bodies retry up to <c>RetryCount</c> times.
    /// </summary>
    private async Task<JsonDocument> FetchPageAsync(HyperionWorkUnit unit, int page, int start, CancellationToken ct)
    {
        var retries = Math.Max(0, _settings.RetryCount);

        for (var attempt = 0; ; attempt++)
        {
            await _throttle.WaitAsync(ct).ConfigureAwait(false);

            string? transient;
            try
            {
                var document = await FetchOnceAsync(unit, page, start, ct).ConfigureAwait(false);
                transient = BlankPageReason(document.RootElement, page, start);
                if (transient is null) return document;
                document.Dispose();
            }
            catch (BodyReadTimeoutException)
            {
                transient = $"body download exceeded HttpTimeoutSeconds ({_settings.HttpTimeoutSeconds}s)";
            }
            catch (IOException ex)
            {
                transient = $"body download failed ({ex.GetType().Name}: {HyperionHttp.Redact(ex.Message, _settings.AccessKey)})";
            }
            catch (JsonException ex)
            {
                transient = $"response body is not valid JSON, likely truncated ({HyperionHttp.Redact(ex.Message, _settings.AccessKey)})";
            }

            if (attempt >= retries)
                throw Contract(unit, page, $"{transient}; gave up after {attempt + 1} attempt(s)");

            var delay = HyperionHttp.Backoff(attempt + 1, _settings.RetryDelayMs);
            _logger.LogWarning("Hyperion {Unit} page {Page}: {Reason}; retry {Attempt} in {Delay}ms",
                unit.DisplayName, page, transient, attempt + 1, delay.TotalMilliseconds);
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// ⚠ The vendor intermittently answers a page that HAS rows with HTTP 200 and
    /// <c>{"data":[],"pagination":{}}</c>; asked again, the same page returns its 10,000 rows
    /// (live, 2026-12-03: ShortTermForecast 2026-12, 758,301 rows, failed at start=40,000 in a
    /// run and at start=50,000 in a probe, both fine on the next request). So an empty page
    /// is retried when it cannot be a legitimate answer: any page after the first (a unit
    /// stops requesting once it has read total_count rows), or a first page without a numeric
    /// total_count. A real empty window answers <c>total_count: 0</c> and is not retried.
    /// A persistently malformed request still fails, after <c>RetryCount</c> retries.
    /// </summary>
    internal static string? BlankPageReason(JsonElement root, int page, int start)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array ||
            data.GetArrayLength() > 0)
            return null;

        var hasTotal = root.TryGetProperty("pagination", out var p) && p.ValueKind == JsonValueKind.Object &&
                       p.TryGetProperty("total_count", out var t) && t.ValueKind == JsonValueKind.Number;
        if (page > 1)
            return $"empty page at start={start:N0} before the first page's total_count was reached " +
                   $"(pagination {(hasTotal ? "present" : "empty")}); the vendor serves these intermittently";
        return hasTotal
            ? null
            : "empty first page with no pagination.total_count (\"pagination\": {}); intermittent, or a malformed request";
    }

    private sealed class BodyReadTimeoutException : Exception { }

    private async Task<JsonDocument> FetchOnceAsync(HyperionWorkUnit unit, int page, int start, CancellationToken ct)
    {
        var uri = $"{_settings.BaseUrl.TrimEnd('/')}/{Uri.EscapeDataString(_endpoint.Name)}";
        var body = BuildRequestBody(unit, start);
        _logger.LogDebug("Hyperion POST {Uri} {Body}", uri, body);   // the key is a header, never in either

        using var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("access_key", _settings.AccessKey);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                                        .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            throw await StatusFailureAsync(unit, page, response, ct).ConfigureAwait(false);

        using var bodyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bodyCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _settings.HttpTimeoutSeconds)));
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(bodyCts.Token).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(stream, default, bodyCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && bodyCts.IsCancellationRequested)
        {
            throw new BodyReadTimeoutException();
        }
    }

    /// <summary>
    /// The JSON body. Dates are invariant <c>yyyy-MM-dd</c>; <c>end_date</c> is INCLUSIVE. An
    /// endpoint without a window field sends only the pagination.
    /// </summary>
    internal string BuildRequestBody(HyperionWorkUnit unit, int start)
    {
        var startText = start.ToString(CultureInfo.InvariantCulture);
        if (_endpoint.Table.WindowField is null || unit.From is null || unit.To is null)
            return $"{{\"pagination\":{{\"start\":{startText}}}}}";

        if (unit.From.Value.Date > unit.To.Value.Date)
            // The vendor answers a reversed range with 200 and nothing - indistinguishable from empty.
            throw new InvalidOperationException($"{unit.DisplayName}: reversed window {Window(unit)}.");

        return $"{{\"start_date\":\"{HyperionTime.IsoDate(unit.From.Value)}\"," +
               $"\"end_date\":\"{HyperionTime.IsoDate(unit.To.Value)}\"," +
               $"\"pagination\":{{\"start\":{startText}}}}}";
    }

    private async Task<Exception> StatusFailureAsync(
        HyperionWorkUnit unit, int page, HttpResponseMessage response, CancellationToken ct)
    {
        var status = (int)response.StatusCode;

        // Auto-redirect is OFF (the module's primary handler): .NET strips only Authorization on
        // a redirect, so following one would re-send access_key to whatever host it names.
        if (status is >= 300 and < 400)
        {
            var location = response.Headers.Location;
            var target = location is null ? "no Location" :
                location.IsAbsoluteUri ? $"{location.Scheme}://{location.Host}{location.AbsolutePath}" :
                location.OriginalString.Split('?', '#')[0];
            return new HttpRequestException(
                $"Hyperion {unit.DisplayName} page {page}: HTTP {status} redirect to {target} was NOT followed " +
                "(the access_key header would be re-sent to the redirect target). Check BaseUrl.",
                null, response.StatusCode);
        }

        var detail = await ReadDetailAsync(response, ct).ConfigureAwait(false);
        var hint = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized =>
                " - the access key was refused (check core.Param(LoaderName='Hyperion', ParamName='AccessKey')); " +
                "run stopped, every endpoint shares the key",
            HttpStatusCode.NotFound => " - the endpoint does not exist at the vendor",
            HttpStatusCode.Forbidden => " - the key is not entitled to this endpoint",
            HttpStatusCode.BadRequest => " - the vendor rejected the request body",
            _ => " - retries exhausted"
        };

        var message = HyperionHttp.Redact(
            $"Hyperion {unit.DisplayName} page {page}: HTTP {status}{hint}." +
            (detail.Length > 0 ? $" Vendor detail: {detail}" : string.Empty),
            _settings.AccessKey);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            _guard?.Trip(message);
            _logger.LogError("Hyperion: stopping the run - {Message}", message);
        }

        return new HttpRequestException(message, null, response.StatusCode);
    }

    /// <summary>The vendor's response text, redacted, whitespace-collapsed and capped; never masks the status.</summary>
    private async Task<string> ReadDetailAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, Math.Min(30, _settings.HttpTimeoutSeconds))));
            var body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body)) return string.Empty;
            var text = HyperionHttp.Redact(string.Join(' ', body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)),
                _settings.AccessKey);
            return text.Length <= MaxDetailChars ? text : text[..MaxDetailChars] + "…";
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return string.Empty;
        }
    }

    private static string Window(HyperionWorkUnit unit) =>
        unit.From is null ? "no window" : $"[{HyperionTime.IsoDate(unit.From.Value)}, {HyperionTime.IsoDate(unit.To!.Value)}]";

    private static HyperionContractException Contract(HyperionWorkUnit unit, int page, string message) =>
        new($"{unit.DisplayName} page {page}: {message}.");
}
