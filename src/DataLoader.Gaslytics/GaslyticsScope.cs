using System.Data;
using DataLoader.Core.Sinks;

namespace DataLoader.Gaslytics;

/// <summary>
/// <b>One scope object per unit (pattern P2, design §0).</b> The same object produces the request
/// <c>filter</c>, the per-row scope assertion, the page-1 row ceiling and the apply procedure's
/// scope parameters, so the four cannot drift apart.
///
/// <para>It exists because a malformed filter answers HTTP 200 with the WHOLE dataset (API §3.1:
/// <c>flowDate == '…'</c> returned 203,766,724 rows). That 200 is caught twice: once by the
/// page-1 ceiling before any second request, and once per row by <see cref="Violation"/>.</para>
/// </summary>
internal sealed class GaslyticsScope
{
    private readonly int _flowDateIndex;
    private readonly int _frequencyIndex;
    private readonly int _locationTypeIndex;
    private readonly int _forecastDateIndex;

    private GaslyticsScope(
        GaslyticsEndpoint endpoint, DateTime? from, DateTime? to, string? frequency, string? locationTypeCode,
        int ceiling, bool emptySucceeds, bool shrinkExempt, string sort)
    {
        Endpoint = endpoint;
        From = from?.Date;
        To = to?.Date;
        DateFrequency = frequency;
        LocationTypeCode = locationTypeCode;
        Ceiling = ceiling;
        EmptySucceeds = emptySucceeds;
        ShrinkExempt = shrinkExempt;
        Sort = sort;

        _flowDateIndex = endpoint.IndexOf("FlowDate");
        _frequencyIndex = endpoint.TryIndexOf("DateFrequency");
        _locationTypeIndex = endpoint.TryIndexOf("LocationTypeCode");
        _forecastDateIndex = endpoint.TryIndexOf("ForecastDate");
        Filter = BuildFilter();
    }

    public GaslyticsEndpoint Endpoint { get; }

    /// <summary>First flow date in scope (inclusive); null only for the forecast vintage.</summary>
    public DateTime? From { get; }

    /// <summary>Last flow date in scope (inclusive); null = open-ended (or the forecast).</summary>
    public DateTime? To { get; }

    /// <summary>The one <c>dateFrequency</c> in scope; null only for the forecast.</summary>
    public string? DateFrequency { get; }

    /// <summary>The one <c>locationTypeCode</c> in scope; null = every location type.</summary>
    public string? LocationTypeCode { get; }

    /// <summary>Page-1 <c>metadata.count</c> above this means the filter was ignored (§3, §6.2).</summary>
    public int Ceiling { get; }

    /// <summary>Whether <c>count: 0</c> is a legitimate success (§4.6). Otherwise it fails, so it alerts and retries.</summary>
    public bool EmptySucceeds { get; }

    /// <summary>
    /// <c>count: 0</c> succeeds only if the STORED scope holds no live rows either: the empty read
    /// goes to the apply with the shrink guard ON, which changes nothing on an empty scope and refuses
    /// (51603, stage kept) on a non-empty one, so an empty read never tombstones data. Used for
    /// non-Daily market balances, whose weekly-refresh year (cut at today−400) can legitimately hold
    /// no Seasonal (04-01/11-01) or Weekly date for part of the year.
    /// </summary>
    public bool EmptySucceedsIfStoredEmpty =>
        Endpoint.Kind == GaslyticsEndpointKind.MarketBalances &&
        !string.Equals(DateFrequency, GaslyticsDescriptors.Daily, StringComparison.Ordinal) &&
        !ShrinkExempt;

    /// <summary>Passed to the apply as <c>@ShrinkExempt</c> (§4.6: flows D+2 and Far future only).</summary>
    public bool ShrinkExempt { get; }

    /// <summary>The <c>filter</c> query value; null for the unfiltered forecast (§4.3, on purpose).</summary>
    public string? Filter { get; }

    /// <summary>The <c>sort</c> query value: always sent, over the full key (the NUCORE lesson).</summary>
    public string Sort { get; }

    /// <summary>The forecast's scope is "one vintage, whichever the rows carry" (§4.3).</summary>
    public bool IsVintage => Endpoint.Kind == GaslyticsEndpointKind.DemandForecast;

    // ---- factories (the tiers of §4.1–§4.3) ----------------------------------------------------

