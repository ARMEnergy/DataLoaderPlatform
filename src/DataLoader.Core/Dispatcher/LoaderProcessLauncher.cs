using System.ComponentModel;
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
/// <param name="DispatcherInJob">The dispatcher itself runs in a job (the <c>\DLP\Dispatcher</c> task's).
/// In a job and not broken away: the job's time limit can end the loader.</param>
public sealed record LaunchedProcess(int ProcessId, DateTimeOffset? StartedAt, bool BrokeAwayFromJob, bool DispatcherInJob);

public interface ILoaderProcessLauncher
{
    /// <summary>Starts <c>&lt;PlatformRoot&gt;\&lt;loaderName&gt;.cmd</c> and returns immediately.</summary>
    LaunchedProcess Launch(string loaderName, DateTimeOffset? scheduledAt);
}

/// <summary>
/// Starts a loader's launcher as its own process that outlives the dispatcher (spec A.15).
/// <c>CreateProcessW</c> rather than <see cref="System.Diagnostics.Process.Start(System.Diagnostics.ProcessStartInfo)"/>:
/// no handles are inherited (so the loader never holds <c>Log\Dispatcher.log</c> open), and the
/// child can break away from the <c>\DLP\Dispatcher</c> task's job object.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class LoaderProcessLauncher : ILoaderProcessLauncher
{
    /// <summary>Central ISO 8601 with offset; read by the host (Plan 4).</summary>
    public const string ScheduledAtVariable = "DLP_SCHEDULED_AT";

    private static readonly Regex SafeName = new("^[A-Za-z0-9_]+$", RegexOptions.CultureInvariant);

    private readonly DispatcherSettings _settings;

    public LoaderProcessLauncher(IOptions<DispatcherSettings> settings) => _settings = settings.Value;

    public LaunchedProcess Launch(string loaderName, DateTimeOffset? scheduledAt)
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
        var block = BuildEnvironmentBlock(BuildEnvironment(parentEnv, scheduledAt));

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
        IEnumerable<KeyValuePair<string, string>> parent, DateTimeOffset? scheduledAt)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in parent) env[k] = v;
        foreach (var k in LauncherVariables) env.Remove(k);
        env.Remove(ScheduledAtVariable);
        if (scheduledAt is { } at)
            env[ScheduledAtVariable] = CentralTime.ToCentral(at).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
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

    internal static string ResolvePlatformRoot(string? configured, string? environmentVariable, string baseDirectory)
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
