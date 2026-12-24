using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace DataLoader.Misc.Vaisala;

/// <summary>
/// One discovered project (design §5.1). <see cref="Key"/> is the resume-key component and
/// <see cref="PathValue"/> the URL segment (unescaped): the 3TIER <c>name</c>, or the Xweather UUID in
/// lower-case <c>D</c> format. <see cref="Requested"/> is the descriptor's variables the source OFFERS,
/// in descriptor order; <c>power</c> is always among them.
/// </summary>
public sealed record VaisalaProject(string Name, Guid? Id, string Key, string PathValue, IReadOnlyList<VaisalaVariable> Requested)
{
    public bool IsRequested(string apiName) => Requested.Any(v => string.Equals(v.ApiName, apiName, StringComparison.Ordinal));
}

/// <summary>One KEPT entry of <c>GET /projects</c> (not a group or region), after shape validation.</summary>
internal sealed record VaisalaListedProject(string Name, Guid? Id);

/// <summary>A group or region entry, skipped before any other shape check; <see cref="Label"/> is for the warning only.</summary>
internal sealed record VaisalaSkippedProject(string Label, string Kind);

/// <summary><c>GET /projects</c> split into the entries the loader keeps and the aggregates it skips.</summary>
internal sealed record VaisalaProjectListing(IReadOnlyList<VaisalaListedProject> Kept, IReadOnlyList<VaisalaSkippedProject> Skipped);

/// <summary>
/// Per-run discovery (design §5.1). Any failure here FAILS THE RUN (the work-unit provider throws):
/// <list type="number">
///   <item><c>GET /projects</c>; keep <c>is_group == false &amp;&amp; is_region == false</c>, warn about the rest;</item>
///   <item><c>Projects</c> empty → every kept project; else each entry must match a kept project by exact
///   <c>name</c> (3TIER) or <c>id</c>/<c>name</c> (Xweather);</item>
///   <item>per project, <c>GET …/forecasts</c>: the descriptor source must be listed and offer <c>power</c>;
///   descriptor variables it does not offer are not requested (stored NULL, one Warning); listed
///   variables the descriptor does not know are logged at Information (a new column is a schema change).</item>
/// </list>
/// </summary>
public sealed class VaisalaDiscovery
{
    private readonly IVaisalaApi _api;
    private readonly VaisalaApiDescriptor _descriptor;
    private readonly VaisalaSettingsBase _settings;
    private readonly ILogger _logger;

    public VaisalaDiscovery(IVaisalaApi api, VaisalaApiDescriptor descriptor, VaisalaSettingsBase settings, ILogger logger)
    {
        _api = api;
        _descriptor = descriptor;
        _settings = settings;
        _logger = logger;
    }

    public async Task<IReadOnlyList<VaisalaProject>> DiscoverAsync(CancellationToken cancellationToken)
    {
        VaisalaProjectListing listing;
        using (var doc = await _api.GetProjectsAsync(cancellationToken).ConfigureAwait(false))
            listing = ParseProjects(doc.RootElement, _descriptor);

        foreach (var p in listing.Skipped)
            _logger.LogWarning("[{Loader}] project '{Project}' is a {Kind}; aggregate semantics are unverified, so it is skipped",
                _descriptor.LoaderId, p.Label, p.Kind);

        var selected = Select(listing.Kept, _settings.Projects, _descriptor);
        EnsureNamesFit(selected, _descriptor);

        var projects = new List<VaisalaProject>(selected.Count);
        foreach (var p in selected)
        {
            var key = KeyOf(p, _descriptor);
            using var sources = await _api.GetForecastSourcesAsync(key, p.Name, cancellationToken).ConfigureAwait(false);
            projects.Add(ResolveVariables(p, key, sources.RootElement));
        }

        _logger.LogInformation("[{Loader}] {Count} project(s): {Projects}", _descriptor.LoaderId, projects.Count,
            string.Join(", ", projects.Select(p => $"{p.Name} ({p.Requested.Count}/{_descriptor.Variables.Count} variables)")));
        return projects;
    }

