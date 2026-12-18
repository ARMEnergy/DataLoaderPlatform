using DataLoader.Core.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataLoader.FileDownloader.Tests;

/// <summary>FTP/SFTP listing sources: templates, filters, directory walking and the hour gate.</summary>
public sealed class ListingTests
{
    // ------------------------------------------------------------------ fakes

    /// <summary>An in-memory remote tree. Directories end in '/'.</summary>
    internal sealed class FakeTree : IRemoteSessionFactory
    {
        public Dictionary<string, List<RemoteEntry>> Dirs { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);
        public List<string> Listed { get; } = new();
        public HashSet<string> Unreadable { get; } = new(StringComparer.Ordinal);
        public int Opened { get; private set; }

        public void AddFile(string path, byte[] content)
        {
            Files[path] = content;
            var cut = path.LastIndexOf('/');
            var dir = cut == 0 ? "/" : path[..cut];
            AddDir(dir);
            AddEntry(dir, new RemoteEntry(path[(cut + 1)..], false, content.Length));
        }

        /// <summary>Adds a directory and every missing ancestor.</summary>
        public void AddDir(string path)
        {
            if (path == "/") { Dirs.TryAdd("/", new List<RemoteEntry>()); return; }
            var cut = path.LastIndexOf('/');
            var parent = cut == 0 ? "/" : path[..cut];
            AddDir(parent);
            AddEntry(parent, new RemoteEntry(path[(cut + 1)..], true, null));
            Dirs.TryAdd(path, new List<RemoteEntry>());
        }

        private void AddEntry(string dir, RemoteEntry e)
        {
            if (!Dirs.TryGetValue(dir, out var list)) Dirs[dir] = list = new();
            if (!list.Any(x => x.Name == e.Name)) list.Add(e);
        }

        public Task<IRemoteSession> OpenAsync(ListingSource source, CancellationToken ct)
        {
            Opened++;
            return Task.FromResult<IRemoteSession>(new Session(this));
        }

        private sealed class Session(FakeTree tree) : IRemoteSession
        {
            public Task<IReadOnlyList<RemoteEntry>> ListAsync(string directory, CancellationToken ct)
            {
                tree.Listed.Add(directory);
                if (tree.Unreadable.Contains(directory)) throw new IOException("permission denied");
                return Task.FromResult<IReadOnlyList<RemoteEntry>>(
                    tree.Dirs.TryGetValue(directory, out var l) ? l : throw new IOException($"no such dir {directory}"));
            }

            public async Task DownloadAsync(string remotePath, Stream destination, CancellationToken ct) =>
                await destination.WriteAsync(tree.Files[remotePath], ct);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private static LoaderRunContext Context(DateTime? startedUtc = null, DateTimeOffset? slot = null, bool onDemand = false) => new()
    {
        RunId = Guid.NewGuid(),
        StartedAtUtc = startedUtc ?? new DateTime(2026, 12, 11, 12, 47, 0, DateTimeKind.Utc), // 06:47 Central
        ScheduledAt = slot,
        IsOnDemandRequest = onDemand,
        CancellationToken = CancellationToken.None
    };

    private static ListingWorkUnitProvider Provider(ListingSource source, FakeTree tree, Func<string, bool>? exists = null) =>
        new(source, new FileDownloaderSettings { ConnectionString = "x" }, tree, NullLogger.Instance, exists ?? (_ => false), _ => true);

    // ------------------------------------------------------------------ patterns

    [Theory]
    [InlineData("HRLY-GEN-CAP-BY-FUEL-TYPE%", "HRLY-GEN-CAP-BY-FUEL-TYPE-20251105.csv", true)]
    [InlineData("HRLY-GEN-CAP-BY-FUEL-TYPE%", "x-HRLY-GEN-CAP-BY-FUEL-TYPE.csv", false)]
    [InlineData("%NatgasImpliedVolatility.csv", "20261020NatgasImpliedVolatility.csv", true)]
    [InlineData("GenMix365.csv", "GenMix365.csv", true)]
    [InlineData("GenMix365.csv", "genmix365.csv", false)]   // the original's Equals was ordinal
    [InlineData("", "anything.txt", true)]
    [InlineData("regex:^\\d.*NatgasImpliedVolatility\\.csv$", "20261020NatgasImpliedVolatility.csv", true)]
    [InlineData("regex:^\\d.*NatgasImpliedVolatility\\.csv$", "ReadMeNatgasImpliedVolatility.csv", false)]
    public void Matches_keeps_the_original_percent_convention(string pattern, string name, bool expected) =>
        Assert.Equal(expected, ListingSourceModes.Matches(pattern, name));

