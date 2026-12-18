using System.Text.RegularExpressions;
using FluentFTP;
using Microsoft.Extensions.Logging;
using Renci.SshNet;

namespace DataLoader.FileDownloader;

/// <summary>One entry of a remote directory listing.</summary>
public sealed record RemoteEntry(string Name, bool IsDirectory, long? SizeBytes);

/// <summary>
/// A connected FTP or SFTP session. One per enumeration, or one per transfer: neither
/// SSH.NET's <c>SftpClient</c> nor FluentFTP's <c>AsyncFtpClient</c> is safe for
/// concurrent operations.
/// </summary>
public interface IRemoteSession : IAsyncDisposable
{
    Task<IReadOnlyList<RemoteEntry>> ListAsync(string directory, CancellationToken cancellationToken);

    Task DownloadAsync(string remotePath, Stream destination, CancellationToken cancellationToken);
}

/// <summary>Opens sessions for a <see cref="ListingSource"/>. Faked in tests.</summary>
public interface IRemoteSessionFactory
{
    Task<IRemoteSession> OpenAsync(ListingSource source, CancellationToken cancellationToken);
}

/// <summary>
/// The four credential sets a <see cref="ListingSource"/> may name. They are flat settings
/// properties because <c>SEE_DB</c> resolution does not recurse — see
/// <see cref="FileDownloaderSettings"/>.
/// </summary>
public sealed record RemoteCredential(string Username, string? Password, string? PrivateKey, string? PrivateKeyPassphrase);

public static class FileDownloaderCredentials
{
    public static readonly IReadOnlyList<string> Known = new[] { "Platts", "Argus", "Spp", "WellsFargo" };

    /// <summary>
    /// Resolves a credential set by name. Throws — naming the SETTING, never a value — when
    /// the set is unknown or a required part is empty, which fails only the source using it.
    /// </summary>
    public static RemoteCredential Resolve(FileDownloaderSettings s, string credential)
    {
        RemoteCredential result = credential.ToLowerInvariant() switch
        {
            "platts" => new(Require(s.PlattsSftpUsername, nameof(s.PlattsSftpUsername)),
                            Require(s.PlattsSftpPassword, nameof(s.PlattsSftpPassword)), null, null),
            "argus" => new(Require(s.ArgusFtpUsername, nameof(s.ArgusFtpUsername)),
                           Require(s.ArgusFtpPassword, nameof(s.ArgusFtpPassword)), null, null),
            "spp" => new(Require(s.SppFtpUsername, nameof(s.SppFtpUsername)),
                         Require(s.SppFtpPassword, nameof(s.SppFtpPassword)), null, null),
            "wellsfargo" => new(Require(s.WellsFargoSftpUsername, nameof(s.WellsFargoSftpUsername)),
                                null,
                                Require(s.WellsFargoSftpPrivateKey, nameof(s.WellsFargoSftpPrivateKey)),
                                string.IsNullOrEmpty(s.WellsFargoSftpPrivateKeyPassphrase) ? null : s.WellsFargoSftpPrivateKeyPassphrase),
            _ => throw new InvalidOperationException(
                $"Unknown credential set '{credential}'. Known: {string.Join(", ", Known)}.")
        };
        return result;

        static string Require(string value, string setting)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Trim() == "SEE_DB")
                throw new InvalidOperationException(
                    $"Loaders:FileDownloader:{setting} is empty. Set it to SEE_DB in appsettings.json and " +
                    $"add core.Param ('FileDownloader','{setting}') — see sql/FileDownloader/004.");
            return value;
        }
    }
}

/// <summary>
/// Opens SSH.NET / FluentFTP sessions. Credentials reach the client libraries only; no
/// method builds a <c>user:pass@host</c> string, and nothing here logs a credential.
/// </summary>
public sealed class RemoteSessionFactory : IRemoteSessionFactory
{
    private readonly FileDownloaderSettings _settings;
    private readonly ILogger _logger;

    public RemoteSessionFactory(FileDownloaderSettings settings, ILogger logger)
    {
        _settings = settings;
        _logger = logger;
    }

