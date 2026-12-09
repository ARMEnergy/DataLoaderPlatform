using System.ComponentModel;
using DataLoader.Core.Abstractions;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace DataLoader.Core.Dispatcher;

/// <param name="ProcessId">The launcher <c>cmd.exe</c>.</param>
/// <param name="StartedAt">Its creation time (Central, full precision); null when it could not be read after the
/// process was created, in which case the run cannot be killed at its deadline.</param>
/// <param name="BrokeAwayFromJob">The child left the dispatcher's job object.</param>
/// <param name="DispatcherInJob">The dispatcher itself runs in a job object. On <c>ARMH-OPSDB01</c> it does not
/// (Detail "no job" on every launch from 2026-12-05 on). Where it does and the job forbids breakaway (acceptance
/// test 1, 2026-11-27, not on PROD), the loader starts inside the job and still survives the task ending, normally
/// or at its time limit. Every outcome is normal.</param>
public sealed record LaunchedProcess(int ProcessId, DateTimeOffset? StartedAt, bool BrokeAwayFromJob, bool DispatcherInJob);

public interface ILoaderProcessLauncher
{
    /// <summary>
    /// Starts <c>&lt;PlatformRoot&gt;\&lt;loaderName&gt;.cmd</c> and returns immediately. The child gets
    /// <c>DLP_REQUEST_ID</c> = <paramref name="requestId"/> always; <c>DLP_SCHEDULED_AT</c> for a slot
    /// (<paramref name="scheduledAt"/> set); <c>DLP_REQUEST_TYPE=OnDemand</c> when there is no slot.
    /// </summary>
    LaunchedProcess Launch(string loaderName, long requestId, DateTimeOffset? scheduledAt);
}

