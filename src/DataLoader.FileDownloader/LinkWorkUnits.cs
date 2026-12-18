using DataLoader.Core.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DataLoader.FileDownloader;

/// <summary>
/// Builds a download URL from a source's <c>BaseURL</c> template and a queue row's
/// <c>Value</c>.
/// </summary>
public static class UrlTemplate
{
    /// <summary>
    /// <c>BaseURL</c> is a <see cref="string.Format(string,object?[])"/> template and
    /// <c>Value</c> is its <c>;</c>-delimited argument list — the original app's
    /// convention, kept so the 17 configured sources work unchanged.
    ///
    /// <para>⚠ A blank <c>Value</c> yields ZERO arguments, which is correct: several
    /// sources have a constant URL and store <c>''</c>. <c>"a;;b"</c> keeps the empty
    /// middle argument rather than dropping it, because argument POSITION is what the
    /// template binds to — silently collapsing it would shift every later one.</para>
    /// </summary>
    public static string Build(string baseUrl, string? value, string sourceName)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new InvalidOperationException($"Source '{sourceName}' has a blank BaseURL.");

        var args = string.IsNullOrEmpty(value)
            ? Array.Empty<object>()
            // No RemoveEmptyEntries: see the note above.
            : value.Split(';').Cast<object>().ToArray();

        try
        {
            return string.Format(baseUrl, args);
        }
        catch (FormatException ex)
        {
            // The vendor-agnostic failure here is a template/argument mismatch, and the
            // default message ("Index (zero based) must be greater than...") never says
            // which of 17 sources is at fault.
            throw new InvalidOperationException(
                $"Source '{sourceName}': BaseURL template and its {args.Length} Value " +
                $"argument(s) do not match. (A secret placeholder must be written " +
                $"{{{{secret:Name}}}} — doubled braces — to survive string.Format.)", ex);
        }
    }

    private static readonly System.Text.RegularExpressions.Regex SecretToken =
        new(@"\{secret:(?<name>[A-Za-z0-9_]+)\}", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Replaces each <c>{secret:Name}</c> in an already-formatted URL with
    /// <paramref name="lookup"/>(Name), URL-encoded.
    ///
    /// <para>🔒 Why: Link source 17 (Quantum CI) carried a live API token in plain text in
    /// <c>download.FileDownloader_Info.BaseURL</c>. Secrets belong in <c>core.Param</c>, so
    /// the BaseURL now says <c>token={{secret:QuantumToken}}</c>. <c>string.Format</c> turns
    /// the doubled braces into <c>{secret:QuantumToken}</c>, and this substitutes the value
    /// AFTER formatting — so the value is never parsed as a format string — and only at
    /// fetch time, so it never reaches a work unit, a log line or the manifest.</para>
    /// </summary>
    public static string ResolveSecrets(string url, Func<string, string> lookup) =>
        SecretToken.Replace(url, m => Uri.EscapeDataString(lookup(m.Groups["name"].Value)));
}

/// <summary>
/// Enumerates Link-mode work units: every pending row of every active source's queue.
///
/// <para>One unit per FILE, not per source. The standalone app loops files inside one
/// try/catch per source, so a single bad file ends that source's batch and nothing
/// records which files had already succeeded.</para>
/// </summary>
public sealed class LinkWorkUnitProvider : IWorkUnitProvider<FileDownloadUnit>
{
    private readonly IFileDownloaderCatalog _catalog;
    private readonly IOptions<FileDownloaderSettings> _options;
    private readonly ILogger<LinkWorkUnitProvider> _logger;

    public LinkWorkUnitProvider(
        IFileDownloaderCatalog catalog,
        IOptions<FileDownloaderSettings> options,
        ILogger<LinkWorkUnitProvider> logger)
    {
        _catalog = catalog;
        _options = options;
        _logger = logger;
    }

    public async Task<IReadOnlyList<FileDownloadUnit>> GetWorkUnitsAsync(LoaderRunContext context)
    {
        var settings = _options.Value;

        if (!settings.EnabledModes.Contains(
                nameof(FileAcquisitionMode.Link), StringComparer.OrdinalIgnoreCase))
        {
            _logger.LogInformation("[FileDownloader] Link mode is not in EnabledModes — no units.");
            return Array.Empty<FileDownloadUnit>();
        }

        // The old Link task ran usp_Sync_Download_Links via sqlcmd before the exe; without it
        // the date-driven queues (Vector, FileDownloader_Document) never gain new rows.
        // A failure here fails enumeration: draining a stale queue would look healthy while
        // silently fetching nothing new.
        if (!string.IsNullOrWhiteSpace(settings.LinkQueueSyncProcedure))
            await _catalog.SyncQueueAsync(settings.LinkQueueSyncProcedure, context.CancellationToken)
                .ConfigureAwait(false);

        var sources = await _catalog
            .GetActiveSourcesAsync(context.CancellationToken).ConfigureAwait(false);

        var units = new List<FileDownloadUnit>();
        var runToken = context.RunId.ToString("N");

        // ⚠ Nothing below fails ENUMERATION. A broken source (its queue view dropped, a NULL
        // FileName, a malformed template) becomes a unit that FAILS on its own, so it reaches
        // core.LoadLog and the failure e-mail while the other sources still run — the
        // standalone app's single process-wide try/catch is what let one bad source end a
        // whole batch.
        FileDownloadUnit Rejected(FileDownloaderInfo source, string what, string reason) => new()
        {
            Mode = FileAcquisitionMode.Link,
            SourceName = source.Name,
            RemoteLocator = string.Empty,
            DestinationPath = source.DestinationPath ?? string.Empty,
            FileName = what,
            InfoId = source.Id,
            RunToken = runToken,
            RejectedReason = reason
        };

        foreach (var source in sources)
        {
            context.CancellationToken.ThrowIfCancellationRequested();

            IReadOnlyList<FileDownloaderQueueRow> queue;
            try
            {
                queue = await _catalog
                    .GetQueueAsync(source.Id, context.CancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!context.CancellationToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "[FileDownloader] {Source}: cannot read its queue", source.Name);
                units.Add(Rejected(source, "(queue)", $"Cannot read the queue of source {source.Id} '{source.Name}': {ex.Message}"));
                continue;
            }

            foreach (var row in queue)
            {
                if (string.IsNullOrWhiteSpace(row.FileName) || string.IsNullOrWhiteSpace(source.DestinationPath))
                {
                    units.Add(Rejected(source, $"(row {row.Id})",
                        $"Queue row {row.Id} of '{source.Name}' has no FileName or the source has no DestinationPath."));
                    continue;
                }

                string url;
                try
                {
                    url = UrlTemplate.Build(source.BaseUrl, row.Value, source.Name);
                }
                catch (InvalidOperationException ex)
                {
                    units.Add(Rejected(source, row.FileName, ex.Message));
                    continue;
                }

                units.Add(new FileDownloadUnit
                {
                    Mode = FileAcquisitionMode.Link,
                    SourceName = source.Name,
                    RemoteLocator = url,
                    DestinationPath = source.DestinationPath,
                    FileName = row.FileName,
                    InfoId = source.Id,
                    ListRowId = row.Id,
                    RunToken = runToken,
                    FileDate = null
                });
            }

            _logger.LogInformation(
                "[FileDownloader] {Source}: {Count} pending", source.Name, queue.Count);
        }

        _logger.LogInformation(
            "[FileDownloader] enumerated {Units} Link unit(s) across {Sources} source(s)",
            units.Count, sources.Count);

        return units;
    }
}
