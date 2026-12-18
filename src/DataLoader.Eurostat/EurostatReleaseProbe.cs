using System.Globalization;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;

namespace DataLoader.Eurostat;

/// <summary>
/// A dataset's release token (design §3.1): <c>UPDATE_DATA</c> and <c>UPDATE_STRUCTURE</c>, both
/// needed because a data change can surface only under <c>UPDATE_STRUCTURE</c> (chdd 2026-04-20).
/// <c>OBS_COUNT</c> is NOT part of it (it is the completeness check), and neither is
/// <c>DISSEMINATION_TIMESTAMP_*</c>, which moves without any data change.
/// </summary>
internal sealed record EurostatReleaseToken(DateTimeOffset UpdateData, DateTimeOffset? UpdateStructure)
{
    /// <summary><c>UPDATE_DATA</c> in UTC, <c>yyyyMMddHHmmss</c>.</summary>
    public string DataToken => EurostatTime.Token(UpdateData);

    /// <summary><c>UPDATE_STRUCTURE</c> in UTC, <c>yyyyMMddHHmmss</c>, or <c>none</c> when the annotation is absent.</summary>
    public string StructureToken => UpdateStructure is { } s ? EurostatTime.Token(s) : "none";

    /// <summary>Equal instants (the offsets may differ).</summary>
    public bool SameInstantsAs(EurostatReleaseToken? other) =>
        other is not null &&
        UpdateData.UtcDateTime == other.UpdateData.UtcDateTime &&
        UpdateStructure?.UtcDateTime == other.UpdateStructure?.UtcDateTime;

    public override string ToString() =>
        $"data={EurostatTime.Iso(UpdateData)} struct={EurostatTime.Iso(UpdateStructure)}";
}

internal enum EurostatProbeSource
{
    /// <summary>The SDMX 2.1 dataflow document (primary).</summary>
    Dataflow,

    /// <summary>The JSON-stat <c>?lang=EN&amp;lastTimePeriod=1</c> body (fallback).</summary>
    Fallback
}

/// <summary>What the probes found for one dataset: a token, or why neither probe could give one.</summary>
internal sealed class EurostatProbeResult
{
    public required string DatasetCode { get; init; }
    public EurostatReleaseToken? Token { get; init; }

    /// <summary>
    /// The dataflow's <c>OBS_COUNT</c> (cells WITH a value). Only the primary probe sets it; the
    /// fallback's is not used (design §3.2), so the payload's own is then the only completeness bound.
    /// </summary>
    public long? ObsCount { get; init; }

    public string? PeriodOldest { get; init; }
    public string? PeriodLatest { get; init; }
    public string? DsdVersion { get; init; }
    public EurostatProbeSource? Source { get; init; }

    /// <summary>Why both probes failed; null on success.</summary>
    public string? Error { get; init; }

    public bool Succeeded => Token is not null;

    public static EurostatProbeResult Failed(string code, string error) => new() { DatasetCode = code, Error = error };
}

/// <summary>The probe answered, but not with something usable (vendor drift, HTML, a SOAP envelope): try the fallback.</summary>
internal class EurostatProbeUnusableException : Exception
{
    public EurostatProbeUnusableException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>A body that is not XML at all (an HTML maintenance page): re-requested, then the fallback (§4.1).</summary>
internal sealed class EurostatProbeNotXmlException : EurostatProbeUnusableException
{
    public EurostatProbeNotXmlException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>The request itself was refused (404 fault 100, 400, a redirect): probe-failed unit, no retry, no fallback (§4.1).</summary>
internal sealed class EurostatProbeRejectedException : Exception
{
    public EurostatProbeRejectedException(string message) : base(message) { }
}

/// <summary>Reads the change annotations out of an SDMX 2.1 dataflow document (design §3.2, §13a item 2).</summary>
internal static class EurostatDataflowParser
{
    public const string UpdateData = "UPDATE_DATA";
    public const string UpdateStructure = "UPDATE_STRUCTURE";
    public const string ObsCount = "OBS_COUNT";
    public const string PeriodOldest = "OBS_PERIOD_OVERALL_OLDEST";
    public const string PeriodLatest = "OBS_PERIOD_OVERALL_LATEST";

