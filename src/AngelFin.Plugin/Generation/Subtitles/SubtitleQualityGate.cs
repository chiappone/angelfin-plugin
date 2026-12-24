using System.Text.RegularExpressions;
using AngelFin.Plugin.Generation.Analysis;
using AngelFin.Plugin.Generation.Pipeline;

namespace AngelFin.Plugin.Generation.Subtitles;

/// <summary>
/// Outcome of the shared subtitle quality gate. <see cref="Usable"/> is the
/// hard floor (parsed cues, English when English is wanted, runtime band) —
/// a usable track is ACCEPTED and used even when <see cref="ChecksPassed"/> is
/// false because it is sparse (some real films are nearly silent: Azrael).
/// <see cref="ChecksPassed"/> is the conservative claim that flips coverage
/// language to <c>complete</c>; anything less stays <c>partial</c>.
/// </summary>
public sealed record SubtitleQualityAssessment(
    bool LooksEnglish,
    int CueCount,
    int DialogueWordCount,
    int DialogueMinimumWords,
    long FirstCueMs,
    long LastCueMs,
    double? RuntimeRatio,
    bool RuntimeMatch,
    bool DialogueSufficient,
    bool Usable,
    bool ChecksPassed,
    string? RejectionReason)
{
    public SubtitleAnalysis ToAnalysis(string source, string? language) => new(
        source,
        language,
        CueCount,
        DialogueWordCount,
        FirstCueMs,
        LastCueMs,
        RuntimeRatio,
        ChecksPassed);

    /// <summary>Why checks did not pass when usable (sparse / unknown runtime).</summary>
    public string? ChecksNotPassedReason =>
        ChecksPassed
            ? null
            : !Usable
                ? RejectionReason ?? "not usable"
                : !DialogueSufficient
                    ? $"sparse dialogue ({DialogueWordCount} words; minimum {DialogueMinimumWords})"
                    : RuntimeRatio is null
                        ? "runtime unknown — runtime match could not be verified"
                        : RejectionReason;
}

/// <summary>
/// THE one shared subtitle quality check for embedded and downloaded
/// subtitles (spec §6.3): English likelihood, runtime match and enough dialogue
/// for the runtime. Previously the English/runtime gates applied only to
/// subtitlecat downloads while embedded tracks were accepted on any non-blank
/// text (a forced English track with a few lines, or a non-English track, was
/// accepted), and <c>RuntimeMatches</c> returned true when zero cues parsed.
///
/// Thresholds (conservative, evidence-based):
/// <list type="bullet">
/// <item><description><b>Runtime band 0.85–1.15×</b> (live wrong-show evidence
/// 2026-12-19: impostor episodes ended at 0.80–1.24× while genuine episodes sat
/// at 0.92–1.00×). Zero parsed cues never matches.</description></item>
/// <item><description><b>Dialogue minimum 15 words/minute of runtime, floor 10
/// words</b> (data-confirmed 2026-12-24): the earlier 1 word/minute floor let
/// near-forced/truncated tracks through (Mission: Impossible – The Final
/// Reckoning 172 words / 169.6 min, The Mandalorian and Grogu 162, Lorne 215,
/// Azrael 136). In the 328-title audit the bad tracks sit near 1–2 wpm,
/// low-dialogue genuine films near 6 wpm (Rosario, Night Silence), and real
/// low-dialogue films near 24 wpm (The Substance, Predator: Badlands). 15 wpm
/// separates them. Crossing below it does NOT discard the subtitle — it only
/// marks <c>checksPassed=false</c> so coverage language stays <c>partial</c>.</description></item>
/// </list>
/// Unknown runtime is usable (cannot be judged wrong) but unverified, so
/// <c>checksPassed</c> is false.
/// </summary>
public static partial class SubtitleQualityGate
{
    public const double MinRuntimeRatio = 0.85;
    public const double MaxRuntimeRatio = 1.15;
    public const double MinimumDialogueWordsPerMinute = 15.0;
    public const int MinimumDialogueWords = 10;

    [GeneratedRegex(@"[\p{L}\p{N}']+")]
    private static partial Regex WordToken();

