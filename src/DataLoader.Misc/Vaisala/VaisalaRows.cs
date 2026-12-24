namespace DataLoader.Misc.Vaisala;

/// <summary>
/// One forecast hour of one run (design §2), shared by both loaders. Instants are Central
/// <see cref="DateTimeOffset"/>s with whole seconds (<c>DATETIMEOFFSET(0)</c>). <see cref="Values"/> is
/// aligned with the loader descriptor's <see cref="VaisalaApiDescriptor.Variables"/> (TVP order); a
/// variable the source does not offer is <c>null</c>. A category variable holds an integral value
/// 0…255 that the sink writes as <c>TINYINT</c>.
/// </summary>
public sealed class VaisalaForecastRow
{
    /// <summary>The listing <c>name</c>: <c>Project</c> (3TIER key) / <c>ProjectName</c> (Xweather attribute).</summary>
    public required string ProjectName { get; init; }

    /// <summary>The listing <c>id</c> (Xweather key); null for 3TIER.</summary>
    public Guid? ProjectId { get; init; }

    public required DateTimeOffset CreationTime { get; init; }
    public required DateTimeOffset InitializationTime { get; init; }

    /// <summary><c>start_time + i × 3600 s</c>, in Central (design §3).</summary>
    public required DateTimeOffset HourEndingAt { get; init; }

    public required double?[] Values { get; init; }
}