/// <summary>
/// Starts a loader's launcher as its own process that outlives the dispatcher (spec A.15).
/// <c>CreateProcessW</c> rather than <see cref="System.Diagnostics.Process.Start(System.Diagnostics.ProcessStartInfo)"/>:
/// no handles are inherited (so the loader never holds <c>Log\Dispatcher.log</c> open). It first tries to
/// start the child outside the <c>\DLP\Dispatcher</c> task's job object (<c>CREATE_BREAKAWAY_FROM_JOB</c>) and
/// falls back to starting it inside the job when the job forbids breakaway (acceptance test 1, 2026-11-27). Per
/// that test, a loader inside the job survives the task ending, both normally and at its time limit. On
/// <c>ARMH-OPSDB01</c> the dispatcher runs in no job at all, so neither applies there. Every outcome is normal
/// and is recorded in Detail only.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class LoaderProcessLauncher : ILoaderProcessLauncher
{
    /// <summary>Central ISO 8601 with offset (<see cref="ScheduledTime.Format"/>); read by the host.</summary>
    public const string ScheduledAtVariable = ScheduledTime.VariableName;

    /// <summary>The dispatcher request id; set for every launch (the host ignores a slot or request type without it).</summary>
    public const string RequestIdVariable = ScheduledTime.RequestIdVariableName;

    /// <summary><c>OnDemand</c> for a launch with no slot; removed for a slot launch (read by the host).</summary>
    public const string RequestTypeVariable = ScheduledTime.RequestTypeVariableName;

    private static readonly Regex SafeName = new("^[A-Za-z0-9_]+$", RegexOptions.CultureInvariant);

    private readonly DispatcherSettings _settings;

    public LoaderProcessLauncher(IOptions<DispatcherSettings> settings) => _settings = settings.Value;

    public LaunchedProcess Launch(string loaderName, long requestId, DateTimeOffset? scheduledAt)
    {
        if (!IsSafeLoaderName(loaderName))
            throw new ArgumentException($"'{loaderName}' is not a safe loader name", nameof(loaderName));

        var root = ResolvePlatformRoot(
            _settings.PlatformRoot, Environment.GetEnvironmentVariable("DataLoaderPlatform"), AppContext.BaseDirectory);
        var cmdPath = Path.Combine(root, loaderName + ".cmd");
        if (!File.Exists(cmdPath)) throw new FileNotFoundException($"launcher not found: {cmdPath}", cmdPath);

        var cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var parentEnv = Environment.GetEnvironmentVariables()
            .Cast<System.Collections.DictionaryEntry>()
            .Select(e => new KeyValuePair<string, string>((string)e.Key, (string?)e.Value ?? ""));
        var block = BuildEnvironmentBlock(BuildEnvironment(parentEnv, requestId, scheduledAt));

        var inJob = Native.IsInJob();
        var (pid, createdUtc, brokeAway) = Native.Start(cmdExe, BuildCommandLine(cmdExe, cmdPath), root, block);
        return new LaunchedProcess(pid, createdUtc is { } c ? CentralTime.ToCentral(c) : null, brokeAway && inJob, inJob);
    }

    internal static bool IsSafeLoaderName(string name) => SafeName.IsMatch(name);

    /// <summary><c>cmd /c ""path""</c>: cmd strips the outer pair, so a path with spaces still works.</summary>
    internal static string BuildCommandLine(string cmdExe, string cmdPath) => $"\"{cmdExe}\" /c \"\"{cmdPath}\"\"";

    /// <summary>
    /// What <c>scripts\templates\Launcher.cmd.template</c> sets for itself. The dispatcher runs under
    /// <c>Dispatcher.cmd</c> (the same template), so it inherits them; they are dropped so a loader's own
    /// launcher starts clean.
    /// </summary>
    internal static readonly string[] LauncherVariables =
    {
        "PLATFORM_ROOT", "LOADER_NAME", "LOGFILE", "CURRENT_FILE", "TS", "LOADER_ARG", "RELEASE",
        "READ_ATTEMPTS", "RELEASE_DIR", "EXITCODE"
    };

    /// <summary>
    /// Case-insensitive, last value wins (a Win32 environment can hold <c>Path</c> and <c>PATH</c>, which a
    /// case-insensitive dictionary constructor would reject with an exception).
    /// </summary>
    internal static Dictionary<string, string> BuildEnvironment(
        IEnumerable<KeyValuePair<string, string>> parent, long requestId, DateTimeOffset? scheduledAt)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in parent) env[k] = v;
        foreach (var k in LauncherVariables) env.Remove(k);
        // Never inherited: the dispatcher's own environment may hold leftovers.
        env.Remove(ScheduledAtVariable);
        env.Remove(RequestIdVariable);
        env.Remove(RequestTypeVariable);
        env[RequestIdVariable] = requestId.ToString(CultureInfo.InvariantCulture);
        if (scheduledAt is { } at)
            env[ScheduledAtVariable] = CentralTime.ToCentral(at).ToString(ScheduledTime.Format, CultureInfo.InvariantCulture);
        else
            env[RequestTypeVariable] = ScheduledTime.OnDemandRequestType;   // no slot: an OnDemand request
        return env;
    }

    /// <summary>Win32 environment block: <c>name=value\0</c> sorted case-insensitively, then <c>\0</c>.</summary>
    internal static string BuildEnvironmentBlock(IReadOnlyDictionary<string, string> env)
    {
        var sb = new StringBuilder();
        foreach (var (k, v) in env.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            sb.Append(k).Append('=').Append(v).Append('\0');
        return sb.Append('\0').ToString();
    }

    /// <summary>
    /// The folder holding <c>&lt;Loader&gt;.cmd</c>: the setting, else the <c>DataLoaderPlatform</c> variable, else two
    /// levels above a <c>Releases\&lt;ts&gt;\</c> exe. A root containing <c>%</c> or <c>"</c> is refused: it is placed
    /// inside quotes on a <c>cmd /c</c> line, where <c>%</c> expands a variable and <c>"</c> ends the quoting.
    /// </summary>
    internal static string ResolvePlatformRoot(string? configured, string? environmentVariable, string baseDirectory)
    {
        var root = FindPlatformRoot(configured, environmentVariable, baseDirectory);
        if (root.IndexOfAny(new[] { '%', '"' }) >= 0)
            throw new InvalidOperationException(
                $"Refusing platform root '{root}': it contains % or \", which cmd.exe would expand or unquote.");
        return root;
    }

    private static string FindPlatformRoot(string? configured, string? environmentVariable, string baseDirectory)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return configured.TrimEnd('\\', '/');
        if (!string.IsNullOrWhiteSpace(environmentVariable)) return environmentVariable.TrimEnd('\\', '/');

        var release = new DirectoryInfo(baseDirectory.TrimEnd('\\', '/'));
        if (release.Parent is { } releases &&
            string.Equals(releases.Name, "Releases", StringComparison.OrdinalIgnoreCase) &&
            releases.Parent is { } root)
            return root.FullName.TrimEnd('\\', '/');

        throw new InvalidOperationException(
            "Cannot find the platform root: set Platform:Dispatcher:PlatformRoot or the DataLoaderPlatform " +
            $"environment variable, or run from <root>\\Releases\\<release>\\ (running from {baseDirectory}).");
    }

    private static class Native
    {
        private const uint CreateNoWindow = 0x08000000;
        private const uint CreateUnicodeEnvironment = 0x00000400;
        private const uint CreateNewProcessGroup = 0x00000200;
        private const uint CreateBreakawayFromJob = 0x01000000;
        private const int ErrorAccessDenied = 5;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInfo
        {
            public int cb;
            public string? lpReserved, lpDesktop, lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2;
            public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public IntPtr hProcess, hThread;
            public int dwProcessId, dwThreadId;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateProcessW")]
        private static extern bool CreateProcess(
            string lpApplicationName, StringBuilder lpCommandLine, IntPtr lpProcessAttributes, IntPtr lpThreadAttributes,
            bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment, string lpCurrentDirectory,
            ref StartupInfo lpStartupInfo, out ProcessInformation lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessTimes(IntPtr hProcess, out long creation, out long exit, out long kernel, out long user);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool IsProcessInJob(IntPtr process, IntPtr job, out bool result);

        /// <summary>Whether this process runs in any job object. Unknown (the call failed) counts as yes.</summary>
        public static bool IsInJob() => !IsProcessInJob(GetCurrentProcess(), IntPtr.Zero, out var inJob) || inJob;

        /// <summary>
        /// <c>CreatedUtc</c> is null when <c>GetProcessTimes</c> fails AFTER the process was created: the process
        /// runs, so the pid is still returned rather than an exception that would hide it.
        /// </summary>
        public static (int Pid, DateTimeOffset? CreatedUtc, bool BrokeAway) Start(
            string applicationPath, string commandLine, string workingDirectory, string environmentBlock)
        {
            var env = Marshal.StringToHGlobalUni(environmentBlock);   // keeps the embedded \0s
            try
            {
                foreach (var breakaway in new[] { true, false })
                {
                    var flags = CreateNoWindow | CreateUnicodeEnvironment | CreateNewProcessGroup |
                                (breakaway ? CreateBreakawayFromJob : 0);
                    var si = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>() };
                    if (CreateProcess(applicationPath, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero,
                            bInheritHandles: false, flags, env, workingDirectory, ref si, out var pi))
                    {
                        try
                        {
                            DateTimeOffset? createdUtc = GetProcessTimes(pi.hProcess, out var created, out _, out _, out _)
                                ? new DateTimeOffset(DateTime.FromFileTimeUtc(created), TimeSpan.Zero)
                                : null;
                            return (pi.dwProcessId, createdUtc, breakaway);
                        }
                        finally
                        {
                            CloseHandle(pi.hThread);
                            CloseHandle(pi.hProcess);
                        }
                    }

                    var error = Marshal.GetLastWin32Error();
                    if (!(breakaway && error == ErrorAccessDenied)) throw new Win32Exception(error);
                    // The job forbids breakaway: start inside it instead.
                }

                throw new InvalidOperationException("unreachable");
            }
            finally
            {
                Marshal.FreeHGlobal(env);
            }
        }
    }
}
