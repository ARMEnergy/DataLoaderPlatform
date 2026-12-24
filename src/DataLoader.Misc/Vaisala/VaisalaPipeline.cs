using DataLoader.Core.Abstractions;
using DataLoader.Core.Pipeline;
using DataLoader.Core.Transforms;
using Microsoft.Extensions.Logging;

namespace DataLoader.Misc.Vaisala;

/// <summary>
/// The platform's standard loop for one Vaisala loader: idempotency skip → read (all pages, validated)
/// → identity transform → write (≤ 10 runs per TVP call) → complete. Built per run by the module.
/// </summary>
public sealed class VaisalaPipeline : LoaderPipelineBase<VaisalaWorkUnit, VaisalaForecastRow, VaisalaForecastRow>
{
    public VaisalaPipeline(
        string loaderId,
        IWorkUnitProvider<VaisalaWorkUnit> provider,
        ISourceReader<VaisalaWorkUnit, VaisalaForecastRow> source,
        ISink<VaisalaForecastRow> sink,
        ILoadLogRepository loadLog,
        VaisalaSettingsBase settings,
        ILogger logger)
        : base(loaderId, provider, source, new IdentityTransformer<VaisalaForecastRow>(), sink, loadLog, settings, logger)
    {
    }
}
