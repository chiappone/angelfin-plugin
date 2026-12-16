using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Analysis.Trickplay;

namespace AngelFin.Plugin.Generation.Analysis.Vision;

/// <summary>One evidence candidate: a vision hit timestamp worth showing a reviewer.</summary>
public sealed record VisionEvidenceCandidate(long HitStartMs, string? Type = null, double? Confidence = null);

/// <summary>One manifest row in <c>evidence.json</c>: a cropped JPEG written under <c>evidence/</c>.</summary>
public sealed record VisionEvidenceFrame(long HitStartMs, string? Type, double? Confidence, string File);

/// <summary>
/// Builds the reviewer evidence bundle a job hands to the Community publish
/// step: one cropped trickplay frame per vision hit that survives into the
/// final draft, written next to <c>draft.json</c> as
/// <c>evidence/frame-0000.jpg</c> + <c>evidence.json</c> manifest rows.
///
/// Artifacts:
/// <list type="bullet">
/// <item><c>vision-evidence-candidates.json</c> — written by the vision-confirm
/// stage: entries the vision model confirmed (entry startMs + category + verdict confidence).</item>
/// <item><c>sweep-hits.json</c> — written by the vision-sweep stage: the raw
/// <see cref="VisionSweepHit"/> list (absolute timestamps from actual sheet geometry).</item>
/// <item><c>evidence.json</c> + <c>evidence/</c> — written by the assemble-draft
/// stage: the frames + manifest the runner uploads to the published revision.</item>
/// </list>
/// All writes are best-effort for I/O — evidence never fails a generation job.
/// </summary>
public static class VisionEvidenceBuilder
{
    public const string CandidateArtifact = "vision-evidence-candidates.json";
    public const string SweepHitsArtifact = "sweep-hits.json";
    public const string ManifestFileName = "evidence.json";
    public const string FramesDirectory = "evidence";

    /// <summary>Hard cap on frames per revision (registry takes ≤64 per request; uploader chunks).</summary>
    public const int MaxFrames = 100;

    /// <summary>At most this many frames per merged sweep scene window.</summary>
    public const int MaxHitsPerEntry = 3;

    private static readonly JsonSerializerOptions ArtifactJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    /// <summary>Persists the vision-confirm stage's confirmed-entry candidates.</summary>
    public static void WriteCandidates(string workDir, IEnumerable<VisionEvidenceCandidate> candidates)
    {
        try
        {
            File.WriteAllText(
                Path.Combine(workDir, CandidateArtifact),
                JsonSerializer.Serialize(candidates.ToList(), ArtifactJson));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Evidence is best-effort; a write failure leaves the stage intact.
        }
    }

    /// <summary>Persists the vision-sweep stage's raw hit list for evidence matching at assemble time.</summary>
    public static void WriteSweepHits(string workDir, IReadOnlyList<VisionSweepHit> hits)
    {
        try
        {
            File.WriteAllText(
                Path.Combine(workDir, SweepHitsArtifact),
                JsonSerializer.Serialize(hits ?? Array.Empty<VisionSweepHit>(), ArtifactJson));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort.
        }
    }

