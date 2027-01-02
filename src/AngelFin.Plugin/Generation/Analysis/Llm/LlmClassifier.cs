using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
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
public sealed record LlmClassificationResult(
    IReadOnlyList<FilterEntry> Entries,
    int TotalChunks,
    int SucceededChunks,
    int FailedChunks,
    int UnparseableChunks,
    int TotalAttempts = 0);

public static partial class LlmClassifier
{
    [GeneratedRegex(@"\[\s*\]")]
    private static partial Regex EmptyJsonArrayMarker();

    /// <summary>Maximum per-chunk attempts (initial try + bounded retries).</summary>
    public const int MaxChunkAttempts = 3;

    /// <summary>Short delay between chunk retries (cancellable).</summary>
    public static readonly TimeSpan ChunkRetryDelay = TimeSpan.FromMilliseconds(200);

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
        var result = await ClassifyWithStatsAsync(
            client, endpointUrl, model, cues, categories, ct, apiKey, provider).ConfigureAwait(false);
        return result.Entries;
    }

    /// <summary>
    /// Same classification as <see cref="ClassifyAsync"/> but records per-chunk
    /// accounting: total chunks, succeeded (parseable reply), failed (request
    /// threw a non-cancellation error) and unparseable (reply had no usable JSON
    /// candidates and no empty-array marker). A failed chunk does not abort the
    /// remaining chunks.
    /// </summary>
    public static async Task<LlmClassificationResult> ClassifyWithStatsAsync(
        LlmChatClient client,
        string endpointUrl,
        string model,
        IReadOnlyList<SubtitleCue> cues,
        IReadOnlyList<string> categories,
        CancellationToken ct,
        string? apiKey = null,
        string? provider = null,
        Action<int, int, string>? onProgress = null)
    {
        var systemPrompt = CategoryPromptBuilder.BuildSystemPrompt();
        var entries = new List<FilterEntry>();
        var chunks = ChunkCues(cues).ToList();
        var succeeded = 0;
        var failed = 0;
        var unparseable = 0;
        var totalAttempts = 0;

        for (var chunkIdx = 0; chunkIdx < chunks.Count; chunkIdx++)
        {
            var chunk = chunks[chunkIdx];
            onProgress?.Invoke(chunkIdx + 1, chunks.Count, $"Analyzing subtitle chunk {chunkIdx + 1}/{chunks.Count} ({chunk.Count} cues)…");
            var userPrompt = CategoryPromptBuilder.BuildUserPrompt(chunk);
            var chunkSucceeded = false;
            var lastWasFailure = false;
            var lastWasUnparseable = false;

            for (var attempt = 1; attempt <= MaxChunkAttempts; attempt++)
            {
                totalAttempts++;
                string reply;
                try
                {
                    reply = await client
                        .CompleteAsync(endpointUrl, model, apiKey ?? string.Empty, systemPrompt, userPrompt, ct, provider)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    lastWasFailure = true;
                    lastWasUnparseable = false;
                    if (attempt < MaxChunkAttempts)
                    {
                        await Task.Delay(ChunkRetryDelay, ct).ConfigureAwait(false);
                    }

                    continue;
                }

                if (!IsParseableReply(reply))
                {
                    lastWasFailure = false;
                    lastWasUnparseable = true;
                    if (attempt < MaxChunkAttempts)
                    {
                        await Task.Delay(ChunkRetryDelay, ct).ConfigureAwait(false);
                    }

                    continue;
                }

                chunkSucceeded = true;
                succeeded++;
                entries.AddRange(MapReply(reply, categories));
                break;
            }

            if (!chunkSucceeded)
            {
                if (lastWasFailure)
                {
                    failed++;
                }
                else if (lastWasUnparseable)
                {
                    unparseable++;
                }
            }
        }

        return new LlmClassificationResult(
            entries, chunks.Count, succeeded, failed, unparseable, totalAttempts);
    }

    /// <summary>
    /// A reply counts as parseable when it contains at least one extractable
    /// entry candidate OR an empty-array marker (valid "nothing found" answer).
    /// Empty/gibberish replies are counted as unparseable.
    /// </summary>
    public static bool IsParseableReply(string? reply)
    {
        var cleaned = LlmResponseParser.StripThinkBlocks(reply ?? string.Empty).Trim();
        if (cleaned.Length == 0)
        {
            return false;
        }

        if (LlmResponseParser.ExtractEntryCandidates(cleaned).Count > 0)
        {
            return true;
        }

        return EmptyJsonArrayMarker().IsMatch(cleaned);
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
