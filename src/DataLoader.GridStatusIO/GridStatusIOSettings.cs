using DataLoader.Core.Configuration;

namespace DataLoader.GridStatusIO;

/// <summary>
/// GridStatusIO loader settings, bound from <c>Loaders:GridStatusIO</c> via
/// <c>AddLoaderSettings&lt;GridStatusIOSettings&gt;</c> (which also wires the <c>SEE_DB</c>
/// indirection). See docs/design/GridStatusIO.md §4.7.
/// </summary>
internal sealed class GridStatusIOSettings : LoaderSettingsBase
{
    /// <summary>The vendor's documented — and enforced — page-size ceiling.</summary>
    public const int MaxVendorPageSize = 100_000;

    public GridStatusIOSettings()
    {
        // Rate limits are undocumented and the legacy loader ran strictly serially.
        MaxConcurrentWorkUnits = 1;
        RetryCount = 3;
        RetryDelayMs = 2000;

        // ⚠ Must exceed the worst case for ONE page, or a unit that genuinely needs its retries
        // is cancelled mid-retry and reported as a unit timeout instead of the vendor error that
        // caused it (the EIA lesson). Two retry layers nest (GridStatusIOHttp.WorstCaseSeconds):
        // Polly to headers = 4 x 120 + (2+4+8) + 3 x 4s throttle = 506s; each page attempt adds a
        // 120s body read and the 4s throttle = 630s; 4 page attempts + (2+4+8)s backoff = 2,534s.
        // Hence 3600.
        // GridStatusIOSettingsTests asserts it for these defaults and the shipped appsettings.json.
        WorkUnitTimeoutSeconds = 3600;
    }

    /// <summary>Base URL without a trailing slash.</summary>
    public string BaseUrl { get; set; } = "https://api.gridstatus.io/v1";

    /// <summary>
    /// The <c>x-api-key</c> header value. <c>"SEE_DB"</c> in appsettings; resolved at run time
    /// from <c>core.Param(LoaderName='GridStatusIO', ParamName='ApiKey')</c> or from the
    /// environment override <c>DATALOADER_Loaders__GridStatusIO__ApiKey</c>.
    /// 🔒 Never in a URL, a log line or an exception message.
    /// </summary>
    public string ApiKey { get; set; } = "SEE_DB";

    /// <summary>Seconds for ONE HTTP attempt (enforced inside the Polly policy, per attempt).</summary>
    public int HttpTimeoutSeconds { get; set; } = 120;

    /// <summary>Rows per page; the vendor rejects anything above 100,000 with HTTP 400.</summary>
    public int PageSize { get; set; } = MaxVendorPageSize;

    /// <summary>A unit needing more pages than this fails rather than spinning.</summary>
    public int MaxPages { get; set; } = 50;

    /// <summary>
    /// The vendor's enforced request limit per API key: HTTP 429 "Limit: 1200 per 1 hour"
    /// (observed 2026-11-19). The key is SHARED with the legacy loader during the shadow run.
    /// </summary>
    public const int VendorRequestsPerHour = 1200;

    /// <summary>
    /// Minimum spacing between request starts — every request, page and Polly retry alike —
    /// across the whole loader. 4000ms caps this loader at 900 requests/hour, leaving ~300/hour
    /// of the shared key for the legacy loader. Anything below 3000ms (3600000/1200) can exceed
    /// the vendor limit on its own; the module warns about it.
    /// </summary>
    public int RequestDelayMs { get; set; } = 4000;

    /// <summary>DailyIntervals/DailySnapshot units are built only from this Central hour on.</summary>
    public int EarliestHourCentral { get; set; } = 5;

    /// <summary>
    /// Correction horizon, part 1: how many Central days back every interval dataset is read,
    /// <c>today−DaysBack … yesterday</c>. Applies to DailyIntervals datasets and to the daily
    /// correction pass of HourlyIntervals datasets. A descriptor's <c>MinDaysBack</c> is a
    /// floor (AESO 12). Platform default for corrections: 10.
    /// </summary>
    public int DaysBack { get; set; } = 10;

    /// <summary>
    /// Correction horizon, part 2: a day D is HOT (re-read once per Central day, so vendor
    /// corrections are picked up) while D &gt; today − this; older days settle and are never
    /// re-read. A descriptor's <c>MinSettledAfterDays</c> is a floor.
    /// <para>
    /// 11 = <see cref="DaysBack"/> + 1, deliberately: every day in the 10-day window is hot, so
    /// the whole window is ONE request a day, and each day is still read exactly 10 times
    /// (D+1 … D+10). With 10/10 the oldest day became a separate settled unit — the same 10th
    /// read as a second request per dataset per day (~21 requests/day, 2026-12-01 budget).
    /// </para>
    /// </summary>
    public int SettledAfterDays { get; set; } = 11;