    /// <summary>
    /// Collects evidence candidates that still map onto the FINAL (merged,
    /// normalized) draft entries:
    /// - confirm-stage candidates whose hit timestamp falls inside a skip entry;
    /// - sweep hits whose timestamp falls inside a skip entry whose provenance
    ///   source is <c>vision-sweep</c> (up to <see cref="MaxHitsPerEntry"/> per entry).
    /// Deduplicated by hit timestamp, sorted ascending, capped at <see cref="MaxFrames"/>.
    /// </summary>
    public static List<VisionEvidenceCandidate> CollectCandidates(
        string workDir, IReadOnlyList<FilterEntry> entries)
    {
        var result = new List<VisionEvidenceCandidate>();
        if (entries is null || entries.Count == 0)
        {
            return result;
        }

        var seen = new HashSet<long>();

        bool InSurvivingSkipEntry(long hitMs)
        {
            foreach (var e in entries)
            {
                if (IsSkip(e) && hitMs >= e.StartMs && hitMs <= e.EndMs)
                {
                    return true;
                }
            }

            return false;
        }

        foreach (var c in ReadCandidates(workDir))
        {
            if (c is null || c.HitStartMs < 0 || !InSurvivingSkipEntry(c.HitStartMs) || !seen.Add(c.HitStartMs))
            {
                continue;
            }

            result.Add(c);
        }

        var hits = ReadSweepHits(workDir);
        foreach (var e in entries)
        {
            if (!IsSkip(e) || !string.Equals(e.Provenance?.Source, "vision-sweep", StringComparison.Ordinal))
            {
                continue;
            }

            var perEntry = hits
                .Where(h => h is not null && h.StartMs >= e.StartMs && h.StartMs <= e.EndMs)
                .OrderBy(h => h.StartMs)
                .Take(MaxHitsPerEntry);
            foreach (var h in perEntry)
            {
                if (h.StartMs < 0 || !seen.Add(h.StartMs))
                {
                    continue;
                }

                result.Add(new VisionEvidenceCandidate(h.StartMs, e.Category, h.Confidence));
            }
        }

        return result
            .OrderBy(c => c.HitStartMs)
            .Take(MaxFrames)
            .ToList();
    }

    /// <summary>
    /// Crops one JPEG per candidate and writes <c>evidence/frame-NNNN.jpg</c>
    /// plus the <c>evidence.json</c> manifest. Clears any stale frames/manifest
    /// first so a resumed assemble stage never mixes old frames in. Returns the
    /// manifest rows actually written (empty when there is no trickplay, no
    /// candidates, or every crop failed).
    /// </summary>
    public static List<VisionEvidenceFrame> WriteFrames(
        string workDir,
        IReadOnlyList<FilterEntry> entries,
        TrickplaySheetSet? set)
    {
        var manifest = new List<VisionEvidenceFrame>();
        var manifestPath = Path.Combine(workDir, ManifestFileName);
        var framesDir = Path.Combine(workDir, FramesDirectory);
        try
        {
            if (Directory.Exists(framesDir))
            {
                foreach (var file in Directory.EnumerateFiles(framesDir, "*.jpg"))
                {
                    File.Delete(file);
                }
            }

            if (set is not null)
            {
                var candidates = CollectCandidates(workDir, entries);
                var index = 0;
                foreach (var candidate in candidates)
                {
                    var jpeg = TrickplayTileCropper.CropTileJpeg(set, candidate.HitStartMs);
                    if (jpeg is null || jpeg.Length == 0)
                    {
                        continue; // sheet missing/unreadable — skip this frame, keep the rest
                    }

                    Directory.CreateDirectory(framesDir);
                    var fileName = "frame-" + index.ToString("0000", System.Globalization.CultureInfo.InvariantCulture) + ".jpg";
                    File.WriteAllBytes(Path.Combine(framesDir, fileName), jpeg);
                    manifest.Add(new VisionEvidenceFrame(
                        candidate.HitStartMs, candidate.Type, candidate.Confidence,
                        FramesDirectory + "/" + fileName));
                    index++;
                }
            }

            File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, ArtifactJson));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Partial evidence is still valid; make sure a manifest exists so
            // the uploader sees what was actually written.
            try
            {
                File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, ArtifactJson));
            }
            catch (Exception inner) when (inner is IOException or UnauthorizedAccessException)
            {
                // Give up silently — no manifest means no evidence upload.
            }
        }

        return manifest;
    }

    private static List<VisionEvidenceCandidate> ReadCandidates(string workDir)
    {
        return ReadArtifact<List<VisionEvidenceCandidate>>(workDir, CandidateArtifact) ?? [];
    }

    private static List<VisionSweepHit> ReadSweepHits(string workDir)
    {
        return ReadArtifact<List<VisionSweepHit>>(workDir, SweepHitsArtifact) ?? [];
    }

    private static T? ReadArtifact<T>(string workDir, string name)
    {
        var path = Path.Combine(workDir, name);
        if (!File.Exists(path))
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), ArtifactJson);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return default;
        }
    }

    private static bool IsSkip(FilterEntry e) =>
        e is not null && string.Equals(e.RecommendedAction, "skip", StringComparison.OrdinalIgnoreCase);
}
