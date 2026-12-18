using System.Data;
using DataLoader.Core.Concurrency;
using DataLoader.Core.Resilience;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace DataLoader.Core.Sinks;

/// <summary>One column of a staged-scope TVP: its name and CLR type, in TVP order.</summary>
public sealed record StagedScopeColumn(string Name, Type ClrType);

/// <summary>
/// The error numbers a staged-scope apply procedure raises (the P1 contract, first shipped by
/// <c>sql/Gaslytics/003</c>). A module whose procedures use other numbers passes its own.
/// </summary>
public sealed record StagedScopeErrorNumbers(
    int InvalidParameters = 51600,
    int ExpectedRowsMismatch = 51601,
    int OutOfScope = 51602,
    int ShrinkGuard = 51603,
    int ApplyLockTimeout = 51604)
{
    public static StagedScopeErrorNumbers Default { get; } = new();
}

/// <summary>
/// The SQL side of one staged-scope table: its stage, apply and discard procedures and the TVP
/// they take. Everything here is a name; nothing is vendor-specific.
///
/// <para>The procedure contract (P1, <c>docs/design/Gaslytics.md</c> §0, §6.3, §7.4):</para>
/// <list type="bullet">
///   <item><c>Stage @LoadToken UNIQUEIDENTIFIER, @Records &lt;TVP&gt; READONLY[, @StaleStageHours INT]</c>
///     inserts one batch under the token and returns one row whose first column is the staged
///     row count.</item>
///   <item><c>Apply @LoadToken, &lt;scope parameters&gt;, @ExpectedRows INT, @MaxDeleteFraction DECIMAL(9,6),
///     @ShrinkExempt BIT</c> makes the scope's live rows equal the token's staged rows in ONE
///     transaction and returns one row <c>Inserted, Updated, Tombstoned</c>. It raises the
///     numbers in <see cref="StagedScopeErrorNumbers"/>.</item>
///   <item><c>Discard @LoadToken</c> deletes the token's stage rows.</item>
/// </list>
/// </summary>
public sealed class StagedScopeTable
{
    /// <summary>The target table, for messages only (e.g. <c>arm.PipelineFlows</c>).</summary>
    public required string Name { get; init; }

    public required string StageProcedure { get; init; }
    public required string ApplyProcedure { get; init; }
    public required string DiscardProcedure { get; init; }
    public required string TableValuedParameterType { get; init; }

    /// <summary>
    /// The TVP columns in TVP order. A TVP binds BY POSITION, so this order IS the contract:
    /// name, order and type must match the <c>CREATE TYPE</c> exactly.
    /// </summary>
    public required IReadOnlyList<StagedScopeColumn> Columns { get; init; }

    public StagedScopeErrorNumbers ErrorNumbers { get; init; } = StagedScopeErrorNumbers.Default;

    /// <summary>
    /// The stage procedure's optional stale-sweep parameter; null when the procedure has none.
    /// </summary>
    public string? StaleStageHoursParameter { get; init; } = "@StaleStageHours";

    /// <summary>Throws if the definition cannot work (empty or duplicate names, no columns).</summary>
    public void Validate()
    {
        foreach (var (value, what) in new[]
                 {
                     (Name, nameof(Name)), (StageProcedure, nameof(StageProcedure)),
                     (ApplyProcedure, nameof(ApplyProcedure)), (DiscardProcedure, nameof(DiscardProcedure)),
                     (TableValuedParameterType, nameof(TableValuedParameterType))
                 })
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException($"StagedScopeTable: {what} is required.");

        if (Columns is null || Columns.Count == 0)
            throw new InvalidOperationException($"StagedScopeTable {Name}: no columns.");

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in Columns)
        {
            if (string.IsNullOrWhiteSpace(column.Name) || column.ClrType is null)
                throw new InvalidOperationException($"StagedScopeTable {Name}: a column has no name or type.");
            if (!names.Add(column.Name))
                throw new InvalidOperationException($"StagedScopeTable {Name}: duplicate column '{column.Name}'.");
        }
    }
}

