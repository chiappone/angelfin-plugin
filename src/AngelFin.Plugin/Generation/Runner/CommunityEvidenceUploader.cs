using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Generation.Analysis.Vision;
using AngelFin.Plugin.Registry;

namespace AngelFin.Plugin.Generation.Runner;

/// <summary>
/// Reads the job's reviewer-evidence manifest (<c>evidence.json</c> written by
/// the pipeline's assemble stage next to <c>draft.json</c>) plus the cropped
/// JPEGs under <c>evidence/</c> and uploads them to the Community revision
/// that was just published. Best-effort: no manifest → nothing to do; a
/// corrupt manifest or failed upload is reported as an error string and never
/// fails the completed job or the publication.
/// </summary>
public static class CommunityEvidenceUploader
{
    private static readonly JsonSerializerOptions ManifestJson = new()
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Loads the job's evidence frames as upload items (base64 JPEGs). Returns
    /// an empty list when there is no manifest, it is unreadable, or every
    /// referenced frame file is missing. Files whose resolved path escapes the
    /// job's <c>evidence/</c> directory are ignored. When supplied,
    /// <paramref name="seasonNumber"/>/<paramref name="episodeNumber"/> are
    /// stamped on every loaded item (series revisions carry per-episode
    /// coordinates; the movie path passes nothing and leaves them null).
    /// </summary>
    public static IReadOnlyList<CommunityEvidenceUploadItem> LoadItems(
        string? workDirectory, int? seasonNumber = null, int? episodeNumber = null)
    {
        var items = new List<CommunityEvidenceUploadItem>();
        if (string.IsNullOrWhiteSpace(workDirectory))
        {
            return items;
        }

        var manifestPath = Path.Combine(workDirectory, VisionEvidenceBuilder.ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            return items;
        }

        List<VisionEvidenceFrame>? rows;
        try
        {
            rows = JsonSerializer.Deserialize<List<VisionEvidenceFrame>>(
                File.ReadAllText(manifestPath), ManifestJson);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return items;
        }

        if (rows is null || rows.Count == 0)
        {
            return items;
        }

        string root;
        try
        {
            root = Path.GetFullPath(workDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return items;
        }

        var framesRoot = Path.GetFullPath(Path.Combine(root, VisionEvidenceBuilder.FramesDirectory))
            + Path.DirectorySeparatorChar;
        foreach (var row in rows)
        {
            if (row is null || string.IsNullOrWhiteSpace(row.File))
            {
                continue;
            }

            string full;
            try
            {
                full = Path.GetFullPath(Path.Combine(root, row.File));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            // Never read outside the job's evidence directory (manifest is
            // plugin-written, but treat it as untrusted input anyway).
            if (!full.StartsWith(framesRoot, StringComparison.Ordinal) || !File.Exists(full))
            {
                continue;
            }

            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(full);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (bytes.Length == 0)
            {
                continue;
            }

            items.Add(new CommunityEvidenceUploadItem(
                row.HitStartMs, row.Type, row.Confidence, Convert.ToBase64String(bytes),
                seasonNumber, episodeNumber));
        }

        return items;
    }

    /// <summary>
    /// Uploads the job's evidence frames to a published revision. Returns
    /// <c>(Uploaded: null, Error: null)</c> when there was nothing to upload.
    /// Never throws for transport or registry failures (cancellation still
    /// propagates) — the caller logs the error and keeps the job completed.
    /// </summary>
    public static async Task<(int? Uploaded, string? Error)> TryUploadAsync(
        ICommunityDraftClient client,
        string? filterId,
        string? revisionId,
        string? workDirectory,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filterId) || string.IsNullOrWhiteSpace(revisionId) ||
            string.IsNullOrWhiteSpace(workDirectory))
        {
            return (null, null);
        }

        var items = LoadItems(workDirectory);
        if (items.Count == 0)
        {
            return (null, null);
        }

        return await TryUploadItemsAsync(client, filterId, revisionId, items, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Uploads a prepared list of evidence frames to a published revision.
    /// Returns <c>(Uploaded: null, Error: null)</c> when there is nothing to
    /// upload (empty list or blank ids). Never throws for transport or
    /// registry failures (cancellation still propagates) — the caller logs
    /// the error and keeps the publication intact.
    /// </summary>
    public static async Task<(int? Uploaded, string? Error)> TryUploadItemsAsync(
        ICommunityDraftClient client,
        string filterId,
        string revisionId,
        IReadOnlyList<CommunityEvidenceUploadItem> items,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filterId) || string.IsNullOrWhiteSpace(revisionId) ||
            items is null || items.Count == 0)
        {
            return (null, null);
        }

        try
        {
            var result = await client.UploadEvidenceAsync(
                filterId, revisionId, items, cancellationToken).ConfigureAwait(false);
            return (result.Saved, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, ex.GetType().Name + ": " + ex.Message);
        }
    }
}