    /// <summary>The annotation types this loader reads. A duplicate of any of them makes a probe unusable.</summary>
    public static readonly IReadOnlySet<string> ReadTypes =
        new HashSet<string>(StringComparer.Ordinal) { UpdateData, UpdateStructure, ObsCount, PeriodOldest, PeriodLatest };

    /// <summary>
    /// Parses the dataflow. Annotations are read BY <c>AnnotationType</c>, never by position (their
    /// order varies by dataflow). <c>UPDATE_DATA</c> and <c>OBS_COUNT</c> are required; an absent
    /// <c>UPDATE_STRUCTURE</c> renders <c>struct=none</c> (and <paramref name="warnings"/> says so); a
    /// timestamp not in <c>yyyy-MM-ddTHH:mm:ss±hhmm</c> makes the probe unusable.
    /// </summary>
    /// <exception cref="EurostatProbeNotXmlException">The body is not XML (an HTML page).</exception>
    /// <exception cref="EurostatProbeUnusableException">XML, but not a usable dataflow.</exception>
    public static EurostatProbeResult Parse(string datasetCode, ReadOnlyMemory<byte> body, ICollection<string>? warnings = null)
    {
        if (body.IsEmpty)
            throw new EurostatProbeNotXmlException("HTTP 200 with an empty body");

        XDocument doc;
        try
        {
            doc = EurostatHttp.ParseXml(body);
        }
        catch (XmlException ex)
        {
            throw new EurostatProbeNotXmlException(
                $"HTTP 200 with a body that is not XML (a maintenance page?): {EurostatHttp.Quote(EurostatHttp.Snippet(body))}", ex);
        }

        var root = doc.Root?.Name.LocalName ?? string.Empty;
        if (root.Equals("html", StringComparison.OrdinalIgnoreCase))
            throw new EurostatProbeNotXmlException(
                $"HTTP 200 with an HTML page (maintenance?): {EurostatHttp.Quote(EurostatHttp.Snippet(body))}");

        if (root is "Envelope" or "Fault")
            throw new EurostatProbeUnusableException(
                $"HTTP 200 with a SOAP {root} instead of the dataflow (an async or fault answer): " +
                EurostatHttp.Quote(EurostatHttp.Snippet(body)));

        var dataflows = doc.Descendants().Where(e => e.Name.LocalName == "Dataflow").ToList();
        if (dataflows.Count != 1)
            throw new EurostatProbeUnusableException($"the document holds {dataflows.Count} Dataflow element(s), not 1");

        var dataflow = dataflows[0];
        var id = (string?)dataflow.Attribute("id");
        if (!string.Equals(id, datasetCode, StringComparison.OrdinalIgnoreCase))
            throw new EurostatProbeUnusableException($"the dataflow is '{id}', not '{datasetCode}'");

        var annotations = new Dictionary<string, string?>(StringComparer.Ordinal);
        var annotationsElement = dataflow.Elements().FirstOrDefault(e => e.Name.LocalName == "Annotations");
        foreach (var annotation in annotationsElement?.Elements().Where(e => e.Name.LocalName == "Annotation") ?? [])
        {
            var type = annotation.Elements().FirstOrDefault(e => e.Name.LocalName == "AnnotationType")?.Value.Trim();
            if (type is null || !ReadTypes.Contains(type)) continue;
            var title = annotation.Elements().FirstOrDefault(e => e.Name.LocalName == "AnnotationTitle")?.Value.Trim();
            if (!annotations.TryAdd(type, title))
                throw new EurostatProbeUnusableException($"annotation {type} appears more than once");
        }

        if (!annotations.TryGetValue(UpdateData, out var updateDataText) || updateDataText is null)
            throw new EurostatProbeUnusableException($"no {UpdateData} annotation");
        if (!EurostatTime.TryParseVendorTimestamp(updateDataText, out var updateData))
            throw new EurostatProbeUnusableException($"{UpdateData} '{EurostatHttp.Quote(updateDataText)}' is not yyyy-MM-ddTHH:mm:ss±hhmm");

        DateTimeOffset? updateStructure = null;
        if (annotations.TryGetValue(UpdateStructure, out var updateStructureText) && updateStructureText is not null)
        {
            if (!EurostatTime.TryParseVendorTimestamp(updateStructureText, out var us))
                throw new EurostatProbeUnusableException(
                    $"{UpdateStructure} '{EurostatHttp.Quote(updateStructureText)}' is not yyyy-MM-ddTHH:mm:ss±hhmm");
            updateStructure = us;
        }
        else
        {
            warnings?.Add($"{datasetCode}: the dataflow has no {UpdateStructure} annotation; the key renders struct=none");
        }

        if (!annotations.TryGetValue(ObsCount, out var obsCountText) ||
            !long.TryParse(obsCountText, NumberStyles.None, CultureInfo.InvariantCulture, out var obsCount) || obsCount < 1)
            throw new EurostatProbeUnusableException(
                $"{ObsCount} is missing or not a positive integer ('{EurostatHttp.Quote(obsCountText)}')");

        var dsd = dataflow.Descendants().FirstOrDefault(e => e.Name.LocalName == "Ref");

        return new EurostatProbeResult
        {
            DatasetCode = datasetCode,
            Token = new EurostatReleaseToken(updateData, updateStructure),
            ObsCount = obsCount,
            PeriodOldest = annotations.GetValueOrDefault(PeriodOldest),
            PeriodLatest = annotations.GetValueOrDefault(PeriodLatest),
            DsdVersion = (string?)dsd?.Attribute("version"),
            Source = EurostatProbeSource.Dataflow
        };
    }

