using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace DataLoader.Core.Dispatcher;

/// <summary><c>\DLP\</c> then 1+ letters, digits, space, <c>_</c>, <c>-</c>; case-sensitive (spec B §4.2 step 3).</summary>
public static class TaskNameRule
{
    private static readonly Regex Pattern = new(@"^\\DLP\\[A-Za-z0-9 _-]+\z", RegexOptions.CultureInvariant);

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
/// source 1 (spec A.6): read the task's state, run it, confirm it started.
/// </summary>
public sealed class TaskSchedulerClient : ITaskSchedulerClient
{
    private const int StateDisabled = 1;
    private const int StateRunning = 4;
    private const int HResultFileNotFound = unchecked((int)0x80070002);
    private const int HResultPathNotFound = unchecked((int)0x80070003);

    public TaskState GetState(string taskPath)
    {
        dynamic? task = GetTask(taskPath);
        if (task is null) return new TaskState(false, false, false, DateTime.MinValue);

        int state = task.State;
        DateTime lastRun = task.LastRunTime;
        return new TaskState(true, state != StateDisabled, state == StateRunning, lastRun);
    }

    public void Run(string taskPath)
    {
        dynamic? task = GetTask(taskPath) ?? throw new InvalidOperationException($"task {taskPath} does not exist");
        task.Run(null);
    }

    private static dynamic? GetTask(string taskPath)
    {
        var type = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
        dynamic service = Activator.CreateInstance(type)!;
        service.Connect();
        try
        {
            return service.GetFolder(@"\").GetTask(taskPath);
        }
        catch (COMException ex) when (ex.HResult is HResultFileNotFound or HResultPathNotFound)
        {
            return null;
        }
        // The dynamic (late-bound) COM binder maps these two HRESULTs to the .NET exceptions below
        // instead of surfacing a COMException.
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }
}
