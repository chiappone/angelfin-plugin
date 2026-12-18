using System.Text.Json;

namespace AngelFin.Plugin.Generation.Analysis.Vision;

/// <summary>
/// Minimal lenient scanner over the outer {...} span of a model reply, used
/// ONLY for summary-disclosure accounting. It reads TOP-LEVEL properties of
/// the outer object, ignores quoted string values and nested objects, and is
/// deliberately separate from the legacy lenient parsers that drive candidate
/// decisions (those stay unchanged). Its purpose is to reject substrings
/// inside diagnostics, suffixed property names, and nested error payloads
/// that merely happen to contain verdict-like or hits-like text.
/// </summary>
internal static class VisionReplyScan
{
    internal readonly record struct RawProperty(string Name, string RawValue);

    /// <summary>
    /// Shared error-property rule for confirm and sweep disclosure: both
    /// <c>error</c> and <c>errors</c> count, in either property order.
    /// </summary>
    internal static bool IsErrorPropertyName(string name) =>
        name.Equals("error", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("errors", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Forces decoding of every property name and string value in a parsed
    /// JSON element so malformed Unicode escapes (for example a lone
    /// surrogate) fail closed for summary-evidence accounting instead of
    /// being silently ignored in fields the observer does not otherwise read.
    /// Decoding failures throw <see cref="InvalidOperationException"/>; the
    /// summary observers catch that locally and report no trusted evidence.
    /// </summary>
    internal static void EnsureDecodableStrings(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    _ = property.Name;
                    EnsureDecodableStrings(property.Value);
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    EnsureDecodableStrings(item);
                }

                break;
            case JsonValueKind.String:
                _ = element.GetString();
                break;
        }
    }

