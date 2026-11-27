using System.ComponentModel;
using System.Diagnostics;

namespace DataLoader.Core.Dispatcher;

public interface IProcessInspector
{
    /// <summary>The process's creation time in Central, or null when it no longer exists.</summary>
    DateTimeOffset? TryGetStartTime(int processId);

    /// <summary>Kills the process and every process it started.</summary>
    void KillTree(int processId);
}

public sealed class ProcessInspector : IProcessInspector
{
    public DateTimeOffset? TryGetStartTime(int processId)
    {
        try
        {
            using var p = Process.GetProcessById(processId);
            if (p.HasExited) return null;
            return CentralTime.ToCentral(new DateTimeOffset(p.StartTime));
        }
        catch (ArgumentException) { return null; }          // no such process
        catch (InvalidOperationException) { return null; }  // exited meanwhile
        catch (Win32Exception) { return null; }             // gone or not ours
    }

    public void KillTree(int processId)
    {
        using var p = Process.GetProcessById(processId);
        p.Kill(entireProcessTree: true);
    }
}
