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
    private const int MaxDescChars = 60;
    private const long DupOverlapMs = 5000;
    private const long StartPadMs = 2000;
    private const long EndPadMs = 3000;

    private static readonly Regex ThinkBlocks = new(
        @"<think>[\s\S]*?</think>", RegexOptions.Compiled);
    private static readonly Regex HitsKey = new(
        """["']?hits["']?\s*:""", RegexOptions.Compiled);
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
    /// Port of TS parseSweepJson: returns null for garbage (no "hits" key, or
    /// no hits and no empty-array marker); an empty list is a genuine "none".
    /// </summary>
    internal static List<SweepHitCandidate>? ParseSweepReply(string reply, int rows, int cols)
    {
        var cleaned = ThinkBlocks.Replace(reply ?? string.Empty, string.Empty);
        if (!HitsKey.IsMatch(cleaned))
        {
            return null;
        }

        var hits = new List<SweepHitCandidate>();
        foreach (Match m in HitObject.Matches(cleaned))
        {
            hits.Add(new SweepHitCandidate(
                ClampDimension(m.Groups[1].Value, rows),
                ClampDimension(m.Groups[2].Value, cols),
                m.Groups[3].Value,
                ClampConfidence(m.Groups[4].Value),
                TruncateDesc(m.Groups[5].Value)));
        }

        if (hits.Count == 0 && !EmptyHitsArray.IsMatch(cleaned))
        {
            return null; // genuinely garbage answer vs an empty one
        }

        return hits;
    }

    /// <summary>
    /// True only when the reply carries a genuine sweep RESULT for SUMMARY
    /// DISCLOSURE accounting: no meaningful top-level error payload, and a
    /// TOP-LEVEL <c>hits</c> array that is genuinely empty or contains at
    /// least one recognizable hit object as a DIRECT array element. This is
    /// an observer separate from the legacy lenient <see cref="ParseSweepReply"/>
    /// (which stays unchanged for candidate decisions and status accounting):
    /// unrelated arrays (<c>{"hits":null,"errors":[]}</c>), arrays nested in
    /// an error object (<c>{"error":{"message":"...","hits":[]}}</c>), error
    /// replies with a placeholder empty array in either property order,
    /// sibling example objects, quoted diagnostics and garbage do not prove a
    /// sheet was visually analyzed.
    /// </summary>
    internal static bool HasRecognizableSweepResult(string reply)
    {
        var cleaned = ThinkBlocks.Replace(reply ?? string.Empty, string.Empty);
        var span = VisionReplyScan.ExtractObjectSpan(cleaned);
        if (span is null)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(span);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                HasMeaningfulJsonError(doc.RootElement))
            {
                return false;
            }

            if (!doc.RootElement.TryGetProperty("hits", out var hits) ||
                hits.ValueKind != JsonValueKind.Array)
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
            if (IsErrorPropertyName(property.Name) && IsMeaningfulRawValue(property.RawValue))
            {
                return false;
            }
        }

        foreach (var property in properties)
        {
            if (!property.Name.Equals("hits", StringComparison.Ordinal))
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

        var inner = value[1..^1];
        if (inner.Trim().Length == 0)
        {
            return true;
        }

        foreach (var element in ExtractDirectArrayObjects(inner))
        {
            if (HitObject.IsMatch(element))
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<string> ExtractDirectArrayObjects(string inner)
    {
        var depth = 0;
        var start = -1;
        for (var i = 0; i < inner.Length; i++)
        {
            var c = inner[i];
            if (c == '{')
            {
                if (depth == 0 && IsDirectArrayElementStart(inner, i))
                {
                    start = i;
                }

                depth++;
            }
            else if (c == '}' && depth > 0)
            {
                depth--;
                if (depth == 0 && start >= 0)
                {
                    yield return inner[start..(i + 1)];
                    start = -1;
                }
            }
        }
    }

    private static bool IsDirectArrayElementStart(string inner, int index)
    {
        for (var j = index - 1; j >= 0; j--)
        {
            if (char.IsWhiteSpace(inner[j]))
            {
                continue;
            }

            return inner[j] == ',';
        }

        return true;
    }

    private static bool IsRecognizableHitElement(JsonElement element)
    {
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
            desc.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        return true;
    }

    private static bool HasMeaningfulJsonError(JsonElement root)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (IsErrorPropertyName(property.Name) && IsMeaningfulJsonValue(property.Value))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsErrorPropertyName(string name) =>
        name.Equals("error", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("errors", StringComparison.OrdinalIgnoreCase);

    private static bool IsMeaningfulJsonValue(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Null:
            case JsonValueKind.False:
                return false;
            case JsonValueKind.String:
                return !string.IsNullOrWhiteSpace(value.GetString());
            case JsonValueKind.Array:
                return value.GetArrayLength() > 0;
            case JsonValueKind.Object:
                foreach (var _ in value.EnumerateObject())
                {
                    return true;
                }

                return false;
            default:
                return true;
        }
    }

    private static bool IsMeaningfulRawValue(string raw)
    {
        var value = raw.Trim();
        if (value.Length == 0 ||
            value.Equals("null", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (value.Length >= 2 &&
            ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
        {
            return value[1..^1].Trim().Length > 0;
        }

        var compact = new string(value.Where(c => !char.IsWhiteSpace(c)).ToArray());
        return compact is not ("[]" or "{}");
    }

    private static int ClampDimension(string raw, int max)
    {
        // TS: Math.min(max, Math.max(1, Number(m))). Overflow-sized numbers
        // clamp to the upper bound like Number→Infinity would.
        var value = long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
            ? v
            : max;
        return (int)Math.Clamp(value, 1, max);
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
