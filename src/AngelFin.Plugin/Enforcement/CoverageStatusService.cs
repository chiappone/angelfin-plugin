using System;
using System.Collections.Generic;
using System.Linq;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Planning;

namespace AngelFin.Plugin.Enforcement;

/// <summary>
/// PLG-033: coverage/limitation surfacing (spec §4, §7). Pure service mapping
/// a FilterDocument's coverage map + the selected revision into per-category
/// statuses and a single status-line string for the plugin status page.
///
/// Rule (§7 — never silently claim filtering succeeded):
/// - when the mode is not "enforce", the status line says so explicitly;
/// - when a category is enabled in prefs but coverage is notAnalyzed, the
///   status line states that NO filtering is applied for that category.
/// </summary>
public sealed class CoverageStatusService
{
    public enum CoverageState
    {
        NotAnalyzed,
        Partial,
        Complete
    }

    public sealed record CategoryCoverage(
        string Category,
        CoverageState State,
        bool EnabledInPrefs);

    public sealed record CoverageReport(
        string? RevisionId,
        string Mode,
        IReadOnlyList<CategoryCoverage> Categories,
        string StatusLine);

    private static readonly string[] KnownCategories =
    {
        "language", "sexNudity", "violence", "substances", "misc"
    };

    /// <summary>
    /// Evaluate coverage for a document. <paramref name="mode"/> is the raw
    /// FilterPreferences.Mode string ("enforce" | "notify" | "report-only").
    /// </summary>
    public CoverageReport Evaluate(
        FilterDocument? document,
        string? mode,
        CategoryToggles? toggles = null)
    {
        ArgumentNullException.ThrowIfNull(mode);
        var coverage = document?.Coverage;
        var revisionId = document?.RevisionId;
        toggles ??= new CategoryToggles();

        var categories = KnownCategories
            .Select(c => new CategoryCoverage(c, ParseState(coverage, c), toggles.IsEnabled(c)))
            .ToList();

        return new CoverageReport(
            revisionId,
            mode,
            categories,
            BuildStatusLine(categories, mode, revisionId));
    }

    private static CoverageState ParseState(CoverageInfo? coverage, string category)
    {
        var raw = category switch
        {
            "language" => coverage?.Language,
            "sexNudity" => coverage?.SexNudity,
            "violence" => coverage?.Violence,
            "substances" => coverage?.Substances,
            "misc" => coverage?.Misc,
            _ => null
        };

        return (raw?.Trim().ToLowerInvariant()) switch
        {
            "complete" or "full" => CoverageState.Complete,
            "partial" => CoverageState.Partial,
            _ => CoverageState.NotAnalyzed
        };
    }

    private static string BuildStatusLine(
        IReadOnlyList<CategoryCoverage> categories, string mode, string? revisionId)
    {
        var isEnforcing = string.Equals(mode?.Trim().ToLowerInvariant(), "enforce", StringComparison.Ordinal);

        var prefix = isEnforcing
            ? "AngelFin: enforcing"
            : $"AngelFin: {mode} — no filtering actions are being executed";

        var revision = string.IsNullOrWhiteSpace(revisionId)
            ? string.Empty
            : $" | revision: {revisionId}";

        var parts = categories
            .Select(c =>
            {
                var name = c.State switch
                {
                    CoverageState.Complete => $"{c.Category}: complete",
                    CoverageState.Partial => $"{c.Category}: partial",
                    _ when c.EnabledInPrefs =>
                        $"{c.Category}: not analyzed — NO filtering applied for this category",
                    _ => $"{c.Category}: not analyzed (disabled in preferences)"
                };
                return name;
            })
            .ToList();

        return $"{prefix}{revision} | {string.Join(", ", parts)}";
    }
}
