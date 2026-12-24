using System.Text;
using DataLoader.Core.Configuration;

namespace DataLoader.Misc.Vaisala;

/// <summary>
/// Settings shared by both Vaisala loaders (design §9). Each subclass is bound from its own
/// <c>Loaders:&lt;LoaderId&gt;</c> section by <c>AddLoaderSettings</c>, so <c>SEE_DB</c> resolves from
/// <c>core.Param</c> under that loader's own name.
///
/// <para>Non-public members (<see cref="Descriptor"/>, <see cref="SecretValues"/>) are invisible to the
/// configuration binder and to the SEE_DB resolver, which only touch public settable properties.</para>
/// </summary>
public abstract class VaisalaSettingsBase : LoaderSettingsBase
{
    public const string SeeDbSentinel = "SEE_DB";

    /// <summary>The <c>Project</c> / <c>ProjectName</c> columns are <c>NVARCHAR(100)</c> (design §2).</summary>
    public const int MaxProjectNameLength = 100;

    protected VaisalaSettingsBase()
    {
        // Design §9 values for the inherited settings, so a missing appsettings entry cannot
        // silently fall back to the platform base defaults (4 / 3 / 500ms / 300s).
        MaxConcurrentWorkUnits = 4;
        RetryCount = 3;
        RetryDelayMs = 2000;
        WorkUnitTimeoutSeconds = 600;
    }

    /// <summary>The loader this settings class belongs to.</summary>
    internal abstract VaisalaApiDescriptor Descriptor { get; }

    /// <summary>The API root (absolute https, design §1). No trailing slash needed.</summary>
    public abstract string BaseUrl { get; set; }

    /// <summary>
    /// Projects to load, by exact listing <c>name</c> (3TIER) or <c>id</c>/<c>name</c> (Xweather). Empty =
    /// every visible project. ⚠ The class default MUST stay empty: the configuration binder APPENDS to
    /// a pre-populated list (the ICE lesson), so a non-empty default could never be narrowed.
    /// </summary>
    public List<string> Projects { get; set; } = new();

    /// <summary>Backfill floor (design §0): <c>Start = min(StartDate, todayCentral − DaysBack)</c>.</summary>
    public DateOnly StartDate { get; set; } = new(2025, 1, 1);

    /// <summary>The last <c>DaysBack</c> days are always enumerated (platform default 10).</summary>
    public int DaysBack { get; set; } = 10;

    /// <summary>A day is settled when <c>age &gt; SettledAfterDays</c> (platform default 10).</summary>
    public int SettledAfterDays { get; set; } = 10;

    /// <summary>Per-ATTEMPT budget, applied inside the Polly retry (design §8).</summary>
    public int HttpTimeoutSeconds { get; set; } = 60;

    /// <summary>Sliding-window request limit per loader. No vendor quota observed; 120 is courtesy (design §8).</summary>
    public int RequestsPerMinute { get; set; } = 120;

    /// <summary>The configured credential values (and derived forms) that must never reach text (design §7).</summary>
    internal abstract IReadOnlyList<string> SecretValues();

    /// <summary>The <c>core.Param</c> rows the credentials resolve from, for messages (names only).</summary>
    internal abstract string CredentialParamNames { get; }

    /// <summary>Adds a message per credential problem. Never quotes a value.</summary>
    protected abstract void ValidateCredentials(List<string> errors);

    protected string Key(string name) => $"Loaders:{Descriptor.LoaderId}:{name}";

