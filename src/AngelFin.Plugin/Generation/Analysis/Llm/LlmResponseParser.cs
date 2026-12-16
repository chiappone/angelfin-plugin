using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using AngelFin.Plugin.Generation.Pipeline;

namespace AngelFin.Plugin.Generation.Analysis.Llm;

/// <summary>
/// Lenient parser for raw LLM classifier replies (spec §6.3, port of the
/// legacy TypeScript behavior in <c>AngelFinApp/src/lib/classifiers/llm.ts</c>
/// and <c>vision-classifier.ts</c>).
/// </summary>
/// <remarks>
/// Normative rule (spec §6.3): model responses can carry <c>&lt;think&gt;</c>
/// blocks and malformed JSON (unescaped inner quotes, trailing prose). Never
/// parse the whole reply as JSON — strip think blocks, then extract objects
/// with per-object scanning; no <c>JsonSerializer.Deserialize</c> ever runs
/// on the raw reply. A brace-scan (equivalent to a per-object regex such as
/// <c>\{[^{}]*\}</c>) is used because it tolerates unescaped inner quotes,
/// which would break a strict JSON tokenizer. Known limitation, shared with
/// the legacy regex approach: a literal brace inside a quoted string value
/// splits the scan — acceptable for the lenient heuristic contract.
/// </remarks>
public static class LlmResponseParser
{
    /// <summary>
    /// Minimum span (ms) for a candidate whose model-emitted start/end is
    /// zero-width or reversed — schema v1 requires 0 &lt;= startMs &lt; endMs.
    /// </summary>
    public const long MinSpanMs = 1000;

    /// <summary>Legacy TS: <c>text.replace(/&lt;think&gt;[\s\S]*?&lt;\/think&gt;/g, '')</c>.</summary>
    private static readonly Regex ThinkBlock =
        new(@"<think>[\s\S]*?</think>", RegexOptions.Compiled);