/// <summary>Timeouts and the stale-sweep horizon for a <see cref="StagedScopeWriter"/>.</summary>
public sealed class StagedScopeWriterOptions
{
    /// <summary>Passed to the stage procedure: stage rows older than this are swept.</summary>
    public int StaleStageHours { get; init; } = 24;

    /// <summary>One stage call (one page, at most ~10,000 rows).</summary>
    public int StageCommandTimeoutSeconds { get; init; } = 300;

    /// <summary>
    /// One apply: a whole scope in one transaction (~105k rows for a pipeline-flows day). Keep it
    /// below the owning loader's <c>WorkUnitTimeoutSeconds</c>, which otherwise wins.
    /// </summary>
    public int ApplyCommandTimeoutSeconds { get; init; } = 600;

    public int DiscardCommandTimeoutSeconds { get; init; } = 60;
}

/// <summary>One scope parameter of the apply procedure (for example <c>@FlowDateFrom DATE</c>).</summary>
public sealed record StagedScopeParameter(
    string Name, SqlDbType Type, object? Value, int Size = 0, byte Precision = 0, byte Scale = 0);

/// <summary>What one apply call covers, beyond the token and the expected row count.</summary>
/// <param name="ScopeParameters">The procedure's scope parameters, in any order (bound by name).</param>
/// <param name="MaxDeleteFraction">Shrink guard: the largest fraction of live keys one apply may tombstone.</param>
/// <param name="ShrinkExempt">True only for scopes whose rows legitimately come and go wholesale.</param>
/// <param name="ScopeDescription">Human text for messages, e.g. <c>flowDate 2026-12-09 Daily</c>.</param>
public sealed record StagedScopeApplyRequest(
    IReadOnlyList<StagedScopeParameter> ScopeParameters,
    decimal MaxDeleteFraction,
    bool ShrinkExempt,
    string ScopeDescription);

/// <summary>What an apply changed. Only CHANGES are counted, so a healthy re-read reports 0, 0, 0.</summary>
public readonly record struct StagedScopeApplyResult(int Inserted, int Updated, int Tombstoned)
{
    public int Changed => Inserted + Updated + Tombstoned;
}

/// <summary>Why an apply refused, mapped from the procedure's error number.</summary>
public enum StagedScopeFailureKind
{
    InvalidParameters,
    ExpectedRowsMismatch,
    OutOfScope,

    /// <summary>The shrink guard tripped: nothing changed and the stage is KEPT for diagnosis.</summary>
    ShrinkGuard,

    ApplyLockTimeout
}

/// <summary>
/// An apply the procedure refused. Nothing changed in the target. <see cref="KeepsStage"/> says
/// whether the caller must leave the token's stage rows in place (the shrink guard) or discard
/// them (everything else).
/// </summary>
public sealed class StagedScopeApplyException : Exception
{
    public StagedScopeApplyException(
        string tableName, StagedScopeFailureKind kind, int sqlErrorNumber, string message, Exception inner)
        : base(message, inner)
    {
        TableName = tableName;
        Kind = kind;
        SqlErrorNumber = sqlErrorNumber;
    }

    public string TableName { get; }
    public StagedScopeFailureKind Kind { get; }
    public int SqlErrorNumber { get; }

    /// <summary>True only for <see cref="StagedScopeFailureKind.ShrinkGuard"/>.</summary>
    public bool KeepsStage => Kind == StagedScopeFailureKind.ShrinkGuard;
}

/// <summary>
/// The seam a reader depends on instead of <see cref="StagedScopeWriter"/>, so a module's page loop
/// (multi-page reconciliation, restarts, discards) can be tested without a database.
/// <see cref="StagedScopeWriter"/> is the only production implementation.
/// </summary>
public interface IStagedScopeWriter
{
    StagedScopeTable Table { get; }

    /// <summary>Starts a new stage slice under a fresh <c>LoadToken</c>.</summary>
    IStagedScopeSession BeginSession();
}

/// <summary>One unit's stage slice: stage per page, apply once, discard on failure (see <see cref="StagedScopeSession"/>).</summary>
public interface IStagedScopeSession
{
    Guid LoadToken { get; }

