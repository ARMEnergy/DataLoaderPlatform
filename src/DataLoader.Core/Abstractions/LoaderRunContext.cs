namespace DataLoader.Core.Abstractions;

/// <summary>
/// Everything a loader needs to know about the current run that isn't its own
/// configuration: who's running it, when, and how to cancel.
/// </summary>
public sealed class LoaderRunContext
{
    /// <summary>
    /// Identifier of this whole host run. Every loader on the same run shares
    /// this value; it ties together rows in <c>core.LoaderRun</c> and
    /// <c>core.LoadLog</c>.
    /// </summary>
    public required Guid RunId { get; init; }

    /// <summary>
    /// UTC time the host run started.
    /// </summary>
    public required DateTime StartedAtUtc { get; init; }

    /// <summary>
    /// The cron slot this run is for (<c>DLP_SCHEDULED_AT</c>), Central with offset; null when the run was
    /// not started by the dispatcher for a slot (Task Scheduler, manual, OnDemand). See <see cref="ScheduledTime"/>.
    /// </summary>
    public DateTimeOffset? ScheduledAt { get; init; }

    /// <summary>
    /// The clock a run's SLOT-dependent decisions use: <see cref="ScheduledAt"/> in UTC, else
    /// <see cref="StartedAtUtc"/>. Use it ONLY for "which slot is this" decisions (ICE full version check,
    /// IHS RunHoursCST, RunHour/RunDate hot keys); date windows, "today" and data stamps keep
    /// <see cref="StartedAtUtc"/>, because they describe what data exists now.
    /// </summary>
    public DateTime ScheduleClockUtc => ScheduledAt?.UtcDateTime ?? StartedAtUtc;

    /// <summary>
    /// True only when the dispatcher launched this run for an OnDemand request (<c>DLP_REQUEST_TYPE=OnDemand</c>
    /// with a valid <c>DLP_REQUEST_ID</c>, no slot, one loader; see <see cref="ScheduledTime.ResolveOnDemand"/>).
    /// False for Task Scheduler runs, manual console runs and dispatcher slot (Scheduled/CatchUp) runs. A loader
    /// uses it to do the FULL work a rerun is asked for rather than what the current hour's slot would do (e.g.
    /// every enabled endpoint, a full version check), never to change date windows or keys.
    /// </summary>
    public bool IsOnDemandRequest { get; init; }

    /// <summary>
    /// Optional bounds for time-windowed loaders. A loader is free to ignore
    /// these if its source isn't date-based (e.g. an FTP file drop).
    /// </summary>
    public DateTime? DateFrom { get; init; }
    public DateTime? DateTo { get; init; }

    /// <summary>
    /// Cooperative cancellation for the whole run (Ctrl+C, timeout, etc).
    /// Loaders must observe this.
    /// </summary>
    public required CancellationToken CancellationToken { get; init; }

    /// <summary>
    /// Cancelled only when this loader's run deadline
    /// (<c>Platform:RunDeadlineMinutes</c>) fired. <see cref="CancellationToken"/> is
    /// cancelled too in that case, so a loader never needs to observe this one; it exists
    /// so a pipeline can SAY why it was stopped ("run deadline reached" rather than
    /// "run cancelled") when it closes the in-flight unit's load-log row.
    /// <see cref="System.Threading.CancellationToken.None"/> when no deadline is configured.
    /// </summary>
    public CancellationToken RunDeadlineToken { get; init; }

    /// <summary>
    /// A copy of this context with <see cref="CancellationToken"/> replaced and every other property kept, for a
    /// loader that runs its pipelines under its own linked token. Use it rather than copying the properties by
    /// hand, so a property added later is never dropped.
    /// </summary>
    public LoaderRunContext WithCancellationToken(CancellationToken cancellationToken) =>
        With(cancellationToken, RunDeadlineToken);

    /// <summary>
    /// A copy of this context with both <see cref="CancellationToken"/> and <see cref="RunDeadlineToken"/> replaced
    /// and every other property kept (the host builds each module's context this way). Every property is listed here,
    /// and a reflection test fails if one is added and not copied.
    /// </summary>
    public LoaderRunContext With(CancellationToken cancellationToken, CancellationToken runDeadlineToken) => new()
    {
        RunId = RunId,
        StartedAtUtc = StartedAtUtc,
        ScheduledAt = ScheduledAt,
        IsOnDemandRequest = IsOnDemandRequest,
        DateFrom = DateFrom,
        DateTo = DateTo,
        RunDeadlineToken = runDeadlineToken,
        CancellationToken = cancellationToken,
    };
}
