using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Analysis.Llm;
using AngelFin.Plugin.Generation.Analysis.Trickplay;

namespace AngelFin.Plugin.Generation.Analysis.Vision;

/// <summary>
/// Stage-2 vision confirmation (PLG-100a, port of the legacy TS
/// <c>visionConfirmEntries</c> + <c>classifyWindow</c> in
/// <c>AngelFinApp/src/lib/vision-classifier.ts</c>): classifies trickplay
/// tiles around subtitle-flagged "[REVIEW]" windows in the sexNudity or
/// violence categories, using the sheet reader's ACTUAL tile geometry.
///
/// Legacy quirks preserved:
/// - windows whose gap (next start minus previous end) is strictly less than
///   60 s share one vision call; each entry in a group gets the group verdict;
/// - at most 3 sheets are sent per window group;
/// - the confidence boundary is <c>&gt;= 0.6</c> for both confirm and drop;
/// - verdict replies are parsed LENIENTLY: <c>&lt;think&gt;</c> blocks are
///   stripped, then the first-<c>{</c>-to-last-<c>}</c> span is extracted and
///   parsed as JSON — with a per-field regex fallback for malformed JSON.
///   The raw reply is never handed to a JSON parser as-is;
/// - missing sheets, degenerate sets and chat failures degrade those windows
///   to "unverified" and never throw.
/// </summary>
public sealed class VisionConfirmService
{
    private const string ReviewMarker = "[REVIEW]";
    private const long GroupGapMs = 60000;
    private const double ConfidenceThreshold = 0.6;
    private const int MaxSheetsPerGroup = 3;

    /// <summary>VISION_SYSTEM prompt, ported verbatim from the TS source.</summary>
    private const string VisionSystemPrompt = """
        You classify movie frames for a family content filter.
        For the frame(s) provided, decide whether they visibly contain:
        - "nudity": visible bare skin in private areas, nude bodies
        - "sexual": sexual activity, sensual/romantic physical intimacy (kissing that is clearly passionate, moaning expressions, in-bed scenes)
        - "violence": graphic violence — blood, gore, physical attacks, weapons causing injury
        Darkness alone is NOT any of these. Artistic/casual context is NOT sexual.
        Answer ONLY with JSON: {"nudity": bool, "sexual": bool, "violence": bool, "confidence": <0-1>}. No prose.
        """;