    /// <summary>
    /// Parses the fallback probe's JSON-stat body (<c>?lang=EN&amp;lastTimePeriod=1</c>): the root
    /// <c>updated</c> (= <c>UPDATE_DATA</c>) and the <c>UPDATE_STRUCTURE</c> annotation. Its
    /// <c>OBS_COUNT</c> is deliberately not used (design §3.2). A root <c>error</c> is returned for the
    /// caller to classify.
    /// </summary>
    /// <exception cref="EurostatProbeUnusableException">Not a usable JSON-stat dataset.</exception>
    public static EurostatProbeResult ParseFallback(
        string datasetCode, ReadOnlyMemory<byte> body, out EurostatVendorError? error, ICollection<string>? warnings = null)
    {
        error = null;
        if (!EurostatHttp.LooksLikeJsonObject(body.Span))
            throw new EurostatProbeUnusableException(
                $"HTTP 200 with a body that is not JSON (a maintenance page?): {EurostatHttp.Quote(EurostatHttp.Snippet(body))}");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(EurostatHttp.TrimBom(body));
        }
        catch (JsonException ex)
        {
            throw new EurostatProbeUnusableException($"HTTP 200 with a body that is not valid JSON ({ex.Message})", ex);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var errorElement))
            {
                error = EurostatHttp.ReadError(errorElement);
                return EurostatProbeResult.Failed(datasetCode, "error body");
            }

            if (!root.TryGetProperty("class", out var cls) || cls.ValueKind != JsonValueKind.String || cls.GetString() != "dataset")
                throw new EurostatProbeUnusableException("the body is not a JSON-stat dataset (class is not 'dataset')");

            if (root.TryGetProperty("extension", out var ext) && ext.ValueKind == JsonValueKind.Object &&
                ext.TryGetProperty("id", out var extId) && extId.ValueKind == JsonValueKind.String &&
                !string.Equals(extId.GetString(), datasetCode, StringComparison.OrdinalIgnoreCase))
                throw new EurostatProbeUnusableException($"the body is dataset '{extId.GetString()}', not '{datasetCode}'");

            var updatedText = root.TryGetProperty("updated", out var updated) && updated.ValueKind == JsonValueKind.String
                ? updated.GetString()
                : null;
            if (!EurostatTime.TryParseVendorTimestamp(updatedText, out var updateData))
                throw new EurostatProbeUnusableException(
                    $"'updated' ('{EurostatHttp.Quote(updatedText)}') is missing or not yyyy-MM-ddTHH:mm:ss±hhmm");

