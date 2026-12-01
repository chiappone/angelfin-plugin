using System;
using System.Collections.Generic;
using AngelFin.Plugin.Planning;
using PreferencesFilterPreferences = AngelFin.Plugin.Preferences.FilterPreferences;

namespace AngelFin.Plugin.Enforcement;

/// <summary>
/// PLG-030: resolves the effective per-user preference document and maps it
/// onto the compile-engine preference record (<see cref="Planning.FilterPreferences"/>).
///
/// Resolution: user store (user file merged over server defaults, which may be
/// seeded from plugin configuration) → this mapping. The enforcement mode is
/// inherited from the server default (plugin configuration) when the user file
/// does not specify one (<see cref="Preferences.FilterPreferences.ModeSpecified"/>).
/// </summary>
public static class UserPreferenceResolver
{
    /// <summary>Maps a resolved per-user preferences document to the compile-engine shape.</summary>
    public static Planning.FilterPreferences ToPlanning(PreferencesFilterPreferences user, string baseMode)
    {
        ArgumentNullException.ThrowIfNull(user);

        return new Planning.FilterPreferences
        {
            MuteLeadMs = user.MuteLeadMs,
            MuteTailMs = user.MuteTailMs,
            SkipLeadMs = user.SkipLeadMs,
            SkipLandingMs = user.SkipLandingMs,
            UserSeekGraceMs = user.UserSeekGraceMs,
            ClusterSkipGapMs = user.ClusterSkipGapMs,
            Categories = new CategoryToggles
            {
                Language = Toggle(user.Categories, "language", defaultValue: true),
                SexNudity = Toggle(user.Categories, "sexNudity", defaultValue: true),
                Violence = Toggle(user.Categories, "violence", defaultValue: true),
                Substances = Toggle(user.Categories, "substances", defaultValue: false),
                Misc = Toggle(user.Categories, "misc", defaultValue: true)
            },
            ActionOverrides = new Dictionary<string, string>(user.ActionOverrides),
            MinSeverity = user.MinSeverity,
            OnlyReviewed = user.OnlyReviewed,
            Mode = user.Mode is not null ? ModeToString(user.Mode.Value) : baseMode
        };
    }

    private static bool Toggle(IReadOnlyDictionary<string, bool> categories, string key, bool defaultValue) =>
        categories.TryGetValue(key, out var value) ? value : defaultValue;

    private static string ModeToString(Preferences.FilterMode mode) => mode switch
    {
        Preferences.FilterMode.ReportOnly => "report-only",
        Preferences.FilterMode.Notify => "notify",
        _ => "enforce"
    };
}
