using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using AngelFin.Plugin.Filters;

namespace AngelFin.Plugin.Synchronization;

/// <summary>Automatic synchronization state names (spec §11 — exact names).</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SynchronizationState
{
    NotAnalyzed,
    Analyzing,
    AlreadyAligned,
    ConstantOffset,
    LinearDrift,
    PossibleDifferentEdition,
    InsufficientEvidence,
    LowConfidence,
    ManualOverride,
    Failed
}

/// <summary>How a synchronization correction was derived (spec §11 — exact names).</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SynchronizationMethod
{
    None,
    Manual,
    SubtitleAnchors,
    SubtitleTimingFingerprint,
    AudioFingerprint,
    AudioSubtitleValidation,

    /// <summary>
    /// Wave 2: weaker timing-pattern match (wordlist-only timelines) — report-only
    /// until explicitly approved with timing-only matching enabled.
    /// </summary>
    SubtitleTimingOnly
}

/// <summary>
/// Lookup identity for a synchronization record: one filter revision applied to
/// one local media source / episode of one Jellyfin item.
/// </summary>
public sealed record SynchronizationKey(
    Guid MediaItemId,
    string MediaSourceId,
    string EpisodeKey,
    string FilterId,
    string? RevisionId)
{
    /// <summary>
    /// Builds a key from a playback/dashboard context and the loaded filter
    /// document. The episode key comes from the matched episode block
    /// (<c>S01E01</c>; empty when the block lacks season/episode numbers) and
    /// the revision id from the document itself.
    /// </summary>
    public static SynchronizationKey For(SynchronizationContext ctx, FilterDocument doc)
    {
        var episodeKey = ctx?.EpisodeKey ?? string.Empty;
        var filterId = doc?.FilterId ?? string.Empty;
        var revisionId = doc?.RevisionId;

        if (doc?.Episodes is { Count: > 0 } episodes)
        {
            var matched = episodes.FirstOrDefault(e =>
                string.Equals(EpisodeKeyOf(e), episodeKey, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(EpisodeKeyOf(e)));
            if (matched is not null)
            {
                episodeKey = EpisodeKeyOf(matched);
            }
        }

        return new SynchronizationKey(
            ctx?.ItemId ?? Guid.Empty,
            ctx?.MediaSourceId ?? string.Empty,
            episodeKey,
            filterId,
            revisionId);
    }

    /// <summary>Formats an episode block's coordinates as <c>SxxEyy</c> (empty when missing).</summary>
    public static string EpisodeKeyOf(FilterEpisode episode) =>
        episode?.SeasonNumber is int season && episode.EpisodeNumber is int number
            ? $"S{season:00}E{number:00}"
            : string.Empty;

    /// <summary>
    /// Deterministic, filesystem-safe storage key. Each of the five components
    /// is replaced to <c>[A-Za-z0-9_.-]</c> (other characters, including <c>|</c>
    /// and control chars, become <c>_</c>) and truncated to 96 characters; the
    /// sanitized components are joined with <c>|</c> and followed by a short
    /// SHA-256 hex of the RAW joined string so sanitization/truncation can never
    /// alias two distinct keys.
    /// </summary>
    public string ToStorageKey()
    {
        var raw = string.Join("|", new[]
        {
            MediaItemId.ToString("D"),
            MediaSourceId ?? string.Empty,
            EpisodeKey ?? string.Empty,
            FilterId ?? string.Empty,
            RevisionId ?? string.Empty
        });

        var sanitized = new[]
        {
            Sanitize(MediaItemId.ToString("D")),
            Sanitize(MediaSourceId),
            Sanitize(EpisodeKey),
            Sanitize(FilterId),
            Sanitize(RevisionId)
        };

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))
            .ToLowerInvariant()[..16];
        return string.Join("|", sanitized) + "|" + hash;
    }

    private static string Sanitize(string? value)
    {
        var source = value ?? string.Empty;
        var builder = new StringBuilder(source.Length);
        foreach (var ch in source)
        {
            var allowed = (ch >= 'a' && ch <= 'z')
                || (ch >= 'A' && ch <= 'Z')
                || (ch >= '0' && ch <= '9')
                || ch == '_' || ch == '.' || ch == '-';
            builder.Append(allowed ? ch : '_');
            if (builder.Length >= 96)
            {
                break;
            }
        }

        return builder.ToString();
    }
}

/// <summary>Analysis/result record persisted per key (spec §12 exact JSON field names).</summary>
public sealed class SynchronizationResult
{
    [JsonPropertyName("mediaItemId")]
    public string MediaItemId { get; set; } = string.Empty;

    [JsonPropertyName("mediaSourceId")]
    public string MediaSourceId { get; set; } = string.Empty;

    [JsonPropertyName("episodeKey")]
    public string EpisodeKey { get; set; } = string.Empty;

    [JsonPropertyName("filterId")]
    public string FilterId { get; set; } = string.Empty;

    [JsonPropertyName("revisionId")]
    public string? RevisionId { get; set; }

    [JsonPropertyName("fileIdentity")]
    public string FileIdentity { get; set; } = string.Empty;

    [JsonPropertyName("localRuntimeMs")]
    public long? LocalRuntimeMs { get; set; }

    [JsonPropertyName("audioTrackKey")]
    public string AudioTrackKey { get; set; } = string.Empty;

