using DataLoader.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace DataLoader.GridStatusIO;

/// <summary>One request window of one dataset.</summary>
internal sealed class GridStatusIOWorkUnit : WorkUnit
{
    public required GridStatusIODataset Dataset { get; init; }

    /// <summary>Inclusive UTC start of the requested window.</summary>
    public required DateTime StartUtc { get; init; }

    /// <summary>EXCLUSIVE UTC end of the requested window (the vendor's <c>end_time</c> is exclusive).</summary>
    public required DateTime EndUtc { get; init; }

    /// <summary>
    /// The Central report day that stamps <c>ReportDate</c> on forecast rows: the snapshot's
    /// report day, or the run's Central date for an interval unit.
    /// </summary>
    public required DateTime ReportDay { get; init; }

    /// <summary>False once the window is old enough that its key no longer varies by run.</summary>
    public required bool IsHot { get; init; }

    /// <summary>
    /// Whether a 200 with zero rows FAILS this unit (so it is retried) instead of recording it
    /// done. Set by <see cref="GridStatusIOWorkUnitProvider"/> for every unit it builds; null
    /// (hand-built units) falls back to the legacy rule: fail unless hot, except snapshots.
    /// Always false for a dataset with <see cref="GridStatusIODataset.ExpectsRows"/> false.
    /// </summary>
    public bool? EmptyFails { get; init; }

    /// <summary>The resume key (see docs/design/GridStatusIO.md §4.1 for each format).</summary>
    public required string ResumeKey { get; init; }

    /// <summary>Short human label for logs.</summary>
    public required string Label { get; init; }

    public override string Key => ResumeKey;
    public override string DisplayName => $"{Dataset.Name} {Label}";
}

/// <summary>
/// Builds the work units for one dataset. Calls nothing; "now" is injected so tests can pin it.
///
/// ⚠ Budget: the API key allows ~10,000 requests and 50M rows per calendar month (UTC) and
/// 1,200 requests per hour; a blocked key stays down until the 1st. Every unit is at least one
/// request, so the shapes here are chosen to keep a steady-state month near 3,700 requests and
/// ~20M rows (docs/design/GridStatusIO.md §4.1a). A change that adds units per run must be
/// re-costed there; GridStatusIOWorkUnitTests pins the per-dataset daily counts.
/// </summary>
internal sealed class GridStatusIOWorkUnitProvider : IWorkUnitProvider<GridStatusIOWorkUnit>
{
    private readonly GridStatusIODataset _dataset;
    private readonly GridStatusIOSettings _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;

    public GridStatusIOWorkUnitProvider(
        GridStatusIODataset dataset, GridStatusIOSettings settings, TimeProvider clock, ILogger logger)
    {
        _dataset = dataset;
        _settings = settings;
        _clock = clock;
        _logger = logger;
    }

    public Task<IReadOnlyList<GridStatusIOWorkUnit>> GetWorkUnitsAsync(LoaderRunContext context)
    {
        var units = Build(context);

        _logger.LogInformation(
            "GridStatusIO {Dataset}: {Total} work unit(s) - {Hot} hot, {Settled} settled",
            _dataset.Name, units.Count, units.Count(u => u.IsHot), units.Count(u => !u.IsHot));

        return Task.FromResult<IReadOnlyList<GridStatusIOWorkUnit>>(units);
    }

    internal List<GridStatusIOWorkUnit> Build(LoaderRunContext context)
    {
        var nowUtc = _clock.GetUtcNow().UtcDateTime;
        var centralNow = GridStatusIOTime.ToCentral(nowUtc);

        var units = _dataset.Mode switch
        {
            GridStatusIOMode.DailyIntervals  => BuildDaily(centralNow),
            GridStatusIOMode.HourlyIntervals => BuildHourly(nowUtc, centralNow),
            GridStatusIOMode.DayAhead        => BuildDayAhead(centralNow),
            GridStatusIOMode.DailySnapshot   => BuildSnapshot(centralNow),
            _ => throw new InvalidOperationException($"Unknown mode {_dataset.Mode}.")
        };

        // A backfill is ADDED to the scheduled units, never a replacement: while the env vars
        // are set, the day-ahead slots, the recent unit and the settled final read must keep
        // running, or a backfill run could itself lose a delivery day. Not gated by
        // EarliestHourCentral (an explicit operator request). Snapshots have no backfill.
        if (_dataset.Mode != GridStatusIOMode.DailySnapshot && BackfillRange() is var (from, to))
        {
            var scheduled = units.Select(u => u.Key).ToHashSet(StringComparer.Ordinal);
            units.AddRange(RangeUnits(from, to, centralNow.Date, settledChunk: _settings.BackfillChunkDays,
                hotChunk: _settings.BackfillChunkDays).Where(u => !scheduled.Contains(u.Key)));
        }

        return units;
    }

