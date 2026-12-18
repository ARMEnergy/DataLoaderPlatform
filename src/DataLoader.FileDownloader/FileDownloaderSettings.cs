using DataLoader.Core.Configuration;

namespace DataLoader.FileDownloader;

/// <summary>
/// Settings for the FileDownloader loader, bound from <c>Loaders:FileDownloader</c> via
/// <c>AddLoaderSettings&lt;FileDownloaderSettings&gt;</c>.
///
/// <para>This loader is the DataLoaderPlatform port of the standalone
/// <c>etl-tools/FileDownloader</c> console app (GitLab
/// <c>arm-energy/armfin/etl-tools</c>). It is a FETCHER: its product is files on the
/// AssetRisk shares, which <c>ExcelParser</c> and <c>API_Loader</c> consume. The rows it
/// merges are a manifest of what was fetched, not the file contents.</para>
///
/// <para><see cref="LoaderSettingsBase.ConnectionString"/> points at <b>Mako</b>, whose
/// <c>download</c> schema already holds this app's catalogue
/// (<c>download.FileDownloader_Info</c>), work-queue views
/// (<c>download.v_*_Not_Downloaded</c>) and per-source document tables. None of those are
/// modified by this port.</para>
///
/// <para>⚠ Every list here defaults to EMPTY. The configuration binder APPENDS to a
/// pre-populated list rather than replacing it, so a class default of
/// <c>["Link","Sftp","Ftp"]</c> plus an appsettings value of <c>["Link"]</c> would bind to
/// all four entries — a mode could never be switched off in config.</para>
/// </summary>
public sealed class FileDownloaderSettings : LoaderSettingsBase
{
    /// <summary>
    /// Which acquisition modes run: any of <c>Link</c>, <c>Sftp</c>, <c>Ftp</c>. Replaces
    /// the original app's single command-line argument (<c>1</c>=Link, <c>3</c>=SFTP,
    /// <c>4</c>=FTP) and its practice of enabling sources by commenting code in and out.
    /// A listing source runs only if its mode is here AND its own
    /// <see cref="ListingSource.Enabled"/> is true.
    ///
    /// <para>The original's mode <c>2</c> (Click, Selenium) is deliberately NOT ported
    /// (decision 2026-12-11): its only live target, Alliance Pipeline, moved to Link
    /// source 19 and the Click task had been failing daily.</para>
    /// </summary>
    public List<string> EnabledModes { get; set; } = new();

    /// <summary>
    /// Keep the original app's <c>File.Exists(destination)</c> check. A file already at the
    /// destination is not fetched again: a listing source does not even create a work unit
    /// for it, and a Link unit records it as <see cref="FileDownloadStatus.AlreadyPresent"/>
    /// and stamps its queue row.
    ///
    /// <para>⚠ Must stay true. <c>core.LoadLog</c> starts EMPTY for this loader, so with it
    /// off the first run would re-fetch every file the standalone app ever downloaded —
    /// 4,625 Wells Fargo files alone on 2026-12-11.</para>
    /// </summary>
    public bool SkipIfFileExists { get; set; } = true;

    /// <summary>
    /// A fetched file smaller than this is a failed fetch, not a legitimate file: it is
    /// discarded and the unit fails so the next run retries. Vendor sites commonly answer
    /// HTTP 200 with an empty body. Set to 0 to accept empty files.
    /// </summary>
    public long MinimumFileBytes { get; set; } = 1;

    /// <summary>Per-attempt HTTP timeout for Link downloads (see <c>PerAttemptHttpTimeout</c>).</summary>
    public int HttpTimeoutSeconds { get; set; } = 120;

    /// <summary>
    /// Connect / read timeout for one FTP or SFTP operation, in seconds. Separate from
    /// <c>WorkUnitTimeoutSeconds</c>, which bounds the whole unit.
    /// </summary>
    public int TransferTimeoutSeconds { get; set; } = 300;

