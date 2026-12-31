using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;

namespace AngelFin.Plugin.Generation.Analysis;

/// <summary>
/// CPU-only profanity classification, no LLM (spec §6.1). Emits schema-v1
/// <see cref="FilterEntry"/> records with category <c>language</c> and action
/// <c>mute</c> (resolved via <see cref="CategoryActions.ResolveAction"/>).
///
/// Review 3 item 3: the HIGHEST matching severity in a cue wins (legacy TS took
/// the lowest, which let a mild word mask a strong one). One entry per cue
/// remains; ±120 ms padding clamped at 0. This is a deliberate divergence from
/// the legacy TypeScript quirk (the cross-language fixture is marked xfail).
///
/// Item 10 (audit iteration 2): the original whole-word list missed inflected
/// and compound forms ("fucking", "fucked", "motherfuckers", "bullshit"→
/// "bullshitting", "shitty", …) — 4,653 cues across 251 movies. Explicit
/// REVIEWED forms are added at the same severity as their base word, plus
/// anchored unambiguous censored/elongated variants. Matching is whole-token
/// (letter/digit lookarounds), never loose substring: "class", "bass",
/// "assassin", "hello", "Scunthorpe", "cockpit", "Dickens" and names never
/// match.
/// </summary>
public static class WordlistClassifier
{
    /// <summary>
    /// Cue window padding in ms (TS default pad = 120). Made public so the
    /// synchronization anchor extractor can recover the reference cue start
    /// (<c>entry.StartMs + CuePadMs</c>) instead of guessing a pad.
    /// </summary>
    public const int CuePadMs = 120;

    /// <summary>
    /// Read-only base vocabulary from the reviewed wordlist (multi-word terms
    /// split into individual words, lowercased, distinct, ordinal-sorted).
    /// Exposed for <c>MaskedTokenResolver</c>; does not change matching.
    /// </summary>
    public static IReadOnlyList<string> Vocabulary => VocabularyWords.Value;

    private static readonly Lazy<IReadOnlyList<string>> VocabularyWords = new(BuildVocabulary);

    private static IReadOnlyList<string> BuildVocabulary()
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        foreach (var list in Wordlist.Values)
        {
            foreach (var entry in list)
            {
                foreach (var part in entry.Split(
                    new[] { ' ', '-', '\'', '’' },
                    StringSplitOptions.RemoveEmptyEntries))
                {
                    var lower = part.ToLowerInvariant();
                    if (lower.Length > 0)
                    {
                        words.Add(lower);
                    }
                }
            }
        }

