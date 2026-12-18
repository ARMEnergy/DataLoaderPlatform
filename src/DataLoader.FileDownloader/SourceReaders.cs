using System.Collections.Concurrent;
using System.Net;
using System.Text;
using DataLoader.Core.Abstractions;
using DataLoader.Core.Configuration;
using Microsoft.Extensions.Logging;

namespace DataLoader.FileDownloader;

/// <summary>
/// Fetches one Link unit over HTTP and writes it to its destination.
///
/// <para>One manifest row per unit: <see cref="FileDownloadStatus.Downloaded"/>,
/// <see cref="FileDownloadStatus.AlreadyPresent"/> or <see cref="FileDownloadStatus.NotFound"/>.
/// Anything else — a non-success status, a timeout, an empty body — throws, so the unit
/// fails, its queue row stays unstamped, and the next run retries it. That is the original
/// app's behaviour too (it logged the error and left the row pending).</para>
/// </summary>
public sealed class LinkSourceReader : ISourceReader<FileDownloadUnit, FileDownloadRow>
{
    private readonly HttpClient _http;
    private readonly FileDownloaderSettings _settings;
    private readonly ISeeDbParamStore _params;
    private readonly ILogger _logger;
    private readonly Func<DateTime> _utcNow;
    private readonly ConcurrentDictionary<string, string> _secrets = new(StringComparer.Ordinal);

    public LinkSourceReader(
        HttpClient http, FileDownloaderSettings settings, ISeeDbParamStore paramStore, ILogger logger,
        Func<DateTime>? utcNow = null)
    {
        _http = http;
        _settings = settings;
        _params = paramStore;
        _logger = logger;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public async Task<IReadOnlyList<FileDownloadRow>> ReadAsync(FileDownloadUnit unit, CancellationToken ct)
    {
        if (unit.RejectedReason is { } rejected) throw new InvalidOperationException(rejected);

        var fullPath = DestinationFile.FullPath(unit.DestinationPath, unit.FileName);

        if (_settings.SkipIfFileExists && File.Exists(fullPath))
            return new[] { Row(unit, FileDownloadStatus.AlreadyPresent, new FileInfo(fullPath).Length) };

        _settings.LinkSources.TryGetValue(unit.SourceName, out var quirks);

        // Secrets are substituted HERE and only here: the resolved URL lives in this local and
        // the request message, never in the unit, a log line or the manifest.
        var url = UrlTemplate.ResolveSecrets(unit.RemoteLocator, ResolveSecret);

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (quirks is not null)
            foreach (var (name, value) in quirks.Headers)
                request.Headers.TryAddWithoutValidation(name, value);

        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

        var markers = quirks?.NotFoundBodyMarkers ?? new List<string>();

        // ⚠ A marker also counts on an ERROR status. NW Natural answers a missing document
        // with 302 -> sitecore/service/notfound.aspx -> HTTP 404 whose body says "Document
        // Not Found" (verified 2026-12-11). The original read the body before the status,
        // so those rows were stamped IsNotFound; throwing here instead would fail that unit
        // every hour for every day NW Natural did not publish.
        if (!response.IsSuccessStatusCode && markers.Count > 0
            && await ErrorBodyHasMarkerAsync(response, markers, quirks!.NotFoundBodyMaxBytes, ct).ConfigureAwait(false))
        {
            _logger.LogInformation("[FileDownloader] {Source}: {File} — HTTP {Status}, vendor reports no such document",
                unit.SourceName, unit.FileName, (int)response.StatusCode);
            return new[] { Row(unit, FileDownloadStatus.NotFound, 0) };
        }

        if (!response.IsSuccessStatusCode)
            // Status code only. HttpRequestException's own text is avoided because a future
            // runtime could include the URI, and this URI may carry a resolved secret.
            throw new HttpRequestException(
                $"{unit.SourceName}: HTTP {(int)response.StatusCode} {response.StatusCode} for " +
                $"{FileDownloadRow.SafeLocator(unit.RemoteLocator)}", null, response.StatusCode);

        try
        {
            var write = await DestinationFile.WriteAsync(
                unit.DestinationPath, unit.FileName,
                async (dest, token) =>
                {
                    // The per-attempt HTTP timeout ends when the HEADERS arrive (ResponseHeadersRead),
                    // so a body that stalls mid-transfer would otherwise hold a slot until the 45-minute
                    // work-unit budget. Each read gets TransferTimeoutSeconds instead.
                    await using var body = new IdleTimeoutStream(
                        await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false),
                        TimeSpan.FromSeconds(Math.Max(1, _settings.TransferTimeoutSeconds)));
                    await CopyWithNotFoundCheckAsync(body, dest, markers, quirks?.NotFoundBodyMaxBytes ?? 0, token)
                        .ConfigureAwait(false);
                },
                _settings.MinimumFileBytes, expectedSizeBytes: null, ct).ConfigureAwait(false);

            return new[] { Row(unit, write.Status, write.SizeBytes) };
        }
        catch (DocumentNotFoundException)
        {
            _logger.LogInformation("[FileDownloader] {Source}: {File} — vendor reports no such document",
                unit.SourceName, unit.FileName);
            return new[] { Row(unit, FileDownloadStatus.NotFound, 0) };
        }
    }

