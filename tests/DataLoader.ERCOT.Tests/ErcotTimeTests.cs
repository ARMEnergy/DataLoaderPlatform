using Xunit;

namespace DataLoader.ERCOT.Tests;

/// <summary>§3.2: the fixed Central rule, its SQL twins, and the per-product spring labels.</summary>
public class ErcotTimeTests
{
    private static TimeZoneInfo Central()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Central Standard Time"); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.FindSystemTimeZoneById("America/Chicago"); }
    }

    [Fact]
    public void ToCentralWall_EqualsWindowsCentral_ForEveryHour2010To2040()
    {
        var tz = Central();
        for (var utc = new DateTime(2010, 1, 1, 0, 0, 0, DateTimeKind.Utc); utc < new DateTime(2041, 1, 1, 0, 0, 0, DateTimeKind.Utc); utc = utc.AddHours(1))
            Assert.Equal(TimeZoneInfo.ConvertTimeFromUtc(utc, tz), ErcotTime.ToCentralWall(utc));
    }

    [Fact]
    public void Instant_EqualsWindowsCentral_ForEveryUnambiguousWallHour2010To2040()
    {
        var tz = Central();
        var checkedHours = 0;
        for (var wall = new DateTime(2010, 1, 1); wall < new DateTime(2041, 1, 1); wall = wall.AddHours(1))
        {
            if (tz.IsInvalidTime(wall) || tz.IsAmbiguousTime(wall)) continue;
            Assert.Equal(tz.GetUtcOffset(wall), ErcotTime.Instant(wall, false).Offset);
            checkedHours++;
        }

        Assert.True(checkedHours > 271_000);
    }

    [Fact]
    public void TransitionDatesFollowThe2007Rule()
    {
        Assert.Equal(new DateTime(2026, 3, 8), ErcotTime.SpringForward(2026));
        Assert.Equal(new DateTime(2026, 11, 1), ErcotTime.FallBack(2026));
        Assert.Equal(new DateTime(2025, 11, 2), ErcotTime.FallBack(2025));
        Assert.Equal(new DateTime(2024, 11, 3), ErcotTime.FallBack(2024));
        Assert.Equal(23, ErcotTime.Slots(new DateTime(2026, 3, 8)));
        Assert.Equal(25, ErcotTime.Slots(new DateTime(2026, 11, 1)));
        Assert.Equal(24, ErcotTime.Slots(new DateTime(2026, 12, 17)));
    }

    [Fact]
    public void LabelEnd_He24IsNextDayMidnight()
    {
        var end = ErcotTime.LabelEnd(new DateTime(2026, 12, 31), 24, false);
        Assert.Equal(new DateTime(2027, 1, 1), end.DateTime);
        Assert.Equal(TimeSpan.FromHours(-6), end.Offset);
    }

    [Fact]
    public void LabelEnd_FallBackHe02_NIs0700Z_YIs0800Z()
    {
        var f = new DateTime(2025, 11, 2);
        var n = ErcotTime.LabelEnd(f, 2, false);
        var y = ErcotTime.LabelEnd(f, 2, true);
        Assert.Equal(new DateTime(2025, 11, 2, 7, 0, 0), n.UtcDateTime);
        Assert.Equal(TimeSpan.FromHours(-5), n.Offset);
        Assert.Equal(new DateTime(2025, 11, 2, 8, 0, 0), y.UtcDateTime);
        Assert.Equal(TimeSpan.FromHours(-6), y.Offset);
    }

    [Fact]
    public void LabelEnd_SpringForwardHe02AndHe03AreBoth0800Z()
    {
        var sf = new DateTime(2026, 3, 8);
        var he2 = ErcotTime.LabelEnd(sf, 2, false);
        var he3 = ErcotTime.LabelEnd(sf, 3, false);
        Assert.Equal(TimeSpan.FromHours(-6), he2.Offset);
        Assert.Equal(TimeSpan.FromHours(-5), he3.Offset);
        Assert.Equal(new DateTime(2026, 3, 8, 8, 0, 0), he2.UtcDateTime);
        Assert.Equal(he2.UtcDateTime, he3.UtcDateTime);
    }

    [Theory]
    [InlineData("asl", 2, 3)]
    [InlineData("lf-weather-zone", 2, 3)]
    [InlineData("lf-study-area", 2, 3)]
    [InlineData("wpp", 2, 3)]
    [InlineData("dam-spp", 2, 3)]
    [InlineData("solar", 3, 2)]
    public void SpringLabels_PerProduct_OneAcceptedTheOtherRefused(string report, int published, int absent)
    {
        var r = ErcotReports.Find(report)!;
        var sf = new DateTime(2026, 3, 8);
        ErcotTime.ValidateLabel(sf, published, false, r.SpringAbsentHour, "t");
        Assert.Throws<ErcotTimeException>(() => ErcotTime.ValidateLabel(sf, absent, false, r.SpringAbsentHour, "t"));
        Assert.Equal(absent, r.SpringAbsentHour);

        var labels = ErcotTime.DayLabels(sf, r.SpringAbsentHour, true).Select(l => l.HourEnding).ToList();
        Assert.Equal(23, labels.Count);
        Assert.Contains(published, labels);
        Assert.DoesNotContain(absent, labels);
    }

    [Fact]
    public void SpringDay_WppLabels1_2_4To24_SolarLabels1_3To24()
    {
        var sf = new DateTime(2026, 3, 8);
        Assert.Equal(new[] { 1, 2 }.Concat(Enumerable.Range(4, 21)), ErcotTime.DayLabels(sf, ErcotReports.Wpp.SpringAbsentHour, true).Select(l => l.HourEnding));
        Assert.Equal(new[] { 1 }.Concat(Enumerable.Range(3, 22)), ErcotTime.DayLabels(sf, ErcotReports.Solar.SpringAbsentHour, true).Select(l => l.HourEnding));
    }

    [Fact]
    public void FlagOutsideTheFallBackHe02_IsRefused()
    {
        Assert.Throws<ErcotTimeException>(() => ErcotTime.ValidateLabel(new DateTime(2026, 12, 17), 2, true, 3, "t"));
        Assert.Throws<ErcotTimeException>(() => ErcotTime.ValidateLabel(new DateTime(2026, 11, 1), 3, true, 3, "t"));
        ErcotTime.ValidateLabel(new DateTime(2026, 11, 1), 2, true, 3, "t");
        Assert.Throws<ErcotTimeException>(() => ErcotTime.Instant(new DateTime(2026, 11, 1, 2, 5, 0), true));
    }

    [Fact]
    public void ScedRepeatedHourPair_01_05_13_NIsCdt_YIsCst()
    {
        var wall = new DateTime(2025, 11, 2, 1, 5, 13);
        var n = ErcotTime.Instant(wall, false);
        var y = ErcotTime.Instant(wall, true);
        Assert.Equal(TimeSpan.FromHours(-5), n.Offset);
        Assert.Equal(TimeSpan.FromHours(-6), y.Offset);
        Assert.Equal(TimeSpan.FromHours(1), y - n);
    }

    [Fact]
    public void ASpringGapInstantIsRefused()
    {
        Assert.Throws<ErcotTimeException>(() => ErcotTime.Instant(new DateTime(2026, 3, 8, 2, 30, 0), false));
        Assert.True(ErcotTime.IsGap(new DateTime(2026, 3, 8, 2, 0, 0)));
        Assert.False(ErcotTime.IsGap(new DateTime(2026, 3, 8, 3, 0, 0)));
        Assert.Equal(TimeSpan.FromHours(-5), ErcotTime.Instant(new DateTime(2026, 3, 8, 3, 0, 0), false).Offset);
    }

    [Fact]
    public void PriceCorrectionAt_IsNullInTheRepeatedHour_OtherwiseTheInstant()
    {
        Assert.Null(ErcotTime.InstantOrNullInRepeatHour(new DateTime(2026, 11, 1, 1, 30, 0)));
        Assert.Equal(TimeSpan.FromHours(-6), ErcotTime.InstantOrNullInRepeatHour(new DateTime(2026, 11, 18, 10, 0, 0))!.Value.Offset);
        Assert.Equal(TimeSpan.FromHours(-5), ErcotTime.InstantOrNullInRepeatHour(new DateTime(2026, 7, 14, 16, 0, 0))!.Value.Offset);
    }

    [Fact]
    public void FallBackDayLabels_LfsaHasNo25thHour()
    {
        var f = new DateTime(2026, 11, 1);
        Assert.Equal(25, ErcotTime.DayLabels(f, 3, fallBackRepeat: true).Count());
        Assert.Equal(24, ErcotTime.DayLabels(f, 3, fallBackRepeat: false).Count());
        Assert.False(ErcotReports.LfStudyArea.Forecast!.FallBackRepeat);
    }
}
