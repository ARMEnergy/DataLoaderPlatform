namespace DataLoader.Core.Dispatcher;

/// <summary><c>Platform:Dispatcher</c>. Defaults here; keys also listed in appsettings.json.</summary>
public sealed class DispatcherSettings
{
    public const string SectionName = "Platform:Dispatcher";

    /// <summary>False: <c>--dispatch</c> logs one line and exits 0 without touching the database.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>A slot this many minutes old or less is <c>Scheduled</c>; older is <c>CatchUp</c>.</summary>
    public int OnTimeToleranceMinutes { get; set; } = 10;

    /// <summary>Queued requests started per pass, oldest first; the rest wait for the next pass.</summary>
    public int MaxStartsPerPass { get; set; } = 10;

    /// <summary><c>core.DispatcherPass</c> rows older than this are purged (bounded) each pass.</summary>
    public int PassRetentionDays { get; set; } = 30;

    /// <summary>
    /// A loader the dispatcher started is killed once it has run longer than its
    /// <c>Platform:RunDeadlineMinutes</c> plus this grace (spec A.4). The deadline lets the loader
    /// close its own run first; the kill is the backstop for one that cannot.
    /// </summary>
    public int KillGraceMinutes { get; set; } = 15;

    /// <summary>How long to wait for a <c>\DLP\</c> task to show it started (spec A.6).</summary>
    public int TaskStartConfirmSeconds { get; set; } = 30;

    /// <summary>
    /// Folder holding <c>&lt;Loader&gt;.cmd</c>. Empty: the <c>DataLoaderPlatform</c> environment
    /// variable, else two levels above the running exe when it runs from <c>Releases\&lt;ts&gt;\</c>.
    /// </summary>
    public string? PlatformRoot { get; set; }
}
