using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using AngelFin.Plugin.Filters;

namespace AngelFin.Plugin.Generation.Pipeline;

/// <summary>
/// Single explicit disclosure state passed into the summary builder from the
/// recorded generation-stage outcomes. The builder never infers the limitation
/// from entry provenance alone: confirm promotion preserves LLM provenance and
/// dropped entries disappear entirely, so both can change recommendations
/// without leaving vision-derived entries behind.
/// </summary>
internal enum VisionDisclosureState
{
    /// <summary>No vision stage changed the recommendations.</summary>
    SubtitleOnly,

    /// <summary>A vision stage changed recommendations but trusted visual analysis evidence is absent.</summary>
    VisionChangedUnverified,

    /// <summary>Trusted visual analysis evidence ran; omit any limitation.</summary>
    VisionVerified
}

/// <summary>
/// Deterministic, offline builder for <c>meta.filteredContentSummary</c>.
/// The summary is generated once from the FINAL normalized draft entries
/// (after schema normalization, coverage gates and scene merging) and is
/// plain prose derived only from a closed category/subtype taxonomy — never
/// from entry labels, raw model output, paths or media content.
/// </summary>
internal static class FilteredContentSummaryBuilder
{
    internal const string MetaPropertyName = "filteredContentSummary";
    internal const int MaxLength = 600;

    private const string SubtitleOnlyLimitation =
        "This summary is based on subtitles only; visual content was not analyzed.";

    private const string VisionUnverifiedLimitation =
        "Visual analysis could not be verified.";

    private sealed record SubtypeDef(string Noun, string[] Aliases);

    private sealed record CategoryDef(string Id, string BroadNoun, SubtypeDef[] Subtypes);

    // Closed, conservative allowlist taxonomy: each subtype lists only
    // unambiguous terms/synonyms. Anything else (body parts, blood, generic
    // "mature" wording, unmapped or ambiguous labels) falls back to the
    // category's neutral broad description.
    private static readonly CategoryDef[] Categories =
    [
        new("language", "objectionable language",
        [
            new("strong language",
            [
                "profanity", "strong language", "f word", "vulgarity", "vulgar language",
                "explicit language"
            ]),
            new("mild language",
            [
                "mild", "mild language", "mild profanity"
            ]),
            new("religious profanity",
            [
                "religious profanity", "blasphemy", "blasphemous"
            ]),
            new("sexual language",
            [
                "sexual language", "sexual reference"
            ]),
            new("slurs",
            [
                "slur", "slurs", "racial slur", "sexist slur"
            ]),
        ]),
        new("sexNudity", "sexual content or nudity",
        [
            new("nudity", ["nudity", "nude", "naked"]),
            new("sexual content",
            [
                "sexual", "sexual content", "sexual activity", "sexual innuendo",
                "sexual discussion", "sexual slang", "pornography", "masturbation",
                "erection", "bestiality"
            ]),
        ]),
        new("violence", "violence",
        [
            new("violence",
            [
                "violence", "violent", "fight", "fighting", "assault", "threat", "threats"
            ]),
            new("graphic violence",
            [
                "graphic violence"
            ]),
            new("gore", ["gore", "gory"]),
        ]),
        new("substances", "substance use",
        [
            new("alcohol", ["alcohol", "drinking", "drunk", "beer", "wine", "liquor"]),
            new("drugs",
            [
                "drug", "drugs", "drug use", "narcotic", "narcotics", "marijuana",
                "cannabis", "cocaine", "heroin"
            ]),
            new("smoking",
            [
                "smoking", "smoke", "tobacco", "cigarette", "cigarettes", "vaping", "vape"
            ]),
        ]),
        new("misc", "mature themes",
        [
            new("frightening or intense scenes",
            [
                "frightening", "frightening intense", "scary", "horror", "jump scare"
            ]),
            new("other mature themes",
            [
                "other", "mature", "mature theme", "mature themes", "theme", "themes"
            ]),
        ]),
    ];

