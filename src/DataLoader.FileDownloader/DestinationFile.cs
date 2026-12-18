namespace DataLoader.FileDownloader;

/// <summary>Outcome of one <see cref="DestinationFile.WriteAsync"/>.</summary>
public sealed record DestinationWriteResult(FileDownloadStatus Status, long SizeBytes);

/// <summary>
/// Writes a fetched file into its destination directory without ever leaving a partial
/// file under — or beside — the real name.
///
/// <para>⚠ The original app wrote straight to the final path and skipped any path that
/// already existed, so a transfer that died half way left a truncated file that every
/// later run treated as complete, forever. Here the bytes go to a uniquely named file in a
/// hidden <c>.partial\</c> sub-folder of the destination, the size is checked, and only then
/// is it renamed into place (same share, so the rename is atomic).</para>
///
/// <para>The sub-folder, not a suffix beside the real file, because a killed process (the
/// dispatcher kills a run past its deadline, and Platts months are up to 2.6 GB) never
/// reaches the cleanup, and a leftover <c>Pipeline Flows_2026_Nov.csv.x.partial</c> next to
/// the real files would match a consumer's prefix pattern. Leftovers older than
/// <see cref="StalePartialAge"/> are swept on the next write into that destination.</para>
/// </summary>
public static class DestinationFile
{
    public const string PartialFolderName = ".partial";
    private const string PartialSuffix = ".partial";

    /// <summary>A partial older than this cannot belong to a live transfer (the run deadline is 50 minutes).</summary>
    public static readonly TimeSpan StalePartialAge = TimeSpan.FromHours(12);

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>
    /// Rejects anything that is not a plain Windows file name. Remote listings and queue
    /// views supply these names, and a name like <c>..\..\x</c> or <c>C:\x</c> would
    /// otherwise write outside the destination share.
    /// </summary>
    public static void ValidateFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            throw new InvalidOperationException("Destination file name is blank.");

        if (fileName is "." or ".."
            || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains(':'))
        {
            throw new InvalidOperationException(
                $"Destination file name '{fileName}' is not a bare file name; refusing to write it.");
        }

        // Windows silently strips a trailing dot or space (so two names collide), and a
        // device name (NUL, CON.csv, ...) is not a file at all.
        if (fileName.EndsWith('.') || fileName.EndsWith(' ')
            || ReservedNames.Contains(Path.GetFileNameWithoutExtension(fileName).TrimEnd()))
        {
            throw new InvalidOperationException(
                $"Destination file name '{fileName}' is not usable on Windows (trailing dot/space or a device name).");
        }

        if (fileName.EndsWith(PartialSuffix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"Destination file name '{fileName}' ends in '{PartialSuffix}', which this loader reserves.");
    }

    /// <summary>Full destination path, after validating the name.</summary>
    public static string FullPath(string destinationPath, string fileName)
    {
        ValidateFileName(fileName);
        if (string.IsNullOrWhiteSpace(destinationPath))
            throw new InvalidOperationException($"No destination directory for '{fileName}'.");
        return Path.Combine(destinationPath, fileName);
    }

    /// <summary>Throws unless the destination directory exists and is reachable. It is never created.</summary>
    public static void RequireDirectory(string destinationPath)
    {
        if (string.IsNullOrWhiteSpace(destinationPath) || !Directory.Exists(destinationPath))
            throw new DirectoryNotFoundException(
                $"Destination directory '{destinationPath}' does not exist or is not reachable. " +
                "It is not created automatically: a missing share folder means misconfiguration or an outage.");
    }

    /// <summary>
    /// Runs <paramref name="copy"/> into a partial file, then moves it into place.
    /// </summary>
    /// <param name="copy">Writes the file's bytes into the stream it is given.</param>
    /// <param name="expectedSizeBytes">The remote size from a listing, when known. A mismatch fails.</param>
    /// <returns><see cref="FileDownloadStatus.AlreadyPresent"/> if another writer put the
    /// file in place first (the partial is discarded), else <see cref="FileDownloadStatus.Downloaded"/>.</returns>
    public static async Task<DestinationWriteResult> WriteAsync(
        string destinationPath,
        string fileName,
        Func<Stream, CancellationToken, Task> copy,
        long minimumBytes,
        long? expectedSizeBytes,
        CancellationToken cancellationToken)
    {
        var finalPath = FullPath(destinationPath, fileName);
        RequireDirectory(destinationPath);

        var partialDir = Path.Combine(destinationPath, PartialFolderName);
        var created = !Directory.Exists(partialDir);
        var dirInfo = Directory.CreateDirectory(partialDir);
        if (created)
        {
            try { dirInfo.Attributes |= FileAttributes.Hidden; } catch { /* cosmetic */ }
        }
        SweepStalePartials(partialDir);

        var partialPath = Path.Combine(partialDir, $"{fileName}.{Guid.NewGuid():N}{PartialSuffix}");
        try
        {
            long size;
            await using (var stream = new FileStream(
                             partialPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             bufferSize: 81_920, useAsync: true))
            {
                await copy(stream, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                size = stream.Length;
            }

            if (size < minimumBytes)
                throw new InvalidDataException(
                    $"'{fileName}' arrived with {size} byte(s), below MinimumFileBytes={minimumBytes}; discarded.");

            if (expectedSizeBytes is { } expected && expected >= 0 && size != expected)
                throw new InvalidDataException(
                    $"'{fileName}' arrived with {size} byte(s) but the listing reported {expected}; " +
                    "treated as a truncated transfer and discarded.");

            try
            {
                File.Move(partialPath, finalPath, overwrite: false);
            }
            catch (IOException) when (File.Exists(finalPath))
            {
                // Someone else (a re-run, an operator) placed the file between our check and
                // now. Never overwrite it: report it as present.
                TryDelete(partialPath);
                return new DestinationWriteResult(FileDownloadStatus.AlreadyPresent, new FileInfo(finalPath).Length);
            }

            return new DestinationWriteResult(FileDownloadStatus.Downloaded, size);
        }
        catch
        {
            TryDelete(partialPath);
            throw;
        }
    }

    private static void SweepStalePartials(string partialDir)
    {
        try
        {
            var cutoff = DateTime.UtcNow - StalePartialAge;
            foreach (var f in new DirectoryInfo(partialDir).EnumerateFiles("*" + PartialSuffix))
                if (f.LastWriteTimeUtc < cutoff) TryDelete(f.FullName);
        }
        catch { /* best effort: a leftover never matches a real name */ }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* best effort: a leftover never matches a real name */ }
    }
}
