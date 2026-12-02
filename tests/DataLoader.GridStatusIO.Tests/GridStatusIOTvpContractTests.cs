using System.Data;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataLoader.GridStatusIO.Tests;

/// <summary>
/// The TVP contract: NAME + ORDER + TYPE must agree between the generated registry, the sink's
/// DataTable, <c>sql/GridStatusIO/002</c> (TVPs), <c>001</c> (tables) and <c>003</c> (procs).
/// A TVP binds BY POSITION, so a one-column disagreement shifts every later value silently.
/// These read the REAL .sql files.
/// </summary>
public class GridStatusIOTvpContractTests
{
    private static readonly string TvpSql = File.ReadAllText(RepoPaths.TvpScript);
    private static readonly string TableSql = File.ReadAllText(RepoPaths.TablesScript);
    private static readonly string ProcSql = File.ReadAllText(RepoPaths.ProceduresScript);

    public static TheoryData<string> Datasets()
    {
        var data = new TheoryData<string>();
        foreach (var t in GridStatusIOColumns.All) data.Add(t.Dataset);
        return data;
    }

    private static GridStatusIOTable Table(string dataset) =>
        GridStatusIOColumns.All.Single(t => t.Dataset == dataset);

    /// <summary>Exposes the protected DataTable builder without a connection.</summary>
    private sealed class ProbeSink : GridStatusIOTableSink
    {
        public ProbeSink(GridStatusIOTable t) : base(t, "Server=none", NullLogger.Instance) { }
        public DataTable Build(IReadOnlyList<GridStatusIORow> rows) => BuildTable(rows);
    }

    private static string SqlTypeOf(Type clr, GridStatusIOColumn c) => clr == typeof(DateTime)
        ? (c.SqlType == GridStatusIOSqlType.Date ? "DATE" : "DATETIME")
        : clr == typeof(double) ? "FLOAT"
        : clr == typeof(string) ? $"VARCHAR({c.Length})"
        : clr == typeof(int) ? "INT"
        : clr == typeof(short) ? "SMALLINT"
        : clr == typeof(byte) ? "TINYINT"
        : "?";

    [Theory]
    [MemberData(nameof(Datasets))]
    public void TvpMatchesRegistryByNameOrderTypeNullabilityAndKey(string dataset)
    {
        var table = Table(dataset);
        var tvp = SqlText.ParseType(TvpSql, "arm", $"{dataset}_Type");

        Assert.NotNull(tvp);
        Assert.Equal(table.Columns.Length, tvp!.Columns.Count);

        for (var i = 0; i < table.Columns.Length; i++)
        {
            var expected = table.Columns[i];
            var actual = tvp.Columns[i];
            Assert.True(expected.SqlName == actual.Name,
                $"{dataset} column {i}: registry '{expected.SqlName}', 002 '{actual.Name}'.");
            Assert.True(expected.SqlTypeText == actual.SqlType,
                $"{dataset}.{expected.SqlName}: registry {expected.SqlTypeText}, 002 {actual.SqlType}.");
            // Key columns are NOT NULL in the TVP; everything else is nullable.
            Assert.True(expected.IsKey == actual.NotNull,
                $"{dataset}.{expected.SqlName}: IsKey={expected.IsKey} but 002 says {(actual.NotNull ? "NOT NULL" : "NULL")}.");
        }

        Assert.Equal(table.Columns.Where(c => c.IsKey).Select(c => c.SqlName).OrderBy(x => x, StringComparer.Ordinal),
                     tvp.PrimaryKey.OrderBy(x => x, StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Datasets))]
    public void SinkDataTableMatchesTheTvpByNameOrderAndType(string dataset)
    {
        var table = Table(dataset);
        var tvp = SqlText.ParseType(TvpSql, "arm", $"{dataset}_Type")!;
        var dt = new ProbeSink(table).Build(Array.Empty<GridStatusIORow>());

        Assert.Equal(tvp.Columns.Count, dt.Columns.Count);
        for (var i = 0; i < dt.Columns.Count; i++)
        {
            Assert.Equal(tvp.Columns[i].Name, dt.Columns[i].ColumnName);
            Assert.Equal(tvp.Columns[i].SqlType, SqlTypeOf(dt.Columns[i].DataType, table.Columns[i]));
        }
    }

