using System.Collections.Concurrent;
using System.Data;
using System.Reflection;
using DataLoader.Core.Sinks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataLoader.Core.Tests;

/// <summary>
/// <see cref="StagedScopeWriter"/>: the vendor-agnostic stage / apply / discard contract (pattern
/// P1, <c>docs/design/Gaslytics.md</c> §0, §6.3).
///
/// <para>No test opens a connection. The writer is given an EMPTY connection string, so any
/// stage, apply or discard call fails inside <c>SqlConnection.Open</c> with
/// <see cref="InvalidOperationException"/> before any network I/O. That is used on purpose: a
/// failed discard is exactly the case <see cref="StagedScopeSession.TryDiscardAsync"/> must
/// swallow, and its warning is how these tests see whether a discard was ATTEMPTED (normal
/// failures) or deliberately SKIPPED (the shrink guard keeps its stage).</para>
/// </summary>
public class StagedScopeWriterTests
{
    private sealed class CapturingLogger : ILogger
    {
        public ConcurrentQueue<(LogLevel Level, string Text)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Enqueue((logLevel, formatter(state, exception)));

        public int DiscardWarnings => Entries.Count(e => e.Level == LogLevel.Warning && e.Text.Contains("could not discard stage token"));
    }

    private static StagedScopeTable Table(StagedScopeErrorNumbers? numbers = null, string? staleParameter = "@StaleStageHours") => new()
    {
        Name = "arm.Widget",
        StageProcedure = $"arm.usp_Stage_Widget_{Guid.NewGuid():N}",   // unique: SqlWriteGate keys are process-wide
        ApplyProcedure = $"arm.usp_Apply_Widget_{Guid.NewGuid():N}",
        DiscardProcedure = "arm.usp_Discard_WidgetStage",
        TableValuedParameterType = "arm.Widget_Type",
        Columns = new[]
        {
            new StagedScopeColumn("Day", typeof(DateTime)),
            new StagedScopeColumn("Name", typeof(string)),
            new StagedScopeColumn("Value", typeof(decimal)),
            new StagedScopeColumn("Seen", typeof(DateTimeOffset))
        },
        ErrorNumbers = numbers ?? StagedScopeErrorNumbers.Default,
        StaleStageHoursParameter = staleParameter
    };

    private static StagedScopeWriter Writer(ILogger? logger = null, StagedScopeTable? table = null, StagedScopeWriterOptions? options = null) =>
        new(table ?? Table(), string.Empty, options, logger ?? NullLogger.Instance);

    private static object?[] Row(string name = "a") =>
        new object?[] { new DateTime(2026, 12, 9), name, 1.5m, new DateTimeOffset(2026, 12, 9, 0, 2, 32, TimeSpan.FromHours(-6)) };

    private static StagedScopeApplyRequest Request(bool shrinkExempt = false) => new(
        new[]
        {
            new StagedScopeParameter("@FlowDateFrom", SqlDbType.Date, new DateTime(2026, 12, 9)),
            new StagedScopeParameter("@FlowDateTo", SqlDbType.Date, null),
            new StagedScopeParameter("@DateFrequency", SqlDbType.NVarChar, "Daily", Size: 16),
            new StagedScopeParameter("@Ratio", SqlDbType.Decimal, 0.5m, Precision: 9, Scale: 6)
        },
        0.01m, shrinkExempt, "flowDate 2026-12-09.. Daily");

    private static StagedScopeApplyException ApplyFailure(StagedScopeFailureKind kind, int number) =>
        new("arm.Widget", kind, number, $"proc raised {number}", new InvalidOperationException("sql"));