    /// <summary>
    /// The backfill range from <c>BackfillFrom</c>/<c>BackfillTo</c>, or null. The context's
    /// DateFrom/DateTo are deliberately NOT used: see GridStatusIOSettings.BackfillFrom.
    /// </summary>
    private (DateTime From, DateTime To)? BackfillRange()
    {
        var (from, to) = (_settings.BackfillFrom, _settings.BackfillTo);
        if (from is null && to is null) return null;
        if (from is null || to is null)
            throw new InvalidOperationException(
                "GridStatusIO: set BOTH BackfillFrom and BackfillTo, or neither " +
                $"(BackfillFrom={from:yyyy-MM-dd}, BackfillTo={to:yyyy-MM-dd}).");
        if (from.Value.Date > to.Value.Date)
            throw new InvalidOperationException(
                $"GridStatusIO BackfillFrom ({from:yyyy-MM-dd}) is after BackfillTo ({to:yyyy-MM-dd}).");
        return (from.Value.Date, to.Value.Date);
    }

    private bool BeforeEarliestHour(DateTime centralNow)
    {
        if (centralNow.Hour >= _settings.EarliestHourCentral) return false;

        _logger.LogInformation(
            "GridStatusIO {Dataset}: Central hour {Hour} is before EarliestHourCentral {Earliest}; " +
            "no units this run (not an error)",
            _dataset.Name, centralNow.Hour, _settings.EarliestHourCentral);
        return true;
    }

    /// <summary>Effective <c>DaysBack</c>: the setting, floored by the descriptor.</summary>
    internal int EffectiveDaysBack => Math.Max(Math.Max(0, _settings.DaysBack), _dataset.MinDaysBack ?? 0);

    /// <summary>Effective <c>SettledAfterDays</c>: the setting, floored by the descriptor.</summary>
    internal int EffectiveSettledAfterDays =>
        Math.Max(Math.Max(0, _settings.SettledAfterDays), _dataset.MinSettledAfterDays ?? 0);

    private bool EmptyFailsIf(bool condition) => _dataset.ExpectsRows && condition;

    // ------------------------------------------------------------- DailyIntervals

    private List<GridStatusIOWorkUnit> BuildDaily(DateTime centralNow)
    {
        if (BeforeEarliestHour(centralNow)) return new();
        return CorrectionUnits(centralNow.Date);
    }

    /// <summary>
    /// The scheduled correction pass over <c>today−DaysBack … today+LastDayOffset</c> as ONE
    /// unit per hot/settled span instead of one unit per day.
    /// <para>
    /// The days are still hot or settled by the same rule (hot while D &gt; today −
    /// <c>SettledAfterDays</c>), so each day is re-read once per Central day for exactly as
    /// long as before; only the request count changes. With the 10/10 defaults that is one
    /// hot unit over the newest 9 days (key carries the run date) plus one settled day unit
    /// (stable key) — 2 requests a day per dataset instead of 10.
    /// </para>
    /// <para>
    /// ⚠ Settled days stay ONE-DAY units here: a multi-day settled span's key would shift every
    /// day (with DaysBack &gt; SettledAfterDays), re-reading every "settled" day daily. One-day
    /// keys are stable, so only the newest settled day ever costs a request.
    /// </para>
    /// </summary>
    private List<GridStatusIOWorkUnit> CorrectionUnits(DateTime today)
    {
        if (_dataset.NoCorrections) return new();

        var first = today.AddDays(-EffectiveDaysBack);
        var last = today.AddDays(_dataset.LastDayOffset);
        return RangeUnits(first, last, today, settledChunk: 1, hotChunk: int.MaxValue);
    }

