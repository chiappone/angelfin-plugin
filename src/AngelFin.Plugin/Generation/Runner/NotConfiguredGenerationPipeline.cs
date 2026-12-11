using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace AngelFin.Plugin.Generation.Runner;

/// <summary>
/// Placeholder <see cref="IGenerationPipeline"/> registered until the real
/// pipeline port (PLG-100) lands: any queued job fails with an explicit
/// "pipeline not configured" message rather than silently doing nothing.
/// Replaced via <c>services.Replace(...)</c> (or registering a concrete
/// pipeline first — <see cref="AngelFinGenerationRunnerServiceCollectionExtensions"/>
/// uses TryAdd) when the pipeline is implemented.
/// </summary>
public sealed class NotConfiguredGenerationPipeline : IGenerationPipeline
{
    public const string Fingerprint = "not-configured";

    public string ConfigurationFingerprint => Fingerprint;

    public IReadOnlyList<GenerationStageDescriptor> Stages { get; } =
    [
        new GenerationStageDescriptor("not-configured", "Generation pipeline (not configured)")
    ];

    public Task<GenerationStageOutcome> ExecuteStageAsync(GenerationStageContext context, CancellationToken cancellationToken)
    {
        throw new InvalidOperationException(
            "The AngelFin generation pipeline is not implemented yet (PLG-100); queued jobs cannot run.");
    }
}
