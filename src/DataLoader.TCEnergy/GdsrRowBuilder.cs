using System.Globalization;
using System.Text.Json;

namespace DataLoader.TCEnergy;

/// <summary>One <c>arm.GdsrValue_Type</c> row (8 columns, TVP order).</summary>
internal sealed record GdsrRow(
    DateTime GasDay,
    string Field,
    decimal? Volume,
    decimal? Prorated,
    decimal? Eight,
    decimal? VolumeDifference,
    decimal? ProratedDifference,
    decimal? EightDifference)
{
    /// <summary>The TVP row, in <c>sql/TCEnergy/002</c>'s column order.</summary>
    public object?[] ToTvpRow() =>
        new object?[] { GasDay, Field, Volume, Prorated, Eight, VolumeDifference, ProratedDifference, EightDifference };
}

/// <summary>One parsed GDSR day: the header (apply scope parameters) and its rows.</summary>
internal sealed class GdsrDayPayload
{
    public required DateTime GasDay { get; init; }

    /// <summary><c>asofDay</c> as a Central instant, truncated to the second (<c>DATETIMEOFFSET(0)</c>).</summary>
    public required DateTimeOffset AsOf { get; init; }

    /// <summary><c>asofDay</c> as published, microseconds included: the vendor's full-precision version token.</summary>
    public required string AsOfText { get; init; }

    public required DateTimeOffset ToleranceLastChanged { get; init; }
    public required string ToleranceLastChangedText { get; init; }

    public required IReadOnlyList<GdsrRow> Rows { get; init; }

    /// <summary>Vendor fields not in the catalog: stored, warned once per run, not mapped to Mako (§7.3).</summary>
    public required IReadOnlyList<string> UnknownFields { get; init; }

    /// <summary>Things worth a warning that do not fail the unit.</summary>
    public required IReadOnlyList<string> Warnings { get; init; }
}

/// <summary>
/// Parses one <c>gdsr?date=D</c> body into 24 rows plus any unknown fields (design §7.3, API §3.2).
/// Everything is validated BEFORE anything is staged; any contract breach throws
/// <see cref="TCEnergyFormatException"/> and the unit fails with nothing applied.
///
/// <list type="bullet">
///   <item><b>The clamp guard</b>: <c>data.gasDay</c> must be exactly <c>{D:yyyy-MM-dd} 08:00:00</c>. The
///     vendor answers an omitted date with the LATEST day and HTTP 200 (the AGSI trap).</item>
///   <item>Rows: the 23 <c>volume</c> keys plus the pseudo-field <c>linepackChange</c>
///     (<c>data.linepackChange</c> in the Volume column). The 8 keys absent from <c>eight</c>/<c>prorated</c>
///     are NULL, never 0 (L16-2). A known key missing anywhere it belongs fails the unit.</item>
///   <item>Numbers: JSON numbers only, parsed from their raw text as <c>decimal</c> and rounded half away
///     from zero to scale 6; an integer-digit overflow names the column.</item>
///   <item>Stamps: Alberta wall clock → instant by <see cref="AlbertaTime"/>'s fixed rule table, stored in
///     Central; the published texts ride along.</item>
/// </list>
/// </summary>
internal static class GdsrRowBuilder
{
    private static readonly string[] StampFormats = { "yyyy-MM-dd HH:mm:ss.FFFFFFF", "yyyy-MM-dd HH:mm:ss" };

    /// <summary>The exact <c>data.gasDay</c> a request for <paramref name="gasDay"/> must echo.</summary>
    public static string ExpectedGasDayText(DateTime gasDay) => $"{TCEnergyTime.Iso(gasDay)} 08:00:00";

