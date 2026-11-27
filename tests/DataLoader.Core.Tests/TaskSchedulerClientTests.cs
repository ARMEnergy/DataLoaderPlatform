using System.Runtime.Versioning;
using DataLoader.Core.Dispatcher;
using Xunit;

namespace DataLoader.Core.Tests;

[SupportedOSPlatform("windows")]
public sealed class TaskSchedulerClientTests
{
    [Theory]
    [InlineData(@"\DLP\ICE")]
    [InlineData(@"\DLP\IHS PointLogic")]
    [InlineData(@"\DLP\Energy_Aspects-2")]
    public void ValidTaskNames(string name) => Assert.True(TaskNameRule.IsValid(name));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(@"\DLP\")]
    [InlineData(@"\dlp\ICE")]
    [InlineData(@"\DLP\a\b")]
    [InlineData(@"\DLP\a;b")]
    [InlineData(@"\DLP\Café")]
    [InlineData(@"\Other\ICE")]
    [InlineData("\\DLP\\ICE\n")]
    [InlineData(@"\DLP\abc ")]
    [InlineData(@"\DLP\ ")]
    [InlineData(@"\DLP\ abc")]
    public void InvalidTaskNames(string? name) => Assert.False(TaskNameRule.IsValid(name));

    [Fact]
    public void MissingTaskFolder_IsReportedAsNotExisting()
    {
        var state = new TaskSchedulerClient().GetState(@"\DLP-Test-" + Guid.NewGuid().ToString("N") + @"\Nope");
        Assert.False(state.Exists);
    }

    [Fact]
    public void MissingTaskInAnExistingFolder_IsReportedAsNotExisting()
    {
        var state = new TaskSchedulerClient().GetState(@"\Microsoft\Windows\DLP-NoSuchTask-" + Guid.NewGuid().ToString("N"));
        Assert.False(state.Exists);
    }
}
