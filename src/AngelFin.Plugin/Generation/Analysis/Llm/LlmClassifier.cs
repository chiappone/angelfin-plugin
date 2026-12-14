using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;

namespace AngelFin.Plugin.Generation.Analysis.Llm;

/// <summary>
/// Static facade the pipeline calls for the <c>llm-classify</c> stage.
/// Mirrors the legacy TS flow (<c>generate-pipeline.ts</c> +
/// <c>classifiers/llm.ts</c>): build the classifier prompt, send the cue
/// transcript, parse the reply leniently, resolve actions and map to
/// schema-v1 <see cref="FilterEntry"/>s.
/// </summary>
public static class LlmClassifier
{
    /// <summary>
    /// Requests an LLM classification of <paramref name="cues"/> and returns
    /// filter entries. Behavior matches the legacy TS: candidates whose
    /// category is not among the requested categories are dropped EXCEPT
    /// <c>language</c> (the TS classifier kept requested categories plus
    /// language); an explicit classifier action overrides the category
    /// default via <see cref="CategoryActions.ResolveAction"/>; every entry
    /// carries <c>provenance: { source: "llm", reviewed: false }</c>.
    /// </summary>
    public static async Task<IReadOnlyList<FilterEntry>> ClassifyAsync(
        LlmChatClient client,
        string endpointUrl,
        string model,
        IReadOnlyList<SubtitleCue> cues,
        IReadOnlyList<string> categories,
        CancellationToken ct,
        string? apiKey = null,
        string? provider = null)
    {
        var systemPrompt = CategoryPromptBuilder.BuildSystemPrompt();
        var userPrompt = CategoryPromptBuilder.BuildUserPrompt(cues);

        var reply = await client
            .CompleteAsync(endpointUrl, model, apiKey ?? string.Empty, systemPrompt, userPrompt, ct, provider)
            .ConfigureAwait(false);

        var cleaned = LlmResponseParser.StripThinkBlocks(reply);
        var candidates = LlmResponseParser.ExtractEntryCandidates(cleaned);

        var entries = new List<FilterEntry>(candidates.Count);
        foreach (var candidate in candidates)
        {
            if (!IsCategoryRequested(candidate.Category, categories))
            {
                continue;
            }

            entries.Add(new FilterEntry
            {
                StartMs = candidate.StartMs,
                EndMs = candidate.EndMs,
                RecommendedAction = CategoryActions.ResolveAction(candidate.Category, candidate.Action),
                Category = candidate.Category,
                Subcategory = candidate.Subcategory,
                Severity = Math.Clamp(candidate.Severity, 1, 5),
                Label = candidate.Label,
                Provenance = new ProvenanceInfo
                {
                    Source = "llm",
                    Reviewed = false,
                },
            });
        }

        return entries;
    }

    /// <summary>
    /// Legacy TS kept requested categories plus 'language': language entries
    /// survive regardless of the requested scope, everything else must be in
    /// the request.
    /// </summary>
    private static bool IsCategoryRequested(string category, IReadOnlyList<string> categories)
    {
        if (string.Equals(category, CategoryActions.Language, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var requested in categories)
        {
            if (string.Equals(category, requested, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