    /// <summary>
    /// Copies the body, first checking a small body for a "not found" marker. Only the
    /// first <paramref name="maxBytes"/> + 1 bytes are buffered: a body bigger than that is
    /// a real document and is streamed straight through.
    /// </summary>
    internal static async Task CopyWithNotFoundCheckAsync(
        Stream body, Stream destination, IReadOnlyList<string> markers, int maxBytes, CancellationToken ct)
    {
        if (markers.Count == 0 || maxBytes <= 0)
        {
            await body.CopyToAsync(destination, 81_920, ct).ConfigureAwait(false);
            return;
        }

        var head = new byte[maxBytes + 1];
        var filled = 0;
        while (filled < head.Length)
        {
            var n = await body.ReadAsync(head.AsMemory(filled), ct).ConfigureAwait(false);
            if (n == 0) break;
            filled += n;
        }

        if (filled <= maxBytes)
        {
            var text = Encoding.UTF8.GetString(head, 0, filled);
            if (markers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase)))
                throw new DocumentNotFoundException();
        }

        await destination.WriteAsync(head.AsMemory(0, filled), ct).ConfigureAwait(false);
        await body.CopyToAsync(destination, 81_920, ct).ConfigureAwait(false);
    }

    private static async Task<bool> ErrorBodyHasMarkerAsync(
        HttpResponseMessage response, IReadOnlyList<string> markers, int maxBytes, CancellationToken ct)
    {
        try
        {
            await CopyWithNotFoundCheckAsync(
                await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false),
                Stream.Null, markers, maxBytes, ct).ConfigureAwait(false);
            return false;
        }
        catch (DocumentNotFoundException)
        {
            return true;
        }
    }

    private string ResolveSecret(string name) =>
        _secrets.GetOrAdd(name, n =>
        {
            var value = _params.GetParam(FileDownloaderModule.Id, n);
            if (string.IsNullOrEmpty(value))
                throw new InvalidOperationException(
                    $"URL placeholder {{secret:{n}}} has no core.Param row ('{FileDownloaderModule.Id}','{n}').");
            return value;
        });

    private FileDownloadRow Row(FileDownloadUnit unit, FileDownloadStatus status, long size) => new()
    {
        SourceName = unit.SourceName,
        Mode = unit.Mode.ToString(),
        FileName = unit.FileName,
        DestinationPath = unit.DestinationPath,
        FileDate = unit.FileDate,
        SizeBytes = size,
        Status = status.ToString(),
        DownloadedAtUtc = _utcNow(),
        InfoId = unit.InfoId,
        ListRowId = unit.ListRowId,
        SourceLocator = FileDownloadRow.SafeLocator(unit.RemoteLocator)
    };

    private sealed class DocumentNotFoundException : Exception;
}

/// <summary>
/// Fetches one FTP/SFTP unit. Opens its own session (the client libraries are not safe for
/// concurrent use) and honours the source's <see cref="ListingSource.MaxConcurrentTransfers"/>
/// and <see cref="ListingSource.DelayBetweenTransfersMs"/>.
/// </summary>
public sealed class ListingSourceReader : ISourceReader<FileDownloadUnit, FileDownloadRow>
{
    private readonly ListingSource _source;
    private readonly FileDownloaderSettings _settings;
    private readonly IRemoteSessionFactory _sessions;
    private readonly SemaphoreSlim _gate;
    private readonly Func<DateTime> _utcNow;

    public ListingSourceReader(
        ListingSource source, FileDownloaderSettings settings, IRemoteSessionFactory sessions,
        Func<DateTime>? utcNow = null)
    {
        _source = source;
        _settings = settings;
        _sessions = sessions;
        _gate = new SemaphoreSlim(Math.Max(1, source.MaxConcurrentTransfers));
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public async Task<IReadOnlyList<FileDownloadRow>> ReadAsync(FileDownloadUnit unit, CancellationToken ct)
    {
        if (unit.RejectedReason is { } rejected) throw new InvalidOperationException(rejected);

        // Before connecting: a missing share must not cost a vendor login per file.
        DestinationFile.RequireDirectory(unit.DestinationPath);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            DestinationWriteResult write;
            await using (var session = await _sessions.OpenAsync(_source, ct).ConfigureAwait(false))
            {
                write = await DestinationFile.WriteAsync(
                    unit.DestinationPath, unit.FileName,
                    (dest, token) => session.DownloadAsync(unit.RemoteLocator, dest, token),
                    _settings.MinimumFileBytes, unit.ExpectedSizeBytes, ct).ConfigureAwait(false);
            }

            if (_source.DelayBetweenTransfersMs > 0)
                await Task.Delay(_source.DelayBetweenTransfersMs, ct).ConfigureAwait(false);

            var scheme = unit.Mode.ToString().ToLowerInvariant();
            return new[]
            {
                new FileDownloadRow
                {
                    SourceName = unit.SourceName,
                    Mode = unit.Mode.ToString(),
                    FileName = unit.FileName,
                    DestinationPath = unit.DestinationPath,
                    FileDate = unit.FileDate,
                    SizeBytes = write.SizeBytes,
                    Status = write.Status.ToString(),
                    DownloadedAtUtc = _utcNow(),
                    SourceLocator = $"{scheme}://{RemoteSessionFactoryHost(_source.Host)}{unit.RemoteLocator}"
                }
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string RemoteSessionFactoryHost(string host) =>
        host.Contains("://", StringComparison.Ordinal) ? host[(host.IndexOf("://", StringComparison.Ordinal) + 3)..].TrimEnd('/') : host;
}

/// <summary>
/// Read-only wrapper that fails a read making no progress for <c>idle</c>, with a
/// <see cref="TimeoutException"/> that says so (not a bare cancellation, which the pipeline
/// would report as "cancelled before completion").
/// </summary>
internal sealed class IdleTimeoutStream(Stream inner, TimeSpan idle) : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(idle);
        try
        {
            return await inner.ReadAsync(buffer, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"No data received for {idle.TotalSeconds:F0}s (TransferTimeoutSeconds); transfer abandoned.");
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }

    public override ValueTask DisposeAsync() => inner.DisposeAsync();
}
