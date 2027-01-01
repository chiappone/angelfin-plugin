using System;
using System.Text.Json;
using System.Threading.Tasks;
using AngelFin.Plugin.Filters;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace AngelFin.Plugin.Api;

/// <summary>
/// Local filter management endpoints.
///
/// - POST /AngelFin/filters/delete (form field or JSON body: { "filterId": "..." })
///   deletes the local filter document file(s) whose document.filterId matches.
///   The client sends ONLY filterId; the server matches parsed top-level
///   documents inside <see cref="AngelFinRuntime.FilterDataDirectory"/> and
///   deletes only matched files inside that directory. The Community
///   publication (if any) is untouched, and generation jobs/batches/publication
///   records/bindings are left alone.
///
/// Requires the Jellyfin administrator (<see cref="Policies.RequiresElevation"/>)
/// policy; like every /AngelFin/* route (the anonymous allow list is empty).
/// Browser callers must send the web client's Authorization header through
/// scripted requests (never a token in a URL).
/// </summary>
[ApiController]
[Route("AngelFin/filters")]
[Authorize(Policy = Policies.RequiresElevation)]
public sealed class AngelFinFiltersController : ControllerBase
{
    public sealed record DeleteFilterRequest(string? FilterId);

    [HttpPost("delete")]
    public async Task<IActionResult> Delete()
    {
        string? filterId;
        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync();
            filterId = form["filterId"].ToString();
            if (string.IsNullOrWhiteSpace(filterId))
            {
                filterId = null;
            }
        }
        else
        {
            try
            {
                var request = await Request.ReadFromJsonAsync<DeleteFilterRequest>();
                filterId = request?.FilterId;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
            {
                filterId = null;
            }
        }

        return DeleteCore(filterId);
    }

    /// <summary>Core delete handler; shared by the form/JSON action and tests.</summary>
    [NonAction]
    public IActionResult DeleteCore(string? filterId)
    {
        if (string.IsNullOrWhiteSpace(filterId))
        {
            return BadRequest(new { ok = false, error = "filterId is required" });
        }

        var directory = AngelFinRuntime.FilterDataDirectory;
        if (string.IsNullOrWhiteSpace(directory))
        {
            return StatusCode(503, new { ok = false, error = "filter data directory unavailable" });
        }

        var result = FilterRemoval.DeleteFilterFiles(directory, filterId);
        if (result.Ok)
        {
            // The deleted filter no longer applies: best-effort tagline restore.
            AngelFinRuntime.ReconcileTaglinesBestEffort();
            return Ok(new
            {
                ok = true,
                filterId = result.FilterId,
                deleted = true,
                filesDeleted = result.FilesDeleted,
                file = result.FileName
            });
        }

        if (result.FilesDeleted == 0
            && result.Error is not null
            && result.Error.StartsWith("no filter file found", StringComparison.Ordinal))
        {
            return NotFound(new { ok = false, error = result.Error });
        }

        return StatusCode(500, new { ok = false, error = result.Error });
    }

    public sealed record PromoteWarnRequest(string? FilterId, int? EntryIndex);

    /// <summary>Lists all current <c>warn</c> entries in a local filter document.</summary>
    [HttpGet("warn-entries")]
    public IActionResult GetWarnEntries([FromQuery] string? filterId)
    {
        if (string.IsNullOrWhiteSpace(filterId))
        {
            return BadRequest(new { ok = false, error = "filterId is required" });
        }

        var directory = AngelFinRuntime.FilterDataDirectory;
        if (string.IsNullOrWhiteSpace(directory) || !System.IO.Directory.Exists(directory))
        {
            return StatusCode(503, new { ok = false, error = "filter data directory unavailable" });
        }

        var match = FindFilterFile(directory, filterId);
        if (match is null)
        {
            return NotFound(new { ok = false, error = $"no filter file found for '{filterId}'" });
        }

        var doc = match.Value.Document;
        var entries = new System.Collections.Generic.List<object>();
        for (var i = 0; i < doc.Entries.Count; i++)
        {
            var e = doc.Entries[i];
            if (string.Equals(e.RecommendedAction, "warn", StringComparison.OrdinalIgnoreCase))
            {
                entries.Add(new
                {
                    index = i,
                    startMs = e.StartMs,
                    endMs = e.EndMs,
                    category = e.Category,
                    label = e.Label ?? string.Empty,
                    reviewed = e.Provenance?.Reviewed == true
                });
            }
        }

        return Ok(new { ok = true, filterId = doc.FilterId, entries });
    }

