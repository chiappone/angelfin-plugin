using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Generation.Pipeline;

namespace AngelFin.Plugin.Synchronization;

/// <summary>
/// A locally usable subtitle track selected for synchronization analysis.
/// <see cref="SubtitleKey"/> identifies the track without exposing its text —
/// persisted results/diagnostics never carry raw subtitle text.
/// </summary>
public sealed record LocalSubtitleSet(
    IReadOnlyList<SubtitleCue> Cues,
    string SubtitleKey,
    string Source,
    string? Language,
    bool ChecksPassed,
    string? RejectReason);

/// <summary>
/// Pure contract for resolving a usable LOCAL subtitle track for an item
/// (embedded text tracks, sidecar files beside the media file, and — only when
/// enabled — the subtitlecat fallback). Jellyfin-free so the analyzer and the
/// service stay unit-testable without MediaBrowser types.
/// </summary>
public interface ILocalSubtitleSource
{
    Task<LocalSubtitleSet?> GetAsync(
        Guid itemId,
        string? mediaPath,
        long? runtimeMs,
        SynchronizationSettings settings,
        CancellationToken cancellationToken = default);
}