    [JsonPropertyName("subtitleKey")]
    public string SubtitleKey { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public SynchronizationState Status { get; set; } = SynchronizationState.NotAnalyzed;

    [JsonPropertyName("method")]
    public SynchronizationMethod Method { get; set; } = SynchronizationMethod.None;

    [JsonPropertyName("offsetMs")]
    public long OffsetMs { get; set; }

    [JsonPropertyName("scaleFactor")]
    public double ScaleFactor { get; set; } = 1.0;

    [JsonPropertyName("confidence")]
    public double Confidence { get; set; }

    [JsonPropertyName("matchedAnchors")]
    public int MatchedAnchors { get; set; }

    [JsonPropertyName("totalAnchors")]
    public int TotalAnchors { get; set; }

    [JsonPropertyName("medianResidualMs")]
    public long MedianResidualMs { get; set; }

    [JsonPropertyName("p95ResidualMs")]
    public long P95ResidualMs { get; set; }

    [JsonPropertyName("temporalCoverage")]
    public double TemporalCoverage { get; set; }

    [JsonPropertyName("requiresReview")]
    public bool RequiresReview { get; set; }

    [JsonPropertyName("manualOverrideMs")]
    public long? ManualOverrideMs { get; set; }

    [JsonPropertyName("algorithmVersion")]
    public int AlgorithmVersion { get; set; } = 1;

    [JsonPropertyName("analyzedAtUtc")]
    public DateTimeOffset AnalyzedAtUtc { get; set; }

    [JsonPropertyName("settingsVersion")]
    public int SettingsVersion { get; set; } = 1;

    [JsonPropertyName("reviewReason")]
    public string? ReviewReason { get; set; }

    [JsonPropertyName("diagnosticsJson")]
    public string? DiagnosticsJson { get; set; }

    /// <summary>
    /// Wave 2: explicit user approval of an automatic result (dashboard "Apply
    /// correction"). An approved result bypasses the report-only opt-in gate but
    /// still passes every numeric gate; <see cref="SynchronizationMethod.SubtitleTimingOnly"/>
    /// results only apply when this is true and timing-only matching is enabled.
    /// </summary>
    [JsonPropertyName("approvedForEnforcement")]
    public bool ApprovedForEnforcement { get; set; }

    // ---- Wave 3: edition-change / discontinuity data (approximate location + delta) ----

    [JsonPropertyName("discontinuityReferenceMs")]
    public long? DiscontinuityReferenceMs { get; set; }

    [JsonPropertyName("discontinuityLocalMs")]
    public long? DiscontinuityLocalMs { get; set; }

    [JsonPropertyName("discontinuityDeltaMs")]
    public long? DiscontinuityDeltaMs { get; set; }

    [JsonPropertyName("discontinuitySegmentCount")]
    public int? DiscontinuitySegmentCount { get; set; }

    /// <summary>
    /// Wave 8: per-entry absolute snapped times for coarse (VidAngel/JCF 6 s
    /// grid) timelines. Null/absent on non-coarse or legacy results; additive
    /// camelCase list of <c>{entryIndex, originalStartMs, startMs, endMs}</c>.
    /// </summary>
    [JsonPropertyName("entryAdjustments")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<EntryAdjustment>? EntryAdjustments { get; set; }
}

/// <summary>Local manual timing correction (never written into the filter document).</summary>
public sealed class ManualTimingAdjustment
{
    [JsonPropertyName("mediaItemId")]
    public string MediaItemId { get; set; } = string.Empty;

    [JsonPropertyName("mediaSourceId")]
    public string MediaSourceId { get; set; } = string.Empty;

    [JsonPropertyName("episodeKey")]
    public string EpisodeKey { get; set; } = string.Empty;

    [JsonPropertyName("filterId")]
    public string FilterId { get; set; } = string.Empty;

    [JsonPropertyName("revisionId")]
    public string? RevisionId { get; set; }

    /// <summary>Positive = move filter events LATER.</summary>
    [JsonPropertyName("offsetMs")]
    public long OffsetMs { get; set; }

    [JsonPropertyName("localRuntimeMs")]
    public long? LocalRuntimeMs { get; set; }

    [JsonPropertyName("fileIdentity")]
    public string FileIdentity { get; set; } = string.Empty;

    [JsonPropertyName("disabled")]
    public bool Disabled { get; set; }

    [JsonPropertyName("createdAtUtc")]
    public DateTimeOffset CreatedAtUtc { get; set; }

    [JsonPropertyName("updatedAtUtc")]
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

/// <summary>Playback context snapshot used to resolve the effective correction.</summary>
public sealed record SynchronizationContext(
    Guid ItemId,
    string MediaSourceId,
    string EpisodeKey,
    long? RuntimeMs,
    string AudioTrackKey = "",
    string SubtitleKey = "");

/// <summary>Deterministic per-entry transformation counts.</summary>
public sealed record TimelineTransformSummary(
    int TotalEntries,
    int TransformedEntries,
    int ClampedStarts,
    int ClampedEnds,
    int DroppedBeforeStart,
    int DroppedAfterEnd,
    int DroppedDegenerate,
    double ClippedEntryRatio,
    bool ExcessiveClipping,
    bool AnyChange);

/// <summary>Result of resolving/applying a synchronization correction for a timeline.</summary>
public sealed record SynchronizationApplication(
    bool Applied,
    FilterDocument Document,
    SynchronizationState State,
    SynchronizationMethod Method,
    double ScaleFactor,
    long OffsetMs,
    bool RequiresReview,
    string? Note,
    TimelineTransformSummary? Summary)
{
    /// <summary>Wave 8: number of per-entry snap adjustments applied (0 when none).</summary>
    public int AdjustmentCount { get; init; }

    /// <summary>Identity application: no correction, input document instance returned.</summary>
    public static SynchronizationApplication Identity(FilterDocument doc, string? note) => new(
        Applied: false,
        Document: doc,
        State: SynchronizationState.NotAnalyzed,
        Method: SynchronizationMethod.None,
        ScaleFactor: 1.0,
        OffsetMs: 0,
        RequiresReview: false,
        Note: note,
        Summary: null);
}
