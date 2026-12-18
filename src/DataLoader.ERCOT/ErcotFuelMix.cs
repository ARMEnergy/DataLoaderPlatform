using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DataLoader.ERCOT;

/// <summary>One parsed dashboard read (§5.7).</summary>
internal sealed class FuelMixRead
{
    public required DateTimeOffset LastUpdated { get; init; }

    /// <summary>The body's <c>monthlyCapacity</c> object VERBATIM (raw JSON), passed as <c>@MonthlyCapacityJson</c>.</summary>
    public required string MonthlyCapacityJson { get; init; }

    /// <summary>TVP rows of <c>arm.FuelMix_Type</c>: GenDateTime (verbatim, with its offset), Fuel, Gen.</summary>
    public required List<object?[]> Rows { get; init; }

    public int Intervals { get; init; }
    public int MissingKnownFuels { get; init; }
    public int RoundedValues { get; init; }
    public IReadOnlyList<string> UnknownFuels { get; init; } = Array.Empty<string>();
}

/// <summary>
/// The fuel-mix dashboard (design §4.5, §5.7, E4): anonymous JSON, yesterday and today only. A dashboard,
/// not a contract, so every shape change arrives as HTTP 200 and is refused here: a timestamp key without
/// an offset, a non-numeric <c>gen</c>, no <c>data</c>. <c>GenDateTime</c> is the timestamp key STORED
/// VERBATIM with its offset (it is not called a start or an end; §5.7). All ten fuels are kept; a known
/// fuel missing from an interval is no row (never 0, decision C); an unknown fuel is stored and warned.
/// </summary>
internal static class ErcotFuelMix
{
    public static readonly IReadOnlyList<string> KnownFuels = new[]
    {
        "Coal and Lignite", "Hydro", "Nuclear", "Other", "Power Storage", "Solar", "Wind", "Natural Gas",
        "Power Storage Charging", "Power Storage Discharging"
    };

    private static readonly Regex Stamp = new(@"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})([+-])(\d{2}):?(\d{2})$", RegexOptions.Compiled);

    public static async Task<byte[]> FetchAsync(HttpClient http, ErcotSettings settings, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await http.GetAsync(settings.DashboardUrl, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new ErcotUnitException($"fuel-mix dashboard unreachable ({ex.GetType().Name}); retried next run.");
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (response.StatusCode == HttpStatusCode.OK)
                return await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (status is 403 or 429)
                throw new ErcotReportStopException($"fuel-mix dashboard answered HTTP {status}; the fuel-mix pipeline stops for this run.");
            throw new ErcotUnitException($"fuel-mix dashboard answered HTTP {status}{(status >= 500 ? " after retries; retried next run" : string.Empty)}.");
        }
    }

    /// <summary>Parses <c>yyyy-MM-dd HH:mm:ss±hhmm</c> (an offset is REQUIRED).</summary>
    public static DateTimeOffset ParseStamp(string? text, string what)
    {
        var m = Stamp.Match(text ?? string.Empty);
        if (!m.Success)
            throw new ErcotUnitException($"{what}: '{ErcotValues.Clip(text)}' is not 'yyyy-MM-dd HH:mm:ss±hhmm' (an offset is required; the dashboard changed).");
        var wall = DateTime.ParseExact(m.Groups[1].Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var offset = new TimeSpan(int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture), 0);
        if (m.Groups[2].Value == "-") offset = -offset;
        return new DateTimeOffset(wall, offset);
    }

    /// <summary>
    /// The offset must be the Central offset its wall-clock carries (either one inside the fall-back
    /// repeated hour, where the offset IS the discriminator); a spring-gap wall-clock is refused. Mirrors
    /// <c>arm.usp_Apply_FuelMix</c>'s check.
    /// </summary>
    public static void CheckCentralOffset(DateTimeOffset stamp, string what)
    {
        var wall = stamp.DateTime;
        if (ErcotTime.IsGap(wall))
            throw new ErcotUnitException($"{what}: {stamp:yyyy-MM-dd HH:mm:sszzz} lies in the spring-forward gap.");
        if (ErcotTime.IsRepeatHour(wall))
        {
            if (stamp.Offset != ErcotTime.Cdt && stamp.Offset != ErcotTime.Cst)
                throw new ErcotUnitException($"{what}: {stamp:yyyy-MM-dd HH:mm:sszzz} carries a non-Central offset.");
            return;
        }

        if (stamp.Offset != ErcotTime.Instant(wall, false).Offset)
            throw new ErcotUnitException($"{what}: {stamp:yyyy-MM-dd HH:mm:sszzz} carries the wrong Central offset for its wall-clock.");
    }