            var annotations = JsonStatDecoder.ReadAnnotations(ext);
            DateTimeOffset? updateStructure = null;
            if (annotations.TryGetValue(UpdateStructure, out var usAnnotation) && usAnnotation.Date is not null)
            {
                if (!EurostatTime.TryParseVendorTimestamp(usAnnotation.Date, out var us))
                    throw new EurostatProbeUnusableException(
                        $"{UpdateStructure} '{EurostatHttp.Quote(usAnnotation.Date)}' is not yyyy-MM-ddTHH:mm:ss±hhmm");
                updateStructure = us;
            }
            else
            {
                warnings?.Add($"{datasetCode}: the fallback body has no {UpdateStructure} annotation; the key renders struct=none");
            }

            return new EurostatProbeResult
            {
                DatasetCode = datasetCode,
                Token = new EurostatReleaseToken(updateData, updateStructure),
                ObsCount = null,
                PeriodOldest = annotations.GetValueOrDefault(PeriodOldest)?.Title,
                PeriodLatest = annotations.GetValueOrDefault(PeriodLatest)?.Title,
                Source = EurostatProbeSource.Fallback
            };
        }
    }
}

/// <summary>
/// The per-run change probe (design §3.2, §4.1): the SDMX dataflow first, the JSON-stat
/// <c>lastTimePeriod=1</c> body if the dataflow failed after retries or was unusable. Serial, one
/// dataset at a time, while units are enumerated.
///
/// <list type="bullet">
///   <item>200 dataflow → the token.</item>
///   <item>200 not XML (HTML) → re-requested <c>RetryCount</c> times with backoff, then the fallback.</item>
///   <item>200 XML without a parseable <c>UPDATE_DATA</c>/<c>OBS_COUNT</c> (vendor drift) → the fallback, with a warning.</item>
///   <item>404 fault 100, 400, 3xx → probe failed, NO retry, no fallback (a config error or a retired dataset).</item>
///   <item>401/403/407/429 → <see cref="EurostatRunStopException"/>.</item>
///   <item>408/5xx, timeouts, DNS/TLS/reset (after the policy's retries) → the fallback.</item>
///   <item>Both failed → <see cref="EurostatProbeResult.Failed"/>: the unit fails at once and NOTHING is downloaded.</item>
/// </list>
/// </summary>
internal sealed class EurostatReleaseProbe
{
    private readonly EurostatApiClient _api;
    private readonly EurostatSettings _settings;
    private readonly ILogger _logger;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public EurostatReleaseProbe(
        EurostatApiClient api, EurostatSettings settings, ILogger logger, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _api = api;
        _settings = settings;
        _logger = logger;
        _delay = delay ?? Task.Delay;
    }

