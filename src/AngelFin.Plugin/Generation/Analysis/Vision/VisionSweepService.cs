using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Analysis.Llm;
using AngelFin.Plugin.Generation.Analysis.Trickplay;
using AngelFin.Plugin.Generation.Pipeline;

namespace AngelFin.Plugin.Generation.Analysis.Vision;

/// <summary>
/// Stage-3 whole-movie vision sweep (PLG-100a) upgraded with the resilient
/// wrapper-stripping JSON parser, annotated 5×5 sub-grid splitting, per-tile
/// adaptive shadow/contrast enhancement, optional 2× upscaled single-tile
/// confirmation pass, IMDb Parents Guide prompt hints, and warn-by-default
/// safe actions ported from <c>af_trickplay_scan.py</c>.
///
/// Uses the set's ACTUAL geometry (grid cols x rows, per-tile interval)
/// everywhere — never hardcoding 10000 ms or 10×10.
/// </summary>
public sealed class VisionSweepService
{
    private const string ViolenceType = "violence";
    private const double ViolenceConfidenceFloor = 0.6;
    private const double DefaultTupleConfidence = 0.8;
    private const int MaxDescChars = 60;
    private const long DupOverlapMs = 5000;
    private const long StartPadMs = 2000;
    private const long EndPadMs = 3000;

    internal static readonly Regex ThinkBlocks = new(
        @"<think>[\s\S]*?</think>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CodeFence = new(
        @"^```(?:json)?\s*|\s*```$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex HitsKey = new(
        """["']?(?:hits|segments)["']?\s*:""", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex EmptyHitsArray = new(
        @"\[\s*\]", RegexOptions.Compiled);

    // Lenient fallback for malformed JSON (unescaped quotes in desc, trailing prose).
    private static readonly Regex HitObject = new(
        @"\{[^{}]*?""row""\s*:\s*(\d+)[^{}]*?""col""\s*:\s*(\d+)[^{}]*?""type""\s*:\s*""(sexual|nudity|violence)""" +
        @"[^{}]*?""confidence""\s*:\s*([\d.]+)[^{}]*?""desc""\s*:\s*""([^""]*)""",
        RegexOptions.Compiled);

    private readonly TrickplaySheetReader _reader;
    private readonly LlmChatClient _chat;
    private readonly Action<string>? _log;

    public VisionSweepService(TrickplaySheetReader reader, LlmChatClient chat, Action<string>? log = null)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _chat = chat ?? throw new ArgumentNullException(nameof(chat));
        _log = log;
    }

    public async Task<IReadOnlyList<VisionSweepHit>> SweepAsync(
        TrickplaySheetSet? set,
        string model,
        string endpointUrl,
        string apiKey,
        CancellationToken ct,
        string? provider = null,
        VisionSweepOptions? options = null) =>
        (await SweepWithStatsAsync(set, model, endpointUrl, apiKey, ct, provider, options).ConfigureAwait(false)).Hits;