    /// <summary>
    /// Promotes all <c>warn</c> entries (or a single <c>entryIndex</c>) in a local
    /// filter document to <c>skip</c>, marks <c>provenance.reviewed = true</c>,
    /// recomputes <c>meta.counts</c>, bumps <c>revision</c>, and writes atomically
    /// with a <c>.bak</c> backup.
    /// </summary>
    [HttpPost("promote-warn")]
    public async Task<IActionResult> PromoteWarn()
    {
        string? filterId = null;
        int? entryIndex = null;
        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync();
            var rawId = form["filterId"].ToString();
            filterId = string.IsNullOrWhiteSpace(rawId) ? null : rawId;
            if (int.TryParse(form["entryIndex"].ToString(), out var parsedIdx))
            {
                entryIndex = parsedIdx;
            }
        }
        else
        {
            try
            {
                var req = await Request.ReadFromJsonAsync<PromoteWarnRequest>();
                filterId = req?.FilterId;
                entryIndex = req?.EntryIndex;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
            {
                filterId = null;
            }
        }

        return PromoteWarnCore(filterId, entryIndex);
    }

    [NonAction]
    public IActionResult PromoteWarnCore(string? filterId, int? entryIndex = null)
    {
        if (string.IsNullOrWhiteSpace(filterId))
        {
            return BadRequest(new { ok = false, error = "filterId is required" });
        }

        var directory = AngelFinRuntime.FilterDataDirectory;
        if (string.IsNullOrWhiteSpace(directory) || !System.IO.Directory.Exists(directory))
        {
            return StatusCode(503, new { ok = false, error = "filter data directory unavailable" });
        }

        var match = FindFilterFile(directory, filterId);
        if (match is null)
        {
            return NotFound(new { ok = false, error = $"no filter file found for '{filterId}'" });
        }

        var (path, doc) = match.Value;
        var promoted = 0;

        if (entryIndex is int idx)
        {
            if (idx < 0 || idx >= doc.Entries.Count)
            {
                return BadRequest(new { ok = false, error = $"entryIndex {idx} out of range" });
            }

            var e = doc.Entries[idx];
            if (string.Equals(e.RecommendedAction, "warn", StringComparison.OrdinalIgnoreCase))
            {
                e.RecommendedAction = "skip";
                e.Provenance ??= new ProvenanceInfo();
                e.Provenance.Reviewed = true;
                promoted++;
            }
        }
        else
        {
            foreach (var e in doc.Entries)
            {
                if (string.Equals(e.RecommendedAction, "warn", StringComparison.OrdinalIgnoreCase))
                {
                    e.RecommendedAction = "skip";
                    e.Provenance ??= new ProvenanceInfo();
                    e.Provenance.Reviewed = true;
                    promoted++;
                }
            }
        }

        var remainingWarn = 0;
        var skipCount = 0;
        var muteCount = 0;
        foreach (var e in doc.Entries)
        {
            if (string.Equals(e.RecommendedAction, "warn", StringComparison.OrdinalIgnoreCase))
            {
                remainingWarn++;
            }
            else if (string.Equals(e.RecommendedAction, "skip", StringComparison.OrdinalIgnoreCase))
            {
                skipCount++;
            }
            else if (string.Equals(e.RecommendedAction, "mute", StringComparison.OrdinalIgnoreCase))
            {
                muteCount++;
            }
        }

        if (promoted > 0)
        {
            SaveUpdatedFilter(path, doc, skipCount, muteCount, remainingWarn);
        }

        return Ok(new
        {
            ok = true,
            filterId = doc.FilterId,
            promoted,
            remainingWarn
        });
    }

    public sealed record UpdateEntryRequest(
        string? FilterId,
        int? EntryIndex,
        string? Action,
        bool? Reviewed,
        int? Severity);

    public sealed record DeleteEntryRequest(string? FilterId, int? EntryIndex);

    public sealed record BulkActionRequest(
        string? FilterId,
        string? Mode,
        string? Category,
        string? Source);

    public sealed record FilterIdRequest(string? FilterId);

    /// <summary>Returns full metadata and all entries for one local filter document.</summary>
    [HttpGet("entries")]
    public IActionResult GetEntries([FromQuery] string? filterId) => GetEntriesCore(filterId);

