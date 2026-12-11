using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using AngelFin.Plugin.Generation.Pipeline;

namespace AngelFin.Plugin.Generation.Analysis;

/// <summary>
/// EXACT C# port of legacy <c>AngelFinApp/src/lib/subtitle-parser.ts</c>
/// (<c>parseSubtitles</c>) — spec §6.3 normative porting rules. Reproduces the
/// TS parser's format detection, timestamp quirks and cue collection behavior
/// exactly; SRT and WebVTT input.
///
/// TS quirks preserved here (each covered by a unit test):
/// - format auto-detect: trimmed input starting with <c>WEBVTT</c> → VTT, else SRT;
///   the trim is JS trim semantics, which strips a leading BOM.
/// - <c>\r\n</c> normalized to <c>\n</c>; only the FIRST U+FEFF removed.
/// - blocks split on <c>/\n\s*\n/</c> (a newline, optional whitespace, newline).
/// - only the first line containing <c>--&gt;</c> in a block is the timing line;
///   the timing string is split on <c>--&gt;</c> and BOTH halves must be non-empty.
/// - SRT timestamps: first <c>.</c> replaced with <c>,</c>, then matched unanchored
///   as <c>h:m:s[,.]ms</c>; the milliseconds group is padded RIGHT with zeros to 3
///   chars or truncated to 3 chars (<c>".5"</c> → 500ms, <c>".1234"</c> → 123ms).
/// - VTT timestamps: <c>HH:MM:SS.mmm</c> or short form <c>MM:SS.mmm</c> (dot required).
/// - cue text: non-blank lines except the timing line and pure-digit lines,
///   joined with a single space; HTML tags (<c>&lt;[^&gt;]+&gt;</c>) stripped; cues
///   whose text strips to empty are dropped.
/// </summary>
public static class SubtitleParser
{
    // JavaScript's \s character class — used verbatim so block splitting and
    // blank-line filtering behave identically to the TS regexes.
    private const string JsWhitespaceClass = @"\f\n\r\t\v\u0020\u00a0\u1680\u2000-\u200a\u2028\u2029\u202f\u205f\u3000\ufeff";

    private static readonly Regex BlockSplitRegex = new(
        @"\n[" + JsWhitespaceClass + @"]*\n",
        RegexOptions.Compiled);

    // ASCII digits only — JS \d is [0-9], .NET \d is Unicode by default.
    private static readonly Regex SrtTimeRegex = new(
        @"([0-9]+):([0-9]+):([0-9]+)[,.]([0-9]+)",
        RegexOptions.Compiled);

    private static readonly Regex VttLongTimeRegex = new(
        @"([0-9]+):([0-9]+):([0-9]+)\.([0-9]+)",
        RegexOptions.Compiled);

    private static readonly Regex VttShortTimeRegex = new(
        @"([0-9]+):([0-9]+)\.([0-9]+)",
        RegexOptions.Compiled);

    private static readonly Regex PureDigitsRegex = new(
        "^[0-9]+$",
        RegexOptions.Compiled);

    private static readonly Regex HtmlTagRegex = new(
        "<[^>]+>",
        RegexOptions.Compiled);

