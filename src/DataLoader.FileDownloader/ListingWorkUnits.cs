using System.Globalization;
using System.Text.RegularExpressions;
using DataLoader.Core.Abstractions;
using DataLoader.Core.Dispatcher;
using Microsoft.Extensions.Logging;

namespace DataLoader.FileDownloader;

/// <summary>Expands the path templates of a <see cref="ListingSource"/>.</summary>
public static class ListingTemplates
{
    // ONE pass over the TEMPLATE. Substituting {name} first and then scanning the result
    // would read a brace inside a vendor's file name as an unknown token.
    private static readonly Regex Token = new(@"\{(?<tok>name|stem|ext|run:(?<fmt>[^}]+)|dir(?<n>\d+))\}", RegexOptions.CultureInvariant);

    /// <summary>The run's start date in US Central — the date every template token uses.</summary>
    public static DateTime RunDateCentral(LoaderRunContext context) =>
        CentralTime.ToCentral(new DateTimeOffset(DateTime.SpecifyKind(context.StartedAtUtc, DateTimeKind.Utc))).DateTime;

    /// <summary>Replaces <c>{yyyy}</c>/<c>{MM}</c> in a remote directory.</summary>
    public static string ExpandDirectory(string template, DateTime runDateCentral) =>
        template.Replace("{yyyy}", runDateCentral.ToString("yyyy", CultureInfo.InvariantCulture))
                .Replace("{MM}", runDateCentral.ToString("MM", CultureInfo.InvariantCulture));

    /// <summary>Builds the destination name. Throws on an unknown or unmatched token.</summary>
    public static string LocalName(
        string template, string remoteName, IReadOnlyList<string> matchedDirs, DateTime runDateCentral)
    {
        var tpl = string.IsNullOrEmpty(template) ? "{name}" : template;

        // A brace left in the TEMPLATE once the known tokens are removed is a typo.
        if (Token.Replace(tpl, string.Empty).IndexOfAny(new[] { '{', '}' }) >= 0)
            throw new InvalidOperationException($"LocalFileName '{template}' has an unknown token.");

        return Token.Replace(tpl, m =>
        {
            var tok = m.Groups["tok"].Value;
            if (tok == "name") return remoteName;
            if (tok == "stem") return Path.GetFileNameWithoutExtension(remoteName);
            if (tok == "ext") return Path.GetExtension(remoteName);
            if (m.Groups["fmt"].Success) return runDateCentral.ToString(m.Groups["fmt"].Value, CultureInfo.InvariantCulture);

            var n = int.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture);
            if (n < 1 || n > matchedDirs.Count)
                throw new InvalidOperationException(
                    $"LocalFileName '{template}' uses {{dir{n}}} but the RemoteDirectory has {matchedDirs.Count} wildcard segment(s).");
            return matchedDirs[n - 1];
        });
    }

    /// <summary>Splits a remote directory into its segments.</summary>
    public static IReadOnlyList<string> Segments(string directory) =>
        directory.Split('/', StringSplitOptions.RemoveEmptyEntries);
}

/// <summary>
/// Enumerates one listing source: lists the remote directory (walking any <c>*</c>
/// segments), keeps the files matching <see cref="ListingSource.FilePattern"/>, and
/// creates one unit per file not already at the destination.
///
/// <para>⚠ The existence check happens HERE, not in the unit, because the destination
/// directories already hold the standalone app's whole history (Wells Fargo: 4,625 files
/// on 2026-12-11). As units, every one of those would open a <c>core.LoadLog</c> row on
/// the first run just to discover there was nothing to do.</para>
/// </summary>
public sealed class ListingWorkUnitProvider : IWorkUnitProvider<FileDownloadUnit>
{
    private readonly ListingSource _source;
    private readonly FileDownloaderSettings _settings;
    private readonly IRemoteSessionFactory _sessions;
    private readonly Func<string, bool> _fileExists;
    private readonly Func<string, bool> _directoryExists;
    private readonly ILogger _logger;

    public ListingWorkUnitProvider(
        ListingSource source,
        FileDownloaderSettings settings,
        IRemoteSessionFactory sessions,
        ILogger logger,
        Func<string, bool>? fileExists = null,
        Func<string, bool>? directoryExists = null)
    {
        _source = source;
        _settings = settings;
        _sessions = sessions;
        _logger = logger;
        _fileExists = fileExists ?? File.Exists;
        _directoryExists = directoryExists ?? Directory.Exists;
    }

