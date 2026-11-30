using System.Globalization;

namespace DataLoader.Core.Abstractions;

/// <summary>
/// <c>DLP_SCHEDULED_AT</c>: the cron slot a dispatcher-started loader is running for (spec A.5). Set by
/// <c>LoaderProcessLauncher</c> as Central ISO 8601 with offset; absent for Task Scheduler, manual and
/// OnDemand runs. A value that cannot be right is ignored with a warning — the run then behaves as today.
/// </summary>
public static class ScheduledTime
{
    public const string VariableName = "DLP_SCHEDULED_AT";

    /// <summary>
    /// <c>DLP_REQUEST_ID</c>: set by the launcher for EVERY dispatcher launch (slot or OnDemand). Without it a
    /// slot or a request type was not set by the dispatcher (a leftover machine/user variable) and is ignored.
    /// </summary>
    public const string RequestIdVariableName = "DLP_REQUEST_ID";

    /// <summary>
    /// <c>DLP_REQUEST_TYPE</c>: set by the launcher to <see cref="OnDemandRequestType"/> for a launch with no slot
    /// (an OnDemand request), and removed for a slot launch. See <see cref="ResolveOnDemand"/>.
    /// </summary>
    public const string RequestTypeVariableName = "DLP_REQUEST_TYPE";

    /// <summary>The only <see cref="RequestTypeVariableName"/> value that means anything (exact, case-sensitive).</summary>
    public const string OnDemandRequestType = "OnDemand";

    /// <summary>The exact format the launcher writes.</summary>
    public const string Format = "yyyy-MM-ddTHH:mm:sszzz";

    /// <summary>A slot this far after the run start is a bug (clock skew is seconds, not minutes).</summary>
    public static readonly TimeSpan MaxAheadOfStart = TimeSpan.FromMinutes(5);

    /// <summary>
    /// No dispatcher start is this late: catch-up reaches back at most <c>CatchUpMinutes</c> (at most 1440, 24 h)
    /// plus slack. Tight on purpose, so a leaked variable stops freezing slot decisions within a day.
    /// </summary>
    public static readonly TimeSpan MaxBehindStart = TimeSpan.FromHours(26);

    /// <summary>
    /// The scheduled slot, or null when <paramref name="raw"/> is absent or unusable (then
    /// <paramref name="warning"/> says why; null when simply absent).
    /// </summary>
    public static DateTimeOffset? Resolve(string? raw, string? requestIdRaw, DateTime startedAtUtc, int loaderCount, out string? warning)
    {
        warning = null;
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var shown = Sanitise(raw);

        if (!DateTimeOffset.TryParseExact(raw.Trim(), Format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
        {
            warning = $"{VariableName}='{shown}' is not a valid {Format} time; ignored";
            return null;
        }

        if (loaderCount != 1)
        {
            warning = $"{VariableName}='{shown}' is set but this run has {loaderCount} loaders (the dispatcher starts one); ignored";
            return null;
        }

        if (!long.TryParse(requestIdRaw?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var requestId) || requestId <= 0)
        {
            warning = $"{VariableName}='{shown}' is set without {RequestIdVariableName}, so it was not set by the dispatcher " +
                      "(a leftover machine/user variable?); ignored";
            return null;
        }

        var start = new DateTimeOffset(DateTime.SpecifyKind(startedAtUtc, DateTimeKind.Utc));
        if (at - start > MaxAheadOfStart)
        {
            warning = $"{VariableName}='{shown}' is after the run start ({start:yyyy-MM-dd HH:mm:ss} UTC); ignored";
            return null;
        }
        if (start - at > MaxBehindStart)
        {
            warning = $"{VariableName}='{shown}' is more than 26 hours before the run start; ignored";
            return null;
        }

        return at;
    }

    /// <summary>
    /// The OnDemand request this run was launched for, or null for any other run. It is an on-demand run only
    /// when ALL hold: <c>DLP_REQUEST_TYPE</c> is exactly <c>OnDemand</c>, <c>DLP_REQUEST_ID</c> is a positive
    /// long, <c>DLP_SCHEDULED_AT</c> is absent, and the run has exactly one loader. The dispatcher sets exactly
    /// that combination; anything else is a leftover or hand-set variable, and a single leaked variable must not
    /// switch every run to the heavier on-demand behaviour. <paramref name="warning"/> says why when
    /// <c>DLP_REQUEST_TYPE</c> is set but the rest is inconsistent; null when it is simply absent.
    /// </summary>
    public static long? ResolveOnDemand(
        string? requestTypeRaw, string? requestIdRaw, string? scheduledAtRaw, int loaderCount, out string? warning)
    {
        warning = null;
        if (string.IsNullOrWhiteSpace(requestTypeRaw)) return null;

        var prefix = $"{RequestTypeVariableName}='{Sanitise(requestTypeRaw)}'";
        const string Ignored = "; not treated as an on-demand run";

        if (!string.Equals(requestTypeRaw, OnDemandRequestType, StringComparison.Ordinal))
        {
            warning = $"{prefix} is not '{OnDemandRequestType}'{Ignored}";
            return null;
        }

        if (!long.TryParse(requestIdRaw?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var requestId) || requestId <= 0)
        {
            warning = $"{prefix} is set without a valid {RequestIdVariableName}, so it was not set by the dispatcher " +
                      $"(a leftover machine/user variable?){Ignored}";
            return null;
        }

        if (!string.IsNullOrWhiteSpace(scheduledAtRaw))
        {
            warning = $"{prefix} is set together with {VariableName} (the dispatcher sets one or the other){Ignored}";
            return null;
        }

        if (loaderCount != 1)
        {
            warning = $"{prefix} is set but this run has {loaderCount} loaders (the dispatcher starts one){Ignored}";
            return null;
        }

        return requestId;
    }

    /// <summary>
    /// The raw value for a log line: at most 64 characters; control characters and the Unicode line and
    /// paragraph separators (which can also break a log line) shown as '?'.
    /// </summary>
    private static string Sanitise(string raw)
    {
        var cut = raw.Length > 64 ? raw[..64] : raw;
        return string.Create(cut.Length, cut, static (span, src) =>
        {
            for (var i = 0; i < src.Length; i++)
            {
                var c = src[i];
                var category = char.GetUnicodeCategory(c);
                var unsafeChar = char.IsControl(c)
                    || category is System.Globalization.UnicodeCategory.LineSeparator
                                or System.Globalization.UnicodeCategory.ParagraphSeparator;
                span[i] = unsafeChar ? '?' : c;
            }
        });
    }
}
