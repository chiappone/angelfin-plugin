using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;

namespace AngelFin.Plugin.Generation.Analysis;

/// <summary>
/// EXACT C# port of legacy <c>AngelFinApp/src/lib/classifiers/wordlist.ts</c>
/// (<c>classifyWordlist</c>) — CPU-only profanity classification, no LLM
/// (spec §6.1). Emits schema-v1 <see cref="FilterEntry"/> records with
/// category <c>language</c> and action <c>mute</c> (resolved via
/// <see cref="CategoryActions.ResolveAction"/>).
///
/// TS quirks preserved here:
/// - The TS wordlist is a plain object keyed by integer-like severity keys
///   (<c>5,4,3,2</c>). JavaScript iterates integer-like keys in ASCENDING numeric
///   order (2,3,4,5) regardless of insertion order, and <c>classifyWordlist</c>
///   breaks after the first matching pattern per cue — so a cue containing
///   words from several severities is classified at the LOWEST severity whose
///   word appears (e.g. "damn it, fuck off" → severity 2, not 5).
/// - cue window padding: 120ms before/after, clamped at 0.
/// - one hit per cue (break after the first match).
/// - the TS <c>id</c>/<c>fadeMs</c> fields have no schema-v1 counterpart;
///   provenance records the wordlist source instead.
/// </summary>
public static class WordlistClassifier
{
    /// <summary>Cue window padding in ms (TS default pad = 120).</summary>
    private const int PadMs = 120;

    private const string Category = "language";
    private const string Subcategory = "profanity";

    // SortedDictionary → iteration in ascending severity order, matching the
    // JS integer-key enumeration order described above. Word order within a
    // severity is preserved exactly as in the TS source.
    private static readonly SortedDictionary<int, string[]> Wordlist = new()
    {
        [2] = ["damn", "hell", "crap", "ass"],
        [3] = ["bastard", "dick", "piss", "prick", "douche"],
        [4] = ["shit", "bullshit", "asshole", "bitch", "goddamn", "jesus christ", "god damn"],
        [5] = ["fuck", "motherfucker", "cunt"],
    };

    private static readonly List<WordPattern> Patterns = BuildPatterns();

    private sealed record WordPattern(int Severity, Regex Regex);

    /// <summary>CPU-only profanity classification of parsed subtitle cues.</summary>
    public static IReadOnlyList<FilterEntry> Classify(IReadOnlyList<SubtitleCue> cues)
    {
        ArgumentNullException.ThrowIfNull(cues);

        var entries = new List<FilterEntry>();
        foreach (var cue in cues)
        {
            // TS lowercases the cue text before testing (regexes are 'i' anyway).
            var lower = cue.Text.ToLowerInvariant();
            foreach (var pattern in Patterns)
            {
                if (!pattern.Regex.IsMatch(lower))
                {
                    continue;
                }

                entries.Add(new FilterEntry
                {
                    StartMs = Math.Max(0, cue.StartMs - PadMs),
                    EndMs = cue.EndMs + PadMs,
                    RecommendedAction = CategoryActions.ResolveAction(Category, explicitAction: null),
                    Category = Category,
                    Subcategory = Subcategory,
                    Severity = pattern.Severity,
                    Label = cue.Text,
                    Provenance = new ProvenanceInfo
                    {
                        Source = "wordlist",
                        Reviewed = false,
                    },
                });

                break; // one hit per cue is enough (TS behavior)
            }
        }

        return entries;
    }

    private static List<WordPattern> BuildPatterns()
    {
        var patterns = new List<WordPattern>();
        foreach (var (severity, words) in Wordlist)
        {
            foreach (var word in words)
            {
                patterns.Add(new WordPattern(
                    severity,
                    new Regex("\\b" + EscapeRegex(word) + "\\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)));
            }
        }

        return patterns;
    }

    /// <summary>Port of TS <c>escapeRegex</c> (<c>/[.*+?^${}()|[\]\\]/g</c>).</summary>
    private static string EscapeRegex(string str) =>
        Regex.Replace(str, "[.*+?^${}()|[\\]\\\\]", "\\$&");
}
