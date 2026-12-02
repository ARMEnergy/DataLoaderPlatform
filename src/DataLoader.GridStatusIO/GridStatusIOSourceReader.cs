using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using DataLoader.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace DataLoader.GridStatusIO;

/// <summary>
/// Reads one work unit: pages the dataset's <c>/query</c> endpoint until
/// <c>meta.hasNextPage</c> is false, converting and validating every row
/// (docs/design/GridStatusIO.md §4.2–4.5).
///
/// <para>
/// The whole unit is validated BEFORE anything is written — a repeated key on page 3 fails the
/// unit with nothing merged, rather than after pages 1-2 were already stored. Units are small
/// (a Central day of 5-minute data, one UTC hour, or a snapshot window) so holding one in
/// memory is cheap.
/// </para>
/// </summary>
internal sealed class GridStatusIOSourceReader : ISourceReader<GridStatusIOWorkUnit, GridStatusIORow>
{
    private const int MaxDetailChars = 300;

    private readonly GridStatusIODataset _dataset;
    private readonly HttpClient _http;
    private readonly GridStatusIOSettings _settings;
    private readonly GridStatusIORequestThrottle _throttle;
    private readonly GridStatusIORowBuilder _builder;
    private readonly GridStatusIOQuotaGuard? _quota;
    private readonly ILogger _logger;

    public GridStatusIOSourceReader(
        GridStatusIODataset dataset, HttpClient http, GridStatusIOSettings settings,
        GridStatusIORequestThrottle throttle, ILogger logger, GridStatusIOQuotaGuard? quota = null)
    {
        _dataset = dataset;
        _http = http;
        _settings = settings;
        _throttle = throttle;
        _builder = new GridStatusIORowBuilder(dataset.Table);
        _quota = quota;
        _logger = logger;
    }

