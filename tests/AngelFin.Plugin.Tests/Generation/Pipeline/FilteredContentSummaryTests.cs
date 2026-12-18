using System.Collections.Generic;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Pipeline;

/// <summary>
/// Contract tests for the deterministic, spoiler-free filtered-content
/// summary generated from final normalized draft entries.
/// </summary>
public sealed class FilteredContentSummaryTests
{
    private static FilterEntry Entry(
        string action,
        string category,
        string? subcategory = null,
        int severity = 0,
        string? label = null,
        string? source = null) => new()
    {
        StartMs = 0,
        EndMs = 1_000,
        RecommendedAction = action,
        Category = category,
        Subcategory = subcategory,
        Severity = severity,
        Label = label,
        Provenance = source is null ? null : new ProvenanceInfo { Source = source }
    };

    [Fact]
    public void MatchingFixture_ProducesContractExample()
    {
        var entries = new List<FilterEntry>
        {
            Entry("mute", "language", "profanity", 2),
            Entry("mute", "language", "profanity", 3),
            Entry("mute", "language", "profanity", 4),
            Entry("skip", "violence", severity: 3),
            Entry("skip", "violence", severity: 4),
        };

        var summary = FilteredContentSummaryBuilder.Build(entries, VisionDisclosureState.VisionVerified);

        Assert.Equal(
            "The filter recommends muting 3 instances of strong language and skipping 2 segments involving violence. The highest recorded severity is 4/5.",
            summary);
    }

    [Fact]
    public void SingularGrammar_IsUsedForSinglePhrases()
    {
        var entries = new List<FilterEntry>
        {
            Entry("mute", "language", "profanity", 2),
            Entry("skip", "violence", severity: 3),
        };

        var summary = FilteredContentSummaryBuilder.Build(entries, VisionDisclosureState.VisionVerified);

        Assert.Equal(
            "The filter recommends muting 1 instance of strong language and skipping 1 segment involving violence. The highest recorded severity is 3/5.",
            summary);
    }

