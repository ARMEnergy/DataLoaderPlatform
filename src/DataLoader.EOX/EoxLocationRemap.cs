namespace DataLoader.EOX;

/// <summary>
/// Location-code overrides applied to each parsed row BEFORE it reaches the merge,
/// so a row is written under its final primary key the first time.
///
/// <para>
/// <b>Why this exists.</b> EOX publishes <c>Financial_WTI 1st Line</c> under location
/// code <c>EP</c>, but every consumer has always seen it as <c>A1</c>: the incumbent
/// <c>dbo.CrudeOil</c> holds 188k <c>A1</c> rows and no <c>EP</c>. The rename used to be
/// a post-run step (<c>EOX.arm.wti_1st_line_code</c>, a copy of the legacy
/// <c>dbo.wti_1st_line_code</c>) that UPDATEd <c>LocationCode</c> after the load. That
/// cannot work with this loader. <c>LocationCode</c> is in the primary key, and the
/// loader re-reads 30 days every run. Each run therefore re-inserted <c>EP</c> rows
/// beside the renamed <c>A1</c> rows, and the rename then hit a PK violation. It
/// failed on every run from ~2026-10-01, and WTI 1st Line stopped reaching Mako as
/// <c>A1</c> after 2026-09-28. Renaming in the reader makes the key stable, so the
/// re-read updates the same row instead of shadowing it.
/// </para>
///
/// <para>
/// <b><c>Code</c> is rebuilt as <c>yyyyMMdd_A1_&lt;TimeKey&gt;</c></b>, i.e. the vendor's
/// own format with the code swapped. The legacy proc built it WITHOUT zero-padding
/// (<c>CONCAT(YEAR, MONTH, DAY)</c>), which is ambiguous: 2026-01-12 and 2026-11-02 both
/// give <c>2026112_A1_C01</c>. <c>code</c> is the primary key of
/// <c>Mako.vendor.eox_raw_oil</c>, so reproducing the legacy format would eventually
/// fail the Mako merge. A padded code cannot equal an unpadded one, because the
/// unpadded form is shorter whenever the two differ.
/// </para>
/// </summary>
public static class EoxLocationRemap
{
    /// <summary>One override: rows of <see cref="FeedId"/> whose <c>Location</c> equals <see cref="Location"/>.</summary>
    public sealed record Rule(string FeedId, string Location, string LocationCode);

    /// <summary>
    /// The overrides. Matching is on <c>Location</c>, case-insensitive, as the legacy proc's
    /// <c>=</c> under the database's CI collation did (cells are already trimmed by the CSV reader).
    /// </summary>
    public static readonly IReadOnlyList<Rule> Rules = new[]
    {
        new Rule("CrudeOil", "Financial_WTI 1st Line", "A1")
    };

    /// <summary>
    /// Rewrites <c>LocationCode</c> and <c>Code</c> in place when a rule matches.
    /// Returns <c>true</c> when the row was changed.
    /// </summary>
    public static bool Apply(EoxFeedDescriptor feed, object[] values)
    {
        Rule? rule = null;
        foreach (var candidate in Rules)
        {
            if (string.Equals(candidate.FeedId, feed.FeedId, StringComparison.OrdinalIgnoreCase))
            {
                rule = candidate;
                break;
            }
        }
        if (rule is null) return false;

        var location = Ordinal(feed, "Location");
        var locationCode = Ordinal(feed, "LocationCode");
        var code = Ordinal(feed, "Code");
        var curveDate = Ordinal(feed, "CurveDate");
        var timeKey = Ordinal(feed, "TimeKey");

        if (values[location] is not string loc || !string.Equals(loc, rule.Location, StringComparison.OrdinalIgnoreCase))
        {
            // Another location already published under the target code would share the
            // remapped row's key, and the merge's de-dup would keep one of them at random,
            // silently. Fail the file instead. Verified 2026-12-03: no such location exists.
            if (values[locationCode] is string other &&
                string.Equals(other, rule.LocationCode, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    $"EOX {feed.FeedId}: location '{values[location]}' is published under code " +
                    $"'{other}', which is the remap target for '{rule.Location}'. The two would " +
                    "collide on the primary key; see EoxLocationRemap.");
            return false;
        }

        // CurveDate and TimeKey are Required, so a row that got this far has both.
        var date = (DateTime)values[curveDate];
        var tk = (string)values[timeKey];

        values[locationCode] = rule.LocationCode;
        values[code] = $"{date:yyyyMMdd}_{rule.LocationCode}_{tk}";
        return true;
    }

    private static int Ordinal(EoxFeedDescriptor feed, string name)
    {
        for (var i = 0; i < feed.Columns.Count; i++)
            if (feed.Columns[i].Name == name) return i;

        throw new InvalidOperationException(
            $"EOX {feed.FeedId}: location remap needs column '{name}', which the descriptor does not have.");
    }
}