    public async Task<IReadOnlyList<GridStatusIORow>> ReadAsync(GridStatusIOWorkUnit unit, CancellationToken ct)
    {
        var rows = new List<GridStatusIORow>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var unknown = new SortedSet<string>(StringComparer.Ordinal);
        var maxPages = Math.Max(1, _settings.MaxPages);
        var columns = _dataset.Table.Columns;

        for (var page = 1; ; page++)
        {
            ct.ThrowIfCancellationRequested();

            if (page > maxPages)
                throw new GridStatusIOContractException(
                    $"{unit.DisplayName}: still hasNextPage after {maxPages} page(s) of " +
                    $"{_settings.EffectivePageSize:N0} (MaxPages). Narrow the unit or raise MaxPages; " +
                    "nothing from this unit was written.");

            using var document = await FetchPageAsync(unit, page, ct).ConfigureAwait(false);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
                throw Contract(unit, page, "response is not a JSON object");

            if (root.TryGetProperty("status_code", out var statusCode) &&
                statusCode.ValueKind == JsonValueKind.Number &&
                statusCode.TryGetInt32(out var code) && code != 200)
                throw Contract(unit, page, $"envelope status_code is {code}");

            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                throw Contract(unit, page, "response has no 'data' array");

            var present = new bool[columns.Length];
            var rowsOnPage = 0;
            foreach (var element in data.EnumerateArray())
            {
                rowsOnPage++;
                var where = $"page {page} row {rowsOnPage}";

                var row = _builder.Build(element, unit.ReportDay, _settings.FailOnUnknownColumns, unknown, where, present);

                if (_dataset.CheckTimeWindow)
                    EnsureInWindow(unit, row, where);

                // A key seen twice — within a page or across pages, compared AS SQL WILL — means
                // unstable paging (the NUCORE ~2.6% silent loss) or a key that does not identify a
                // row. Either way merging would lose or overwrite data, so the unit fails.
                var key = _builder.KeyToken(row);
                if (!seenKeys.Add(key))
                    throw new GridStatusIOContractException(
                        $"{unit.DisplayName} {where}: primary key " +
                        $"({string.Join(", ", _builder.KeyIndexes.Select(i => columns[i].SqlName))}) = " +
                        $"[{key.Replace('\u001F', '|')}] was already returned in this unit (compared as SQL " +
                        "compares: case-insensitive, trailing spaces ignored, DATETIME rounded). Paging is " +
                        "unstable or the key is not unique; nothing from this unit was written.");

                rows.Add(row);
            }

            // ⚠ A registry column the vendor stopped sending would arrive as NULL on every row,
            // and the merge's EXCEPT update would then overwrite the stored values with NULL —
            // silently. A column absent from EVERY row of a page is a contract change, not data.
            if (rowsOnPage > 0)
            {
                var missing = Enumerable.Range(0, columns.Length)
                    .Where(i => !present[i] && !columns[i].IsKey && columns[i].Source == GridStatusIOColumnSource.Json)
                    .Select(i => columns[i].JsonName!)
                    .ToList();
                if (missing.Count > 0)
                    throw Contract(unit, page,
                        $"registry column(s) {string.Join(", ", missing)} absent from all {rowsOnPage} row(s). " +
                        "Merging would overwrite stored values with NULL; the vendor dropped or renamed a field " +
                        "(re-run scripts\\Generate-GridStatusIOArmSchema.ps1). Nothing from this unit was written");
            }

            var hasNext = ReadHasNextPage(root, unit, page);
            if (!hasNext) break;

            if (rowsOnPage == 0)
                throw Contract(unit, page, "hasNextPage is true on an EMPTY page; paging would never end");
        }

        if (unknown.Count > 0)
            _logger.LogWarning(
                "GridStatusIO {Unit}: ignored {Count} field(s) not in the registry ({Fields}) because " +
                "FailOnUnknownColumns=false. Re-run scripts\\Generate-GridStatusIOArmSchema.ps1 to load them.",
                unit.DisplayName, unknown.Count, string.Join(", ", unknown));

        if (rows.Count == 0)
        {
            // ⚠ An empty SETTLED unit (or snapshot) would be recorded done forever, so a vendor
            // ingestion outage answering 200 data:[] would lose that window permanently. A HOT
            // interval unit may be empty because of ingestion lag; it is re-read on later runs.
            // The work-unit provider decides per unit (EmptyFails); the fallback is the rule for
            // hand-built units.
            var emptyFails = unit.EmptyFails ??
                             (!unit.IsHot || _dataset.Mode == GridStatusIOMode.DailySnapshot);
            if (_dataset.ExpectsRows && emptyFails)
                throw new GridStatusIOContractException(
                    $"{unit.DisplayName}: expected rows for a past window " +
                    $"[{GridStatusIOTime.IsoUtc(unit.StartUtc)}, {GridStatusIOTime.IsoUtc(unit.EndUtc)}); " +
                    "vendor returned none. Failing so the unit is retried rather than recorded as done.");

            _logger.LogDebug("GridStatusIO {Unit}: no rows (hot window, re-read later)", unit.DisplayName);
        }

        return rows;
    }

    private void EnsureInWindow(GridStatusIOWorkUnit unit, GridStatusIORow row, string where)
    {
        if (row.Values[_builder.TimeColumnIndex] is not DateTime t) return; // null key is caught earlier

        if (t < unit.StartUtc || t >= unit.EndUtc)
            throw new GridStatusIOContractException(
                $"{unit.DisplayName} {where}: {_dataset.Table.TimeColumn} = " +
                $"{t.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)} is outside the requested " +
                $"window [{GridStatusIOTime.IsoUtc(unit.StartUtc)}, {GridStatusIOTime.IsoUtc(unit.EndUtc)}). " +
                "The vendor clamped or ignored the window; nothing from this unit was written.");
    }

