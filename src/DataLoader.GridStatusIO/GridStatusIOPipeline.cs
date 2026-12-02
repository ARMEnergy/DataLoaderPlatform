using DataLoader.Core.Abstractions;
using DataLoader.Core.Pipeline;
using DataLoader.Core.Transforms;
using Microsoft.Extensions.Logging;

namespace DataLoader.GridStatusIO;

/// <summary>
/// Marker so <see cref="GridStatusIOModule"/> can enumerate its per-dataset pipelines without
/// colliding with other loaders' registrations in the shared DI container.
/// </summary>
internal interface IGridStatusIOPipeline : ILoaderPipeline
{
    string DatasetName { get; }
}

/// <summary>
/// One dataset's ETL loop: the platform's standard <see cref="LoaderPipelineBase{TUnit,TItem,TRow}"/>
/// (load-log idempotency, bounded concurrency, per-unit timeout, failed-unit capture) over the
/// dataset's work units, reader and sink. Rows are already in TVP shape, so the transform is
/// the identity.
/// </summary>
internal sealed class GridStatusIOPipeline
    : LoaderPipelineBase<GridStatusIOWorkUnit, GridStatusIORow, GridStatusIORow>, IGridStatusIOPipeline
{
    public GridStatusIOPipeline(
        GridStatusIODataset dataset,
        IWorkUnitProvider<GridStatusIOWorkUnit> units,
        ISourceReader<GridStatusIOWorkUnit, GridStatusIORow> reader,
        ISink<GridStatusIORow> sink,
        ILoadLogRepository loadLog,
        GridStatusIOSettings settings,
        ILogger logger)
        : base(GridStatusIOModule.Id, units, reader, new IdentityTransformer<GridStatusIORow>(),
               sink, loadLog, settings, logger)
    {
        DatasetName = dataset.Name;
    }

    public string DatasetName { get; }
}