    /// <summary>One Daily flow day: <c>flowDate = "D" AND dateFrequency = "Daily"</c>.</summary>
    public static GaslyticsScope FlowsDay(DateTime day, bool emptySucceeds, bool shrinkExempt) => new(
        GaslyticsDescriptors.PipelineFlows, day, day, GaslyticsDescriptors.Daily, null,
        GaslyticsDescriptors.CeilingFlowsDay, emptySucceeds, shrinkExempt, GaslyticsDescriptors.FlowsSingleDateSort);

    /// <summary>Far future: <c>flowDate &gt;= "from" AND dateFrequency = "Daily"</c>, open-ended, empty OK, shrink-exempt.</summary>
    public static GaslyticsScope FlowsFuture(DateTime from) => new(
        GaslyticsDescriptors.PipelineFlows, from, null, GaslyticsDescriptors.Daily, null,
        GaslyticsDescriptors.CeilingFlowsFuture, emptySucceeds: true, shrinkExempt: true,
        GaslyticsDescriptors.FlowsMultiDateSort);

    /// <summary>One aggregate period: <c>flowDate = "P" AND dateFrequency = "F"</c>.</summary>
    public static GaslyticsScope FlowsAggregate(DateTime period, string frequency) => new(
        GaslyticsDescriptors.PipelineFlows, period, period, frequency, null,
        GaslyticsDescriptors.CeilingFlowsAggregate, emptySucceeds: false, shrinkExempt: false,
        GaslyticsDescriptors.FlowsSingleDateSort);

    /// <summary>THR warm: a Daily range restricted to <c>locationTypeCode = "THR"</c>.</summary>
    public static GaslyticsScope FlowsThr(DateTime from, DateTime to) => new(
        GaslyticsDescriptors.PipelineFlows, from, to, GaslyticsDescriptors.Daily, "THR",
        checked(GaslyticsDescriptors.CeilingFlowsThrPerDay * Math.Max(1, (to.Date - from.Date).Days + 1)),
        emptySucceeds: false, shrinkExempt: false, GaslyticsDescriptors.FlowsMultiDateSort);

    /// <summary>
    /// Market balances for one frequency over <c>[from, to]</c> (<paramref name="to"/> null = open,
    /// the Recent tier). <paramref name="ceilingDays"/> sizes the ceiling for an open range.
    /// </summary>
    public static GaslyticsScope Balances(DateTime from, DateTime? to, string frequency, int ceilingDays) => new(
        GaslyticsDescriptors.MarketBalances, from, to, frequency, null,
        checked(GaslyticsDescriptors.CeilingBalancesPerDay * Math.Max(1, ceilingDays)),
        emptySucceeds: false, shrinkExempt: false, GaslyticsDescriptors.BalancesSort);

    /// <summary>The forecast's current vintage: unfiltered on purpose (§4.3).</summary>
    public static GaslyticsScope Forecast() => new(
        GaslyticsDescriptors.DemandForecast, null, null, null, null,
        GaslyticsDescriptors.CeilingForecast, emptySucceeds: false, shrinkExempt: false,
        GaslyticsDescriptors.ForecastSort);

    // ---- the filter (API §2.3 operators only, double-quoted literals) ---------------------------

    private string? BuildFilter()
    {
        if (IsVintage) return null;

        var parts = new List<string>(4);
        if (From is { } from && To is { } to && from == to)
            parts.Add($"flowDate = {Literal(from)}");
        else
        {
            if (From is { } f) parts.Add($"flowDate >= {Literal(f)}");
            if (To is { } t) parts.Add($"flowDate <= {Literal(t)}");
        }

        parts.Add($"dateFrequency = \"{DateFrequency}\"");
        if (LocationTypeCode is not null) parts.Add($"locationTypeCode = \"{LocationTypeCode}\"");
        return string.Join(" AND ", parts);
    }

    private static string Literal(DateTime date) => $"\"{GaslyticsTime.Iso(date)}\"";

    // ---- the per-row assertion -----------------------------------------------------------------