    /// <summary>
    /// Width, in closed UTC hours, of the single "recent" unit each scheduled run reads for a
    /// HourlyIntervals dataset — ONE request per run, for freshness. Durability and corrections
    /// come from the daily correction pass (<see cref="DaysBack"/>/<see cref="SettledAfterDays"/>).
    /// </summary>
    public int RecentHours { get; set; } = 3;

    /// <summary>
    /// The recent unit is cut on UTC slots of this many hours (00, 03, 06 … for 3): each slot is
    /// ONE request, and the hourly runs in between rebuild the same key (skipped when done,
    /// retried when failed). 3 with <see cref="RecentHours"/> 3 reads every hour exactly once,
    /// at most ~3h late — 8 requests a day per real-time dataset instead of 24 (owner decision
    /// 2026-12-01, to fit 100 requests/day). Keep <see cref="RecentHours"/> ≥ this, or hours
    /// between slots are left to the daily correction pass.
    /// </summary>
    public int RecentEveryHours { get; set; } = 3;

    /// <summary>
    /// HARD cap on API requests per Central day — every page and every retry — kept in
    /// <c>arm.ApiRequestBudget</c> (<c>sql/GridStatusIO/005</c>). At the cap the run stops like
    /// on a vendor 429 and resumes the next Central day. Steady state is ~72/day
    /// (docs/design/GridStatusIO.md §4.1a). Raise it for a one-off backfill run with
    /// <c>DATALOADER_Loaders__GridStatusIO__DailyRequestLimit</c>. Must be &gt; 0.
    /// </summary>
    public int DailyRequestLimit { get; set; } = 100;

    /// <summary>
    /// An explicit run window (DateFrom/DateTo backfill) is cut into units of at most this many
    /// Central days — one request each unless a chunk exceeds a 100,000-row page. 10 keeps the
    /// biggest dataset (caiso_lmp_day_ahead_hourly, ~188k rows/day) at ~19 pages per unit,
    /// under <see cref="MaxPages"/>. The scheduled correction pass is never chunked.
    /// </summary>
    public int BackfillChunkDays { get; set; } = 10;

    /// <summary>
    /// A targeted backfill: when BOTH are set, interval datasets read these Central days
    /// (inclusive) in <see cref="BackfillChunkDays"/> chunks INSTEAD of their scheduled units.
    /// Snapshots are unaffected. Ship empty; set for one run with the environment overrides
    /// <c>DATALOADER_Loaders__GridStatusIO__BackfillFrom</c> / <c>__BackfillTo</c>.
    /// <para>
    /// ⚠ The loader deliberately ignores <c>LoaderRunContext.DateFrom/DateTo</c>: the host
    /// fills them on EVERY run from <c>Platform:DefaultDaysBackStart</c> (90), so honouring
    /// them made every ordinary run a 91-day backfill — the 2026-11-19 run that exhausted the
    /// shared key.
    /// </para>
    /// </summary>
    public DateTime? BackfillFrom { get; set; }

    /// <inheritdoc cref="BackfillFrom"/>
    public DateTime? BackfillTo { get; set; }

    /// <summary>
    /// Fail a unit on a JSON field the generated registry does not know — how the next
    /// vendor column gets noticed instead of silently dropped. Fix = re-run the generator.
    /// </summary>
    public bool FailOnUnknownColumns { get; set; } = true;

    /// <summary>Rows per TVP merge call (the merge is an upsert, so splitting a unit is safe).</summary>
    public int BatchSize { get; set; } = 20_000;

    /// <summary>
    /// Per-dataset enable switch; overrides the descriptor default. A dataset absent from the
    /// dictionary uses its descriptor's default.
    /// </summary>
    public Dictionary<string, bool> DatasetEnabled { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="dataset"/> runs.</summary>
    public bool IsEnabled(GridStatusIODataset dataset) =>
        DatasetEnabled is not null && DatasetEnabled.TryGetValue(dataset.Name, out var enabled)
            ? enabled
            : dataset.EnabledByDefault;

    /// <summary>The page size actually sent: clamped to [1, 100,000].</summary>
    public int EffectivePageSize => Math.Clamp(PageSize, 1, MaxVendorPageSize);
}
