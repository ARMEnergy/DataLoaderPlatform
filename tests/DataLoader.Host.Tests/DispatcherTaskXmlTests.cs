using System.Xml.Linq;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace DataLoader.Host.Tests;

public class DispatcherTaskXmlTests
{
    private static readonly XNamespace T = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    private static string Repo(params string[] parts) => Path.GetFullPath(Path.Combine(
        new[] { AppContext.BaseDirectory, "..", "..", "..", "..", ".." }.Concat(parts).ToArray()));

    private static XDocument Xml() => XDocument.Load(Repo("scripts", "templates", "Dispatcher.task.xml"));

    [Fact]
    public void Settings_MatchSpec()
    {
        var s = Xml().Root!.Element(T + "Settings")!;
        Assert.Equal("IgnoreNew", s.Element(T + "MultipleInstancesPolicy")!.Value);
        Assert.Equal("PT10M", s.Element(T + "ExecutionTimeLimit")!.Value);
        Assert.Equal("PT1M", s.Element(T + "RestartOnFailure")!.Element(T + "Interval")!.Value);
        Assert.Equal("3", s.Element(T + "RestartOnFailure")!.Element(T + "Count")!.Value);
        Assert.Equal("false", s.Element(T + "DisallowStartIfOnBatteries")!.Value);
        Assert.Equal("false", s.Element(T + "StopIfGoingOnBatteries")!.Value);
        Assert.Equal("true", s.Element(T + "Enabled")!.Value);
    }

    [Fact]
    public void Trigger_IsEveryFiveMinutes_Indefinitely()
    {
        var trigger = Xml().Root!.Element(T + "Triggers")!.Element(T + "TimeTrigger")!;
        var repetition = trigger.Element(T + "Repetition")!;
        Assert.Equal("PT5M", repetition.Element(T + "Interval")!.Value);
        Assert.Null(repetition.Element(T + "Duration"));   // no Duration = indefinitely
        Assert.Null(trigger.Element(T + "ExecutionTimeLimit")); // the task-level PT10M applies
    }

    [Fact]
    public void Action_RunsDispatcherCmd_AndPrincipalCopiesWatchdog()
    {
        var root = Xml().Root!;
        var exec = root.Element(T + "Actions")!.Element(T + "Exec")!;
        Assert.Equal("cmd.exe", exec.Element(T + "Command")!.Value);
        Assert.Equal("/C \"%DataLoaderPlatform%\\Dispatcher.cmd\"", exec.Element(T + "Arguments")!.Value);
        Assert.Single(root.Element(T + "Actions")!.Elements(T + "Exec"));

        var p = root.Element(T + "Principals")!.Element(T + "Principal")!;
        Assert.Equal("Password", p.Element(T + "LogonType")!.Value);
        Assert.Equal("HighestAvailable", p.Element(T + "RunLevel")!.Value);
        Assert.Equal(@"ARM\sqltask_svc", p.Element(T + "UserId")!.Value);
        Assert.Equal(@"\DLP\Dispatcher", root.Element(T + "RegistrationInfo")!.Element(T + "URI")!.Value);
    }

    [Fact]
    public void WorstCasePass_FitsWellInsideTheTimeLimit()
    {
        // Each start may wait TaskStartConfirmSeconds for a \DLP\ task to show it started (source 1).
        var config = new ConfigurationBuilder()
            .AddJsonFile(Repo("src", "DataLoader.Host", "appsettings.json"), optional: false).Build();
        var d = new DataLoader.Core.Dispatcher.DispatcherSettings();
        config.GetSection(DataLoader.Core.Dispatcher.DispatcherSettings.SectionName).Bind(d);
        Assert.True(d.MaxStartsPerPass * d.TaskStartConfirmSeconds <= 300,
            $"{d.MaxStartsPerPass} x {d.TaskStartConfirmSeconds}s exceeds half of the task's PT10M limit");
        // The same rule is enforced at run time by DispatcherSettings.Validate (a pass refuses to run).
        Assert.Equal(300, DataLoader.Core.Dispatcher.DispatcherSettings.MaxWorstCaseConfirmSeconds);
        Assert.Empty(d.Validate());
    }
}
