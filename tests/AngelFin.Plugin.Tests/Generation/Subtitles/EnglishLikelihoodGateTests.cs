using AngelFin.Plugin.Generation.Subtitles;

namespace AngelFin.Plugin.Tests.Generation.Subtitles;

public sealed class EnglishLikelihoodGateTests
{
    private static string Srt(params string[] cues)
    {
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < cues.Length; i++)
        {
            sb.AppendLine((i + 1).ToString());
            sb.AppendLine("00:00:0" + i + ",000 --> 00:00:0" + (i + 1) + ",000");
            sb.AppendLine(cues[i]);
            sb.AppendLine();
        }

        return sb.ToString();
    }

    [Fact]
    public void EnglishSubtitle_Passes()
    {
        var text = Srt(
            "What are you doing here?",
            "I don't know, just get out of the way.",
            "He said that we were not going to have it.",
            "She was there when they found the one thing.",
            "You can tell him all of it, but not now.",
            "This is what we came for, so get it done.");

        Assert.True(EnglishLikelihoodGate.LooksLikeEnglish(text));
    }

    [Fact]
    public void NonLatinScriptClaimedAsEnglish_IsRejected()
    {
        // Regression fixture: Arabic upload listed as English (observed on subtitlecat).
        var text = Srt(
            "لا أعرف ماذا تريد مني",
            "هذا ليس ما قلته لك من قبل",
            "ذهب إلى هناك مع كل ما لديه",
            "قال إنها كانت في ذلك المكان",
            "نحن لا نعرف ماذا حدث بعد ذلك",
            "هذا هو كل ما يمكن أن نقوله الآن");

        Assert.False(EnglishLikelihoodGate.LooksLikeEnglish(text));
    }

    [Fact]
    public void NonEnglishLatinScript_IsRejected()
    {
        // Latin script but Portuguese: ASCII-printable, no common English words.
        var text = Srt(
            "Não sei o que você quer de mim.",
            "Isso não é o que eu disse antes.",
            "Ele foi até lá com tudo o que tem.",
            "Ela estava lá quando encontraram.",
            "Nós não sabemos o que aconteceu.",
            "Isso é tudo o que podemos dizer.");

        Assert.False(EnglishLikelihoodGate.LooksLikeEnglish(text));
    }

    [Fact]
    public void EmptyAndStructureOnly_ReturnFalse()
    {
        Assert.False(EnglishLikelihoodGate.LooksLikeEnglish(null));
        Assert.False(EnglishLikelihoodGate.LooksLikeEnglish(""));
        Assert.False(EnglishLikelihoodGate.LooksLikeEnglish("1\n00:00:00,000 --> 00:00:01,000\n\n"));
    }

    [Fact]
    public void SrtStructureAndTagsAreStripped_BeforeSampling()
    {
        // Everything is markup/indices/timestamps except the cue lines.
        var text = Srt("<i>What are you doing here?</i>", "<b>I don't know, just get out.</b>") +
            "\n\n" + new string('x', 40) + "the and you to of is it that in for was";

        Assert.True(EnglishLikelihoodGate.LooksLikeEnglish(text));
    }
}