    [Fact]
    public void LocalName_expands_every_token()
    {
        var run = new DateTime(2026, 12, 11);
        Assert.Equal("Pipeline Flows_2021_May.csv",
            ListingTemplates.LocalName("Pipeline Flows_{dir1}_{dir2}.csv", "Pipeline Flows.csv", new[] { "2021", "May" }, run));
        Assert.Equal("GenMix365_20261211.csv",
            ListingTemplates.LocalName("{stem}_{run:yyyyMMdd}{ext}", "GenMix365.csv", Array.Empty<string>(), run));
        Assert.Equal("a.csv", ListingTemplates.LocalName("{name}", "a.csv", Array.Empty<string>(), run));
    }

    [Fact]
    public void LocalName_refuses_an_unknown_token_or_a_missing_wildcard()
    {
        var run = new DateTime(2026, 12, 11);
        Assert.Throws<InvalidOperationException>(() => ListingTemplates.LocalName("{nmae}", "a", Array.Empty<string>(), run));
        Assert.Throws<InvalidOperationException>(() => ListingTemplates.LocalName("{dir1}", "a", Array.Empty<string>(), run));
    }

    [Fact]
    public void ExpandDirectory_uses_the_Central_run_date()
    {
        // 2027-01-01 03:00 UTC is still 2026-12-31 in Central: the original's DateTime.Now
        // on a Central host would have asked for 2026/12.
        var ctx = Context(new DateTime(2027, 1, 1, 3, 0, 0, DateTimeKind.Utc));
        Assert.Equal("/Hourly/2026/12",
            ListingTemplates.ExpandDirectory("/Hourly/{yyyy}/{MM}", ListingTemplates.RunDateCentral(ctx)));
    }

    // ------------------------------------------------------------------ provider

    private static ListingSource WellsFargo() => new()
    {
        Name = "WellsFargo", Mode = "Sftp", Enabled = true, Credential = "WellsFargo",
        RemoteDirectory = "/RECEIVE/412308_DATO1", DestinationPath = @"\\share\WF"
    };

    [Fact]
    public async Task One_unit_per_new_file_and_files_already_at_the_destination_are_not_units()
    {
        var tree = new FakeTree();
        tree.AddFile("/RECEIVE/412308_DATO1/TRADE_ACTIVITY_1.csv", new byte[10]);
        tree.AddFile("/RECEIVE/412308_DATO1/TRADE_ACTIVITY_2.csv", new byte[20]);
        tree.AddDir("/RECEIVE/412308_DATO1/archive");

        var units = await Provider(WellsFargo(), tree, p => p.EndsWith("TRADE_ACTIVITY_1.csv"))
            .GetWorkUnitsAsync(Context());

        var unit = Assert.Single(units);
        Assert.Equal("TRADE_ACTIVITY_2.csv", unit.FileName);
        Assert.Equal("/RECEIVE/412308_DATO1/TRADE_ACTIVITY_2.csv", unit.RemoteLocator);
        Assert.Equal(20, unit.ExpectedSizeBytes);
        Assert.Equal(FileAcquisitionMode.Sftp, unit.Mode);
        Assert.Equal("sftp:WellsFargo:TRADE_ACTIVITY_2.csv", unit.Key);
    }

    private static ListingSource PlattsHistory() => new()
    {
        Name = "Platts PipelineFlows", Mode = "Sftp", Enabled = true, Credential = "Platts",
        RemoteDirectory = "/NA/History/*/*", FilePattern = "Pipeline Flows.csv",
        DestinationPath = @"\\share\Platts", LocalFileName = "Pipeline Flows_{dir1}_{dir2}.csv"
    };

