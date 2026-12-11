using AngelFin.Plugin.Generation.Analysis.Llm;
using AngelFin.Plugin.Generation.Pipeline;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Analysis.Llm;

/// <summary>
/// Spec §6.3 contract test: the prompt's category strings must come from
/// <see cref="CategoryActions"/> — this test keeps both sides in sync.
/// </summary>
public sealed class CategoryPromptBuilderTests
{
    [Fact]
    public void SystemPrompt_ContainsExactlyTheCategoryActionsCategoryStrings()
    {
        var prompt = CategoryPromptBuilder.BuildSystemPrompt();

        // The comma-joined list appears verbatim (single source of truth).
        Assert.Contains(CategoryActions.PromptCategoryList(), prompt);

        // Every category string appears; assert via the shared list so a new
        // category added to CategoryActions is picked up here automatically.
        foreach (var category in CategoryActions.Categories)
        {
            Assert.Contains(category, prompt);
        }

        // And nothing outside the shared list: the legacy prompt's category
        // enumeration must not drift from CategoryActions.
        Assert.DoesNotContain("profanity,", prompt);
        Assert.DoesNotContain("hate", prompt);
    }

    [Fact]
    public void SystemPrompt_ContainsEntryShapeInstructions()
    {
        var prompt = CategoryPromptBuilder.BuildSystemPrompt();

        foreach (var field in new[] { "startMs", "endMs", "category", "subcategory", "severity", "label", "action" })
        {
            Assert.Contains(field, prompt);
        }

        // Legacy rule wording preserved: mute for spoken words, skip for
        // visual events/whole scenes, severity 1-5.
        Assert.Contains("mute", prompt);
        Assert.Contains("skip", prompt);
        Assert.Contains("1 (mild) to 5 (severe)", prompt);
        Assert.Contains("No prose", prompt);
    }

    [Fact]
    public void SystemPrompt_CategoryListMatchesResolvedActionsContract()
    {
        // Every prompt category must be a key the action contract resolves.
        foreach (var category in CategoryActions.Categories)
        {
            var action = CategoryActions.DefaultActionFor(category);
            Assert.True(action is "mute" or "skip", $"{category} resolved to {action}");
        }
    }

    [Fact]
    public void UserPrompt_MatchesLegacyTsCueFormatting()
    {
        // Legacy TS: 'Classify these cues:\n' + JSON.stringify(cues.map(...))
        // with unicode left raw (no ensure_ascii).
        var cues = new[]
        {
            new SubtitleCue(0, 1000, 2000, "hello world"),
            new SubtitleCue(1, 3000, 4000, "café ünïcode — 日本語"),
        };

        var prompt = CategoryPromptBuilder.BuildUserPrompt(cues);

        Assert.StartsWith("Classify these cues:\n", prompt);
        Assert.Contains(
            """[{"startMs":1000,"endMs":2000,"text":"hello world"},""" +
            """{"startMs":3000,"endMs":4000,"text":"café ünïcode — 日本語"}]""",
            prompt);
        // Raw unicode: no \uXXXX escapes (legacy "no ensure_ascii").
        Assert.DoesNotContain("\\u", prompt);
    }

    [Fact]
    public void UserPrompt_EmptyCueListProducesEmptyArray()
    {
        var prompt = CategoryPromptBuilder.BuildUserPrompt(new[]
        {
            (SubtitleCue[])[],
        }[0]);

        Assert.Equal("Classify these cues:\n[]", prompt);
    }
}
