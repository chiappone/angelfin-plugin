using System;
using System.Collections.Generic;

namespace AngelFin.Plugin.Api;

/// <summary>
/// The explicit allow list of /AngelFin/* actions reachable without a Jellyfin
/// sign-in. It is intentionally EMPTY: every /AngelFin/* route requires the
/// RequiresElevation (administrator) policy, including /AngelFin,
/// /AngelFin/dashboard, /AngelFin/generate and /AngelFin/styles.css (the
/// Jellyfin settings page embeds its own CSS and never loads styles.css).
/// Direct anonymous hits return 401; there is no standalone landing page.
/// </summary>
public static class AngelFinRouteAllowList
{
    public static readonly IReadOnlySet<(string Controller, string Action)> Entries =
        new HashSet<(string, string)>();

    public static bool Contains(string controller, string action) =>
        Entries.Contains((controller, action));
}
