using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Generation.Analysis;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Generation.Subtitles;

namespace AngelFin.Plugin.Synchronization;

/// <summary>
/// Jellyfin-side local subtitle acquisition adapter for synchronization
/// analysis. Tries embedded text tracks first (via the existing multi-track
/// provider, in its preference order), then external sidecar files beside the
/// media file (<c>Movie.srt</c>, <c>Movie.en.srt</c>, <c>.vtt</c>; size cap
/// 4 MB), and only when <see cref="SynchronizationSettings.EnableSubtitlecatFallbackForSync"/>
/// is true and an <see cref="ISubtitleAcquisitionService"/> is available, the
/// subtitlecat fallback. Every candidate must pass the shared
/// <see cref="SubtitleQualityGate"/> as usable. Never throws: failures log a
/// warning and return null. No subtitle text is logged or persisted — only the
/// track hash key.
/// </summary>
public sealed class JellyfinLocalSubtitleSource : ILocalSubtitleSource
{
    private const long MaxSidecarBytes = 4 * 1024 * 1024;

    private readonly IMultiTrackEmbeddedSubtitleProvider? _embedded;
    private readonly ISubtitleAcquisitionService? _acquisition;
    private readonly Func<Guid, string?>? _pathResolver;
    private readonly Action<string>? _warn;

    public JellyfinLocalSubtitleSource(
        IMultiTrackEmbeddedSubtitleProvider? embedded = null,
        ISubtitleAcquisitionService? acquisition = null,
        Func<Guid, string?>? pathResolver = null,
        Action<string>? warn = null)
    {
        _embedded = embedded;
        _acquisition = acquisition;
        _pathResolver = pathResolver;
        _warn = warn;
    }

