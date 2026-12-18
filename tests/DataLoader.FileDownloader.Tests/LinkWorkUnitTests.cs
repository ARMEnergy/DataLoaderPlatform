using DataLoader.Core.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DataLoader.FileDownloader.Tests;

/// <summary>
/// URL templating and Link-mode enumeration. Hand-written fake rather than a mocking
/// library, matching the rest of this repo's suites.
/// </summary>
public sealed class LinkWorkUnitTests
{
    // ------------------------------------------------------------------ UrlTemplate

    [Fact]
    public void Build_substitutes_semicolon_delimited_arguments()
    {
        Assert.Equal(
            "https://v.example/2026/11/report.csv",
            UrlTemplate.Build("https://v.example/{0}/{1}/report.csv", "2026;11", "S"));
    }

    [Fact]
    public void Build_accepts_a_constant_url_with_no_arguments()
    {
        // Several configured sources have a fixed URL and store Value = ''.
        Assert.Equal("https://v.example/latest.xlsx",
            UrlTemplate.Build("https://v.example/latest.xlsx", "", "S"));
        Assert.Equal("https://v.example/latest.xlsx",
            UrlTemplate.Build("https://v.example/latest.xlsx", null, "S"));
    }

    [Fact]
    public void Build_keeps_an_empty_middle_argument()
    {
        // ⚠ Position is what the template binds to. Dropping the blank would shift
        // every later argument up one and silently produce a wrong-but-valid URL.
        Assert.Equal("https://v.example/a//c",
            UrlTemplate.Build("https://v.example/{0}/{1}/{2}", "a;;c", "S"));
    }

    [Fact]
    public void Build_names_the_source_when_template_and_arguments_disagree()
    {
        // string.Format's own message never says which of 17 sources is at fault.
        var ex = Assert.Throws<InvalidOperationException>(
            () => UrlTemplate.Build("https://v.example/{0}/{1}", "only-one", "Quantum CI"));

        Assert.Contains("Quantum CI", ex.Message);
    }

    [Fact]
    public void Build_rejects_a_blank_base_url()
    {
        Assert.Throws<InvalidOperationException>(() => UrlTemplate.Build("  ", "x", "S"));
    }

    // ------------------------------------------------------------------ provider

    private sealed class FakeCatalog : IFileDownloaderCatalog
    {
        public List<FileDownloaderInfo> Sources { get; } = new();
        public Dictionary<int, List<FileDownloaderQueueRow>> Queues { get; } = new();
        public List<(int InfoId, int RowId, bool NotFound)> Stamped { get; } = new();

        public Task<IReadOnlyList<FileDownloaderInfo>> GetActiveSourcesAsync(CancellationToken _)
        {
            Calls.Add("sources");
            return Task.FromResult<IReadOnlyList<FileDownloaderInfo>>(Sources);
        }

        public Task<IReadOnlyList<FileDownloaderQueueRow>> GetQueueAsync(int infoId, CancellationToken _) =>
            Task.FromResult<IReadOnlyList<FileDownloaderQueueRow>>(
                Queues.TryGetValue(infoId, out var q) ? q : new List<FileDownloaderQueueRow>());

        public Task StampAsync(int infoId, int rowId, bool isNotFound, CancellationToken _)
        {
            Stamped.Add((infoId, rowId, isNotFound));
            return Task.CompletedTask;
        }

        /// <summary>Every call in order: "sync:&lt;proc&gt;" and "sources".</summary>
        public List<string> Calls { get; } = new();

        public Task SyncQueueAsync(string procedureName, CancellationToken _)
        {
            Calls.Add($"sync:{procedureName}");
            return Task.CompletedTask;
        }
    }

    private static LinkWorkUnitProvider Provider(FakeCatalog catalog, params string[] modes) =>
        ProviderWithSync(catalog, "download.usp_Sync_Download_Links", modes);

