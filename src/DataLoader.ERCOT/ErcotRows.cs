namespace DataLoader.ERCOT;

/// <summary>One ASL row from either source (the data endpoint or the archive CSV).</summary>
internal sealed record AslRow(DateTime OperatingDay, int HourEnding, bool Dst, decimal?[] Values, char Source, long? ArchiveDocId)
{
    public HourLabel Label => new(OperatingDay, HourEnding, Dst);

    /// <summary>TVP order of <c>arm.ActualSystemLoad_Type</c>.</summary>
    public object?[] ToTvp() => new object?[]
    {
        OperatingDay.Date, (byte)HourEnding, Dst, ErcotTime.LabelEnd(OperatingDay, HourEnding, Dst),
        Values[0], Values[1], Values[2], Values[3], Values[4], Source.ToString(), ArchiveDocId
    };
}

/// <summary>One forecast row from either source; <see cref="PostedWall"/> + <see cref="PostedRepeatFlag"/> is its posting (vintage).</summary>
internal sealed record ForecastRow(
    DateTime PostedWall,
    bool PostedRepeatFlag,
    DateTime DeliveryDate,
    int HourEnding,
    bool Dst,
    string? Model,
    decimal?[] Values,
    bool? InUseFlag,
    char Source,
    long? ArchiveDocId)
{
    public HourLabel Label => new(DeliveryDate, HourEnding, Dst);

    /// <summary>TVP order of the report's type (§8.2; <c>sql/ERCOT/002</c>).</summary>
    public object?[] ToTvp(ErcotReport report)
    {
        var postedAt = ErcotTime.Instant(PostedWall, PostedRepeatFlag);
        var list = new List<object?> { PostedWall, PostedRepeatFlag, DeliveryDate.Date, (byte)HourEnding, Dst };
        var spec = report.Forecast!;
        if (spec.ExpectedModels > 0) list.Add(Model);
        list.Add(postedAt);
        foreach (var v in Values) list.Add(v);
        if (spec.HasInUseFlag) list.Add(InUseFlag);
        list.Add(Source.ToString());
        list.Add(ArchiveDocId);
        return list.ToArray();
    }
}

/// <summary>A forecast posting (one vintage) and where its rows came from.</summary>
internal sealed class ForecastPosting
{
    public ForecastPosting(DateTime postedWall, bool repeatFlag)
    {
        PostedWall = postedWall;
        RepeatFlag = repeatFlag;
    }

    public DateTime PostedWall { get; }
    public bool RepeatFlag { get; }
    public List<ForecastRow> Rows { get; } = new();
    public ErcotArchiveDocument? ArchiveDocument { get; set; }

    public override string ToString() => $"{ErcotTime.Iso(PostedWall)}{(RepeatFlag ? " R" : string.Empty)}";
}