    [NonAction]
    public IActionResult GetEntriesCore(string? filterId)
    {
        if (string.IsNullOrWhiteSpace(filterId))
        {
            return BadRequest(new { ok = false, error = "filterId is required" });
        }

        var directory = AngelFinRuntime.FilterDataDirectory;
        if (string.IsNullOrWhiteSpace(directory) || !System.IO.Directory.Exists(directory))
        {
            return StatusCode(503, new { ok = false, error = "filter data directory unavailable" });
        }

        var match = FindFilterFile(directory, filterId);
        if (match is null)
        {
            return NotFound(new { ok = false, error = $"no filter file found for '{filterId}'" });
        }

        var (path, doc) = match.Value;
        var counts = ComputeCounts(doc.Entries);
        var entries = new System.Collections.Generic.List<object>(doc.Entries.Count);
        for (var i = 0; i < doc.Entries.Count; i++)
        {
            var e = doc.Entries[i];
            entries.Add(new
            {
                index = i,
                startMs = e.StartMs,
                endMs = e.EndMs,
                category = e.Category ?? string.Empty,
                subcategory = e.Subcategory ?? string.Empty,
                severity = e.Severity,
                recommendedAction = e.RecommendedAction ?? string.Empty,
                label = e.Label ?? string.Empty,
                source = e.Provenance?.Source ?? string.Empty,
                reviewed = e.Provenance?.Reviewed == true
            });
        }

        return Ok(new
        {
            ok = true,
            filterId = doc.FilterId,
            title = doc.Work?.Title ?? string.Empty,
            year = doc.Work?.Year,
            runtimeMs = doc.Edition?.RuntimeMs ?? 0,
            imdbId = doc.Work?.ImdbId ?? string.Empty,
            audioLanguage = doc.Edition?.AudioLanguage ?? string.Empty,
            revision = doc.Revision ?? 0,
            hasBackup = System.IO.File.Exists(path + ".bak"),
            counts = new { mute = counts.Mute, skip = counts.Skip, warn = counts.Warn },
            entries
        });
    }

    /// <summary>Updates action, reviewed state, and/or severity for a single entry.</summary>
    [HttpPost("update-entry")]
    public async Task<IActionResult> UpdateEntry()
    {
        UpdateEntryRequest? req = null;
        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync();
            var filterId = form["filterId"].ToString();
            int? entryIndex = int.TryParse(form["entryIndex"].ToString(), out var i) ? i : null;
            bool? reviewed = bool.TryParse(form["reviewed"].ToString(), out var r) ? r : null;
            int? severity = int.TryParse(form["severity"].ToString(), out var s) ? s : null;
            var action = form["action"].ToString();
            req = new UpdateEntryRequest(
                string.IsNullOrWhiteSpace(filterId) ? null : filterId,
                entryIndex,
                string.IsNullOrWhiteSpace(action) ? null : action,
                reviewed,
                severity);
        }
        else
        {
            try
            {
                req = await Request.ReadFromJsonAsync<UpdateEntryRequest>();
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
            {
                req = null;
            }
        }

        return UpdateEntryCore(req);
    }

