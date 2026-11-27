using DataLoader.Core.Dispatcher;
using Xunit;

namespace DataLoader.Core.Tests;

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
    public void InvalidTaskNames(string? name) => Assert.False(TaskNameRule.IsValid(name));

    [Fact]
    public void MissingTask_IsReportedAsNotExisting()
    {
        var state = new TaskSchedulerClient().GetState(@"\DLP-Test-" + Guid.NewGuid().ToString("N") + @"\Nope");
        Assert.False(state.Exists);
    }
}