    private static LinkWorkUnitProvider ProviderWithSync(FakeCatalog catalog, string syncProc, params string[] modes) =>
        new(catalog,
            Options.Create(new FileDownloaderSettings
            {
                ConnectionString = "unused",
                LinkQueueSyncProcedure = syncProc,
                EnabledModes = modes.Length == 0 ? new List<string> { "Link" } : modes.ToList()
            }),
            NullLogger<LinkWorkUnitProvider>.Instance);

    // ------------------------------------------------------------------ queue sync

    [Fact]
    public async Task Runs_the_queue_sync_procedure_before_reading_the_queue()
    {
        // The legacy Link task ran usp_Sync_Download_Links via sqlcmd BEFORE the exe;
        // without it the date-driven queues never gain new rows.
        var catalog = new FakeCatalog();
        catalog.Sources.Add(new FileDownloaderInfo(3, "Transco", "https://v/{0}", @"\\x\t", "T_"));
        catalog.Queues[3] = new() { new FileDownloaderQueueRow(1, "a", "T_1.xlsx") };

        await Provider(catalog).GetWorkUnitsAsync(Context());

        Assert.Equal(new[] { "sync:download.usp_Sync_Download_Links", "sources" }, catalog.Calls);
    }

    [Fact]
    public async Task A_blank_sync_procedure_is_skipped()
    {
        var catalog = new FakeCatalog();
        await ProviderWithSync(catalog, "  ").GetWorkUnitsAsync(Context());
        Assert.Equal(new[] { "sources" }, catalog.Calls);
    }

    [Fact]
    public async Task Link_disabled_does_not_run_the_sync_procedure()
    {
        var catalog = new FakeCatalog();
        await Provider(catalog, "Sftp").GetWorkUnitsAsync(Context());
        Assert.Empty(catalog.Calls);
    }

    // ------------------------------------------------------------------ secrets

    [Fact]
    public void A_doubled_brace_secret_placeholder_survives_string_Format_and_is_resolved_later()
    {
        // 🔒 Quantum CI's token moves out of BaseURL into core.Param. BaseURL says
        // token={{secret:QuantumToken}}; string.Format halves the braces.
        var formatted = UrlTemplate.Build(
            "https://q.example/api/?from={0}&date={1}&token={{secret:QuantumToken}}", "2026-12-01;2026-12-10", "Quantum");

        Assert.Equal("https://q.example/api/?from=2026-12-01&date=2026-12-10&token={secret:QuantumToken}", formatted);

        var resolved = UrlTemplate.ResolveSecrets(formatted, name => name == "QuantumToken" ? "abc123" : throw new Exception(name));
        Assert.EndsWith("&token=abc123", resolved);
    }

    [Fact]
    public void Secret_values_are_url_encoded_and_never_format_parsed()
    {
        var resolved = UrlTemplate.ResolveSecrets("https://x/?k={secret:K}", _ => "a b&{0}");
        Assert.Equal("https://x/?k=a%20b%26%7B0%7D", resolved);
    }

    [Fact]
    public void A_url_without_placeholders_is_returned_unchanged_and_the_store_is_not_asked()
    {
        var asked = false;
        Assert.Equal("https://x/a?b=1", UrlTemplate.ResolveSecrets("https://x/a?b=1", _ => { asked = true; return ""; }));
        Assert.False(asked);
    }

    [Fact]
    public async Task Enumerated_units_carry_the_UNRESOLVED_placeholder_never_the_secret()
    {
        var catalog = new FakeCatalog();
        catalog.Sources.Add(new FileDownloaderInfo(17, "Quantum", "https://q/?d={0}&token={{secret:QuantumToken}}", @"\\x\q", "Q_"));
        catalog.Queues[17] = new() { new FileDownloaderQueueRow(1, "2026-12-10", "Q_20261210.csv") };

        var unit = Assert.Single(await Provider(catalog).GetWorkUnitsAsync(Context()));

        Assert.EndsWith("token={secret:QuantumToken}", unit.RemoteLocator);
        Assert.DoesNotContain("token", unit.Key);
        Assert.DoesNotContain("token", unit.DisplayName);
    }

