using System.Collections.Generic;
using System.Text.Encodings.Web;
using System.Text.Json;
using AngelFin.Plugin.Generation.Pipeline;

namespace AngelFin.Plugin.Generation.Analysis.Llm;

/// <summary>
/// Builds the LLM classifier prompt (port of <c>LLM_SYSTEM</c> in
/// <c>AngelFinApp/src/lib/classifiers/llm.ts</c>, adapted to the plugin's
/// schema-v1 entry shape). Category strings MUST come from
/// <see cref="CategoryActions.PromptCategoryList"/> — single source of truth
/// so the prompt and the action-resolution contract can never drift apart.
/// </summary>
public static class CategoryPromptBuilder
{
    /// <summary>
    /// The classifier system prompt. Mirrors the legacy prompt's rules
    /// (mute for spoken words, skip for visual events/whole scenes, severity
    /// 1–5, label = trigger word or 3-5 word scene description) but asks for
    /// {startMs,endMs,category,subcategory,severity,label,action} objects so
    /// replies parse straight into <see cref="LlmEntryCandidate"/>s.
    /// </summary>
    public static string BuildSystemPrompt()
    {
        var categories = CategoryActions.PromptCategoryList();
        return $$"""
            You classify subtitle cues for a family content filter.
            For each cue that contains objectionable content, output an object. Rules:
            - Spoken profanity/blasphemy/slurs -> action "mute" (keep the video, mute the words),
              category "language".
            - A sound cue like [gunshots], [screaming], [moaning], or dialogue that clearly
              indicates on-screen violence or sexual activity -> action "skip" and set "review": true
              (timing is approximate; a human should confirm).
            - The action is always "mute" or "skip": mute for spoken words only, skip for
              visual events or whole scenes.
            - Categories: {{categories}}.
            - severity is 1 (mild) to 5 (severe).
            - "label" is the trigger word or a 3-5 word scene description.
            Return ONLY a JSON array of objects: {"startMs": <cue start ms>, "endMs": <cue end ms>,
            "category", "subcategory", "action", "severity", "label"}. Omit cues with nothing
            objectionable. No prose.
            """;
    }

    /// <summary>
    /// The classifier user prompt: legacy TS prefix plus a raw-unicode JSON
    /// array of {startMs,endMs,text} cue records (no ASCII escaping, matching
    /// the legacy "no ensure_ascii" comment).
    /// </summary>
    public static string BuildUserPrompt(IReadOnlyList<SubtitleCue> cues)
    {
        var options = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        var items = new List<object>(cues.Count);
        foreach (var cue in cues)
        {
            items.Add(new { startMs = cue.StartMs, endMs = cue.EndMs, text = cue.Text });
        }

        var payload = JsonSerializer.Serialize(items, options);
        return "Classify these cues:\n" + payload;
    }
}