    /// <summary>
    /// Stored procedure run once at the start of every Link pass, before the queue is read.
    /// It tops up the date-driven queue tables (Vector, FileDownloader_Document) — the old
    /// <c>\ETL Tools\FileDownloader Link</c> task ran it via <c>sqlcmd</c> before the exe.
    /// Must be <c>download.</c>-qualified. Empty skips it.
    /// </summary>
    public string LinkQueueSyncProcedure { get; set; } = "download.usp_Sync_Download_Links";

    /// <summary>
    /// Per-Link-source request quirks, keyed by <c>download.FileDownloader_Info.Name</c>.
    /// The original hardcoded these with <c>if (fdName == "GasQuest Gulf South")</c>
    /// branches; here they are data. A source not listed gets a plain GET.
    /// </summary>
    public Dictionary<string, LinkSourceOptions> LinkSources { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The FTP/SFTP directory-listing sources. See <see cref="ListingSource"/>.</summary>
    public List<ListingSource> ListingSources { get; set; } = new();

    // -----------------------------------------------------------------------------
    // Credentials.
    //
    // ⚠ FLAT, TOP-LEVEL STRING PROPERTIES BY NECESSITY. SeeDbSettingsResolver resolves the
    // "SEE_DB" sentinel by reflecting over the settings type's own public string properties
    // and does NOT recurse, so a credential nested inside ListingSources would silently stay
    // the literal "SEE_DB" and be sent to the vendor as the password. A ListingSource names
    // its credential SET (Platts / Argus / Spp / WellsFargo) instead; see
    // FileDownloaderCredentials.
    //
    // Class defaults are EMPTY, and appsettings sets "SEE_DB" only for the sets an enabled
    // source uses: SEE_DB resolution fails the whole loader at startup when a row is missing,
    // and a disabled source must not be able to do that. An enabled source whose credential
    // is still empty fails its own pipeline with a message naming the setting.
    //
    // FileDownloader reads ONLY its own core.Param rows (LoaderName='FileDownloader'), like
    // every loader. The Platts and Argus values are the SAME vendor accounts as the Platts
    // and Argus loaders, copied row-to-row by sql/FileDownloader/004 — so a rotation must
    // update both loaders' rows.
    // -----------------------------------------------------------------------------

    /// <summary>Platts SFTP user (core.Param FileDownloader/PlattsSftpUsername).</summary>
    public string PlattsSftpUsername { get; set; } = string.Empty;

    /// <summary>Platts SFTP password.</summary>
    public string PlattsSftpPassword { get; set; } = string.Empty;

    /// <summary>Argus FTP user.</summary>
    public string ArgusFtpUsername { get; set; } = string.Empty;

    /// <summary>Argus FTP password.</summary>
    public string ArgusFtpPassword { get; set; } = string.Empty;

    /// <summary>SPP FTP user. The SPP server is anonymous FTP, so this is not a secret.</summary>
    public string SppFtpUsername { get; set; } = "anonymous";

    /// <summary>SPP FTP password: by anonymous-FTP convention a contact e-mail address.</summary>
    public string SppFtpPassword { get; set; } = string.Empty;

    /// <summary>Wells Fargo SFTP user.</summary>
    public string WellsFargoSftpUsername { get; set; } = string.Empty;

    /// <summary>
    /// Wells Fargo SFTP private key — the key TEXT (OpenSSH or PEM, including the
    /// <c>-----BEGIN ...-----</c> lines), not a path. Lives in core.Param like every other
    /// secret (decision 2026-12-11); the legacy app read it from a file on the share.
    /// </summary>
    public string WellsFargoSftpPrivateKey { get; set; } = string.Empty;

    /// <summary>Passphrase for <see cref="WellsFargoSftpPrivateKey"/>; empty when the key is unencrypted.</summary>
    public string WellsFargoSftpPrivateKeyPassphrase { get; set; } = string.Empty;
}

/// <summary>Request quirks for one Link source.</summary>
public sealed class LinkSourceOptions
{
    /// <summary>Extra request headers (GasQuest refuses a bare GET).</summary>
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Body texts meaning "this document does not exist", for sites that answer a missing
    /// document with HTTP 200 and an error page (Vector: <c>File not found</c>, NW Natural:
    /// <c>Document Not Found</c>). A match records the row as
    /// <see cref="FileDownloadStatus.NotFound"/> and stamps <c>IsNotFound</c>, exactly as
    /// the original did. Only bodies up to <see cref="NotFoundBodyMaxBytes"/> are inspected,
    /// so a real document is never read into memory to be searched.
    /// </summary>
    public List<string> NotFoundBodyMarkers { get; set; } = new();

