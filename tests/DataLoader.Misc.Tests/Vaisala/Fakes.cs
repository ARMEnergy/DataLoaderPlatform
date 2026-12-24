using System.Collections.Concurrent;
using DataLoader.Core.Abstractions;
using DataLoader.Core.Configuration;
using Microsoft.Extensions.Logging;

namespace DataLoader.Misc.Tests.Vaisala;

// =============================================================================
// Test doubles. No network, no database: the vendor (FakeVaisalaServer), the
// core.Param store, core.LoadLog, the SQL sink and ILogger are in-memory fakes,
// so every test is offline and nothing touches ARMH-OPSDB01.
// =============================================================================

/// <summary>Captures every log line (level + rendered message + structured values + exception) across categories.</summary>
internal sealed class CapturingLoggerFactory : ILoggerFactory
{
    public sealed record Entry(string Category, LogLevel Level, string Message, string? Exception);

    public ConcurrentQueue<Entry> Entries { get; } = new();

    public IEnumerable<Entry> OfLevel(LogLevel level) => Entries.Where(e => e.Level == level);

    public IEnumerable<string> AllText() => Entries.SelectMany(e => new[] { e.Category, e.Message, e.Exception ?? string.Empty });

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(this, categoryName);
    public void AddProvider(ILoggerProvider provider) { }
    public void Dispose() { }

    private sealed class CapturingLogger : ILogger
    {
        private readonly CapturingLoggerFactory _owner;
        private readonly string _category;

        public CapturingLogger(CapturingLoggerFactory owner, string category)
        {
            _owner = owner;
            _category = category;
        }

        IDisposable? ILogger.BeginScope<TState>(TState state) => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var structured = state is IEnumerable<KeyValuePair<string, object?>> kvs
                ? string.Join(" ", kvs.Select(kv => $"{kv.Key}={kv.Value}"))
                : string.Empty;
            _owner.Entries.Enqueue(new Entry(_category, logLevel, formatter(state, exception) + " || " + structured, exception?.ToString()));
        }
    }
}

/// <summary>Scripted core.Param store. Records what was asked.</summary>
internal sealed class FakeParamStore : ISeeDbParamStore
{
    private readonly Func<string, string, string?> _get;

    public FakeParamStore(Func<string, string, string?> get) => _get = get;

    public List<(string Loader, string Param)> Asked { get; } = new();

    public string? GetParam(string loaderName, string paramName)
    {
        lock (Asked) Asked.Add((loaderName, paramName));
        return _get(loaderName, paramName);
    }
}

/// <summary>In-memory core.LoadLog: skips keys in <see cref="AlreadyLoaded"/>, records every key, success and failure text.</summary>
internal sealed class FakeLoadLog : ILoadLogRepository
{
    private long _id;

    public HashSet<string> AlreadyLoaded { get; } = new(StringComparer.Ordinal);
    public ConcurrentQueue<string> BegunKeys { get; } = new();
    public ConcurrentQueue<(string Key, int Records)> Successes { get; } = new();
    public ConcurrentQueue<(string Key, string Error)> Failures { get; } = new();

    public Task<LoadLogHandle?> BeginAsync(string loaderId, Guid runId, string workUnitKey, string workUnitDisplay, CancellationToken cancellationToken)
    {
        if (AlreadyLoaded.Contains(workUnitKey)) return Task.FromResult<LoadLogHandle?>(null);
        BegunKeys.Enqueue(workUnitKey);
        return Task.FromResult<LoadLogHandle?>(new LoadLogHandle
        {
            LoadLogId = Interlocked.Increment(ref _id),
            LoaderId = loaderId,
            WorkUnitKey = workUnitKey,
            StartedAtUtc = DateTime.UtcNow,
        });
    }

    public Task CompleteSuccessAsync(LoadLogHandle handle, int recordsProcessed, CancellationToken cancellationToken)
    {
        Successes.Enqueue((handle.WorkUnitKey, recordsProcessed));
        return Task.CompletedTask;
    }

    public Task CompleteFailureAsync(LoadLogHandle handle, string errorMessage, CancellationToken cancellationToken)
    {
        Failures.Enqueue((handle.WorkUnitKey, errorMessage));
        return Task.CompletedTask;
    }

    public Task BeginRunAsync(Guid runId, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task CompleteRunAsync(Guid runId, bool success, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Records every write; never touches SQL.</summary>
internal sealed class FakeSink<TRow> : ISink<TRow>
{
    public ConcurrentQueue<IReadOnlyList<TRow>> Writes { get; } = new();

    public IEnumerable<TRow> AllRows => Writes.SelectMany(w => w);

    public Task<int> WriteAsync(IReadOnlyList<TRow> rows, CancellationToken cancellationToken)
    {
        Writes.Enqueue(rows);
        return Task.FromResult(rows.Count);
    }
}

/// <summary>Secret-sweep helpers.</summary>
internal static class Secrets
{
    public static IEnumerable<string> ExceptionText(Exception? ex)
    {
        if (ex is null) yield break;
        yield return ex.ToString();
        for (var e = ex; e is not null; e = e.InnerException)
            yield return e.Message;
    }

    public static void AssertAbsent(IEnumerable<string?> texts, params string[] secrets)
    {
        foreach (var text in texts)
        {
            if (text is null) continue;
            foreach (var secret in secrets)
                Xunit.Assert.False(text.Contains(secret, StringComparison.Ordinal),
                    $"Secret sentinel leaked into: {text.Replace(secret, "<<SENTINEL>>")}");
        }
    }
}