    /// <summary>
    /// Sweeps every sheet in the set with the vision model. When
    /// <paramref name="options"/> enables sub-grid splitting and the sheet file
    /// decodes via SkiaSharp, splits into labeled enhanced sub-grids (e.g.
    /// four 5×5 grids per 10×10 sheet) with optional 2× upscaled single-tile
    /// confirmation. Otherwise falls back to sending the whole sheet with the
    /// resilient parser. Sheet failures are logged and skipped — never thrown.
    /// </summary>
    public async Task<VisionSweepResult> SweepWithStatsAsync(
        TrickplaySheetSet? set,
        string model,
        string endpointUrl,
        string apiKey,
        CancellationToken ct,
        string? provider = null,
        VisionSweepOptions? options = null)
    {
        var hits = new List<VisionSweepHit>();
        var totalSheets = set?.SheetPaths.Count ?? 0;
        if (set is null || set.IntervalMs <= 0 || set.TileWidth <= 0 || set.TileHeight <= 0 ||
            set.SheetPaths.Count == 0)
        {
            return new VisionSweepResult(hits, totalSheets, 0, totalSheets);
        }

        var cols = set.TileWidth;
        var rows = set.TileHeight;
        var tilesPerSheet = (long)cols * rows;
        var analyzed = 0;
        var failed = 0;
        var summaryEvidenceSheets = 0;
        var subgridSize = options?.SubgridSize ?? 0;
        var enhance = options?.EnhanceTiles ?? false;
        var confirmTiles = options?.ConfirmTiles ?? false;
        var imdbBullets = options?.ImdbSexNudityBullets;
        var includeSexNudity = options?.IncludeSexNudity ?? true;
        var includeViolence = options?.IncludeViolence ?? true;

        for (var sheetIndex = 0; sheetIndex < set.SheetPaths.Count; sheetIndex++)
        {
            var sheetPath = set.SheetPaths[sheetIndex];
            var sheetStartMs = sheetIndex * tilesPerSheet * set.IntervalMs;
            var sheetEndMs = (sheetIndex + 1) * tilesPerSheet * set.IntervalMs;
            var subgrids = subgridSize > 0
                ? TrickplayImageProcessor.SplitAnnotatedSubgrids(sheetPath, rows, cols, subgridSize, enhance)
                : null;

            if (subgrids is not null && subgrids.Count > 0)
            {
                var sheetOk = true;
                var sheetHadEvidence = false;
                var sheetCandidates = new List<SweepHitCandidate>();
                var seenCoords = new HashSet<(int Row, int Col)>();

                for (var subIdx = 0; subIdx < subgrids.Count; subIdx++)
                {
                    var chunk = subgrids[subIdx];
                    options?.OnProgress?.Invoke(new VisionSweepProgress(
                        sheetIndex + 1,
                        set.SheetPaths.Count,
                        subIdx + 1,
                        subgrids.Count,
                        sheetStartMs,
                        sheetEndMs,
                        hits.Count,
                        $"Scanning sheet {sheetIndex + 1}/{set.SheetPaths.Count} · grid {subIdx + 1}/{subgrids.Count}"));

                    var subPrompt = BuildSubgridPrompt(
                        chunk.SubRows, chunk.SubCols, chunk.Labeled, imdbBullets, includeSexNudity, includeViolence);
                    string subReply;
                    try
                    {
                        subReply = await _chat.CompleteVisionAsync(
                            endpointUrl, model, apiKey, new[] { chunk.DataUrl }, subPrompt, ct, provider)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        sheetOk = false;
                        _log?.Invoke($"[sweep] sheet {sheetIndex} subgrid ({chunk.RowOffset},{chunk.ColOffset}) failed: {ex.Message}");
                        continue;
                    }

                    if (HasRecognizableSweepResult(subReply))
                    {
                        sheetHadEvidence = true;
                    }

                    var parsedSub = ParseSweepReply(subReply, chunk.SubRows, chunk.SubCols, zeroIndexed: true);
                    if (parsedSub is null)
                    {
                        sheetOk = false;
                        _log?.Invoke($"[sweep] sheet {sheetIndex} subgrid ({chunk.RowOffset},{chunk.ColOffset}): unparseable response ({subReply.Length} char(s))");
                        continue;
                    }

                    foreach (var h in parsedSub)
                    {
                        var absRow = Math.Clamp(chunk.RowOffset + h.Row, 0, rows - 1);
                        var absCol = Math.Clamp(chunk.ColOffset + h.Col, 0, cols - 1);
                        if (seenCoords.Add((absRow, absCol)))
                        {
                            sheetCandidates.Add(h with { Row = absRow, Col = absCol });
                        }
                    }
                }

                if (sheetHadEvidence)
                {
                    summaryEvidenceSheets++;
                }

                if (sheetOk)
                {
                    analyzed++;
                }
                else
                {
                    failed++;
                }

                var sheetConfirmed = 0;
                foreach (var candidate in sheetCandidates)
                {
                    var reason = candidate.Desc;
                    if (confirmTiles)
                    {
                        options?.OnProgress?.Invoke(new VisionSweepProgress(
                            sheetIndex + 1,
                            set.SheetPaths.Count,
                            subgrids.Count,
                            subgrids.Count,
                            sheetStartMs,
                            sheetEndMs,
                            hits.Count,
                            $"Confirming hit r{candidate.Row}c{candidate.Col} on sheet {sheetIndex + 1}/{set.SheetPaths.Count}…"));

                        var tileUrl = TrickplayImageProcessor.CropUpscaledTileDataUrl(
                            sheetPath, candidate.Row, candidate.Col, rows, cols, scale: 2, enhance: enhance);
                        if (!string.IsNullOrEmpty(tileUrl))
                        {
                            string confirmReply;
                            try
                            {
                                var confirmPrompt = BuildConfirmTilePrompt(candidate.Type);
                                confirmReply = await _chat.CompleteVisionAsync(
                                    endpointUrl, model, apiKey, new[] { tileUrl }, confirmPrompt, ct, provider)
                                    .ConfigureAwait(false);
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                _log?.Invoke($"[sweep] confirm failed on sheet {sheetIndex} r{candidate.Row}c{candidate.Col}: {ex.Message}");
                                continue;
                            }

                            var (confirmed, confirmReason) = ParseConfirmTileResponse(confirmReply);
                            if (!confirmed)
                            {
                                _log?.Invoke($"[sweep] sheet {sheetIndex} r{candidate.Row}c{candidate.Col} rejected in confirmation: {confirmReason}");
                                continue;
                            }

                            if (!string.IsNullOrWhiteSpace(confirmReason))
                            {
                                reason = TruncateDesc(confirmReason);
                            }
                        }
                    }

                    var tileIndex = sheetIndex * tilesPerSheet + (long)candidate.Row * cols + candidate.Col;
                    var startMs = tileIndex * set.IntervalMs;
                    hits.Add(new VisionSweepHit(startMs, startMs + set.IntervalMs, candidate.Type, candidate.Confidence, reason));
                    sheetConfirmed++;
                }

                options?.OnProgress?.Invoke(new VisionSweepProgress(
                    sheetIndex + 1,
                    set.SheetPaths.Count,
                    subgrids.Count,
                    subgrids.Count,
                    sheetStartMs,
                    sheetEndMs,
                    hits.Count,
                    $"Done sheet {sheetIndex + 1}/{set.SheetPaths.Count} ({sheetCandidates.Count} candidate(s), {sheetConfirmed} confirmed)"));

                continue;
            }

            // Fallback: whole-sheet mode (when sub-grid splitting is disabled or sheet isn't decodable).
            var dataUrl = _reader.SheetBase64(set, sheetIndex);
            if (dataUrl.Length == 0)
            {
                failed++;
                _log?.Invoke($"[sweep] sheet {sheetIndex}: missing/unreadable sheet, skipped");
                continue;
            }

            options?.OnProgress?.Invoke(new VisionSweepProgress(
                sheetIndex + 1,
                set.SheetPaths.Count,
                1,
                1,
                sheetStartMs,
                sheetEndMs,
                hits.Count,
                $"Scanning sheet {sheetIndex + 1}/{set.SheetPaths.Count}…"));

            var prompt = BuildSweepPrompt(cols, rows, set.IntervalMs, imdbBullets);
            string reply;
            try
            {
                reply = await _chat.CompleteVisionAsync(
                    endpointUrl, model, apiKey, new[] { dataUrl }, prompt, ct, provider)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                _log?.Invoke($"[sweep] sheet {sheetIndex} failed: {ex.Message}");
                continue;
            }

            var parsed = ParseSweepReply(reply, rows, cols, zeroIndexed: false);
            if (HasRecognizableSweepResult(reply))
            {
                summaryEvidenceSheets++;
            }

            if (parsed is null)
            {
                failed++;
                _log?.Invoke($"[sweep] sheet {sheetIndex}: unparseable response ({reply.Length} char(s))");
                continue;
            }

            analyzed++;
            foreach (var h in parsed)
            {
                var tileIndex = sheetIndex * tilesPerSheet + (long)(h.Row - 1) * cols + (h.Col - 1);
                var startMs = tileIndex * set.IntervalMs;
                hits.Add(new VisionSweepHit(startMs, startMs + set.IntervalMs, h.Type, h.Confidence, h.Desc));
            }
        }

        return new VisionSweepResult(
            hits, set.SheetPaths.Count, analyzed, failed, summaryEvidenceSheets);
    }

