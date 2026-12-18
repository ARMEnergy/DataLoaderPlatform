using DataLoader.Core.Abstractions;

namespace DataLoader.FileDownloader;

/// <summary>
/// How a file is acquired. Numbered after the standalone <c>etl-tools/FileDownloader</c>
/// console app's command-line argument. Its <c>2</c> (Click, Selenium) is deliberately not
/// ported — see <see cref="FileDownloaderSettings.EnabledModes"/>.
/// </summary>
public enum FileAcquisitionMode
{
    /// <summary>Arg <c>1</c>. URL built from a SQL template plus parameters, fetched over HTTP.</summary>
    Link = 1,

    /// <summary>Arg <c>3</c>. SSH.NET, password or private-key auth.</summary>
    Sftp = 3,

    /// <summary>Arg <c>4</c>. FluentFTP.</summary>
    Ftp = 4
}

/// <summary>What happened to one file. Persisted as <c>download.FileDownloader_File.Status</c>.</summary>
public enum FileDownloadStatus
{
    /// <summary>Fetched and written to the destination this run.</summary>
    Downloaded = 0,

    /// <summary>Already present at the destination; nothing was fetched. See
    /// <see cref="FileDownloaderSettings.SkipIfFileExists"/>.</summary>
    AlreadyPresent = 1,

    /// <summary>
    /// The source answered "no such document" — a legitimate empty read, not a failure.
    /// Mirrors the original app's <c>IsNotFound</c> flag: a report that has not been
    /// published must not fail the run or alert anyone.
    /// </summary>
    NotFound = 2
}

/// <summary>
/// One file to acquire = one work unit = one transfer.
///
/// <para>The granularity matters: the standalone app looped over files inside a single
/// process-wide try/catch, so one bad file could end the batch and nothing recorded which
/// files had succeeded. One unit per file gives each file its own
/// <c>core.LoadLog</c> row, its own retry, and its own skip on re-run.</para>
/// </summary>
public sealed class FileDownloadUnit : WorkUnit
{
    public required FileAcquisitionMode Mode { get; init; }

    /// <summary>Logical source name — <c>WellsFargo</c>, <c>ERCOT Documents</c>, …</summary>
    public required string SourceName { get; init; }

    /// <summary>
    /// Remote locator: for Link the URL with any <c>{secret:Name}</c> placeholder still
    /// UNRESOLVED (the secret is substituted only at fetch time, so it never reaches a
    /// unit, a log line or the manifest); for Ftp/Sftp the remote path.
    /// </summary>
    public required string RemoteLocator { get; init; }

    /// <summary>Destination directory the file lands in.</summary>
    public required string DestinationPath { get; init; }

    /// <summary>Destination file name (a bare name, validated before any write).</summary>
    public required string FileName { get; init; }

    /// <summary><c>download.FileDownloader_Info.Id</c> for Link units; null for the other modes.</summary>
    public int? InfoId { get; init; }

    /// <summary>Row id in the source's queue, stamped back on success. Link only.</summary>
    public int? ListRowId { get; init; }

    /// <summary>Publication date where the source has one; always null today (see <see cref="Key"/>).</summary>
    public DateTime? FileDate { get; init; }

    /// <summary>Remote size from the listing, for a completeness check. Ftp/Sftp only; null when unknown.</summary>
    public long? ExpectedSizeBytes { get; init; }

    /// <summary>The run id, for Link units only — see <see cref="Key"/>.</summary>
    public string? RunToken { get; init; }

    /// <summary>
    /// Set when enumeration found something it cannot fetch (an unusable remote file name,
    /// a Link source whose queue cannot be read). The unit then FAILS on its own in the
    /// reader, so the problem reaches <c>core.LoadLog</c> and the failure e-mail without
    /// stopping every other file of the source.
    /// </summary>
    public string? RejectedReason { get; init; }

    /// <summary>
    /// Identity for <c>core.LoadLog</c>.
    ///
    /// <para><b>Link units are RUN-scoped:</b> <c>(InfoId, ListRowId, FileName, RunId)</c>.
    /// For Link the queue view (<c>DateDownloaded IS NULL</c>) is the record of what is
    /// done, and a pending row must be fetched whenever the view offers it. A permanent
    /// LoadLog key would be a second "done" record the queue knows nothing about: resetting
    /// a row's <c>DateDownloaded</c> (the runbook's re-fetch), clearing <c>IsNotFound</c>,
    /// or the sync proc re-queuing a name would all be skipped silently, forever, with the
    /// run reporting success. Nothing is fetched twice: a stamped row is no longer offered,
    /// and a file already on disk is <see cref="FileDownloadStatus.AlreadyPresent"/>.
    /// The queue is small (pending rows only), so the LoadLog cost is a few rows a run.</para>
    ///
    /// <para><b>Listing units are permanent:</b> <c>(Mode, SourceName, FileName)</c> with
    /// no run token — there is no queue, a published file is immutable, and a run token
    /// would re-download the back catalogue every run. The key is the DESTINATION name (the
    /// manifest's unique key), not the remote path: SPP republishes <c>GenMix365.csv</c>
    /// at one remote path daily and the run date in the local name keeps one copy per day.
    /// ⚠ So changing a source's <c>LocalFileName</c> re-keys — and re-fetches — its whole
    /// history, and changing its <c>DestinationPath</c> does NOT re-fetch anything (the
    /// keys are already settled).</para>
    /// </summary>
    public override string Key => Mode == FileAcquisitionMode.Link
        ? $"link:info={InfoId};row={ListRowId};file={FileName};run={RunToken}"
        : $"{Mode.ToString().ToLowerInvariant()}:{SourceName}:{FileName}";

    public override string DisplayName => $"{SourceName} [{Mode}] {FileName}";
}
