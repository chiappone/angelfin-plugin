namespace AngelFin.Plugin.Generation.Subtitles;

/// <summary>Per-category coverage values for a filter draft (schema §3.4).</summary>
public sealed record DraftCoverage(
    string Language,
    string SexNudity,
    string Violence,
    string Substances,
    string Misc)
{
    public const string NotAnalyzed = "notAnalyzed";
    public const string Partial = "partial";
    public const string Complete = "complete";

    public IReadOnlyDictionary<string, string> ToDictionary() => new Dictionary<string, string>
    {
        ["language"] = Language,
        ["sexNudity"] = SexNudity,
        ["violence"] = Violence,
        ["substances"] = Substances,
        ["misc"] = Misc,
    };
}

/// <summary>
/// Path B (subtitle-only, spec §6 table / §3.4) coverage flags. A language/dialogue draft
/// built from local SRT/SDH subtitles analyzes dialogue across the full subtitle timeline
/// but establishes NO visual coverage — visual categories must never claim anything, so
/// downstream consumers cannot mistake a subtitle-only draft for a visually scanned edition.
/// </summary>
public static class SubtitleOnlyPathCoverage
{
    /// <summary>Dialogue categories are analyzed end-to-end from the subtitle timeline.</summary>
    public const string LanguageCoverage = DraftCoverage.Complete;

    /// <summary>Visual coverage is never established by the subtitle-only path.</summary>
    public const string VisualCoverage = DraftCoverage.NotAnalyzed;

    /// <summary>Whether this path establishes visual coverage (always false — Path A only).</summary>
    public const bool EstablishesVisualCoverage = false;

    public static DraftCoverage Build() => new(
        Language: LanguageCoverage,
        SexNudity: VisualCoverage,
        Violence: VisualCoverage,
        Substances: VisualCoverage,
        Misc: VisualCoverage);
}
