using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Analysis.Llm;
using AngelFin.Plugin.Generation.Analysis.Trickplay;
using AngelFin.Plugin.Generation.Pipeline;

namespace AngelFin.Plugin.Generation.Analysis.Vision;

/// <summary>
/// Stage-3 whole-movie vision sweep (PLG-100a, port of the legacy TS
/// <c>sweepMovie</c>/<c>parseSweepJson</c>/<c>hitsToEntries</c> in
/// <c>AngelFinApp/src/lib/vision-classifier.ts</c>): scans EVERY trickplay
/// sheet of the set so scenes the subtitle pass never sees are caught.
///
/// Differences from the TS by design: the set's ACTUAL geometry (grid cols x
/// rows, per-tile interval) is used everywhere the TS hardcoded 10x10 /
/// 5000 ms, both in the sweep prompt wording and in the absolute-timestamp
/// math. All other quirks are preserved: lenient per-hit-object regex parsing
/// (unescaped quotes, trailing prose, think blocks), row/col clamped to the
/// real grid dims, confidence clamped 0-1, desc truncated to 60 chars,
/// empty-answers distinguished from garbage via the "hits" key and "[]"
/// checks, per-sheet failures skipped without throwing, violence never
/// merged with non-violence types, violence below 0.6 confidence ignored,
/// dup-check against existing entries at ±5000 ms, and the -2000/+3000 ms
/// padding for tile granularity.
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

    // Port of the TS parseSweepJson objRe: GLM frequently emits malformed
    // JSON (unescaped quotes in desc, trailing prose, missing commas), so
    // each hit object is matched individually and leniently.
    private static readonly Regex HitObject = new(
        @"\{[^{}]*?""row""\s*:\s*(\d+)[^{}]*?""col""\s*:\s*(\d+)[^{}]*?""type""\s*:\s*""(sexual|nudity|violence)""" +
        @"[^{}]*?""confidence""\s*:\s*([\d.]+)[^{}]*?""desc""\s*:\s*""([^""]*)""",
        RegexOptions.Compiled);

    private readonly TrickplaySheetReader _reader;
    private readonly LlmChatClient _chat;
    private readonly Action<string>? _log;

    /// <param name="reader">Trickplay sheet reader (owned by the caller).</param>
    /// <param name="chat">LLM chat client (owned by the caller).</param>
    /// <param name="log">Optional progress/diagnostics sink (legacy onProgress/console.error).</param>
    public VisionSweepService(TrickplaySheetReader reader, LlmChatClient chat, Action<string>? log = null)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _chat = chat ?? throw new ArgumentNullException(nameof(chat));
        _log = log;
    }

    /// <summary>
    /// Sweeps every sheet in the set with the vision model. Sheet failures
    /// (missing file, HTTP error, unparseable reply) are logged and skipped —
    /// never thrown. Returns hits with ABSOLUTE timestamps derived from the
    /// set's actual geometry.
    /// </summary>
    public async Task<IReadOnlyList<VisionSweepHit>> SweepAsync(
        TrickplaySheetSet? set,
        string model,
        string endpointUrl,
        string apiKey,
        CancellationToken ct,
        string? provider = null) =>
        (await SweepWithStatsAsync(set, model, endpointUrl, apiKey, ct, provider).ConfigureAwait(false)).Hits;

    /// <summary>
    /// Same sweep as <see cref="SweepAsync"/> but returns sheet-level
    /// accounting (<see cref="VisionSweepResult"/>) so the pipeline can tell
    /// the truth about sheets that were skipped or returned unusable replies.
    /// </summary>
    public async Task<VisionSweepResult> SweepWithStatsAsync(
        TrickplaySheetSet? set,
        string model,
        string endpointUrl,
        string apiKey,
        CancellationToken ct,
        string? provider = null)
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
        var prompt = BuildSweepPrompt(cols, rows, set.IntervalMs);
        var analyzed = 0;
        var failed = 0;
        var summaryEvidenceSheets = 0;

        for (var sheetIndex = 0; sheetIndex < set.SheetPaths.Count; sheetIndex++)
        {
            var dataUrl = _reader.SheetBase64(set, sheetIndex);
            if (dataUrl.Length == 0)
            {
                failed++;
                _log?.Invoke($"[sweep] sheet {sheetIndex}: missing/unreadable sheet, skipped");
                continue;
            }

            string reply;
            try
            {
                reply = await _chat.CompleteVisionAsync(
                    endpointUrl, model, apiKey, new[] { dataUrl }, prompt, ct, provider);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                _log?.Invoke($"[sweep] sheet {sheetIndex} failed: {ex.Message}");
                continue;
            }

            var parsed = ParseSweepReply(reply, rows, cols);
            // Summary disclosure is an observer only: count genuine sweep
            // evidence independently of candidate selection and legacy status.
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
                // Absolute timestamps from the ACTUAL geometry (TS hardcoded
                // sheet * 100 + (row - 1) * 10 + (col - 1) tiles at 5000 ms).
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
    /// into scene windows. sexNudity hits become "[REVIEW]" skip candidates
    /// (human confirms); violence hits auto-skip at &gt;= 0.6 confidence.
    /// </summary>
    public IReadOnlyList<FilterEntry> HitsToEntries(
        TrickplaySheetSet? set,
        IReadOnlyList<VisionSweepHit> hits,
        IReadOnlyList<FilterEntry> existing)
    {
        var entries = new List<FilterEntry>();
        if (set is null || set.IntervalMs <= 0 || set.TileWidth <= 0 || set.TileHeight <= 0)
        {
            return entries;
        }

        var tileMs = (long)set.IntervalMs;

        // Merge hits on same/adjacent tiles into scene windows. Mergeable
        // when the new window starts within 2 tile intervals of the last
        // window's end — and violence never merges with non-violence types.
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
                    last.Description = hit.Description; // first non-empty desc wins (TS `last.desc || h.desc`)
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

            // Skip duplicate: does an existing entry overlap this window
            // (± 5000 ms) in the same category? Checked on the UNPADDED span,
            // matching the TS.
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
                continue; // low-confidence violence: ignore
            }

            var confidenceLabel = w.MaxConf.ToString("0.00", CultureInfo.InvariantCulture);
            entries.Add(new FilterEntry
            {
                StartMs = Math.Max(0, w.StartMs - StartPadMs), // small pad: tile granularity
                EndMs = w.EndMs + EndPadMs,
                RecommendedAction = "skip",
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

    /// <summary>
    /// The SWEEP_PROMPT with the TS's hardcoded "10 columns x 10 rows / 5
    /// seconds / covers 500 seconds" wording adapted to the set's ACTUAL
    /// geometry so the model reads the real grid. Row/col bounds in the
    /// answer schema follow the real dims too.
    /// </summary>
    internal static string BuildSweepPrompt(int cols, int rows, int intervalMs)
    {
        var tileSeconds = intervalMs / 1000.0;
        var gridSeconds = (double)cols * rows * tileSeconds;
        var header = string.Create(CultureInfo.InvariantCulture,
            $"This is a seek-bar thumbnail grid from a movie: {cols} columns x {rows} rows, " +
            $"read left-to-right, top-to-bottom. Each tile is {Seconds(tileSeconds)} seconds of film; " +
            $"the grid covers {Seconds(gridSeconds)} consecutive seconds.");
        return header + "\n" +
            "Scan EVERY tile. Report tiles containing: (a) nudity or sexual/intimate content, " +
            "(b) graphic violence (blood, gore, attacks, weapons causing injury).\n" +
            "Darkness alone is NOT content. Casual kissing or dancing is NOT sexual — " +
            "passionate/intimate contact is.\n" +
            "Answer ONLY JSON: {\"hits\": [{\"row\": <1-" + rows + ">, \"col\": <1-" + cols +
            ">, \"type\": \"sexual\"|\"nudity\"|\"violence\", \"confidence\": <0-1>, " +
            "\"desc\": \"<5 words>\"}]}. Empty array if none.";
    }

    internal sealed record SweepHitCandidate(
        int Row, int Col, string Type, double Confidence, string Desc);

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
        if (string.IsNullOrEmpty(cleaned) || !TryExtractJsonElement(cleaned, out var root))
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

    /// <summary>
    /// Resilient parser for vision sweep responses: strips <c>&lt;think&gt;</c>
    /// and Markdown fences, accepts bare <c>[]</c>, <c>{"hits":[]}</c>, and
    /// <c>{"segments":[]}</c> as valid 0-hit responses, and supports both
    /// <c>[[row, col], ...]</c> and <c>[{"row": r, "col": c, ...}, ...]</c>
    /// clamped to grid bounds. Preserves the legacy lenient regex fallback for
    /// malformed JSON and lone UTF-16 surrogates.
    /// </summary>
    internal static List<SweepHitCandidate>? ParseSweepReply(
        string? reply, int rows, int cols, bool zeroIndexed = false)
    {
        var cleaned = StripWrappers(reply);
        if (string.IsNullOrEmpty(cleaned))
        {
            return null;
        }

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
            // Malformed UTF-16 escape — fall through to legacy regex scanner.
        }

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

        if (result.Count == 0 && items.GetArrayLength() > 0)
        {
            return null;
        }

        return result;
    }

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

            try
            {
                using var doc = JsonDocument.Parse(cleaned.Substring(i, end - i + 1));
                root = doc.RootElement.Clone();
                return true;
            }
            catch (JsonException)
            {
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

    internal static bool HasRecognizableSweepResult(string? reply)
    {
        var cleaned = StripWrappers(reply);
        if (string.IsNullOrEmpty(cleaned))
        {
            return false;
        }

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

        // Validate the ISOLATED hits value as a structured JSON array using
        // the same direct-element checks as the valid-JSON path. This rejects
        // nested arrays such as {hits: [[null, {hit}]]}. If the isolated array
        // is not parseable JSON (e.g. unescaped quotes), conservatively do
        // not credit it as verified evidence rather than widening a scanner.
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

    private static int ClampDimension(string raw, int max, bool zeroIndexed = false)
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
            : 0; // legacy `Number(m) || 0`: unparseable/NaN → 0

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