    /// <summary>
    /// Units over the Central days <c>[first, last]</c>: the days are split into the settled
    /// span (D ≤ today − SettledAfterDays, stable keys) and the hot span (key carries the
    /// Central run date, so it is re-read once per day), and each span is cut into chunks of at
    /// most <paramref name="settledChunk"/> / <paramref name="hotChunk"/> days, one unit each.
    /// <para>
    /// A one-day chunk keeps the original <c>"{ds};day=yyyy-MM-dd"</c> key, so a resume key
    /// recorded before chunking still matches.
    /// </para>
    /// </summary>
    private List<GridStatusIOWorkUnit> RangeUnits(DateTime first, DateTime last, DateTime today,
        int settledChunk, int hotChunk)
    {
        var units = new List<GridStatusIOWorkUnit>();
        if (last < first) return units;

        var lastSettled = today.AddDays(-EffectiveSettledAfterDays);   // D ≤ this is settled
        var runToken = today.ToString("yyyyMMdd", GridStatusIOTime.Inv);

        void AddSpan(DateTime spanFirst, DateTime spanLast, bool hot)
        {
            var chunk = Math.Max(1, hot ? hotChunk : settledChunk);
            var start = spanFirst;
            while (start <= spanLast)
            {
                // Compare in days first: start.AddDays(int.MaxValue - 1) would overflow.
                var end = chunk >= (spanLast - start).Days + 1 ? spanLast : start.AddDays(chunk - 1);

                var label = start == end
                    ? $"day={GridStatusIOTime.IsoDate(start)}"
                    : $"days={GridStatusIOTime.IsoDate(start)}..{GridStatusIOTime.IsoDate(end)}";
                var baseKey = $"{_dataset.Name};{label}";

                units.Add(new GridStatusIOWorkUnit
                {
                    Dataset = _dataset,
                    StartUtc = GridStatusIOTime.CentralMidnightUtc(start),
                    EndUtc = GridStatusIOTime.CentralMidnightUtc(end.AddDays(1)),
                    ReportDay = today,
                    IsHot = hot,
                    // A settled span must have data. A hot span may be empty only when it is a
                    // single day (vendor ingestion lag on the newest day); several hot days all
                    // empty is an outage, and succeeding would skip them for today.
                    EmptyFails = EmptyFailsIf(!hot || end > start),
                    ResumeKey = hot ? $"{baseKey};run={runToken}" : baseKey,
                    Label = label
                });

                start = end.AddDays(1);
            }
        }

        var settledLast = last < lastSettled ? last : lastSettled;
        if (first <= settledLast) AddSpan(first, settledLast, hot: false);

        var hotFirst = first > lastSettled ? first : lastSettled.AddDays(1);
        if (hotFirst <= last) AddSpan(hotFirst, last, hot: true);

        return units;
    }

    // ------------------------------------------------------------ HourlyIntervals

    /// <summary>
    /// HourlyIntervals, budgeted against the vendor's request limits:
    /// <list type="bullet">
    ///   <item><b>Explicit run window</b> (backfill): chunked Central-day units, exactly as
    ///     DailyIntervals. The 2026-11-19 backfill made one request per HOUR (2,184 per dataset
    ///     for 91 days) and exhausted the key.</item>
    ///   <item><b>Scheduled run</b>: ONE "recent" unit covering the last <c>RecentHours</c>
    ///     closed hours (minus <c>LagHours</c>), re-read every run for freshness, plus the daily
    ///     correction pass over <c>today−DaysBack … yesterday</c>. The correction pass is what
    ///     makes every hour durable: an hour missed by the recent window (a run outage longer
    ///     than <c>RecentHours</c>) is filled by it.</item>
    /// </list>
    /// </summary>
    private List<GridStatusIOWorkUnit> BuildHourly(DateTime nowUtc, DateTime centralNow)
    {
        var reportDay = centralNow.Date;
        var units = new List<GridStatusIOWorkUnit>();

        // The slot: the latest UTC hour that is a multiple of RecentEveryHours. Runs between two
        // slot boundaries rebuild the same key, so each slot costs ONE request (and a failed slot
        // is retried by the next hourly run).
        var every = Math.Max(1, _settings.RecentEveryHours);
        var floorHour = GridStatusIOTime.FloorHour(nowUtc);
        var floorNow = floorHour.AddHours(-(floorHour.Hour % every));
        var end = floorNow.AddHours(-Math.Max(0, _dataset.LagHours));   // exclusive
        var start = floorNow.AddHours(-Math.Max(1, _settings.RecentHours));
        if (end > start)
        {
            var label = $"recent={start.ToString("yyyy-MM-dd'T'HH", GridStatusIOTime.Inv)}" +
                        $"..{end.ToString("yyyy-MM-dd'T'HH", GridStatusIOTime.Inv)}";
            units.Add(new GridStatusIOWorkUnit
            {
                Dataset = _dataset,
                StartUtc = start,
                EndUtc = end,
                ReportDay = reportDay,
                // Always hot: the key carries the UTC run hour, so each hourly run reads it once.
                IsHot = true,
                // The newest hours may not be ingested yet; the correction pass is the backstop.
                EmptyFails = false,
                ResumeKey = $"{_dataset.Name};recent;run={floorNow.ToString("yyyyMMddHH", GridStatusIOTime.Inv)}",
                Label = label
            });
        }

        // Daily correction pass. Keys carry the Central run DATE, so the hourly schedule reads
        // it once per day, not once per run. Not gated by EarliestHourCentral (that gate waits
        // for the vendor's overnight publication; these days are already published).
        units.AddRange(CorrectionUnits(reportDay));

        return units;
    }

