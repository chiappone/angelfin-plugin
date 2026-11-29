using System;
using System.Collections.Generic;
using System.Linq;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Planning;

namespace AngelFin.Plugin.Enforcement;

/// <summary>
/// PLG-032: final post-compile pass applying PER-USER preferences on top of the
/// compile-time defaults.
///
/// Pipeline position (do not confuse with PLG-015's compile-time pass):
///
///   FilterLoader → PreferencePostProcessor (this class) → PlaybackPlanCompiler
///   → SanityCapService → coordinator
///
/// The compile-time pass inside <see cref="PlaybackPlanCompiler"/> (and the
/// coordinator's CompilePlan) uses server-default preferences; this pass runs
/// on user preferences and rewrites the entries BEFORE a final compile, so
/// per-user category toggles, severity floors and actionOverrides take
/// precedence. It is intentionally a separate step and does NOT modify
/// PlaybackPlanCompiler.cs (sibling-owned).
///
/// Transforms:
/// 1. drop entries for categories disabled in prefs (CategoryToggles);
/// 2. drop entries below the user's MinSeverity floor;
/// 3. drop unreviewed entries when OnlyReviewed is set;
/// 4. remap actions via ActionOverrides — "category/subcategory" keys take
///    precedence over bare "category" keys; "none" drops the entry entirely;
/// 5. hand the rewritten document to the compiler and then to
///    <see cref="SanityCapService"/> so §7 caps apply after user prefs.
///
/// Pure: no I/O, no clock, deterministic. Idempotent (applying twice yields
/// the same plan).
/// </summary>
public sealed class PreferencePostProcessor
{
    private static readonly HashSet<string> KnownActions = new(StringComparer.Ordinal)
    {
        "mute", "skip", "none"
    };

    public PlaybackPlan Apply(FilterDocument document, FilterPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(preferences);

        var warnings = new List<string>();
        var kept = new List<FilterEntry>();

        foreach (var entry in document.Entries)
        {
            if (!preferences.Categories.IsEnabled(entry.Category))
            {
                warnings.Add($"Post-processor: dropped entry [{entry.StartMs}–{entry.EndMs}] — category '{entry.Category}' is disabled.");
                continue;
            }

            if (entry.Severity < preferences.MinSeverity)
            {
                warnings.Add($"Post-processor: dropped entry [{entry.StartMs}–{entry.EndMs}] ({entry.Category}) — severity {entry.Severity} below floor {preferences.MinSeverity}.");
                continue;
            }

            if (preferences.OnlyReviewed && entry.Provenance?.Reviewed != true)
            {
                warnings.Add($"Post-processor: dropped entry [{entry.StartMs}–{entry.EndMs}] ({entry.Category}) — not reviewed and onlyReviewed is set.");
                continue;
            }

            var action = ResolveOverride(entry, preferences, warnings);
            if (action == "none")
            {
                warnings.Add($"Post-processor: dropped entry [{entry.StartMs}–{entry.EndMs}] ({entry.Category}) — actionOverride remapped it to 'none'.");
                continue;
            }

            if (!string.Equals(action, entry.RecommendedAction?.Trim().ToLowerInvariant(), StringComparison.Ordinal))
            {
                warnings.Add($"Post-processor: remapped entry [{entry.StartMs}–{entry.EndMs}] ({entry.Category}) from '{entry.RecommendedAction}' to '{action}'.");
            }

            kept.Add(new FilterEntry
            {
                StartMs = entry.StartMs,
                EndMs = entry.EndMs,
                RecommendedAction = action,
                Category = entry.Category,
                Subcategory = entry.Subcategory,
                Severity = entry.Severity,
                Label = entry.Label,
                Provenance = entry.Provenance
            });
        }

        var rewritten = new FilterDocument
        {
            SchemaVersion = document.SchemaVersion,
            FilterId = document.FilterId,
            RevisionId = document.RevisionId,
            Revision = document.Revision,
            Work = document.Work,
            Edition = document.Edition,
            Coverage = document.Coverage,
            Entries = kept
        };

        var compiled = new PlaybackPlanCompiler().Compile(rewritten, preferences);
        var capped = new SanityCapService().Apply(compiled, document.Edition.RuntimeMs);

        return capped with
        {
            Warnings = warnings.Concat(capped.Warnings).ToList()
        };
    }

    private static string ResolveOverride(FilterEntry entry, FilterPreferences prefs, List<string> warnings)
    {
        var sub = entry.Subcategory;
        if (!string.IsNullOrEmpty(sub)
            && prefs.ActionOverrides.TryGetValue($"{entry.Category}/{sub}", out var subAction))
        {
            return Normalize(subAction, $"{entry.Category}/{sub}", warnings);
        }

        if (prefs.ActionOverrides.TryGetValue(entry.Category, out var action))
        {
            return Normalize(action, entry.Category, warnings);
        }

        var recommended = entry.RecommendedAction?.Trim().ToLowerInvariant() ?? "none";
        return KnownActions.Contains(recommended) ? recommended : "none";
    }

    private static string Normalize(string action, string key, List<string> warnings)
    {
        var normalized = action.Trim().ToLowerInvariant();
        if (!KnownActions.Contains(normalized))
        {
            warnings.Add($"Post-processor: unknown action '{action}' for '{key}' treated as 'none'.");
            return "none";
        }

        return normalized;
    }
}
