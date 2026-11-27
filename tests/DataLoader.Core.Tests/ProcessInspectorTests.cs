using System.Diagnostics;
using DataLoader.Core.Dispatcher;
using Xunit;

namespace DataLoader.Core.Tests;

public sealed class ProcessInspectorTests
{
    [Fact]
    public void StartTime_IsTheProcessCreationTime_InCentral_AndKillTreeEndsIt()
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 >nul")
            { UseShellExecute = false, CreateNoWindow = true })!;
        var inspector = new ProcessInspector();

        var start = inspector.TryGetStartTime(p.Id);
        Assert.NotNull(start);
        Assert.Equal(new DateTimeOffset(p.StartTime).UtcDateTime, start!.Value.UtcDateTime);
        Assert.Equal(CentralTime.Zone.GetUtcOffset(start.Value.UtcDateTime), start.Value.Offset);

        inspector.KillTree(p.Id);
        Assert.True(p.WaitForExit(10_000));
        Assert.Null(inspector.TryGetStartTime(p.Id));
    }

    [Fact]
    public void UnknownProcess_HasNoStartTime() =>
        Assert.Null(new ProcessInspector().TryGetStartTime(int.MaxValue - 7));
}
