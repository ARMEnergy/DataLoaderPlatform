using System.Text;
using DataLoader.Core.Abstractions;
using DataLoader.Core.Pipeline;
using DataLoader.Core.Transforms;
using Microsoft.Extensions.Logging;

namespace DataLoader.ICE;

/// <summary>
/// ICE Clear Europe's prompt date charge parameters: one public CSV on
/// <c>www.ice.com</c>, loaded into <c>arm.PromptDateCharge</c> once per run
/// (docs/apis/ICE.md 4B).
///
/// <para>
/// This feed is NOT like the other 21 ICE feeds, which is why it has its own small
/// pipeline rather than an entry in <see cref="IceDescriptors.All"/>:
/// </para>
/// <list type="bullet">
///   <item>it is public — no SSO cookie, and none must be sent to another host;</item>
///   <item>it is on <c>www.ice.com</c>, so it does not spend the 30/min
///         <c>downloads.ice.com</c> budget, and it has no "No Files Available" sentinel
///         page to classify;</item>
///   <item>its URL carries no date: it is a CURRENT-STATE snapshot that ICE
///         overwrites, so there is no history to backfill and nothing to cache.</item>
/// </list>
/// <para>
/// The file is loaded AT MOST ONCE per US Central day: the key is stable for the day
/// (see <see cref="IcePromptDateChargeUnit.Key"/>). The write REPLACES only that
/// <c>ReportDate</c>, so one day's load can never touch another day's rows.
/// </para>
/// </summary>
public sealed class IcePromptDateChargeUnit : WorkUnit
{
    /// <summary>The run's US Central date. Stamped on every row.</summary>
    public required DateOnly ReportDate { get; init; }

    /// <summary>
    /// <c>ice:PromptDateCharge:{yyyy-MM-dd}</c>, STABLE for the whole Central day, so
    /// the feed loads AT MOST ONCE PER DAY (owner decision, 2026-12-15).
    /// <c>core.LoadLog</c> skips a key that is already recorded as a success, before
    /// any request is sent. So the first ICE run of the day that succeeds loads the
    /// file, and the day's other runs (ICE runs about 12 times a day) skip it. A
    /// FAILED attempt is not "done", so the next run retries it. If ICE changes the
    /// file later that day, the change lands in the next day's snapshot.
    /// </summary>
    public override string Key =>
        $"ice:{IceDescriptors.PromptDateChargeFeedId}:{IceTime.Iso(ReportDate)}";

    public override string DisplayName => $"ICE {IceDescriptors.PromptDateChargeFeedId} {IceTime.Iso(ReportDate)}";
}

/// <summary>Exactly one unit per run: today's (Central) snapshot.</summary>
public sealed class IcePromptDateChargeUnitProvider : IWorkUnitProvider<IcePromptDateChargeUnit>
{
    public Task<IReadOnlyList<IcePromptDateChargeUnit>> GetWorkUnitsAsync(LoaderRunContext context)
    {
        // StartedAtUtc, not ScheduleClockUtc: ReportDate is a data stamp ("the day the
        // file was read"), and data stamps stay on the start time (CLAUDE.md, scheduled time).
        IReadOnlyList<IcePromptDateChargeUnit> units = new[]
        {
            new IcePromptDateChargeUnit { ReportDate = IceTime.Today(context.StartedAtUtc) }
        };

        return Task.FromResult(units);
    }
}

/// <summary>
/// Downloads and parses <c>prompt_date_charge.csv</c>.
///
/// <para>
/// <b>Strict on purpose.</b> The write replaces the whole day, so a file that parses
/// to fewer rows than it holds would silently delete good data. Anything off fails
/// the unit and leaves the table untouched:
/// </para>
/// <list type="bullet">
///   <item>a required header is missing (an HTML error page, or ICE renamed a column);</item>
///   <item>a record has a different number of fields than the header (a comma inside
///         a value would shift every later column);</item>
///   <item>any non-blank cell does not convert, or a required one is blank;</item>
///   <item>the file has no data rows.</item>
/// </list>
/// <para>
/// A header the descriptor does not know is only WARNED about. That means ICE added a
/// column, which this loader can safely ignore until someone maps it.
/// </para>
/// </summary>
public sealed class IcePromptDateChargeReader : ISourceReader<IcePromptDateChargeUnit, IceRow>
{
    internal const string FileName = "prompt_date_charge.csv";

    private readonly HttpClient _http;
    private readonly IIceFileLog _fileLog;
    private readonly string _url;
    private readonly int _minRows;
    private readonly ILogger _logger;

    public IcePromptDateChargeReader(HttpClient http, IIceFileLog fileLog, string url, ILogger logger, int minRows = 0)
    {
        _http = http;
        _fileLog = fileLog;
        _url = url;
        _minRows = minRows;
        _logger = logger;
    }

