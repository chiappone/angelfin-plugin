using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace AngelFin.Plugin.Filters.Jcf;

/// <summary>
/// Identity/runtime context for converting a JCF sidecar into an AngelFin
/// filter document. <see cref="SeasonNumber"/> and <see cref="EpisodeNumber"/>
/// switch the converter from a schema-v1 movie output to a schema-v3 series
/// document with one episode block.
/// </summary>
public sealed class JcfTargetContext
{
    /// <summary>Movie TMDB id, or the SERIES TMDB id for an episode target. Required.</summary>
    public long? TmdbId { get; init; }

    public string? ImdbId { get; init; }

    public string? Title { get; init; }

    public int? Year { get; init; }

    public long RuntimeMs { get; init; }

    public string FilterId { get; init; } = string.Empty;

    public int? SeasonNumber { get; init; }

    public int? EpisodeNumber { get; init; }

    public string? EpisodeTitle { get; init; }

    /// <summary>Sidecar file name used in meta.description when the JCF has no SOURCE line.</summary>
    public string? SourceFileName { get; init; }

    public bool IsEpisode => SeasonNumber.HasValue || EpisodeNumber.HasValue;
}

/// <summary>Conversion outcome: the filter document plus dropped/skipped counts.</summary>
public sealed class JcfConversionResult
{
    public required FilterDocument Document { get; init; }

    public int EntryCount { get; init; }

    public int DroppedStructural { get; init; }

    public int DroppedCapped { get; init; }

    public int SkippedMalformed { get; init; }
}

/// <summary>
/// Pure converter from a parsed <see cref="JcfDocument"/> to an AngelFin
/// <see cref="FilterDocument"/> that passes <see cref="FilterLoader.Validate"/>.
/// Normalization, structural drops, interval splitting and cumulative caps are
/// applied here so the emitted document is always valid.
/// </summary>
public static class JcfToFilterDocumentConverter
{
    public const long MaxSingleIntervalMs = 600_000;
    public const double SkipCapFraction = 0.50;
    public const double MuteCapFraction = 0.30;
    private const int MaxLabelLength = 240;

    public static JcfConversionResult Convert(JcfDocument document, JcfTargetContext target)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(target);

        ValidateTarget(target);

        var entries = new List<FilterEntry>();
        var droppedStructural = 0;
        var skippedMalformed = document.SkippedMalformed;

        foreach (var cue in document.Cues)
        {
            if (cue is null)
            {
                skippedMalformed++;
                continue;
            }

            var rawCategory = cue.Category?.Trim() ?? string.Empty;
            if (rawCategory.Length == 0)
            {
                skippedMalformed++;
                continue;
            }

            var dot = rawCategory.IndexOf('.');
            var primary = (dot >= 0 ? rawCategory[..dot] : rawCategory).Trim();
            if (primary.Length == 0)
            {
                skippedMalformed++;
                continue;
            }

            if (primary.Equals("Structural", StringComparison.OrdinalIgnoreCase))
            {
                droppedStructural++;
                continue;
            }

            var suffix = dot >= 0 ? rawCategory[(dot + 1)..].Trim() : string.Empty;
            var subcategory = suffix.Length > 0 ? ToKebabCase(suffix) : null;
            var category = MapCategory(primary);
            var severity = MapSeverity(primary, subcategory);
            var action = MapAction(cue.Channel, cue.Action);
            var label = BuildLabel(cue.Description, subcategory, category);

            var startMs = Math.Max(0, cue.StartMs);
            var endMs = cue.EndMs;
            if (endMs <= startMs)
            {
                endMs = startMs + 1000;
            }

            if (startMs >= target.RuntimeMs)
            {
                continue; // starts at or beyond the target runtime: unusable
            }

            if (endMs > target.RuntimeMs)
            {
                endMs = target.RuntimeMs;
            }

            if (endMs <= startMs)
            {
                continue;
            }

            var cursor = startMs;
            while (endMs - cursor > MaxSingleIntervalMs)
            {
                entries.Add(CreateEntry(cursor, cursor + MaxSingleIntervalMs, action, category, subcategory, severity, label));
                cursor += MaxSingleIntervalMs;
            }

            entries.Add(CreateEntry(cursor, endMs, action, category, subcategory, severity, label));
        }

