using System.Data;
using DataLoader.Core.Sinks;
using Microsoft.Extensions.Logging;

namespace DataLoader.Hyperion;

/// <summary>
/// One generic TVP sink for every Hyperion table: <c>arm.&lt;Table&gt;_Type</c> into
/// <c>arm.usp_Merge_&lt;Table&gt;</c>, a plain MERGE that returns inserted + changed rows.
///
/// <para>
/// <b>The TVP contract is structural.</b> A TVP binds BY POSITION. <see cref="BuildTable"/>
/// iterates the generated registry's columns, and <see cref="HyperionRowBuilder"/> filled each
/// row from the same array in the same order; the registry and <c>sql/Hyperion/002</c> come
/// from one generator, and HyperionTvpContractTests parses the real .sql to prove it.
/// </para>
/// </summary>
/// <remarks>Not sealed: tests subclass it to reach the protected <see cref="BuildTable"/>.</remarks>
internal class HyperionTableSink : SqlSinkBase<HyperionRow>
{
    private readonly HyperionTable _table;
    private readonly string _connectionString;

    public HyperionTableSink(HyperionTable table, string connectionString, ILogger logger)
        : base(logger)
    {
        _table = table;
        _connectionString = connectionString;
    }

    protected override string GetConnectionString() => _connectionString;
    protected override string StoredProcedureName => _table.MergeProc;
    protected override string TableValuedParameterType => _table.TvpType;

    // A 20,000-row ProductionByWell batch merges into a 50M-row, page-compressed table.
    protected override int CommandTimeoutSeconds => 900;

    protected override DataTable BuildTable(IReadOnlyList<HyperionRow> rows)
    {
        var table = new DataTable();
        foreach (var column in _table.Columns)
        {
            var dc = table.Columns.Add(column.SqlName, column.ClrType);
            if (column.SqlType == HyperionSqlType.Varchar) dc.MaxLength = column.Length;
        }

        foreach (var row in rows)
        {
            if (row.Values.Length != _table.Columns.Length)
                throw new InvalidOperationException(
                    $"Hyperion {_table.Table}: row has {row.Values.Length} value(s) but the registry declares " +
                    $"{_table.Columns.Length} column(s).");
            table.Rows.Add(row.Values);
        }

        return table;
    }
}
