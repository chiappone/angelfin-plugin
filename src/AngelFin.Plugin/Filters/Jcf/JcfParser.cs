using System;
using System.Collections.Generic;
using System.Globalization;

namespace AngelFin.Plugin.Filters.Jcf;

/// <summary>
/// A parsed JCF / legacy MovieContentFilter sidecar. Pure data — no Jellyfin
/// dependencies. <see cref="SkippedMalformed"/> counts cue blocks / orphan
/// lines that were skipped without aborting the parse.
/// </summary>
public sealed class JcfDocument
{
    public string? Title { get; init; }

    public int? Year { get; init; }

    public string? ImdbId { get; init; }

    public string? Source { get; init; }

    public IReadOnlyList<JcfCue> Cues { get; init; } = Array.Empty<JcfCue>();

    /// <summary>Malformed cue blocks and unknown non-cue lines skipped during parsing.</summary>
    public int SkippedMalformed { get; init; }
}

/// <summary>One cue block from a JCF sidecar (start/end are milliseconds).</summary>
public sealed class JcfCue
{
    public long StartMs { get; init; }

    public long EndMs { get; init; }

    public string Category { get; init; } = string.Empty;

    /// <summary>JCF channel (audio/video/both); empty when the cue did not carry one.</summary>
    public string Channel { get; init; } = string.Empty;

    /// <summary>JCF action (mute/skip); legacy MCF cues parse as "skip".</summary>
    public string Action { get; init; } = string.Empty;

    public string? Description { get; init; }
}

/// <summary>
/// Parses WebVTT JCF sidecars (<c>WEBVTT JCF</c>) and legacy MovieContentFilter
/// sidecars (<c>WEBVTT MovieContentFilter</c>). Input that is not WEBVTT with a
/// JCF/MovieContentFilter header is rejected with a <see cref="FormatException"/>.
/// UTF-8 BOM, CRLF and leading blank lines are tolerated; malformed cue blocks
/// and unknown lines are skipped and counted in <see cref="JcfDocument.SkippedMalformed"/>.
/// </summary>
public static class JcfParser
{
    public static JcfDocument Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var cleaned = text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
        var lines = cleaned.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

        var index = 0;
        while (index < lines.Length && string.IsNullOrWhiteSpace(lines[index]))
        {
            index++;
        }

        if (index >= lines.Length)
        {
            throw new FormatException("JCF content is empty; expected a 'WEBVTT JCF' header.");
        }

