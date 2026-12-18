using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace DataLoader.Gaslytics;

/// <summary>
/// The two read-only <c>GroupBy=flowDate</c> probes pipeline-flows needs before it can build its
/// units (design §4.1). A <c>GroupBy</c> request answers <c>results: null</c> and
/// <c>aggResultValue: [{"flowDate": …}, …]</c>, distinct values only (API §2.2). It is not capped
/// at 1,000 (2,008 values were returned, API §6.6).
/// </summary>
internal sealed class GaslyticsProbe
{
    private readonly GaslyticsApiClient _api;
    private readonly ILogger _logger;

    public GaslyticsProbe(GaslyticsApiClient api, ILogger logger)
    {
        _api = api;
        _logger = logger;
    }

    /// <summary>
    /// VendorMin: the earliest Daily flow day the vendor still serves (its window rolls forward,
    /// API §3.9). Filtered to <c>flowDate &lt;= today−5y+60d</c> so the answer stays small. Null
    /// when nothing matches.
    /// </summary>
    public async Task<DateTime?> VendorMinAsync(DateTime today, CancellationToken ct)
    {
        var bound = VendorMinBound(today);
        var dates = await GroupByFlowDateAsync(VendorMinFilter(today), "VendorMin probe", ct).ConfigureAwait(false);

        // P2 for a probe: an answer beyond the filter's own bound means the filter was ignored (a
        // malformed filter answers 200 with everything, API §3.1). Building Fill/Audit units from it
        // would be guessing, so the probe fails loudly instead.
        if (dates.Count > 0 && dates[^1] > bound)
            throw new GaslyticsUnitException(
                $"{GaslyticsDescriptors.FlowsName} VendorMin probe: the answer holds {GaslyticsTime.Iso(dates[^1])}, " +
                $"beyond the filter's bound {GaslyticsTime.Iso(bound)}; the filter was not applied. Filter: " +
                VendorMinFilter(today));

        // The other half of the filter: if the vendor ignored only `dateFrequency = "Daily"`, the
        // 2007+ AGGREGATE dates come back, all under the upper bound, and VendorMin would become 2007
        // (a fill of ~6,000 days the vendor does not serve Daily). Daily history is a rolling 5-year
        // window (API §3.9), so a minimum much older than that is not a Daily day.
        var lower = VendorMinLowerBound(today);
        if (dates.Count > 0 && dates[0] < lower)
            throw new GaslyticsUnitException(
                $"{GaslyticsDescriptors.FlowsName} VendorMin probe: the earliest date {GaslyticsTime.Iso(dates[0])} is " +
                $"before {GaslyticsTime.Iso(lower)} (today − {VendorWindowYears}y − {VendorMinLowerMarginDays}d), older " +
                "than the vendor's rolling Daily window; the dateFrequency filter was not applied. Filter: " +
                VendorMinFilter(today));

        return dates.Count == 0 ? null : dates[0];
    }

    /// <summary>The vendor's Daily pipeline-flows history is a rolling window of this many years (API §3.9).</summary>
    internal const int VendorWindowYears = 5;

    /// <summary>
    /// Slack below <c>today − 5 years</c> before a VendorMin is rejected as not-Daily. A named constant,
    /// not a setting: it encodes a vendor fact, and widening it would readmit the 2007 aggregates.
    /// </summary>
    internal const int VendorMinLowerMarginDays = 30;

    internal static DateTime VendorMinBound(DateTime today) => today.Date.AddYears(-VendorWindowYears).AddDays(60);

    /// <summary>The earliest acceptable VendorMin: <c>today − 5y − 30d</c>.</summary>
    internal static DateTime VendorMinLowerBound(DateTime today) =>
        today.Date.AddYears(-VendorWindowYears).AddDays(-VendorMinLowerMarginDays);

    internal static string VendorMinFilter(DateTime today) =>
        $"dateFrequency = \"{GaslyticsDescriptors.Daily}\" AND flowDate <= \"{GaslyticsTime.Iso(VendorMinBound(today))}\"";