    [Theory]
    [MemberData(nameof(Datasets))]
    public void TableCarriesTheTvpColumnsInOrderBetweenItsAuditColumns(string dataset)
    {
        var table = Table(dataset);
        var sql = SqlText.ParseTable(TableSql, "arm", dataset);
        Assert.NotNull(sql);

        var names = sql!.Columns.Select(c => c.Name).ToList();
        Assert.Equal(new[] { "Id", "RecordDate" }, names.Take(2));
        Assert.Equal("ModifiedAtUtc", names[^1]);

        var middle = sql.Columns.Skip(2).Take(sql.Columns.Count - 3).ToList();
        Assert.Equal(table.Columns.Select(c => c.SqlName), middle.Select(c => c.Name));
        Assert.Equal(table.Columns.Select(c => c.SqlTypeText), middle.Select(c => c.SqlType));

        Assert.Equal(table.Columns.Where(c => c.IsKey).Select(c => c.SqlName).OrderBy(x => x, StringComparer.Ordinal),
                     sql.PrimaryKey.OrderBy(x => x, StringComparer.Ordinal));
    }

    [Fact]
    public void EveryTvpInTheScriptIsInTheRegistryAndViceVersa()
    {
        var declared = SqlText.DeclaredTypes(TvpSql).OrderBy(x => x, StringComparer.Ordinal);
        var expected = GridStatusIOColumns.All.Select(t => $"{t.Dataset}_Type").OrderBy(x => x, StringComparer.Ordinal);
        Assert.Equal(expected, declared);
    }

    [Fact]
    public void EveryMergeProcInTheScriptMatchesTheSinkNames()
    {
        var declared = SqlText.AlteredProcedures(ProcSql).OrderBy(x => x, StringComparer.Ordinal).ToList();
        var expected = GridStatusIOColumns.All.Select(t => $"usp_Merge_{t.Dataset}").OrderBy(x => x, StringComparer.Ordinal).ToList();
        Assert.Equal(expected, declared);

        foreach (var t in GridStatusIOColumns.All)
        {
            Assert.Equal($"arm.usp_Merge_{t.Dataset}", t.MergeProc);
            Assert.Equal($"arm.{t.Dataset}_Type", t.TvpType);
            // Single parameter @Records of the matching TVP.
            Assert.Matches(
                $@"ALTER\s+PROCEDURE\s+\[arm\]\.\[usp_Merge_{t.Dataset}\]\s+@Records\s+\[arm\]\.\[{t.Dataset}_Type\]\s+READONLY\s+AS",
                SqlText.StripComments(ProcSql));
        }
    }

    [Fact]
    public void EveryRegistryTableHasExactlyOneDescriptorAndViceVersa()
    {
        var tables = GridStatusIOColumns.All.Select(t => t.Dataset).OrderBy(x => x, StringComparer.Ordinal);
        var descriptors = GridStatusIODescriptors.All.Select(d => d.Name).OrderBy(x => x, StringComparer.Ordinal);
        Assert.Equal(tables, descriptors);
        Assert.Equal(44, GridStatusIODescriptors.All.Count);
        GridStatusIODescriptors.Validate();
    }

    [Fact]
    public void SinkRejectsARowWhoseWidthDisagreesWithTheRegistry()
    {
        var table = GridStatusIOColumns.AesoLoad;
        var bad = new GridStatusIORow(new object[] { DBNull.Value });
        Assert.Throws<InvalidOperationException>(() => new ProbeSink(table).Build(new[] { bad }));
    }

    [Fact]
    public async Task BatchingSinkSplitsIntoBatchSizeChunksAndSumsTheChangedCounts()
    {
        var calls = new List<int>();
        var inner = new RecordingSink(calls);
        var sink = new GridStatusIOBatchingSink(inner, batchSize: 3);
        var rows = Enumerable.Range(0, 8).Select(_ => new GridStatusIORow(Array.Empty<object>())).ToList();

        var changed = await sink.WriteAsync(rows, CancellationToken.None);

        Assert.Equal(new[] { 3, 3, 2 }, calls);
        Assert.Equal(8, changed);
    }

    private sealed class RecordingSink : DataLoader.Core.Abstractions.ISink<GridStatusIORow>
    {
        private readonly List<int> _calls;
        public RecordingSink(List<int> calls) => _calls = calls;
        public Task<int> WriteAsync(IReadOnlyList<GridStatusIORow> rows, CancellationToken ct)
        {
            _calls.Add(rows.Count);
            return Task.FromResult(rows.Count);
        }
    }
}