    [Fact]
    public async Task Wildcard_segments_walk_year_and_month_folders()
    {
        var tree = new FakeTree();
        tree.AddDir("/NA/History/2025");
        tree.AddDir("/NA/History/2026");
        tree.AddFile("/NA/History/2025/Dec/Pipeline Flows.csv", new byte[5]);
        tree.AddFile("/NA/History/2026/Jan/Pipeline Flows.csv", new byte[6]);
        tree.AddFile("/NA/History/2026/Jan/readme.txt", new byte[1]);
        tree.AddDir("/NA/History/2026/Feb");   // empty month: no file yet

        var units = await Provider(PlattsHistory(), tree).GetWorkUnitsAsync(Context());

        Assert.Equal(new[] { "Pipeline Flows_2025_Dec.csv", "Pipeline Flows_2026_Jan.csv" },
            units.Select(u => u.FileName).OrderBy(x => x));
        Assert.Contains(units, u => u.RemoteLocator == "/NA/History/2026/Jan/Pipeline Flows.csv");
    }

    [Fact]
    public async Task WildcardFilters_restrict_which_folders_are_walked()
    {
        // Platts History reaches back to 2005; the share (and the original) start at 2014.
        var source = PlattsHistory();
        source.WildcardFilters = new() { "regex:^20(1[4-9]|[2-9][0-9])$" };
        var tree = new FakeTree();
        tree.AddFile("/NA/History/2005/April/Pipeline Flows.csv", new byte[5]);
        tree.AddFile("/NA/History/2013/December/Pipeline Flows.csv", new byte[5]);
        tree.AddFile("/NA/History/2014/January/Pipeline Flows.csv", new byte[5]);
        tree.AddFile("/NA/History/2026/November/Pipeline Flows.csv", new byte[5]);

        var units = await Provider(source, tree).GetWorkUnitsAsync(Context());

        Assert.Equal(new[] { "Pipeline Flows_2014_January.csv", "Pipeline Flows_2026_November.csv" },
            units.Select(u => u.FileName).OrderBy(x => x));
        Assert.DoesNotContain("/NA/History/2005", tree.Listed);   // never even listed
    }

    [Fact]
    public async Task An_exact_name_already_on_disk_costs_no_remote_listing()
    {
        // ~155 Platts month folders exist; the original called Exists per folder. Here a
        // known-present file skips the leaf listing entirely.
        var tree = new FakeTree();
        tree.AddFile("/NA/History/2025/Dec/Pipeline Flows.csv", new byte[5]);

        var units = await Provider(PlattsHistory(), tree, _ => true).GetWorkUnitsAsync(Context());

        Assert.Empty(units);
        Assert.DoesNotContain("/NA/History/2025/Dec", tree.Listed);
    }

    [Fact]
    public async Task An_unreadable_subfolder_is_skipped_but_its_siblings_still_run()
    {
        var tree = new FakeTree();
        tree.AddFile("/NA/History/2025/Dec/Pipeline Flows.csv", new byte[5]);
        tree.AddFile("/NA/History/2026/Jan/Pipeline Flows.csv", new byte[6]);
        tree.Unreadable.Add("/NA/History/2025");

        var unit = Assert.Single(await Provider(PlattsHistory(), tree).GetWorkUnitsAsync(Context()));
        Assert.Equal("Pipeline Flows_2026_Jan.csv", unit.FileName);
    }

    [Fact]
    public async Task An_unreadable_ROOT_fails_the_source()
    {
        // Otherwise a vendor outage would read as "no new files" and settle as success.
        var tree = new FakeTree();
        tree.Unreadable.Add("/RECEIVE/412308_DATO1");
        await Assert.ThrowsAsync<IOException>(() => Provider(WellsFargo(), tree).GetWorkUnitsAsync(Context()));
    }