    /// <summary>
    /// Every period date that carries rows of aggregate <paramref name="frequency"/> (§4.1). Every date
    /// must fit the frequency's calendar (<see cref="CalendarViolation"/>), or the probe fails: dates
    /// that do not are either an ignored filter (every Daily day) or vendor drift, and units built from
    /// them would be wrong either way.
    /// </summary>
    public async Task<IReadOnlyList<DateTime>> DiscoverAggregatesAsync(string frequency, CancellationToken ct)
    {
        var dates = await GroupByFlowDateAsync(DiscoveryFilter(frequency), $"{frequency} aggregate discovery", ct)
            .ConfigureAwait(false);

        if (CalendarViolation(frequency, dates) is { } violation)
            throw new GaslyticsUnitException(
                $"{GaslyticsDescriptors.FlowsName} {frequency} aggregate discovery: {violation}. The filter was " +
                $"ignored or the vendor's dating changed; no {frequency} units are built from it. Filter: " +
                DiscoveryFilter(frequency));

        return dates;
    }

    internal static string DiscoveryFilter(string frequency) => $"dateFrequency = \"{frequency}\"";

    /// <summary>
    /// Null when every date fits <paramref name="frequency"/>'s period-start calendar (API §3.8): Weekly
    /// all on ONE weekday (Thursday today; the rule does not assume which), Monthly day 1, Seasonal
    /// 04-01 or 11-01, Annual 01-01. Otherwise the first offending date and why. An unknown frequency
    /// is not judged.
    /// </summary>
    internal static string? CalendarViolation(string frequency, IReadOnlyList<DateTime> dates)
    {
        if (dates.Count == 0) return null;

        foreach (var d in dates)
        {
            var bad = frequency switch
            {
                "Weekly" => d.DayOfWeek != dates[0].DayOfWeek
                    ? $"{GaslyticsTime.Iso(d)} is a {d.DayOfWeek} but {GaslyticsTime.Iso(dates[0])} is a {dates[0].DayOfWeek} (Weekly periods share one weekday)"
                    : null,
                "Monthly" => d.Day != 1 ? $"{GaslyticsTime.Iso(d)} is not the 1st of a month" : null,
                "Seasonal" => !((d.Month == 4 || d.Month == 11) && d.Day == 1) ? $"{GaslyticsTime.Iso(d)} is neither 04-01 nor 11-01" : null,
                "Annual" => !(d.Month == 1 && d.Day == 1) ? $"{GaslyticsTime.Iso(d)} is not 01-01" : null,
                _ => null
            };

            if (bad is not null) return bad;
        }

        return null;
    }

    private async Task<IReadOnlyList<DateTime>> GroupByFlowDateAsync(string filter, string what, CancellationToken ct)
    {
        var uri = _api.BuildUri(GaslyticsDescriptors.FlowsName, new[]
        {
            KeyValuePair.Create("filter", filter),
            KeyValuePair.Create("GroupBy", "flowDate")
        });

        var label = $"{GaslyticsDescriptors.FlowsName} {what}";
        using var document = await _api.GetJsonAsync(uri, label, ct).ConfigureAwait(false);
        var root = document.RootElement;

        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("aggResultValue", out var values) ||
            values.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null))
            throw new GaslyticsUnitException($"{label}: the response has no 'aggResultValue' array.");

        var dates = new List<DateTime>();
        if (values.ValueKind == JsonValueKind.Array)
            foreach (var item in values.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("flowDate", out var value) ||
                    GaslyticsApiClient.ParseDate(value) is not { } date)
                    throw new GaslyticsUnitException(
                        $"{label}: an aggResultValue entry is not {{\"flowDate\": \"yyyy-MM-ddT00:00:00\"}}.");
                dates.Add(date);
            }

        _logger.LogInformation("Gaslytics {What}: {Count} distinct flowDate value(s)", label, dates.Count);
        return dates.Distinct().OrderBy(d => d).ToList();
    }
}