    /// <summary>The key / path value of a listed project (design §6).</summary>
    internal static string KeyOf(VaisalaListedProject p, VaisalaApiDescriptor d) =>
        d.Addressing == VaisalaProjectAddressing.ById ? p.Id!.Value.ToString("D") : p.Name;

    /// <summary>
    /// Shape of <c>GET /projects</c> (API doc §2). <c>is_group</c>/<c>is_region</c> are read FIRST and an
    /// aggregate is skipped before any other check, so an entry the loader would never load cannot fail
    /// the run. A missing flag still fails (the loader cannot tell what the entry is). The name and
    /// UUID checks, and the duplicate-key check, apply to kept entries only.
    /// </summary>
    internal static VaisalaProjectListing ParseProjects(JsonElement root, VaisalaApiDescriptor d)
    {
        var where = $"{d.LoaderId} project listing";
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("projects", out var array) || array.ValueKind != JsonValueKind.Array)
            throw new VaisalaDiscoveryException($"{where}: the body has no 'projects' array");

        var kept = new List<VaisalaListedProject>();
        var skipped = new List<VaisalaSkippedProject>();
        var n = 0;
        foreach (var item in array.EnumerateArray())
        {
            var at = $"{where}: entry {n++}";
            if (item.ValueKind != JsonValueKind.Object) throw new VaisalaDiscoveryException($"{at} is not an object");

            var name = item.TryGetProperty("name", out var nm) && nm.ValueKind == JsonValueKind.String ? nm.GetString() : null;
            var isGroup = Flag(item, "is_group", at);
            var isRegion = Flag(item, "is_region", at);
            if (isGroup || isRegion)
            {
                skipped.Add(new VaisalaSkippedProject(string.IsNullOrWhiteSpace(name) ? at : name, isGroup ? "group" : "region"));
                continue;
            }

            if (string.IsNullOrWhiteSpace(name)) throw new VaisalaDiscoveryException($"{at} has no 'name'");

            Guid? id = null;
            if (d.Addressing == VaisalaProjectAddressing.ById)
            {
                var raw = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
                if (!Guid.TryParse(raw, out var g))
                    throw new VaisalaDiscoveryException($"{at} ('{name}') has no UUID 'id'; Xweather addresses projects by id");
                id = g;
            }

            kept.Add(new VaisalaListedProject(name, id));
        }

        var duplicate = kept.GroupBy(p => KeyOf(p, d), StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new VaisalaDiscoveryException($"{where}: project key '{duplicate.Key}' is listed {duplicate.Count()} times");

        return new VaisalaProjectListing(kept, skipped);
    }

    /// <summary>
    /// The <c>Project</c>/<c>ProjectName</c> columns are <c>NVARCHAR(100)</c>: a longer name would fail at the
    /// TVP. Checked on SELECTED projects only, so an over-long project nobody asked for cannot fail the run.
    /// </summary>
    internal static void EnsureNamesFit(IReadOnlyList<VaisalaListedProject> selected, VaisalaApiDescriptor d)
    {
        foreach (var p in selected)
            if (p.Name.Length > VaisalaSettingsBase.MaxProjectNameLength)
                throw new VaisalaDiscoveryException(
                    $"{d.LoaderId} project '{p.Name[..40]}...' has a {p.Name.Length}-character name; the column holds {VaisalaSettingsBase.MaxProjectNameLength}");
    }

    private static bool Flag(JsonElement item, string name, string at) =>
        item.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : throw new VaisalaDiscoveryException($"{at}: '{name}' is missing or not a boolean");