    /// <summary>
    /// Best-effort Unicode validation for a raw property slice of a malformed
    /// wrapper: when the slice happens to be valid JSON, force decoding of its
    /// names/strings so malformed escapes propagate to the observer boundary.
    /// Non-JSON slices are ignored because the wrapper itself is malformed.
    /// </summary>
    internal static void EnsureDecodableRawValueIfJson(string rawValue)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawValue);
            EnsureDecodableStrings(doc.RootElement);
        }
        catch (JsonException)
        {
            // Not valid standalone JSON — nothing to decode.
        }
    }

    /// <summary>
    /// Best-effort Unicode validation for a raw top-level property name from
    /// a malformed wrapper. Quoted JSON string escapes are decoded when the
    /// name is representable as a JSON string; undecodable names propagate.
    /// </summary>
    internal static void EnsureDecodableRawNameIfJson(string name)
    {
        try
        {
            using var doc = JsonDocument.Parse("\"" + name + "\"");
            EnsureDecodableStrings(doc.RootElement);
        }
        catch (JsonException)
        {
            // Name contains syntax that cannot be represented as a JSON string.
        }
    }

    /// <summary>
    /// True when a JSON object carries a meaningful top-level error payload.
    /// Null, false, blank strings, empty arrays and empty objects are treated
    /// as non-errors (e.g. a clean result with <c>"errors":[]</c>).
    /// </summary>
    internal static bool HasMeaningfulJsonError(JsonElement root)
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

    /// <summary>
    /// Same error rule over leniently-scanned raw top-level properties, for
    /// replies that are not valid JSON.
    /// </summary>
    internal static bool HasMeaningfulRawError(IReadOnlyList<RawProperty> properties)
    {
        foreach (var property in properties)
        {
            if (IsErrorPropertyName(property.Name) && IsMeaningfulRawValue(property.RawValue))
            {
                return true;
            }
        }

        return false;
    }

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

    /// <summary>
    /// First '{' through last '}' of the reply, or null when no non-empty
    /// object span exists.
    /// </summary>
    internal static string? ExtractObjectSpan(string? reply)
    {
        if (string.IsNullOrEmpty(reply))
        {
            return null;
        }

        var open = reply.IndexOf('{');
        if (open < 0)
        {
            return null;
        }

        var close = reply.LastIndexOf('}');
        return close <= open ? null : reply.Substring(open, close - open + 1);
    }

    /// <summary>
    /// Leniently enumerates the top-level properties of an object span.
    /// Handles unquoted property names (the malformed-JSON fallback case) and
    /// keeps each raw value slice verbatim so callers can validate its shape.
    /// </summary>
    internal static IReadOnlyList<RawProperty> ReadTopLevelProperties(string span)
    {
        var properties = new List<RawProperty>();
        if (span.Length < 2 || span[0] != '{')
        {
            return properties;
        }

        var end = span.Length - 1; // exclusive of the closing '}'
        var i = 1;
        while (i < end)
        {
            while (i < end && (char.IsWhiteSpace(span[i]) || span[i] == ','))
            {
                i++;
            }

            if (i >= end || span[i] == '}')
            {
                break;
            }

            string name;
            if (span[i] is '"' or '\'')
            {
                var quote = span[i];
                i++;
                var start = i;
                while (i < end && span[i] != quote && span[i] != ':')
                {
                    if (quote == '"' && span[i] == '\\' && i + 1 < end)
                    {
                        i += 2;
                        continue;
                    }

                    i++;
                }

                name = span[start..i].Trim();
                if (quote == '"')
                {
                    name = DecodeQuotedPropertyName(name);
                }

                if (i < end && span[i] == quote)
                {
                    i++;
                }
            }
            else
            {
                var start = i;
                while (i < end && span[i] != ':' && span[i] != ',' && span[i] != '}' &&
                       !char.IsWhiteSpace(span[i]))
                {
                    i++;
                }

                name = span[start..i].Trim();
            }

            while (i < end && char.IsWhiteSpace(span[i]))
            {
                i++;
            }

            if (i >= end || span[i] != ':')
            {
                while (i < end && span[i] != ',')
                {
                    i++;
                }

                continue;
            }

            i++;
            while (i < end && char.IsWhiteSpace(span[i]))
            {
                i++;
            }

            var valueStart = i;
            var braceDepth = 0;
            var bracketDepth = 0;
            char? inQuote = null;
            while (i < end)
            {
                var c = span[i];
                if (inQuote is not null)
                {
                    if (c == '\\' && inQuote == '"' && i + 1 < end)
                    {
                        i += 2;
                        continue;
                    }

                    if (c == inQuote)
                    {
                        inQuote = null;
                    }

                    i++;
                    continue;
                }

                if (c is '"' or '\'')
                {
                    inQuote = c;
                    i++;
                    continue;
                }

                if (c == '{')
                {
                    braceDepth++;
                    i++;
                    continue;
                }

                if (c == '}')
                {
                    if (braceDepth == 0 && bracketDepth == 0)
                    {
                        break;
                    }

                    if (braceDepth > 0)
                    {
                        braceDepth--;
                    }

                    i++;
                    continue;
                }

                if (c == '[')
                {
                    bracketDepth++;
                    i++;
                    continue;
                }

                if (c == ']')
                {
                    if (bracketDepth > 0)
                    {
                        bracketDepth--;
                    }

                    i++;
                    continue;
                }

                if (c == ',' && braceDepth == 0 && bracketDepth == 0)
                {
                    break;
                }

                i++;
            }

            properties.Add(new RawProperty(name, span[valueStart..i].Trim()));
            if (i < end && span[i] == ',')
            {
                i++;
            }
        }

        return properties;
    }

    /// <summary>
    /// Decodes JSON escapes in a quoted top-level property name (for example
    /// <c>"\u0065rror"</c> → <c>error</c>) before semantic checks. Unparseable
    /// names stay raw so lenient wrappers remain readable; malformed Unicode
    /// (lone surrogate) propagates <see cref="InvalidOperationException"/> to
    /// the summary-observer boundary, which fails closed for that reply.
    /// </summary>
    private static string DecodeQuotedPropertyName(string rawName)
    {
        try
        {
            using var doc = JsonDocument.Parse("\"" + rawName + "\"");
            return doc.RootElement.GetString() ?? rawName;
        }
        catch (JsonException)
        {
            return rawName;
        }
    }
}
