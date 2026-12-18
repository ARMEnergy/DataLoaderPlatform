using System.Globalization;

namespace DataLoader.Eurostat;

internal enum EurostatUnitKind
{
    /// <summary><c>{code};data={UD};struct={US};epoch={E}</c>: built every run; a completed key skips before any download.</summary>
    Release,

    /// <summary><c>…;audit={yyyyMMdd}</c>: the weekly re-read slot, INSTEAD of the release unit (§5.4).</summary>
    Audit,

    /// <summary><c>{code};probe=failed;run={RunId:N}</c>: both probes failed; fails at once, downloads nothing (§3.2).</summary>
    ProbeFailed
}

/// <summary>One dataset × one release token (design §5.1). Each run builds at most one per enabled dataset.</summary>
internal sealed class EurostatWorkUnit
{
    public required EurostatDatasetDescriptor Dataset { get; init; }
    public required EurostatUnitKind Kind { get; init; }
    public required string Key { get; init; }
    public required string DisplayName { get; init; }
    public required EurostatProbeResult Probe { get; init; }

    /// <summary>
    /// True when <c>arm.Dataset</c> already holds this exact token (read once before the units are built):
    /// the unit is then an epoch reload, an audit of an unchanged release, or the re-download after an
    /// audit loaded it. False when unknown.
    /// </summary>
    public bool TokenAlreadyLoaded { get; init; }

    /// <summary><c>@AllowOlderRelease</c> (<c>AllowOlderReleaseFor</c> names this dataset).</summary>
    public bool AllowOlderRelease { get; init; }

    /// <summary><c>@LoadKind</c> for <c>arm.DatasetRelease</c>: Audit, Reload (same token re-applied) or Release.</summary>
    public string LoadKind => Kind switch
    {
        EurostatUnitKind.Audit => "Audit",
        _ when TokenAlreadyLoaded => "Reload",
        _ => "Release"
    };

    public override string ToString() => Key;
}

/// <summary>The clock and identity of one run, as the provider sees them.</summary>
/// <param name="RunId">Goes into the probe-failed key, so that key never skips.</param>
/// <param name="ScheduleClockUtc">
/// The slot (else the start). It decides ONLY the audit gate and the audit date (design §5.3); there are
/// no date windows, so <c>StartedAtUtc</c>, <c>DateFrom</c> and <c>DateTo</c> decide nothing.
/// </param>
/// <param name="IsOnDemand">An on-demand run builds the same keys as a scheduled one, and never an audit.</param>
internal readonly record struct EurostatRunClock(Guid RunId, DateTime ScheduleClockUtc, bool IsOnDemand);

/// <summary>
/// Pure: settings + probe results + the slot clock → units (design §5). No I/O, no "now".
///
/// <para><b>Keys change only when Eurostat publishes</b> (either token), when the owner raises
/// <c>ReloadEpoch</c>, or at the weekly audit; "already done" therefore means "this release is
/// loaded". A failed unit leaves its key open, so every slot retries it until the release loads or is
/// superseded. There is no hot or settled zone and no date window (§5.5, a written deviation from
/// the 10/10 correction horizon): every changed release re-reads the whole history.</para>
/// </summary>
internal sealed class EurostatWorkUnitProvider
{
    private readonly EurostatSettings _settings;

    public EurostatWorkUnitProvider(EurostatSettings settings) => _settings = settings;

    /// <summary>
    /// One unit per probed dataset, in the probes' order (the run order). <paramref name="loaded"/> is
    /// <c>arm.Dataset</c>'s tokens by dataset code, or null when they could not be read (then every
    /// unit is labelled Release).
    /// </summary>
    public IReadOnlyList<EurostatWorkUnit> Build(
        IReadOnlyList<EurostatProbeResult> probes,
        EurostatRunClock clock,
        IReadOnlyDictionary<string, EurostatReleaseToken>? loaded)
    {
        var auditDate = AuditDate(clock);
        var units = new List<EurostatWorkUnit>(probes.Count);
        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var probe in probes)
        {
            var dataset = EurostatDescriptors.Find(probe.DatasetCode)
                          ?? throw new InvalidOperationException($"No Eurostat descriptor for '{probe.DatasetCode}'.");
            if (!codes.Add(dataset.Code))
                throw new InvalidOperationException($"Eurostat {dataset.Code} was probed twice; units must never overlap.");

            if (probe.Token is not { } token)
            {
                units.Add(new EurostatWorkUnit
                {
                    Dataset = dataset,
                    Kind = EurostatUnitKind.ProbeFailed,
                    Key = ProbeFailedKey(dataset.Code, clock.RunId),
                    DisplayName = $"{dataset.Code} probe failed",
                    Probe = probe
                });
                continue;
            }

            var alreadyLoaded = loaded is not null &&
                                loaded.TryGetValue(dataset.Code, out var stored) &&
                                token.SameInstantsAs(stored);

            var isAudit = auditDate is not null;
            units.Add(new EurostatWorkUnit
            {
                Dataset = dataset,
                Kind = isAudit ? EurostatUnitKind.Audit : EurostatUnitKind.Release,
                Key = isAudit
                    ? AuditKey(dataset.Code, token, _settings.ReloadEpoch, auditDate!.Value)
                    : ReleaseKey(dataset.Code, token, _settings.ReloadEpoch),
                DisplayName = $"{dataset.Code} {(isAudit ? "audit" : "release")} data={token.DataToken} " +
                              $"struct={token.StructureToken} epoch={_settings.ReloadEpoch}" +
                              (isAudit ? $" audit={EurostatTime.Compact(auditDate!.Value)}" : string.Empty),
                Probe = probe,
                TokenAlreadyLoaded = alreadyLoaded,
                AllowOlderRelease = _settings.AllowsOlderRelease(dataset)
            });
        }

        return units;
    }

    /// <summary>
    /// The Central date of the audit slot, or null when this run is not one: the audit is on, the run
    /// is not on-demand, and the slot clock (in Central) falls on <c>AuditDayOfWeek</c> at
    /// <c>AuditHourCentral</c> (design §5.3, §5.4).
    /// </summary>
    public DateTime? AuditDate(EurostatRunClock clock)
    {
        if (clock.IsOnDemand || _settings.AuditDay is not { } day) return null;

        var central = EurostatTime.ToCentral(clock.ScheduleClockUtc);
        return central.DayOfWeek == day && central.Hour == _settings.AuditHourCentral ? central.Date : null;
    }

    /// <summary><c>{code};data={UD};struct={US};epoch={E}</c>, e.g. <c>nrg_cb_gasm;data=20261216100000;struct=20261215220000;epoch=1</c>.</summary>
    public static string ReleaseKey(string code, EurostatReleaseToken token, int epoch) =>
        $"{code};data={token.DataToken};struct={token.StructureToken};epoch={epoch.ToString(CultureInfo.InvariantCulture)}";

    /// <summary><c>{release key};audit={yyyyMMdd}</c>, the date being the audit slot's Central date.</summary>
    public static string AuditKey(string code, EurostatReleaseToken token, int epoch, DateTime auditDateCentral) =>
        $"{ReleaseKey(code, token, epoch)};audit={EurostatTime.Compact(auditDateCentral)}";

    /// <summary><c>{code};probe=failed;run={RunId:N}</c>: unique per run, so it never skips.</summary>
    public static string ProbeFailedKey(string code, Guid runId) => $"{code};probe=failed;run={runId:N}";
}