    /// <summary>
    /// Rule 2. Empty configuration = all kept projects (listing order). Otherwise every configured value
    /// must match exactly one kept project — misconfiguration is loud, never an empty run.
    /// </summary>
    internal static IReadOnlyList<VaisalaListedProject> Select(IReadOnlyList<VaisalaListedProject> kept, IReadOnlyList<string> configured, VaisalaApiDescriptor d)
    {
        if (configured.Count == 0) return kept;

        var chosen = new List<VaisalaListedProject>();
        foreach (var raw in configured)
        {
            var value = raw.Trim();
            var matches = kept.Where(p =>
                    string.Equals(p.Name, value, StringComparison.Ordinal) ||
                    (d.Addressing == VaisalaProjectAddressing.ById && Guid.TryParse(value, out var g) && p.Id == g))
                .ToList();

            if (matches.Count == 0)
                throw new VaisalaDiscoveryException(
                    $"Loaders:{d.LoaderId}:Projects entry '{value}' matches no visible project (exact, case-sensitive " +
                    $"{(d.Addressing == VaisalaProjectAddressing.ById ? "name or id" : "name")}); visible: " +
                    $"{(kept.Count == 0 ? "(none)" : string.Join(", ", kept.Select(p => d.Addressing == VaisalaProjectAddressing.ById ? $"{p.Name} [{p.Id:D}]" : p.Name)))}");
            if (matches.Count > 1)
                throw new VaisalaDiscoveryException($"Loaders:{d.LoaderId}:Projects entry '{value}' matches {matches.Count} projects; use the id");

            if (!chosen.Contains(matches[0])) chosen.Add(matches[0]);
        }
        return chosen;
    }

    /// <summary>Rule 3: the source must be listed and offer <c>power</c>; returns the variables to request.</summary>
    internal VaisalaProject ResolveVariables(VaisalaListedProject p, string key, JsonElement root)
    {
        var where = $"{_descriptor.LoaderId} {p.Name} source listing";
        if (root.ValueKind != JsonValueKind.Array)
            throw new VaisalaDiscoveryException($"{where}: the body is not an array of sources");

        JsonElement? source = null;
        foreach (var s in root.EnumerateArray())
        {
            if (s.ValueKind == JsonValueKind.Object && s.TryGetProperty("source", out var name) &&
                name.ValueKind == JsonValueKind.String && string.Equals(name.GetString(), _descriptor.Source, StringComparison.Ordinal))
            {
                source = s;
                break;
            }
        }

        if (source is not { } src)
            throw new VaisalaDiscoveryException($"{where}: source '{_descriptor.Source}' is not listed; the vendor renamed or removed it");

        if (!src.TryGetProperty("variables", out var vars) || vars.ValueKind != JsonValueKind.Array)
            throw new VaisalaDiscoveryException($"{where}: source '{_descriptor.Source}' has no 'variables' array");

        var offered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var v in vars.EnumerateArray())
        {
            if (v.ValueKind == JsonValueKind.Object && v.TryGetProperty("name", out var vn) && vn.ValueKind == JsonValueKind.String && vn.GetString() is { Length: > 0 } s)
                offered.Add(s);
            else
                throw new VaisalaDiscoveryException($"{where}: a variable entry of '{_descriptor.Source}' has no 'name'");
        }

        if (!offered.Contains(VaisalaApiDescriptor.MandatoryVariable))
            throw new VaisalaDiscoveryException($"{where}: source '{_descriptor.Source}' does not offer '{VaisalaApiDescriptor.MandatoryVariable}'");

        var requested = _descriptor.Variables.Where(v => offered.Contains(v.ApiName)).ToList();

        var missing = _descriptor.Variables.Where(v => !offered.Contains(v.ApiName)).Select(v => v.ApiName).ToList();
        if (missing.Count > 0)
            _logger.LogWarning("[{Loader}] {Project}: source '{Source}' does not offer {Missing}; not requested, stored NULL",
                _descriptor.LoaderId, p.Name, _descriptor.Source, string.Join(", ", missing));

        var unknown = offered.Where(o => _descriptor.Variable(o) is null).OrderBy(o => o, StringComparer.Ordinal).ToList();
        if (unknown.Count > 0)
            _logger.LogInformation("[{Loader}] {Project}: source '{Source}' offers variable(s) with no column, not loaded: {Unknown} (a new column is a schema change)",
                _descriptor.LoaderId, p.Name, _descriptor.Source, string.Join(", ", unknown));

        return new VaisalaProject(p.Name, p.Id, key, key, requested);
    }
}
