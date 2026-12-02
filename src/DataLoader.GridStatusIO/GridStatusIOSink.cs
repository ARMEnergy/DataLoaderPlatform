using System.Data;
using DataLoader.Core.Abstractions;
using DataLoader.Core.Sinks;
using Microsoft.Extensions.Logging;

namespace DataLoader.GridStatusIO;

/// <summary>
/// One generic TVP sink for every GridStatusIO table: <c>arm.&lt;dataset&gt;_Type</c> into
/// <c>arm.usp_Merge_&lt;dataset&gt;</c>, which returns inserted + changed rows.
///
/// <para>
/// <b>The TVP contract is structural.</b> A TVP binds BY POSITION. <see cref="BuildTable"/>
/// iterates the generated registry's columns, and <see cref="GridStatusIORowBuilder"/> filled
/// each row from the same array in the same order, so those cannot drift; the registry and
/// <c>sql/GridStatusIO/002</c> come from one generator, and GridStatusIOTvpContractTests parses
/// the real .sql to prove it.
/// </para>
/// </summary>
/// <remarks>Not sealed: tests subclass it to reach the protected <see cref="BuildTable"/>.</remarks>
internal class GridStatusIOTableSink : SqlSinkBase<GridStatusIORow>
{
    private readonly GridStatusIOTable _table;
    private readonly string _connectionString;

    public GridStatusIOTableSink(GridStatusIOTable table, string connectionString, ILogger logger)
        : base(logger)
    {
        _table = table;
        _connectionString = connectionString;
    }

    protected override string GetConnectionString() => _connectionString;
    protected override string StoredProcedureName => _table.MergeProc;
    protected override string TableValuedParameterType => _table.TvpType;

    protected override DataTable BuildTable(IReadOnlyList<GridStatusIORow> rows)
    {
        var table = new DataTable();
        foreach (var column in _table.Columns)
        {
            var dc = table.Columns.Add(column.SqlName, column.ClrType);
            if (column.SqlType == GridStatusIOSqlType.Varchar) dc.MaxLength = column.Length;
        }

        foreach (var row in rows)
        {
            if (row.Values.Length != _table.Columns.Length)
                throw new InvalidOperationException(
                    $"GridStatusIO {_table.Dataset}: row has {row.Values.Length} value(s) but the registry " +
                    $"declares {_table.Columns.Length} column(s).");
            table.Rows.Add(row.Values);
        }

        return table;
    }
}

/// <summary>
/// Splits a unit's rows into merge calls of <c>BatchSize</c>. Safe because the merge is an
/// upsert on the business key and the reader has already proven the unit's keys unique.
/// </summary>
internal sealed class GridStatusIOBatchingSink : ISink<GridStatusIORow>
{
    private readonly ISink<GridStatusIORow> _inner;
    private readonly int _batchSize;

    public GridStatusIOBatchingSink(ISink<GridStatusIORow> inner, int batchSize)
    {
        _inner = inner;
        _batchSize = Math.Max(1, batchSize);
    }

    public async Task<int> WriteAsync(IReadOnlyList<GridStatusIORow> rows, CancellationToken cancellationToken)
    {
        if (rows.Count == 0) return 0;
        if (rows.Count <= _batchSize) return await _inner.WriteAsync(rows, cancellationToken).ConfigureAwait(false);

        var changed = 0;
        for (var offset = 0; offset < rows.Count; offset += _batchSize)
        {
            var count = Math.Min(_batchSize, rows.Count - offset);
            var batch = new GridStatusIORow[count];
            for (var i = 0; i < count; i++) batch[i] = rows[offset + i];
            changed += await _inner.WriteAsync(batch, cancellationToken).ConfigureAwait(false);
        }

        return changed;
    }
}
