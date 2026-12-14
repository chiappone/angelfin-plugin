using AngelFin.Plugin.Generation.Config;

namespace AngelFin.Plugin.Tests.Generation.Config;

public sealed class GenerationConfigTests
{
    [Fact]
    public void Defaults_MatchSpec()
    {
        var config = new GenerationConfig();

        Assert.False(config.HasLlmEndpoint);
        Assert.True(config.LlmModelAutoDetect);
        Assert.True(config.VisionConfirmEnabled);
        Assert.True(config.VisionSweepEnabled);
        Assert.True(config.SubtitleFallbackEnabled);
        Assert.Equal("openai", config.LlmProvider);
        Assert.False(config.GenerationEnabled);
        Assert.Equal(1, GenerationConfig.FixedConcurrency);
        // Category scope covers all five categories by default.
        Assert.Equal(5, config.CategoryScope.Count);
        Assert.All(config.CategoryScope.Values, v => Assert.True(v));
    }

    [Fact]
    public void Clamp_NormalizesProvider()
    {
        var config = new GenerationConfig { LlmProvider = "Anthropic" };
        config.Clamp();
        Assert.Equal("anthropic", config.LlmProvider);
        Assert.True(config.IsAnthropic);

        var other = new GenerationConfig { LlmProvider = "ollama" };
        other.Clamp();
        Assert.Equal("openai", other.LlmProvider);
        Assert.False(other.IsAnthropic);
    }

    [Fact]
    public void Clamp_EnabledGenerationStaysEnabled()
    {
        var config = new GenerationConfig
        {
            GenerationEnabled = true
        };
        config.Clamp();

        Assert.True(config.GenerationEnabled);
        Assert.True(config.LlmGenerationReady is false); // no endpoint yet
    }

    [Fact]
    public void LlmGenerationReady_RequiresEndpointAndToggle()
    {
        var config = new GenerationConfig
        {
            GenerationEnabled = true,
            LlmEndpointUrl = "http://localhost:11434/v1"
        };

        Assert.True(config.HasLlmEndpoint);
        Assert.True(config.LlmGenerationReady);
    }

    [Fact]
    public void Clone_ReturnsIndependentSnapshot()
    {
        var original = new GenerationConfig
        {
            LlmEndpointUrl = "http://llm.example/v1",
            LlmModel = "qwen3",
            LlmProvider = "anthropic",
            LlmApiKey = "sk-test",
            GenerationEnabled = true
        };

        var snapshot = original.Clone();
        snapshot.CategoryScope["violence"] = false;
        snapshot.LlmModel = "changed";
        snapshot.LlmApiKey = "changed";

        Assert.Equal("qwen3", original.LlmModel);
        Assert.Equal("sk-test", original.LlmApiKey);
        Assert.True(original.CategoryScope["violence"]);
    }

    [Fact]
    public void Clamp_EmptyCategoryScope_FallsBackToDefaults()
    {
        var config = new GenerationConfig { CategoryScope = new Dictionary<string, bool>() };
        config.Clamp();

        Assert.Equal(5, config.CategoryScope.Count);
    }
}
