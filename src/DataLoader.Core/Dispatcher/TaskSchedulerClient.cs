using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;

namespace DataLoader.Core.Dispatcher;

/// <summary>
/// <c>\DLP\</c> then letters, digits, space, <c>_</c>, <c>-</c>; case-sensitive (spec B §4.2 step 3). The name
/// neither starts nor ends with a space, so it is never all spaces: the same as
/// <c>CK_LoaderSchedule_TaskName</c> in sql/Core/010 on the end (that CHECK allows a LEADING space; this rule is
/// stricter, so such a row is refused here with "invalid TaskName" rather than run).
/// </summary>
public static class TaskNameRule
{
    private static readonly Regex Pattern = new(
        @"^\\DLP\\[A-Za-z0-9_-]([A-Za-z0-9 _-]*[A-Za-z0-9_-])?\z", RegexOptions.CultureInvariant);

    public static bool IsValid(string? taskName) => taskName is not null && Pattern.IsMatch(taskName);
}

public sealed record TaskState(bool Exists, bool IsEnabled, bool IsRunning, DateTime LastRunTime);

public interface ITaskSchedulerClient
{
    TaskState GetState(string taskPath);

    void Run(string taskPath);
}

/// <summary>
/// Task Scheduler 2.0 COM API (<c>Schedule.Service</c>), late-bound. Used only for loaders still on
/// source 1 (spec A.6): read the task's state, run it, confirm it started. Every COM object it obtains
/// (service, folder, task, and the running task <c>Run</c> returns) is released in finally.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class TaskSchedulerClient : ITaskSchedulerClient
{
    private const int StateDisabled = 1;
    private const int StateRunning = 4;
    private const int HResultFileNotFound = unchecked((int)0x80070002);
    private const int HResultPathNotFound = unchecked((int)0x80070003);

    public TaskState GetState(string taskPath)
    {
        object? service = null, folder = null, task = null;
        try
        {
            task = GetTask(taskPath, out service, out folder);
            if (task is null) return new TaskState(false, false, false, DateTime.MinValue);

            dynamic t = task;
            int state = t.State;
            DateTime lastRun = t.LastRunTime;
            return new TaskState(true, state != StateDisabled, state == StateRunning, lastRun);
        }
        finally
        {
            Release(task);
            Release(folder);
            Release(service);
        }
    }

    public void Run(string taskPath)
    {
        object? service = null, folder = null, task = null, running = null;
        try
        {
            task = GetTask(taskPath, out service, out folder)
                   ?? throw new InvalidOperationException($"task {taskPath} does not exist");
            dynamic t = task;
            running = t.Run(null);   // IRunningTask
        }
        finally
        {
            Release(running);
            Release(task);
            Release(folder);
            Release(service);
        }
    }

    /// <summary>The task, or null when it (or its folder) does not exist. Service and folder are returned for release.</summary>
    private static object? GetTask(string taskPath, out object? service, out object? folder)
    {
        service = null;
        folder = null;
        var type = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
        service = Activator.CreateInstance(type)!;
        dynamic s = service;
        s.Connect();
        folder = (object)s.GetFolder(@"\");
        dynamic f = folder;
        try
        {
            return (object)f.GetTask(taskPath);
        }
        catch (COMException ex) when (ex.HResult is HResultFileNotFound or HResultPathNotFound)
        {
            return null;
        }
        // Standard HRESULT-to-exception mapping (as Marshal.GetExceptionForHR does) turns 0x80070002 and
        // 0x80070003 into these two .NET exceptions, so this is what a missing task or folder normally arrives
        // as; the COMException clause above stays for any path that surfaces the raw HRESULT.
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static void Release(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject)) Marshal.FinalReleaseComObject(comObject);
    }
}