    /// <summary>
    /// Worst-case wall-clock seconds ONE request can take (design §8 coupling), the stricter MISO form:
    /// <c>(RetryCount+1) × (HttpTimeoutSeconds + L) + Σ max(backoff_i, MaxRetryAfter)</c>, where
    /// <c>L = 60 × MaxConcurrentWorkUnits / RequestsPerMinute</c> is the worst limiter wait (the limiter
    /// sits outside the per-attempt timeout) and a <c>Retry-After</c> can stretch each wait to
    /// <see cref="VaisalaHttpPolicy.MaxRetryAfter"/>. It implies the design's literal
    /// <c>(RetryCount+1) × HttpTimeoutSeconds + total backoff</c>.
    /// </summary>
    public double WorstCaseRequestSeconds()
    {
        var attempts = Math.Max(0, RetryCount) + 1;
        var limiterWait = 60.0 * Math.Max(1, MaxConcurrentWorkUnits) / Math.Max(1, RequestsPerMinute);
        var total = attempts * (Math.Max(1, HttpTimeoutSeconds) + limiterWait);
        for (var i = 1; i <= Math.Max(0, RetryCount); i++)
            total += Math.Max(VaisalaHttpPolicy.Backoff(i, RetryDelayMs).TotalSeconds, VaisalaHttpPolicy.MaxRetryAfter.TotalSeconds);
        return total;
    }

    /// <summary>Startup validation (design §9). One message per violated rule; empty when valid. Never quotes a secret.</summary>
    public IReadOnlyList<string> Validate(DateOnly todayCentral)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(BaseUrl) || !Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            errors.Add($"{Key(nameof(BaseUrl))} must be an absolute https URL.");

        ValidateCredentials(errors);

        if (string.IsNullOrWhiteSpace(ConnectionString))
            errors.Add($"{Key(nameof(ConnectionString))} must be set.");

        Positive(errors, nameof(HttpTimeoutSeconds), HttpTimeoutSeconds);
        Positive(errors, nameof(DaysBack), DaysBack);
        Positive(errors, nameof(SettledAfterDays), SettledAfterDays);
        Positive(errors, nameof(RequestsPerMinute), RequestsPerMinute);
        Positive(errors, nameof(MaxConcurrentWorkUnits), MaxConcurrentWorkUnits);
        Positive(errors, nameof(WorkUnitTimeoutSeconds), WorkUnitTimeoutSeconds);
        if (RetryCount < 0) errors.Add($"{Key(nameof(RetryCount))} must be 0 or more (was {RetryCount}).");
        if (RetryDelayMs < 0) errors.Add($"{Key(nameof(RetryDelayMs))} must be 0 or more (was {RetryDelayMs}).");

        if (StartDate > todayCentral)
            errors.Add($"{Key(nameof(StartDate))} ({VaisalaTime.Format(StartDate)}) must not be in the future (today Central is {VaisalaTime.Format(todayCentral)}).");

        if (Projects.Any(string.IsNullOrWhiteSpace))
            errors.Add($"{Key(nameof(Projects))} contains a blank entry; list exact project names{(Descriptor.Addressing == VaisalaProjectAddressing.ById ? " or ids" : string.Empty)}, or leave it empty for every visible project.");

        if (WorkUnitTimeoutSeconds > 0)
        {
            var worst = WorstCaseRequestSeconds();
            if (worst >= WorkUnitTimeoutSeconds)
                errors.Add($"{Key(nameof(WorkUnitTimeoutSeconds))} ({WorkUnitTimeoutSeconds}) must exceed the worst-case request ({worst:0}s: " +
                           "(RetryCount+1) x (HttpTimeoutSeconds + limiter wait) + backoff; design §8).");
        }

        return errors;
    }

    private void Positive(List<string> errors, string name, int value)
    {
        if (value < 1) errors.Add($"{Key(name)} must be at least 1 (was {value}).");
    }

    /// <summary>Shared credential checks: configured (not the sentinel), no control characters.</summary>
    protected void Credential(List<string> errors, string name, string? value)
    {
        if (string.IsNullOrEmpty(value) || string.Equals(value, SeeDbSentinel, StringComparison.Ordinal))
            errors.Add($"{Key(name)} is not configured; set core.Param(LoaderName='{Descriptor.LoaderId}', ParamName='{name}') " +
                       $"or DATALOADER_Loaders__{Descriptor.LoaderId}__{name}.");
        else if (value.Any(char.IsControl))
            errors.Add($"{Key(name)} contains control characters (for example an embedded line break); re-enter the value in core.Param({Descriptor.LoaderId}, {name}).");
    }

    /// <summary>Trims a pasted credential (a trailing newline is common); null becomes empty.</summary>
    protected static string Trimmed(string? value) => value?.Trim() ?? string.Empty;
}