    [NonAction]
    public IActionResult UpdateEntryCore(UpdateEntryRequest? req)
    {
        if (req is null || string.IsNullOrWhiteSpace(req.FilterId) || req.EntryIndex is not int idx)
        {
            return BadRequest(new { ok = false, error = "filterId and entryIndex are required" });
        }

        var directory = AngelFinRuntime.FilterDataDirectory;
        if (string.IsNullOrWhiteSpace(directory) || !System.IO.Directory.Exists(directory))
        {
            return StatusCode(503, new { ok = false, error = "filter data directory unavailable" });
        }

        var match = FindFilterFile(directory, req.FilterId);
        if (match is null)
        {
            return NotFound(new { ok = false, error = $"no filter file found for '{req.FilterId}'" });
        }

        var (path, doc) = match.Value;
        if (idx < 0 || idx >= doc.Entries.Count)
        {
            return BadRequest(new { ok = false, error = $"entryIndex {idx} out of range" });
        }

        var entry = doc.Entries[idx];
        var changed = false;

        if (!string.IsNullOrWhiteSpace(req.Action))
        {
            var normalized = req.Action.Trim().ToLowerInvariant();
            if (normalized is not ("warn" or "skip" or "mute"))
            {
                return BadRequest(new { ok = false, error = $"invalid action '{req.Action}' (expected warn, skip, or mute)" });
            }

            if (!string.Equals(entry.RecommendedAction, normalized, StringComparison.OrdinalIgnoreCase))
            {
                entry.RecommendedAction = normalized;
                changed = true;
            }
        }

        if (req.Reviewed is bool rev)
        {
            entry.Provenance ??= new ProvenanceInfo();
            if (entry.Provenance.Reviewed != rev)
            {
                entry.Provenance.Reviewed = rev;
                changed = true;
            }
        }

        if (req.Severity is int sev)
        {
            var clamped = Math.Clamp(sev, 1, 5);
            if (entry.Severity != clamped)
            {
                entry.Severity = clamped;
                changed = true;
            }
        }

        var counts = ComputeCounts(doc.Entries);
        if (changed)
        {
            SaveUpdatedFilter(path, doc, counts.Skip, counts.Mute, counts.Warn);
        }

        return Ok(new
        {
            ok = true,
            filterId = doc.FilterId,
            entryIndex = idx,
            changed,
            counts = new { mute = counts.Mute, skip = counts.Skip, warn = counts.Warn }
        });
    }

    /// <summary>Deletes a single entry from a local filter document atomically with a .bak backup.</summary>
    [HttpPost("delete-entry")]
    public async Task<IActionResult> DeleteEntry()
    {
        DeleteEntryRequest? req = null;
        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync();
            var filterId = form["filterId"].ToString();
            int? entryIndex = int.TryParse(form["entryIndex"].ToString(), out var i) ? i : null;
            req = new DeleteEntryRequest(string.IsNullOrWhiteSpace(filterId) ? null : filterId, entryIndex);
        }
        else
        {
            try
            {
                req = await Request.ReadFromJsonAsync<DeleteEntryRequest>();
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
            {
                req = null;
            }
        }

        return DeleteEntryCore(req);
    }

    [NonAction]
    public IActionResult DeleteEntryCore(DeleteEntryRequest? req)
    {
        if (req is null || string.IsNullOrWhiteSpace(req.FilterId) || req.EntryIndex is not int idx)
        {
            return BadRequest(new { ok = false, error = "filterId and entryIndex are required" });
        }

        var directory = AngelFinRuntime.FilterDataDirectory;
        if (string.IsNullOrWhiteSpace(directory) || !System.IO.Directory.Exists(directory))
        {
            return StatusCode(503, new { ok = false, error = "filter data directory unavailable" });
        }

        var match = FindFilterFile(directory, req.FilterId);
        if (match is null)
        {
            return NotFound(new { ok = false, error = $"no filter file found for '{req.FilterId}'" });
        }

        var (path, doc) = match.Value;
        if (idx < 0 || idx >= doc.Entries.Count)
        {
            return BadRequest(new { ok = false, error = $"entryIndex {idx} out of range" });
        }

        doc.Entries.RemoveAt(idx);
        var counts = ComputeCounts(doc.Entries);
        SaveUpdatedFilter(path, doc, counts.Skip, counts.Mute, counts.Warn);

        return Ok(new
        {
            ok = true,
            filterId = doc.FilterId,
            deletedIndex = idx,
            counts = new { mute = counts.Mute, skip = counts.Skip, warn = counts.Warn }
        });
    }

    /// <summary>Applies a bulk operation to matching entries in a local filter document.</summary>
    [HttpPost("bulk-action")]
    public async Task<IActionResult> BulkAction()
    {
        BulkActionRequest? req = null;
        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync();
            req = new BulkActionRequest(
                NullIfBlank(form["filterId"].ToString()),
                NullIfBlank(form["mode"].ToString()),
                NullIfBlank(form["category"].ToString()),
                NullIfBlank(form["source"].ToString()));
        }
        else
        {
            try
            {
                req = await Request.ReadFromJsonAsync<BulkActionRequest>();
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
            {
                req = null;
            }
        }

        return BulkActionCore(req);
    }

