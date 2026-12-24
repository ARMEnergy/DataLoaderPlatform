using System.Data;
using DataLoader.Core.Abstractions;
using DataLoader.Core.Sinks;
using Microsoft.Extensions.Logging;

namespace DataLoader.Misc.Vaisala;

// =============================================================================
// The two SQL sinks (design §2). Each MERGEs into vaisala.<table> via
// vaisala.usp_Merge<X>(@Records vaisala.<X>Type). BuildTable's columns match
// sql/Vaisala/002 by NAME + ORDER + TYPE + nullability (tvp-contract-check):
// NVARCHAR → string, UNIQUEIDENTIFIER → Guid, DATETIMEOFFSET(0) → DateTimeOffset,
// FLOAT → double, TINYINT → byte. Source columns only (no audit columns). NO
// de-duplication: the reader fails a duplicate run first, the TVP's PRIMARY KEY
// rejects one at insert, and the proc THROWs 50001 on one as defence in depth.
// =============================================================================

/// <summary>
/// Shared TVP shape: the loader's key prefix (<see cref="AddProjectColumns"/>), then
/// <c>CreationTime, InitializationTime, HourEndingAt</c>, then one column per descriptor variable in
/// descriptor order (<see cref="VaisalaApiDescriptor.Variables"/>).
/// </summary>
public abstract class VaisalaForecastSqlSinkBase : SqlSinkBase<VaisalaForecastRow>
{
    private readonly VaisalaApiDescriptor _descriptor;
    private readonly VaisalaSettingsBase _settings;

    protected VaisalaForecastSqlSinkBase(VaisalaApiDescriptor descriptor, VaisalaSettingsBase settings, ILogger logger) : base(logger)
    {
        _descriptor = descriptor;
        _settings = settings;
    }

    protected override string GetConnectionString() => _settings.ConnectionString;
    protected override string StoredProcedureName => _descriptor.StoredProcedure;
    protected override string TableValuedParameterType => _descriptor.TvpType;

    /// <summary>The procs return one INT <c>RecordsProcessed</c> = inserted + changed rows; an unchanged re-read records 0.</summary>
    protected override bool ProcedureReturnsRowCount => true;

    /// <summary>The loader-specific leading columns.</summary>
    protected abstract void AddProjectColumns(DataTable table);

    /// <summary>The values of <see cref="AddProjectColumns"/>, in the same order.</summary>
    protected abstract IEnumerable<object> ProjectValues(VaisalaForecastRow row);

    internal DataTable BuildTableForTests(IReadOnlyList<VaisalaForecastRow> rows) => BuildTable(rows);

    protected static DataColumn Col(DataTable t, string name, Type type, bool allowNull)
    {
        var c = t.Columns.Add(name, type);
        c.AllowDBNull = allowNull;
        return c;
    }

    protected override DataTable BuildTable(IReadOnlyList<VaisalaForecastRow> rows)
    {
        var t = new DataTable();
        AddProjectColumns(t);
        Col(t, "CreationTime", typeof(DateTimeOffset), allowNull: false);        // DATETIMEOFFSET(0) NOT NULL
        Col(t, "InitializationTime", typeof(DateTimeOffset), allowNull: false);  // DATETIMEOFFSET(0) NOT NULL
        Col(t, "HourEndingAt", typeof(DateTimeOffset), allowNull: false);        // DATETIMEOFFSET(0) NOT NULL
        foreach (var v in _descriptor.Variables)
            Col(t, v.Column, v.Kind == VaisalaValueKind.Category ? typeof(byte) : typeof(double), allowNull: true);   // TINYINT / FLOAT NULL

        var width = _descriptor.Variables.Count;
        foreach (var r in rows)
        {
            if (r.Values.Length != width)
                throw new InvalidOperationException($"{_descriptor.LoaderId}: a row carries {r.Values.Length} values; the TVP has {width} measure columns");

            var item = new List<object>(t.Columns.Count);
            item.AddRange(ProjectValues(r));
            item.Add(r.CreationTime);
            item.Add(r.InitializationTime);
            item.Add(r.HourEndingAt);
            for (var i = 0; i < width; i++)
            {
                var value = r.Values[i];
                item.Add(value is not { } x
                    ? DBNull.Value
                    : _descriptor.Variables[i].Kind == VaisalaValueKind.Category ? checked((byte)x) : x);
            }
            t.Rows.Add(item.ToArray());
        }
        return t;
    }
}

