using System.Net;
using DataLoader.Core.Abstractions;
using DataLoader.Core.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataLoader.FileDownloader.Tests;

/// <summary>Link fetches, the atomic destination write, queue stamping and credentials.</summary>
public sealed class LinkReaderAndSinkTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }

    private sealed class FakeParams(Dictionary<string, string> values) : ISeeDbParamStore
    {
        public List<string> Asked { get; } = new();

        public string? GetParam(string loaderName, string paramName)
        {
            Asked.Add($"{loaderName}/{paramName}");
            return values.TryGetValue(paramName, out var v) ? v : null;
        }
    }

    private static HttpResponseMessage Ok(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    private static FileDownloadUnit LinkUnit(string dir, string url = "https://v.example/doc?id=1", string source = "Transco") => new()
    {
        Mode = FileAcquisitionMode.Link, SourceName = source, RemoteLocator = url,
        DestinationPath = dir, FileName = "Doc_20261211.xlsx", InfoId = 3, ListRowId = 42
    };

    private static (LinkSourceReader Reader, StubHandler Handler, FakeParams Params) Reader(
        Func<HttpRequestMessage, HttpResponseMessage> respond, FileDownloaderSettings? settings = null,
        Dictionary<string, string>? secrets = null)
    {
        var handler = new StubHandler(respond);
        var store = new FakeParams(secrets ?? new());
        var reader = new LinkSourceReader(new HttpClient(handler), settings ?? new FileDownloaderSettings(), store,
            NullLogger.Instance, () => new DateTime(2026, 12, 11, 18, 0, 0, DateTimeKind.Utc));
        return (reader, handler, store);
    }

    // ------------------------------------------------------------------ Link reader

    [Fact]
    public async Task Downloads_the_document_and_reports_it_with_its_queue_row()
    {
        using var dir = new TempDir();
        var (reader, _, _) = Reader(_ => Ok(new byte[] { 1, 2, 3, 4 }));

        var row = Assert.Single(await reader.ReadAsync(LinkUnit(dir.Path), CancellationToken.None));

        Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(Path.Combine(dir.Path, "Doc_20261211.xlsx")));
        Assert.Equal("Downloaded", row.Status);
        Assert.Equal(4, row.SizeBytes);
        Assert.Equal(3, row.InfoId);
        Assert.Equal(42, row.ListRowId);
        Assert.Equal("https://v.example/doc", row.SourceLocator);   // query string stripped
    }

    [Fact]
    public async Task A_file_already_present_is_not_fetched_but_is_reported_so_its_row_is_stamped()
    {
        using var dir = new TempDir();
        File.WriteAllBytes(Path.Combine(dir.Path, "Doc_20261211.xlsx"), new byte[7]);
        var (reader, handler, _) = Reader(_ => throw new InvalidOperationException("must not be called"));

        var row = Assert.Single(await reader.ReadAsync(LinkUnit(dir.Path), CancellationToken.None));

        Assert.Equal("AlreadyPresent", row.Status);
        Assert.Equal(7, row.SizeBytes);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task A_non_success_status_fails_the_unit_and_writes_nothing()
    {
        using var dir = new TempDir();
        var (reader, _, _) = Reader(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => reader.ReadAsync(LinkUnit(dir.Path), CancellationToken.None));
        Assert.Contains("404", ex.Message);
        Assert.Empty(Directory.GetFiles(dir.Path));
    }

    [Fact]
    public async Task An_empty_200_body_fails_rather_than_settling_as_a_file()
    {
        using var dir = new TempDir();
        var (reader, _, _) = Reader(_ => Ok(Array.Empty<byte>()));

        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadAsync(LinkUnit(dir.Path), CancellationToken.None));
        Assert.Empty(Directory.GetFiles(dir.Path));
    }

    private static FileDownloaderSettings VectorQuirks() => new()
    {
        LinkSources = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Vector PDF"] = new LinkSourceOptions { NotFoundBodyMarkers = new() { "File not found" }, NotFoundBodyMaxBytes = 100 }
        }
    };

    [Fact]
    public async Task A_not_found_marker_in_a_small_200_body_records_NotFound_and_keeps_no_file()
    {
        using var dir = new TempDir();
        var (reader, _, _) = Reader(_ => Ok("<html>File not found</html>"u8.ToArray()), VectorQuirks());

        var row = Assert.Single(await reader.ReadAsync(LinkUnit(dir.Path, source: "Vector PDF"), CancellationToken.None));

        Assert.Equal("NotFound", row.Status);
        Assert.Equal(0, row.SizeBytes);
        Assert.Empty(Directory.GetFiles(dir.Path));
    }

    [Fact]
    public async Task A_marker_on_a_404_page_also_records_NotFound()
    {
        // NW Natural: 302 -> notfound.aspx -> HTTP 404 "Document Not Found" (2026-12-11).
        using var dir = new TempDir();
        var (reader, _, _) = Reader(_ => new HttpResponseMessage(HttpStatusCode.NotFound)
            { Content = new ByteArrayContent("<h1>File not found</h1>"u8.ToArray()) }, VectorQuirks());

        var row = Assert.Single(await reader.ReadAsync(LinkUnit(dir.Path, source: "Vector PDF"), CancellationToken.None));
        Assert.Equal("NotFound", row.Status);
    }

    [Fact]
    public async Task A_404_without_the_marker_still_fails()
    {
        using var dir = new TempDir();
        var (reader, _, _) = Reader(_ => new HttpResponseMessage(HttpStatusCode.NotFound)
            { Content = new ByteArrayContent("<h1>Server error</h1>"u8.ToArray()) }, VectorQuirks());

        await Assert.ThrowsAsync<HttpRequestException>(() => reader.ReadAsync(LinkUnit(dir.Path, source: "Vector PDF"), CancellationToken.None));
    }

    [Fact]
    public async Task A_large_body_is_never_searched_for_the_marker()
    {
        // A real PDF could contain the phrase; only a body under the cap is an error page.
        using var dir = new TempDir();
        var body = "File not found"u8.ToArray().Concat(new byte[500]).ToArray();
        var (reader, _, _) = Reader(_ => Ok(body), VectorQuirks());

        var row = Assert.Single(await reader.ReadAsync(LinkUnit(dir.Path, source: "Vector PDF"), CancellationToken.None));

        Assert.Equal("Downloaded", row.Status);
        Assert.Equal(body, File.ReadAllBytes(Path.Combine(dir.Path, "Doc_20261211.xlsx")));
    }

    [Fact]
    public async Task Configured_headers_are_sent()
    {
        using var dir = new TempDir();
        var settings = new FileDownloaderSettings
        {
            LinkSources = new(StringComparer.OrdinalIgnoreCase)
            {
                ["GasQuest Gulf South"] = new LinkSourceOptions { Headers = new() { ["Referer"] = "https://www.gasquest.com/" } }
            }
        };
        var (reader, handler, _) = Reader(_ => Ok(new byte[1]), settings);

        await reader.ReadAsync(LinkUnit(dir.Path, source: "GasQuest Gulf South"), CancellationToken.None);

        Assert.Equal("https://www.gasquest.com/", handler.Requests.Single().Headers.Referrer!.ToString());
    }

    [Fact]
    public async Task A_secret_reaches_the_request_but_never_the_manifest_row()
    {
        using var dir = new TempDir();
        var (reader, handler, store) = Reader(_ => Ok(new byte[1]),
            secrets: new() { ["QuantumToken"] = "s3cr3t" });

        var row = Assert.Single(await reader.ReadAsync(
            LinkUnit(dir.Path, url: "https://q.example/api/?d=1&token={secret:QuantumToken}"), CancellationToken.None));

        Assert.Equal("https://q.example/api/?d=1&token=s3cr3t", handler.Requests.Single().RequestUri!.ToString());
        Assert.DoesNotContain("s3cr3t", row.SourceLocator);
        Assert.Equal(new[] { "FileDownloader/QuantumToken" }, store.Asked);
    }

    [Fact]
    public async Task A_missing_secret_fails_the_unit_naming_the_parameter()
    {
        using var dir = new TempDir();
        var (reader, handler, _) = Reader(_ => Ok(new byte[1]));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadAsync(
            LinkUnit(dir.Path, url: "https://q/?token={secret:QuantumToken}"), CancellationToken.None));

        Assert.Contains("'FileDownloader','QuantumToken'", ex.Message);
        Assert.Empty(handler.Requests);
    }

    // ------------------------------------------------------------------ destination

    [Theory]
    [InlineData(@"..\x.csv")]
    [InlineData("../x.csv")]
    [InlineData(@"C:\x.csv")]
    [InlineData("..")]
    [InlineData("")]
    [InlineData("x.csv.partial")]
    public void Names_that_are_not_bare_file_names_are_refused(string name) =>
        Assert.Throws<InvalidOperationException>(() => DestinationFile.ValidateFileName(name));

    [Theory]
    [InlineData("NUL")]
    [InlineData("con.csv")]
    [InlineData("report.csv.")]
    [InlineData("report.csv ")]
    public void Windows_device_names_and_trailing_dots_are_refused(string name) =>
        Assert.Throws<InvalidOperationException>(() => DestinationFile.ValidateFileName(name));

    [Fact]
    public async Task Partials_live_in_a_hidden_subfolder_never_beside_the_real_files()
    {
        // A killed process never reaches the cleanup; a leftover beside the real files would
        // match a consumer's prefix pattern.
        using var dir = new TempDir();
        string? seenPartial = null;

        await DestinationFile.WriteAsync(dir.Path, "a.csv", async (s, ct) =>
        {
            seenPartial = ((FileStream)s).Name;
            await s.WriteAsync(new byte[3], ct);
        }, 1, null, CancellationToken.None);

        Assert.Equal(Path.Combine(dir.Path, DestinationFile.PartialFolderName), Path.GetDirectoryName(seenPartial));
        Assert.Equal(new[] { Path.Combine(dir.Path, "a.csv") }, Directory.GetFiles(dir.Path));
    }

    [Fact]
    public async Task A_stale_partial_left_by_a_killed_run_is_swept_on_the_next_write()
    {
        using var dir = new TempDir();
        var partialDir = Directory.CreateDirectory(Path.Combine(dir.Path, DestinationFile.PartialFolderName)).FullName;
        var stale = Path.Combine(partialDir, "old.csv.0123.partial");
        var fresh = Path.Combine(partialDir, "live.csv.4567.partial");
        File.WriteAllBytes(stale, new byte[1]);
        File.WriteAllBytes(fresh, new byte[1]);
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddDays(-2));

        await DestinationFile.WriteAsync(dir.Path, "b.csv", (s, ct) => s.WriteAsync(new byte[1], ct).AsTask(), 1, null, CancellationToken.None);

        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(fresh));   // may belong to a transfer still running
    }

    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => 0; public override long Position { get => 0; set { } }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        { await Task.Delay(Timeout.Infinite, ct); return 0; }
        public override int Read(byte[] b, int o, int c) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_stalled_body_fails_with_a_timeout_instead_of_holding_the_slot()
    {
        using var dir = new TempDir();
        var (reader, _, _) = Reader(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingStream()) },
            new FileDownloaderSettings { TransferTimeoutSeconds = 1 });

        await Assert.ThrowsAsync<TimeoutException>(() => reader.ReadAsync(LinkUnit(dir.Path), CancellationToken.None));
        Assert.Empty(Directory.GetFiles(dir.Path));
    }

    [Fact]
    public async Task A_rejected_Link_unit_fails_without_a_request()
    {
        using var dir = new TempDir();
        var (reader, handler, _) = Reader(_ => Ok(new byte[1]));
        var unit = new FileDownloadUnit
        {
            Mode = FileAcquisitionMode.Link, SourceName = "S", RemoteLocator = "", DestinationPath = dir.Path,
            FileName = "(queue)", InfoId = 1, RejectedReason = "Cannot read the queue"
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadAsync(unit, CancellationToken.None));
        Assert.Equal("Cannot read the queue", ex.Message);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task A_missing_destination_directory_is_an_error_not_created()
    {
        var missing = Path.Combine(Path.GetTempPath(), "fd-missing-" + Guid.NewGuid().ToString("N"));
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => DestinationFile.WriteAsync(
            missing, "a.csv", (s, ct) => s.WriteAsync(new byte[1], ct).AsTask(), 1, null, CancellationToken.None));
        Assert.False(Directory.Exists(missing));
    }

    [Fact]
    public async Task A_copy_that_throws_half_way_leaves_no_file_under_any_name()
    {
        using var dir = new TempDir();
        await Assert.ThrowsAsync<IOException>(() => DestinationFile.WriteAsync(dir.Path, "a.csv", async (s, ct) =>
        {
            await s.WriteAsync(new byte[100], ct);
            throw new IOException("connection reset");
        }, 1, null, CancellationToken.None));

        Assert.Empty(Directory.GetFiles(dir.Path));
    }

    [Fact]
    public async Task A_file_placed_by_someone_else_mid_transfer_is_never_overwritten()
    {
        using var dir = new TempDir();
        var final = Path.Combine(dir.Path, "a.csv");

        var result = await DestinationFile.WriteAsync(dir.Path, "a.csv", async (s, ct) =>
        {
            await s.WriteAsync(new byte[3], ct);
            File.WriteAllBytes(final, new byte[9]);   // a concurrent writer wins the race
        }, 1, null, CancellationToken.None);

        Assert.Equal(FileDownloadStatus.AlreadyPresent, result.Status);
        Assert.Equal(9, new FileInfo(final).Length);
        Assert.Single(Directory.GetFiles(dir.Path));
    }

    // ------------------------------------------------------------------ stamping sink

    private sealed class RecordingSink(bool fail = false) : ISink<FileDownloadRow>
    {
        public List<string> Log { get; init; } = new();

        public Task<int> WriteAsync(IReadOnlyList<FileDownloadRow> rows, CancellationToken ct)
        {
            if (fail) throw new InvalidOperationException("merge failed");
            Log.Add("merge");
            return Task.FromResult(rows.Count);
        }
    }

    private sealed class StampCatalog(List<string> log) : IFileDownloaderCatalog
    {
        public Task<IReadOnlyList<FileDownloaderInfo>> GetActiveSourcesAsync(CancellationToken _) => throw new NotSupportedException();
        public Task<IReadOnlyList<FileDownloaderQueueRow>> GetQueueAsync(int infoId, CancellationToken _) => throw new NotSupportedException();
        public Task SyncQueueAsync(string procedureName, CancellationToken _) => throw new NotSupportedException();

        public Task StampAsync(int infoId, int rowId, bool isNotFound, CancellationToken _)
        {
            log.Add($"stamp:{infoId}:{rowId}:{isNotFound}");
            return Task.CompletedTask;
        }
    }

    private static FileDownloadRow Row(string status, int? infoId = 3, int? rowId = 42) => new()
    {
        SourceName = "S", Mode = "Link", FileName = "f", DestinationPath = "d", Status = status,
        SourceLocator = "x", InfoId = infoId, ListRowId = rowId
    };

    [Fact]
    public async Task Stamps_only_after_the_manifest_merge_and_flags_NotFound()
    {
        var log = new List<string>();
        var sink = new LinkQueueStampingSink(new RecordingSink { Log = log }, new StampCatalog(log));

        await sink.WriteAsync(new[] { Row("Downloaded"), Row("NotFound", rowId: 43), Row("AlreadyPresent", rowId: 44) }, CancellationToken.None);

        Assert.Equal(new[] { "merge", "stamp:3:42:False", "stamp:3:43:True", "stamp:3:44:False" }, log);
    }

    [Fact]
    public async Task A_failed_merge_stamps_nothing_so_the_row_is_offered_again()
    {
        var log = new List<string>();
        var sink = new LinkQueueStampingSink(new RecordingSink(fail: true) { Log = log }, new StampCatalog(log));

        await Assert.ThrowsAsync<InvalidOperationException>(() => sink.WriteAsync(new[] { Row("Downloaded") }, CancellationToken.None));
        Assert.Empty(log);
    }

    [Fact]
    public async Task Rows_without_a_queue_row_are_not_stamped()
    {
        var log = new List<string>();
        var sink = new LinkQueueStampingSink(new RecordingSink { Log = log }, new StampCatalog(log));

        await sink.WriteAsync(new[] { Row("Downloaded", infoId: null, rowId: null) }, CancellationToken.None);
        Assert.Equal(new[] { "merge" }, log);
    }

    // ------------------------------------------------------------------ credentials

    [Fact]
    public void A_missing_credential_names_the_setting_and_never_a_value()
    {
        var s = new FileDownloaderSettings { PlattsSftpUsername = "user-xyz", PlattsSftpPassword = "" };

        var ex = Assert.Throws<InvalidOperationException>(() => FileDownloaderCredentials.Resolve(s, "Platts"));

        Assert.Contains("PlattsSftpPassword", ex.Message);
        Assert.DoesNotContain("user-xyz", ex.Message);
    }

    [Fact]
    public void An_unresolved_SEE_DB_sentinel_counts_as_missing()
    {
        // Never send the literal "SEE_DB" to a vendor as a password.
        var s = new FileDownloaderSettings { PlattsSftpUsername = "u", PlattsSftpPassword = "SEE_DB" };
        Assert.Throws<InvalidOperationException>(() => FileDownloaderCredentials.Resolve(s, "Platts"));
    }

    [Fact]
    public void Wells_Fargo_authenticates_by_key_not_password()
    {
        var s = new FileDownloaderSettings { WellsFargoSftpUsername = "u", WellsFargoSftpPrivateKey = "-----BEGIN OPENSSH PRIVATE KEY-----" };
        var c = FileDownloaderCredentials.Resolve(s, "WellsFargo");
        Assert.Null(c.Password);
        Assert.NotNull(c.PrivateKey);
        Assert.Null(c.PrivateKeyPassphrase);
    }

    [Fact]
    public void An_unknown_credential_set_is_refused() =>
        Assert.Throws<InvalidOperationException>(() => FileDownloaderCredentials.Resolve(new FileDownloaderSettings(), "Nope"));
}
