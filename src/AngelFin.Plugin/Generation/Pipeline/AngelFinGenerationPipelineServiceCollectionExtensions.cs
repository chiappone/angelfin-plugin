using System;
using System.Net.Http;
using AngelFin.Plugin.Generation.Analysis;
using AngelFin.Plugin.Generation.Analysis.Llm;
using AngelFin.Plugin.Generation.Analysis.Trickplay;
using AngelFin.Plugin.Generation.Analysis.Vision;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Generation.Subtitles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AngelFin.Plugin.Generation.Pipeline;

/// <summary>
/// PLG-100 wiring: registers the real generation pipeline (and everything it
/// needs) so it REPLACES the <see cref="NotConfiguredGenerationPipeline"/>
/// placeholder registered by
/// <see cref="AngelFinGenerationRunnerServiceCollectionExtensions.AddAngelFinGenerationRunner"/>.
/// Order matters: call this BEFORE AddAngelFinGenerationRunner — the runner
/// uses TryAdd for the placeholder, so an already-registered pipeline wins.
/// </summary>
public static class AngelFinGenerationPipelineServiceCollectionExtensions
{
    /// <param name="jellyfinDataPath">Jellyfin server data directory (contains trickplay/ and jellyfin.db).</param>
    /// <param name="localApi">
    /// Resolves the loopback Jellyfin API base URL + API key used for
    /// embedded-subtitle extraction (config: SeekHttpBaseUrl/JellyfinApiKey
    /// fall back to the host's own local URL).
    /// </param>
    public static IServiceCollection AddAngelFinGenerationPipeline(
        this IServiceCollection services,
        Func<IServiceProvider, string> jellyfinDataPath,
        Func<IServiceProvider, (string BaseUrl, string ApiKey)> localApi)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(jellyfinDataPath);
        ArgumentNullException.ThrowIfNull(localApi);

        services.AddSingleton<IGenerationItemProvisioner, JellyfinGenerationItemProvisioner>();
        services.AddSingleton<TrickplaySheetReader>();
        services.AddSingleton<SceneMergeService>();

        // Vision chat completions can take minutes per sheet (TS used 180s);
        // raise to 300s after the 2026-12-19 timeout incident. The client's own
        // HttpClient no longer caps requests at the 100s .NET default.
        services.AddSingleton(_ => new LlmChatClient(timeout: TimeSpan.FromSeconds(300)));
        services.AddSingleton(sp => new VisionConfirmService(
            sp.GetRequiredService<TrickplaySheetReader>(),
            sp.GetRequiredService<LlmChatClient>(),
            Log(sp)));
        services.AddSingleton(sp => new VisionSweepService(
            sp.GetRequiredService<TrickplaySheetReader>(),
            sp.GetRequiredService<LlmChatClient>(),
            Log(sp)));

        services.AddSingleton<ISubtitleAcquisitionService>(sp =>
        {
            var (baseUrl, apiKey) = localApi(sp);
            var log = Log(sp);
            var http = new HttpClient();

            // Embedded extraction needs the loopback Jellyfin API (config:
            // SeekHttpBaseUrl/JellyfinApiKey, same pair the query-param seek
            // leg uses). Unconfigured → null provider; subtitlecat fallback
            // and the CPU wordlist path keep working (§6.1).
            IEmbeddedSubtitleProvider? embedded = string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(apiKey)
                ? null
                : new JellyfinEmbeddedSubtitleProvider(http, baseUrl, apiKey, log);

            return new SubtitleAcquisitionService(
                embedded,
                new SubtitlecatClient(http, log: log),
                new SubtitleAcquisitionOptions(),
                log);
        });

        // The REAL pipeline — registered before AddAngelFinGenerationRunner so
        // the runner's TryAdd placeholder is a no-op.
        services.AddSingleton<IImdbParentsGuideService>(sp => new ImdbParentsGuideService(
            jellyfinDataPath(sp),
            httpClient: null,
            log: Log(sp)));
        services.AddSingleton<IGenerationPipeline>(sp => new GenerationPipeline(
            sp.GetRequiredService<ISubtitleAcquisitionService>(),
            sp.GetRequiredService<IGenerationItemProvisioner>(),
            sp.GetRequiredService<TrickplaySheetReader>(),
            sp.GetRequiredService<SceneMergeService>(),
            sp.GetRequiredService<LlmChatClient>(),
            sp.GetRequiredService<VisionConfirmService>(),
            sp.GetRequiredService<VisionSweepService>(),
            sp.GetRequiredService<IGenerationConfigStore>(),
            jellyfinDataPath(sp),
            sp.GetRequiredService<ILogger<GenerationPipeline>>(),
            sp.GetRequiredService<IImdbParentsGuideService>()));

        return services;
    }

    private static Action<string> Log(IServiceProvider sp) =>
        msg => sp.GetRequiredService<ILogger<AngelFinPlugin>>().LogWarning(
            "AngelFin generation: {Message}", msg);
}
