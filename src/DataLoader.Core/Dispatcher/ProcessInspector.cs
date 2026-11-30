using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32.SafeHandles;

namespace DataLoader.Core.Dispatcher;

/// <summary>What <see cref="IProcessInspector.KillTreeIfStartedAt"/> did.</summary>
public enum KillOutcome
{
    /// <summary>The process (or, when it was gone, its orphaned host) was terminated with its descendants.</summary>
    Killed,

    /// <summary>No such process, and no orphan to kill.</summary>
    Gone,

    /// <summary>The process id now belongs to another process (creation time differs); nothing was touched.</summary>
    Mismatch
}

public interface IProcessInspector
{
    /// <summary>
    /// Kills the process and every process it started, but only when its creation time is EXACTLY
    /// <paramref name="expectedStart"/> (the value <see cref="LoaderProcessLauncher"/> read from the same API),
    /// so a reused process id is never killed (spec A.4). A pid that cannot be opened even to read its creation
    /// time (access denied) is not the dispatcher's launcher: <see cref="KillOutcome.Mismatch"/>. Throws when the
    /// creation time MATCHES but the process cannot be opened or terminated, so that failure surfaces as a pass
    /// error rather than "gone".
    /// <paramref name="orphanSnapshot"/>: one per pass, shared by every call in it.
    /// <paramref name="requestId"/>: the dispatcher request, named in log lines only.
    /// </summary>
    KillOutcome KillTreeIfStartedAt(int processId, DateTimeOffset expectedStart, OrphanSnapshotCache orphanSnapshot, long? requestId = null);
}

/// <summary>
/// The process snapshot the orphan search uses, taken at most once per dispatcher pass (on first need) and
/// reused for every row of that pass. A few seconds' staleness is harmless: every candidate is re-opened and
/// its creation time checked before anything is killed. Not thread-safe; a pass is sequential.
/// </summary>
public sealed class OrphanSnapshotCache
{
    internal object? Snapshot;

    /// <summary>How many snapshots this cache took (0 or 1).</summary>
    public int SnapshotsTaken { get; internal set; }
}

