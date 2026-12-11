using System.Text.RegularExpressions;

namespace AngelFin.Plugin.Generation.Subtitles;

/// <summary>
/// Heuristic English-likelihood gate (spec §6.3). subtitlecat labels uploads by *claimed*
/// language and mislabels happen: gates on sampled cues and rejects non-English text
/// claimed as English before it silently produces zero classifier hits downstream.
/// Exact port of the legacy TypeScript <c>looksLikeEnglish</c>.
/// </summary>
public static partial class EnglishLikelihoodGate
{
    [GeneratedRegex(@"^\d+$")]
    private static partial Regex IndexLine();

    [GeneratedRegex(@"^<\/?[a-z][^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex TagStart();

    [GeneratedRegex(@"\b(the|and|you|to|of|is|it|that|in|for|was|on|are|with|as|his|her|they|be|at|one|have|this|from|or|had|by|but|what|were|we|when|your|can|said|there|all|not|don'?t|i'?m|get|just|like|so|no|him|she|he|i)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CommonEnglishWord();

    private const double PrintableAsciiThreshold = 0.9;
    private const double RequiredEnglishishRatio = 0.6;
    private const int MaxSampleLines = 60;

    /// <summary>
    /// Samples a spread of cues and requires a majority of cue text to be mostly-ASCII
    /// with recognizable common English words. Catches mislabeled uploads
    /// (e.g. Arabic/CJK scripts labeled "English").
    /// </summary>
    public static bool LooksLikeEnglish(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        // Strip SRT structure: indices, timestamps, HTML tags.
        var lines = new List<string>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 ||
                IndexLine().IsMatch(line) ||
                line.Contains("-->") ||
                TagStart().IsMatch(line))
            {
                continue;
            }

            lines.Add(line);
        }

        if (lines.Count == 0)
        {
            return false;
        }

        // Sample up to 60 lines spread across the file.
        var step = Math.Max(1, lines.Count / MaxSampleLines);
        var sampled = 0;
        var englishish = 0;
        for (var i = 0; i < lines.Count && sampled < MaxSampleLines; i += step)
        {
            sampled++;
            var line = lines[i];

            // Printable ASCII letters/digits/punct dominate → likely Latin script.
            var printable = 0;
            foreach (var c in line)
            {
                if (c >= 0x20 && c <= 0x7E)
                {
                    printable++;
                }
            }

            if (printable / (double)line.Length < PrintableAsciiThreshold)
            {
                continue; // non-Latin script (Arabic, CJK, etc.)
            }

            if (CommonEnglishWord().IsMatch(line))
            {
                englishish++;
            }
        }

        if (sampled == 0)
        {
            return false;
        }

        return englishish / (double)sampled >= RequiredEnglishishRatio;
    }
}
