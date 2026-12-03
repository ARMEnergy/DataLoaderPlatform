using DataLoader.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace DataLoader.Hyperion;

/// <summary>One request window of one endpoint.</summary>
internal sealed class HyperionWorkUnit : WorkUnit
{
    public required HyperionEndpoint Endpoint { get; init; }

    /// <summary>Inclusive first date of the request window; null for an endpoint without dates.</summary>
    public DateTime? From { get; init; }

    /// <summary>INCLUSIVE last date of the request window (the vendor's <c>end_date</c> is inclusive).</summary>
    public DateTime? To { get; init; }

    /// <summary>
    /// Whether a response with zero rows FAILS this unit (so it is retried on the next run)
    /// instead of recording it done. See docs/design/Hyperion.md §4 "Empty".
    /// </summary>
    public required bool EmptyFails { get; init; }

    /// <summary>The resume key (docs/design/Hyperion.md §4).</summary>
    public required string ResumeKey { get; init; }

    /// <summary>Short human label for logs.</summary>
    public required string Label { get; init; }

    public override string Key => ResumeKey;
    public override string DisplayName => $"{Endpoint.Name} {Label}";
}

/// <summary>
/// Builds the work units for one endpoint. Calls nothing; every date comes from the run context.
///
/// <para>
/// Two clocks, per the platform rule: the run's SLOT (<see cref="LoaderRunContext.ScheduleClockUtc"/>,
/// the dispatcher's scheduled time, else the start) decides the run tokens in hot keys and the
/// hour gates; the run's START (<see cref="LoaderRunContext.StartedAtUtc"/>) decides "today" for
/// every request window.
/// </para>
/// </summary>
internal sealed class HyperionWorkUnitProvider : IWorkUnitProvider<HyperionWorkUnit>
{
    private readonly HyperionEndpoint _endpoint;
    private readonly HyperionSettings _settings;
    private readonly ILogger _logger;

    public HyperionWorkUnitProvider(HyperionEndpoint endpoint, HyperionSettings settings, ILogger logger)
    {
        _endpoint = endpoint;
        _settings = settings;
        _logger = logger;
    }

    public Task<IReadOnlyList<HyperionWorkUnit>> GetWorkUnitsAsync(LoaderRunContext context)
    {
        var units = Build(context);
        _logger.LogInformation("Hyperion {Endpoint}: {Count} work unit(s)", _endpoint.Name, units.Count);
        return Task.FromResult<IReadOnlyList<HyperionWorkUnit>>(units);
    }

    internal List<HyperionWorkUnit> Build(LoaderRunContext context)
    {
        var slot = HyperionTime.ToCentral(context.ScheduleClockUtc);
        var today = HyperionTime.ToCentral(context.StartedAtUtc).Date;
        var units = new List<HyperionWorkUnit>();

        if (slot.Hour >= _settings.EarliestHourCentral)
        {
            switch (_endpoint.Mode)
            {
                case HyperionMode.Intraday:
                    if (slot.Hour <= _settings.IntradayLastHourCentral)
                        units.Add(Window(today.AddDays(-Math.Max(0, _settings.IntradayDaysBack)), today,
                            $"run={slot:yyyyMMddHH}", emptyFails: true));
                    break;

                case HyperionMode.DailyWindow:
                    var back = Math.Max(Math.Max(0, _settings.DaysBack), _endpoint.MinDaysBack ?? 0);
                    units.Add(Window(today.AddDays(-back), today, $"run={HyperionTime.Compact(slot)}", emptyFails: true));
                    break;

                case HyperionMode.Snapshot:
                    units.Add(new HyperionWorkUnit
                    {
                        Endpoint = _endpoint,
                        EmptyFails = true,
                        ResumeKey = $"{_endpoint.Name};run={HyperionTime.Compact(slot)}",
                        Label = $"snapshot {HyperionTime.IsoDate(slot)}"
                    });
                    break;

                case HyperionMode.ForecastMonth:
                    var month = HyperionTime.MonthStart(today);
                    units.Add(new HyperionWorkUnit
                    {
                        Endpoint = _endpoint,
                        From = month,
                        To = month,
                        EmptyFails = true,
                        ResumeKey = $"{_endpoint.Name};month={HyperionTime.Month(month)};run={HyperionTime.Compact(slot)}",
                        Label = $"month {HyperionTime.Month(month)} (run {HyperionTime.IsoDate(slot)})"
                    });
                    break;

                case HyperionMode.ProductionMonths:
                    var week = HyperionTime.LastWeekday(slot.Date, _settings.ProductionRefreshDay);
                    var current = HyperionTime.MonthStart(today);
                    for (var i = Math.Max(0, _settings.ProductionHotMonths); i >= 0; i--)
                    {
                        var m = current.AddMonths(-i);
                        units.Add(new HyperionWorkUnit
                        {
                            Endpoint = _endpoint,
                            From = m,
                            To = m,
                            // The current and previous month may legitimately be (nearly) empty:
                            // production is reported months late.
                            EmptyFails = i >= 2,
                            ResumeKey = $"{_endpoint.Name};month={HyperionTime.Month(m)};week={HyperionTime.Compact(week)}",
                            Label = $"month {HyperionTime.Month(m)} (week of {HyperionTime.IsoDate(week)})"
                        });
                    }
                    break;

                default:
                    throw new InvalidOperationException($"Unknown mode {_endpoint.Mode}.");
            }
        }

        // A backfill is ADDED to the scheduled units and is not gated by the hour: an explicit
        // operator request. Its units are settled - read once, never re-read.
        if (BackfillRange() is var (from, to) && _settings.BackfillApplies(_endpoint))
        {
            var scheduled = units.Select(u => u.Key).ToHashSet(StringComparer.Ordinal);
            units.AddRange(BackfillUnits(from, to, today).Where(u => !scheduled.Contains(u.Key)));
        }

        return units;
    }