/// <summary>
/// Win32 process-tree kill. Every process is held by HANDLE from the moment its creation time is checked
/// until it is terminated, so a process id cannot be recycled under it mid-operation. Descendants are found
/// with a Toolhelp snapshot; a child must name the parent's pid AND have been created no earlier than the
/// parent (a parent pid alone can be stale: the real parent may have exited and its pid been reused).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ProcessInspector : IProcessInspector
{
    /// <summary>The loader process the <c>&lt;Loader&gt;.cmd</c> launcher starts.</summary>
    internal const string HostImageName = "DataLoader.Host.exe";

    /// <summary>
    /// An orphaned host must have been created within this long after its launcher. ⚠ A host stall (the daily
    /// ~05:00 Central stall on ARMH-OPSDB01, when a SYSTEM MSI reconfigure burst freezes the box for minutes)
    /// can delay the host's start past this window. Such an orphan is then not found and not killed; it is
    /// reported instead through the watchdog's stuck-run checks (Plan 3).
    /// </summary>
    internal static readonly TimeSpan OrphanWindow = TimeSpan.FromSeconds(10);

    /// <summary>The access the identity check asks for: enough to read the creation time, nothing more.</summary>
    internal const uint QueryAccess = Native.ProcessQueryLimitedInformation;

    /// <summary>The access the kill asks for, only once the creation time has matched.</summary>
    internal const uint KillAccess = Native.ProcessTerminate | Native.ProcessQueryLimitedInformation | Native.Synchronize;

    /// <summary>Opens a pid with the given access; null handle plus the Win32 error when it cannot.</summary>
    internal delegate SafeProcessHandle? OpenProcessFn(int processId, uint access, out int error);

    private readonly OpenProcessFn _openRoot;
    private readonly ILogger _logger;

    public ProcessInspector(ILogger<ProcessInspector>? logger = null) : this(null, logger) { }

    /// <summary>Test seam: <paramref name="openRoot"/> replaces the two opens of the ROOT pid only.</summary>
    internal ProcessInspector(OpenProcessFn? openRoot, ILogger? logger)
    {
        _openRoot = openRoot ?? Native.OpenWithAccess;
        _logger = logger ?? NullLogger.Instance;
    }

    // The root is opened TWICE, in this order (2026-11-29):
    //  1. with PROCESS_QUERY_LIMITED_INFORMATION only, to compare its creation time. A pid the dispatcher's own
    //     account cannot open even that far was not started by it (it started the launcher under that account),
    //     so ACCESS_DENIED here is a reused pid: Mismatch, logged, not a pass error. Opening for TERMINATE first
    //     reported every such reused pid (a service, another user's process) as "could not kill", every pass.
    //  2. only after the creation time matched, with PROCESS_TERMINATE. The first handle is still held, so the
    //     process object (and its pid) cannot be recycled between the two opens.
    // ⚠ An EXITED launcher stays openable while anything holds a handle to it -- in practice the conhost its
    // console children (the loader) still use. Such a root still matches on creation time, so its living
    // descendants are killed through it (Killed). The orphan search below runs only once the pid is truly gone.
    public KillOutcome KillTreeIfStartedAt(int processId, DateTimeOffset expectedStart, OrphanSnapshotCache orphanSnapshot, long? requestId = null)
    {
        var expectedFileTime = expectedStart.UtcDateTime.ToFileTimeUtc();
        using var probe = _openRoot(processId, QueryAccess, out var probeError);
        if (probe is null)
        {
            if (probeError == Native.ErrorAccessDenied)
            {
                _logger.LogWarning(
                    "pid {Pid} (request {RequestId}) cannot be opened even to read its start time (access denied): either the pid was reused by another account's process, or the run was launched under another account, which this dispatcher cannot kill. Nothing killed",
                    processId, requestId);
                return KillOutcome.Mismatch;
            }
            if (probeError != Native.ErrorInvalidParameter)
                throw new Win32Exception(probeError, $"pid {processId} cannot be opened to read its start time");
            return KillOrphans(processId, expectedFileTime, HostImageName, orphanSnapshot);
        }

        if (Native.CreationTime(probe) != expectedFileTime) return KillOutcome.Mismatch;

        // Our launcher (creation time matched): failing to open it for the kill is a real failure.
        using var root = _openRoot(processId, KillAccess, out var openError);
        if (root is null)
        {
            if (openError == Native.ErrorAccessDenied)
                throw new Win32Exception(openError, $"pid {processId} matches its start time but cannot be opened to be killed (access denied)");
            throw new Win32Exception(openError, $"pid {processId} matches its start time but cannot be opened to be killed");
        }

        // A fresh snapshot here, taken while the root is held: its descendants must be current.
        var snapshot = Native.Snapshot();
        var tree = new List<SafeProcessHandle>();
        try
        {
            CollectDescendants(snapshot, processId, expectedFileTime, tree, Native.CreationTime);
            var killed = Native.Terminate(root, processId);
            foreach (var h in tree) killed |= Native.Terminate(h, null);
            // A root that had already exited (someone else still held a handle) with nothing left under it.
            return killed ? KillOutcome.Killed : KillOutcome.Gone;
        }
        finally
        {
            foreach (var h in tree) h.Dispose();
        }
    }

    /// <summary>
    /// The launcher (<c>cmd.exe</c>) is gone, e.g. killed on its own: a <see cref="HostImageName"/> it started
    /// still names it as parent. Only one created within <see cref="OrphanWindow"/> after the launcher counts.
    /// </summary>
    private static KillOutcome KillOrphans(int processId, long expectedFileTime, string orphanImageName, OrphanSnapshotCache cache)
    {
        var snapshot = OrphanSnapshot(cache);
        var latest = expectedFileTime + OrphanWindow.Ticks;
        var killed = false;
        foreach (var e in snapshot)
        {
            if (e.ParentPid != processId || !string.Equals(e.Image, orphanImageName, StringComparison.OrdinalIgnoreCase))
                continue;

            using var h = Native.Open(e.Pid, out _);
            if (h is null) continue;
            var created = Native.CreationTime(h);
            if (created < expectedFileTime || created > latest) continue;

            var tree = new List<SafeProcessHandle>();
            try
            {
                CollectDescendants(snapshot, e.Pid, created, tree, Native.CreationTime);
                killed |= Native.Terminate(h, e.Pid);
                foreach (var d in tree) killed |= Native.Terminate(d, null);
            }
            finally
            {
                foreach (var d in tree) d.Dispose();
            }
        }
        return killed ? KillOutcome.Killed : KillOutcome.Gone;
    }

    /// <summary>The pass's orphan-search snapshot: taken on first need, then reused.</summary>
    private static IReadOnlyList<Native.Entry> OrphanSnapshot(OrphanSnapshotCache cache)
    {
        if (cache.Snapshot is IReadOnlyList<Native.Entry> cached) return cached;
        var taken = Native.Snapshot();
        cache.Snapshot = taken;
        cache.SnapshotsTaken++;
        return taken;
    }

    /// <summary>Opens every descendant of <paramref name="parentPid"/> (recursively) and adds its handle.</summary>
    private static void CollectDescendants(
        IReadOnlyList<Native.Entry> snapshot, int parentPid, long parentCreated, List<SafeProcessHandle> into,
        Func<SafeProcessHandle, long> creationTime, HashSet<int>? seen = null)
    {
        seen ??= new HashSet<int> { parentPid };
        foreach (var e in snapshot)
        {
            if (e.ParentPid != parentPid || !seen.Add(e.Pid)) continue;
            var h = Native.Open(e.Pid, out _);
            if (h is null) continue;   // exited meanwhile, or not ours to kill
            long created;
            try
            {
                created = creationTime(h);
            }
            catch (Win32Exception)
            {
                h.Dispose();           // unreadable: it cannot be proven a child, so skip it; the kill goes on
                continue;
            }
            if (created < parentCreated)
            {
                h.Dispose();           // pid reuse: a process older than the "parent" is not its child
                continue;
            }
            into.Add(h);
            CollectDescendants(snapshot, e.Pid, created, into, creationTime, seen);
        }
    }

    /// <summary>
    /// Test seam: the orphan search alone (the real path reaches it only when the launcher's pid is truly gone,
    /// which a test cannot arrange while the orphans keep their console, and so the launcher, alive).
    /// </summary>
    internal static KillOutcome KillOrphansForTests(
        int launcherPid, DateTimeOffset expectedStart, string orphanImageName, OrphanSnapshotCache? cache = null) =>
        KillOrphans(launcherPid, expectedStart.UtcDateTime.ToFileTimeUtc(), orphanImageName, cache ?? new OrphanSnapshotCache());

    /// <summary>
    /// Test seam: how many descendants <see cref="CollectDescendants"/> collects (handles closed again), with an
    /// optional stand-in for reading a child's creation time.
    /// </summary>
    internal static int CountDescendantsForTests(int parentPid, DateTimeOffset parentStart, Func<SafeProcessHandle, long>? creationTime)
    {
        var tree = new List<SafeProcessHandle>();
        try
        {
            CollectDescendants(Native.Snapshot(), parentPid, parentStart.UtcDateTime.ToFileTimeUtc(), tree,
                creationTime ?? Native.CreationTime);
            return tree.Count;
        }
        finally
        {
            foreach (var h in tree) h.Dispose();
        }
    }

    /// <summary>Test seam: the Toolhelp snapshot as (pid, parent pid, image).</summary>
    internal static IReadOnlyList<(int Pid, int ParentPid, string Image)> SnapshotForTests() =>
        Native.Snapshot().Select(e => (e.Pid, e.ParentPid, e.Image)).ToList();

    private static class Native
    {
        public const int ErrorAccessDenied = 5;
        public const int ErrorInvalidParameter = 87;

        public const uint ProcessTerminate = 0x0001;
        public const uint ProcessQueryLimitedInformation = 0x1000;
        public const uint Synchronize = 0x00100000;
        private const uint Th32csSnapProcess = 0x00000002;
        private const uint WaitObject0 = 0;
        private static readonly IntPtr InvalidHandleValue = new(-1);

        public readonly record struct Entry(int Pid, int ParentPid, string Image);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry32
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeProcessHandle OpenProcess(uint access, bool inheritHandle, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")]
        private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry32 entry);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")]
        private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry32 entry);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        /// <summary>Null when it cannot be opened; <paramref name="error"/> says why (87: no such process).</summary>
        public static SafeProcessHandle? Open(int pid, out int error) =>
            OpenWithAccess(pid, ProcessTerminate | ProcessQueryLimitedInformation | Synchronize, out error);

        /// <summary>As <see cref="Open"/>, with the access chosen by the caller.</summary>
        public static SafeProcessHandle? OpenWithAccess(int pid, uint access, out int error)
        {
            var h = OpenProcess(access, false, pid);
            error = h.IsInvalid ? Marshal.GetLastWin32Error() : 0;
            if (!h.IsInvalid) return h;
            h.Dispose();
            return null;
        }

        /// <summary>FILETIME (UTC, 100 ns) the process was created: the launcher's own source.</summary>
        public static long CreationTime(SafeProcessHandle h)
        {
            if (!GetProcessTimes(h, out var created, out _, out _, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "GetProcessTimes failed");
            return created;
        }

        /// <summary>
        /// True when this call ended a running process. A process that already exited is not an error.
        /// A failure to end a RUNNING root (<paramref name="rootPid"/> set) throws; for a descendant it is ignored.
        /// </summary>
        public static bool Terminate(SafeProcessHandle h, int? rootPid)
        {
            if (WaitForSingleObject(h, 0) == WaitObject0) return false;   // already exited
            if (!TerminateProcess(h, 1))
            {
                var error = Marshal.GetLastWin32Error();
                if (WaitForSingleObject(h, 0) == WaitObject0) return false;
                if (rootPid is { } pid) throw new Win32Exception(error, $"TerminateProcess failed for pid {pid}");
                return false;
            }
            WaitForSingleObject(h, 5000);
            return true;
        }

        public static IReadOnlyList<Entry> Snapshot()
        {
            var snap = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
            if (snap == InvalidHandleValue)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateToolhelp32Snapshot failed");
            try
            {
                var list = new List<Entry>();
                var e = new ProcessEntry32 { dwSize = (uint)Marshal.SizeOf<ProcessEntry32>() };
                if (!Process32First(snap, ref e)) return list;
                do
                {
                    list.Add(new Entry((int)e.th32ProcessID, (int)e.th32ParentProcessID, e.szExeFile ?? ""));
                    e.dwSize = (uint)Marshal.SizeOf<ProcessEntry32>();
                } while (Process32Next(snap, ref e));
                return list;
            }
            finally
            {
                CloseHandle(snap);
            }
        }
    }
}