    /// <summary>Makes the session look as if one stage call had been attempted, without a server.</summary>
    private static async Task AttemptOneStage(StagedScopeSession session)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.StageAsync(new[] { Row() }, CancellationToken.None));
        Assert.Equal(0, session.StagedRows);
        Assert.Equal(0, session.StageCalls);
    }

    // ---- error numbers: 51603 keeps the stage, everything else discards -------------------------

    [Theory]
    [InlineData(51600, StagedScopeFailureKind.InvalidParameters)]
    [InlineData(51601, StagedScopeFailureKind.ExpectedRowsMismatch)]
    [InlineData(51602, StagedScopeFailureKind.OutOfScope)]
    [InlineData(51603, StagedScopeFailureKind.ShrinkGuard)]
    [InlineData(51604, StagedScopeFailureKind.ApplyLockTimeout)]
    public void TheProcedureErrorNumbersMapToTheirKinds(int number, StagedScopeFailureKind kind) =>
        Assert.Equal(kind, Writer().Classify(number));

    [Theory]
    [InlineData(2627)]   // PK violation: a real SQL error, not a refusal
    [InlineData(547)]
    [InlineData(-2)]
    [InlineData(51599)]
    [InlineData(51605)]
    [InlineData(50000)]
    public void OtherErrorNumbersAreNotRefusals(int number) => Assert.Null(Writer().Classify(number));

    [Fact]
    public void AModuleCanSupplyItsOwnErrorNumbers()
    {
        var writer = Writer(table: Table(new StagedScopeErrorNumbers(InvalidParameters: 60000, ShrinkGuard: 60003)));
        Assert.Equal(StagedScopeFailureKind.InvalidParameters, writer.Classify(60000));
        Assert.Equal(StagedScopeFailureKind.ShrinkGuard, writer.Classify(60003));
        Assert.Null(writer.Classify(51603));
        Assert.Equal(StagedScopeFailureKind.OutOfScope, writer.Classify(51602));   // unchanged defaults stay
    }

    [Theory]
    [InlineData(StagedScopeFailureKind.InvalidParameters, false)]
    [InlineData(StagedScopeFailureKind.ExpectedRowsMismatch, false)]
    [InlineData(StagedScopeFailureKind.OutOfScope, false)]
    [InlineData(StagedScopeFailureKind.ShrinkGuard, true)]
    [InlineData(StagedScopeFailureKind.ApplyLockTimeout, false)]
    public void OnlyTheShrinkGuardKeepsTheStage(StagedScopeFailureKind kind, bool keeps)
    {
        var ex = ApplyFailure(kind, 51600 + (int)kind);
        Assert.Equal(keeps, ex.KeepsStage);
        Assert.Equal(keeps, StagedScopeWriter.KeepsStage(ex));
        // A module wraps the refusal in its own exception; the rule must survive the wrapping.
        Assert.Equal(keeps, StagedScopeWriter.KeepsStage(new Exception("unit failed", new Exception("apply", ex))));
    }

    [Fact]
    public void NothingElseKeepsTheStage()
    {
        Assert.False(StagedScopeWriter.KeepsStage(null));
        Assert.False(StagedScopeWriter.KeepsStage(new InvalidOperationException("x")));
        Assert.False(StagedScopeWriter.KeepsStage(new OperationCanceledException()));
    }

    [Theory]
    [InlineData(StagedScopeFailureKind.InvalidParameters, 51600)]
    [InlineData(StagedScopeFailureKind.ExpectedRowsMismatch, 51601)]
    [InlineData(StagedScopeFailureKind.OutOfScope, 51602)]
    [InlineData(StagedScopeFailureKind.ApplyLockTimeout, 51604)]
    public async Task ARefusalOtherThanTheShrinkGuardDiscardsTheStage(StagedScopeFailureKind kind, int number)
    {
        var log = new CapturingLogger();
        var session = Writer(log).BeginSession();
        await AttemptOneStage(session);

        // The discard is ATTEMPTED (and fails offline, which TryDiscardAsync must swallow).
        var discarded = await session.TryDiscardAsync(ApplyFailure(kind, number));

        Assert.False(discarded);
        Assert.Equal(1, log.DiscardWarnings);
    }

    [Fact]
    public async Task TheShrinkGuardKeepsTheStageForDiagnosis()
    {
        var log = new CapturingLogger();
        var session = Writer(log).BeginSession();
        await AttemptOneStage(session);

        var discarded = await session.TryDiscardAsync(
            new Exception("unit failed", ApplyFailure(StagedScopeFailureKind.ShrinkGuard, 51603)));

        Assert.False(discarded);
        Assert.Equal(0, log.DiscardWarnings);   // no discard was even attempted
    }

    // ---- discard: best effort, never masks the original error ------------------------------------

    [Fact]
    public async Task AFailedDiscardNeverThrowsAndNeverMasksTheOriginalError()
    {
        var log = new CapturingLogger();
        var writer = Writer(log);
        var session = writer.BeginSession();

        var original = await Record.ExceptionAsync(async () =>
        {
            try
            {
                await session.StageAsync(new[] { Row() }, CancellationToken.None);
            }
            catch (Exception ex)
            {
                await session.TryDiscardAsync(ex);   // the house pattern: discard, then rethrow
                throw;
            }
        });

        Assert.IsType<InvalidOperationException>(original);
        Assert.Contains("WriteAsync", original!.StackTrace);
        Assert.DoesNotContain("DiscardAsync", original.StackTrace);
        var warning = Assert.Single(log.Entries, e => e.Text.Contains("could not discard stage token"));
        Assert.Contains(session.LoadToken.ToString(), warning.Text);
        Assert.Contains("24 h", warning.Text);
    }

    [Fact]
    public async Task ADiscardIsAttemptedEvenIfTheFailedStageCallMayHaveCommitted()
    {
        // _stageAttempts is counted BEFORE the call: a client-side timeout can follow a server-side
        // commit, so a stage call that threw must still be discarded.
        var log = new CapturingLogger();
        var session = Writer(log).BeginSession();
        await AttemptOneStage(session);

        await session.TryDiscardAsync(new TimeoutException("client gave up"));
        Assert.Equal(1, log.DiscardWarnings);
    }

    [Fact]
    public async Task NothingIsDiscardedBeforeAnyStageAttempt()
    {
        var log = new CapturingLogger();
        var session = Writer(log).BeginSession();

        Assert.False(await session.TryDiscardAsync(new InvalidOperationException("read failed on page 1")));
        Assert.Equal(0, log.DiscardWarnings);
    }

    // ---- staging pages ---------------------------------------------------------------------------

    [Fact]
    public async Task AnEmptyPageIsNotACall()
    {
        var session = Writer().BeginSession();
        Assert.Equal(0, await session.StageAsync(Array.Empty<object?[]>(), CancellationToken.None));
        Assert.Equal(0, session.StageCalls);
        Assert.Equal(0, session.StagedRows);
    }

    [Fact]
    public void EachSessionHasItsOwnToken()
    {
        var writer = Writer();
        var a = writer.BeginSession();
        var b = writer.BeginSession();
        Assert.NotEqual(Guid.Empty, a.LoadToken);
        Assert.NotEqual(a.LoadToken, b.LoadToken);
        Assert.False(a.Applied);
    }

    /// <summary>
    /// The stage command (built through <see cref="SqlSinkBase{TRow}"/>, so it carries
    /// <c>@Records</c> there) adds the session's token and the sweep horizon. Reached by reflection:
    /// the sink is a private nested class, and building the command opens nothing.
    /// </summary>
    [Fact]
    public void TheStageCommandCarriesTheTokenAndTheSweepHorizon()
    {
        var table = Table();
        var writer = Writer(table: table, options: new StagedScopeWriterOptions { StaleStageHours = 0, StageCommandTimeoutSeconds = 123 });
        var token = Guid.NewGuid();

        using var cmd = StageCommand(writer, token);

        Assert.Equal(table.StageProcedure, cmd.CommandText);
        Assert.Equal(CommandType.StoredProcedure, cmd.CommandType);
        Assert.Equal(123, cmd.CommandTimeout);
        Assert.Equal(token, cmd.Parameters["@LoadToken"].Value);
        Assert.Equal(SqlDbType.UniqueIdentifier, cmd.Parameters["@LoadToken"].SqlDbType);
        Assert.Equal(1, cmd.Parameters["@StaleStageHours"].Value);   // clamped to at least 1 hour

        using var noSweep = StageCommand(Writer(table: Table(staleParameter: null)), token);
        Assert.False(noSweep.Parameters.Contains("@StaleStageHours"));
    }

    private static SqlCommand StageCommand(StagedScopeWriter writer, Guid token)
    {
        var sinkType = typeof(StagedScopeWriter).GetNestedType("StageSink", BindingFlags.NonPublic)
                       ?? throw new MissingMemberException("StagedScopeWriter.StageSink");
        var sink = Activator.CreateInstance(sinkType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
            new object[] { writer, token, NullLogger.Instance }, null)!;
        var create = sinkType.GetMethod("CreateCommand", BindingFlags.Instance | BindingFlags.NonPublic)
                     ?? throw new MissingMethodException("StageSink.CreateCommand");
        return (SqlCommand)create.Invoke(sink, new object[] { new SqlConnection() })!;
    }

    [Fact]
    public void TheDataTableFollowsTheColumnsInOrderWithTheirTypesAndNullsAsDbNull()
    {
        var writer = Writer();
        using var table = writer.BuildDataTable(new[] { Row("a"), new object?[] { new DateTime(2026, 12, 10), null, null, null } });

        Assert.Equal(new[] { "Day", "Name", "Value", "Seen" }, table.Columns.Cast<DataColumn>().Select(c => c.ColumnName));
        Assert.Equal(new[] { typeof(DateTime), typeof(string), typeof(decimal), typeof(DateTimeOffset) },
            table.Columns.Cast<DataColumn>().Select(c => c.DataType));
        Assert.Equal(2, table.Rows.Count);
        Assert.Equal(1.5m, table.Rows[0]["Value"]);
        Assert.Equal(DBNull.Value, table.Rows[1]["Name"]);
        Assert.Equal(DBNull.Value, table.Rows[1]["Seen"]);
    }

    [Fact]
    public void ARowOfTheWrongWidthIsRejectedBeforeItReachesTheServer()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Writer().BuildDataTable(new[] { new object?[] { 1, 2 } }));
        Assert.Contains("arm.Widget_Type declares 4 column(s)", ex.Message);
    }

    // ---- the apply -------------------------------------------------------------------------------

    [Fact]
    public void TheApplyCommandCarriesTokenScopeExpectedRowsFractionAndExemption()
    {
        var table = Table();
        var writer = Writer(table: table, options: new StagedScopeWriterOptions { ApplyCommandTimeoutSeconds = 777 });
        var token = Guid.NewGuid();

        using var cmd = writer.CreateApplyCommand(new SqlConnection(), token, 104_572, Request(shrinkExempt: true));
        var p = cmd.Parameters;

        Assert.Equal(table.ApplyProcedure, cmd.CommandText);
        Assert.Equal(CommandType.StoredProcedure, cmd.CommandType);
        Assert.Equal(777, cmd.CommandTimeout);

        Assert.Equal(new[] { "@LoadToken", "@FlowDateFrom", "@FlowDateTo", "@DateFrequency", "@Ratio", "@ExpectedRows", "@MaxDeleteFraction", "@ShrinkExempt" },
            p.Cast<SqlParameter>().Select(x => x.ParameterName));

        Assert.Equal(token, p["@LoadToken"].Value);
        Assert.Equal(new DateTime(2026, 12, 9), p["@FlowDateFrom"].Value);
        Assert.Equal(DBNull.Value, p["@FlowDateTo"].Value);                     // NULL = open-ended
        Assert.Equal(16, p["@DateFrequency"].Size);
        Assert.Equal(SqlDbType.NVarChar, p["@DateFrequency"].SqlDbType);
        Assert.Equal((byte)9, p["@Ratio"].Precision);
        Assert.Equal((byte)6, p["@Ratio"].Scale);
        Assert.Equal(104_572, p["@ExpectedRows"].Value);
        Assert.Equal(SqlDbType.Decimal, p["@MaxDeleteFraction"].SqlDbType);
        Assert.Equal((byte)9, p["@MaxDeleteFraction"].Precision);
        Assert.Equal((byte)6, p["@MaxDeleteFraction"].Scale);
        Assert.Equal(0.01m, p["@MaxDeleteFraction"].Value);
        Assert.Equal(true, p["@ShrinkExempt"].Value);
        Assert.Equal(SqlDbType.Bit, p["@ShrinkExempt"].SqlDbType);
    }

    [Fact]
    public async Task AFailedApplyDoesNotUseUpTheSessionAndStillDiscards()
    {
        var log = new CapturingLogger();
        var session = Writer(log).BeginSession();
        await AttemptOneStage(session);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => session.ApplyAsync(Request(), CancellationToken.None));
        Assert.False(session.Applied);

        await session.TryDiscardAsync(ex);
        Assert.Equal(1, log.DiscardWarnings);
    }

    /// <summary>
    /// ONE apply per session (P1): once a session has applied, it takes no more rows, refuses a
    /// second apply, and is never discarded (its stage rows belong to a committed apply). A real
    /// apply needs a server, so the committed state is set by reflection.
    /// </summary>
    [Fact]
    public async Task AnAppliedSessionTakesNoMoreRowsNoSecondApplyAndIsNeverDiscarded()
    {
        var log = new CapturingLogger();
        var session = Writer(log).BeginSession();
        await AttemptOneStage(session);
        typeof(StagedScopeSession).GetProperty(nameof(StagedScopeSession.Applied))!.SetValue(session, true);

        var stage = await Assert.ThrowsAsync<InvalidOperationException>(() => session.StageAsync(new[] { Row() }, CancellationToken.None));
        Assert.Contains("already been applied", stage.Message);

        var apply = await Assert.ThrowsAsync<InvalidOperationException>(() => session.ApplyAsync(Request(), CancellationToken.None));
        Assert.Contains("already applied", apply.Message);

        Assert.False(await session.TryDiscardAsync(new Exception("later failure")));
        Assert.Equal(0, log.DiscardWarnings);
    }

    [Fact]
    public void ApplyResultCountsOnlyChanges()
    {
        Assert.Equal(0, new StagedScopeApplyResult(0, 0, 0).Changed);
        Assert.Equal(17, new StagedScopeApplyResult(10, 6, 1).Changed);
    }

    // ---- definition validation and defaults ------------------------------------------------------

    [Fact]
    public void AnUnusableTableDefinitionIsRejectedAtConstruction()
    {
        StagedScopeTable With(Action<List<StagedScopeColumn>>? columns = null, string apply = "arm.usp_Apply_X")
        {
            var list = new List<StagedScopeColumn> { new("A", typeof(int)), new("B", typeof(string)) };
            columns?.Invoke(list);
            return new StagedScopeTable
            {
                Name = "arm.X", StageProcedure = "arm.usp_Stage_X", ApplyProcedure = apply,
                DiscardProcedure = "arm.usp_Discard_XStage", TableValuedParameterType = "arm.X_Type", Columns = list
            };
        }

        Assert.Throws<InvalidOperationException>(() => Writer(table: With(apply: " ")));
        Assert.Throws<InvalidOperationException>(() => Writer(table: With(c => c.Clear())));
        Assert.Throws<InvalidOperationException>(() => Writer(table: With(c => c.Add(new("a", typeof(int))))));   // case-insensitive duplicate
        Assert.Throws<InvalidOperationException>(() => Writer(table: With(c => c.Add(new("", typeof(int))))));
        Assert.Throws<ArgumentNullException>(() => new StagedScopeWriter(null!, string.Empty, null, NullLogger.Instance));
        _ = Writer(table: With());
    }

    // ---- the seam: IStagedScopeWriter / IStagedScopeSession / IStagedScopeWriterFactory -------------

    private sealed class CapturingLoggerFactory : ILoggerFactory
    {
        public Dictionary<string, CapturingLogger> Loggers { get; } = new();
        public ILogger CreateLogger(string categoryName) =>
            Loggers.TryGetValue(categoryName, out var l) ? l : Loggers[categoryName] = new CapturingLogger();
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
    }

    [Fact]
    public void TheProductionFactoryBuildsAStagedScopeWriterWithTheGivenTableAndOptions()
    {
        var table = Table();
        var options = new StagedScopeWriterOptions { ApplyCommandTimeoutSeconds = 901 };

        IStagedScopeWriterFactory factory = new StagedScopeWriterFactory(new CapturingLoggerFactory());
        var writer = factory.Create(table, string.Empty, options);

        var concrete = Assert.IsType<StagedScopeWriter>(writer);
        Assert.Same(table, writer.Table);
        Assert.Same(options, concrete.Options);
        Assert.Throws<InvalidOperationException>(() => factory.Create(new StagedScopeTable
        {
            Name = "arm.Bad", StageProcedure = "s", ApplyProcedure = "a", DiscardProcedure = "d",
            TableValuedParameterType = "t", Columns = Array.Empty<StagedScopeColumn>()
        }, string.Empty, null));
    }

    /// <summary>Through the interfaces the contract is the same: fresh token per session, shrink guard kept, others discarded, logged under the table.</summary>
    [Fact]
    public async Task TheInterfacesCarryTheSameSessionContract()
    {
        var loggers = new CapturingLoggerFactory();
        IStagedScopeWriter writer = new StagedScopeWriterFactory(loggers).Create(Table(), string.Empty, null);

        var a = writer.BeginSession();
        var b = writer.BeginSession();
        Assert.IsType<StagedScopeSession>(a);
        Assert.NotEqual(a.LoadToken, b.LoadToken);
        Assert.Equal(0, await a.StageAsync(Array.Empty<object?[]>(), CancellationToken.None));

        await Assert.ThrowsAsync<InvalidOperationException>(() => a.StageAsync(new[] { Row() }, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => b.StageAsync(new[] { Row() }, CancellationToken.None));

        Assert.False(await a.TryDiscardAsync(ApplyFailure(StagedScopeFailureKind.ShrinkGuard, 51603)));
        Assert.False(await b.TryDiscardAsync(ApplyFailure(StagedScopeFailureKind.OutOfScope, 51602)));

        var log = Assert.Single(loggers.Loggers, l => l.Key == "StagedScopeWriter.arm.Widget").Value;
        Assert.Equal(1, log.DiscardWarnings);   // b was attempted; a (shrink guard) was not
        Assert.Contains(b.LoadToken.ToString(), log.Entries.Single().Text);
    }

    [Fact]
    public void OptionDefaultsMatchTheDesign()
    {
        var o = new StagedScopeWriterOptions();
        Assert.Equal(24, o.StaleStageHours);
        Assert.Equal(300, o.StageCommandTimeoutSeconds);
        Assert.Equal(600, o.ApplyCommandTimeoutSeconds);
        Assert.Equal(60, o.DiscardCommandTimeoutSeconds);
        Assert.Equal(o.ApplyCommandTimeoutSeconds, Writer().Options.ApplyCommandTimeoutSeconds);
        Assert.Equal("@LoadToken", StagedScopeWriter.LoadTokenParameter);
    }
}