    private HyperionWorkUnit Window(DateTime from, DateTime to, string? runToken, bool emptyFails) => new()
    {
        Endpoint = _endpoint,
        From = from,
        To = to,
        EmptyFails = emptyFails,
        ResumeKey = $"{_endpoint.Name};days={HyperionTime.IsoDate(from)}..{HyperionTime.IsoDate(to)}" +
                    (runToken is null ? string.Empty : $";{runToken}"),
        Label = $"{HyperionTime.IsoDate(from)}..{HyperionTime.IsoDate(to)}" + (runToken is null ? " (backfill)" : $" ({runToken})")
    };

    private IEnumerable<HyperionWorkUnit> BackfillUnits(DateTime from, DateTime to, DateTime today)
    {
        if (to > today) to = today;
        if (from > to) yield break;

        if (_endpoint.Mode == HyperionMode.ProductionMonths)
        {
            // Hot months are re-read weekly under their own keys; a backfill covers only the
            // settled months before them, each read once.
            var firstHot = HyperionTime.MonthStart(today).AddMonths(-Math.Max(0, _settings.ProductionHotMonths));
            for (var m = HyperionTime.MonthStart(from); m <= to && m < firstHot; m = m.AddMonths(1))
                yield return new HyperionWorkUnit
                {
                    Endpoint = _endpoint,
                    From = m,
                    To = m,
                    // A settled month is read once: an empty answer from the vendor's history on
                    // must fail (and be retried), or the month is recorded done forever. Before
                    // the history begins, a month is legitimately empty.
                    EmptyFails = m >= HyperionTime.MonthStart(_settings.ProductionHistoryStart),
                    ResumeKey = $"{_endpoint.Name};month={HyperionTime.Month(m)}",
                    Label = $"month {HyperionTime.Month(m)} (backfill)"
                };
            yield break;
        }

        var chunk = Math.Max(1, _settings.BackfillChunkDays);
        for (var start = from; start <= to; start = start.AddDays(chunk))
        {
            var end = start.AddDays(chunk - 1);
            if (end > to) end = to;
            yield return Window(start, end, runToken: null, emptyFails: false);
        }
    }

    /// <summary>
    /// The backfill range from <c>BackfillFrom</c>/<c>BackfillTo</c>, or null. The context's
    /// DateFrom/DateTo are deliberately NOT used (see <see cref="HyperionSettings.BackfillFrom"/>).
    /// </summary>
    private (DateTime From, DateTime To)? BackfillRange()
    {
        var (from, to) = (_settings.BackfillFrom, _settings.BackfillTo);
        if (from is null && to is null) return null;
        if (from is null || to is null)
            throw new InvalidOperationException(
                "Hyperion: set BOTH BackfillFrom and BackfillTo, or neither " +
                $"(BackfillFrom={from:yyyy-MM-dd}, BackfillTo={to:yyyy-MM-dd}).");
        if (from.Value.Date > to.Value.Date)
            throw new InvalidOperationException(
                $"Hyperion: BackfillFrom {from:yyyy-MM-dd} is after BackfillTo {to:yyyy-MM-dd}.");
        return (from.Value.Date, to.Value.Date);
    }
}