    /// <summary>
    /// Converts sweep hits into filter entries, merging same/adjacent tiles
    /// into scene windows. Unreviewed <c>sexNudity</c> visual hits default to
    /// <c>warn</c> unless <paramref name="autoSkipConfirmed"/> is true.
    /// </summary>
    public IReadOnlyList<FilterEntry> HitsToEntries(
        TrickplaySheetSet? set,
        IReadOnlyList<VisionSweepHit> hits,
        IReadOnlyList<FilterEntry> existing,
        bool autoSkipConfirmed = false)
    {
        var entries = new List<FilterEntry>();
        if (set is null || set.IntervalMs <= 0 || set.TileWidth <= 0 || set.TileHeight <= 0)
        {
            return entries;
        }

        var tileMs = (long)set.IntervalMs;

        var windows = new List<SweepWindow>();
        foreach (var hit in hits)
        {
            if (hit is null)
            {
                continue;
            }

            var last = windows.Count > 0 ? windows[^1] : null;
            var sameOrBothNonViolence = last is not null &&
                (string.Equals(hit.Type, last.Type, StringComparison.Ordinal) ||
                 (!hit.Type.Equals(ViolenceType, StringComparison.Ordinal) &&
                  !last.Type.Equals(ViolenceType, StringComparison.Ordinal)));

            if (last is not null && sameOrBothNonViolence &&
                Math.Abs(hit.StartMs - last.EndMs) <= tileMs * 2)
            {
                last.EndMs = hit.EndMs;
                last.MaxConf = Math.Max(last.MaxConf, hit.Confidence);
                if (!string.IsNullOrEmpty(hit.Description) && string.IsNullOrEmpty(last.Description))
                {
                    last.Description = hit.Description;
                }
            }
            else
            {
                windows.Add(new SweepWindow(hit.StartMs, hit.EndMs, hit.Type, hit.Description, hit.Confidence));
            }
        }

        foreach (var w in windows)
        {
            var isViolence = w.Type.Equals(ViolenceType, StringComparison.Ordinal);
            var category = isViolence ? CategoryActions.Violence : CategoryActions.SexNudity;

            var isDup = false;
            foreach (var e in existing)
            {
                if (e is not null &&
                    e.StartMs < w.EndMs + DupOverlapMs &&
                    e.EndMs > w.StartMs - DupOverlapMs &&
                    e.Category.Equals(category, StringComparison.Ordinal))
                {
                    isDup = true;
                    break;
                }
            }

            if (isDup)
            {
                continue;
            }

            if (isViolence && w.MaxConf < ViolenceConfidenceFloor)
            {
                continue;
            }

            var confidenceLabel = w.MaxConf.ToString("0.00", CultureInfo.InvariantCulture);
            var action = isViolence || autoSkipConfirmed ? "skip" : "warn";
            entries.Add(new FilterEntry
            {
                StartMs = Math.Max(0, w.StartMs - StartPadMs),
                EndMs = w.EndMs + EndPadMs,
                RecommendedAction = action,
                Category = category,
                Subcategory = w.Type,
                Severity = isViolence ? 4 : 3,
                Label = isViolence
                    ? $"[VISION v{confidenceLabel}] {w.Description}"
                    : $"[REVIEW] {w.Description} (v{confidenceLabel})",
                Provenance = new ProvenanceInfo { Source = "vision-sweep", Reviewed = false },
            });
        }

        return entries;
    }