    /// <summary>Rows the stage procedure confirmed for this token so far.</summary>
    int StagedRows { get; }

    /// <summary>Stage calls that succeeded (pages).</summary>
    int StageCalls { get; }

    /// <summary>True once an apply has committed; the session takes no further rows.</summary>
    bool Applied { get; }

    /// <summary>Stages one batch; throws if the procedure confirms a different count.</summary>
    Task<int> StageAsync(IReadOnlyList<object?[]> rows, CancellationToken ct);

    /// <summary>Applies the staged rows to the scope once; throws <see cref="StagedScopeApplyException"/> on a refusal.</summary>
    Task<StagedScopeApplyResult> ApplyAsync(StagedScopeApplyRequest request, CancellationToken ct);

    /// <summary>Deletes this token's stage rows.</summary>
    Task<int> DiscardAsync(CancellationToken ct);

    /// <summary>Best-effort discard after a failure; keeps a shrink-guard stage; never throws.</summary>
    Task<bool> TryDiscardAsync(Exception? cause);
}

/// <summary>
/// Creates <see cref="IStagedScopeWriter"/>s, so modules get their writers through DI and a test can
/// substitute them. Register once with <c>TryAddSingleton</c>; every staged-scope module shares it.
/// </summary>
public interface IStagedScopeWriterFactory
{
    IStagedScopeWriter Create(StagedScopeTable table, string connectionString, StagedScopeWriterOptions? options);
}

/// <summary>The production factory: a <see cref="StagedScopeWriter"/> logging under the table's name.</summary>
public sealed class StagedScopeWriterFactory : IStagedScopeWriterFactory
{
    private readonly ILoggerFactory _loggers;

    public StagedScopeWriterFactory(ILoggerFactory loggers) => _loggers = loggers;

    public IStagedScopeWriter Create(StagedScopeTable table, string connectionString, StagedScopeWriterOptions? options) =>
        new StagedScopeWriter(table, connectionString, options, _loggers.CreateLogger($"StagedScopeWriter.{table.Name}"));
}

/// <summary>
/// The vendor-agnostic write path for the <b>staged scope mirror</b> (pattern P1,
/// <c>docs/design/Gaslytics.md</c> §0): a work unit streams its rows page by page into its own
/// slice of a stage table, identified by a <c>LoadToken</c>, and only after the whole read is
/// verified does ONE apply make the scope's live rows equal the staged rows (insert new keys,
/// update changed ones, tombstone keys the source no longer serves).
///
/// <para><b>Why one apply per unit.</b> A "replace this scope" write split across two calls
/// lets the second delete the first's rows (the NUCORE lesson). Here the split cannot happen:
/// pages only ever STAGE, and the single apply sees the whole scope. A truncated or failed read
/// never deletes anything, because the apply never runs; memory stays bounded at one page.</para>
///
/// <para><b>Concurrency.</b> Stage calls go through <see cref="SqlSinkBase{TRow}"/>, so they take
/// <see cref="SqlWriteGate"/> on the stage procedure. Applies take the same process-local gate on
/// the apply procedure, so units of one loader apply one at a time in-process (the procedure's
/// own applock serialises across processes). Distinct tables proceed in parallel.</para>
///
/// <para><b>Usage.</b> <see cref="BeginSession"/> per unit (or per restart of a unit) →
/// <see cref="StagedScopeSession.StageAsync"/> per page → <see cref="StagedScopeSession.ApplyAsync"/>
/// once. On any failure call <see cref="StagedScopeSession.TryDiscardAsync"/> with the exception:
/// it leaves a shrink-guard stage in place and discards everything else.</para>
/// </summary>
public sealed class StagedScopeWriter : IStagedScopeWriter
{
    /// <summary>P1 parameter names, shared by every staged-scope procedure.</summary>
    public const string LoadTokenParameter = "@LoadToken";
    public const string ExpectedRowsParameter = "@ExpectedRows";
    public const string MaxDeleteFractionParameter = "@MaxDeleteFraction";
    public const string ShrinkExemptParameter = "@ShrinkExempt";