    private static readonly Regex StartMsField =
        new(@"""startMs""\s*:\s*(-?\d+(?:\.\d+)?)", RegexOptions.Compiled);

    private static readonly Regex EndMsField =
        new(@"""endMs""\s*:\s*(-?\d+(?:\.\d+)?)", RegexOptions.Compiled);

    private static readonly Regex SeverityField =
        new(@"""severity""\s*:\s*(-?\d+(?:\.\d+)?)", RegexOptions.Compiled);

    private static readonly Regex CategoryField =
        new(@"""category""\s*:\s*""([^""]*)""", RegexOptions.Compiled);

    private static readonly Regex SubcategoryField =
        new(@"""subcategory""\s*:\s*""([^""]*)""", RegexOptions.Compiled);

    private static readonly Regex LabelField =
        new(@"""label""\s*:\s*""([^""]*)""", RegexOptions.Compiled);

    private static readonly Regex ActionField =
        new(@"""action""\s*:\s*""([^""]*)""", RegexOptions.Compiled);

    private static readonly Regex ReviewField =
        new(@"""review""\s*:\s*(true|false)", RegexOptions.Compiled);

    /// <summary>
    /// Removes <c>&lt;think&gt;...&lt;/think&gt;</c> blocks (reasoning-model
    /// chatter) from a raw reply, mirroring the legacy TS regex exactly.
    /// An unclosed <c>&lt;think&gt;</c> is left untouched (legacy behavior).
    /// </summary>
    public static string StripThinkBlocks(string reply) =>
        string.IsNullOrEmpty(reply) ? string.Empty : ThinkBlock.Replace(reply, string.Empty);

    /// <summary>
    /// Extracts every entry candidate found in a raw (or think-stripped)
    /// reply. Tolerates: an array of objects, a single bare object, trailing
    /// prose before/after the JSON, unescaped inner quotes, and objects
    /// lacking optional fields. Objects without usable numeric
    /// <c>startMs</c>/<c>endMs</c> are skipped (legacy skipped entries it
    /// could not map to a cue).
    /// </summary>
    public static IReadOnlyList<LlmEntryCandidate> ExtractEntryCandidates(string reply)
    {
        var cleaned = StripThinkBlocks(reply ?? string.Empty);
        var candidates = new List<LlmEntryCandidate>();

        var i = 0;
        while (i < cleaned.Length)
        {
            if (cleaned[i] != '{')
            {
                i++;
                continue;
            }

            var close = FindObjectClose(cleaned, i);
            if (close < 0)
            {
                // Unterminated object — nothing further can be extracted.
                break;
            }

            var obj = cleaned.Substring(i, close - i + 1);
            if (TryExtractCandidate(obj, out var candidate))
            {
                candidates.Add(candidate);
            }

            i = close + 1;
        }

        return candidates;
    }

    /// <summary>Index of the <c>}</c> balancing the <c>{</c> at <paramref name="start"/>, or -1.</summary>
    private static int FindObjectClose(string text, int start)
    {
        var depth = 0;
        for (var j = start; j < text.Length; j++)
        {
            if (text[j] == '{')
            {
                depth++;
            }
            else if (text[j] == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return j;
                }
            }
        }

        return -1;
    }

    private static bool TryExtractCandidate(string obj, out LlmEntryCandidate candidate)
    {
        var startMs = MatchNumber(StartMsField, obj);
        var endMs = MatchNumber(EndMsField, obj);
        if (startMs is null || endMs is null)
        {
            candidate = null!;
            return false;
        }

        // Legacy TS: startMs: Math.max(0, cue.start) — never negative.
        var clampedStart = Math.Max(0, startMs.Value);

        // The LLM prompt asks the model to echo the cue's start/end ms, but
        // models sometimes emit a zero-width (or reversed) span. Schema v1
        // (and the Community/loader validators) require 0 <= startMs < endMs,
        // and a real draft was rejected 400 with 27 zero-length LLM entries
        // (live, 2026-12-16) — give any non-positive span a minimal window so
        // the entry stays enforceable and the draft always publishes.
        var clampedEnd = endMs.Value;
        if (clampedEnd <= clampedStart)
        {
            clampedEnd = clampedStart + MinSpanMs;
        }

        // Legacy TS: Math.min(5, Math.max(1, Math.round(f.severity || 3))).
        var severity = MatchNumber(SeverityField, obj);
        var severityValue = severity is null or 0
            ? 3
            : Math.Min(5, Math.Max(1, (int)Math.Round((double)severity.Value, MidpointRounding.AwayFromZero)));

        // Legacy TS: f.category || 'misc' — missing/empty category falls back to misc.
        var category = MatchString(CategoryField, obj);
        if (string.IsNullOrEmpty(category))
        {
            category = CategoryActions.Misc;
        }

        // Legacy TS: const review = f.review ?? true — review defaults to TRUE
        // when the field is absent; only an explicit false clears it. The
        // "[REVIEW] " label prefix is the carrier (vision-confirm matches on
        // it). TS folding is `label = `[REVIEW] ${label}`` with
        // `label = f.label || ''` — an empty label still yields "[REVIEW] "
        // WITH the trailing space; preserved byte-for-byte (fixture
        // llm-missing-fields-review-defaults).
        var review = MatchBool(ReviewField, obj) ?? true;
        var label = MatchString(LabelField, obj) ?? string.Empty;
        if (review)
        {
            label = "[REVIEW] " + label;
        }
        label = label.Length == 0 ? null : label;

        // Legacy TS maps falsy optional fields to ''; here missing/empty → null.
        var subcategory = NullIfEmpty(MatchString(SubcategoryField, obj));
        var action = NullIfEmpty(MatchString(ActionField, obj));

        candidate = new LlmEntryCandidate(
            clampedStart,
            clampedEnd,
            category,
            severityValue,
            subcategory,
            label,
            action);
        return true;
    }

    private static long? MatchNumber(Regex field, string obj)
    {
        var m = field.Match(obj);
        if (!m.Success)
        {
            return null;
        }

        if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            return null;
        }

        return (long)Math.Round(value, MidpointRounding.AwayFromZero);
    }

    private static string? MatchString(Regex field, string obj) =>
        field.Match(obj) is { Success: true } m ? m.Groups[1].Value : null;

    private static bool? MatchBool(Regex field, string obj) =>
        field.Match(obj) is { Success: true } m ? bool.Parse(m.Groups[1].Value) : null;

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrEmpty(value) ? null : value;
}