    [Fact]
    public async Task A_daily_snapshot_gets_a_new_key_each_day()
    {
        // SPP republishes GenMix365.csv at one remote path; the run date in the local name
        // is what lets each day's copy be its own unit.
        var source = new ListingSource
        {
            Name = "SPP GenMix365", Mode = "Ftp", Credential = "Spp", Enabled = true,
            RemoteDirectory = "/GEN_MIX", FilePattern = "GenMix365.csv",
            DestinationPath = @"\\share\SPP", LocalFileName = "{stem}_{run:yyyyMMdd}{ext}"
        };
        var tree = new FakeTree();
        tree.AddFile("/GEN_MIX/GenMix365.csv", new byte[3]);

        var day1 = Assert.Single(await Provider(source, tree).GetWorkUnitsAsync(Context(new DateTime(2026, 12, 10, 15, 0, 0, DateTimeKind.Utc))));
        var day2 = Assert.Single(await Provider(source, tree).GetWorkUnitsAsync(Context(new DateTime(2026, 12, 11, 15, 0, 0, DateTimeKind.Utc))));

        Assert.Equal("GenMix365_20261210.csv", day1.FileName);
        Assert.NotEqual(day1.Key, day2.Key);
        Assert.StartsWith("ftp:", day1.Key);
    }

    [Fact]
    public async Task An_unusable_remote_name_becomes_ONE_failing_unit_and_the_rest_still_run()
    {
        // ':' and '?' are legal on a Unix SFTP server. Failing enumeration would stop every
        // Wells Fargo file, every run, until the vendor removed it.
        var tree = new FakeTree();
        tree.Dirs["/RECEIVE/412308_DATO1"] = new()
        {
            new RemoteEntry(@"..\..\evil.csv", false, 1),
            new RemoteEntry("odd:name?.csv", false, 1),
            new RemoteEntry("good.csv", false, 1)
        };

        var units = await Provider(WellsFargo(), tree).GetWorkUnitsAsync(Context());

        Assert.Equal(3, units.Count);
        Assert.Equal(2, units.Count(u => u.RejectedReason is not null));
        var good = Assert.Single(units, u => u.RejectedReason is null);
        Assert.Equal("good.csv", good.FileName);

        // ...and the reader fails the rejected one without touching the vendor or the share.
        var opened = tree.Opened;
        var rejected = units.First(u => u.RejectedReason is not null);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ListingSourceReader(WellsFargo(), new FileDownloaderSettings(), tree).ReadAsync(rejected, CancellationToken.None));
        Assert.Equal(opened, tree.Opened);
    }

    [Fact]
    public async Task A_brace_in_a_remote_name_is_not_mistaken_for_a_template_token()
    {
        var tree = new FakeTree();
        tree.AddFile("/RECEIVE/412308_DATO1/report{1}.csv", new byte[2]);

        var unit = Assert.Single(await Provider(WellsFargo(), tree).GetWorkUnitsAsync(Context()));
        Assert.Null(unit.RejectedReason);
        Assert.Equal("report{1}.csv", unit.FileName);
    }

    [Fact]
    public async Task An_unreachable_destination_fails_the_source_BEFORE_any_vendor_login()
    {
        // File.Exists answers false on an unreachable share, so every remote file would look
        // new and each unit would log in to the bank only to fail.
        var tree = new FakeTree();
        tree.AddFile("/RECEIVE/412308_DATO1/a.csv", new byte[2]);
        var provider = new ListingWorkUnitProvider(WellsFargo(), new FileDownloaderSettings(), tree,
            NullLogger.Instance, _ => false, _ => false);

        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => provider.GetWorkUnitsAsync(Context()));
        Assert.Equal(0, tree.Opened);
    }