    [NonAction]
    public IActionResult BulkActionCore(BulkActionRequest? req)
    {
        if (req is null || string.IsNullOrWhiteSpace(req.FilterId) || string.IsNullOrWhiteSpace(req.Mode))
        {
            return BadRequest(new { ok = false, error = "filterId and mode are required" });
        }

        var directory = AngelFinRuntime.FilterDataDirectory;
        if (string.IsNullOrWhiteSpace(directory) || !System.IO.Directory.Exists(directory))
        {
            return StatusCode(503, new { ok = false, error = "filter data directory unavailable" });
        }

        var match = FindFilterFile(directory, req.FilterId);
        if (match is null)
        {
            return NotFound(new { ok = false, error = $"no filter file found for '{req.FilterId}'" });
        }

        var (path, doc) = match.Value;
        var mode = req.Mode.Trim().ToLowerInvariant();
        var affected = 0;

        bool MatchesFilter(FilterEntry e)
        {
            if (!string.IsNullOrWhiteSpace(req.Category) &&
                !string.Equals(req.Category, "all", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(e.Category, req.Category, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(req.Source) &&
                !string.Equals(req.Source, "all", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(e.Provenance?.Source, req.Source, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return true;
        }

        switch (mode)
        {
            case "promote-warn-to-skip":
                foreach (var e in doc.Entries)
                {
                    if (MatchesFilter(e) && string.Equals(e.RecommendedAction, "warn", StringComparison.OrdinalIgnoreCase))
                    {
                        e.RecommendedAction = "skip";
                        e.Provenance ??= new ProvenanceInfo();
                        e.Provenance.Reviewed = true;
                        affected++;
                    }
                }

                break;

            case "demote-unreviewed-skip-to-warn":
                foreach (var e in doc.Entries)
                {
                    if (MatchesFilter(e) &&
                        string.Equals(e.RecommendedAction, "skip", StringComparison.OrdinalIgnoreCase) &&
                        e.Provenance?.Reviewed != true)
                    {
                        e.RecommendedAction = "warn";
                        affected++;
                    }
                }

                break;

            case "mark-all-reviewed":
                foreach (var e in doc.Entries)
                {
                    if (MatchesFilter(e) && e.Provenance?.Reviewed != true)
                    {
                        e.Provenance ??= new ProvenanceInfo();
                        e.Provenance.Reviewed = true;
                        affected++;
                    }
                }

                break;

            case "delete-unreviewed-vision":
                for (var i = doc.Entries.Count - 1; i >= 0; i--)
                {
                    var e = doc.Entries[i];
                    var src = e.Provenance?.Source;
                    var isVision = string.Equals(src, "vision-sweep", StringComparison.OrdinalIgnoreCase)
                                   || string.Equals(src, "trickplay-scan", StringComparison.OrdinalIgnoreCase);
                    if (MatchesFilter(e) && isVision && e.Provenance?.Reviewed != true)
                    {
                        doc.Entries.RemoveAt(i);
                        affected++;
                    }
                }

                break;

            default:
                return BadRequest(new { ok = false, error = $"unknown bulk mode '{req.Mode}'" });
        }

        var counts = ComputeCounts(doc.Entries);
        if (affected > 0)
        {
            SaveUpdatedFilter(path, doc, counts.Skip, counts.Mute, counts.Warn);
        }

        return Ok(new
        {
            ok = true,
            filterId = doc.FilterId,
            mode,
            affected,
            counts = new { mute = counts.Mute, skip = counts.Skip, warn = counts.Warn }
        });
    }

    /// <summary>Promotes all <c>warn</c> entries to <c>skip</c> across every local filter JSON.</summary>
    [HttpPost("promote-all-warn")]
    public IActionResult PromoteAllWarn() => PromoteAllWarnCore();

    [NonAction]
    public IActionResult PromoteAllWarnCore()
    {
        var directory = AngelFinRuntime.FilterDataDirectory;
        if (string.IsNullOrWhiteSpace(directory) || !System.IO.Directory.Exists(directory))
        {
            return StatusCode(503, new { ok = false, error = "filter data directory unavailable" });
        }

        var parseOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip
        };

        var filesUpdated = 0;
        var totalPromoted = 0;
        foreach (var file in System.IO.Directory.EnumerateFiles(directory, "*.json", System.IO.SearchOption.TopDirectoryOnly))
        {
            FilterDocument? doc;
            try
            {
                doc = JsonSerializer.Deserialize<FilterDocument>(System.IO.File.ReadAllText(file), parseOptions);
            }
            catch
            {
                continue;
            }

            if (doc is null || doc.Entries.Count == 0)
            {
                continue;
            }

            var promotedHere = 0;
            foreach (var e in doc.Entries)
            {
                if (string.Equals(e.RecommendedAction, "warn", StringComparison.OrdinalIgnoreCase))
                {
                    e.RecommendedAction = "skip";
                    e.Provenance ??= new ProvenanceInfo();
                    e.Provenance.Reviewed = true;
                    promotedHere++;
                }
            }

            if (promotedHere > 0)
            {
                var counts = ComputeCounts(doc.Entries);
                SaveUpdatedFilter(file, doc, counts.Skip, counts.Mute, counts.Warn);
                filesUpdated++;
                totalPromoted += promotedHere;
            }
        }

        return Ok(new { ok = true, filesUpdated, totalPromoted });
    }

    /// <summary>Restores a local filter document from its <c>.bak</c> backup atomically.</summary>
    [HttpPost("restore-backup")]
    public async Task<IActionResult> RestoreBackup()
    {
        string? filterId = null;
        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync();
            filterId = NullIfBlank(form["filterId"].ToString());
        }
        else
        {
            try
            {
                var req = await Request.ReadFromJsonAsync<FilterIdRequest>();
                filterId = req?.FilterId;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
            {
                filterId = null;
            }
        }

        return RestoreBackupCore(filterId);
    }

    [NonAction]
    public IActionResult RestoreBackupCore(string? filterId)
    {
        if (string.IsNullOrWhiteSpace(filterId))
        {
            return BadRequest(new { ok = false, error = "filterId is required" });
        }

        var directory = AngelFinRuntime.FilterDataDirectory;
        if (string.IsNullOrWhiteSpace(directory) || !System.IO.Directory.Exists(directory))
        {
            return StatusCode(503, new { ok = false, error = "filter data directory unavailable" });
        }

        var match = FindFilterFile(directory, filterId);
        if (match is null)
        {
            return NotFound(new { ok = false, error = $"no filter file found for '{filterId}'" });
        }

        var (path, _) = match.Value;
        var backupPath = path + ".bak";
        if (!System.IO.File.Exists(backupPath))
        {
            return NotFound(new { ok = false, error = $"no backup file found for '{filterId}'" });
        }

        var backupContent = System.IO.File.ReadAllText(backupPath);
        AtomicFileWriter.WriteTextAtomic(path, backupContent, createBackup: false);
        return Ok(new { ok = true, filterId, restored = true });
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static (int Mute, int Skip, int Warn) ComputeCounts(System.Collections.Generic.IReadOnlyList<FilterEntry> entries)
    {
        var mute = 0;
        var skip = 0;
        var warn = 0;
        foreach (var e in entries)
        {
            if (string.Equals(e.RecommendedAction, "warn", StringComparison.OrdinalIgnoreCase))
            {
                warn++;
            }
            else if (string.Equals(e.RecommendedAction, "skip", StringComparison.OrdinalIgnoreCase))
            {
                skip++;
            }
            else if (string.Equals(e.RecommendedAction, "mute", StringComparison.OrdinalIgnoreCase))
            {
                mute++;
            }
        }

        return (mute, skip, warn);
    }

    private static void SaveUpdatedFilter(string path, FilterDocument doc, int skipCount, int muteCount, int warnCount)
    {
        doc.Meta ??= new FilterMeta();
        doc.Meta.Counts = new MetaCounts
        {
            Mute = muteCount,
            Skip = skipCount,
            Warn = warnCount > 0 ? warnCount : null
        };
        doc.Revision = (doc.Revision ?? 0) + 1;

        var json = JsonSerializer.Serialize(doc, new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });
        AtomicFileWriter.WriteTextAtomic(path, json, createBackup: true);
    }

    private static (string Path, FilterDocument Document)? FindFilterFile(string directory, string filterId)
    {
        var parseOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip
        };

        foreach (var file in System.IO.Directory.EnumerateFiles(directory, "*.json", System.IO.SearchOption.TopDirectoryOnly))
        {
            try
            {
                var doc = JsonSerializer.Deserialize<FilterDocument>(System.IO.File.ReadAllText(file), parseOptions);
                if (doc is not null && string.Equals(doc.FilterId, filterId, StringComparison.Ordinal))
                {
                    return (file, doc);
                }
            }
            catch
            {
                // Skip unreadable/invalid files.
            }
        }

        return null;
    }
}