    private static IceTableDescriptor Table => IceDescriptors.PromptDateChargeTable;

    public async Task<IReadOnlyList<IceRow>> ReadAsync(IcePromptDateChargeUnit unit, CancellationToken cancellationToken)
    {
        var fileContext = new IceFileContext(
            FeedId: IceDescriptors.PromptDateChargeFeedId,
            TradeDate: unit.ReportDate,
            FileName: FileName,
            TargetTable: Table.TableName,
            SizeBytes: null,
            RequestPath: _url);

        byte[] content;
        DateTimeOffset? lastModified;
        try
        {
            using var response = await _http.GetAsync(_url, HttpCompletionOption.ResponseContentRead, cancellationToken)
                .ConfigureAwait(false);

            // A public static file: anything but 2xx is a real failure. Transient codes
            // (5xx, 408, 429) were already retried by the client's policy.
            response.EnsureSuccessStatusCode();

            lastModified = response.Content.Headers.LastModified;
            content = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            await TryLogAsync(fileContext, "Failed", 0, ex.Message, cancellationToken).ConfigureAwait(false);
            throw;
        }

        fileContext = fileContext with { SizeBytes = content.LongLength };

        List<IceRow> rows;
        try
        {
            rows = Parse(content, unit.ReportDate, _url, _logger, _minRows);
        }
        catch (InvalidDataException ex)
        {
            await TryLogAsync(fileContext, "Malformed", 0, ex.Message, cancellationToken).ConfigureAwait(false);
            throw;
        }

        // Last-Modified is logged, not stored: it says how old ICE's copy is, which is
        // the first question when the numbers look stale.
        //
        // NOTE: FileLog records "Success" once the file PARSED, before the sink writes
        // (the same convention as IceSourceReader). If the replace proc then fails,
        // core.LoadLog holds the failure; FileLog alone does not.
        _logger.LogInformation(
            "ICE {Feed} {Date}: {Rows} row(s), {Bytes} bytes, file Last-Modified {LastModified}",
            IceDescriptors.PromptDateChargeFeedId, IceTime.Iso(unit.ReportDate), rows.Count, content.Length,
            lastModified?.ToString("u") ?? "(none)");

        await TryLogAsync(fileContext, "Success", rows.Count, null, cancellationToken).ConfigureAwait(false);
        return rows;
    }

    /// <summary>
    /// Parse the file into rows in descriptor order. Throws
    /// <see cref="InvalidDataException"/> for anything that would make the day's
    /// replace incomplete or wrong.
    /// </summary>
    internal static List<IceRow> Parse(
        byte[] content, DateOnly reportDate, string sourcePath, ILogger logger, int minRows = 0)
    {
        var records = IceDelimited.ParseRecords(Decode(content), ',');
        if (records.Count == 0)
            throw new InvalidDataException($"ICE {IceDescriptors.PromptDateChargeFeedId}: the file is empty.");

        var header = records[0];
        var headerMap = IceDelimited.BuildHeaderMap(header);
        var columns = Table.Columns;
        var indices = new int[columns.Count];

        for (var c = 0; c < columns.Count; c++)
        {
            var column = columns[c];
            if (column.Derived != IceDerived.None) { indices[c] = -1; continue; }

            indices[c] = column.SourceHeaders
                .Select(h => headerMap.TryGetValue(h, out var i) ? i : -1)
                .FirstOrDefault(i => i >= 0, -1);

            // EVERY mapped header is mandatory here, not only the required ones: a
            // renamed optional column would otherwise load NULL into that column on
            // every row and the replace would overwrite a good day with it.
            if (indices[c] < 0)
                throw new InvalidDataException(
                    $"ICE {IceDescriptors.PromptDateChargeFeedId}: header '{column.SourceHeaders[0]}' not found " +
                    $"(file starts '{Preview(content)}').");
        }

        var known = columns.SelectMany(c => c.SourceHeaders).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var name in headerMap.Keys.Where(h => !known.Contains(h)))
            logger.LogWarning("ICE {Feed}: the file has a column this loader does not map: '{Header}' (ignored)",
                IceDescriptors.PromptDateChargeFeedId, name);

        var reportDateValue = reportDate.ToDateTime(TimeOnly.MinValue);
        var path = sourcePath.Length <= 500 ? sourcePath : sourcePath[..500];
        var rows = new List<IceRow>(records.Count - 1);
        var problems = new List<string>();