    private readonly string _connectionString;
    private readonly StagedScopeWriterOptions _options;
    private readonly ILogger _logger;

    public StagedScopeWriter(
        StagedScopeTable table, string connectionString, StagedScopeWriterOptions? options, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(table);
        table.Validate();
        Table = table;
        _connectionString = connectionString ?? string.Empty;
        _options = options ?? new StagedScopeWriterOptions();
        _logger = logger;
    }

    public StagedScopeTable Table { get; }

    public StagedScopeWriterOptions Options => _options;

    /// <summary>Starts a new stage slice under a fresh <c>LoadToken</c>.</summary>
    public StagedScopeSession BeginSession() => new(this, Guid.NewGuid());

    IStagedScopeSession IStagedScopeWriter.BeginSession() => BeginSession();

    /// <summary>
    /// True when <paramref name="failure"/> (or an exception it wraps) is a shrink-guard refusal,
    /// whose stage rows must be KEPT for diagnosis.
    /// </summary>
    public static bool KeepsStage(Exception? failure)
    {
        for (var e = failure; e is not null; e = e.InnerException)
            if (e is StagedScopeApplyException { KeepsStage: true })
                return true;
        return false;
    }

    /// <summary>
    /// The TVP <see cref="DataTable"/> for one batch: columns in <see cref="StagedScopeTable.Columns"/>
    /// order with their CLR types; null becomes <see cref="DBNull"/>. Public so a contract test can
    /// compare it with the <c>CREATE TYPE</c> without a server.
    /// </summary>
    public DataTable BuildDataTable(IReadOnlyList<object?[]> rows)
    {
        var columns = Table.Columns;
        var table = new DataTable();
        foreach (var column in columns)
            table.Columns.Add(column.Name, column.ClrType);

        foreach (var row in rows)
        {
            if (row.Length != columns.Count)
                throw new InvalidOperationException(
                    $"{Table.Name}: a staged row has {row.Length} value(s) but the TVP " +
                    $"{Table.TableValuedParameterType} declares {columns.Count} column(s).");

            var values = new object[row.Length];
            for (var i = 0; i < row.Length; i++)
                values[i] = row[i] ?? DBNull.Value;
            table.Rows.Add(values);
        }

        return table;
    }

    /// <summary>
    /// The apply command, without opening a connection (a test seam, like
    /// <see cref="SqlSinkBase{TRow}"/>'s <c>CreateCommand</c>).
    /// </summary>
    public SqlCommand CreateApplyCommand(
        SqlConnection connection, Guid loadToken, int expectedRows, StagedScopeApplyRequest request)
    {
        var cmd = new SqlCommand(Table.ApplyProcedure, connection)
        {
            CommandType = CommandType.StoredProcedure,
            CommandTimeout = _options.ApplyCommandTimeoutSeconds
        };

        cmd.Parameters.Add(LoadTokenParameter, SqlDbType.UniqueIdentifier).Value = loadToken;

        foreach (var p in request.ScopeParameters)
        {
            var parameter = cmd.Parameters.Add(p.Name, p.Type);
            if (p.Size > 0) parameter.Size = p.Size;
            if (p.Precision > 0) { parameter.Precision = p.Precision; parameter.Scale = p.Scale; }
            parameter.Value = p.Value ?? DBNull.Value;
        }

        cmd.Parameters.Add(ExpectedRowsParameter, SqlDbType.Int).Value = expectedRows;

        var fraction = cmd.Parameters.Add(MaxDeleteFractionParameter, SqlDbType.Decimal);
        fraction.Precision = 9;
        fraction.Scale = 6;
        fraction.Value = request.MaxDeleteFraction;

        cmd.Parameters.Add(ShrinkExemptParameter, SqlDbType.Bit).Value = request.ShrinkExempt;
        return cmd;
    }

    internal async Task<int> StageAsync(Guid loadToken, IReadOnlyList<object?[]> rows, CancellationToken ct)
    {
        var sink = new StageSink(this, loadToken, _logger);
        return await sink.WriteAsync(rows, ct).ConfigureAwait(false);
    }