    public static GdsrDayPayload Parse(ReadOnlyMemory<byte> body, DateTime gasDay)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(TCEnergyHttp.TrimBom(body));
        }
        catch (JsonException ex)
        {
            throw new TCEnergyFormatException($"the body is not valid JSON ({ex.Message})", ex);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new TCEnergyFormatException("the body is not a JSON object");

            var message = root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            if (!string.Equals(message, "Success", StringComparison.Ordinal))
                throw new TCEnergyFormatException($"message is '{TCEnergyHttp.Quote(message ?? "(missing)")}', not 'Success'");

            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                throw new TCEnergyFormatException("200 with no 'data' object (drift or truncation)");

            var warnings = new List<string>();

            // 1. The clamp guard (API §3.4): never trust a 200 for the day asked.
            var echoed = RequiredString(data, "gasDay", "data.gasDay");
            var expected = ExpectedGasDayText(gasDay);
            if (!string.Equals(echoed, expected, StringComparison.Ordinal))
                throw new TCEnergyFormatException(
                    $"SILENT CLAMP: asked for gas day {TCEnergyTime.Iso(gasDay)}, the vendor answered data.gasDay " +
                    $"'{TCEnergyHttp.Quote(echoed)}' (expected '{expected}'). Nothing is applied (design §4.1)");

            // 2. Header stamps (Alberta wall clock → Central instant, fixed rule table).
            var asOfText = RequiredString(data, "asofDay", "data.asofDay");
            var asOf = Stamp(asOfText, "data.asofDay", warnings);
            var tolText = RequiredString(data, "toleranceLastChanged", "data.toleranceLastChanged");
            var tol = Stamp(tolText, "data.toleranceLastChanged", warnings);

            var asOfLocalDate = ParseLocal(asOfText, "data.asofDay").Date;
            if (asOfLocalDate < gasDay.AddDays(1) || asOfLocalDate > gasDay.AddDays(3))
                warnings.Add($"asofDay {asOfText} is outside [D+1, D+3] for gas day {TCEnergyTime.Iso(gasDay)}");

            foreach (var property in data.EnumerateObject())
                if (!TCEnergyEndpoints.GdsrDataKeys.Contains(property.Name, StringComparer.Ordinal))
                    warnings.Add($"unknown key data.{property.Name} (ignored)");

            // 3. Blocks.
            var volume = RequiredObject(data, "volume", "data.volume");
            var eight = RequiredObject(data, "eight", "data.eight");
            var prorated = RequiredObject(data, "prorated", "data.prorated");
            var difference = RequiredObject(data, "difference", "data.difference");
            var dVolume = RequiredObject(difference, "volume", "data.difference.volume");
            var dEight = RequiredObject(difference, "eight", "data.difference.eight");
            var dProrated = RequiredObject(difference, "prorated", "data.difference.prorated");

            if (volume.TryGetProperty(TCEnergyEndpoints.LinepackChangeField, out _))
                throw new TCEnergyFormatException(
                    "data.volume now carries 'linepackChange', which collides with the pseudo-field read from " +
                    "data.linepackChange; the catalog needs a decision (design §7.3)");

            var rows = new List<GdsrRow>(TCEnergyEndpoints.GdsrFields.Count);
            var known = new HashSet<string>(StringComparer.Ordinal);

            foreach (var field in TCEnergyEndpoints.GdsrFields)
            {
                known.Add(field.Field);

                if (field.IsPseudo)
                {
                    rows.Add(new GdsrRow(gasDay, field.Field,
                        Number(data, field.Field, "data.linepackChange", required: true),
                        null, null, null, null, null));
                    continue;
                }

                var f = field.Field;
                var inBlocks = field.InEightProrated;

                var row = new GdsrRow(
                    gasDay, f,
                    Number(volume, f, $"data.volume.{f}", required: true),
                    Number(prorated, f, $"data.prorated.{f}", required: inBlocks),
                    Number(eight, f, $"data.eight.{f}", required: inBlocks),
                    Number(dVolume, f, $"data.difference.volume.{f}", required: true),
                    Number(dProrated, f, $"data.difference.prorated.{f}", required: inBlocks),
                    Number(dEight, f, $"data.difference.eight.{f}", required: inBlocks));

                if (!inBlocks && (row.Prorated is not null || row.Eight is not null))
                    warnings.Add($"'{f}' now appears in eight/prorated (it never did; stored as published, and it will reach Mako)");

                rows.Add(row);
            }

            // 4. Unknown fields: stored, warned, unmapped (a new vendor field needs no DDL: arm.GdsrValue is long).
            var unknown = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var block in new[] { volume, eight, prorated, dVolume, dEight, dProrated })
                foreach (var property in block.EnumerateObject())
                    if (!known.Contains(property.Name))
                        unknown.Add(property.Name);

            foreach (var f in unknown)
            {
                if (f.Length > TCEnergyEndpoints.GdsrFieldMaxLength)
                    throw new TCEnergyFormatException(
                        $"unknown field '{TCEnergyHttp.Quote(f)}' is longer than VARCHAR({TCEnergyEndpoints.GdsrFieldMaxLength}) (arm.GdsrValue.Field)");

                rows.Add(new GdsrRow(
                    gasDay, f,
                    Number(volume, f, $"data.volume.{f}", required: false),
                    Number(prorated, f, $"data.prorated.{f}", required: false),
                    Number(eight, f, $"data.eight.{f}", required: false),
                    Number(dVolume, f, $"data.difference.volume.{f}", required: false),
                    Number(dProrated, f, $"data.difference.prorated.{f}", required: false),
                    Number(dEight, f, $"data.difference.eight.{f}", required: false)));
            }

            return new GdsrDayPayload
            {
                GasDay = gasDay,
                AsOf = asOf,
                AsOfText = asOfText,
                ToleranceLastChanged = tol,
                ToleranceLastChangedText = tolText,
                Rows = rows,
                UnknownFields = unknown.ToArray(),
                Warnings = warnings
            };
        }
    }

    /// <summary>An Alberta local stamp → Central instant, truncated to the second; the text must fit VARCHAR(32).</summary>
    private static DateTimeOffset Stamp(string text, string path, List<string> warnings)
    {
        if (text.Length > TCEnergyEndpoints.GdsrStampTextMaxLength)
            throw new TCEnergyFormatException(
                $"{path} '{TCEnergyHttp.Quote(text)}' is longer than VARCHAR({TCEnergyEndpoints.GdsrStampTextMaxLength})");

        var local = ParseLocal(text, path);
        DateTimeOffset central;
        try
        {
            central = AlbertaTime.ToCentral(local, out var ambiguous);
            if (ambiguous)
                warnings.Add($"{path} {text} falls in a fall-back hour; read as the earlier (MDT) instant (design §3.1)");
        }
        catch (AlbertaTimeException ex)
        {
            throw new TCEnergyFormatException($"{path}: {ex.Message}", ex);
        }

        return TCEnergyTime.TruncateToSecond(central);
    }

    private static DateTime ParseLocal(string text, string path) =>
        DateTime.TryParseExact(text, StampFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)
            ? local
            : throw new TCEnergyFormatException($"{path} '{TCEnergyHttp.Quote(text)}' is not 'yyyy-MM-dd HH:mm:ss[.ffffff]'");

    private static string RequiredString(JsonElement parent, string name, string path) =>
        parent.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String
            ? e.GetString()!
            : throw new TCEnergyFormatException($"{path} is missing or not a string");

    private static JsonElement RequiredObject(JsonElement parent, string name, string path) =>
        parent.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Object
            ? e
            : throw new TCEnergyFormatException($"{path} is missing or not an object");

    /// <summary>A JSON number at <paramref name="name"/>, or null when absent and not required.</summary>
    private static decimal? Number(JsonElement parent, string name, string path, bool required)
    {
        if (!parent.TryGetProperty(name, out var e))
            return required ? throw new TCEnergyFormatException($"{path} is missing (a known field; drift or truncation)") : null;

        if (e.ValueKind != JsonValueKind.Number)
            throw new TCEnergyFormatException($"{path} is {e.ValueKind}, not a number");

        return TCEnergyNumbers.Parse(e.GetRawText(), TCEnergyEndpoints.GdsrPrecision, TCEnergyEndpoints.GdsrScale, path);
    }
}
