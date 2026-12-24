using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AngelFin.Plugin.Generation.Subtitles;

/// <summary>
/// Result of the English-likelihood measurement. <see cref="LineRatio"/> is the
/// fraction of sampled cleaned dialogue lines containing a common English word;
/// <see cref="ForeignStopwordRatio"/> is the fraction of cleaned words matching
/// high-frequency non-English Latin-script stopwords (Spanish/French/German/
/// Dutch/Italian/Portuguese). <see cref="LooksLikeEnglish"/> requires BOTH the
/// line ratio threshold AND a low foreign-stopword ratio, so Latin-script
/// languages that share an occasional word with English ("no", "in", "was")
/// are still rejected.
/// </summary>
public sealed record EnglishAssessment(
    double LineRatio,
    double ForeignStopwordRatio,
    int SampledLines,
    bool LooksLikeEnglish);

/// <summary>
/// Heuristic English-likelihood gate (spec §6.3), revisited with audit evidence
/// (2026-12-24): real English SDH captions scored 0.33–0.50 under the old raw
/// line check because sound descriptions "(grunts)", music lines "♪ ♪",
/// speaker labels "PRINCESS PEACH:" and formatting polluted the sample.
///
/// Cleaning happens BEFORE measuring: HTML/ASS formatting tags, bracketed and
/// parenthesized sound descriptions, music-note lines, speaker labels and
/// leading dialogue dashes are removed; HTML entities and curly punctuation are
/// normalized. Short cues (1–2 words: "Yes.", "Hey.", "Okay.") are treated as
/// language-ambiguous and excluded from the line ratio unless no longer lines
/// exist (then all cleaned lines are used).
///
/// Thresholds supported by the 328-title audit: after cleaning, every audited
/// English transcript scored ≥ 0.883 line ratio (real SDH fixtures 0.93–1.00)
/// with foreign-stopword ratio ≤ 0.029, while Spanish/French/German/Dutch
/// fixtures scored 0.25–0.75 line ratio with foreign-stopword ratio 0.42–0.55.
/// <see cref="MinimumLineEnglishRatio"/> = 0.80 and
/// <see cref="MaximumForeignStopwordRatio"/> = 0.25 sit in that gap.
/// </summary>
public static partial class EnglishLikelihoodGate
{
    public const double MinimumLineEnglishRatio = 0.80;
    public const double MaximumForeignStopwordRatio = 0.25;
    private const double PrintableAsciiThreshold = 0.9;
    private const int MaxSampleLines = 60;
    private const int MinimumWordsForLineEvaluation = 3;

    private static readonly HashSet<string> EnglishStopwords = BuildSet(
        """
        a an the and you to of is it that in for was on are with as his her they be at one have this from or had by but what were we when your can said there all not
        don't i'm get just like so no him she he i me my mine our ours us them their theirs its it's isn't aren't wasn't weren't doesn't didn't won't wouldn't couldn't shouldn't
        i'll i've i'd you're you've you'll you'd we're we've we'll we'd they're they've they'll they'd that's there's what's who's he's she's let's
        gonna wanna gotta okay ok yes yeah yep nope hey hi hello oh well uh um hmm ah wow whoa huh
        who how why where which while whom whose do does did doing done go going went gone come coming came know knew think thought say says saying tell told look looks looked see saw seen want wanted need needed take took taking give gave given make made making way thing things something anything nothing everything someone anyone everyone
        man woman boy girl guys guy people person home back out up down off over under again here now then these those very really too also only still even ever never always already maybe probably sure right wrong good bad great little big long new old first last next another other each every some any many much more most less least lot bit kind sort
        time times day days night morning mom dad mother father baby please thanks thank sorry wait stop help alright fine nice cool awesome perfect exactly course question problem
        god goddamn jesus christ hell damn
        fuck fucking fucked shit bullshit ass damn hell crap bastard dick piss prick douche asshole bitch goddamn motherfucker cunt
        """);

