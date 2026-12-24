using System.Globalization;
using System.Text;

namespace DataLoader.Core.Notifications;

/// <summary>
/// "It works again": sent once, by <see cref="FailureStreakGate"/>, on the first clean success
/// after a failure streak that reached the loader's alert threshold. Only loaders with a
/// failure-streak rule (<c>Platform:Notifications:Loaders</c>) ever produce one.
///
/// <para>Pure, like <see cref="RunFailureReport"/>. No subject prefix here:
/// <see cref="FailureNotifier"/> prepends it on the single send path and redacts the finished
/// message again.</para>
/// </summary>
public sealed class FailureStreakRecoveryNotice : INotificationPayload
{
    public required string HostName { get; init; }
    public required string LoaderId { get; init; }
    public Guid RunId { get; init; }

    /// <summary>The recovering (successful) run's start, Central.</summary>
    public DateTime RecoveredRunStartCentral { get; init; }

    /// <summary>How many consecutive failed runs the streak held.</summary>
    public int FailedRuns { get; init; }

    public DateTime FirstFailedRunStartCentral { get; init; }
    public DateTime LastFailedRunStartCentral { get; init; }

    /// <summary>False when the streak began before the history read's window, so it may have been longer.</summary>
    public bool StreakStartKnown { get; init; } = true;

    /// <summary>The loader's threshold, quoted in the body so the reader knows when mail comes again.</summary>
    public int AlertAfterConsecutiveFailures { get; init; }

    public bool ShouldNotify => true;

    public NotificationMessage BuildMessage()
    {
        var loader = ErrorTextRedactor.Redact(LoaderId);
        var host = ErrorTextRedactor.Redact(HostName);
        var count = StreakStartKnown ? FailedRuns.ToString(CultureInfo.InvariantCulture) : $"at least {FailedRuns}";
        var runs = FailedRuns == 1 ? "run" : "runs";

        var subject = $"RECOVERED: {loader} after {count} failed {runs}";

        var sb = new StringBuilder();
        sb.AppendLine($"Host:              {host}");
        sb.AppendLine($"Loader:            {loader}");
        if (RunId != Guid.Empty)
            sb.AppendLine($"Run id:            {RunId}");
        sb.AppendLine($"Recovered:         {Format(RecoveredRunStartCentral)} Central (start of this run, which succeeded with no failed units)");
        sb.AppendLine($"Failed runs:       {count} in a row");
        sb.AppendLine($"First failed run:  {Format(FirstFailedRunStartCentral)} Central");
        sb.AppendLine($"Last failed run:   {Format(LastFailedRunStartCentral)} Central");
        sb.AppendLine();
        if (!StreakStartKnown)
        {
            sb.AppendLine("The streak began before the 7-day history read, so the first failed run shown is the oldest one in it.");
            sb.AppendLine();
        }
        sb.AppendLine($"Failure e-mails for this loader start again after {AlertAfterConsecutiveFailures} consecutive failed " +
                      $"run(s) (Platform:Notifications:Loaders:{loader}).");
        sb.AppendLine($@"Full output: C:\ETL_Tools\DataLoaderPlatform\Log\{loader}.log");

        return new NotificationMessage(subject, sb.ToString());
    }

    private static string Format(DateTime value) => value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
}
