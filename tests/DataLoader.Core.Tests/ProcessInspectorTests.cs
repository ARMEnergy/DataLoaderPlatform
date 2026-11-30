using System.Diagnostics;
using System.Runtime.Versioning;
using DataLoader.Core.Dispatcher;
using Microsoft.Extensions.Options;
using Xunit;

namespace DataLoader.Core.Tests;

/// <summary>
/// Real processes: a throwaway <c>ZzKill.cmd</c> started through <see cref="LoaderProcessLauncher"/> (the same
/// creation-time source the dispatcher records), running <c>ping</c>. Every test kills what it started in finally.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ProcessInspectorTests
{
    private sealed class LaunchRig : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "dlp-kill-" + Guid.NewGuid().ToString("N"));
        private readonly List<Process> _tracked = new();

        public LaunchRig(string cmdBody)
        {
            Directory.CreateDirectory(_root);
            File.WriteAllText(Path.Combine(_root, "ZzKill.cmd"), cmdBody);
        }

        public LaunchedProcess Launch() =>
            new LoaderProcessLauncher(Options.Create(new DispatcherSettings { PlatformRoot = _root })).Launch("ZzKill", 1, null);

        /// <summary>Opens (and keeps) a handle now, so the pid cannot be reused before the test checks it.</summary>
        public Process Track(int pid)
        {
            var p = Process.GetProcessById(pid);
            _ = p.SafeHandle;
            _tracked.Add(p);
            return p;
        }

        public async Task<List<Process>> WaitForChildrenAsync(int parentPid, string image, int count)
        {
            for (var i = 0; i < 100; i++)
            {
                var pids = ProcessInspector.SnapshotForTests()
                    .Where(e => e.ParentPid == parentPid && string.Equals(e.Image, image, StringComparison.OrdinalIgnoreCase))
                    .Select(e => e.Pid).ToList();
                if (pids.Count >= count) return pids.Select(Track).ToList();
                await Task.Delay(100);
            }
            throw new TimeoutException($"{count} {image} child(ren) of pid {parentPid} did not appear");
        }

        public void Dispose()
        {
            foreach (var p in _tracked)
            {
                try { if (!p.HasExited) { p.Kill(entireProcessTree: true); p.WaitForExit(5000); } } catch { /* best effort */ }
                p.Dispose();
            }
            for (var i = 0; i < 20; i++)
            {
                try { Directory.Delete(_root, true); break; } catch (IOException) { Thread.Sleep(100); }
            }
        }
    }

    private const string PingCmd = "@echo off\r\nping -n 60 127.0.0.1 >nul\r\n";

    [Fact]
    public async Task MatchingStart_KillsTheLauncherAndItsChildren()
    {
        using var rig = new LaunchRig(PingCmd);
        var launched = rig.Launch();
        var cmd = rig.Track(launched.ProcessId);
        var ping = Assert.Single(await rig.WaitForChildrenAsync(launched.ProcessId, "PING.EXE", 1));

        Assert.NotNull(launched.StartedAt);
        Assert.Equal(new DateTimeOffset(cmd.StartTime).UtcTicks, launched.StartedAt!.Value.UtcTicks);

        Assert.Equal(KillOutcome.Killed,
            new ProcessInspector().KillTreeIfStartedAt(launched.ProcessId, launched.StartedAt.Value, new OrphanSnapshotCache()));

        Assert.True(cmd.WaitForExit(10_000), "cmd survived");
        Assert.True(ping.WaitForExit(10_000), "ping survived");
    }

    [Fact]
    public async Task DifferentStart_IsAMismatch_AndKillsNothing()
    {
        using var rig = new LaunchRig(PingCmd);
        var launched = rig.Launch();
        var cmd = rig.Track(launched.ProcessId);
        var ping = Assert.Single(await rig.WaitForChildrenAsync(launched.ProcessId, "PING.EXE", 1));

        Assert.Equal(KillOutcome.Mismatch,
            new ProcessInspector().KillTreeIfStartedAt(launched.ProcessId, launched.StartedAt!.Value.AddTicks(1), new OrphanSnapshotCache()));

        Assert.False(cmd.HasExited);
        Assert.False(ping.HasExited);
    }

    [Fact]
    public void UnknownProcess_IsGone() =>
        Assert.Equal(KillOutcome.Gone,
            new ProcessInspector().KillTreeIfStartedAt(int.MaxValue - 7, DateTimeOffset.Now, new OrphanSnapshotCache()));

    // ------------------------------------------------------------------ the two-step open of the root (2026-11-29)

    /// <summary>Records each (pid, access) asked for; answers from <paramref name="answer"/>.</summary>
    private sealed class FakeOpener
    {
        public readonly List<(int Pid, uint Access)> Calls = new();
        private readonly Func<int, uint, (Microsoft.Win32.SafeHandles.SafeProcessHandle? Handle, int Error)> _answer;
        public FakeOpener(Func<int, uint, (Microsoft.Win32.SafeHandles.SafeProcessHandle?, int)> answer) => _answer = answer;

        public Microsoft.Win32.SafeHandles.SafeProcessHandle? Open(int pid, uint access, out int error)
        {
            Calls.Add((pid, access));
            var (h, e) = _answer(pid, access);
            error = e;
            return h;
        }
    }

    /// <summary>A query-only handle to THIS test process (never terminated by these tests).</summary>
    private static Microsoft.Win32.SafeHandles.SafeProcessHandle OwnQueryHandle()
    {
        using var self = Process.GetCurrentProcess();
        // A fresh handle the inspector may dispose: duplicate by re-opening through the real API.
        var h = OpenProcess(ProcessInspector.QueryAccess, false, self.Id);
        Assert.False(h.IsInvalid);
        return h;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);

    private static DateTimeOffset OwnStart()
    {
        using var self = Process.GetCurrentProcess();
        return new DateTimeOffset(self.StartTime);
    }

    // A pid the dispatcher's account cannot open even to read its start time was not started by it: a reused pid
    // (a service, another user's process). Mismatch, not a "could not kill" pass error, and no TERMINATE asked for.
    [Fact]
    public void AccessDeniedOnTheQueryOpen_IsAMismatch_NotAThrow()
    {
        var opener = new FakeOpener((_, _) => (null, 5));
        var inspector = new ProcessInspector(opener.Open, null);

        Assert.Equal(KillOutcome.Mismatch, inspector.KillTreeIfStartedAt(4321, DateTimeOffset.Now, new OrphanSnapshotCache()));

        Assert.Equal((4321, ProcessInspector.QueryAccess), Assert.Single(opener.Calls));
    }

    private sealed class LevelLogger : Microsoft.Extensions.Logging.ILogger
    {
        public readonly List<(Microsoft.Extensions.Logging.LogLevel Level, string Text)> Entries = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    // Access denied on the identity-check open means a run launched under another account cannot be killed
    // (or the pid was reused): that is a Warning naming the pid and the request, not Information.
    [Fact]
    public void AccessDeniedOnTheQueryOpen_LogsAWarning_NamingPidAndRequest()
    {
        var log = new LevelLogger();
        var opener = new FakeOpener((_, _) => (null, 5));
        var inspector = new ProcessInspector(opener.Open, log);

        inspector.KillTreeIfStartedAt(4321, DateTimeOffset.Now, new OrphanSnapshotCache(), 777);

        var entry = Assert.Single(log.Entries);
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, entry.Level);
        Assert.Contains("4321", entry.Text);
        Assert.Contains("777", entry.Text);
        Assert.Contains("another account", entry.Text);
    }

    // The identity check opens with PROCESS_QUERY_LIMITED_INFORMATION only; a different creation time stops there.
    [Fact]
    public void DifferentStartOnTheQueryOpen_IsAMismatch_WithoutAskingForTerminate()
    {
        var opener = new FakeOpener((_, access) => access == ProcessInspector.QueryAccess ? (OwnQueryHandle(), 0) : (null, 5));
        var inspector = new ProcessInspector(opener.Open, null);

        Assert.Equal(KillOutcome.Mismatch,
            inspector.KillTreeIfStartedAt(Environment.ProcessId, OwnStart().AddTicks(1), new OrphanSnapshotCache()));

        Assert.Equal(ProcessInspector.QueryAccess, Assert.Single(opener.Calls).Access);
        Assert.Equal(0u, ProcessInspector.QueryAccess & 0x0001);   // no PROCESS_TERMINATE in the identity check
    }

    // Once the start time matches it IS our launcher, so failing to open it for the kill is a real error.
    [Fact]
    public void MatchingStart_ButTerminateDenied_Throws()
    {
        var opener = new FakeOpener((_, access) => access == ProcessInspector.QueryAccess ? (OwnQueryHandle(), 0) : (null, 5));
        var inspector = new ProcessInspector(opener.Open, null);

        var ex = Assert.Throws<System.ComponentModel.Win32Exception>(() =>
            inspector.KillTreeIfStartedAt(Environment.ProcessId, OwnStart(), new OrphanSnapshotCache()));

        Assert.Equal(5, ex.NativeErrorCode);
        Assert.Equal(new[] { ProcessInspector.QueryAccess, ProcessInspector.KillAccess }, opener.Calls.Select(c => c.Access));
    }

    // ERROR_INVALID_PARAMETER on the query open still means "no such process": the orphan search runs.
    [Fact]
    public void NoSuchProcessOnTheQueryOpen_RunsTheOrphanSearch()
    {
        var opener = new FakeOpener((_, _) => (null, 87));
        var cache = new OrphanSnapshotCache();

        Assert.Equal(KillOutcome.Gone, new ProcessInspector(opener.Open, null).KillTreeIfStartedAt(int.MaxValue - 7, DateTimeOffset.Now, cache));
        Assert.Equal(1, cache.SnapshotsTaken);
    }

    // Fix I: the orphan search takes at most one Toolhelp snapshot per pass, however many rows need it.
    [Fact]
    public void OrphanSearch_TakesOneSnapshotPerCache()
    {
        var cache = new OrphanSnapshotCache();
        var inspector = new ProcessInspector();

        Assert.Equal(KillOutcome.Gone, inspector.KillTreeIfStartedAt(int.MaxValue - 7, DateTimeOffset.Now, cache));
        Assert.Equal(KillOutcome.Gone, inspector.KillTreeIfStartedAt(int.MaxValue - 11, DateTimeOffset.Now, cache));
        Assert.Equal(KillOutcome.Gone, ProcessInspector.KillOrphansForTests(int.MaxValue - 13, DateTimeOffset.Now, "PING.EXE", cache));

        Assert.Equal(1, cache.SnapshotsTaken);
    }

    // Fix I: a child whose creation time cannot be read is skipped (its handle closed), not a reason to abort
    // the whole kill.
    [Fact]
    public async Task DescendantWhoseCreationTimeFails_IsSkipped_NotFatal()
    {
        using var rig = new LaunchRig(PingCmd);
        var launched = rig.Launch();
        rig.Track(launched.ProcessId);
        await rig.WaitForChildrenAsync(launched.ProcessId, "PING.EXE", 1);

        Assert.True(ProcessInspector.CountDescendantsForTests(launched.ProcessId, launched.StartedAt!.Value, null) >= 1);
        Assert.Equal(0, ProcessInspector.CountDescendantsForTests(launched.ProcessId, launched.StartedAt.Value,
            _ => throw new System.ComponentModel.Win32Exception(5, "access denied")));
    }

    private const string OrphaningCmd = "@echo off\r\nstart \"\" /b ping -n 60 127.0.0.1 >nul\r\nping -n 61 127.0.0.1 >nul\r\n";

    /// <summary>Launches <see cref="OrphaningCmd"/>, waits for its two pings, then kills ONLY the cmd.</summary>
    private static async Task<(LaunchedProcess Launched, List<Process> Pings)> OrphanTwoPingsAsync(LaunchRig rig)
    {
        var launched = rig.Launch();
        var cmd = rig.Track(launched.ProcessId);
        var pings = await rig.WaitForChildrenAsync(launched.ProcessId, "PING.EXE", 2);
        cmd.Kill(entireProcessTree: false);
        Assert.True(cmd.WaitForExit(10_000));
        cmd.Dispose();   // release our own handle on it
        return (launched, pings);
    }

    // The launcher was killed on its own and its children live on. Measured: the exited cmd stays openable
    // (error 87 only once its console's conhost and children are gone), so the real path still matches it on
    // creation time and kills what it left behind.
    [Fact]
    public async Task KilledLauncher_WithLivingChildren_IsKilledThroughTheExitedRoot()
    {
        using var rig = new LaunchRig(OrphaningCmd);
        var (launched, pings) = await OrphanTwoPingsAsync(rig);

        Assert.Equal(KillOutcome.Killed,
            new ProcessInspector().KillTreeIfStartedAt(launched.ProcessId, launched.StartedAt!.Value, new OrphanSnapshotCache()));
        Assert.All(pings, p => Assert.True(p.WaitForExit(10_000), "orphaned ping survived"));
    }

    // The orphan search (reached for real only when the launcher pid is truly gone): only a DataLoader.Host.exe
    // counts as an orphan, so pings are left alone (Gone); with the image set to PING.EXE the same search kills them.
    [Fact]
    public async Task OrphanSearch_MatchesOnlyTheHostImage()
    {
        using var rig = new LaunchRig(OrphaningCmd);
        var (launched, pings) = await OrphanTwoPingsAsync(rig);

        Assert.Equal(KillOutcome.Gone,
            ProcessInspector.KillOrphansForTests(launched.ProcessId, launched.StartedAt!.Value, ProcessInspector.HostImageName));
        Assert.All(pings, p => Assert.False(p.HasExited));

        // Outside the 10 s window after the launcher's start: not an orphan of it.
        Assert.Equal(KillOutcome.Gone,
            ProcessInspector.KillOrphansForTests(launched.ProcessId, launched.StartedAt.Value.AddSeconds(-30), "PING.EXE"));
        Assert.All(pings, p => Assert.False(p.HasExited));

        Assert.Equal(KillOutcome.Killed, ProcessInspector.KillOrphansForTests(launched.ProcessId, launched.StartedAt.Value, "PING.EXE"));
        Assert.All(pings, p => Assert.True(p.WaitForExit(10_000), "orphaned ping survived"));
    }
}
