using DataLoader.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace DataLoader.Misc.Vaisala;

/// <summary>Resume-key zone (design §6).</summary>
public enum VaisalaZone
{
    /// <summary>Age 0: keyed on the slot's Central HOUR, re-read every run.</summary>
    Today,

    /// <summary>Age 1 … <c>SettledAfterDays</c>: keyed on the slot's Central DATE, re-read once a day.</summary>
    Hot,

    /// <summary>Older: stable key, read once successfully and skipped forever after.</summary>
    Settled,
}

/// <summary>
/// One project × one Central creation day <c>D</c> (design §4, §6). The window is
/// <c>[Central midnight D, Central midnight D+1)</c> as instants, so 23/25-hour days come out right.
/// The key never carries a credential, a URL or a run id.
/// </summary>
public sealed class VaisalaWorkUnit : WorkUnit
{
    public required string LoaderId { get; init; }
    public required VaisalaProject Project { get; init; }

    /// <summary>The Central creation day <c>D</c>.</summary>
    public required DateOnly Day { get; init; }

    /// <summary>The run's Central calendar day.</summary>
    public required DateOnly TodayCentral { get; init; }

    public required VaisalaZone Zone { get; init; }

    /// <summary>Inclusive lower bound on <c>creation_time</c>.</summary>
    public required DateTimeOffset WindowStart { get; init; }

    /// <summary>Exclusive upper bound on <c>creation_time</c>; the first page's <c>max_creation_time</c>.</summary>
    public required DateTimeOffset WindowEnd { get; init; }

    public required string KeyValue { get; init; }

    public override string Key => KeyValue;

    /// <summary><c>todayCentral − D</c>.</summary>
    public int Age => TodayCentral.DayNumber - Day.DayNumber;

    public override string DisplayName => $"{LoaderId} {Project.Name} {VaisalaTime.Format(Day)} ({Zone.ToString().ToLowerInvariant()})";
}

/// <summary>
/// Discovers the projects (design §5.1; a failure fails the run) and enumerates one unit per
/// <c>(project, D)</c>, newest day first (design §6).
/// </summary>
public sealed class VaisalaWorkUnitProvider : IWorkUnitProvider<VaisalaWorkUnit>
{
    private readonly VaisalaApiDescriptor _descriptor;
    private readonly VaisalaSettingsBase _settings;
    private readonly VaisalaDiscovery _discovery;
    private readonly ILogger _logger;

    public VaisalaWorkUnitProvider(VaisalaApiDescriptor descriptor, VaisalaSettingsBase settings, VaisalaDiscovery discovery, ILogger logger)
    {
        _descriptor = descriptor;
        _settings = settings;
        _discovery = discovery;
        _logger = logger;
    }

    public async Task<IReadOnlyList<VaisalaWorkUnit>> GetWorkUnitsAsync(LoaderRunContext context)
    {
        // Platform:DefaultDaysBackStart sets these on every run and would silently clip the window
        // to 90 days (the NUCORE platform-window leak), so they are ignored (design §3).
        if (context.DateFrom is not null || context.DateTo is not null)
            _logger.LogInformation("[{Loader}] DateFrom/DateTo are ignored; the window comes from StartDate, DaysBack and the run start (design §3)",
                _descriptor.LoaderId);

        var projects = await _discovery.DiscoverAsync(context.CancellationToken).ConfigureAwait(false);
        var units = Build(_descriptor.LoaderId, _settings, projects, context.StartedAtUtc, context.ScheduleClockUtc);
        _logger.LogInformation("[{Loader}] {Count} unit(s) over {Projects} project(s): {Today} today, {Hot} hot, {Settled} settled",
            _descriptor.LoaderId, units.Count, projects.Count,
            units.Count(u => u.Zone == VaisalaZone.Today), units.Count(u => u.Zone == VaisalaZone.Hot), units.Count(u => u.Zone == VaisalaZone.Settled));
        return units;
    }

    /// <summary><c>Start = min(StartDate, todayCentral − DaysBack)</c>; <c>End = todayCentral</c> (today included). Pure.</summary>
    internal static (DateOnly Start, DateOnly End, DateOnly TodayCentral) Range(VaisalaSettingsBase settings, DateTime startedAtUtc)
    {
        var today = VaisalaTime.TodayCentral(startedAtUtc);
        var daysBackFloor = today.AddDays(-Math.Max(1, settings.DaysBack));
        var start = settings.StartDate < daysBackFloor ? settings.StartDate : daysBackFloor;
        return (start, today, today);
    }

    /// <summary>The zone of a day <paramref name="age"/> days old (design §6).</summary>
    internal static VaisalaZone ZoneFor(int age, int settledAfterDays) =>
        age <= 0 ? VaisalaZone.Today : age <= settledAfterDays ? VaisalaZone.Hot : VaisalaZone.Settled;

    /// <summary>
    /// <c>{LoaderId}|{projectKey}|{D}</c>, plus <c>|run={slot:yyyy-MM-ddTHHzzz}</c> today or
    /// <c>|run={slot:yyyy-MM-dd}</c> while hot (design §6). <paramref name="clockUtc"/> is
    /// <c>ScheduleClockUtc</c> (the slot, else the start): the platform rule for hot tokens.
    /// </summary>
    internal static string KeyFor(string loaderId, string projectKey, DateOnly day, VaisalaZone zone, DateTime clockUtc)
    {
        var key = $"{loaderId}|{projectKey}|{VaisalaTime.Format(day)}";
        return zone switch
        {
            VaisalaZone.Today => $"{key}|run={VaisalaTime.SlotHourToken(clockUtc)}",
            VaisalaZone.Hot => $"{key}|run={VaisalaTime.SlotDayToken(clockUtc)}",
            _ => key,
        };
    }

    /// <param name="clockUtc">The scheduled slot (else the start); only the hot tokens use it. Null = the start.</param>
    internal static List<VaisalaWorkUnit> Build(
        string loaderId, VaisalaSettingsBase settings, IReadOnlyList<VaisalaProject> projects, DateTime startedAtUtc, DateTime? clockUtc = null)
    {
        var (start, end, today) = Range(settings, startedAtUtc);
        var clock = clockUtc ?? startedAtUtc;
        var units = new List<VaisalaWorkUnit>();

        // Newest day first, every project for that day: a partial run lands the freshest data first.
        for (var d = end; d >= start; d = d.AddDays(-1))
        {
            var zone = ZoneFor(today.DayNumber - d.DayNumber, settings.SettledAfterDays);
            var from = VaisalaTime.CentralMidnight(d);
            var to = VaisalaTime.CentralMidnight(d.AddDays(1));
            foreach (var p in projects)
            {
                units.Add(new VaisalaWorkUnit
                {
                    LoaderId = loaderId,
                    Project = p,
                    Day = d,
                    TodayCentral = today,
                    Zone = zone,
                    WindowStart = from,
                    WindowEnd = to,
                    KeyValue = KeyFor(loaderId, p.Key, d, zone, clock),
                });
            }
        }

        return units;
    }
}
