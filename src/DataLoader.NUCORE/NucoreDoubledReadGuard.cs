using System.Globalization;
using System.Text;

namespace DataLoader.NUCORE;

/// <summary>
/// Refuses a replace-by-date write when too many of its rows are exact copies of another row.
///
/// <para>
/// ⚠ A <c>PositionSummary</c> read taken WHILE NuCore runs its Date-Roll can come back doubled.
/// Replacing the stored day with it would swap a good copy for one where every position counts
/// twice, and nothing downstream would notice. A normal day carries about 35 exact repeats in ~17,000
/// rows (0.2%), so the threshold (20% shipped) is two orders of magnitude above normal and a doubled
/// read (~50%) is far above it.
/// </para>
/// <para>
/// "Exact repeat" means every value of the row equals an earlier row's, compared as the TVP will
/// carry them. The share is <c>(rows - distinct rows) / rows</c>.
/// </para>
/// </summary>
internal sealed class NucoreDoubledReadGuard
{
    /// <summary>The endpoints the guard applies to. Merge endpoints do not need it: a doubled read
    /// repeats their keys and the reader's duplicate-key check already fails the unit.</summary>
    public static readonly IReadOnlyList<string> Endpoints = new[] { NucoreDescriptors.PositionSummary };

    public NucoreDoubledReadGuard(double maxRepeatPercent) => MaxRepeatPercent = maxRepeatPercent;

    public double MaxRepeatPercent { get; }

    /// <summary>A guard for <paramref name="endpoint"/>, or null when it does not apply or is switched off (≤ 0).</summary>
    public static NucoreDoubledReadGuard? For(NucoreEndpoint endpoint, double maxRepeatPercent) =>
        maxRepeatPercent > 0 &&
        endpoint.WriteMode == NucoreWriteMode.ReplaceByDate &&
        Endpoints.Contains(endpoint.Name, StringComparer.OrdinalIgnoreCase)
            ? new NucoreDoubledReadGuard(maxRepeatPercent)
            : null;

    /// <summary>Null when the rows may be written; otherwise the reason they may not.</summary>
    public string? Check(IReadOnlyList<NucoreRow> rows)
    {
        if (rows.Count == 0) return null;

        var distinct = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows) distinct.Add(Fingerprint(row));

        var repeats = rows.Count - distinct.Count;
        var percent = 100.0 * repeats / rows.Count;
        if (percent <= MaxRepeatPercent) return null;

        return string.Format(CultureInfo.InvariantCulture,
            "doubled read: {0:N0} of {1:N0} rows ({2:0.0}%) are exact repeats, above the {3:0.#}% limit " +
            "(DoubledReadMaxRepeatPercent). This is what a read taken during NuCore's Date-Roll looks like, so " +
            "nothing was written and the stored copy is kept; the next run reads it again.",
            repeats, rows.Count, percent, MaxRepeatPercent);
    }

    private static string Fingerprint(NucoreRow row)
    {
        var sb = new StringBuilder(row.Values.Length * 12);
        foreach (var value in row.Values)
        {
            sb.Append(value switch
            {
                DBNull => "␀",
                DateTime dt => dt.ToString("O", CultureInfo.InvariantCulture),
                DateTimeOffset dto => dto.ToString("O", CultureInfo.InvariantCulture),
                IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                _ => value.ToString()
            });
            sb.Append('\u001F');
        }
        return sb.ToString();
    }
}