    public async Task<IReadOnlyList<FileDownloadUnit>> GetWorkUnitsAsync(LoaderRunContext context)
    {
        var ct = context.CancellationToken;

        if (!IsDueThisRun(_source, context, out var why))
        {
            _logger.LogInformation("[FileDownloader] {Source}: not due this run ({Why}) — no units.", _source.Name, why);
            return Array.Empty<FileDownloadUnit>();
        }

        var mode = ListingSourceModes.Parse(_source.Mode);
        var runDate = ListingTemplates.RunDateCentral(context);
        var directory = ListingTemplates.ExpandDirectory(_source.RemoteDirectory, runDate);
        var segments = ListingTemplates.Segments(directory);

        // ⚠ Checked BEFORE connecting. File.Exists answers false for an unreachable or denied
        // share, so during a share outage every remote file would look new: 144 Wells Fargo
        // units, each opening a key-authenticated session to the bank and then failing.
        if (!_directoryExists(_source.DestinationPath))
            throw new DirectoryNotFoundException(
                $"{_source.Name}: destination '{_source.DestinationPath}' does not exist or is not reachable; nothing listed.");

        await using var session = await _sessions.OpenAsync(_source, ct).ConfigureAwait(false);

        var units = new List<FileDownloadUnit>();
        var alreadyPresent = 0;
        var listed = 0;

        await WalkAsync(session, "", segments, 0, new List<string>()).ConfigureAwait(false);

        _logger.LogInformation(
            "[FileDownloader] {Source}: {Listed} matching remote file(s), {Present} already at destination, {Units} to fetch",
            _source.Name, listed, alreadyPresent, units.Count);
        return units;

        async Task WalkAsync(IRemoteSession s, string prefix, IReadOnlyList<string> segs, int index, List<string> matched)
        {
            ct.ThrowIfCancellationRequested();

            // Copy literal segments until the next wildcard.
            while (index < segs.Count && segs[index] != "*")
            {
                prefix = $"{prefix}/{segs[index]}";
                index++;
            }

            var current = prefix.Length == 0 ? "/" : prefix;

            if (index < segs.Count)
            {
                // A '*' segment: recurse into every sub-directory.
                IReadOnlyList<RemoteEntry> dirs;
                try
                {
                    dirs = await s.ListAsync(current, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (matched.Count > 0 && !ct.IsCancellationRequested)
                {
                    // One unreadable sub-directory must not hide all its siblings (the
                    // original skipped an unreadable year the same way). The top level is
                    // NOT caught: if the root itself cannot be listed the source fails.
                    _logger.LogWarning("[FileDownloader] {Source}: cannot list {Dir} ({Error}); skipped",
                        _source.Name, current, ex.Message);
                    return;
                }

                var wildcard = matched.Count;   // which '*' this is, 0-based
                var filter = wildcard < _source.WildcardFilters.Count ? _source.WildcardFilters[wildcard] : string.Empty;

                foreach (var d in dirs.Where(e => e.IsDirectory && ListingSourceModes.Matches(filter, e.Name))
                                      .OrderBy(e => e.Name, StringComparer.Ordinal))
                {
                    matched.Add(d.Name);
                    await WalkAsync(s, $"{prefix}/{d.Name}", segs, index + 1, matched).ConfigureAwait(false);
                    matched.RemoveAt(matched.Count - 1);
                }
                return;
            }

            // Leaf directory. For an exact-name pattern the destination name is known before
            // listing, so a file already present costs no remote call at all — this is what
            // keeps the ~155-folder Platts history walk cheap.
            if (ListingSourceModes.IsExactName(_source.FilePattern) && _settings.SkipIfFileExists)
            {
                string? knownPath = null;
                try
                {
                    knownPath = DestinationFile.FullPath(_source.DestinationPath,
                        ListingTemplates.LocalName(_source.LocalFileName, _source.FilePattern, matched, runDate));
                }
                catch (InvalidOperationException)
                {
                    // An unusable folder name: fall through to the listing, which turns the
                    // file into a rejected unit rather than failing the source.
                }

                if (knownPath is not null && _fileExists(knownPath))
                {
                    listed++;
                    alreadyPresent++;
                    return;
                }
            }

            IReadOnlyList<RemoteEntry> entries;
            try
            {
                entries = await s.ListAsync(current, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (matched.Count > 0 && !ct.IsCancellationRequested)
            {
                _logger.LogWarning("[FileDownloader] {Source}: cannot list {Dir} ({Error}); skipped",
                    _source.Name, current, ex.Message);
                return;
            }

            foreach (var file in entries.Where(e => !e.IsDirectory))
            {
                if (!ListingSourceModes.Matches(_source.FilePattern, file.Name)) continue;
                listed++;

                string local, fullPath;
                try
                {
                    local = ListingTemplates.LocalName(_source.LocalFileName, file.Name, matched, runDate);
                    fullPath = DestinationFile.FullPath(_source.DestinationPath, local);
                }
                catch (InvalidOperationException ex)
                {
                    // ⚠ One unusable vendor name (':' '?' '|' '"' are legal on a Unix SFTP server)
                    // must not stop every other file of the source, every run. It becomes a
                    // unit that fails on its own, so it is reported, not silently skipped.
                    units.Add(new FileDownloadUnit
                    {
                        Mode = mode,
                        SourceName = _source.Name,
                        RemoteLocator = $"{current.TrimEnd('/')}/{file.Name}",
                        DestinationPath = _source.DestinationPath,
                        FileName = file.Name,
                        RejectedReason = ex.Message
                    });
                    continue;
                }

                if (_settings.SkipIfFileExists && _fileExists(fullPath))
                {
                    alreadyPresent++;
                    continue;
                }

                units.Add(new FileDownloadUnit
                {
                    Mode = mode,
                    SourceName = _source.Name,
                    RemoteLocator = $"{current.TrimEnd('/')}/{file.Name}",
                    DestinationPath = _source.DestinationPath,
                    FileName = local,
                    ExpectedSizeBytes = file.SizeBytes
                });
            }
        }
    }

    /// <summary>
    /// The <see cref="ListingSource.RunHoursCentral"/> gate. Uses the slot time
    /// (<see cref="LoaderRunContext.ScheduleClockUtc"/>), which is what CLAUDE.md requires
    /// for slot decisions; an on-demand request bypasses it, as IHSPointLogic's does.
    /// </summary>
    public static bool IsDueThisRun(ListingSource source, LoaderRunContext context, out string reason)
    {
        if (source.RunHoursCentral.Count == 0) { reason = "every run"; return true; }
        if (context.IsOnDemandRequest) { reason = "on-demand request"; return true; }

        var hour = CentralTime.ToCentral(
            new DateTimeOffset(DateTime.SpecifyKind(context.ScheduleClockUtc, DateTimeKind.Utc))).Hour;
        var due = source.RunHoursCentral.Contains(hour);
        reason = $"slot hour {hour:00} Central; RunHoursCentral [{string.Join(",", source.RunHoursCentral)}]";
        return due;
    }
}