        var ordered = words.ToList();
        ordered.Sort(StringComparer.Ordinal);
        return ordered;
    }

    private const string Category = "language";
    private const string Subcategory = "profanity";

    // SortedDictionary → ascending severity order, matching the JS quirk.
    // Base words + reviewed inflected/compound forms (same severity as base).
    private static readonly SortedDictionary<int, string[]> Wordlist = new()
    {
        [2] =
        [
            "damn", "damns", "damned", "dammit", "damnit",
            "hell",
            "crap", "crappy", "crappier", "crappiest", "crapped", "crapping",
            "ass", "asses", "jackass", "jackasses", "dumbass", "dumbasses",
            "smartass", "smartasses", "hardass", "hardasses", "fatass", "fatasses",
            "halfass", "halfassed", "half-ass", "half-assed", "asshat", "asshats", "assclown",
            "asswipe", "asswipes"
        ],
        [3] =
        [
            "bastard", "bastards",
            "dick", "dicks", "dickhead", "dickheads", "dickish", "dickface", "dickwad", "dickweed", "dickhole",
            "piss", "pisses", "pissed", "pissing", "pisser", "pissers", "pissant", "pissants",
            "prick", "pricks", "prickish",
            "douche", "douches", "douchebag", "douchebags", "douchey", "douchier", "douchiest", "douchebaggery"
        ],
        [4] =
        [
            "shit", "shits", "shite", "shites", "shitty", "shittier", "shittiest", "shitting", "shitted",
            "shitter", "shitters", "shithead", "shitheads", "shitface", "shitfaces", "shithole", "shitholes",
            "shitstorm", "shitstorms", "dipshit", "dipshits",
            "bullshit", "bullshits", "bullshitting", "bullshitted", "bullshitter", "bullshitters",
            "asshole", "assholes", "assholery", "assholish",
            "bitch", "bitches", "bitched", "bitching", "bitchy", "bitchier", "bitchiest", "bitchin",
            "biatch", "biatches", "sonofabitch", "son-of-a-bitch", "son of a bitch", "bitchass", "bitchface",
            "goddamn", "goddammit", "goddamnit", "goddamned", "goddam",
            "jesus christ", "god damn", "god dammit"
        ],
        [5] =
        [
            "fuck", "fucks", "fucked", "fucking", "fuckin", "fuckin'", "fucker", "fuckers",
            "fuckface", "fuckfaces", "fuckhead", "fuckheads", "fuckwad", "fuckwits", "fuckwit",
            "fuckboy", "fuckboys", "fuckery", "fuckup", "fuckups", "clusterfuck", "clusterfucks",
            "motherfucker", "motherfuckers", "motherfucking", "motherfuckin", "motherfuck",
            "motherfucked", "cunt", "cunts", "cunting", "cunty", "cuntface"
        ],
    };

    // Anchored unambiguous censored/elongated variants, at the same severity as
    // their base word. Whole-token lookarounds prevent substring matches.
    private static readonly SortedDictionary<int, string[]> VariantCores = new()
    {
        [2] =
        [
            @"d+a+m+n+(?:e+d|s)?",
            @"d+a+m+m+i+t+",
            @"d+a+m+n+i+t+",
            @"d[\*@#%\$]+m+n?",
            @"h+e+l+l+",
            @"h[\*@#%\$]+ll",
            @"c+r+a+p+(?:p+y|p+i+e+r|p+i+e+s+t|p+i+n+g|p+e+d)?",
            @"cr[\*@#%\$]+p+"
        ],
        [3] =
        [
            @"b+a+s+t+a+r+d+(?:s|e+d|i+n+g)?",
            @"d+i+c+k+(?:s|h+e+a+d+s?|i+s+h|f+a+c+e+s?|w+a+d+s?|w+e+e+d+s?)?",
            @"d[\*@#%\$]+ck+s?",
            @"p+i+s+s+(?:e+s|e+d|i+n+g|e+r+s?|a+n+t+s?)?",
            @"p[\*@#%\$]+ss(?:e+s|e+d|i+n+g)?",
            @"p+r+i+c+k+(?:s|i+s+h)?",
            @"d+o+u+c+h+e+(?:s|b+a+g+s?|y|i+e+r|i+e+s+t|r+y)?"
        ],
        [4] =
        [
            @"s+h+i+t+(?:y|i+e+r|i+e+s+t|i+n+g|e+d|e+r+s?|s|h+e+a+d+s?|h+o+l+e+s?|s+t+o+r+m+s?)?",
            @"b+u+l+l+s+h+i+t+(?:t+i+n+g|t+e+d|t+e+r+s?|s|t+y)?",
            @"sh[\*@#%\$]+t+(?:t+y|t+i+n+g|t+e+d|t+e+r+s?|s|h+e+a+d+s?)?",
            @"sh[\*@#%\$]{2,}",
            @"bullsh[\*@#%\$]+t+(?:t+i+n+g|t+e+d|t+e+r+s?|s)?",
            @"a+s+s+h+o+l+e+s?",
            @"a[\*@#%\$]+hole+s?",
            @"b+i+t+c+h+(?:e+s|e+d|i+n+g|y|i+e+r|i+e+s+t|i+n'?)?",
            @"b[\*@#%\$]+tch(?:e+s|e+d|i+n+g|y)?",
            @"bi[\*@#%\$]+ch(?:e+s|e+d|i+n+g|y)?",
            @"g+o+d+d+a+m+n+(?:e+d|i+n+g|s)?",
            @"g+o+d+d+a+m+m+i+t+",
            @"g+o+d+d+a+m+n+i+t+",
            @"j+e+s+u+s+\s+c+h+r+i+s+t+"
        ],
        [5] =
        [
            @"f+u+c+k+(?:i+n+g|e+d|e+r+s?|s|i+n'?)?",
            @"f[\*@#%\$]+c?k+(?:i+n+g|e+d|e+r+s?|s|i+n'?)?",
            @"f[\*@#%\$]{2,}",
            @"m+o+t+h+e+r+f+u+c+k+(?:i+n+g|e+d|e+r+s?|s|i+n'?)?",
            @"c+u+n+t+(?:s|i+n+g|y)?",
            @"c[\*@#%\$]+n+t+s?"
        ]
    };

    private static readonly List<WordPattern> Patterns = BuildPatterns();

    private sealed record WordPattern(int Severity, Regex Regex);

    /// <summary>One wordlist hit together with the exact matched form (audit/debug aid).</summary>
    public sealed record WordlistMatch(FilterEntry Entry, string MatchedText, int CueIndex = 0);

    /// <summary>CPU-only profanity classification of parsed subtitle cues (highest severity wins).</summary>
    public static IReadOnlyList<FilterEntry> Classify(IReadOnlyList<SubtitleCue> cues) =>
        ClassifyWithMatches(cues).Select(m => m.Entry).ToList();

    /// <summary>
    /// Same classification as <see cref="Classify"/> plus the matched token/form.
    /// <paramref name="takeHighestSeverity"/> defaults to true (review 3 item 3);
    /// false reproduces the legacy lowest-severity rule for audit comparisons only.
    /// </summary>
    public static IReadOnlyList<WordlistMatch> ClassifyWithMatches(
        IReadOnlyList<SubtitleCue> cues, bool takeHighestSeverity = true)
    {
        ArgumentNullException.ThrowIfNull(cues);

        var matches = new List<WordlistMatch>();
        for (var cueIndex = 0; cueIndex < cues.Count; cueIndex++)
        {
            var cue = cues[cueIndex];
            var lower = cue.Text.ToLowerInvariant();
            WordPattern? best = null;
            string? bestText = null;
            foreach (var pattern in Patterns)
            {
                var match = pattern.Regex.Match(lower);
                if (!match.Success)
                {
                    continue;
                }

                if (best is null || (takeHighestSeverity && pattern.Severity > best.Severity))
                {
                    best = pattern;
                    bestText = match.Value;
                }

                if (!takeHighestSeverity || best.Severity >= 5)
                {
                    break;
                }
            }

            if (best is null)
            {
                continue;
            }

            var entry = new FilterEntry
            {
                StartMs = Math.Max(0, cue.StartMs - CuePadMs),
                EndMs = cue.EndMs + CuePadMs,
                RecommendedAction = CategoryActions.ResolveAction(Category, explicitAction: null),
                Category = Category,
                Subcategory = Subcategory,
                Severity = best.Severity,
                Label = cue.Text,
                Provenance = new ProvenanceInfo
                {
                    Source = "wordlist",
                    Reviewed = false,
                },
            };
            matches.Add(new WordlistMatch(entry, bestText ?? string.Empty, cueIndex));
        }

        return matches;
    }

    private static List<WordPattern> BuildPatterns()
    {
        var patterns = new List<WordPattern>();
        var severities = new SortedSet<int>(Wordlist.Keys);
        severities.UnionWith(VariantCores.Keys);
        foreach (var severity in severities)
        {
            if (Wordlist.TryGetValue(severity, out var words))
            {
                foreach (var word in words)
                {
                    patterns.Add(new WordPattern(
                        severity,
                        new Regex(
                            @"(?<![A-Za-z0-9])" + EscapeRegex(word) + @"(?![A-Za-z0-9])",
                            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)));
                }
            }

            if (VariantCores.TryGetValue(severity, out var cores))
            {
                foreach (var core in cores)
                {
                    patterns.Add(new WordPattern(
                        severity,
                        new Regex(
                            @"(?<![A-Za-z0-9])(?:" + core + @")(?![A-Za-z0-9])",
                            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)));
                }
            }
        }

        return patterns;
    }

    /// <summary>Port of TS <c>escapeRegex</c> (<c>/[.*+?^${}()|[\]\\]/g</c>).</summary>
    private static string EscapeRegex(string str) =>
        Regex.Replace(str, "[.*+?^${}()|[\\]\\\\]", "\\$&");
}