    private static readonly HashSet<string> ForeignStopwords = BuildSet(
        """
        el la los las un una unos unas de del al a y o pero si no que qué como cuando donde quien porque para por con sin sobre entre hasta desde muy más mas mucho poco todo todos toda todas este esta estos estas ese esa eso mi mis tu tus su sus nuestro nuestra le les lo se me te nos os yo tú él ella usted nosotros ellos ellas es son está están era eran fue fueron ser estar hay tener tiene tienen hacer hace hacen decir dice dicen ir va van ver ve ven dar da dan saber sabe saben querer quiere quieren poder puede pueden poner pone ponen
        le la les un une des de du au aux et ou mais ne pas qui quoi comme quand où parce pour par avec sans sur jusqu depuis très plus tout tous toute toutes ce cette ces cet mon ma mes ton ta tes son sa ses notre votre vos leur leurs je tu il elle on nous vous ils elles est sont était étaient été être avoir ai as avons avez ont fait font faire dire dit disent aller vont voir voit voient donner donne donnent savoir sait savent vouloir veut veulent pouvoir peuvent mettre met mettent
        der die das den dem des ein eine einen einem einer eines und oder aber wenn weil als wie dass da dort hier wer was wann wo warum ich mich mir du dich dir er ihn ihm sie ihr es wir uns euch mein dein sein unser euer ist sind war waren gewesen sein haben hat hatte hatten wird werden wurde wurden kann können muss müssen soll sollen will wollen darf dürfen nicht kein keine keinen mit von aus bei nach für über unter vor zwischen durch gegen ohne um zu zum zur im am auf an
        de het een en of maar als dat die deze dit van voor met naar uit bij aan op in te om door over onder tussen tot naast zonder tegen ik mij mijn je jou jouw hij hem zijn zij haar wij ons onze u uw ze hun hen jullie is zijn was waren geweest hebben heeft had hadden word worden werd werden kan kunnen moet moeten zal zullen wil willen niet geen met voor naar
        il lo la i gli le di del dello della dei degli delle un uno una e o ma se che chi cosa come quando dove perché per con senza su tra fra fino da molto più tutto tutti tutta tutte questo questa questi queste quello quella sono è era erano fu furono essere avere ha hanno fatto fare dice dicono andare va vanno vedere vede vedono dare dà danno sapere sa sanno volere vuole vogliono potere può possono mettere mette mettono
        o a os as um uma uns umas de do da dos das em no na nos nas por pelo pela para com sem sobre entre até desde muito mais todo todos toda todas este esta estes estas esse essa isso isto meu minha teu tua seu sua nosso nossa ele ela eles elas eu tu você vocês nós é são está estão era eram foi foram ser estar ter tem têm fazer faz fazem dizer diz dizem ir vai vão ver vê veem dar dá dão saber sabe sabem querer quer pode podem pôr põe põem não nao
        """);

    private static HashSet<string> BuildSet(string words)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in words.Split([' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            var normalized = NormalizeWord(raw);
            if (normalized.Length > 0)
            {
                set.Add(normalized);
            }
        }

        return set;
    }

    [GeneratedRegex(@"<[^>]*>", RegexOptions.Compiled)]
    private static partial Regex HtmlTag();

    [GeneratedRegex(@"\{[^}]*\}", RegexOptions.Compiled)]
    private static partial Regex AssTag();

    [GeneratedRegex(@"\[[^\]]*\]", RegexOptions.Compiled)]
    private static partial Regex BracketContent();

    [GeneratedRegex(@"\([^)]*\)", RegexOptions.Compiled)]
    private static partial Regex ParenthesisContent();

    [GeneratedRegex(@"^\s*[-–—:]?\s*[A-Z][A-Z0-9 .'’_-]{1,30}:\s*", RegexOptions.Compiled)]
    private static partial Regex SpeakerLabel();

    [GeneratedRegex(@"^[\s\-–—:;,]+", RegexOptions.Compiled)]
    private static partial Regex LeadingPunctuation();

    private static readonly string[] MusicMarkers = ["♪", "♫", "♩", "♬", "♭", "♯", "🎵", "🎶"];

    // Latin letter words (accented allowed), optional internal apostrophe.
    [GeneratedRegex(@"[A-Za-zÀ-ÖØ-öø-ÿ]+(?:['’][A-Za-zÀ-ÖØ-öø-ÿ]+)?", RegexOptions.Compiled)]
    private static partial Regex WordToken();

    /// <summary>Backward-compatible boolean API.</summary>
    public static bool LooksLikeEnglish(string? text) => Analyze(text).LooksLikeEnglish;

    public static EnglishAssessment Analyze(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return new EnglishAssessment(0, 0, 0, false);
        }

        var lines = new List<(string Text, List<string> Words)>();
        foreach (var raw in text.Split('\n'))
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0 ||
                trimmed.All(char.IsDigit) ||
                trimmed.Contains("-->", StringComparison.Ordinal) ||
                trimmed.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("NOTE", StringComparison.Ordinal) ||
                trimmed.StartsWith("STYLE", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var cleaned = CleanLine(trimmed);
            if (cleaned.Length == 0)
            {
                continue;
            }

            var words = WordToken().Matches(cleaned).Select(m => m.Value).ToList();
            if (words.Count == 0)
            {
                continue;
            }

            lines.Add((cleaned, words));
        }