    private static LoaderRunContext Context() => new()
    {
        RunId = Guid.NewGuid(),
        StartedAtUtc = DateTime.UtcNow,
        CancellationToken = CancellationToken.None
    };

    [Fact]
    public async Task Returns_no_units_when_Link_is_not_an_enabled_mode()
    {
        var catalog = new FakeCatalog();
        catalog.Sources.Add(new FileDownloaderInfo(1, "S", "https://v/{0}", @"\\x\y", "Doc_"));
        catalog.Queues[1] = new() { new FileDownloaderQueueRow(10, "a", "f.xlsx") };

        var units = await Provider(catalog, "Sftp", "Ftp").GetWorkUnitsAsync(Context());

        Assert.Empty(units);
    }

    [Fact]
    public async Task Builds_one_unit_per_queue_row_across_every_active_source()
    {
        var catalog = new FakeCatalog();
        catalog.Sources.Add(new FileDownloaderInfo(3, "Transco", "https://v/{0}.xlsx", @"\\x\t", "Transco_"));
        catalog.Sources.Add(new FileDownloaderInfo(8, "Rover", "https://v/r/{0}.xlsx", @"\\x\r", "Rover_"));
        catalog.Queues[3] = new()
        {
            new FileDownloaderQueueRow(100, "20261104", "Transco_20261104.xlsx"),
            new FileDownloaderQueueRow(101, "20261105", "Transco_20261105.xlsx")
        };
        catalog.Queues[8] = new() { new FileDownloaderQueueRow(200, "20261104", "Rover_20261104.xlsx") };

        var units = await Provider(catalog).GetWorkUnitsAsync(Context());

        Assert.Equal(3, units.Count);
        Assert.All(units, u => Assert.Equal(FileAcquisitionMode.Link, u.Mode));
        Assert.Equal(3, units.Select(u => u.Key).Distinct().Count());

        var first = units.Single(u => u.FileName == "Transco_20261104.xlsx");
        Assert.Equal("https://v/20261104.xlsx", first.RemoteLocator);
        Assert.Equal(@"\\x\t", first.DestinationPath);
    }

    [Fact]
    public async Task Carries_InfoId_and_ListRowId_so_the_row_can_be_stamped()
    {
        // Without ListRowId there is no way to drain the queue, and the view would
        // re-offer the same row on every run forever.
        var catalog = new FakeCatalog();
        catalog.Sources.Add(new FileDownloaderInfo(9, "NW Natural", "https://v/{0}", @"\\x\n", "NW_"));
        catalog.Queues[9] = new() { new FileDownloaderQueueRow(555, "20261104", "NW_20261104.xlsx") };

        var unit = Assert.Single(await Provider(catalog).GetWorkUnitsAsync(Context()));

        Assert.Equal(9, unit.InfoId);
        Assert.Equal(555, unit.ListRowId);
    }

    [Fact]
    public async Task A_bad_template_skips_only_that_row()
    {
        // ⚠ THE behaviour that separates this from the standalone app, whose single
        // process-wide try/catch lets one bad source end the whole batch.
        var catalog = new FakeCatalog();
        catalog.Sources.Add(new FileDownloaderInfo(1, "Broken", "https://v/{0}/{1}", @"\\x\b", "B_"));
        catalog.Sources.Add(new FileDownloaderInfo(2, "Healthy", "https://v/{0}.csv", @"\\x\h", "H_"));
        catalog.Queues[1] = new()
        {
            new FileDownloaderQueueRow(10, "only-one", "B_1.xlsx"),   // too few args -> skipped
            new FileDownloaderQueueRow(11, "a;b", "B_2.xlsx")         // fine -> kept
        };
        catalog.Queues[2] = new() { new FileDownloaderQueueRow(20, "x", "H_1.csv") };

        var units = await Provider(catalog).GetWorkUnitsAsync(Context());

        Assert.Equal(3, units.Count);
        var bad = Assert.Single(units, u => u.RejectedReason is not null);
        Assert.Equal("B_1.xlsx", bad.FileName);                  // reported as its own failing unit
        Assert.Contains("Broken", bad.RejectedReason);
        Assert.Contains(units, u => u.FileName == "B_2.xlsx" && u.RejectedReason is null);   // same source still runs
        Assert.Contains(units, u => u.FileName == "H_1.csv" && u.RejectedReason is null);    // other source untouched
    }