    private static bool ReadHasNextPage(JsonElement root, GridStatusIOWorkUnit unit, int page)
    {
        // Paging is signalled ONLY here (a page silently caps at 100,000 rows), so a missing
        // flag is not "no more pages" — it is an envelope we do not understand.
        if (!root.TryGetProperty("meta", out var meta) || meta.ValueKind != JsonValueKind.Object ||
            !meta.TryGetProperty("hasNextPage", out var flag) ||
            flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw Contract(unit, page, "response has no boolean meta.hasNextPage; cannot tell whether rows remain");

        return flag.ValueKind == JsonValueKind.True;
    }

    /// <summary>
    /// Fetches, downloads and parses ONE page, retrying the body half.
    ///
    /// <para>
    /// ⚠ The Polly policy on the client covers status codes and the time to HEADERS only
    /// (<see cref="HttpCompletionOption.ResponseHeadersRead"/>). The body download sits outside
    /// it, so without this loop a stalled body would be bounded only by the unit budget and a
    /// truncated one (IOException / HttpIOException / JsonException mid-stream) would never be
    /// retried. Here each attempt bounds the body read with <c>HttpTimeoutSeconds</c> and treats
    /// those failures as transient, up to <c>RetryCount</c> extra attempts with the same backoff.
    /// Status-code failures (400/401/403/404/3xx, or 5xx after Polly gave up) are NOT retried
    /// again here.
    /// </para>
    /// </summary>
    private async Task<JsonDocument> FetchPageAsync(GridStatusIOWorkUnit unit, int page, CancellationToken ct)
    {
        var retries = Math.Max(0, _settings.RetryCount);

        for (var attempt = 0; ; attempt++)
        {
            await _throttle.WaitAsync(ct).ConfigureAwait(false);

            string? transient;
            try
            {
                return await FetchOnceAsync(unit, page, ct).ConfigureAwait(false);
            }
            catch (BodyReadTimeoutException)
            {
                transient = $"body download exceeded HttpTimeoutSeconds ({_settings.HttpTimeoutSeconds}s)";
            }
            catch (IOException ex) // includes HttpIOException
            {
                transient = $"body download failed ({ex.GetType().Name}: {GridStatusIOHttp.Redact(ex.Message, _settings.ApiKey)})";
            }
            catch (JsonException ex)
            {
                transient = $"response body is not valid JSON, likely truncated ({GridStatusIOHttp.Redact(ex.Message, _settings.ApiKey)})";
            }

            if (attempt >= retries)
                throw Contract(unit, page, $"{transient}; gave up after {attempt + 1} attempt(s)");

            var delay = GridStatusIOHttp.Backoff(attempt + 1, _settings.RetryDelayMs);
            _logger.LogWarning("GridStatusIO {Unit} page {Page}: {Reason}; retry {Attempt} in {Delay}ms",
                unit.DisplayName, page, transient, attempt + 1, delay.TotalMilliseconds);
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }

    private sealed class BodyReadTimeoutException : Exception { }

    private async Task<JsonDocument> FetchOnceAsync(GridStatusIOWorkUnit unit, int page, CancellationToken ct)
    {
        var uri = BuildRequestUri(unit, page);

        // The key is a header, so the URI carries no secret and is safe to log.
        _logger.LogDebug("GridStatusIO GET {Uri}", uri);

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.TryAddWithoutValidation("x-api-key", _settings.ApiKey);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                                        .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            throw await StatusFailureAsync(unit, page, response, ct).ConfigureAwait(false);

        // The body budget starts once headers are in; the header half is bounded per attempt
        // by the Polly policy, and bounding it here as well would cut Polly's own retries short.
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

    private async Task<Exception> StatusFailureAsync(
        GridStatusIOWorkUnit unit, int page, HttpResponseMessage response, CancellationToken ct)
    {
        var status = (int)response.StatusCode;

        // Auto-redirect is OFF (the module's primary handler): .NET strips only Authorization on
        // a redirect, so following one would re-send x-api-key to whatever host it names.
        if (status is >= 300 and < 400)
        {
            var location = response.Headers.Location;
            var target = location is null ? "no Location" :
                location.IsAbsoluteUri ? $"{location.Scheme}://{location.Host}{location.AbsolutePath}" :
                location.OriginalString.Split('?', '#')[0];
            return new HttpRequestException(
                GridStatusIOHttp.Redact(
                    $"GridStatusIO {unit.DisplayName} page {page}: HTTP {status} redirect to {target} was NOT " +
                    "followed (the x-api-key header would be re-sent to the redirect target). Check BaseUrl.",
                    _settings.ApiKey),
                null, response.StatusCode);
        }

        var detail = await ReadDetailAsync(response, ct).ConfigureAwait(false);
        var quotaExhausted = IsQuotaRefusal(response.StatusCode, detail);
        var hint = response.StatusCode switch
        {
            HttpStatusCode.BadRequest =>
                " - deterministic, not retried: GridStatus answers an INVALID API KEY with 400 " +
                "(check core.Param(LoaderName='GridStatusIO', ParamName='ApiKey')) as well as a bad " +
                "parameter (page_size > 100000, a bad filter)",
            HttpStatusCode.Unauthorized => " - the x-api-key header is missing",
            HttpStatusCode.TooManyRequests =>
                " - RATE LIMIT on the shared API key; run stopped, remaining units resume next run" +
                RetryAfterText(response),
            HttpStatusCode.Forbidden when quotaExhausted =>
                " - REQUEST QUOTA exhausted on the shared API key (not an entitlement problem); run " +
                "stopped, remaining units resume once the vendor resets the quota",
            HttpStatusCode.Forbidden => " - the key is not entitled to this dataset",
            HttpStatusCode.NotFound => " - the dataset no longer exists at the vendor",
            _ => " - retries exhausted"
        };

        var message = GridStatusIOHttp.Redact(
            $"GridStatusIO {unit.DisplayName} page {page}: HTTP {status}{hint}." +
            (detail.Length > 0 ? $" Vendor detail: {detail}" : string.Empty),
            _settings.ApiKey);

        if (quotaExhausted)
        {
            _quota?.Trip(message);
            _logger.LogError("GridStatusIO: stopping the run - {Message}", message);
        }

        return new HttpRequestException(message, null, response.StatusCode);
    }

    /// <summary>
    /// The key, not this request, is refused: every 429, and a 403 whose detail speaks of a
    /// LIMIT ("API requests limit reached. Usage: 10,000, Limit: 1,000"). A 403 without that
    /// wording is an entitlement refusal for one dataset and must not stop the others.
    /// </summary>
    internal static bool IsQuotaRefusal(HttpStatusCode status, string? detail) =>
        status == HttpStatusCode.TooManyRequests ||
        (status == HttpStatusCode.Forbidden && detail is not null &&
         detail.Contains("limit", StringComparison.OrdinalIgnoreCase));

    private static string RetryAfterText(HttpResponseMessage response)
    {
        var ra = response.Headers.RetryAfter;
        if (ra?.Delta is { } delta)
            return $" (vendor Retry-After: {delta.TotalSeconds.ToString("N0", CultureInfo.InvariantCulture)}s)";
        if (ra?.Date is { } date)
            return $" (vendor Retry-After: {date.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)})";
        return string.Empty;
    }

    /// <summary>
    /// The vendor's own <c>detail</c> text ("Invalid API key.", "Page size must be ≤ 100000"),
    /// redacted and capped. Anything unreadable yields empty — a diagnostic must never mask
    /// the status it is decorating.
    /// </summary>
    private async Task<string> ReadDetailAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, Math.Min(30, _settings.HttpTimeoutSeconds))));
            var body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body)) return string.Empty;

            string text;
            try
            {
                using var doc = JsonDocument.Parse(body);
                text = doc.RootElement.ValueKind == JsonValueKind.Object &&
                       doc.RootElement.TryGetProperty("detail", out var d)
                    ? (d.ValueKind == JsonValueKind.String ? d.GetString() ?? string.Empty : d.GetRawText())
                    : body;
            }
            catch (JsonException)
            {
                text = body;
            }

            text = GridStatusIOHttp.Redact(text, _settings.ApiKey);
            return text.Length <= MaxDetailChars ? text : text[..MaxDetailChars] + "…";
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return string.Empty;
        }
    }

    internal string BuildRequestUri(GridStatusIOWorkUnit unit, int page)
    {
        var query = new StringBuilder();
        void Add(string name, string value)
        {
            query.Append(query.Length == 0 ? '?' : '&')
                 .Append(Uri.EscapeDataString(name)).Append('=').Append(Uri.EscapeDataString(value));
        }

        Add("start_time", GridStatusIOTime.IsoUtc(unit.StartUtc));
        Add("end_time", GridStatusIOTime.IsoUtc(unit.EndUtc));
        Add("timezone", "market");
        Add("page_size", _settings.EffectivePageSize.ToString(CultureInfo.InvariantCulture));
        Add("page", page.ToString(CultureInfo.InvariantCulture));
        foreach (var p in _dataset.Parameters) Add(p.Key, p.Value);

        return $"{_settings.BaseUrl.TrimEnd('/')}/datasets/{Uri.EscapeDataString(_dataset.Name)}/query{query}";
    }

    private static GridStatusIOContractException Contract(GridStatusIOWorkUnit unit, int page, string message) =>
        new($"{unit.DisplayName} page {page}: {message}.");
}