    [Fact]
    public async Task The_reader_also_checks_the_destination_before_opening_a_session()
    {
        var tree = new FakeTree();
        var unit = new FileDownloadUnit
        {
            Mode = FileAcquisitionMode.Sftp, SourceName = "WellsFargo", RemoteLocator = "/R/a.csv",
            DestinationPath = Path.Combine(Path.GetTempPath(), "fd-missing-" + Guid.NewGuid().ToString("N")), FileName = "a.csv"
        };

        await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
            new ListingSourceReader(WellsFargo(), new FileDownloaderSettings(), tree).ReadAsync(unit, CancellationToken.None));
        Assert.Equal(0, tree.Opened);
    }

    // ------------------------------------------------------------------ hour gate

    [Fact]
    public async Task Outside_RunHoursCentral_the_source_does_nothing_and_opens_no_connection()
    {
        var source = WellsFargo();
        source.RunHoursCentral = new() { 6, 18 };
        var tree = new FakeTree();

        // 13:47 Central slot.
        var units = await Provider(source, tree).GetWorkUnitsAsync(
            Context(slot: new DateTimeOffset(2026, 12, 11, 13, 47, 0, TimeSpan.FromHours(-6))));

        Assert.Empty(units);
        Assert.Equal(0, tree.Opened);
    }

    [Theory]
    [InlineData(6, true)]
    [InlineData(18, true)]
    [InlineData(7, false)]
    public void The_gate_reads_the_SLOT_hour_in_Central(int centralHour, bool due)
    {
        var source = new ListingSource { RunHoursCentral = new() { 6, 18 } };
        // Started 40 minutes after the slot: the slot decides, not the start.
        var slot = new DateTimeOffset(2026, 12, 11, centralHour, 47, 0, TimeSpan.FromHours(-6));
        var ctx = Context(startedUtc: slot.UtcDateTime.AddMinutes(40), slot: slot);
        Assert.Equal(due, ListingWorkUnitProvider.IsDueThisRun(source, ctx, out _));
    }

    [Fact]
    public void The_gate_handles_daylight_saving_time()
    {
        // 2026-07-01 11:47 UTC = 06:47 CDT.
        var source = new ListingSource { RunHoursCentral = new() { 6 } };
        var ctx = Context(startedUtc: new DateTime(2026, 7, 1, 11, 47, 0, DateTimeKind.Utc));
        Assert.True(ListingWorkUnitProvider.IsDueThisRun(source, ctx, out _));
    }

    [Fact]
    public void An_on_demand_request_bypasses_the_gate()
    {
        var source = new ListingSource { RunHoursCentral = new() { 6 } };
        var ctx = Context(startedUtc: new DateTime(2026, 12, 11, 20, 0, 0, DateTimeKind.Utc), onDemand: true);
        Assert.True(ListingWorkUnitProvider.IsDueThisRun(source, ctx, out _));
    }

    // ------------------------------------------------------------------ reader

    [Fact]
    public async Task The_reader_downloads_into_the_destination_and_reports_a_manifest_row()
    {
        using var dir = new TempDir();
        var tree = new FakeTree();
        tree.AddFile("/RECEIVE/412308_DATO1/a.csv", new byte[] { 1, 2, 3 });
        var source = WellsFargo();
        source.DestinationPath = dir.Path;
        source.Host = "axst.wellsfargo.com";

        var unit = Assert.Single(await Provider(source, tree).GetWorkUnitsAsync(Context()));
        var row = Assert.Single(await new ListingSourceReader(source, new FileDownloaderSettings(), tree)
            .ReadAsync(unit, CancellationToken.None));

        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(dir.Path, "a.csv")));
        Assert.Equal("Downloaded", row.Status);
        Assert.Equal(3, row.SizeBytes);
        Assert.Equal("sftp://axst.wellsfargo.com/RECEIVE/412308_DATO1/a.csv", row.SourceLocator);
        Assert.Null(row.ListRowId);
    }

    [Fact]
    public async Task A_short_transfer_fails_and_leaves_nothing_behind()
    {
        using var dir = new TempDir();
        var tree = new FakeTree();
        tree.AddFile("/RECEIVE/412308_DATO1/a.csv", new byte[] { 1, 2, 3 });
        var source = WellsFargo();
        source.DestinationPath = dir.Path;

        var unit = Assert.Single(await Provider(source, tree).GetWorkUnitsAsync(Context()));
        tree.Files["/RECEIVE/412308_DATO1/a.csv"] = new byte[] { 1 };   // listing said 3

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new ListingSourceReader(source, new FileDownloaderSettings(), tree).ReadAsync(unit, CancellationToken.None));
        Assert.Empty(Directory.GetFiles(dir.Path));
    }
}

/// <summary>A throwaway directory, deleted on dispose.</summary>
internal sealed class TempDir : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("fd-tests-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch { /* best effort */ }
    }
}