    private static readonly Regex ThinkBlocks = new(
        @"<think>[\s\S]*?</think>", RegexOptions.Compiled);
    private static readonly Regex NudityField = LenientBoolField("nudity");
    private static readonly Regex SexualField = LenientBoolField("sexual");
    private static readonly Regex ViolenceField = LenientBoolField("violence");
    private static readonly Regex ConfidenceField = new(
        @"""?confidence""?\s*:\s*([\d.]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly TrickplaySheetReader _reader;
    private readonly LlmChatClient _chat;
    private readonly Action<string>? _log;

    /// <param name="reader">Trickplay sheet reader (owned by the caller).</param>
    /// <param name="chat">LLM chat client (owned by the caller).</param>
    /// <param name="log">Optional progress/diagnostics sink (legacy onProgress).</param>
    public VisionConfirmService(TrickplaySheetReader reader, LlmChatClient chat, Action<string>? log = null)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _chat = chat ?? throw new ArgumentNullException(nameof(chat));
        _log = log;
    }

    /// <summary>
    /// Confirms, drops or leaves unverified every "[REVIEW]"-flagged entry in
    /// the sexNudity/violence categories. Confirmed entries have the
    /// "[REVIEW] " prefix stripped and their action set to skip; dropped
    /// entries are removed from the returned list; everything else (including
    /// the input list order) is preserved.
    /// </summary>
    public async Task<VisionConfirmResult> ConfirmAsync(
        TrickplaySheetSet? set,
        IReadOnlyList<FilterEntry> entries,
        string model,
        string endpointUrl,
        string apiKey,
        CancellationToken ct,
        string? provider = null,
        Action<int, int, string>? onProgress = null)
    {
        ArgumentNullException.ThrowIfNull(entries);

        // Find review-flagged visual categories (TS reviewIdx selection).
        var reviewIdx = new List<int>();
        for (var i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (e is null ||
                e.Label is null ||
                !e.Label.StartsWith(ReviewMarker, StringComparison.Ordinal))
            {
                continue;
            }

            if (e.Category.Equals("sexNudity", StringComparison.Ordinal) ||
                e.Category.Equals("violence", StringComparison.Ordinal))
            {
                reviewIdx.Add(i);
            }
        }

        if (reviewIdx.Count == 0)
        {
            return new VisionConfirmResult(
                entries, 0, 0, 0, Array.Empty<VisionConfirmedEntry>(),
                WindowsAnalyzed: 0);
        }

        var hasUsableSet = set is not null && set.IntervalMs > 0 && set.TileWidth > 0 &&
            set.TileHeight > 0 && set.SheetPaths.Count > 0;

        // Group nearby windows (gap strictly < 60 s between one entry's end
        // and the next entry's start) into one vision call to save requests.
        var groups = new List<List<int>> { new() { reviewIdx[0] } };
        foreach (var idx in reviewIdx.Skip(1))
        {
            var last = groups[^1];
            if (entries[idx].StartMs - entries[last[^1]].EndMs < GroupGapMs)
            {
                last.Add(idx);
            }
            else
            {
                groups.Add(new List<int> { idx });
            }
        }

        var confirmed = 0;
        var dropped = 0;
        var unverified = 0;
        var analyzedWindows = 0;
        var sheetsScanned = 0;
        var droppedIdx = new HashSet<int>();
        var confirmedEntries = new List<VisionConfirmedEntry>();

        for (var groupIdx = 0; groupIdx < groups.Count; groupIdx++)
        {
            var group = groups[groupIdx];
            if (!hasUsableSet)
            {
                unverified += group.Count;
                continue;
            }

            var startMs = entries[group[0]].StartMs;
            var endMs = entries[group[^1]].EndMs;
            onProgress?.Invoke(
                groupIdx + 1,
                groups.Count,
                $"Checking flagged window {groupIdx + 1}/{groups.Count} ({TimeSpan.FromMilliseconds(startMs):mm\\:ss}–{TimeSpan.FromMilliseconds(endMs):mm\\:ss})");
            var dataUrls = CollectSheetDataUrls(set!, startMs, endMs);
            if (dataUrls.Count == 0)
            {
                // Missing/unreadable sheets — legacy returned no tiles → null
                // verdict → unverified. Never throws.
                unverified += group.Count;
                continue;
            }

            string reply;
            try
            {
                reply = await _chat.CompleteVisionAsync(
                    endpointUrl, model, apiKey, dataUrls, BuildWindowPrompt(dataUrls.Count), ct, provider);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log?.Invoke($"[vision] classify failed: {ex.Message}");
                unverified += group.Count;
                continue;
            }

            var verdict = ParseVerdict(reply);
            if (verdict is null)
            {
                unverified += group.Count;
                continue;
            }

            // Summary-disclosure accounting is separate from the lenient
            // candidate-decision parse above: a reply proves the model
            // actually inspected the frames only when it carries a
            // recognizable content verdict (explicit false counts; empty,
            // error, confidence-only or arbitrary braced text does not).
            if (HasRecognizableVerdict(reply))
            {
                analyzedWindows++;
                sheetsScanned += dataUrls.Count;
            }

            var hasContent = verdict.Value.Nudity || verdict.Value.Sexual || verdict.Value.Violence;
            var confident = verdict.Value.Confidence >= ConfidenceThreshold;

            foreach (var idx in group)
            {
                var e = entries[idx];
                if (hasContent && confident)
                {
                    // Confirmed — strip the [REVIEW] marker, ensure skip action.
                    if (e.Label is not null && e.Label.StartsWith(ReviewMarker + " ", StringComparison.Ordinal))
                    {
                        e.Label = e.Label[(ReviewMarker.Length + 1)..];
                    }

                    e.RecommendedAction = "skip";
                    confirmed++;
                    // Evidence candidate: the trickplay frame at the confirmed
                    // window's start is what the review queue shows the reviewer.
                    confirmedEntries.Add(new VisionConfirmedEntry(
                        e.StartMs, e.Category, verdict.Value.Confidence));
                }
                else if (!hasContent && confident)
                {
                    // False alarm — drop the entry.
                    droppedIdx.Add(idx);
                    dropped++;
                }
                else
                {
                    // Not confident — keep the [REVIEW] marker as-is.
                    unverified++;
                }
            }
        }

        var finalEntries = new List<FilterEntry>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            if (!droppedIdx.Contains(i))
            {
                finalEntries.Add(entries[i]);
            }
        }

        return new VisionConfirmResult(
            finalEntries, confirmed, dropped, unverified, confirmedEntries, analyzedWindows, sheetsScanned);
    }

    /// <summary>
    /// Collects the distinct sheets overlapping [startMs, endMs] (ascending,
    /// capped at 3) as data-URL payloads. Empty payloads (missing/zero-byte
    /// sheets) are skipped, matching the TS fetch-failure <c>continue</c>.
    /// </summary>
    private List<string> CollectSheetDataUrls(TrickplaySheetSet set, long startMs, long endMs)
    {
        var frames = _reader.FramesBetween(set, startMs, endMs);
        var tilesPerSheet = (long)set.TileWidth * set.TileHeight;
        var dataUrls = new List<string>();
        var lastSheet = -1;
        foreach (var frame in frames)
        {
            var sheet = (int)(frame.TileIndex / tilesPerSheet);
            if (sheet == lastSheet)
            {
                continue;
            }

            lastSheet = sheet;
            var payload = _reader.SheetBase64(set, sheet);
            if (payload.Length > 0)
            {
                dataUrls.Add(payload);
            }

            if (dataUrls.Count >= MaxSheetsPerGroup)
            {
                break;
            }
        }

        return dataUrls;
    }

    /// <summary>
    /// The TS sent VISION_SYSTEM as the system message plus a user text part.
    /// <see cref="LlmChatClient.CompleteVisionAsync"/> sends a single user
    /// message, so the full VISION_SYSTEM prompt is carried verbatim inside
    /// the prompt text, followed by the TS framing sentences (the TS user
    /// text's redundant re-inclusion of VISION_SYSTEM lines 2+ is dropped
    /// since the whole prompt is already present).
    /// </summary>
    internal static string BuildWindowPrompt(int sheetCount) => VisionSystemPrompt + "\n" +
        "These are seek-bar thumbnail grid(s) from a movie." +
        (sheetCount > 1 ? " They are consecutive sections of the film." : string.Empty) +
        " Look across all tiles.";

    internal readonly record struct VisionVerdict(
        bool Nudity, bool Sexual, bool Violence, double Confidence);

    /// <summary>
    /// Strips think blocks, extracts the {...} span and parses the verdict.
    /// Returns null only when the reply contains no {...} span at all.
    /// This lenient parse drives candidate decisions (confirm/drop/unverified)
    /// and is preserved as-is; summary accounting uses
    /// <see cref="HasRecognizableVerdict"/> instead.
    /// </summary>
    internal static VisionVerdict? ParseVerdict(string reply)
    {
        var span = ExtractVerdictSpan(reply);
        if (span is null)
        {
            return null;
        }

        var verdict = TryParseVerdictJson(span);
        if (verdict is null)
        {
            // Malformed JSON (unquoted keys, unescaped quotes, stray prose
            // between braces): fall back to lenient per-field regexes.
            verdict = TryParseVerdictFields(span);
        }

        return verdict;
    }

    /// <summary>
    /// True only when the reply contains a recognizable visual content verdict:
    /// at least one of the nudity/sexual/violence fields is present as a
    /// TOP-LEVEL property of the verdict object with a boolean (or numeric)
    /// value — explicit negatives count. Empty objects, error payloads (even
    /// with a placeholder flag beside the error), confidence-only replies,
    /// suffixed/partial property names, quoted diagnostics and arbitrary
    /// braced text do not count as visual analysis for summary disclosure.
    /// </summary>
    internal static bool HasRecognizableVerdict(string reply)
    {
        var cleaned = ThinkBlocks.Replace(reply ?? string.Empty, string.Empty);
        var span = VisionReplyScan.ExtractObjectSpan(cleaned);
        if (span is null)
        {
            return false;
        }

        try
        {
            return HasRecognizableVerdictCore(span);
        }
        catch (InvalidOperationException)
        {
            // System.Text.Json decodes names/strings lazily: a malformed
            // Unicode escape (for example a lone surrogate) in a field the
            // observer reads makes GetString()/property.Name throw
            // InvalidOperationException. Summary evidence fails closed for
            // this reply only; legacy verdict parsing and candidates are
            // untouched.
            return false;
        }
    }

    private static bool HasRecognizableVerdictCore(string span)
    {
        try
        {
            using var doc = JsonDocument.Parse(span);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            VisionReplyScan.EnsureDecodableStrings(doc.RootElement);
            return !VisionReplyScan.HasMeaningfulJsonError(doc.RootElement) &&
                   HasRecognizableContentField(doc.RootElement);
        }
        catch (JsonException)
        {
            // Malformed JSON: scan top-level properties instead of running the
            // legacy decision regexes over the raw span (which would match
            // "nudity" inside "no_nudity" or verdict text inside a quoted
            // diagnostic/error string).
            return HasRecognizableMalformedVerdict(span);
        }
    }

    private static bool HasRecognizableMalformedVerdict(string span)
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
            if (IsContentFieldName(property.Name) && IsBooleanOrNumericLiteral(property.RawValue))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsContentFieldName(string name) =>
        name.Equals("nudity", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("sexual", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("violence", StringComparison.OrdinalIgnoreCase);

    private static bool IsBooleanOrNumericLiteral(string raw)
    {
        var value = raw.Trim();
        if (value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
    }

    private static string? ExtractVerdictSpan(string? reply)
    {
        var cleaned = VisionSweepService.StripWrappers(reply);
        var open = cleaned.IndexOf('{');
        if (open < 0)
        {
            return null;
        }

        var close = cleaned.LastIndexOf('}');
        return close <= open ? null : cleaned.Substring(open, close - open + 1);
    }

    private static bool HasRecognizableContentField(JsonElement root) =>
        IsContentField(root, "nudity") || IsContentField(root, "sexual") || IsContentField(root, "violence");

    private static bool IsContentField(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) &&
        value.ValueKind is JsonValueKind.True or JsonValueKind.False or JsonValueKind.Number;

    private static VisionVerdict? TryParseVerdictJson(string span)
    {
        try
        {
            using var doc = JsonDocument.Parse(span);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var root = doc.RootElement;
            return new VisionVerdict(
                GetTruthy(root, "nudity"),
                GetTruthy(root, "sexual"),
                GetTruthy(root, "violence"),
                GetClampedConfidence(root));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static VisionVerdict TryParseVerdictFields(string span) => new(
        FieldIsTrue(NudityField, span),
        FieldIsTrue(SexualField, span),
        FieldIsTrue(ViolenceField, span),
        ClampConfidence(ParseLooseDouble(ConfidenceField.Match(span).Groups[1].Value)));

    private static Regex LenientBoolField(string name) => new(
        "\"?" + name + "\"?\\s*:\\s*(true|false|1|0)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool FieldIsTrue(Regex field, string span) =>
        field.Match(span) is { Success: true } m &&
        (m.Groups[1].Value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
         m.Groups[1].Value == "1");

    /// <summary>JS truthiness of a JSON value (TS <c>!!parsed.field</c>).</summary>
    private static bool GetTruthy(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => value.GetDouble() != 0,
            JsonValueKind.String => value.GetString()?.Length > 0,
            _ => false,
        };

    private static double GetClampedConfidence(JsonElement root)
    {
        if (!root.TryGetProperty("confidence", out var value))
        {
            return 0;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number => Math.Clamp(value.GetDouble(), 0, 1),
            JsonValueKind.String => ClampConfidence(ParseLooseDouble(value.GetString())),
            JsonValueKind.True => 1d,
            _ => 0d,
        };
    }

    private static double ParseLooseDouble(string? raw) =>
        double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : 0; // legacy `Number(x) || 0`: unparseable/NaN → 0

    private static double ClampConfidence(double value) => Math.Clamp(value, 0, 1);
}