        if (lines.Count == 0)
        {
            return new EnglishAssessment(0, 0, 0, false);
        }

        // Short cues are language-ambiguous: exclude 1-2 word lines from the
        // line ratio when longer dialogue exists; fall back to all lines for
        // entirely sparse subtitles.
        var longLines = lines.Where(l => l.Words.Count >= MinimumWordsForLineEvaluation).ToList();
        var evaluated = longLines.Count > 0 ? longLines : lines;

        var step = Math.Max(1, evaluated.Count / MaxSampleLines);
        var sampled = 0;
        var counted = 0;
        var englishish = 0;
        for (var i = 0; i < evaluated.Count && sampled < MaxSampleLines; i += step)
        {
            sampled++;
            var (cleaned, words) = evaluated[i];
            var printable = 0;
            foreach (var c in cleaned)
            {
                if (c >= 0x20 && c <= 0x7E)
                {
                    printable++;
                }
            }

            if (printable / (double)cleaned.Length < PrintableAsciiThreshold)
            {
                continue; // non-ASCII/Latin-script heavy line
            }

            counted++;
            if (words.Any(w => EnglishStopwords.Contains(NormalizeWord(w))))
            {
                englishish++;
            }
        }

        var lineRatio = counted == 0 ? 0 : englishish / (double)counted;

        var totalWords = 0;
        var foreignWords = 0;
        foreach (var (_, words) in lines)
        {
            foreach (var word in words)
            {
                var normalized = NormalizeWord(word);
                if (normalized.Length == 0)
                {
                    continue;
                }

                totalWords++;
                if (!EnglishStopwords.Contains(normalized) && ForeignStopwords.Contains(normalized))
                {
                    foreignWords++;
                }
            }
        }

        var foreignRatio = totalWords == 0 ? 0 : foreignWords / (double)totalWords;
        var looksEnglish = counted > 0 &&
                           lineRatio >= MinimumLineEnglishRatio &&
                           foreignRatio <= MaximumForeignStopwordRatio;
        return new EnglishAssessment(lineRatio, foreignRatio, counted, looksEnglish);
    }

    private static string CleanLine(string line)
    {
        var s = line
            .Replace('\u2019', '\'')
            .Replace('\u2018', '\'')
            .Replace('\u201C', '"')
            .Replace('\u201D', '"')
            .Replace('\u2013', '-')
            .Replace('\u2014', '-')
            .Replace("\u2026", "...");

        s = HtmlTag().Replace(s, " ");
        s = AssTag().Replace(s, " ");

        if (MusicMarkers.Any(m => s.Contains(m, StringComparison.Ordinal)))
        {
            return string.Empty; // music/lyric line — not dialogue
        }

        s = BracketContent().Replace(s, " ");
        s = ParenthesisContent().Replace(s, " ");
        s = SpeakerLabel().Replace(s, string.Empty);

        s = s.Replace("&amp;", "&", StringComparison.OrdinalIgnoreCase)
            .Replace("&quot;", "\"", StringComparison.OrdinalIgnoreCase)
            .Replace("&#39;", "'", StringComparison.OrdinalIgnoreCase)
            .Replace("&apos;", "'", StringComparison.OrdinalIgnoreCase)
            .Replace("&nbsp;", " ", StringComparison.OrdinalIgnoreCase)
            .Replace("&lt;", "<", StringComparison.OrdinalIgnoreCase)
            .Replace("&gt;", ">", StringComparison.OrdinalIgnoreCase);

        s = LeadingPunctuation().Replace(s, string.Empty);
        s = s.Replace('\u200b', ' ').Replace('\ufeff', ' ');
        s = Regex.Replace(s, @"\s+", " ").Trim();
        s = SpeakerLabel().Replace(s, string.Empty); // speaker label exposed after punctuation strip
        s = LeadingPunctuation().Replace(s, string.Empty).Trim();
        return s;
    }

    /// <summary>Lowercase, curly apostrophe normalized, diacritics folded for stopword matching.</summary>
    private static string NormalizeWord(string word)
    {
        var lower = word.ToLowerInvariant().Replace('’', '\'');
        if (lower.Length == 0)
        {
            return lower;
        }

        var decomposed = lower.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            builder.Append(c);
        }

        return builder.ToString().Normalize(NormalizationForm.FormC);
    }
}
