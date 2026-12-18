using DataLoader.Core.Abstractions;
using DataLoader.Core.Configuration;
using DataLoader.Core.Hosting;
using DataLoader.Core.Pipeline;
using DataLoader.Core.Resilience;
using DataLoader.Core.Transforms;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DataLoader.FileDownloader;

/// <summary>Marker so <see cref="FileDownloaderModule.RunAsync"/> can enumerate the pipelines.</summary>
public interface IFileDownloaderPipeline : ILoaderPipeline
{
    /// <summary><c>Link</c>, or a listing source's name.</summary>
    string PipelineId { get; }
}

/// <summary>One closed pipeline over the platform's standard ETL loop.</summary>
public sealed class FileDownloaderPipeline
    : LoaderPipelineBase<FileDownloadUnit, FileDownloadRow, FileDownloadRow>, IFileDownloaderPipeline
{
    public FileDownloaderPipeline(
        string pipelineId,
        IWorkUnitProvider<FileDownloadUnit> provider,
        ISourceReader<FileDownloadUnit, FileDownloadRow> source,
        ISink<FileDownloadRow> sink,
        ILoadLogRepository loadLog,
        FileDownloaderSettings settings,
        ILogger logger)
        : base(FileDownloaderModule.Id, provider, source, new IdentityTransformer<FileDownloadRow>(),
               sink, loadLog, settings, logger)
    {
        PipelineId = pipelineId;
    }

    public string PipelineId { get; }
}

/// <summary>
/// Plugin entry point for FileDownloader — the port of the standalone
/// <c>etl-tools/FileDownloader</c>.
///
/// <para>One pipeline for Link mode plus one per enabled <see cref="ListingSource"/>, run
/// in sequence and aggregated, as Platts does with its feeds. Separate pipelines are what
/// let one vendor's outage fail only that vendor: an SFTP server that refuses the
/// connection fails its own enumeration, and the Link queue still drains.</para>
/// </summary>
public sealed class FileDownloaderModule : ILoaderModule
{
    public const string Id = "FileDownloader";
    public const string HttpClientName = "FileDownloader.Link";

    public string LoaderId => Id;
    public string DisplayName => "FileDownloader (Link HTTP queue + SFTP/FTP listing sources)";

    public void RegisterServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddLoaderSettings<FileDownloaderSettings>(configuration, Id);

        services.AddHttpClient(HttpClientName, client =>
        {
            // ⚠ The budget lives in the per-attempt policy below, not here: a
            // client.Timeout would bound every retry together (the EIA/IHS defect).
            client.Timeout = Timeout.InfiniteTimeSpan;
        })
        // 🔒 IHttpClientFactory's default handlers log the full request URI, and a Link URL
        // may carry a resolved {secret:...} (Quantum's token). EnergyAspects leaked its key
        // exactly this way.
        .RemoveAllLoggers()
        .AddPolicyHandler((sp, _) =>
        {
            var s = sp.GetRequiredService<IOptions<FileDownloaderSettings>>().Value;
            var retry = RetryPolicyFactory.BuildHttpRetryPolicy(s.RetryCount, s.RetryDelayMs);
            return PerAttemptHttpTimeout.Wrap(retry, s.HttpTimeoutSeconds);
        });

        services.AddSingleton<IFileDownloaderCatalog, SqlFileDownloaderCatalog>();
        services.AddSingleton<IRemoteSessionFactory>(sp => new RemoteSessionFactory(
            sp.GetRequiredService<IOptions<FileDownloaderSettings>>().Value,
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("FileDownloader.Remote")));
    }

    /// <summary>
    /// Builds the enabled pipelines for this run. Built per run rather than registered,
    /// because the listing sources are a config LIST: DI registration would need their
    /// count before the options are bound.
    /// </summary>
    internal static IReadOnlyList<IFileDownloaderPipeline> BuildPipelines(IServiceProvider sp, ILogger logger)
    {
        var options = sp.GetRequiredService<IOptions<FileDownloaderSettings>>();
        var settings = options.Value;
        var loggerFactory = sp.GetRequiredService<ILoggerFactory>();
        var loadLog = sp.GetRequiredService<ILoadLogRepository>();
        var modes = new HashSet<string>(settings.EnabledModes, StringComparer.OrdinalIgnoreCase);

        foreach (var unknown in modes.Where(m => !Enum.TryParse<FileAcquisitionMode>(m, true, out _)))
            logger.LogWarning("[FileDownloader] EnabledModes entry '{Mode}' is not Link, Sftp or Ftp — ignored", unknown);

        var pipelines = new List<IFileDownloaderPipeline>();
        var manifest = new FileDownloaderFileSink(options, loggerFactory.CreateLogger<FileDownloaderFileSink>());

        if (modes.Contains(nameof(FileAcquisitionMode.Link)))
        {
            var catalog = sp.GetRequiredService<IFileDownloaderCatalog>();
            pipelines.Add(new FileDownloaderPipeline(
                "Link",
                new LinkWorkUnitProvider(catalog, options, loggerFactory.CreateLogger<LinkWorkUnitProvider>()),
                new LinkSourceReader(
                    sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName),
                    settings,
                    sp.GetRequiredService<ISeeDbParamStore>(),
                    loggerFactory.CreateLogger("FileDownloader.Link.Source")),
                new LinkQueueStampingSink(manifest, catalog),
                loadLog, settings, loggerFactory.CreateLogger("FileDownloader.Link.Pipeline")));
        }

        var sessions = sp.GetRequiredService<IRemoteSessionFactory>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in settings.ListingSources)
        {
            if (string.IsNullOrWhiteSpace(source.Name))
            {
                logger.LogWarning("[FileDownloader] a ListingSources entry has no Name — ignored");
                continue;
            }
            if (!seen.Add(source.Name))
            {
                // Names key the units and the manifest; two entries with one name would
                // overwrite each other's records.
                logger.LogError("[FileDownloader] ListingSources has '{Source}' twice — the second is ignored", source.Name);
                continue;
            }
            if (!source.Enabled) continue;
            if (!modes.Contains(source.Mode))
            {
                logger.LogInformation("[FileDownloader] {Source}: mode {Mode} not in EnabledModes — skipped",
                    source.Name, source.Mode);
                continue;
            }

            pipelines.Add(new FileDownloaderPipeline(
                source.Name,
                new ListingWorkUnitProvider(source, settings, sessions,
                    loggerFactory.CreateLogger($"FileDownloader.{source.Name}.Provider")),
                new ListingSourceReader(source, settings, sessions),
                manifest,
                loadLog, settings, loggerFactory.CreateLogger($"FileDownloader.{source.Name}.Pipeline")));
        }

        return pipelines;
    }

    public async Task<LoaderRunResult> RunAsync(IServiceProvider services, LoaderRunContext context)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("FileDownloader.Module");
        var pipelines = BuildPipelines(services, logger);

        if (pipelines.Count == 0)
        {
            logger.LogWarning("[FileDownloader] nothing enabled (EnabledModes / ListingSources)");
            return new LoaderRunResult { LoaderId = Id, Success = true };
        }

        var results = new List<LoaderRunResult>();
        foreach (var pipeline in pipelines)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            results.Add(await pipeline.ExecuteAsync(context).ConfigureAwait(false));
        }

        var duration = results.Aggregate(TimeSpan.Zero, (acc, r) => acc + r.Duration);
        return LoaderRunResult.Aggregate(Id, results, duration);
    }
}