    /// <summary>
    /// Parses SRT or WebVTT subtitle text into cues. Cue <see cref="SubtitleCue.Index"/>
    /// is a 1-based sequence number in the order cues are emitted (the TS parser
    /// emits cues as a positional array; the shared C# record carries an index).
    /// </summary>
    public static IReadOnlyList<SubtitleCue> Parse(string srtText)
    {
        ArgumentNullException.ThrowIfNull(srtText);

        // TS: format || (text.trim().startsWith('WEBVTT') ? 'vtt' : 'srt').
        // JS trim strips U+FEFF; .NET trim does not, so strip it explicitly first.
        var probe = srtText.Trim();
        if (probe.StartsWith('\uFEFF'))
        {
            probe = probe.TrimStart('\uFEFF').TrimStart();
        }

        var isVtt = probe.StartsWith("WEBVTT", StringComparison.Ordinal);

        // TS: text.replace(/\r\n/g, '\n').replace(/\uFEFF/, '') — the BOM
        // replacement has no /g flag, so only the first occurrence is removed.
        var cleaned = srtText.Replace("\r\n", "\n");
        var bomIndex = cleaned.IndexOf('\uFEFF');
        if (bomIndex >= 0)
        {
            cleaned = cleaned.Remove(bomIndex, 1);
        }

        var cues = new List<SubtitleCue>();

        // TS: cleaned.split(/\n\s*\n/)
        var blocks = BlockSplitRegex.Split(cleaned);
        foreach (var block in blocks)
        {
            // TS: block.split('\n').filter(l => l.trim())
            var lines = new List<string>();
            foreach (var raw in block.Split('\n'))
            {
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    lines.Add(raw);
                }
            }

            if (lines.Count == 0)
            {
                continue;
            }

            // TS: lines.findIndex(l => l.includes('-->'))
            var timingIdx = -1;
            for (var i = 0; i < lines.Count; i++)
            {
                if (lines[i].Contains("-->", StringComparison.Ordinal))
                {
                    timingIdx = i;
                    break;
                }
            }

            if (timingIdx == -1)
            {
                continue;
            }

            // TS: const [startStr, endStr] = timingLine.split('-->')
            var timingParts = lines[timingIdx].Split("-->");
            if (timingParts.Length < 2)
            {
                continue;
            }

            var startStr = timingParts[0];
            var endStr = timingParts[1];

            // TS: if (!startStr || !endStr) continue — empty strings are falsy.
            if (startStr.Length == 0 || endStr.Length == 0)
            {
                continue;
            }

            var start = isVtt ? VttTimeToMs(startStr) : SrtTimeToMs(startStr);
            var end = isVtt ? VttTimeToMs(endStr) : SrtTimeToMs(endStr);
            if (start is null || end is null)
            {
                continue;
            }

            // TS: filter out the timing line and pure-digit (sequence number)
            // lines, join the rest with ' '.
            var bodyLines = new List<string>();
            for (var i = 0; i < lines.Count; i++)
            {
                if (i == timingIdx)
                {
                    continue;
                }

                var trimmed = lines[i].Trim();
                if (PureDigitsRegex.IsMatch(trimmed))
                {
                    continue;
                }

                bodyLines.Add(lines[i]);
            }

            var body = string.Join(" ", bodyLines).Trim();
            var cleanedText = HtmlTagRegex.Replace(body, string.Empty);
            if (cleanedText.Length > 0)
            {
                cues.Add(new SubtitleCue(cues.Count + 1, start.Value, end.Value, cleanedText));
            }
        }

        return cues;
    }

    private static long? SrtTimeToMs(string t)
    {
        if (string.IsNullOrEmpty(t))
        {
            return null;
        }

        // TS: t.trim().replace('.', ',') — first '.' only.
        var s = t.Trim();
        var dot = s.IndexOf('.');
        if (dot >= 0)
        {
            s = string.Concat(s.AsSpan(0, dot), ",", s.AsSpan(dot + 1));
        }

        var m = SrtTimeRegex.Match(s);
        if (!m.Success)
        {
            return null;
        }

        var h = ParseInt(m.Groups[1].Value);
        var mn = ParseInt(m.Groups[2].Value);
        var sec = ParseInt(m.Groups[3].Value);
        var ms = MillisFromGroup(m.Groups[4].Value);
        return ((h * 60L + mn) * 60L + sec) * 1000L + ms;
    }

    private static long? VttTimeToMs(string t)
    {
        if (string.IsNullOrEmpty(t))
        {
            return null;
        }

        var s = t.Trim();
        var m = VttLongTimeRegex.Match(s);
        if (m.Success)
        {
            var h = ParseInt(m.Groups[1].Value);
            var mn = ParseInt(m.Groups[2].Value);
            var sec = ParseInt(m.Groups[3].Value);
            var ms = MillisFromGroup(m.Groups[4].Value);
            return ((h * 60L + mn) * 60L + sec) * 1000L + ms;
        }

        // VTT allows MM:SS.mmm
        var m2 = VttShortTimeRegex.Match(s);
        if (m2.Success)
        {
            var mn = ParseInt(m2.Groups[1].Value);
            var sec = ParseInt(m2.Groups[2].Value);
            var ms = MillisFromGroup(m2.Groups[3].Value);
            return (mn * 60L + sec) * 1000L + ms;
        }

        return null;
    }

    /// <summary>
    /// TS: <c>parseInt(group.padEnd(3, '0').slice(0, 3), 10)</c> — pad RIGHT with
    /// zeros to 3 chars, then truncate to 3 chars, then parse.
    /// </summary>
    private static long MillisFromGroup(string group)
    {
        var padded = group.PadRight(3, '0');
        if (padded.Length > 3)
        {
            padded = padded[..3];
        }

        return ParseInt(padded);
    }

    private static long ParseInt(string digits) =>
        long.Parse(digits, CultureInfo.InvariantCulture);
}
