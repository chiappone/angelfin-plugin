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
                    i++;
                }

                name = span[start..i].Trim();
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
}