        for (var r = 1; r < records.Count; r++)
        {
            var record = records[r];
            var line = r + 1;   // 1-based, counting the header

            if (record.Length != header.Length)
            {
                problems.Add($"line {line}: {record.Length} field(s), header has {header.Length}");
                continue;
            }

            var values = new object[columns.Count];
            for (var c = 0; c < columns.Count; c++)
            {
                var column = columns[c];
                switch (column.Derived)
                {
                    case IceDerived.ReportDate: values[c] = reportDateValue; continue;
                    case IceDerived.SourcePath: values[c] = path; continue;
                    case IceDerived.None: break;
                    default:
                        throw new InvalidOperationException(
                            $"{Table.TableName}: derived column kind {column.Derived} is not supplied by this reader.");
                }

                var raw = indices[c] >= 0 ? record[indices[c]] : string.Empty;

                if (!IceConvert.TryConvert(column.Type, raw, out var value))
                    problems.Add($"line {line}: {column.Name} '{raw}' is not a valid {column.SqlType}");
                else if (column.Required && value == DBNull.Value)
                    problems.Add($"line {line}: {column.Name} is blank");
                else if (value is string s && SqlTypeLength(column.SqlType) is int max && s.Length > max)
                    problems.Add($"line {line}: {column.Name} is {s.Length} chars, column holds {max}");

                values[c] = value ?? DBNull.Value;
            }

            rows.Add(new IceRow(values));
        }

        if (problems.Count > 0)
            throw new InvalidDataException(
                $"ICE {IceDescriptors.PromptDateChargeFeedId}: {problems.Count} problem(s), nothing written; " +
                string.Join("; ", problems.Take(5)) + (problems.Count > 5 ? "; …" : string.Empty));

        if (rows.Count == 0)
            throw new InvalidDataException(
                $"ICE {IceDescriptors.PromptDateChargeFeedId}: the file has a header but no data rows; " +
                "refusing to replace the day with nothing.");

        // A file cut off on a line boundary (served mid-overwrite) parses cleanly, so
        // only a floor catches it. 141 rows on 2026-12-15; 0 disables the check.
        if (minRows > 0 && rows.Count < minRows)
            throw new InvalidDataException(
                $"ICE {IceDescriptors.PromptDateChargeFeedId}: only {rows.Count} row(s), below PromptDateChargeMinRows=" +
                $"{minRows}; refusing to replace the day with a possibly truncated file.");

        return rows;
    }

    /// <summary><c>VARCHAR(n)</c> -> n, otherwise null.</summary>
    private static int? SqlTypeLength(string sqlType)
    {
        if (!sqlType.StartsWith("VARCHAR(", StringComparison.OrdinalIgnoreCase)) return null;
        return int.TryParse(sqlType.AsSpan(8, sqlType.Length - 9), out var n) ? n : null;
    }

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);

    /// <summary>
    /// UTF-8, BOM stripped (the live file starts with one). STRICT: an invalid byte
    /// (say a Windows-1252 '£') fails the file instead of landing as '?' in SQL.
    /// </summary>
    private static string Decode(byte[] content)
    {
        try
        {
            var text = StrictUtf8.GetString(content);
            return text.TrimStart('﻿');
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException(
                $"ICE {IceDescriptors.PromptDateChargeFeedId}: the file is not valid UTF-8 ({ex.Message}).", ex);
        }
    }

    /// <summary>The first few characters, for an error message about a body that is not the CSV.</summary>
    private static string Preview(byte[] content)
    {
        var text = Decode(content);
        text = text.Length <= 60 ? text : text[..60];
        return text.Replace('\r', ' ').Replace('\n', ' ');
    }

    /// <summary>FileLog writes are best-effort, as in <see cref="IceSourceReader"/>.</summary>
    private async Task TryLogAsync(
        IceFileContext file, string status, int rowCount, string? error, CancellationToken cancellationToken)
    {
        try
        {
            await _fileLog.UpsertAsync(file, status, rowCount, 0, error, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ICE: could not write FileLog row for {Feed}/{Date} ({Status})",
                file.FeedId, IceTime.Iso(file.TradeDate), status);
        }
    }
}

/// <summary>The snapshot's pipeline. The reader already emits sink rows, so the transform is the identity.</summary>
public sealed class IcePromptDateChargePipeline
    : LoaderPipelineBase<IcePromptDateChargeUnit, IceRow, IceRow>, IIcePipeline
{
    public IcePromptDateChargePipeline(
        IWorkUnitProvider<IcePromptDateChargeUnit> provider,
        ISourceReader<IcePromptDateChargeUnit, IceRow> source,
        ISink<IceRow> sink,
        ILoadLogRepository loadLog,
        IceSettings settings,
        ILogger logger)
        : base(IceModule.Id, provider, source, new IdentityTransformer<IceRow>(), sink, loadLog, settings, logger)
    {
    }

    public string FeedId => IceDescriptors.PromptDateChargeFeedId;
}