    public static FuelMixRead Parse(byte[] body, DateTime startedAtUtc, List<string> warnings)
    {
        const string what = "fuel-mix dashboard";
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new ErcotUnitException($"{what}: the body is not JSON (the dashboard changed or is down).");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new ErcotUnitException($"{what}: the body is not a JSON object.");
            if (!root.TryGetProperty("lastUpdated", out var lu) || lu.ValueKind != JsonValueKind.String)
                throw new ErcotUnitException($"{what}: no lastUpdated.");
            var lastUpdated = ParseStamp(lu.GetString(), $"{what} lastUpdated");
            CheckCentralOffset(lastUpdated, $"{what} lastUpdated");

            if (!root.TryGetProperty("monthlyCapacity", out var cap) || cap.ValueKind != JsonValueKind.Object)
                throw new ErcotUnitException($"{what}: no monthlyCapacity object.");
            foreach (var p in cap.EnumerateObject())
                if (p.Value.ValueKind != JsonValueKind.Number)
                    throw new ErcotUnitException($"{what}: monthlyCapacity '{ErcotValues.Clip(p.Name)}' is not a number.");

            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                throw new ErcotUnitException($"{what}: no data object.");

            var age = DateTime.SpecifyKind(startedAtUtc, DateTimeKind.Utc) - lastUpdated.UtcDateTime;
            if (age > TimeSpan.FromHours(24))
                throw new ErcotUnitException($"{what}: lastUpdated {lu.GetString()} is {age.TotalHours:N1} h old (more than 24 h): the dashboard is stale.");
            if (age > TimeSpan.FromHours(2))
                warnings.Add($"lastUpdated {lu.GetString()} is {age.TotalHours:N1} h old (more than 2 h)");

            var rows = new List<object?[]>();
            var seen = new HashSet<(DateTimeOffset, string)>();
            var unknown = new SortedSet<string>(StringComparer.Ordinal);
            int intervals = 0, missing = 0, rounded = 0, dates = 0;
            foreach (var day in data.EnumerateObject())
            {
                if (day.Value.ValueKind != JsonValueKind.Object)
                    throw new ErcotUnitException($"{what}: data.{ErcotValues.Clip(day.Name)} is not an object.");
                dates++;
                foreach (var ts in day.Value.EnumerateObject())
                {
                    var stamp = ParseStamp(ts.Name, $"{what} interval key");
                    CheckCentralOffset(stamp, $"{what} interval key");
                    if (stamp < lastUpdated.AddHours(-96) || stamp > lastUpdated.AddHours(26))
                        throw new ErcotUnitException($"{what}: interval {ts.Name} is far from lastUpdated {lu.GetString()} (a mis-parse?).");
                    if (ts.Value.ValueKind != JsonValueKind.Object)
                        throw new ErcotUnitException($"{what}: interval {ts.Name} is not an object of fuels.");

                    intervals++;
                    var fuels = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var fuel in ts.Value.EnumerateObject())
                    {
                        if (fuel.Value.ValueKind != JsonValueKind.Object || !fuel.Value.TryGetProperty("gen", out var gen) ||
                            gen.ValueKind != JsonValueKind.Number)
                            throw new ErcotUnitException($"{what}: {ts.Name} '{ErcotValues.Clip(fuel.Name)}' has no numeric gen (the dashboard changed).");
                        var name = ErcotValues.Text(fuel.Name, 40, "Fuel", what);
                        var value = ErcotValues.ParseMw(gen.GetRawText(), $"{what} {ts.Name} {name}", out var r);
                        if (r) rounded++;
                        if (!seen.Add((stamp, name)))
                            throw new ErcotUnitException($"{what}: {ts.Name} {name} appears twice.");
                        fuels.Add(name);
                        if (!KnownFuels.Contains(name, StringComparer.Ordinal)) unknown.Add(name);
                        rows.Add(new object?[] { stamp, name, value });
                    }

                    missing += KnownFuels.Count(f => !fuels.Contains(f));
                }
            }

            if (dates == 0 || intervals == 0)
                throw new ErcotUnitException($"{what}: data holds no date with intervals.");
            if (missing > 0)
                warnings.Add($"{missing} known fuel value(s) missing across {intervals} interval(s): stored as no row, never 0");
            if (rounded > 0)
                warnings.Add($"{rounded} gen value(s) carried more than 6 decimals (float noise) and were rounded");

            return new FuelMixRead
            {
                LastUpdated = lastUpdated, MonthlyCapacityJson = cap.GetRawText(), Rows = rows, Intervals = intervals,
                MissingKnownFuels = missing, RoundedValues = rounded, UnknownFuels = unknown.ToList()
            };
        }
    }
}
