using System.Runtime.Versioning;
using DataLoader.Core.Dispatcher;
using Microsoft.Extensions.Options;
using Xunit;

namespace DataLoader.Core.Tests;

[SupportedOSPlatform("windows")]
public sealed class LoaderProcessLauncherTests
{
    [Fact]
    public void CommandLine_RunsTheLauncherThroughCmd()
    {
        var line = LoaderProcessLauncher.BuildCommandLine(@"C:\Windows\System32\cmd.exe", @"C:\ETL_Tools\DataLoaderPlatform\OilX.cmd");
        Assert.Equal(@"""C:\Windows\System32\cmd.exe"" /c """"C:\ETL_Tools\DataLoaderPlatform\OilX.cmd""""", line);
    }

    [Theory]
    [InlineData("OilX")]
    [InlineData("Energy_Aspects2")]
    public void SafeNames_AreAccepted(string name) => Assert.True(LoaderProcessLauncher.IsSafeLoaderName(name));

    [Theory]
    [InlineData("")]
    [InlineData("Oil X")]
    [InlineData(@"..\x")]
    [InlineData("a&b")]
    [InlineData("a\"b")]
    public void UnsafeNames_AreRefused(string name) => Assert.False(LoaderProcessLauncher.IsSafeLoaderName(name));

    // An OnDemand launch (no slot): its own request id and DLP_REQUEST_TYPE=OnDemand, never an inherited slot.
    [Fact]
    public void Environment_OnDemand_HasItsRequestIdAndType_ButNoSlot_EvenIfTheParentHadOne()
    {
        var parent = new Dictionary<string, string>
        {
            [LoaderProcessLauncher.ScheduledAtVariable] = "stale", [LoaderProcessLauncher.RequestIdVariable] = "99",
            [LoaderProcessLauncher.RequestTypeVariable] = "stale"
        };
        var env = LoaderProcessLauncher.BuildEnvironment(parent, 5, null);
        Assert.False(env.ContainsKey(LoaderProcessLauncher.ScheduledAtVariable));
        Assert.Equal("5", env[LoaderProcessLauncher.RequestIdVariable]);
        Assert.Equal("OnDemand", env[LoaderProcessLauncher.RequestTypeVariable]);
        Assert.Equal("DLP_REQUEST_TYPE", LoaderProcessLauncher.RequestTypeVariable);
    }

    // A slot launch: the slot in Central and its request id; an inherited DLP_REQUEST_TYPE is removed.
    [Fact]
    public void Environment_Slot_HasScheduledAtInCentral_AndRequestId_ButNoRequestType()
    {
        var parent = new Dictionary<string, string>
        {
            ["PATH"] = "x", [LoaderProcessLauncher.ScheduledAtVariable] = "stale",
            [LoaderProcessLauncher.RequestTypeVariable] = "OnDemand"
        };
        var at = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

        var with = LoaderProcessLauncher.BuildEnvironment(parent, 77, at);
        Assert.Equal("2026-11-27T06:00:00-06:00", with[LoaderProcessLauncher.ScheduledAtVariable]);
        Assert.Equal("x", with["PATH"]);
        Assert.Equal("77", with[LoaderProcessLauncher.RequestIdVariable]);
        Assert.False(with.ContainsKey(LoaderProcessLauncher.RequestTypeVariable));

        var without = LoaderProcessLauncher.BuildEnvironment(parent, 77, null);
        Assert.False(without.ContainsKey(LoaderProcessLauncher.ScheduledAtVariable));
    }

    [Fact]
    public void Environment_CaseInsensitiveDuplicates_LastWins_AndDoNotThrow()
    {
        var parent = new List<KeyValuePair<string, string>>
        {
            new("Path", "first"), new("PATH", "second"), new("dlp_request_type", "lower-case leftover")
        };

        var env = LoaderProcessLauncher.BuildEnvironment(parent, 77, null);

        Assert.Equal("second", env["path"]);
        Assert.Equal(new[] { "DLP_REQUEST_ID", "DLP_REQUEST_TYPE", "PATH" },
            env.Keys.Select(k => k.ToUpperInvariant()).OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal("OnDemand", env["DLP_REQUEST_TYPE"]);
    }

    // The \DLP\Dispatcher task runs Dispatcher.cmd, which sets these for itself; a child launcher must not inherit them.
    [Fact]
    public void Environment_DropsTheDispatcherLaunchersOwnVariables()
    {
        string[] own = { "PLATFORM_ROOT", "LOADER_NAME", "LOGFILE", "CURRENT_FILE", "TS", "LOADER_ARG", "RELEASE",
                         "READ_ATTEMPTS", "RELEASE_DIR", "EXITCODE" };
        var parent = own.Select(k => new KeyValuePair<string, string>(k.ToLowerInvariant(), "dispatcher's"))
            .Append(new("PATH", "x")).Append(new("DataLoaderPlatform", @"C:\ETL")).ToList();

        var env = LoaderProcessLauncher.BuildEnvironment(parent, 77, null);

        Assert.All(own, k => Assert.False(env.ContainsKey(k), k));
        Assert.Equal("x", env["PATH"]);
        Assert.Equal(@"C:\ETL", env["DataLoaderPlatform"]);
    }

    [Fact]
    public void Environment_LauncherVariables_MatchTheTemplate()
    {
        var template = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "scripts", "templates", "Launcher.cmd.template"));
        var set = System.Text.RegularExpressions.Regex.Matches(template, @"(?i)\bset\s+""?([A-Z_]+)=")
            .Select(m => m.Groups[1].Value.ToUpperInvariant()).ToHashSet();
        Assert.Equal(set.OrderBy(x => x), LoaderProcessLauncher.LauncherVariables.Select(v => v.ToUpperInvariant()).OrderBy(x => x));
    }

    [Fact]
    public void EnvironmentBlock_IsSortedAndDoubleNullTerminated()
    {
        var block = LoaderProcessLauncher.BuildEnvironmentBlock(new Dictionary<string, string> { ["b"] = "2", ["A"] = "1" });
        Assert.Equal("A=1\0b=2\0\0", block);
    }

    [Theory]
    [InlineData(@"D:\cfg", @"E:\env", @"C:\P\Releases\2026_11_27\", @"D:\cfg")]
    [InlineData(null, @"E:\env", @"C:\P\Releases\2026_11_27\", @"E:\env")]
    [InlineData(null, null, @"C:\P\Releases\2026_11_27\", @"C:\P")]
    public void PlatformRoot_Resolution(string? configured, string? env, string baseDir, string expected) =>
        Assert.Equal(expected, LoaderProcessLauncher.ResolvePlatformRoot(configured, env, baseDir));

    // Fix J: the root goes into "cmd /c" inside quotes, so a % (variable expansion) or a " (breaks the quoting)
    // is refused, wherever the root came from.
    [Theory]
    [InlineData(@"D:\%TEMP%\x", null, @"C:\dev\bin\")]
    [InlineData(@"D:\a""b", null, @"C:\dev\bin\")]
    [InlineData(null, @"E:\100%", @"C:\dev\bin\")]
    [InlineData(null, @"E:\""x""", @"C:\dev\bin\")]
    [InlineData(null, null, @"C:\P%x\Releases\2026_11_27\")]
    public void PlatformRoot_WithPercentOrQuote_IsRefused(string? configured, string? env, string baseDir)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => LoaderProcessLauncher.ResolvePlatformRoot(configured, env, baseDir));
        Assert.Contains("platform root", ex.Message);
    }

    [Fact]
    public void PlatformRoot_Unresolvable_Throws() =>
        Assert.Throws<InvalidOperationException>(() => LoaderProcessLauncher.ResolvePlatformRoot(null, null, @"C:\dev\bin\Release\net8.0\"));

    [Fact]
    public async Task Launch_StartsTheCmd_WithScheduledAt_AndReportsPidAndStartTime()
    {
        var root = Path.Combine(Path.GetTempPath(), "dlp-launch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var outFile = Path.Combine(root, "out.txt");
            await File.WriteAllTextAsync(Path.Combine(root, "ZzTest.cmd"),
                "@echo off\r\n> \"%~dp0out.tmp\" echo %DLP_SCHEDULED_AT%\r\nmove /y \"%~dp0out.tmp\" \"%~dp0out.txt\" >nul\r\n");
            var launcher = new LoaderProcessLauncher(Options.Create(new DispatcherSettings { PlatformRoot = root }));
            var at = new DateTimeOffset(2026, 11, 27, 6, 0, 0, TimeSpan.FromHours(-6));

            var launched = launcher.Launch("ZzTest", 1, at);

            Assert.True(launched.ProcessId > 0);
            Assert.NotNull(launched.StartedAt);
            Assert.InRange(launched.StartedAt!.Value, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
            // Broke away only if there was a job to leave.
            Assert.True(!launched.BrokeAwayFromJob || launched.DispatcherInJob);
            for (var i = 0; i < 100 && !File.Exists(outFile); i++) await Task.Delay(100);
            Assert.Equal("2026-11-27T06:00:00-06:00", (await File.ReadAllTextAsync(outFile)).Trim());
        }
        finally
        {
            for (var i = 0; i < 20; i++)
            {
                try { Directory.Delete(root, true); break; } catch (IOException) { await Task.Delay(100); }
            }
        }
    }

    [Fact]
    public void Launch_MissingCmd_Throws()
    {
        var launcher = new LoaderProcessLauncher(Options.Create(new DispatcherSettings { PlatformRoot = Path.GetTempPath() }));
        Assert.Throws<FileNotFoundException>(() => launcher.Launch("ZzDoesNotExist" + Guid.NewGuid().ToString("N"), 1, null));
    }
}
