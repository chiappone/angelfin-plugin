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
    /// <summary>Maximum serialized cue JSON characters per LLM request.</summary>
    internal const int MaxPromptCharsPerRequest = 48_000;

    /// <summary>Maximum cues per LLM request (whichever cap trips first).</summary>
    internal const int MaxCuesPerRequest = 1_200;

    /// <summary>
    /// Requests an LLM classification of <paramref name="cues"/> and returns
    /// filter entries. Behavior matches the legacy TS: candidates whose
    /// category is not among the requested categories are dropped EXCEPT
    /// <c>language</c> (the TS classifier kept requested categories plus
    /// language); an explicit classifier action overrides the category
    /// default via <see cref="CategoryActions.ResolveAction"/>; every entry
    /// carries <c>provenance: { source: "llm", reviewed: false }</c>.
    /// Long subtitle tracks are classified in chunks (one request per chunk,
    /// entries concatenated) — a single 8,900-cue transcript blew past the
    /// model context / HTTP timeout when sent as one prompt.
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
        var entries = new List<FilterEntry>();

        foreach (var chunk in ChunkCues(cues))
        {
            var userPrompt = CategoryPromptBuilder.BuildUserPrompt(chunk);
            var reply = await client
                .CompleteAsync(endpointUrl, model, apiKey ?? string.Empty, systemPrompt, userPrompt, ct, provider)
                .ConfigureAwait(false);

            entries.AddRange(MapReply(reply, categories));
        }

        return entries;
    }

    /// <summary>
    /// Splits cues into request-sized chunks (cue count and serialized-size
    /// caps). Cues are disjoint across chunks so entries never overlap; an
    /// empty input still yields one empty chunk so the caller issues the
    /// legacy single request (fine either way, result is no entries).
    /// </summary>
    private static IEnumerable<IReadOnlyList<SubtitleCue>> ChunkCues(IReadOnlyList<SubtitleCue> cues)
    {
        if (cues.Count == 0)
        {
            yield return Array.Empty<SubtitleCue>();
            yield break;
        }

        var current = new List<SubtitleCue>();
        var chars = 0;
        foreach (var cue in cues)
        {
            // Approximate the serialized record size (text plus JSON field
            // names/timestamps/punctuation) for the character budget.
            var estimate = (cue.Text?.Length ?? 0) + 64;
            if (current.Count > 0 &&
                (current.Count >= MaxCuesPerRequest || chars + estimate > MaxPromptCharsPerRequest))
            {
                yield return current;
                current = new List<SubtitleCue>();
                chars = 0;
            }

            current.Add(cue);
            chars += estimate;
        }

        if (current.Count > 0)
        {
            yield return current;
        }
    }

    private static IEnumerable<FilterEntry> MapReply(string reply, IReadOnlyList<string> categories)
    {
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