    /// <summary>Largest body inspected for <see cref="NotFoundBodyMarkers"/>.</summary>
    public int NotFoundBodyMaxBytes { get; set; } = 262_144;
}

/// <summary>
/// One FTP/SFTP source whose files are discovered by listing a remote directory.
///
/// <para>Path templates. <see cref="RemoteDirectory"/> may contain <c>{yyyy}</c> and
/// <c>{MM}</c> (the run's start date, US Central) and whole-segment <c>*</c> wildcards,
/// each matching any one sub-directory. <see cref="LocalFileName"/> may use
/// <c>{name}</c> (remote file name), <c>{stem}</c>, <c>{ext}</c> (with its dot),
/// <c>{dir1}</c>..<c>{dirN}</c> (the directory names the wildcards matched, in order) and
/// <c>{run:FORMAT}</c> (the run's start date, US Central, in a .NET date format).</para>
/// </summary>
public sealed class ListingSource
{
    /// <summary>Source name: the manifest's <c>SourceName</c> and part of every unit key. Never rename a live source.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary><c>Sftp</c> or <c>Ftp</c>.</summary>
    public string Mode { get; set; } = string.Empty;

    public bool Enabled { get; set; }

    public string Host { get; set; } = string.Empty;

    /// <summary>0 = protocol default (22 SFTP, 21 FTP).</summary>
    public int Port { get; set; }

    /// <summary>Credential set: <c>Platts</c>, <c>Argus</c>, <c>Spp</c> or <c>WellsFargo</c>.</summary>
    public string Credential { get; set; } = string.Empty;

    public string RemoteDirectory { get; set; } = "/";

    /// <summary>
    /// One filter per <c>*</c> segment of <see cref="RemoteDirectory"/>, in order, with the
    /// same syntax as <see cref="FilePattern"/>; an empty or missing entry matches every
    /// sub-directory.
    ///
    /// <para>⚠ Load-bearing for Platts: its History folder goes back to 2005, but the
    /// original only ever walked 2014 onward. A bare <c>*</c> found 108 extra month files of
    /// 200-500 MB each (~40 GB) on 2026-12-11 that the share has never held and that
    /// ExcelParser would then ingest.</para>
    /// </summary>
    public List<string> WildcardFilters { get; set; } = new();

    /// <summary>
    /// File filter. The original app's <c>%</c> convention, kept verbatim:
    /// <c>PREFIX%</c> = starts-with, <c>%SUFFIX</c> = ends-with, bare = exact name, empty =
    /// every file. <c>regex:...</c> is a case-insensitive regular expression.
    /// </summary>
    public string FilePattern { get; set; } = string.Empty;

    /// <summary>UNC or local directory the files land in. Must already exist.</summary>
    public string DestinationPath { get; set; } = string.Empty;

    /// <summary>Destination name template; see the class note. Default keeps the remote name.</summary>
    public string LocalFileName { get; set; } = "{name}";

    /// <summary>
    /// US Central hours (0-23) this source runs in. Empty = every run. Matched against the
    /// run's scheduled slot (else its start) — the IHSPointLogic <c>RunHoursCST</c> rule —
    /// and bypassed by an on-demand request, which runs every enabled source.
    /// </summary>
    public List<int> RunHoursCentral { get; set; } = new();

    /// <summary>Transfers in flight at once against this source (SSH/FTP clients are per transfer).</summary>
    public int MaxConcurrentTransfers { get; set; } = 1;

    /// <summary>Pause after each transfer. The original slept 10s between FTP downloads.</summary>
    public int DelayBetweenTransfersMs { get; set; }
}