    internal static string BuildSweepPrompt(
        int cols, int rows, int intervalMs, IReadOnlyList<string>? imdbBullets = null)
    {
        var tileSeconds = intervalMs / 1000.0;
        var gridSeconds = (double)cols * rows * tileSeconds;
        var header = string.Create(CultureInfo.InvariantCulture,
            $"This is a seek-bar thumbnail grid from a movie: {cols} columns x {rows} rows, " +
            $"read left-to-right, top-to-bottom. Each tile is {Seconds(tileSeconds)} seconds of film; " +
            $"the grid covers {Seconds(gridSeconds)} consecutive seconds.");
        var hints = ImdbParentsGuideService.FormatPromptHints(imdbBullets);
        return header + "\n" +
            "Scan EVERY tile. Report tiles containing: (a) nudity, partial nudity, lingerie, kissing, or sexual/intimate content, " +
            "(b) graphic violence (blood, gore, attacks, weapons causing injury).\n" +
            "Darkness alone is NOT content. IGNORE combat/armor/aircraft/vehicles/shirtless non-intimate scenes when flagging sexual/nudity.\n" +
            hints +
            "Answer ONLY JSON: {\"hits\": [{\"row\": <1-" + rows + ">, \"col\": <1-" + cols +
            ">, \"type\": \"sexual\"|\"nudity\"|\"violence\", \"confidence\": <0-1>, " +
            "\"desc\": \"<5 words>\"}]}. Empty array if none.";
    }