    public static SubtitleQualityAssessment Evaluate(string? subtitleText, long? runtimeMs, bool englishPreferred)
    {
        var text = subtitleText ?? string.Empty;
        var cues = SubtitleParser.Parse(text);
        var cueCount = cues.Count;
        var dialogueWordCount = 0;
        foreach (var cue in cues)
        {
            if (!string.IsNullOrEmpty(cue.Text))
            {
                dialogueWordCount += WordToken().Matches(cue.Text).Count;
            }
        }

        var firstCueMs = cueCount > 0 ? cues.Min(c => c.StartMs) : 0;
        var lastCueMs = cueCount > 0 ? cues.Max(c => c.EndMs) : 0;
        var hasRuntime = runtimeMs is > 0;
        double? runtimeRatio = hasRuntime && cueCount > 0
            ? lastCueMs / (double)runtimeMs!.Value
            : null;

        var looksEnglish = !englishPreferred || EnglishLikelihoodGate.LooksLikeEnglish(text);

        var runtimeMatch = hasRuntime
            ? cueCount > 0 && runtimeRatio >= MinRuntimeRatio && runtimeRatio <= MaxRuntimeRatio
            : true;
        var dialogueMinimum = MinimumDialogueWordsFor(runtimeMs);
        var dialogueSufficient = DialogueSufficient(dialogueWordCount, runtimeMs);

        string? rejectionReason = null;
        if (cueCount == 0)
        {
            rejectionReason = "no cues could be parsed";
        }
        else if (!looksEnglish)
        {
            rejectionReason = "text is not English";
        }
        else if (hasRuntime && !runtimeMatch)
        {
            rejectionReason = string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"last cue ends at {lastCueMs} ms vs runtime {runtimeMs} ms (ratio {runtimeRatio:F2})");
        }

        var usable = rejectionReason is null;
        var checksPassed = usable && dialogueSufficient && runtimeRatio is not null;

        return new SubtitleQualityAssessment(
            looksEnglish,
            cueCount,
            dialogueWordCount,
            dialogueMinimum,
            firstCueMs,
            lastCueMs,
            runtimeRatio,
            runtimeMatch,
            dialogueSufficient,
            usable,
            checksPassed,
            rejectionReason);
    }

    /// <summary>
    /// Dialogue-sufficiency floor: 15 words per minute of runtime with a
    /// 10-word absolute floor. Only affects <c>checksPassed</c> — never usability.
    /// </summary>
    public static int MinimumDialogueWordsFor(long? runtimeMs)
    {
        if (runtimeMs is not > 0)
        {
            return MinimumDialogueWords;
        }

        var minutes = runtimeMs.Value / 60_000.0;
        var scaled = (int)Math.Ceiling(minutes * MinimumDialogueWordsPerMinute);
        return Math.Max(MinimumDialogueWords, scaled);
    }

    private static bool DialogueSufficient(int dialogueWordCount, long? runtimeMs) =>
        dialogueWordCount >= MinimumDialogueWordsFor(runtimeMs);

    /// <summary>
    /// Builds the contract analysis block from already-parsed cues (legacy /
    /// resumed artifacts without a persisted <c>subtitle-analysis.json</c>).
    /// It NEVER claims checks passed: only a fresh acquisition that ran the
    /// shared gate can set <c>checksPassed</c>.
    /// </summary>
    public static SubtitleAnalysis FromCues(
        IReadOnlyList<SubtitleCue> cues, long? runtimeMs, string source, string? language)
    {
        var goodCues = cues ?? Array.Empty<SubtitleCue>();
        var words = 0;
        foreach (var cue in goodCues)
        {
            if (!string.IsNullOrEmpty(cue.Text))
            {
                words += WordToken().Matches(cue.Text).Count;
            }
        }

        var first = goodCues.Count > 0 ? goodCues.Min(c => c.StartMs) : 0;
        var last = goodCues.Count > 0 ? goodCues.Max(c => c.EndMs) : 0;
        double? ratio = runtimeMs is > 0 && goodCues.Count > 0
            ? last / (double)runtimeMs!.Value
            : null;
        return new SubtitleAnalysis(source, language, goodCues.Count, words, first, last, ratio, ChecksPassed: false);
    }
}