    private static readonly Dictionary<string, int> CategoryIndex =
        Categories.Select((c, i) => (c.Id, i))
            .ToDictionary(x => x.Id, x => x.i, StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, int> SubtypeIndex = BuildSubtypeIndex();

    private static Dictionary<string, int> BuildSubtypeIndex()
    {
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var category in Categories)
        {
            // Aliases are claims about what the model recorded. If a normalized
            // key is shared by more than one subtype (e.g. ambiguous wording),
            // do not pick the first one — leave it unmapped so the entry falls
            // back to the category's neutral broad description.
            var owners = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
            for (var s = 0; s < category.Subtypes.Length; s++)
            {
                var subtype = category.Subtypes[s];
                AddOwner(owners, subtype.Noun, s);
                foreach (var alias in subtype.Aliases)
                {
                    AddOwner(owners, alias, s);
                }
            }

            foreach (var (key, subtypeIndices) in owners)
            {
                if (subtypeIndices.Count == 1)
                {
                    index[$"{category.Id}|{key}"] = subtypeIndices.First();
                }
            }
        }

        return index;
    }

    private static void AddOwner(
        Dictionary<string, HashSet<int>> owners, string alias, int subtypeIndex)
    {
        var key = NormalizeKey(alias);
        if (key.Length == 0)
        {
            return;
        }

        if (!owners.TryGetValue(key, out var set))
        {
            owners[key] = set = new HashSet<int>();
        }

        set.Add(subtypeIndex);
    }

