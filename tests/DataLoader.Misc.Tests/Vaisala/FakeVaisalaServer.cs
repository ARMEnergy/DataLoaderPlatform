using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using DataLoader.Misc.Vaisala;

namespace DataLoader.Misc.Tests.Vaisala;

/// <summary>One request as it reached the fake vendor, with the credential headers captured at send time.</summary>
internal sealed record SentRequest(Uri Uri, string? Authorization, string? Token, int Index)
{
    public Dictionary<string, string> Query => FakeVaisalaServer.ParseQuery(Uri);
}

/// <summary>One project the fake serves: its listing name, its source listing, and its runs (any order).</summary>
internal sealed class FakeProject
{
    public required string Name { get; init; }
    public required string SourcesJson { get; set; }
    public List<JsonObject> Runs { get; } = new();
}

/// <summary>
/// A fake Vaisala/Xweather vendor, used as the PRIMARY handler under the module's real named
/// <c>HttpClient</c> (retry → limiter → per-attempt timeout → buffering). It implements the live-verified
/// semantics (API doc §4, §8; design §11):
/// <list type="bullet">
///   <item><c>limit</c> 1…10 (400 otherwise); absent = the latest run only;</item>
///   <item>runs newest-first; <c>max_creation_time</c> EXCLUSIVE; <c>min_creation_time</c> IGNORED;</item>
///   <item><c>variables</c> drops unknown names, and answers <c>forecasts: []</c> if none match; absent = <c>power</c>;</item>
///   <item>401 on a missing/wrong credential, Xweather-shaped with the presented token ECHOED in the body;</item>
///   <item>404 for an unknown project/source; Xweather 400 for a non-UUID project.</item>
/// </list>
/// <see cref="Intercept"/> / <see cref="InterceptAsync"/> inject any other answer (status-matrix and timeout
/// tests); <see cref="MutatePage"/> and <see cref="ServeRunsIgnoringLimit"/> inject paging faults.
/// </summary>
internal sealed class FakeVaisalaServer : HttpMessageHandler
{
    private readonly VaisalaApiDescriptor _descriptor;
    private readonly string _basePath;
    private int _count;

    public FakeVaisalaServer(VaisalaApiDescriptor descriptor, string baseUrl, string projectsJson)
    {
        _descriptor = descriptor;
        _basePath = new Uri(baseUrl).AbsolutePath.TrimEnd('/');
        ProjectsJson = projectsJson;
    }

    public string ProjectsJson { get; set; }

    /// <summary>Projects by path value (3TIER name / Xweather lower-case UUID).</summary>
    public Dictionary<string, FakeProject> Projects { get; } = new(StringComparer.Ordinal);

    /// <summary>The accepted Basic parameter (3TIER) — base64 <c>user:key</c>.</summary>
    public string? ExpectedBasic { get; set; }

    /// <summary>The accepted <c>X-API-TOKEN</c> (Xweather).</summary>
    public string? ExpectedToken { get; set; }

    /// <summary>When it returns a response, that response is sent instead of the fake's own.</summary>
    public Func<HttpRequestMessage, int, HttpResponseMessage?>? Intercept { get; set; }

    /// <summary>
    /// Asynchronous interception, consulted before <see cref="Intercept"/>, with the attempt's cancellation
    /// token (the per-attempt timeout's). Lets a test hang a request until that timeout fires; a null result
    /// falls through to the fake's own answer.
    /// </summary>
    public Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage?>>? InterceptAsync { get; set; }

    /// <summary>
    /// Paging fault injection: called on every forecast page with the request's parsed query and the envelope
    /// the fake built (before it is serialised), so a test can drop, alter or add runs as a misbehaving vendor would.
    /// </summary>
    public Action<Dictionary<string, string>, JsonObject>? MutatePage { get; set; }

    /// <summary>When set, every page carries up to this many runs whatever <c>limit</c> asked for (a vendor that ignores it).</summary>
    public int? ServeRunsIgnoringLimit { get; set; }

    public ConcurrentQueue<SentRequest> Requests { get; } = new();
    public int Count => Volatile.Read(ref _count);

    /// <summary>The forecast-page requests only, in order.</summary>
    public IReadOnlyList<SentRequest> PageRequests =>
        Requests.OrderBy(r => r.Index).Where(r => r.Uri.AbsolutePath.Contains("/forecasts/", StringComparison.Ordinal)).ToList();