/// <summary>
/// <c>Loaders:Vaisala3Tier</c> (design §9). 🔒 <see cref="ApiUser"/> / <see cref="ApiKey"/> ship as
/// <c>SEE_DB</c> → <c>core.Param('Vaisala3Tier','ApiUser'|'ApiKey')</c>, or the environment
/// (<c>DATALOADER_Loaders__Vaisala3Tier__ApiKey</c>). They travel only in a per-request
/// <c>Authorization: Basic</c> header.
/// </summary>
public sealed class Vaisala3TierSettings : VaisalaSettingsBase
{
    private string _apiUser = SeeDbSentinel;
    private string _apiKey = SeeDbSentinel;

    internal override VaisalaApiDescriptor Descriptor => VaisalaApis.ThreeTier;

    public override string BaseUrl { get; set; } = VaisalaApis.ThreeTier.DefaultBaseUrl;

    /// <summary>🔒 Basic-auth user. Trimmed on assignment.</summary>
    public string ApiUser
    {
        get => _apiUser;
        set => _apiUser = Trimmed(value);
    }

    /// <summary>🔒 Basic-auth key. Trimmed on assignment. Never logged.</summary>
    public string ApiKey
    {
        get => _apiKey;
        set => _apiKey = Trimmed(value);
    }

    internal override string CredentialParamNames => "ApiUser/ApiKey";

    /// <summary>The user, the key, and the base64 <c>user:key</c> pair a Basic header carries.</summary>
    internal override IReadOnlyList<string> SecretValues() =>
        new[] { ApiUser, ApiKey, BasicParameter() }.Where(s => !string.IsNullOrEmpty(s)).ToArray();

    /// <summary>The <c>Authorization: Basic</c> parameter: base64 of UTF-8 <c>user:key</c>.</summary>
    internal string BasicParameter() => Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ApiUser}:{ApiKey}"));

    protected override void ValidateCredentials(List<string> errors)
    {
        Credential(errors, nameof(ApiUser), ApiUser);
        Credential(errors, nameof(ApiKey), ApiKey);
        // RFC 7617: the user-id cannot contain a colon (the pair splits on the first one).
        if (!string.Equals(ApiUser, SeeDbSentinel, StringComparison.Ordinal) && ApiUser.Contains(':'))
            errors.Add($"{Key(nameof(ApiUser))} must not contain ':' (HTTP Basic splits user and key on the first colon).");
    }
}

/// <summary>
/// <c>Loaders:VaisalaXweather</c> (design §9). 🔒 <see cref="ApiToken"/> ships as <c>SEE_DB</c> →
/// <c>core.Param('VaisalaXweather','ApiToken')</c>. It travels only in a per-request <c>X-API-TOKEN</c>
/// header, and the vendor ECHOES it in a 401 body (API doc §1), which is therefore never read into text.
/// </summary>
public sealed class VaisalaXweatherSettings : VaisalaSettingsBase
{
    private string _apiToken = SeeDbSentinel;

    internal override VaisalaApiDescriptor Descriptor => VaisalaApis.Xweather;

    public override string BaseUrl { get; set; } = VaisalaApis.Xweather.DefaultBaseUrl;

    /// <summary>🔒 The WeatherDesk API token. Trimmed on assignment. Never logged.</summary>
    public string ApiToken
    {
        get => _apiToken;
        set => _apiToken = Trimmed(value);
    }

    internal override string CredentialParamNames => "ApiToken";

    internal override IReadOnlyList<string> SecretValues() =>
        string.IsNullOrEmpty(ApiToken) ? Array.Empty<string>() : new[] { ApiToken };

    protected override void ValidateCredentials(List<string> errors) => Credential(errors, nameof(ApiToken), ApiToken);
}