        var header = lines[index].Trim();
        var isJcf = header.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase)
            && header.Contains("JCF", StringComparison.OrdinalIgnoreCase);
        var isLegacyMcf = header.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase)
            && header.Contains("MovieContentFilter", StringComparison.OrdinalIgnoreCase);
        if (!isJcf && !isLegacyMcf)
        {
            throw new FormatException(
                "Unsupported content: expected 'WEBVTT JCF' or legacy 'WEBVTT MovieContentFilter' header.");
        }

        index++;

        string? title = null;
        int? year = null;
        string? imdbId = null;
        string? source = null;
        var cues = new List<JcfCue>();
        var skippedMalformed = 0;

        while (index < lines.Length)
        {
            var line = lines[index].Trim();
            if (line.Length == 0)
            {
                index++;
                continue;
            }

            if (line.Equals("NOTE", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("NOTE ", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("NOTE\t", StringComparison.OrdinalIgnoreCase))
            {
                index++;
                while (index < lines.Length && !string.IsNullOrWhiteSpace(lines[index]))
                {
                    var noteLine = lines[index].Trim();
                    var separator = noteLine.IndexOfAny(new[] { ' ', '\t' });
                    var key = separator > 0 ? noteLine[..separator] : noteLine;
                    var value = separator > 0 ? noteLine[(separator + 1)..].Trim() : string.Empty;
                    if (key.Equals("TITLE", StringComparison.OrdinalIgnoreCase))
                    {
                        title = value;
                    }
                    else if (key.Equals("YEAR", StringComparison.OrdinalIgnoreCase))
                    {
                        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedYear))
                        {
                            year = parsedYear;
                        }
                    }
                    else if (key.Equals("IMDB", StringComparison.OrdinalIgnoreCase))
                    {
                        imdbId = value;
                    }
                    else if (key.Equals("SOURCE", StringComparison.OrdinalIgnoreCase))
                    {
                        source = value;
                    }

                    index++;
                }

                continue;
            }

            if (TryParseTimecode(line, out var startMs, out var endMs))
            {
                index++;
                var payload = new List<string>();
                while (index < lines.Length && !string.IsNullOrWhiteSpace(lines[index]))
                {
                    payload.Add(lines[index].Trim());
                    index++;
                }

                if (isLegacyMcf)
                {
                    ParseLegacyPayload(payload, startMs, endMs, cues, ref skippedMalformed);
                }
                else
                {
                    ParseModernPayload(payload, startMs, endMs, cues, ref skippedMalformed);
                }

                continue;
            }

            if (line.Contains("-->", StringComparison.Ordinal))
            {
                // Broken timing line: skip the whole malformed cue block.
                skippedMalformed++;
                index++;
                while (index < lines.Length && !string.IsNullOrWhiteSpace(lines[index]))
                {
                    index++;
                }

                continue;
            }

            // Unknown non-cue line outside any block.
            skippedMalformed++;
            index++;
        }

        return new JcfDocument
        {
            Title = title,
            Year = year,
            ImdbId = imdbId,
            Source = source,
            Cues = cues,
            SkippedMalformed = skippedMalformed
        };
    }

    private static void ParseModernPayload(
        IReadOnlyList<string> payload,
        long startMs,
        long endMs,
        List<JcfCue> cues,
        ref int skippedMalformed)
    {
        string? category = null;
        string? channel = null;
        string? action = null;
        string? description = null;

        foreach (var raw in payload)
        {
            var line = raw.Trim();
            var separator = line.IndexOf(':');
            if (separator <= 0)
            {
                continue; // unknown line tolerated
            }

            var key = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();
            if (key.Equals("category", StringComparison.OrdinalIgnoreCase))
            {
                category = value;
            }
            else if (key.Equals("channel", StringComparison.OrdinalIgnoreCase))
            {
                channel = value;
            }
            else if (key.Equals("action", StringComparison.OrdinalIgnoreCase))
            {
                action = value;
            }
            else if (key.Equals("description", StringComparison.OrdinalIgnoreCase))
            {
                description = value;
            }
        }

        if (string.IsNullOrWhiteSpace(category))
        {
            skippedMalformed++;
            return;
        }

        cues.Add(new JcfCue
        {
            StartMs = startMs,
            EndMs = endMs,
            Category = category.Trim(),
            Channel = channel?.Trim() ?? string.Empty,
            Action = action?.Trim() ?? string.Empty,
            Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim()
        });
    }

    private static void ParseLegacyPayload(
        IReadOnlyList<string> payload,
        long startMs,
        long endMs,
        List<JcfCue> cues,
        ref int skippedMalformed)
    {
        var added = 0;
        foreach (var raw in payload)
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var parts = line.Split('=', StringSplitOptions.TrimEntries);
            var category = parts.Length > 0 ? parts[0] : string.Empty;
            if (string.IsNullOrWhiteSpace(category))
            {
                continue;
            }

            var channel = parts.Length > 2 ? parts[2] : string.Empty;
            cues.Add(new JcfCue
            {
                StartMs = startMs,
                EndMs = endMs,
                Category = category,
                Channel = channel,
                Action = "skip",
                Description = null
            });
            added++;
        }

        if (added == 0)
        {
            skippedMalformed++;
        }
    }

    private static bool TryParseTimecode(string line, out long startMs, out long endMs)
    {
        startMs = 0;
        endMs = 0;

        var arrow = line.IndexOf("-->", StringComparison.Ordinal);
        if (arrow < 0)
        {
            return false;
        }

        var left = line[..arrow].Trim();
        var right = line[(arrow + 3)..].Trim();
        var settingsSeparator = right.IndexOfAny(new[] { ' ', '\t' });
        if (settingsSeparator >= 0)
        {
            right = right[..settingsSeparator];
        }

        return TryParseTimestamp(left, out startMs) && TryParseTimestamp(right, out endMs);
    }

    private static bool TryParseTimestamp(string token, out long milliseconds)
    {
        milliseconds = 0;
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var parts = token.Trim().Split(':');
        if (parts.Length is < 2 or > 3)
        {
            return false;
        }

        long hours = 0;
        var minuteIndex = 0;
        if (parts.Length == 3)
        {
            if (!long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out hours) || hours < 0)
            {
                return false;
            }

            minuteIndex = 1;
        }

        if (!int.TryParse(parts[minuteIndex], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)
            || minutes < 0
            || minutes >= 60)
        {
            return false;
        }

        var secondsPart = parts[minuteIndex + 1];
        var fractionSeparator = secondsPart.IndexOf('.');
        if (fractionSeparator < 0)
        {
            fractionSeparator = secondsPart.IndexOf(',');
        }

        var secondsText = fractionSeparator >= 0 ? secondsPart[..fractionSeparator] : secondsPart;
        var fractionText = fractionSeparator >= 0 ? secondsPart[(fractionSeparator + 1)..] : "0";
        if (!int.TryParse(secondsText, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || seconds < 0
            || seconds >= 60)
        {
            return false;
        }

        if (fractionText.Length == 0 || fractionText.Length > 3)
        {
            return false;
        }

        if (!int.TryParse(fractionText, NumberStyles.None, CultureInfo.InvariantCulture, out var fraction))
        {
            return false;
        }

        fraction = fractionText.Length switch
        {
            1 => fraction * 100,
            2 => fraction * 10,
            _ => fraction
        };

        milliseconds = ((hours * 3600 + (long)minutes * 60 + seconds) * 1000) + fraction;
        return true;
    }
}