    public async Task<IRemoteSession> OpenAsync(ListingSource source, CancellationToken cancellationToken)
    {
        var credential = FileDownloaderCredentials.Resolve(_settings, source.Credential);
        var timeout = TimeSpan.FromSeconds(Math.Max(1, _settings.TransferTimeoutSeconds));
        // RetryCount RETRIES, i.e. RetryCount + 1 attempts - the platform-wide meaning.
        var attempts = Math.Max(0, _settings.RetryCount) + 1;

        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return ListingSourceModes.Parse(source.Mode) switch
                {
                    FileAcquisitionMode.Sftp => await SftpSession.OpenAsync(source, credential, timeout, _logger, cancellationToken).ConfigureAwait(false),
                    FileAcquisitionMode.Ftp => await FtpSession.OpenAsync(source, credential, timeout, cancellationToken).ConfigureAwait(false),
                    var m => throw new InvalidOperationException($"Mode {m} is not a listing mode.")
                };
            }
            catch (Exception ex) when (attempt < attempts && !cancellationToken.IsCancellationRequested && IsTransientConnect(ex))
            {
                _logger.LogWarning(
                    "[FileDownloader] {Source}: connect attempt {Attempt}/{Max} to {Host} failed ({Error}); retrying",
                    source.Name, attempt, attempts, source.Host, ex.GetType().Name);
                await Task.Delay(TimeSpan.FromMilliseconds(_settings.RetryDelayMs * Math.Pow(2, attempt - 1)), cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    private static bool IsTransientConnect(Exception ex) =>
        ex is System.Net.Sockets.SocketException or TimeoutException or IOException
            or Renci.SshNet.Common.SshConnectionException or Renci.SshNet.Common.SshOperationTimeoutException
            or FluentFTP.Exceptions.FtpException { InnerException: System.Net.Sockets.SocketException or TimeoutException or IOException };

    private sealed class SftpSession : IRemoteSession
    {
        private readonly SftpClient _client;
        private readonly IDisposable? _key;

        private SftpSession(SftpClient client, IDisposable? key)
        {
            _client = client;
            _key = key;
        }

        public static async Task<IRemoteSession> OpenAsync(
            ListingSource source, RemoteCredential credential, TimeSpan timeout, ILogger logger, CancellationToken ct)
        {
            var port = source.Port > 0 ? source.Port : 22;
            AuthenticationMethod auth;
            PrivateKeyFile? keyFile = null;
            if (credential.PrivateKey is { } keyText)
            {
                using var keyStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(NormalizeKey(keyText)));
                keyFile = credential.PrivateKeyPassphrase is { } pass
                    ? new PrivateKeyFile(keyStream, pass)
                    : new PrivateKeyFile(keyStream);
                auth = new PrivateKeyAuthenticationMethod(credential.Username, keyFile);
            }
            else
            {
                auth = new PasswordAuthenticationMethod(credential.Username, credential.Password ?? string.Empty);
            }

            var info = new ConnectionInfo(source.Host, port, credential.Username, auth) { Timeout = timeout };
            var client = new SftpClient(info) { OperationTimeout = timeout };

            // Accept-and-log the host key, as the Platts and CME loaders do (no pinned known_hosts).
            client.HostKeyReceived += (_, e) =>
            {
                e.CanTrust = true;
                logger.LogDebug("[FileDownloader] {Source} SFTP host key {Fingerprint}", source.Name, e.FingerPrintSHA256);
            };

            try
            {
                await client.ConnectAsync(ct).ConfigureAwait(false);
                return new SftpSession(client, keyFile);
            }
            catch
            {
                client.Dispose();
                keyFile?.Dispose();
                throw;
            }
        }

        /// <summary>
        /// A key pasted into core.Param may arrive with literal <c>\n</c> sequences or Windows
        /// line endings; SSH.NET needs real LF-separated lines.
        /// </summary>
        internal static string NormalizeKey(string keyText) =>
            keyText.Replace("\\n", "\n").Replace("\r\n", "\n").Replace('\r', '\n').Trim() + "\n";

        public async Task<IReadOnlyList<RemoteEntry>> ListAsync(string directory, CancellationToken ct)
        {
            var entries = new List<RemoteEntry>();
            await foreach (var f in _client.ListDirectoryAsync(directory, ct).ConfigureAwait(false))
            {
                if (f.Name is "." or "..") continue;
                entries.Add(new RemoteEntry(f.Name, f.IsDirectory, f.IsDirectory ? null : f.Length));
            }
            return entries;
        }

        public async Task DownloadAsync(string remotePath, Stream destination, CancellationToken ct)
        {
            await using var remote = await _client.OpenAsync(remotePath, FileMode.Open, FileAccess.Read, ct).ConfigureAwait(false);
            await remote.CopyToAsync(destination, 81_920, ct).ConfigureAwait(false);
        }

        public ValueTask DisposeAsync()
        {
            try { if (_client.IsConnected) _client.Disconnect(); } catch { /* teardown noise */ }
            _client.Dispose();
            _key?.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FtpSession : IRemoteSession
    {
        private readonly AsyncFtpClient _client;

        private FtpSession(AsyncFtpClient client) => _client = client;

        public static async Task<IRemoteSession> OpenAsync(
            ListingSource source, RemoteCredential credential, TimeSpan timeout, CancellationToken ct)
        {
            var host = StripScheme(source.Host);
            var client = new AsyncFtpClient(host, credential.Username, credential.Password ?? string.Empty,
                source.Port > 0 ? source.Port : 21);
            client.Config.ConnectTimeout = (int)timeout.TotalMilliseconds;
            client.Config.ReadTimeout = (int)timeout.TotalMilliseconds;
            client.Config.DataConnectionReadTimeout = (int)timeout.TotalMilliseconds;
            client.Config.DataConnectionType = FtpDataConnectionType.AutoPassive;
            try
            {
                await client.Connect(ct).ConfigureAwait(false);
                return new FtpSession(client);
            }
            catch
            {
                await client.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>The original configured hosts as <c>ftp://host</c>; FluentFTP wants the bare host.</summary>
        internal static string StripScheme(string host) =>
            host.StartsWith("ftp://", StringComparison.OrdinalIgnoreCase) ? host[6..].TrimEnd('/') : host.TrimEnd('/');

        public async Task<IReadOnlyList<RemoteEntry>> ListAsync(string directory, CancellationToken ct)
        {
            var listing = await _client.GetListing(directory, ct).ConfigureAwait(false);
            return listing
                .Where(i => i.Type is FtpObjectType.File or FtpObjectType.Directory)
                // Argus's server returns names as 'ftpFiles\DATA\FWDNGIV\<file>'; the original
                // stripped that prefix by hand. Keep only the last segment, either separator.
                .Select(i => new RemoteEntry(LastSegment(i.Name), i.Type == FtpObjectType.Directory,
                                             i.Type == FtpObjectType.File && i.Size >= 0 ? i.Size : null))
                .Where(e => e.Name.Length > 0 && e.Name is not ("." or ".."))
                .ToList();
        }

        internal static string LastSegment(string name)
        {
            var cut = name.LastIndexOfAny(new[] { '/', '\\' });
            return cut >= 0 ? name[(cut + 1)..] : name;
        }

        public async Task DownloadAsync(string remotePath, Stream destination, CancellationToken ct)
        {
            if (!await _client.DownloadStream(destination, remotePath, token: ct).ConfigureAwait(false))
                throw new IOException($"FTP download of '{remotePath}' reported failure.");
        }

        public async ValueTask DisposeAsync()
        {
            try { await _client.DisposeAsync().ConfigureAwait(false); } catch { /* teardown noise */ }
        }
    }
}

/// <summary>Parsing and matching helpers for <see cref="ListingSource"/>.</summary>
public static class ListingSourceModes
{
    public static FileAcquisitionMode Parse(string mode) =>
        mode.Trim().ToLowerInvariant() switch
        {
            "sftp" => FileAcquisitionMode.Sftp,
            "ftp" => FileAcquisitionMode.Ftp,
            _ => throw new InvalidOperationException($"Listing source mode '{mode}' is not Sftp or Ftp.")
        };

    /// <summary>
    /// The original app's <c>%</c> filename convention, plus <c>regex:</c>. Matching is
    /// case-SENSITIVE for the <c>%</c> forms, as the original's
    /// <c>StartsWith</c>/<c>EndsWith</c>/<c>Equals</c> were.
    /// </summary>
    public static bool Matches(string pattern, string fileName)
    {
        if (string.IsNullOrEmpty(pattern)) return true;
        if (pattern.StartsWith("regex:", StringComparison.OrdinalIgnoreCase))
            return Regex.IsMatch(fileName, pattern[6..], RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(1));

        var starts = pattern.StartsWith('%');
        var ends = pattern.EndsWith('%');
        var core = pattern.Trim('%');
        return (starts, ends) switch
        {
            (false, true) => fileName.StartsWith(core, StringComparison.Ordinal),
            (true, false) => fileName.EndsWith(core, StringComparison.Ordinal),
            (true, true) => fileName.Contains(core, StringComparison.Ordinal),
            _ => fileName.Equals(pattern, StringComparison.Ordinal)
        };
    }

    /// <summary>True when the pattern names exactly one file (no wildcard, no regex).</summary>
    public static bool IsExactName(string pattern) =>
        !string.IsNullOrEmpty(pattern) && !pattern.Contains('%')
        && !pattern.StartsWith("regex:", StringComparison.OrdinalIgnoreCase);
}