    private sealed class ThrowingQueueCatalog : IFileDownloaderCatalog
    {
        public Task<IReadOnlyList<FileDownloaderInfo>> GetActiveSourcesAsync(CancellationToken _) =>
            Task.FromResult<IReadOnlyList<FileDownloaderInfo>>(new[]
            {
                new FileDownloaderInfo(1, "Dropped view", "https://v/{0}", @"\\x\a", null),
                new FileDownloaderInfo(2, "Healthy", "https://v/{0}", @"\\x\h", null)
            });

        public Task<IReadOnlyList<FileDownloaderQueueRow>> GetQueueAsync(int infoId, CancellationToken _) =>
            infoId == 1
                ? throw new InvalidOperationException("FileDownloader_Info.ListTable does not resolve to an existing object.")
                : Task.FromResult<IReadOnlyList<FileDownloaderQueueRow>>(new[]
                  {
                      new FileDownloaderQueueRow(5, "x", "H.csv"),
                      new FileDownloaderQueueRow(6, "y", "")      // NULL/blank FileName from a view
                  });

        public Task StampAsync(int infoId, int rowId, bool isNotFound, CancellationToken _) => Task.CompletedTask;
        public Task SyncQueueAsync(string procedureName, CancellationToken _) => Task.CompletedTask;
    }

    [Fact]
    public async Task A_broken_queue_or_blank_FileName_fails_only_its_own_unit()
    {
        // One dropped queue view used to stop all 18 Link sources.
        var units = await new LinkWorkUnitProvider(new ThrowingQueueCatalog(),
                Options.Create(new FileDownloaderSettings { EnabledModes = new() { "Link" }, LinkQueueSyncProcedure = "" }),
                NullLogger<LinkWorkUnitProvider>.Instance)
            .GetWorkUnitsAsync(Context());

        Assert.Equal(3, units.Count);
        Assert.Single(units, u => u.RejectedReason is null && u.FileName == "H.csv");
        Assert.Contains(units, u => u.SourceName == "Dropped view" && u.RejectedReason!.Contains("queue"));
        Assert.Contains(units, u => u.SourceName == "Healthy" && u.RejectedReason is not null);
        Assert.Equal(3, units.Select(u => u.Key).Distinct().Count());
    }

    [Fact]
    public async Task Link_units_carry_the_run_so_a_reset_queue_row_is_fetched_again()
    {
        var catalog = new FakeCatalog();
        catalog.Sources.Add(new FileDownloaderInfo(3, "Transco", "https://v/{0}", @"\\x\t", "T_"));
        catalog.Queues[3] = new() { new FileDownloaderQueueRow(1, "a", "T_1.xlsx") };

        var first = Assert.Single(await Provider(catalog).GetWorkUnitsAsync(Context()));
        var second = Assert.Single(await Provider(catalog).GetWorkUnitsAsync(Context()));

        Assert.NotEqual(first.Key, second.Key);
    }

    [Fact]
    public async Task Link_units_never_carry_a_FileDate()
    {
        // The queue views cannot supply one; see FileDownloadUnit.Key.
        var catalog = new FakeCatalog();
        catalog.Sources.Add(new FileDownloaderInfo(3, "Transco", "https://v/{0}", @"\\x\t", "T_"));
        catalog.Queues[3] = new() { new FileDownloaderQueueRow(1, "20261104", "T_20261104.xlsx") };

        var unit = Assert.Single(await Provider(catalog).GetWorkUnitsAsync(Context()));

        Assert.Null(unit.FileDate);
        Assert.DoesNotContain("date=", unit.Key);
    }

    [Fact]
    public async Task No_active_sources_yields_no_units_rather_than_throwing()
    {
        Assert.Empty(await Provider(new FakeCatalog()).GetWorkUnitsAsync(Context()));
    }
}