    public async Task<EurostatProbeResult> ProbeAsync(EurostatDatasetDescriptor dataset, CancellationToken ct)
    {
        string primaryFailure;
        try
        {
            var result = await PrimaryAsync(dataset, ct).ConfigureAwait(false);
            _logger.LogInformation("Eurostat {Dataset}: dataflow says {Token}, OBS_COUNT {ObsCount:N0}, periods {Oldest}..{Latest}",
                dataset.Code, result.Token, result.ObsCount, result.PeriodOldest ?? "?", result.PeriodLatest ?? "?");
            return result;
        }
        catch (EurostatRunStopException)
        {
            throw;
        }
        catch (EurostatProbeRejectedException ex)
        {
            _logger.LogError("Eurostat {Dataset}: the dataflow probe was refused ({Error}); no fallback, nothing is downloaded",
                dataset.Code, ex.Message);
            return EurostatProbeResult.Failed(dataset.Code, $"dataflow probe refused: {ex.Message}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Unusable (drift, HTML after retries, a SOAP envelope), transient after the policy's
            // retries (5xx, timeouts, DNS/TLS/reset), a body over the cap, or anything unexpected.
            primaryFailure = Describe(ex);
        }

        _logger.LogWarning("Eurostat {Dataset}: dataflow probe unusable ({Error}); trying the fallback probe",
            dataset.Code, primaryFailure);

        try
        {
            var result = await FallbackAsync(dataset, ct).ConfigureAwait(false);
            _logger.LogInformation("Eurostat {Dataset}: fallback probe says {Token}", dataset.Code, result.Token);
            return result;
        }
        catch (EurostatRunStopException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var message = $"dataflow probe: {primaryFailure}; fallback probe: {Describe(ex)}";
            _logger.LogError("Eurostat {Dataset}: both probes failed ({Error}); nothing is downloaded this run",
                dataset.Code, message);
            return EurostatProbeResult.Failed(dataset.Code, message);
        }
    }

    private async Task<EurostatProbeResult> PrimaryAsync(EurostatDatasetDescriptor dataset, CancellationToken ct)
    {
        var uri = _api.DataflowUri(dataset.Code);
        var attempts = Math.Max(0, _settings.RetryCount) + 1;

        for (var attempt = 1; ; attempt++)
        {
            var response = await _api.GetProbeAsync(uri, ct).ConfigureAwait(false);
            var status = response.StatusCode;

            switch (EurostatHttp.Classify(status, null))
            {
                case EurostatStatusAction.Ok:
                    try
                    {
                        var warnings = new List<string>();
                        var result = EurostatDataflowParser.Parse(dataset.Code, response.Body, warnings);
                        foreach (var warning in warnings) _logger.LogWarning("Eurostat {Warning}", warning);
                        return result;
                    }
                    catch (EurostatProbeNotXmlException ex) when (attempt < attempts)
                    {
                        var delay = EurostatHttp.Backoff(attempt, _settings.RetryDelayMs);
                        _logger.LogWarning("Eurostat {Dataset}: dataflow probe {Problem}; re-requesting in {Delay}ms",
                            dataset.Code, ex.Message, delay.TotalMilliseconds);
                        await _delay(delay, ct).ConfigureAwait(false);
                        continue;
                    }

                case EurostatStatusAction.RunStop:
                    throw new EurostatRunStopException(
                        $"{dataset.Code} dataflow probe: HTTP {status} ({EurostatHttp.Describe(response.Body)}). A public API " +
                        "refused us (proxy, firewall or fair use); the run is stopped and nothing is retried.");

                case EurostatStatusAction.Deterministic:
                    throw new EurostatProbeRejectedException(
                        $"HTTP {status} for {uri} ({EurostatHttp.Describe(response.Body)}). A 404 fault 100 means the dataset " +
                        "is not disseminated: check Loaders:Eurostat:EnabledDatasets, or the vendor retired it");

                default:
                    throw new EurostatProbeUnusableException($"HTTP {status} ({EurostatHttp.Describe(response.Body)})");
            }
        }
    }

    private async Task<EurostatProbeResult> FallbackAsync(EurostatDatasetDescriptor dataset, CancellationToken ct)
    {
        var uri = _api.FallbackProbeUri(dataset.Code);
        var response = await _api.GetProbeAsync(uri, ct).ConfigureAwait(false);
        var status = response.StatusCode;
        string? label = null;

        if (status == 200)
        {
            var warnings = new List<string>();
            var result = EurostatDataflowParser.ParseFallback(dataset.Code, response.Body, out var error, warnings);
            foreach (var warning in warnings) _logger.LogWarning("Eurostat {Warning}", warning);
            if (error is null) return result;

            // An error delivered under 200: classify by the inner status, as if it were the HTTP status.
            status = error.Value.Status ?? 0;
            label = error.Value.Label;
        }
        else
        {
            label = EurostatHttp.TryReadJsonError(response.Body)?.Label;
        }

        if (EurostatHttp.Classify(status, label) == EurostatStatusAction.RunStop)
            throw new EurostatRunStopException(
                $"{dataset.Code} fallback probe: HTTP {status} ({EurostatHttp.Describe(response.Body)}). A public API " +
                "refused us (proxy, firewall or fair use); the run is stopped and nothing is retried.");

        throw new EurostatUnitException($"HTTP {status} for {uri} ({EurostatHttp.Describe(response.Body)})");
    }

    private static string Describe(Exception ex) => ex switch
    {
        Polly.Timeout.TimeoutRejectedException => "no response within the per-attempt budget, after every retry",
        _ => EurostatHttp.Quote(ex.Message)
    };
}