        // Stable sort by startMs (loader rule: entries sorted by start time).
        var sorted = entries.OrderBy(e => e.StartMs).ToList();

        // Cumulative hard caps: plain sums of (end - start) per action; drop
        // chronological suffix entries until both skip (<= 50%) and mute
        // (<= 30%) fit their per-action caps.
        long skipMs = 0;
        long muteMs = 0;
        foreach (var entry in sorted)
        {
            var duration = entry.EndMs - entry.StartMs;
            if (string.Equals(entry.RecommendedAction, "skip", StringComparison.OrdinalIgnoreCase))
            {
                skipMs += duration;
            }
            else if (string.Equals(entry.RecommendedAction, "mute", StringComparison.OrdinalIgnoreCase))
            {
                muteMs += duration;
            }
        }

        var droppedCapped = 0;
        while (sorted.Count > 0
            && (ExceedsCap(skipMs, target.RuntimeMs, SkipCapFraction)
                || ExceedsCap(muteMs, target.RuntimeMs, MuteCapFraction)))
        {
            var last = sorted[^1];
            sorted.RemoveAt(sorted.Count - 1);
            var duration = last.EndMs - last.StartMs;
            if (string.Equals(last.RecommendedAction, "skip", StringComparison.OrdinalIgnoreCase))
            {
                skipMs -= duration;
            }
            else if (string.Equals(last.RecommendedAction, "mute", StringComparison.OrdinalIgnoreCase))
            {
                muteMs -= duration;
            }

            droppedCapped++;
        }

        var counts = new MetaCounts
        {
            Mute = sorted.Count(e => string.Equals(e.RecommendedAction, "mute", StringComparison.OrdinalIgnoreCase)),
            Skip = sorted.Count(e => string.Equals(e.RecommendedAction, "skip", StringComparison.OrdinalIgnoreCase))
        };
        var meta = new FilterMeta
        {
            Label = "JCF import",
            Description = BuildMetaDescription(document, target),
            Counts = counts
        };
        var coverage = PartialCoverage();
        var title = FirstNonBlank(target.Title, document.Title, target.IsEpisode ? "Unknown series" : "Unknown");
        var imdbId = FirstNonBlankOrNull(target.ImdbId, document.ImdbId);
        var year = target.Year ?? document.Year;

        FilterDocument result;
        if (target.IsEpisode)
        {
            var episode = new FilterEpisode
            {
                SeasonNumber = target.SeasonNumber,
                EpisodeNumber = target.EpisodeNumber,
                EpisodeTitle = string.IsNullOrWhiteSpace(target.EpisodeTitle) ? null : target.EpisodeTitle,
                Edition = new EditionInfo { Name = "jcf", RuntimeMs = target.RuntimeMs },
                Coverage = coverage,
                Entries = sorted
            };
            result = new FilterDocument
            {
                SchemaVersion = 3,
                FilterId = target.FilterId,
                RevisionId = null,
                Revision = 1,
                Work = new WorkInfo
                {
                    TmdbId = target.TmdbId,
                    ImdbId = imdbId,
                    Title = title,
                    Year = year,
                    MediaType = "series"
                },
                Episodes = new List<FilterEpisode> { episode },
                Meta = meta
            };
        }
        else
        {
            result = new FilterDocument
            {
                SchemaVersion = 1,
                FilterId = target.FilterId,
                RevisionId = null,
                Revision = 1,
                Work = new WorkInfo
                {
                    TmdbId = target.TmdbId,
                    ImdbId = imdbId,
                    Title = title,
                    Year = year,
                    MediaType = "movie"
                },
                Edition = new EditionInfo { Name = "jcf", RuntimeMs = target.RuntimeMs },
                Coverage = coverage,
                Entries = sorted,
                Meta = meta
            };
        }