    /// <summary>
    /// Null when <paramref name="row"/> lies inside this scope; otherwise why it does not. For the
    /// forecast, the first row fixes <paramref name="vintage"/> and every later row must match it.
    /// </summary>
    public string? Violation(object?[] row, ref DateTime? vintage)
    {
        if (IsVintage)
        {
            if (row[_forecastDateIndex] is not DateTime forecastDate)
                return "forecastDate is missing";
            if (vintage is null) { vintage = forecastDate; return null; }
            return forecastDate == vintage.Value
                ? null
                : $"forecastDate {GaslyticsTime.Iso(forecastDate)} differs from the vintage {GaslyticsTime.Iso(vintage.Value)} " +
                  "on an earlier row (two vintages in one read)";
        }

        if (row[_flowDateIndex] is not DateTime flowDate)
            return "flowDate is missing";
        if (From is { } from && flowDate < from)
            return $"flowDate {GaslyticsTime.Iso(flowDate)} is before the scope's {GaslyticsTime.Iso(from)}";
        if (To is { } to && flowDate > to)
            return $"flowDate {GaslyticsTime.Iso(flowDate)} is after the scope's {GaslyticsTime.Iso(to)}";

        if (!string.Equals(row[_frequencyIndex] as string, DateFrequency, StringComparison.Ordinal))
            return $"dateFrequency '{row[_frequencyIndex]}' is not the scope's '{DateFrequency}'";

        if (LocationTypeCode is not null &&
            !string.Equals(row[_locationTypeIndex] as string, LocationTypeCode, StringComparison.Ordinal))
            return $"locationTypeCode '{row[_locationTypeIndex]}' is not the scope's '{LocationTypeCode}'";

        return null;
    }

    // ---- the apply parameters ------------------------------------------------------------------

    /// <summary>
    /// The apply request for this scope. <paramref name="vintage"/> is the forecast's vintage (the
    /// <c>forecastDate</c> the rows carried); ignored otherwise.
    /// </summary>
    public StagedScopeApplyRequest ApplyRequest(decimal maxDeleteFraction, DateTime? vintage)
    {
        var parameters = new List<StagedScopeParameter>(4);

        switch (Endpoint.Kind)
        {
            case GaslyticsEndpointKind.DemandForecast:
                if (vintage is null)
                    throw new InvalidOperationException("Gaslytics forecast: no vintage to apply.");
                parameters.Add(new StagedScopeParameter("@ForecastDate", SqlDbType.Date, vintage.Value.Date));
                break;

            case GaslyticsEndpointKind.PipelineFlows:
                parameters.Add(new StagedScopeParameter("@FlowDateFrom", SqlDbType.Date, From!.Value));
                parameters.Add(new StagedScopeParameter("@FlowDateTo", SqlDbType.Date, To));
                parameters.Add(new StagedScopeParameter("@DateFrequency", SqlDbType.NVarChar, DateFrequency, Size: 16));
                parameters.Add(new StagedScopeParameter("@LocationTypeCode", SqlDbType.NVarChar, LocationTypeCode, Size: 8));
                break;

            case GaslyticsEndpointKind.MarketBalances:
                parameters.Add(new StagedScopeParameter("@FlowDateFrom", SqlDbType.Date, From!.Value));
                parameters.Add(new StagedScopeParameter("@FlowDateTo", SqlDbType.Date, To));
                parameters.Add(new StagedScopeParameter("@DateFrequency", SqlDbType.NVarChar, DateFrequency, Size: 16));
                break;

            default:
                throw new InvalidOperationException($"Unknown endpoint kind {Endpoint.Kind}.");
        }

        return new StagedScopeApplyRequest(parameters, maxDeleteFraction, ShrinkExempt, Describe(vintage));
    }

    /// <summary>True when two scopes of one run could touch the same live row (§4.1: they must not).</summary>
    public bool Overlaps(GaslyticsScope other)
    {
        if (!ReferenceEquals(Endpoint, other.Endpoint)) return false;
        if (IsVintage) return true;
        if (!string.Equals(DateFrequency, other.DateFrequency, StringComparison.Ordinal)) return false;
        if (LocationTypeCode is not null && other.LocationTypeCode is not null &&
            !string.Equals(LocationTypeCode, other.LocationTypeCode, StringComparison.Ordinal)) return false;

        var thisTo = To ?? DateTime.MaxValue.Date;
        var otherTo = other.To ?? DateTime.MaxValue.Date;
        return From!.Value <= otherTo && other.From!.Value <= thisTo;
    }

    /// <summary>Human text for logs and messages.</summary>
    public string Describe(DateTime? vintage = null)
    {
        if (IsVintage)
            return vintage is null ? "current vintage" : $"vintage {GaslyticsTime.Iso(vintage.Value)}";

        var range = From == To
            ? GaslyticsTime.Iso(From!.Value)
            : $"{GaslyticsTime.Iso(From!.Value)}..{(To is { } t ? GaslyticsTime.Iso(t) : "open")}";
        return LocationTypeCode is null
            ? $"flowDate {range} {DateFrequency}"
            : $"flowDate {range} {DateFrequency} {LocationTypeCode}";
    }
}