    internal async Task<StagedScopeApplyResult> ApplyAsync(
        Guid loadToken, int expectedRows, StagedScopeApplyRequest request, CancellationToken ct)
    {
        // In-process serialisation on the apply procedure (the procedure's applock covers other
        // processes). Waiting here rather than in SQL keeps the 120 s SQL lock timeout for the
        // cross-process case it exists for.
        var key = SqlWriteGate.KeyFor(_connectionString, Table.ApplyProcedure);
        using var gate = await SqlWriteGate.AcquireAsync(key, ct).ConfigureAwait(false);

        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenWithRetryAsync(ct).ConfigureAwait(false);
        await using var cmd = CreateApplyCommand(conn, loadToken, expectedRows, request);

        try
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                throw new InvalidOperationException(
                    $"{Table.ApplyProcedure} ({request.ScopeDescription}) returned no result row; " +
                    "expected Inserted, Updated, Tombstoned.");

            return new StagedScopeApplyResult(
                ReadInt(reader, "Inserted"), ReadInt(reader, "Updated"), ReadInt(reader, "Tombstoned"));
        }
        catch (SqlException ex) when (Classify(ex.Number) is { } kind)
        {
            throw new StagedScopeApplyException(Table.Name, kind, ex.Number, ex.Message, ex);
        }
    }

    internal async Task<int> DiscardAsync(Guid loadToken, CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenWithRetryAsync(ct).ConfigureAwait(false);
        await using var cmd = new SqlCommand(Table.DiscardProcedure, conn)
        {
            CommandType = CommandType.StoredProcedure,
            CommandTimeout = _options.DiscardCommandTimeoutSeconds
        };
        cmd.Parameters.Add(LoadTokenParameter, SqlDbType.UniqueIdentifier).Value = loadToken;

        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is int n ? n : 0;
    }

    internal ILogger Logger => _logger;

    /// <summary>Maps a procedure error number to its failure kind; null for any other error.</summary>
    public StagedScopeFailureKind? Classify(int sqlErrorNumber)
    {
        var n = Table.ErrorNumbers;
        if (sqlErrorNumber == n.InvalidParameters) return StagedScopeFailureKind.InvalidParameters;
        if (sqlErrorNumber == n.ExpectedRowsMismatch) return StagedScopeFailureKind.ExpectedRowsMismatch;
        if (sqlErrorNumber == n.OutOfScope) return StagedScopeFailureKind.OutOfScope;
        if (sqlErrorNumber == n.ShrinkGuard) return StagedScopeFailureKind.ShrinkGuard;
        if (sqlErrorNumber == n.ApplyLockTimeout) return StagedScopeFailureKind.ApplyLockTimeout;
        return null;
    }

    private static int ReadInt(SqlDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? 0 : Convert.ToInt32(reader.GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Stage calls ride <see cref="SqlSinkBase{TRow}"/>: its write gate, connection retry, TVP
    /// binding (<c>@Records</c>) and command timeout. This adds only the token and the sweep horizon.
    /// </summary>
    private sealed class StageSink : SqlSinkBase<object?[]>
    {
        private readonly StagedScopeWriter _owner;
        private readonly Guid _token;

        public StageSink(StagedScopeWriter owner, Guid token, ILogger logger) : base(logger)
        {
            _owner = owner;
            _token = token;
        }

        protected override string GetConnectionString() => _owner._connectionString;
        protected override string StoredProcedureName => _owner.Table.StageProcedure;
        protected override string TableValuedParameterType => _owner.Table.TableValuedParameterType;
        protected override int CommandTimeoutSeconds => _owner._options.StageCommandTimeoutSeconds;
        protected override DataTable BuildTable(IReadOnlyList<object?[]> rows) => _owner.BuildDataTable(rows);

        protected override SqlCommand CreateCommand(SqlConnection connection)
        {
            var cmd = base.CreateCommand(connection);
            cmd.Parameters.Add(LoadTokenParameter, SqlDbType.UniqueIdentifier).Value = _token;
            if (!string.IsNullOrWhiteSpace(_owner.Table.StaleStageHoursParameter))
                cmd.Parameters.Add(_owner.Table.StaleStageHoursParameter, SqlDbType.Int).Value =
                    Math.Max(1, _owner._options.StaleStageHours);
            return cmd;
        }
    }
}

/// <summary>
/// One unit's stage slice: a <c>LoadToken</c>, the rows staged under it, and at most one apply.
/// Not thread-safe; a unit stages its pages in sequence.
/// </summary>
public sealed class StagedScopeSession : IStagedScopeSession
{
    private readonly StagedScopeWriter _writer;
    private int _stageAttempts;

    internal StagedScopeSession(StagedScopeWriter writer, Guid loadToken)
    {
        _writer = writer;
        LoadToken = loadToken;
    }

    public Guid LoadToken { get; }

    /// <summary>Rows the stage procedure confirmed for this token so far.</summary>
    public int StagedRows { get; private set; }

    /// <summary>Stage calls made (pages).</summary>
    public int StageCalls { get; private set; }

    /// <summary>True once an apply has committed; the session takes no further rows.</summary>
    public bool Applied { get; private set; }

    /// <summary>
    /// Stages one batch. The procedure's own count must equal the batch size, or this throws:
    /// a stage that silently dropped rows would otherwise surface only as a 51601 at apply time.
    /// </summary>
    public async Task<int> StageAsync(IReadOnlyList<object?[]> rows, CancellationToken ct)
    {
        if (Applied)
            throw new InvalidOperationException(
                $"{_writer.Table.Name}: token {LoadToken} has already been applied; it takes no more rows.");
        if (rows.Count == 0) return 0;

        // Counted BEFORE the call: a client-side timeout can follow a server-side commit, and the
        // discard on failure must still run for that token.
        _stageAttempts++;
        var staged = await _writer.StageAsync(LoadToken, rows, ct).ConfigureAwait(false);
        if (staged != rows.Count)
            throw new InvalidOperationException(
                $"{_writer.Table.StageProcedure} reported {staged} row(s) staged for a batch of {rows.Count} " +
                $"(token {LoadToken}).");

        StagedRows += staged;
        StageCalls++;
        return staged;
    }

    /// <summary>
    /// Applies the token's staged rows to the scope in ONE transaction, with
    /// <c>@ExpectedRows</c> = <see cref="StagedRows"/>. Throws
    /// <see cref="StagedScopeApplyException"/> when the procedure refuses (nothing changed).
    /// </summary>
    public async Task<StagedScopeApplyResult> ApplyAsync(StagedScopeApplyRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Applied)
            throw new InvalidOperationException($"{_writer.Table.Name}: token {LoadToken} was already applied.");

        var result = await _writer.ApplyAsync(LoadToken, StagedRows, request, ct).ConfigureAwait(false);
        Applied = true;
        return result;
    }

    /// <summary>Deletes this token's stage rows. Returns the number deleted.</summary>
    public Task<int> DiscardAsync(CancellationToken ct) => _writer.DiscardAsync(LoadToken, ct);

    /// <summary>
    /// Best-effort cleanup after a failure: discards the stage unless <paramref name="cause"/> is a
    /// shrink-guard refusal (whose stage is kept for diagnosis), or the session already applied.
    /// Never throws; uses no caller token, so it still runs when the unit was cancelled. Stale
    /// tokens are swept by the stage procedure anyway, so a failed discard costs nothing lasting.
    /// </summary>
    public async Task<bool> TryDiscardAsync(Exception? cause)
    {
        if (Applied || _stageAttempts == 0 || StagedScopeWriter.KeepsStage(cause)) return false;

        try
        {
            await DiscardAsync(CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            _writer.Logger.LogWarning(
                "{Table}: could not discard stage token {Token} ({Error}); the stage procedure sweeps it " +
                "after {Hours} h", _writer.Table.Name, LoadToken, ex.Message, _writer.Options.StaleStageHours);
            return false;
        }
    }
}