    public async Task<LocalSubtitleSet?> GetAsync(
        Guid itemId,
        string? mediaPath,
        long? runtimeMs,
        SynchronizationSettings settings,
        CancellationToken cancellationToken = default)
    {
        settings ??= new SynchronizationSettings().Clamp();
        try
        {
            if (itemId == Guid.Empty)
            {
                return null;
            }

            var path = mediaPath;
            if (string.IsNullOrWhiteSpace(path) && _pathResolver is not null)
            {
                try
                {
                    path = _pathResolver(itemId);
                }
                catch
                {
                    path = null;
                }
            }

            var embedded = await TryEmbeddedAsync(itemId, path, runtimeMs, cancellationToken).ConfigureAwait(false);
            if (embedded is not null)
            {
                return embedded;
            }

            var sidecar = TrySidecars(path, runtimeMs);
            if (sidecar is not null)
            {
                return sidecar;
            }

            if (settings.EnableSubtitlecatFallbackForSync && _acquisition is not null)
            {
                return await TrySubtitlecatAsync(itemId, path, runtimeMs, cancellationToken).ConfigureAwait(false);
            }

            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"local subtitle source failed ({ex.GetType().Name}: {ex.Message})");
            return null;
        }
    }

    private async Task<LocalSubtitleSet?> TryEmbeddedAsync(
        Guid itemId,
        string? mediaPath,
        long? runtimeMs,
        CancellationToken cancellationToken)
    {
        if (_embedded is null)
        {
            return null;
        }

        var title = string.IsNullOrWhiteSpace(mediaPath)
            ? itemId.ToString("D")
            : Path.GetFileNameWithoutExtension(mediaPath);

        var lastReject = (string?)null;
        try
        {
            await foreach (var candidate in _embedded.ExtractCandidatesAsync(
                title ?? itemId.ToString("D"),
                "english",
                cancellationToken,
                itemId.ToString("D")).ConfigureAwait(false))
            {
                if (candidate is null || string.IsNullOrWhiteSpace(candidate.Text))
                {
                    continue;
                }

                var assessment = SubtitleQualityGate.Evaluate(candidate.Text, runtimeMs, englishPreferred: true);
                if (!assessment.Usable)
                {
                    lastReject = assessment.RejectionReason;
                    continue;
                }

                var cues = SubtitleParser.Parse(candidate.Text);
                if (cues.Count == 0)
                {
                    lastReject = "no cues could be parsed";
                    continue;
                }

                var trackIndex = candidate.TrackIndex?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "0";
                var key = "embedded:" + trackIndex + ":" + Hash12(candidate.Text);
                return new LocalSubtitleSet(
                    cues,
                    key,
                    "embedded",
                    candidate.Language,
                    assessment.ChecksPassed,
                    lastReject);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"embedded subtitle extraction failed ({ex.GetType().Name}: {ex.Message})");
        }

        return null;
    }

    private LocalSubtitleSet? TrySidecars(string? mediaPath, long? runtimeMs)
    {
        if (string.IsNullOrWhiteSpace(mediaPath))
        {
            return null;
        }

        string directory;
        string stem;
        try
        {
            directory = Path.GetDirectoryName(Path.GetFullPath(mediaPath)) ?? string.Empty;
            stem = Path.GetFileNameWithoutExtension(mediaPath);
        }
        catch
        {
            return null;
        }

        if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(stem) || !Directory.Exists(directory))
        {
            return null;
        }

        List<string> files;
        try
        {
            files = Directory.EnumerateFiles(directory)
                .Where(f => IsSidecarFor(f, stem))
                .OrderBy(f => string.Equals(Path.GetFileNameWithoutExtension(f), stem, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _warn?.Invoke($"sidecar subtitle scan failed ({ex.GetType().Name}: {ex.Message})");
            return null;
        }

        var lastReject = (string?)null;
        foreach (var file in files)
        {
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists || info.Length <= 0 || info.Length > MaxSidecarBytes)
                {
                    if (info.Exists && info.Length > MaxSidecarBytes)
                    {
                        lastReject = "sidecar exceeds the 4 MB size cap";
                    }

                    continue;
                }

                var text = File.ReadAllText(file);
                var assessment = SubtitleQualityGate.Evaluate(text, runtimeMs, englishPreferred: true);
                if (!assessment.Usable)
                {
                    lastReject = assessment.RejectionReason;
                    continue;
                }

                var cues = SubtitleParser.Parse(text);
                if (cues.Count == 0)
                {
                    lastReject = "no cues could be parsed";
                    continue;
                }

                var hashCode = Hash12(
                    info.Name + "|" + info.LastWriteTimeUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + "|" + info.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
                return new LocalSubtitleSet(
                    cues,
                    "sidecar:" + hashCode,
                    "sidecar",
                    null,
                    assessment.ChecksPassed,
                    lastReject);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                _warn?.Invoke($"sidecar subtitle read failed ({ex.GetType().Name})");
            }
        }

        return null;
    }

    private static bool IsSidecarFor(string file, string stem)
    {
        var extension = Path.GetExtension(file);
        if (!string.Equals(extension, ".srt", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(extension, ".vtt", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var name = Path.GetFileNameWithoutExtension(file);
        if (name.Length < stem.Length)
        {
            return false;
        }

        if (!name.StartsWith(stem, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (name.Length == stem.Length)
        {
            return true;
        }

        if (name[stem.Length] != '.')
        {
            return false;
        }

        var suffix = name[(stem.Length + 1)..];
        return suffix.Length > 0 && suffix.All(static c => char.IsLetterOrDigit(c) || c == '-' || c == '_');
    }

    private async Task<LocalSubtitleSet?> TrySubtitlecatAsync(
        Guid itemId,
        string? mediaPath,
        long? runtimeMs,
        CancellationToken cancellationToken)
    {
        try
        {
            var title = string.IsNullOrWhiteSpace(mediaPath)
                ? itemId.ToString("D")
                : Path.GetFileNameWithoutExtension(mediaPath);
            var acquired = await _acquisition!.AcquireAsync(
                new SubtitleAcquisitionRequest(
                    Title: title ?? itemId.ToString("D"),
                    ItemId: itemId.ToString("D"),
                    RuntimeMs: runtimeMs),
                cancellationToken).ConfigureAwait(false);
            if (acquired?.SubtitleText is not { Length: > 0 } text)
            {
                return null;
            }

            var assessment = SubtitleQualityGate.Evaluate(text, runtimeMs, englishPreferred: true);
            if (!assessment.Usable)
            {
                return null;
            }

            var cues = SubtitleParser.Parse(text);
            if (cues.Count == 0)
            {
                return null;
            }

            return new LocalSubtitleSet(
                cues,
                "subtitlecat:" + Hash12(text),
                "subtitlecat",
                "english",
                assessment.ChecksPassed,
                null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"subtitlecat fallback failed ({ex.GetType().Name}: {ex.Message})");
            return null;
        }
    }

    private static string Hash12(string text)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        return hash[..12];
    }
}