    // ------------------------------------------------------------------ DayAhead

    /// <summary>
    /// DayAhead: a day-ahead market publishes delivery day D once, on D−1. Reading it every
    /// hour (as HourlyIntervals did) cost 24 requests a day for nothing new.
    /// <list type="bullet">
    ///   <item>For delivery days <b>today and tomorrow</b>, one unit per slot in
    ///     <c>DayAheadSlotsCentral</c> whose instant — D−1 at that Central hour — has passed.
    ///     Key <c>"{ds};da=yyyy-MM-dd;slot=HH"</c> is stable, so each slot is read once. Today's
    ///     units are yesterday's slots: already-complete ones are skipped before any request,
    ///     and one that failed is retried.</item>
    ///   <item>An empty read is legitimate at an early slot (the market has not cleared or the
    ///     vendor has not ingested it) but FAILS at the last slot, so a late publication is
    ///     retried hourly rather than lost. The last-slot unit is rebuilt for the previous
    ///     <see cref="DayAheadRetryDays"/> delivery days too: a completed key is skipped before
    ///     any request, so this costs nothing in steady state, and a failed one keeps retrying
    ///     (CAISO has no correction pass to rescue it).</item>
    ///   <item>The window is the delivery day in the MARKET's time zone
    ///     (<see cref="GridStatusIODataset.MarketTimeZone"/>; Pacific for CAISO).</item>
    ///   <item>Plus the daily correction pass unless the descriptor says
    ///     <c>NoCorrections</c> (CAISO: 188k rows a day; a 10-day re-read alone would exceed
    ///     the key's 50M-row month — owner decision 2026-12-01).</item>
    /// </list>
    /// </summary>
    private List<GridStatusIOWorkUnit> BuildDayAhead(DateTime centralNow)
    {
        var today = centralNow.Date;
        var units = new List<GridStatusIOWorkUnit>();
        var slots = _dataset.DayAheadSlotsCentral.OrderBy(h => h).ToList();
        var zone = _dataset.MarketTimeZone;

        for (var delivery = today.AddDays(-DayAheadRetryDays); delivery <= today.AddDays(1); delivery = delivery.AddDays(1))
        {
            for (var i = 0; i < slots.Count; i++)
            {
                var isLast = i == slots.Count - 1;
                // Older delivery days carry only the last (must-have-rows) slot, as a retry.
                if (delivery < today && !isLast) continue;

                var slotInstant = delivery.AddDays(-1).AddHours(slots[i]);   // Central wall clock
                if (centralNow < slotInstant) continue;

                var label = $"da={GridStatusIOTime.IsoDate(delivery)};slot={slots[i]:00}";
                units.Add(new GridStatusIOWorkUnit
                {
                    Dataset = _dataset,
                    StartUtc = GridStatusIOTime.MidnightUtc(delivery, zone),
                    EndUtc = GridStatusIOTime.MidnightUtc(delivery.AddDays(1), zone),
                    ReportDay = today,
                    IsHot = false,
                    EmptyFails = EmptyFailsIf(i == slots.Count - 1),
                    ResumeKey = $"{_dataset.Name};{label}",
                    Label = label
                });
            }
        }

        units.AddRange(CorrectionUnits(today));
        return units;
    }

    /// <summary>How many past delivery days keep a retry of their last day-ahead slot.</summary>
    internal const int DayAheadRetryDays = 7;

    // ------------------------------------------------------------- DailySnapshot

    private List<GridStatusIOWorkUnit> BuildSnapshot(DateTime centralNow)
    {
        // DateFrom/DateTo do not apply: a snapshot is "what the vendor says today".
        if (BeforeEarliestHour(centralNow)) return new();

        var today = centralNow.Date;
        var label = $"report={GridStatusIOTime.IsoDate(today)}";

        return new()
        {
            new GridStatusIOWorkUnit
            {
                Dataset = _dataset,
                StartUtc = GridStatusIOTime.CentralMidnightUtc(today.AddDays(_dataset.WindowStartDays)),
                EndUtc = GridStatusIOTime.CentralMidnightUtc(today.AddDays(_dataset.WindowEndDays)),
                ReportDay = today,
                // Stable per report day: read once a day, retried hourly until it succeeds.
                IsHot = false,
                EmptyFails = EmptyFailsIf(true),
                ResumeKey = $"{_dataset.Name};{label}",
                Label = label
            }
        };
    }
}