/// <summary><c>vaisala.Forecast_3TIER_Blend</c> via <c>vaisala.usp_MergeForecast3TierBlend</c> / <c>vaisala.Forecast3TierBlendType</c> (design §2.1).</summary>
public sealed class Vaisala3TierBlendSqlSink : VaisalaForecastSqlSinkBase
{
    public Vaisala3TierBlendSqlSink(Vaisala3TierSettings settings, ILogger<Vaisala3TierBlendSqlSink> logger)
        : base(VaisalaApis.ThreeTier, settings, logger) { }

    protected override void AddProjectColumns(DataTable table) =>
        Col(table, "Project", typeof(string), allowNull: false);                 // NVARCHAR(100) NOT NULL

    protected override IEnumerable<object> ProjectValues(VaisalaForecastRow row)
    {
        yield return row.ProjectName;
    }
}

/// <summary><c>vaisala.Forecast_xweather</c> via <c>vaisala.usp_MergeForecastXweather</c> / <c>vaisala.ForecastXweatherType</c> (design §2.2).</summary>
public sealed class VaisalaXweatherSqlSink : VaisalaForecastSqlSinkBase
{
    public VaisalaXweatherSqlSink(VaisalaXweatherSettings settings, ILogger<VaisalaXweatherSqlSink> logger)
        : base(VaisalaApis.Xweather, settings, logger) { }

    protected override void AddProjectColumns(DataTable table)
    {
        Col(table, "ProjectId", typeof(Guid), allowNull: false);                 // UNIQUEIDENTIFIER NOT NULL
        Col(table, "ProjectName", typeof(string), allowNull: false);             // NVARCHAR(100) NOT NULL
    }

    protected override IEnumerable<object> ProjectValues(VaisalaForecastRow row)
    {
        yield return row.ProjectId ?? throw new InvalidOperationException($"Xweather row for '{row.ProjectName}' has no ProjectId");
        yield return row.ProjectName;
    }
}

/// <summary>
/// Splits one unit's rows into TVP calls of at most <see cref="MaxRunsPerBatch"/> runs — the page size —
/// so each call is ≤ 10 runs × ≤ 377 hours (design §4). Safe because the procs upsert and never replace:
/// a unit's runs may span several calls. Rows of one run are contiguous (the reader emits run by run).
/// Returns the sum of the procs' <c>RecordsProcessed</c>.
/// </summary>
public sealed class VaisalaRunBatchingSink : ISink<VaisalaForecastRow>
{
    public const int MaxRunsPerBatch = VaisalaApiClient.PageLimit;

    private readonly ISink<VaisalaForecastRow> _inner;

    public VaisalaRunBatchingSink(ISink<VaisalaForecastRow> inner) => _inner = inner;

    public async Task<int> WriteAsync(IReadOnlyList<VaisalaForecastRow> rows, CancellationToken cancellationToken)
    {
        var written = 0;
        foreach (var batch in Batches(rows))
            written += await _inner.WriteAsync(batch, cancellationToken).ConfigureAwait(false);
        return written;
    }

    internal static IEnumerable<IReadOnlyList<VaisalaForecastRow>> Batches(IReadOnlyList<VaisalaForecastRow> rows)
    {
        var batch = new List<VaisalaForecastRow>();
        var runs = 0;
        DateTimeOffset? current = null;
        foreach (var row in rows)
        {
            if (current != row.CreationTime)
            {
                if (runs == MaxRunsPerBatch)
                {
                    yield return batch;
                    batch = new List<VaisalaForecastRow>();
                    runs = 0;
                }
                current = row.CreationTime;
                runs++;
            }
            batch.Add(row);
        }
        if (batch.Count > 0) yield return batch;
    }
}
