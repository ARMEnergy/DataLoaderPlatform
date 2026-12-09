using DataLoader.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace DataLoader.NUCORE;

/// <summary>
/// One unit of NUCORE work: either a business DATE, or a TRADE MONTH for the endpoint that
/// has no date parameter.
/// </summary>
internal sealed class NucoreWorkUnit : WorkUnit
{
    public required NucoreEndpoint Endpoint { get; init; }

    /// <summary>The business date, for a date-partitioned endpoint.</summary>
    public DateTime? Date { get; init; }

    /// <summary>The trade month as <c>yyyyMM</c>, for the trade-month-partitioned endpoint.</summary>
    public string? TradeMonth { get; init; }

    /// <summary>
    /// False once the unit is old enough to be considered final, which is what lets its
    /// resume key be stable and the unit be skipped forever after one success.
    /// </summary>
    public required bool IsHot { get; init; }

    /// <summary>
    /// The resume key. A SETTLED unit's key is stable, so the load log's "already done"
    /// check skips it at zero cost. A HOT unit's key carries a run-varying token, so it is
    /// re-read on every run (or every hour, depending on the strategy).
    /// </summary>
    /// <remarks>
    /// Held separately because <see cref="WorkUnit.Key"/> is an abstract get-only property
    /// and cannot be overridden by an <c>init</c> accessor.
    /// </remarks>
    public required string ResumeKey { get; init; }

    public override string Key => ResumeKey;

    public override string DisplayName =>
        Date is not null
            ? $"{Endpoint.Name} {Date:yyyy-MM-dd}"
            : $"{Endpoint.Name} tradeMonth={TradeMonth}";
}

/// <summary>
/// Produces the work units for one endpoint.
///
/// <para>
/// Nothing here calls the API. Dates are enumerated from configuration and trade months
/// from a fixed range, because every "is there data?" probe against this vendor costs a
/// real query - and an empty day or month answers HTTP 200 with zero rows anyway, which the
/// pipeline records as a legitimate empty read.
/// </para>
/// </summary>
internal sealed class NucoreWorkUnitProvider : IWorkUnitProvider<NucoreWorkUnit>
{
    private readonly NucoreEndpoint _endpoint;
    private readonly NucoreSettings _settings;
    private readonly ILogger _logger;

    public NucoreWorkUnitProvider(NucoreEndpoint endpoint, NucoreSettings settings, ILogger logger)
    {
        _endpoint = endpoint;
        _settings = settings;
        _logger = logger;
    }

    public Task<IReadOnlyList<NucoreWorkUnit>> GetWorkUnitsAsync(LoaderRunContext context) =>
        GetWorkUnitsAsync(context, vendorHorizon: null);

    /// <param name="vendorHorizon">
    /// For an endpoint with <see cref="NucoreEndpoint.ForwardHorizonFromVendor"/>: the latest
    /// date the vendor holds, from <see cref="NucoreSourceReader.ProbeLatestDateAsync"/>. The
    /// window then runs to it. Ignored when the run has an explicit window.
    /// </param>
    public Task<IReadOnlyList<NucoreWorkUnit>> GetWorkUnitsAsync(LoaderRunContext context, DateTime? vendorHorizon)
    {
        var units = _endpoint.Partition == NucorePartition.TradeMonth
            ? BuildTradeMonthUnits(context)
            : BuildDateUnits(context, vendorHorizon);

        _logger.LogInformation(
            "NUCORE {Endpoint}: {Total} work unit(s) - {Hot} hot, {Settled} settled",
            _endpoint.Name, units.Count, units.Count(u => u.IsHot), units.Count(u => !u.IsHot));

        return Task.FromResult<IReadOnlyList<NucoreWorkUnit>>(units);
    }

    private List<NucoreWorkUnit> BuildDateUnits(LoaderRunContext context, DateTime? vendorHorizon)
    {
        var today = NucoreTime.Today();
        var (from, to) = ResolveWindow(context, today);

        // RtHourlyPositions: run forward to the vendor's own latest flow date. Only ever
        // WIDENS the window, and never when the operator gave an explicit one.
        if (vendorHorizon is { } horizon && !HasExplicitWindow(context) && horizon.Date > to)
            to = horizon.Date;

        // ⚠ SkipWeekends is a platform-wide SETTING, but "there is no weekend data" is not a
        // platform-wide FACT. SettlementPublicationIndexPrices carries a full 1,823 rows on
        // Saturdays and Sundays alike, because power flows every day. Applying the global
        // skip to it would silently drop two days in every seven - and an unvisited day
        // raises no error, so nothing would ever surface it.
        var skipWeekends = _settings.SkipWeekends && !_endpoint.PublishesOnWeekends;

        // The operator's lever can WIDEN the hot window for every endpoint, but it may not
        // narrow one past the restatement horizon its vendor behaviour demands. See
        // NucoreEndpoint.MinSettledAfterDays.
        var settledAfterDays = Math.Max(
            Math.Max(0, _settings.SettledAfterDays), _endpoint.MinSettledAfterDays);

        var units = new List<NucoreWorkUnit>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            // Most of these endpoints publish on business days only: every weekend sampled
            // returned 200 with totalRecords 0. Skipping them removes ~29% of a
            // full-history backfill's units without losing a row. Holidays are NOT skipped -
            // they still come back as legitimate empty reads, because there is no calendar
            // to consult.
            if (skipWeekends &&
                day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                continue;

            // AlwaysHot: current-state data (TradeBlotterView) never settles - see
            // NucoreEndpoint.AlwaysHot.
            var isHot = _endpoint.AlwaysHot || day > today.AddDays(-settledAfterDays);

            units.Add(new NucoreWorkUnit
            {
                Endpoint = _endpoint,
                Date = day,
                IsHot = isHot,
                ResumeKey = BuildKey($"{_endpoint.Name};date={day:yyyy-MM-dd}", isHot, context)
            });
        }

        return units;
    }