        return new JcfConversionResult
        {
            Document = result,
            EntryCount = sorted.Count,
            DroppedStructural = droppedStructural,
            DroppedCapped = droppedCapped,
            SkippedMalformed = skippedMalformed
        };
    }

    private static void ValidateTarget(JcfTargetContext target)
    {
        if (target.RuntimeMs <= 0)
        {
            throw new ArgumentException("runtimeMs must be > 0", nameof(target));
        }

        if (string.IsNullOrWhiteSpace(target.FilterId))
        {
            throw new ArgumentException("filterId is required", nameof(target));
        }

        if (target.TmdbId is not long tmdbId || tmdbId <= 0)
        {
            throw new ArgumentException("tmdbId is required", nameof(target));
        }

        if (target.SeasonNumber.HasValue != target.EpisodeNumber.HasValue)
        {
            throw new ArgumentException(
                "seasonNumber and episodeNumber must be supplied together for an episode target", nameof(target));
        }

        if (target.SeasonNumber is < 0 || target.EpisodeNumber is < 0)
        {
            throw new ArgumentException("seasonNumber and episodeNumber must be >= 0", nameof(target));
        }
    }

    private static bool ExceedsCap(long sumMs, long runtimeMs, double capFraction) =>
        (double)sumMs / runtimeMs > capFraction;

    private static string MapCategory(string primary) => primary.ToLowerInvariant() switch
    {
        "language" => "language",
        "sexualreferences" => "sexNudity",
        "sexandnudity" => "sexNudity",
        "violence" => "violence",
        "substances" => "substances",
        "medical" => "misc",
        "sex" => "sexNudity",
        "drugs" => "substances",
        "fear" => "misc",
        _ => "misc"
    };

    private static string MapAction(string? channel, string? action)
    {
        var normalizedChannel = channel?.Trim().ToLowerInvariant();
        if (normalizedChannel == "audio")
        {
            return "mute";
        }

        if (normalizedChannel is "video" or "both")
        {
            return "skip";
        }

        var normalizedAction = action?.Trim().ToLowerInvariant();
        return normalizedAction == "mute" ? "mute" : "skip";
    }

    private static int MapSeverity(string primary, string? subcategory)
    {
        if (string.IsNullOrEmpty(subcategory))
        {
            return 3;
        }

        var prefix = primary.ToLowerInvariant() switch
        {
            "sexandnudity" => "sexnudity",
            _ => primary.ToLowerInvariant()
        };
        var key = prefix + "." + subcategory.ToLowerInvariant();
        return key switch
        {
            "violence.gore" => 5,
            "violence.disturbing" => 5,
            "sexnudity.graphic" => 5,
            "sexnudity.sexual-assault" => 5,
            "violence.graphic" => 4,
            "sexnudity.full-nudity" => 4,
            "sexualreferences.explicit-words" => 4,
            "language.racial-and-bigoted-slurs" => 4,
            "violence.moderate" => 3,
            "sexnudity.implied-sex" => 3,
            "sexnudity.physical-intimacy" => 3,
            "sexnudity.partial-nudity" => 3,
            "substances.illegal-drugs" => 3,
            "language.blasphemy" => 3,
            "violence.mild" => 2,
            "violence.jump-scares" => 2,
            "substances.tobacco" => 2,
            "substances.alcohol" => 2,
            "language.general-profanity" => 2,
            "medical.events" => 2,
            "sexualreferences.contextual-dialogue" => 2,
            "sexualreferences.visuals" => 2,
            "sexnudity.mild" => 1,
            "medical.bodily-functions" => 1,
            _ => 3
        };
    }

    private static string BuildLabel(string? description, string? subcategory, string category)
    {
        if (!string.IsNullOrWhiteSpace(description))
        {
            var collapsed = CollapseWhitespace(description);
            if (collapsed.Length > 0)
            {
                return collapsed.Length > MaxLabelLength ? collapsed[..MaxLabelLength] : collapsed;
            }
        }

        var taxonomy = subcategory ?? ToKebabCase(category) ?? category;
        return Humanize(taxonomy);
    }

    private static string BuildMetaDescription(JcfDocument document, JcfTargetContext target)
    {
        var reference = !string.IsNullOrWhiteSpace(document.Source)
            ? document.Source.Trim()
            : !string.IsNullOrWhiteSpace(target.SourceFileName)
                ? target.SourceFileName.Trim()
                : "unknown source";
        return $"Imported from JCF sidecar (source: {reference})";
    }

    private static CoverageInfo PartialCoverage() => new()
    {
        Language = "partial",
        SexNudity = "partial",
        Violence = "partial",
        Substances = "partial",
        Misc = "partial"
    };

    private static FilterEntry CreateEntry(
        long startMs,
        long endMs,
        string action,
        string category,
        string? subcategory,
        int severity,
        string label) => new()
    {
        StartMs = startMs,
        EndMs = endMs,
        RecommendedAction = action,
        Category = category,
        Subcategory = subcategory,
        Severity = severity,
        Label = label,
        Provenance = new ProvenanceInfo
        {
            Source = "imported",
            Confidence = null,
            Reviewed = false
        }
    };

    private static string FirstNonBlank(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }

        return string.Empty;
    }

    private static string? FirstNonBlankOrNull(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }

        return null;
    }

    private static string CollapseWhitespace(string value)
    {
        var builder = new StringBuilder(value.Length);
        var previousWasWhitespace = false;
        foreach (var ch in value.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!previousWasWhitespace)
                {
                    builder.Append(' ');
                    previousWasWhitespace = true;
                }
            }
            else
            {
                builder.Append(ch);
                previousWasWhitespace = false;
            }
        }

        return builder.ToString().Trim();
    }

    private static string Humanize(string kebab)
    {
        var words = kebab.Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            return kebab;
        }

        var builder = new StringBuilder(kebab.Length);
        for (var i = 0; i < words.Length; i++)
        {
            var word = words[i];
            if (i > 0)
            {
                builder.Append(' ');
            }

            if (word.Length > 0)
            {
                if (i == 0)
                {
                    builder.Append(char.ToUpperInvariant(word[0]));
                    if (word.Length > 1)
                    {
                        builder.Append(word[1..].ToLowerInvariant());
                    }
                }
                else
                {
                    builder.Append(word.ToLowerInvariant());
                }
            }
        }

        return builder.ToString();
    }

    private static string? ToKebabCase(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        var builder = new StringBuilder(trimmed.Length + 4);
        for (var i = 0; i < trimmed.Length; i++)
        {
            var c = trimmed[i];
            if (char.IsUpper(c))
            {
                var previous = i > 0 ? trimmed[i - 1] : '\0';
                var previousLowerOrDigit = i > 0 && (char.IsLower(previous) || char.IsDigit(previous));
                var previousUpper = i > 0 && char.IsUpper(previous);
                var nextLower = i + 1 < trimmed.Length && char.IsLower(trimmed[i + 1]);
                if (i > 0 && (previousLowerOrDigit || (previousUpper && nextLower)))
                {
                    AppendDash(builder);
                }

                builder.Append(char.ToLowerInvariant(c));
            }
            else if (char.IsLetterOrDigit(c))
            {
                builder.Append(char.ToLowerInvariant(c));
            }
            else
            {
                AppendDash(builder);
            }
        }

        return builder.ToString().Trim('-');
    }

    private static void AppendDash(StringBuilder builder)
    {
        if (builder.Length > 0 && builder[^1] != '-')
        {
            builder.Append('-');
        }
    }
}