    /// <summary>
    /// Builds the 0-indexed sub-grid prompt respecting the requested visual
    /// categories so both <c>sexNudity</c> and <c>violence</c> are preserved
    /// when enabled.
    /// </summary>
    internal static string BuildSubgridPrompt(
        int rows,
        int cols,
        bool labeled,
        IReadOnlyList<string>? imdbBullets = null,
        bool includeSexNudity = true,
        bool includeViolence = true)
    {
        var labelHint = labeled
            ? "Each tile has thin grid borders and a [row,col] label in its top-left corner.\n"
            : string.Empty;
        var hints = includeSexNudity ? ImdbParentsGuideService.FormatPromptHints(imdbBullets) : string.Empty;

        if (includeSexNudity && includeViolence)
        {
            return
                $"You are inspecting a {rows}x{cols} Trickplay video contact sheet grid.\n" +
                $"Rows are 0-indexed from top (0) to bottom ({rows - 1}).\n" +
                $"Columns are 0-indexed from left (0) to right ({cols - 1}).\n" +
                labelHint + "\n" +
                "Task: Scan EVERY tile and report any tiles showing:\n" +
                "(a) nudity, partial nudity, lingerie/underwear, kissing, sexual activity, or intimate bedroom/making-out scenes " +
                "(\"type\": \"sexual\" or \"nudity\"),\n" +
                "(b) graphic violence — blood, gore, physical attacks, or weapons causing injury (\"type\": \"violence\").\n" +
                "IMPORTANT GUARDRAILS:\n" +
                "- Darkness alone is NOT content.\n" +
                "- Ordinary clothed conversation, aircraft, jets, ships, cars, other vehicles, and armor alone are NOT content.\n" +
                "- Do NOT flag shirtless non-intimate scenes or combat/action poses as \"sexual\" or \"nudity\".\n" +
                hints + "\n" +
                "Output format:\n" +
                "Return ONLY valid JSON: {\"hits\": [{\"row\": <0-" + (rows - 1) + ">, \"col\": <0-" + (cols - 1) +
                ">, \"type\": \"sexual\"|\"nudity\"|\"violence\", \"confidence\": <0-1>, \"desc\": \"<short>\"}]}.\n" +
                "If no tiles match, return [] or {\"hits\": []} with no extra commentary.";
        }

        if (includeViolence && !includeSexNudity)
        {
            return
                $"You are inspecting a {rows}x{cols} Trickplay video contact sheet grid.\n" +
                $"Rows are 0-indexed from top (0) to bottom ({rows - 1}).\n" +
                $"Columns are 0-indexed from left (0) to right ({cols - 1}).\n" +
                labelHint + "\n" +
                "Task: Scan EVERY tile and identify any tiles showing graphic violence — blood, gore, " +
                "physical attacks, or weapons causing injury.\n" +
                "IMPORTANT GUARDRAILS:\n" +
                "- Darkness alone is NOT content.\n" +
                "- Ignore non-violent vehicles, aircraft, armor, and ordinary clothed conversation.\n\n" +
                "Output format:\n" +
                "Return ONLY valid JSON: {\"hits\": [{\"row\": <0-" + (rows - 1) + ">, \"col\": <0-" + (cols - 1) +
                ">, \"type\": \"violence\", \"confidence\": <0-1>, \"desc\": \"<short>\"}]}.\n" +
                "If no tiles match, return [] or {\"hits\": []} with no extra commentary.";
        }

        return
            $"You are inspecting a {rows}x{cols} Trickplay video contact sheet grid.\n" +
            $"Rows are 0-indexed from top (0) to bottom ({rows - 1}).\n" +
            $"Columns are 0-indexed from left (0) to right ({cols - 1}).\n" +
            labelHint + "\n" +
            "Task: Identify any tiles showing nudity, partial nudity, lingerie/underwear, " +
            "kissing, sexual activity, or intimate bedroom/making-out scenes.\n" +
            "IMPORTANT GUARDRAILS:\n" +
            "- Completely IGNORE combat, fighting, explosions, fire, weapons, military " +
            "personnel, aircraft, jets, ships, cars, other vehicles, shirtless non-intimate scenes, " +
            "and ordinary clothed conversation.\n" +
            "- Do NOT flag armored/action/medical scenes unless there is nudity, partial nudity, " +
            "kissing, or intimate/sexual content.\n" +
            hints + "\n" +
            "Output format:\n" +
            "Return ONLY valid JSON: a list of [row, col] 0-indexed integer pairs, e.g. [[1, 3], [1, 4]].\n" +
            "If no tiles match, return [] with no extra commentary.";
    }

    /// <summary>Category-aware 2× single-tile confirmation prompt.</summary>
    internal static string BuildConfirmTilePrompt(string candidateType = "sexual")
    {
        if (string.Equals(candidateType, ViolenceType, StringComparison.OrdinalIgnoreCase))
        {
            return
                "Inspect this single upscaled video frame.\n" +
                "Does it show graphic violence — blood, gore, physical attacks, or weapons causing injury?\n" +
                "Ignore non-violent vehicles, aircraft, armor, action poses without injury, darkness alone, " +
                "and ordinary clothed conversation.\n" +
                "Return ONLY valid JSON: {\"confirmed\": true, \"reason\": \"short description\"} " +
                "or {\"confirmed\": false, \"reason\": \"short description\"}.";
        }

        return
            "Inspect this single upscaled video frame.\n" +
            "Does it show nudity, partial nudity, lingerie/underwear, kissing, sexual activity, " +
            "or an intimate bedroom/making-out scene?\n" +
            "Ignore shirtless non-intimate scenes, combat, explosions, armor, weapons, aircraft, vehicles, " +
            "and ordinary clothed conversation.\n" +
            "Return ONLY valid JSON: {\"confirmed\": true, \"reason\": \"short description\"} " +
            "or {\"confirmed\": false, \"reason\": \"short description\"}.";
    }

    /// <summary>
    /// Strips <c>&lt;think&gt;...&lt;/think&gt;</c> blocks and Markdown code
    /// fences (<c>```json ... ```</c> / <c>``` ... ```</c>).
    /// </summary>
    internal static string StripWrappers(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return string.Empty;
        }