    public static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    public static Dictionary<string, string> ParseQuery(Uri uri) =>
        uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => p.Length > 1 ? Uri.UnescapeDataString(p[1]) : "", StringComparer.Ordinal);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var index = Interlocked.Increment(ref _count) - 1;
        var auth = request.Headers.Authorization is { } a ? $"{a.Scheme} {a.Parameter}" : null;
        var token = request.Headers.TryGetValues(VaisalaApiClient.TokenHeader, out var tv) ? string.Join(",", tv) : null;
        Requests.Enqueue(new SentRequest(request.RequestUri!, auth, token, index));
        cancellationToken.ThrowIfCancellationRequested();

        if (InterceptAsync is { } interceptAsync && await interceptAsync(request, index, cancellationToken).ConfigureAwait(false) is { } late)
            return late;
        if (Intercept?.Invoke(request, index) is { } intercepted) return intercepted;
        return Answer(request, auth, token);
    }

    private HttpResponseMessage Answer(HttpRequestMessage request, string? auth, string? token)
    {
        if (Unauthorized(auth, token) is { } refused) return refused;

        var path = request.RequestUri!.AbsolutePath;
        if (!path.StartsWith(_basePath, StringComparison.Ordinal)) return NotFound();
        var segments = path[_basePath.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();

        if (segments is ["projects"]) return Json(HttpStatusCode.OK, ProjectsJson);
        if (segments.Length < 3 || segments[0] != "projects" || segments[2] != "forecasts") return NotFound();

        var projectValue = segments[1];
        if (_descriptor.Addressing == VaisalaProjectAddressing.ById && !Guid.TryParse(projectValue, out _))
            return Json(HttpStatusCode.BadRequest, "{\"errors\":[{\"code\":400,\"message\":\"Bad Request. (request/params/project must match format \\\"uuid\\\").\"}]}");
        if (!Projects.TryGetValue(projectValue, out var project)) return NotFound();

        if (segments.Length == 3) return Json(HttpStatusCode.OK, project.SourcesJson);
        if (segments.Length != 4 || segments[3] != _descriptor.Source) return NotFound();
        return Page(project, ParseQuery(request.RequestUri));
    }

    private HttpResponseMessage? Unauthorized(string? auth, string? token)
    {
        if (_descriptor.Auth == VaisalaAuthKind.Basic)
        {
            if (auth == $"Basic {ExpectedBasic}") return null;
            var r = new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("Unauthorized") };
            r.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue("Basic", "realm=\"Users\""));
            return r;
        }

        if (token is null)
            return Json(HttpStatusCode.Unauthorized, "{\"message\":\"'X-API-TOKEN' header required\",\"title\":\"Unauthorized\"}");
        if (token != ExpectedToken)
            // 🔒 The live vendor ECHOES the presented token (API doc §1).
            return Json(HttpStatusCode.Unauthorized,
                "{\"errors\":[{\"code\":401,\"message\":\"Not Authorized. (API Token is not valid " + token + ").\"}]}");
        return null;
    }

    private HttpResponseMessage NotFound() => _descriptor.Addressing == VaisalaProjectAddressing.ById
        ? Json(HttpStatusCode.NotFound, "{\"errors\":[{\"code\":404,\"message\":\"Not Found. (Forecast not found).\"}]}")
        : Json(HttpStatusCode.NotFound, "{\"message\":\"Not Found\"}");

    private HttpResponseMessage BadRequest(string message) => _descriptor.Addressing == VaisalaProjectAddressing.ById
        ? Json(HttpStatusCode.BadRequest, "{\"errors\":[{\"code\":400,\"message\":\"Bad Request. (" + message + ").\"}]}")
        : Json(HttpStatusCode.BadRequest, "{\"message\":\"" + message + "\"}");

    private HttpResponseMessage Page(FakeProject project, Dictionary<string, string> query)
    {
        var limit = 1;
        if (query.TryGetValue("limit", out var rawLimit))
        {
            if (!double.TryParse(rawLimit, NumberStyles.Float, CultureInfo.InvariantCulture, out var l)) return BadRequest("request/query/limit must be number");
            if (l < 1) return BadRequest("request/query/limit must be >= 1");
            if (l > 10) return BadRequest("request/query/limit must be <= 10");
            limit = (int)l;
        }

        DateTimeOffset? max = null;
        if (query.TryGetValue("max_creation_time", out var rawMax))
        {
            if (!DateTimeOffset.TryParse(rawMax, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var m))
                return BadRequest(_descriptor.Addressing == VaisalaProjectAddressing.ById
                    ? "max_creation_time must use iso8601 format"
                    : "maxCreationTime must use iso8601 format");
            max = m;
        }
        // min_creation_time is accepted and IGNORED, exactly like the live API.

        var requested = query.TryGetValue("variables", out var rawVars)
            ? rawVars.Split(',', StringSplitOptions.RemoveEmptyEntries)
            : new[] { VaisalaApiDescriptor.MandatoryVariable };

        var offered = project.Runs.SelectMany(r => ((JsonObject)r["variables"]!).Select(kv => kv.Key)).ToHashSet(StringComparer.Ordinal);
        var kept = requested.Where(offered.Contains).Distinct(StringComparer.Ordinal).ToList();

        var forecasts = new JsonArray();
        if (kept.Count > 0)
        {
            var runs = project.Runs
                .Select(r => (Run: r, At: DateTimeOffset.Parse((string)r["creation_time"]!, CultureInfo.InvariantCulture)))
                .Where(x => max is null || x.At < max.Value)
                .OrderByDescending(x => x.At)   // stable: ties keep insertion order
                .Take(ServeRunsIgnoringLimit ?? limit);
            foreach (var (run, _) in runs)
            {
                var copy = (JsonObject)run.DeepClone();
                var variables = (JsonObject)copy["variables"]!;
                foreach (var name in variables.Select(kv => kv.Key).ToList())
                    if (!kept.Contains(name)) variables.Remove(name);
                forecasts.Add(copy);
            }
        }

        var envelope = new JsonObject
        {
            ["project"] = project.Name,
            ["timezone"] = "US/Central",
            ["source"] = _descriptor.Source,
        };
        // The top-level echo exists on 3TIER only (API doc §3).
        if (_descriptor.Auth == VaisalaAuthKind.Basic)
            envelope["variables"] = new JsonArray(kept.Select(k => (JsonNode)JsonValue.Create(k)!).ToArray());
        envelope["forecasts"] = forecasts;
        MutatePage?.Invoke(query, envelope);
        return Json(HttpStatusCode.OK, envelope.ToJsonString());
    }
}
