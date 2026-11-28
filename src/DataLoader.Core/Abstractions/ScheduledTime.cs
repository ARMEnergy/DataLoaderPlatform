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

    /// <summary>The exact format the launcher writes.</summary>
    public const string Format = "yyyy-MM-ddTHH:mm:sszzz";

    /// <summary>A slot this far after the run start is a bug (clock skew is seconds, not minutes).</summary>
    public static readonly TimeSpan MaxAheadOfStart = TimeSpan.FromMinutes(5);

    /// <summary>No catch-up reaches back this far (the planner enumerates at most 7 days).</summary>
    public static readonly TimeSpan MaxBehindStart = TimeSpan.FromDays(7);

    /// <summary>
    /// The scheduled slot, or null when <paramref name="raw"/> is absent or unusable (then
    /// <paramref name="warning"/> says why; null when simply absent).
    /// </summary>
    public static DateTimeOffset? Resolve(string? raw, DateTime startedAtUtc, int loaderCount, out string? warning)
    {
        warning = null;
        if (string.IsNullOrWhiteSpace(raw)) return null;

        if (!DateTimeOffset.TryParseExact(raw.Trim(), Format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
        {
            warning = $"{VariableName}='{raw}' is not a valid {Format} time; ignored";
            return null;
        }

        if (loaderCount != 1)
        {
            warning = $"{VariableName} is set but this run has {loaderCount} loaders (the dispatcher starts one); ignored";
            return null;
        }

        var start = new DateTimeOffset(DateTime.SpecifyKind(startedAtUtc, DateTimeKind.Utc));
        if (at - start > MaxAheadOfStart)
        {
            warning = $"{VariableName}={raw} is after the run start ({start:yyyy-MM-dd HH:mm:ss} UTC); ignored";
            return null;
        }
        if (start - at > MaxBehindStart)
        {
            warning = $"{VariableName}={raw} is more than 7 days before the run start; ignored";
            return null;
        }

        return at;
    }
}