        var text = ThinkBlocks.Replace(rawText, string.Empty).Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            text = CodeFence.Replace(text, string.Empty).Trim();
        }

        return text;
    }

    /// <summary>Parses a single-tile confirmation reply into (confirmed, reason).</summary>
    internal static (bool Confirmed, string Reason) ParseConfirmTileResponse(string? rawText)
    {
        var cleaned = StripWrappers(rawText);
        if (string.IsNullOrEmpty(cleaned))
        {
            return (false, string.Empty);
        }

        if (!TryExtractJsonElement(cleaned, out var root))
        {
            return (false, string.Empty);
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            return (false, string.Empty);
        }

        var confirmed = root.TryGetProperty("confirmed", out var cProp) && cProp.ValueKind == JsonValueKind.True;
        var reason = root.TryGetProperty("reason", out var rProp) && rProp.ValueKind == JsonValueKind.String
            ? (rProp.GetString() ?? string.Empty).Trim()
            : string.Empty;
        return (confirmed, reason);
    }

    internal sealed record SweepHitCandidate(
        int Row, int Col, string Type, double Confidence, string Desc);

    /// <summary>
    /// Resilient parser for vision sweep responses:
    /// strips <c>&lt;think&gt;...&lt;/think&gt;</c> and Markdown fences,
    /// accepts bare <c>[]</c>, <c>{"hits": []}</c>, and <c>{"segments": []}</c>
    /// as valid 0-hit responses, and supports both <c>[[row, col], ...]</c> and
    /// <c>[{"row": r, "col": c, ...}, ...]</c> clamped to the grid bounds.
    /// Falls back to lenient per-object regex for malformed JSON.
    /// </summary>
    internal static List<SweepHitCandidate>? ParseSweepReply(
        string? reply, int rows, int cols, bool zeroIndexed = false)
    {
        var cleaned = StripWrappers(reply);
        if (string.IsNullOrEmpty(cleaned))
        {
            return null;
        }

        // First try strict/extracted JSON parsing (handles fences, bare [],
        // {"hits": [...]}, {"segments": [...]}, [[r,c],...], and [{"row":r,"col":c}]).
        try
        {
            if (TryExtractJsonElement(cleaned, out var root))
            {
                var jsonHits = ParseHitsFromJsonElement(root, rows, cols, zeroIndexed);
                if (jsonHits is not null)
                {
                    return jsonHits;
                }
            }
        }
        catch (InvalidOperationException)
        {
            // Malformed UTF-16 escape (e.g. lone surrogate) — fall through to
            // the legacy lenient regex scanner so summary disclosure stays
            // independent of candidate parsing.
        }

        // Fallback: lenient per-object regex for malformed JSON (unescaped quotes etc.).
        if (!HitsKey.IsMatch(cleaned))
        {
            return null;
        }

        var hits = new List<SweepHitCandidate>();
        foreach (Match m in HitObject.Matches(cleaned))
        {
            hits.Add(new SweepHitCandidate(
                ClampDimension(m.Groups[1].Value, rows, zeroIndexed),
                ClampDimension(m.Groups[2].Value, cols, zeroIndexed),
                m.Groups[3].Value,
                ClampConfidence(m.Groups[4].Value),
                TruncateDesc(m.Groups[5].Value)));
        }

        if (hits.Count == 0 && !EmptyHitsArray.IsMatch(cleaned))
        {
            return null;
        }

        return hits;
    }

    private static List<SweepHitCandidate>? ParseHitsFromJsonElement(
        JsonElement root, int rows, int cols, bool zeroIndexed)
    {
        JsonElement items;
        if (root.ValueKind == JsonValueKind.Array)
        {
            // Defensively handle a single bare [row, col] pair.
            if (root.GetArrayLength() == 2 &&
                root[0].ValueKind == JsonValueKind.Number &&
                root[1].ValueKind == JsonValueKind.Number)
            {
                if (!TryClampJsonCoord(root[0], rows, zeroIndexed, out var sr) ||
                    !TryClampJsonCoord(root[1], cols, zeroIndexed, out var sc))
                {
                    return new List<SweepHitCandidate>();
                }

                return new List<SweepHitCandidate>
                {
                    new(sr, sc, "sexual", DefaultTupleConfidence, string.Empty)
                };
            }

            items = root;
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("hits", out var hProp) && hProp.ValueKind == JsonValueKind.Array)
            {
                items = hProp;
            }
            else if (root.TryGetProperty("segments", out var sProp) && sProp.ValueKind == JsonValueKind.Array)
            {
                items = sProp;
            }
            else
            {
                return null;
            }
        }
        else
        {
            return null;
        }

        var result = new List<SweepHitCandidate>();
        var seen = new HashSet<(int Row, int Col, string Type)>();

        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() >= 2)
            {
                if (!TryClampJsonCoord(item[0], rows, zeroIndexed, out var r) ||
                    !TryClampJsonCoord(item[1], cols, zeroIndexed, out var c))
                {
                    continue;
                }

                if (seen.Add((r, c, "sexual")))
                {
                    result.Add(new SweepHitCandidate(r, c, "sexual", DefaultTupleConfidence, string.Empty));
                }
            }
            else if (item.ValueKind == JsonValueKind.Object &&
                     item.TryGetProperty("row", out var rowProp) &&
                     item.TryGetProperty("col", out var colProp))
            {
                if (!TryClampJsonCoord(rowProp, rows, zeroIndexed, out var r) ||
                    !TryClampJsonCoord(colProp, cols, zeroIndexed, out var c))
                {
                    continue;
                }

                var type = item.TryGetProperty("type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String
                    ? typeProp.GetString()?.Trim().ToLowerInvariant() ?? "sexual"
                    : "sexual";
                if (type is not ("sexual" or "nudity" or "violence"))
                {
                    type = "sexual";
                }

                var conf = DefaultTupleConfidence;
                if (item.TryGetProperty("confidence", out var confProp))
                {
                    if (confProp.ValueKind == JsonValueKind.Number && confProp.TryGetDouble(out var cd))
                    {
                        conf = Math.Clamp(cd, 0, 1);
                    }
                    else if (confProp.ValueKind == JsonValueKind.String)
                    {
                        conf = ClampConfidence(confProp.GetString() ?? "0");
                    }
                }

                var desc = item.TryGetProperty("desc", out var descProp) && descProp.ValueKind == JsonValueKind.String
                    ? TruncateDesc(descProp.GetString() ?? string.Empty)
                    : string.Empty;

                if (seen.Add((r, c, type)))
                {
                    result.Add(new SweepHitCandidate(r, c, type, conf, desc));
                }
            }
        }

        // If the JSON array was explicitly empty, that's a valid 0-hit answer.
        // If it was non-empty (e.g. [null]) and yielded 0 valid items, return
        // null so the legacy lenient regex fallback can handle wrapped/malformed
        // shapes like {"hits":[null],"example":{...}}.
        if (result.Count == 0 && items.GetArrayLength() > 0)
        {
            return null;
        }

        return result;
    }

    /// <summary>
    /// Attempts to parse <paramref name="cleaned"/> as JSON directly, or extract
    /// the first valid balanced JSON array/object span embedded in prose.
    /// </summary>
    private static bool TryExtractJsonElement(string cleaned, out JsonElement root)
    {
        try
        {
            using var doc = JsonDocument.Parse(cleaned);
            root = doc.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            // Fall through to substring extraction.
        }

        for (var i = 0; i < cleaned.Length; i++)
        {
            var ch = cleaned[i];
            if (ch is not ('[' or '{'))
            {
                continue;
            }

            var closer = ch == '[' ? ']' : '}';
            var end = FindMatchingClose(cleaned, i, ch, closer);
            if (end <= i)
            {
                continue;
            }

            var slice = cleaned.Substring(i, end - i + 1);
            try
            {
                using var doc = JsonDocument.Parse(slice);
                root = doc.RootElement.Clone();
                return true;
            }
            catch (JsonException)
            {
                // Try next candidate opening delimiter.
            }
        }

        root = default;
        return false;
    }

    private static int FindMatchingClose(string text, int start, char open, char close)
    {
        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (c == '\\')
                {
                    escaped = true;
                }
                else if (c == '"')
                {
                    inString = false;
                }

                continue;
            }

            if (c == '"')
            {
                inString = true;
            }
            else if (c == open)
            {
                depth++;
            }
            else if (c == close)
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }
        }

        return -1;
    }

    private static bool TryClampJsonCoord(JsonElement el, int max, bool zeroIndexed, out int value)
    {
        value = 0;
        if (el.ValueKind != JsonValueKind.Number)
        {
            return false;
        }

        double raw;
        if (el.TryGetInt64(out var iv))
        {
            raw = iv;
        }
        else if (!el.TryGetDouble(out raw) || double.IsNaN(raw) || double.IsInfinity(raw))
        {
            return false;
        }

        var min = zeroIndexed ? 0 : 1;
        var upper = zeroIndexed ? max - 1 : max;
        value = (int)Math.Clamp((long)raw, min, Math.Max(min, upper));
        return true;
    }

    /// <summary>
    /// True only when the reply carries a genuine sweep RESULT for SUMMARY
    /// DISCLOSURE accounting: strips <c>&lt;think&gt;</c> and Markdown fences,
    /// rejects meaningful top-level error payloads, and accepts valid bare
    /// arrays (<c>[]</c>, <c>[[r, c], ...]</c>) or top-level objects with a
    /// <c>hits</c> or <c>segments</c> array containing recognizable elements.
    /// </summary>
    internal static bool HasRecognizableSweepResult(string? reply)
    {
        var cleaned = StripWrappers(reply);
        if (string.IsNullOrEmpty(cleaned))
        {
            return false;
        }

        // Check bare JSON array replies first (e.g. "[]" or "[[1, 2]]").
        if (cleaned.StartsWith('['))
        {
            try
            {
                using var arrDoc = JsonDocument.Parse(cleaned);
                if (arrDoc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    VisionReplyScan.EnsureDecodableStrings(arrDoc.RootElement);
                    if (arrDoc.RootElement.GetArrayLength() == 0)
                    {
                        return true;
                    }

                    foreach (var el in arrDoc.RootElement.EnumerateArray())
                    {
                        if (IsRecognizableHitElement(el))
                        {
                            return true;
                        }
                    }

                    return false;
                }
            }
            catch (JsonException)
            {
                // Fall through to object span check.
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        var span = VisionReplyScan.ExtractObjectSpan(cleaned);
        if (span is null)
        {
            return false;
        }

        try
        {
            return HasRecognizableSweepResultCore(span);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static bool HasRecognizableSweepResultCore(string span)
    {
        try
        {
            using var doc = JsonDocument.Parse(span);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            VisionReplyScan.EnsureDecodableStrings(doc.RootElement);
            if (VisionReplyScan.HasMeaningfulJsonError(doc.RootElement))
            {
                return false;
            }

            JsonElement hits;
            if (doc.RootElement.TryGetProperty("hits", out var hProp) &&
                hProp.ValueKind == JsonValueKind.Array)
            {
                hits = hProp;
            }
            else if (doc.RootElement.TryGetProperty("segments", out var sProp) &&
                     sProp.ValueKind == JsonValueKind.Array)
            {
                hits = sProp;
            }
            else
            {
                return false;
            }

            if (hits.GetArrayLength() == 0)
            {
                return true;
            }

            foreach (var element in hits.EnumerateArray())
            {
                if (IsRecognizableHitElement(element))
                {
                    return true;
                }
            }

            return false;
        }
        catch (JsonException)
        {
            return HasRecognizableMalformedSweepResult(span);
        }
    }

    private static bool HasRecognizableMalformedSweepResult(string span)
    {
        var properties = VisionReplyScan.ReadTopLevelProperties(span);
        foreach (var property in properties)
        {
            VisionReplyScan.EnsureDecodableRawNameIfJson(property.Name);
            VisionReplyScan.EnsureDecodableRawValueIfJson(property.RawValue);
        }

        if (VisionReplyScan.HasMeaningfulRawError(properties))
        {
            return false;
        }

        foreach (var property in properties)
        {
            if (!property.Name.Equals("hits", StringComparison.Ordinal) &&
                !property.Name.Equals("segments", StringComparison.Ordinal))
            {
                continue;
            }

            return HasRecognizableMalformedHitsArray(property.RawValue);
        }

        return false;
    }

    private static bool HasRecognizableMalformedHitsArray(string rawValue)
    {
        var value = rawValue.Trim();
        if (value.Length < 2 || value[0] != '[' || value[^1] != ']')
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(value);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            VisionReplyScan.EnsureDecodableStrings(doc.RootElement);
            if (doc.RootElement.GetArrayLength() == 0)
            {
                return true;
            }

            foreach (var element in doc.RootElement.EnumerateArray())
            {
                if (IsRecognizableHitElement(element))
                {
                    return true;
                }
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsRecognizableHitElement(JsonElement element)
    {
        // Support [row, col] coordinate tuple form.
        if (element.ValueKind == JsonValueKind.Array)
        {
            return element.GetArrayLength() >= 2 &&
                   element[0].ValueKind == JsonValueKind.Number &&
                   element[1].ValueKind == JsonValueKind.Number;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!element.TryGetProperty("row", out var row) ||
            row.ValueKind != JsonValueKind.Number ||
            !row.TryGetInt32(out var rowValue) || rowValue < 0 ||
            !element.TryGetProperty("col", out var col) ||
            col.ValueKind != JsonValueKind.Number ||
            !col.TryGetInt32(out var colValue) || colValue < 0 ||
            !element.TryGetProperty("type", out var type) ||
            type.ValueKind != JsonValueKind.String ||
            type.GetString() is not ("sexual" or "nudity" or "violence") ||
            !element.TryGetProperty("confidence", out var confidence) ||
            confidence.ValueKind != JsonValueKind.Number ||
            !element.TryGetProperty("desc", out var desc) ||
            desc.ValueKind != JsonValueKind.String ||
            desc.GetString() is null)
        {
            return false;
        }

        return true;
    }

    private static int ClampDimension(string raw, int max, bool zeroIndexed)
    {
        var min = zeroIndexed ? 0 : 1;
        var upper = zeroIndexed ? max - 1 : max;
        var value = long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
            ? v
            : upper;
        return (int)Math.Clamp(value, min, Math.Max(min, upper));
    }

    private static double ClampConfidence(string raw) =>
        double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? Math.Clamp(value, 0, 1)
            : 0;

    private static string TruncateDesc(string desc) =>
        desc.Length <= MaxDescChars ? desc : desc[..MaxDescChars];

    private static string Seconds(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private sealed class SweepWindow(
        long startMs, long endMs, string type, string description, double maxConf)
    {
        public long StartMs { get; } = startMs;
        public long EndMs { get; set; } = endMs;
        public string Type { get; } = type;
        public string Description { get; set; } = description;
        public double MaxConf { get; set; } = maxConf;
    }
}
