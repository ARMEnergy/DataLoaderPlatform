using Xunit;

namespace DataLoader.EOX.Tests;

/// <summary>
/// <see cref="EoxLocationRemap"/>: <c>Financial_WTI 1st Line</c> is published as
/// <c>EP</c> and must be written as <c>A1</c>, with a zero-padded <c>Code</c>.
/// The rename has to happen in the reader. As a post-load UPDATE it hit a PK
/// violation on every run, because the 30-day re-read kept re-inserting the
/// <c>EP</c> key next to the renamed <c>A1</c> one.
/// </summary>
public sealed class LocationRemapTests
{
    private const string Header =
        "Line,Code,Curve_Date,Locat._Code,Contract_Term,Contract_Name,Contract_Begin,Contract_End,Time_Key,Location,Mid,Bid,Ask";

    // Shape copied from EOX.arm.CrudeOil row (2026-08-31, EP, C01): Line 10088, Calendar_2026.
    private static string Csv(params string[] rows) =>
        string.Join("\r\n", new[] { Header }.Concat(rows)) + "\r\n";

    private static IReadOnlyList<EoxRow> Parse(EoxFeedDescriptor feed, string csv, DateOnly curveDate) =>
        TestHelpers.Reader().Parse(csv, TestHelpers.Unit(feed, curveDate));

    [Fact]
    public void WTI_1st_Line_is_written_as_A1_with_a_zero_padded_code()
    {
        var feed = EoxDescriptors.CrudeOil;
        // A single-digit month AND day: the unpadded legacy format would give "202615_A1_C01".
        var csv = Csv("10088,20260105_EP_C01,2026-01-05,EP,Calendar,Calendar_2026,2026-01-01,2026-12-31,C01,Financial_WTI 1st Line,60.1,60.0,60.2");

        var row = Parse(feed, csv, new DateOnly(2026, 1, 5)).Single().Values;

        Assert.Equal("A1", row[feed.Ordinal("LocationCode")]);
        Assert.Equal("20260105_A1_C01", row[feed.Ordinal("Code")]);
        // Nothing else moves.
        Assert.Equal("Financial_WTI 1st Line", row[feed.Ordinal("Location")]);
        Assert.Equal("C01", row[feed.Ordinal("TimeKey")]);
        Assert.Equal("10088", row[feed.Ordinal("Line")]);
        Assert.Equal(60.1, (double)row[feed.Ordinal("Mid")], 6);
    }

    /// <summary>
    /// The regression: two reads of the same file must produce the same key. A
    /// post-load rename gave the first read <c>A1</c> and the re-read <c>EP</c>.
    /// </summary>
    [Fact]
    public void A_re_read_produces_the_same_primary_key()
    {
        var feed = EoxDescriptors.CrudeOil;
        var csv = Csv("10088,20260831_EP_C01,2026-08-31,EP,Calendar,Calendar_2026,2026-08-01,2026-12-31,C01,Financial_WTI 1st Line,65.0,64.9,65.1");

        object[] Key(EoxRow r) => feed.KeyColumns.Select(k => r.Values[feed.Ordinal(k)]).ToArray();

        var first = Key(Parse(feed, csv, new DateOnly(2026, 8, 31)).Single());
        var second = Key(Parse(feed, csv, new DateOnly(2026, 8, 31)).Single());

        Assert.Equal(new object[] { new DateTime(2026, 8, 31), "A1", "C01" }, first);
        Assert.Equal(first, second);
    }

    [Fact]
    public void Other_locations_are_untouched()
    {
        var feed = EoxDescriptors.CrudeOil;
        var rows = Parse(feed, Samples.CrudeOil2026, new DateOnly(2026, 9, 4));

        Assert.Equal(new[] { "A", "A", "S", "EX" }, rows.Select(r => (string)r.Values[feed.Ordinal("LocationCode")]));
        Assert.Equal("20260904_A_MB01", rows[0].Values[feed.Ordinal("Code")]);
    }

    /// <summary>A near-miss name (plain <c>Financial_WTI</c>, another curve) is not renamed.</summary>
    [Fact]
    public void A_different_location_is_not_renamed()
    {
        var feed = EoxDescriptors.CrudeOil;
        var csv = Csv("1,20260831_EP_C01,2026-08-31,EP,Calendar,Calendar_2026,2026-08-01,2026-12-31,C01,Financial_WTI,65.0,64.9,65.1");

        var row = Parse(feed, csv, new DateOnly(2026, 8, 31)).Single().Values;

        Assert.Equal("EP", row[feed.Ordinal("LocationCode")]);
        Assert.Equal("20260831_EP_C01", row[feed.Ordinal("Code")]);
    }

    /// <summary>Case-insensitive, like the legacy proc's <c>=</c> under a CI collation.</summary>
    [Fact]
    public void The_location_match_ignores_case()
    {
        var feed = EoxDescriptors.CrudeOil;
        var csv = Csv("1,20260831_EP_C01,2026-08-31,EP,Calendar,Calendar_2026,2026-08-01,2026-12-31,C01,financial_wti 1st line,65.0,64.9,65.1");

        var row = Parse(feed, csv, new DateOnly(2026, 8, 31)).Single().Values;

        Assert.Equal("A1", row[feed.Ordinal("LocationCode")]);
    }

    /// <summary>
    /// Another location already coded A1 would share the remapped key and be de-duplicated
    /// away at random by the merge. The file must fail instead.
    /// </summary>
    [Fact]
    public void Another_location_already_under_the_target_code_fails_the_file()
    {
        var feed = EoxDescriptors.CrudeOil;
        var csv = Csv(
            "1,20260831_EP_C01,2026-08-31,EP,Calendar,Calendar_2026,2026-08-01,2026-12-31,C01,Financial_WTI 1st Line,65.0,64.9,65.1",
            "2,20260831_A1_C01,2026-08-31,A1,Calendar,Calendar_2026,2026-08-01,2026-12-31,C01,Some_Other Curve,1.0,0.9,1.1");

        var ex = Assert.Throws<InvalidDataException>(() => Parse(feed, csv, new DateOnly(2026, 8, 31)));
        Assert.Contains("Some_Other Curve", ex.Message);
    }

    /// <summary>The rule is scoped to CrudeOil; NGL shares the column shape but not the rename.</summary>
    [Fact]
    public void The_rule_does_not_leak_into_other_feeds()
    {
        var feed = EoxDescriptors.Ngl;
        var csv =
            "Line,Data_Code,Curve_Date,Locat._Code,Contract_Term,Contract_Name,Contract_Begin,Contract_End,Time_Key,Location,Mid,Bid,Ask\r\n" +
            "1,20260831_EP_C01,2026-08-31,EP,Calendar,Calendar_2026,2026-08-01,2026-12-31,C01,Financial_WTI 1st Line,65.0,64.9,65.1\r\n";

        var row = Parse(feed, csv, new DateOnly(2026, 8, 31)).Single().Values;

        Assert.Equal("EP", row[feed.Ordinal("LocationCode")]);
    }

    /// <summary>Every rule must name a real feed, or it silently does nothing.</summary>
    [Fact]
    public void Every_rule_names_a_known_feed()
    {
        foreach (var rule in EoxLocationRemap.Rules)
            Assert.NotNull(EoxDescriptors.Find(rule.FeedId));
    }
}