    [Fact]
    public void EmptyEntries_ReportNoRecommendations_NotSafety()
    {
        var withVision = FilteredContentSummaryBuilder.Build(new List<FilterEntry>(), VisionDisclosureState.VisionVerified);

        Assert.Equal("The filter does not recommend any mutes or skips.", withVision);
        Assert.DoesNotContain("safe", withVision, System.StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("complete", withVision, System.StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("severity", withVision, System.StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EmptyEntries_NoVision_AppendsSubtitleOnlyLimitation()
    {
        var summary = FilteredContentSummaryBuilder.Build(new List<FilterEntry>(), VisionDisclosureState.SubtitleOnly);

        Assert.Equal(
            "The filter does not recommend any mutes or skips. This summary is based on subtitles only; visual content was not analyzed.",
            summary);
        Assert.DoesNotContain("safe", summary, System.StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MixedCategoriesAndSubtypes_UsesClosedTaxonomyInCanonicalOrder()
    {
        var entries = new List<FilterEntry>
        {
            Entry("skip", "misc", "frightening-intense", 2),
            Entry("skip", "substances", "smoking", 2),
            Entry("skip", "substances", "alcohol", 1),
            Entry("skip", "violence", "graphic violence", 5),
            Entry("skip", "sexNudity", "sexual", 4),
            Entry("skip", "sexNudity", "nudity", 3),
            Entry("mute", "language", "mild", 1),
            Entry("mute", "language", "profanity", 4),
        };

        var summary = FilteredContentSummaryBuilder.Build(entries, VisionDisclosureState.VisionVerified);

        Assert.Equal(
            "The filter recommends muting 1 instance of strong language and 1 instance of mild language, and skipping 1 segment involving nudity, 1 segment involving sexual content, 1 segment involving graphic violence, 1 segment involving alcohol, 1 segment involving smoking, and 1 segment involving frightening or intense scenes. The highest recorded severity is 5/5.",
            summary);
    }

    [Fact]
    public void SameDisplayedNoun_FromExplicitAndFallbackSubtypes_IsAggregatedOnce()
    {
        var entries = new List<FilterEntry>
        {
            Entry("skip", "violence", null, severity: 3),
            Entry("skip", "violence", "gunfire", severity: 4),
            Entry("skip", "violence", "violence", severity: 2),
            Entry("skip", "violence", "graphic violence", severity: 5),
        };

        var summary = FilteredContentSummaryBuilder.Build(entries, VisionDisclosureState.VisionVerified);

        Assert.Equal(
            "The filter recommends skipping 3 segments involving violence and 1 segment involving graphic violence. The highest recorded severity is 5/5.",
            summary);
    }

    [Theory]
    [InlineData("mute", "language", "slur or insult", "muting 1 instance of objectionable language")]
    [InlineData("mute", "language", "insult", "muting 1 instance of objectionable language")]
    [InlineData("mute", "language", "crude humor", "muting 1 instance of objectionable language")]
    [InlineData("skip", "sexNudity", "lingerie", "skipping 1 segment involving sexual content or nudity")]
    [InlineData("skip", "sexNudity", "body parts", "skipping 1 segment involving sexual content or nudity")]
    [InlineData("skip", "violence", "blood", "skipping 1 segment involving violence")]
    [InlineData("skip", "violence", "bloody", "skipping 1 segment involving violence")]
    [InlineData("skip", "violence", "bloodshed", "skipping 1 segment involving violence")]
    [InlineData("skip", "violence", "brutal", "skipping 1 segment involving violence")]
    [InlineData("skip", "violence", "brutality", "skipping 1 segment involving violence")]
    [InlineData("skip", "violence", "mutilation", "skipping 1 segment involving violence")]
    [InlineData("skip", "violence", "dismemberment", "skipping 1 segment involving violence")]
    [InlineData("skip", "violence", "guts", "skipping 1 segment involving violence")]
    [InlineData("skip", "substances", "intoxication", "skipping 1 segment involving substance use")]
    [InlineData("skip", "substances", "substance", "skipping 1 segment involving substance use")]
    [InlineData("skip", "substances", "substances", "skipping 1 segment involving substance use")]
    [InlineData("skip", "misc", "death", "skipping 1 segment involving mature themes")]
    [InlineData("skip", "misc", "danger", "skipping 1 segment involving mature themes")]
    [InlineData("skip", "misc", "medical", "skipping 1 segment involving mature themes")]
    [InlineData("skip", "misc", "disturbing", "skipping 1 segment involving mature themes")]
    [InlineData("skip", "misc", "self harm", "skipping 1 segment involving mature themes")]
    [InlineData("skip", "misc", "gross out", "skipping 1 segment involving mature themes")]
    public void AmbiguousSubtypes_FallBackToNeutralBroadCategory(
        string action, string category, string subcategory, string expectedPhrase)
    {
        var entries = new List<FilterEntry>
        {
            Entry(action, category, subcategory, severity: 3)
        };

        var summary = FilteredContentSummaryBuilder.Build(entries, VisionDisclosureState.VisionVerified);

        Assert.Equal(
            $"The filter recommends {expectedPhrase}. The highest recorded severity is 3/5.",
            summary);
    }

    [Theory]
    [InlineData("mute", "language", "slur", "muting 1 instance of slurs")]
    [InlineData("mute", "language", "profanity", "muting 1 instance of strong language")]
    [InlineData("skip", "sexNudity", "nudity", "skipping 1 segment involving nudity")]
    [InlineData("skip", "violence", "gore", "skipping 1 segment involving gore")]
    [InlineData("skip", "violence", "gory", "skipping 1 segment involving gore")]
    [InlineData("skip", "violence", "graphic violence", "skipping 1 segment involving graphic violence")]
    [InlineData("skip", "substances", "smoking", "skipping 1 segment involving smoking")]
    public void ClearSubtypes_KeepSpecificSafeDescription(
        string action, string category, string subcategory, string expectedPhrase)
    {
        var entries = new List<FilterEntry>
        {
            Entry(action, category, subcategory, severity: 2)
        };

        var summary = FilteredContentSummaryBuilder.Build(entries, VisionDisclosureState.VisionVerified);

        Assert.Equal(
            $"The filter recommends {expectedPhrase}. The highest recorded severity is 2/5.",
            summary);
    }

    [Fact]
    public void MaliciousLabelsAndUnmappedSubcategories_NeverLeakRawText()
    {
        var entries = new List<FilterEntry>
        {
            Entry("mute", "language", "<script>alert(1)</script> explicit word f***", 3,
                "<img src=x onerror=alert(1)>"),
            Entry("skip", "violence", "gunfire", 4, "GRAPHIC EXPLICIT PLOT SPOILER"),
        };

        var summary = FilteredContentSummaryBuilder.Build(entries, VisionDisclosureState.VisionVerified);

        Assert.Equal(
            "The filter recommends muting 1 instance of objectionable language and skipping 1 segment involving violence. The highest recorded severity is 4/5.",
            summary);
        foreach (var forbidden in new[] { "script", "alert", "img", "GRAPHIC", "f***", "SPOILER", "<", ">" })
        {
            Assert.DoesNotContain(forbidden, summary, System.StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void ProfanityAlias_MapsToStrongLanguage_WithoutQuotingEntryLabel()
    {
        var entries = new List<FilterEntry>
        {
            Entry("mute", "language", "profanity", 4, "f*** explicit label")
        };

        var summary = FilteredContentSummaryBuilder.Build(entries, VisionDisclosureState.VisionVerified);

        Assert.Equal(
            "The filter recommends muting 1 instance of strong language. The highest recorded severity is 4/5.",
            summary);
        Assert.DoesNotContain("f***", summary, System.StringComparison.Ordinal);
        Assert.DoesNotContain("explicit label", summary, System.StringComparison.Ordinal);
    }

    [Fact]
    public void NoVision_AppendsSubtitleOnlyLimitation()
    {
        var entries = new List<FilterEntry>
        {
            Entry("mute", "language", "profanity", 3)
        };

        var summary = FilteredContentSummaryBuilder.Build(entries, VisionDisclosureState.SubtitleOnly);

        Assert.Equal(
            "The filter recommends muting 1 instance of strong language. The highest recorded severity is 3/5. This summary is based on subtitles only; visual content was not analyzed.",
            summary);
        Assert.DoesNotContain("complete", summary, System.StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("safe", summary, System.StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WithVision_DoesNotClaimSubtitleOnlyLimitation()
    {
        var entries = new List<FilterEntry>
        {
            Entry("skip", "violence", "violence", 3)
        };

        var summary = FilteredContentSummaryBuilder.Build(entries, VisionDisclosureState.VisionVerified);

        Assert.DoesNotContain("subtitles only", summary, System.StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("vision-sweep")]
    [InlineData("vision-confirm")]
    public void VisionStageChangedRecommendations_UsesNeutralLimitation(string source)
    {
        var entries = new List<FilterEntry>
        {
            Entry("skip", "violence", "violence", severity: 4, source: source)
        };

        var summary = FilteredContentSummaryBuilder.Build(entries, VisionDisclosureState.VisionChangedUnverified);

        Assert.Equal(
            "The filter recommends skipping 1 segment involving violence. The highest recorded severity is 4/5. Visual analysis could not be verified.",
            summary);
        Assert.DoesNotContain("subtitles only", summary, System.StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("visual content was not analyzed", summary, System.StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void VisionStageChangedRecommendations_WithLlmEntries_UsesNeutralLimitation()
    {
        // Confirm promotion/drop can change recommendations while retained
        // entries keep LLM provenance, so the state is passed explicitly.
        var entries = new List<FilterEntry>
        {
            Entry("mute", "language", "profanity", severity: 3, source: "llm")
        };

        var summary = FilteredContentSummaryBuilder.Build(entries, VisionDisclosureState.VisionChangedUnverified);

        Assert.Equal(
            "The filter recommends muting 1 instance of strong language. The highest recorded severity is 3/5. Visual analysis could not be verified.",
            summary);
        Assert.DoesNotContain("subtitles only", summary, System.StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("visual content was not analyzed", summary, System.StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EmptyEntries_VisionChangedUnverified_AppendsNeutralLimitation()
    {
        var summary = FilteredContentSummaryBuilder.Build(
            new List<FilterEntry>(), VisionDisclosureState.VisionChangedUnverified);

        Assert.Equal(
            "The filter does not recommend any mutes or skips. Visual analysis could not be verified.",
            summary);
    }

    [Fact]
    public void SubtitleDerivedEntries_UnverifiedAnalysis_KeepSubtitleOnlyLimitation()
    {
        var entries = new List<FilterEntry>
        {
            Entry("mute", "language", "profanity", severity: 3, source: "llm")
        };

        var summary = FilteredContentSummaryBuilder.Build(entries, VisionDisclosureState.SubtitleOnly);

        Assert.Equal(
            "The filter recommends muting 1 instance of strong language. The highest recorded severity is 3/5. This summary is based on subtitles only; visual content was not analyzed.",
            summary);
    }

    [Fact]
    public void VisionDerivedEntries_VerifiedVisualAnalysis_OmitLimitation()
    {
        var entries = new List<FilterEntry>
        {
            Entry("skip", "violence", "violence", severity: 4, source: "vision-sweep")
        };

        var summary = FilteredContentSummaryBuilder.Build(entries, VisionDisclosureState.VisionVerified);

        Assert.Equal(
            "The filter recommends skipping 1 segment involving violence. The highest recorded severity is 4/5.",
            summary);
    }

    [Fact]
    public void ComposeCompact_VisionStageChangedRecommendations_UsesNeutralLimitation()
    {
        var entries = new List<FilterEntry>
        {
            Entry("skip", "violence", "violence", severity: 4, source: "vision-sweep")
        };

        var summary = FilteredContentSummaryBuilder.ComposeCompact(entries, VisionDisclosureState.VisionChangedUnverified);

        Assert.Equal(
            "The filter recommends skipping 1 segment. Visual analysis could not be verified.",
            summary);
        Assert.DoesNotContain("subtitles only", summary, System.StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("visual content was not analyzed", summary, System.StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ComposeCompact_VisionStageChangedRecommendations_WithLlmEntry_UsesNeutralLimitation()
    {
        var entries = new List<FilterEntry>
        {
            Entry("mute", "language", "profanity", severity: 3, source: "llm")
        };

        var summary = FilteredContentSummaryBuilder.ComposeCompact(entries, VisionDisclosureState.VisionChangedUnverified);

        Assert.Equal(
            "The filter recommends muting 1 instance. Visual analysis could not be verified.",
            summary);
    }

    [Fact]
    public void ComposeCompact_SubtitleDerivedEntry_KeepsSubtitleOnlyLimitation()
    {
        var entries = new List<FilterEntry>
        {
            Entry("skip", "violence", "violence", severity: 4, source: "llm")
        };

        var summary = FilteredContentSummaryBuilder.ComposeCompact(entries, VisionDisclosureState.SubtitleOnly);

        Assert.Equal(
            "The filter recommends skipping 1 segment. This summary is based on subtitles only; visual content was not analyzed.",
            summary);
    }

    [Fact]
    public void ComposeCompact_VerifiedVision_OmitLimitation()
    {
        var entries = new List<FilterEntry>
        {
            Entry("skip", "violence", "violence", severity: 4, source: "vision-sweep")
        };

        Assert.Equal(
            "The filter recommends skipping 1 segment.",
            FilteredContentSummaryBuilder.ComposeCompact(entries, VisionDisclosureState.VisionVerified));
    }

    [Fact]
    public void UnknownSeverity_IsOmitted()
    {
        var entries = new List<FilterEntry>
        {
            Entry("mute", "language", "profanity", severity: 0)
        };

        var summary = FilteredContentSummaryBuilder.Build(entries, VisionDisclosureState.VisionVerified);

        Assert.Equal("The filter recommends muting 1 instance of strong language.", summary);
        Assert.DoesNotContain("severity", summary, System.StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Build_IsOrderIndependentDeterministic()
    {
        var entries = new List<FilterEntry>
        {
            Entry("mute", "language", "profanity", 4),
            Entry("skip", "violence", "violence", 4),
            Entry("mute", "language", "mild", 2),
        };
        var reversed = new List<FilterEntry>(entries);
        reversed.Reverse();

        Assert.Equal(
            FilteredContentSummaryBuilder.Build(entries, VisionDisclosureState.VisionVerified),
            FilteredContentSummaryBuilder.Build(reversed, VisionDisclosureState.VisionVerified));
    }

    [Fact]
    public void LongSummary_StaysWithin600Characters_AndNonBlank()
    {
        var entries = new List<FilterEntry>();
        string[] categories = ["language", "sexNudity", "violence", "substances", "misc"];
        string?[] subtypes =
        [
            "profanity", "mild", "religious profanity", "sexual language", "slurs",
            "nudity", "sexual",
            "violence", "graphic violence", "gore",
            "alcohol", "drugs", "smoking",
            "frightening-intense", "other"
        ];
        foreach (var category in categories)
        {
            foreach (var sub in subtypes)
            {
                // Only add subtypes that belong to the category in the taxonomy.
                var belongs =
                    (category == "language" && sub is "profanity" or "mild" or "religious profanity" or "sexual language" or "slurs") ||
                    (category == "sexNudity" && sub is "nudity" or "sexual") ||
                    (category == "violence" && sub is "violence" or "graphic violence" or "gore") ||
                    (category == "substances" && sub is "alcohol" or "drugs" or "smoking") ||
                    (category == "misc" && sub is "frightening-intense" or "other");
                if (!belongs) continue;
                entries.Add(Entry("mute", category, sub, 5));
                entries.Add(Entry("skip", category, sub, 5));
            }
        }

        var summary = FilteredContentSummaryBuilder.Build(entries, VisionDisclosureState.SubtitleOnly);

        Assert.False(string.IsNullOrWhiteSpace(summary));
        Assert.True(summary.Length <= 600, $"summary length {summary.Length} exceeds 600");
        Assert.StartsWith("The filter recommends ", summary, System.StringComparison.Ordinal);
    }
}