    private static string NormalizeKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(raw.Length);
        foreach (var c in raw)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                builder.Append(char.ToLowerInvariant(c));
            }
        }

        return builder.ToString();
    }

    private readonly record struct GroupKey(int ActionOrder, int CategoryOrder, string Noun);

    private readonly record struct GroupStat(int Count, int SortSubtypeOrder);

    /// <summary>
    /// Builds the summary from the final draft entries and the explicit
    /// disclosure state recorded from the generation stages.
    /// </summary>
    internal static string Build(IReadOnlyList<FilterEntry> entries, VisionDisclosureState disclosure)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var result = Compose(entries, disclosure, forceBroad: false);
        if (result.Length > MaxLength)
        {
            result = Compose(entries, disclosure, forceBroad: true);
        }

        if (result.Length > MaxLength)
        {
            result = ComposeCompact(entries, disclosure);
        }

        return result.Length <= MaxLength ? result : result[..MaxLength];
    }

    private static string ComposeLimitation(VisionDisclosureState disclosure) =>
        disclosure switch
        {
            VisionDisclosureState.VisionVerified => string.Empty,
            VisionDisclosureState.VisionChangedUnverified => VisionUnverifiedLimitation,
            _ => SubtitleOnlyLimitation
        };

    private static string Compose(
        IReadOnlyList<FilterEntry> entries, VisionDisclosureState disclosure, bool forceBroad)
    {
        var groups = BuildGroups(entries, forceBroad);
        var limitation = ComposeLimitation(disclosure);
        if (groups.Count == 0)
        {
            var empty = "The filter does not recommend any mutes or skips.";
            return limitation.Length == 0 ? empty : empty + " " + limitation;
        }

        var sentence = new StringBuilder("The filter recommends ");
        var clauses = new List<(string Verb, List<string> Phrases)>();
        foreach (var action in new[] { 0, 1 })
        {
            var phrases = groups
                .Where(g => g.Key.ActionOrder == action)
                .Select(g => FormatCountPhrase(action, g.Key.Noun, g.Value))
                .ToList();
            if (phrases.Count > 0)
            {
                clauses.Add((action == 0 ? "muting" : "skipping", phrases));
            }
        }

        if (clauses.Count == 1)
        {
            sentence.Append(clauses[0].Verb).Append(' ').Append(JoinPhrases(clauses[0].Phrases));
        }
        else
        {
            var mute = clauses.Single(c => c.Verb == "muting");
            var skip = clauses.Single(c => c.Verb == "skipping");
            var anyMulti = mute.Phrases.Count > 1 || skip.Phrases.Count > 1;
            sentence.Append("muting ").Append(JoinPhrases(mute.Phrases))
                .Append(anyMulti ? ", and " : " and ")
                .Append("skipping ").Append(JoinPhrases(skip.Phrases));
        }

        sentence.Append('.');

        var maxSeverity = entries
            .Where(e => e.Severity is >= 1 and <= 5)
            .Select(e => e.Severity)
            .DefaultIfEmpty(0)
            .Max();
        if (maxSeverity > 0)
        {
            sentence.Append(" The highest recorded severity is ")
                .Append(maxSeverity)
                .Append("/5.");
        }

        if (limitation.Length > 0)
        {
            sentence.Append(' ').Append(limitation);
        }

        return sentence.ToString();
    }

    private static Dictionary<GroupKey, int> BuildGroups(IReadOnlyList<FilterEntry> entries, bool forceBroad)
    {
        var stats = new Dictionary<GroupKey, GroupStat>();
        foreach (var entry in entries)
        {
            var actionOrder = NormalizeActionOrder(entry.RecommendedAction);
            if (actionOrder < 0)
            {
                continue;
            }

            var categoryOrder = Categories.Length;
            var subtypeOrder = -1;
            var noun = "unspecified content";

            if (!string.IsNullOrWhiteSpace(entry.Category) &&
                CategoryIndex.TryGetValue(entry.Category.Trim(), out var catIndex))
            {
                categoryOrder = catIndex;
                var category = Categories[catIndex];
                if (forceBroad)
                {
                    noun = category.BroadNoun;
                }
                else if (!string.IsNullOrWhiteSpace(entry.Subcategory) &&
                         SubtypeIndex.TryGetValue($"{category.Id}|{NormalizeKey(entry.Subcategory)}", out var subIndex))
                {
                    subtypeOrder = subIndex;
                    noun = category.Subtypes[subIndex].Noun;
                }
                else
                {
                    noun = category.BroadNoun;
                }
            }
            else if (forceBroad)
            {
                noun = "unspecified content";
            }

            // Key by the DISPLAYED noun within action/category so an explicit
            // subtype and a fallback that render the same wording (e.g. two
            // violence segments, one with subtype "violence" and one unmapped)
            // aggregate into a single count instead of repeating the phrase.
            var key = new GroupKey(actionOrder, categoryOrder, noun);
            if (stats.TryGetValue(key, out var existing))
            {
                stats[key] = new GroupStat(
                    existing.Count + 1,
                    Math.Min(existing.SortSubtypeOrder, subtypeOrder));
            }
            else
            {
                stats[key] = new GroupStat(1, subtypeOrder);
            }
        }

        return stats
            .OrderBy(g => g.Key.ActionOrder)
            .ThenBy(g => g.Key.CategoryOrder)
            .ThenBy(g => g.Value.SortSubtypeOrder)
            .ThenBy(g => g.Key.Noun, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Value.Count);
    }

    private static string FormatCountPhrase(int actionOrder, string noun, int count)
    {
        var nounWord = actionOrder == 0
            ? (count == 1 ? "instance" : "instances")
            : (count == 1 ? "segment" : "segments");
        var preposition = actionOrder == 0 ? "of" : "involving";
        return $"{count} {nounWord} {preposition} {noun}";
    }

    private static string JoinPhrases(List<string> phrases)
    {
        if (phrases.Count == 1)
        {
            return phrases[0];
        }

        if (phrases.Count == 2)
        {
            return phrases[0] + " and " + phrases[1];
        }

        return string.Join(", ", phrases.Take(phrases.Count - 1)) + ", and " + phrases[^1];
    }

    private static int NormalizeActionOrder(string? action)
    {
        if (string.Equals(action, "mute", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (string.Equals(action, "skip", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        return -1;
    }

    internal static string ComposeCompact(
        IReadOnlyList<FilterEntry> entries, VisionDisclosureState disclosure)
    {
        var mutes = entries.Count(e => NormalizeActionOrder(e.RecommendedAction) == 0);
        var skips = entries.Count(e => NormalizeActionOrder(e.RecommendedAction) == 1);
        var text = new StringBuilder("The filter recommends ");
        var parts = new List<string>();
        if (mutes > 0)
        {
            parts.Add($"muting {mutes} {(mutes == 1 ? "instance" : "instances")}");
        }

        if (skips > 0)
        {
            parts.Add($"skipping {skips} {(skips == 1 ? "segment" : "segments")}");
        }

        text.Append(parts.Count == 0 ? "no mutes or skips" : JoinPhrases(parts)).Append('.');
        var limitation = ComposeLimitation(disclosure);
        if (limitation.Length > 0)
        {
            text.Append(' ').Append(limitation);
        }

        return text.ToString();
    }
}
