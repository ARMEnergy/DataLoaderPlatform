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
    /// close its own run first; the kill is the backstop for one that cannot. The kill time is fixed at
    /// launch (<c>core.LoaderRunRequest.KillAfterAt</c>), so changing either setting affects later runs only.
    /// </summary>
    public int KillGraceMinutes { get; set; } = 15;

    /// <summary>How long to wait for a <c>\DLP\</c> task to show it started (spec A.6).</summary>
    public int TaskStartConfirmSeconds { get; set; } = 30;

    /// <summary>
    /// Folder holding <c>&lt;Loader&gt;.cmd</c>. Empty: the <c>DataLoaderPlatform</c> environment
    /// variable, else two levels above the running exe when it runs from <c>Releases\&lt;ts&gt;\</c>.
    /// </summary>
    public string? PlatformRoot { get; set; }

    /// <summary>
    /// Every out-of-range setting, empty when all are valid. <c>--dispatch</c> refuses to run a pass with any
    /// problem (exit 1, no database access); loaders never read these settings, so they are unaffected.
    /// </summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();

        void Range(string key, int value, int min, int max)
        {
            if (value < min || value > max)
                problems.Add($"{SectionName}:{key} = {value} is outside {min}-{max}");
        }

        Range(nameof(OnTimeToleranceMinutes), OnTimeToleranceMinutes, 1, 60);
        Range(nameof(MaxStartsPerPass), MaxStartsPerPass, 1, 100);
        Range(nameof(PassRetentionDays), PassRetentionDays, 1, 3650);
        Range(nameof(KillGraceMinutes), KillGraceMinutes, 0, 240);
        Range(nameof(TaskStartConfirmSeconds), TaskStartConfirmSeconds, 2, 300);
        return problems;
    }
}