    private List<NucoreWorkUnit> BuildTradeMonthUnits(LoaderRunContext context)
    {
        var today = NucoreTime.Today();

        if (!NucoreTime.TryParseTradeMonth(_settings.TradeMonthFrom, out var first))
        {
            _logger.LogWarning(
                "NUCORE {Endpoint}: TradeMonthFrom '{Value}' is not yyyyMM; falling back to {Fallback}",
                _endpoint.Name, _settings.TradeMonthFrom, "202501");
            first = new DateTime(2025, 1, 1);
        }

        var last = new DateTime(today.Year, today.Month, 1)
            .AddMonths(Math.Max(0, _settings.TradeMonthsAhead));

        // Everything from this month back is still live enough to re-check; everything
        // older has stopped accumulating system dates. Note that every FUTURE trade month
        // is necessarily inside the hot window, which is correct - those are the open
        // positions that gain a row every business day.
        var settledBefore = new DateTime(today.Year, today.Month, 1)
            .AddMonths(-Math.Max(0, _settings.SettledTradeMonthsBack));

        var units = new List<NucoreWorkUnit>();
        for (var month = first; month <= last; month = month.AddMonths(1))
        {
            var isHot = month >= settledBefore;
            var token = month.ToString("yyyyMM");

            units.Add(new NucoreWorkUnit
            {
                Endpoint = _endpoint,
                TradeMonth = token,
                IsHot = isHot,
                ResumeKey = BuildKey($"{_endpoint.Name};tradeMonth={token}", isHot, context)
            });
        }

        return units;
    }

    internal static bool HasExplicitWindow(LoaderRunContext context) =>
        context.DateFrom is not null && context.DateTo is not null;

    private (DateTime From, DateTime To) ResolveWindow(LoaderRunContext context, DateTime today)
    {
        // An explicit run window always wins - that is how a targeted backfill is driven.
        if (context.DateFrom is { } explicitFrom && context.DateTo is { } explicitTo)
            return (explicitFrom.Date, explicitTo.Date);

        // Most endpoints report on a closed business day and stop at today.
        // SettlementPublicationIndexPrices publishes DAY-AHEAD prices, so its window has to
        // run past today or tomorrow's rows are always picked up a day late.
        var to = today.AddDays(Math.Max(0, _endpoint.DaysAhead));

        if (ResolveStartDate() is { } configured)
            return (configured, to);

        // DaysBack stays anchored on TODAY rather than on the forward edge, so widening
        // DaysAhead cannot quietly shorten the history an endpoint reads.
        return (today.AddDays(-Math.Max(0, _settings.DaysBack)), to);
    }

    /// <summary>
    /// The configured first date for this endpoint: its own override if one is set,
    /// otherwise the loader-wide <see cref="NucoreSettings.StartDate"/>. Null means neither
    /// is set, so <see cref="NucoreSettings.DaysBack"/> decides instead.
    /// </summary>
    private DateTime? ResolveStartDate()
    {
        if (_settings.StartDateByEndpoint is not null &&
            _settings.StartDateByEndpoint.TryGetValue(_endpoint.Name, out var perEndpoint) &&
            !string.IsNullOrWhiteSpace(perEndpoint))
        {
            if (DateTime.TryParse(perEndpoint, out var parsed)) return parsed.Date;

            _logger.LogWarning(
                "NUCORE {Endpoint}: StartDateByEndpoint value '{Value}' is not a date; " +
                "falling back to the loader-wide StartDate",
                _endpoint.Name, perEndpoint);
        }

        if (!string.IsNullOrWhiteSpace(_settings.StartDate) &&
            DateTime.TryParse(_settings.StartDate, out var configured))
            return configured.Date;

        return null;
    }

    /// <summary>
    /// Appends the run-varying token to a hot unit's key. A settled unit's key is returned
    /// unchanged, which is what makes it skippable forever.
    /// </summary>
    private string BuildKey(string baseKey, bool isHot, LoaderRunContext context)
    {
        if (!isHot) return baseKey;

        // UTC in every case - see NucoreHotKeyStrategy. The clock is the scheduled slot (else the
        // start time), never the wall clock at enumeration; date windows stay as they were.
        var token = _settings.HotKeyStrategy switch
        {
            NucoreHotKeyStrategy.RunHour => context.ScheduleClockUtc.ToString("yyyyMMddHH", System.Globalization.CultureInfo.InvariantCulture),
            NucoreHotKeyStrategy.RunId   => context.RunId.ToString("N"),
            _                            => context.ScheduleClockUtc.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture)
        };

        return $"{baseKey};run={token}";
    }
}
