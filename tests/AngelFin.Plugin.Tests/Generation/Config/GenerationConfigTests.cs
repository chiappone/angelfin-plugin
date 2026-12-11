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
        Assert.False(config.ExternalInferenceConsent);
        Assert.False(config.GenerationEnabled);
        Assert.Equal(1, GenerationConfig.FixedConcurrency);
        // Category scope covers all five categories by default.
        Assert.Equal(5, config.CategoryScope.Count);
        Assert.All(config.CategoryScope.Values, v => Assert.True(v));
    }

    [Fact]
    public void Clamp_ConsentGatesGenerationToggle()
    {
        var config = new GenerationConfig
        {
            ExternalInferenceConsent = false,
            GenerationEnabled = true
        };
        config.Clamp();

        Assert.False(config.GenerationEnabled);
    }

    [Fact]
    public void Clamp_ConsentedGenerationStaysEnabled()
    {
        var config = new GenerationConfig
        {
            ExternalInferenceConsent = true,
            GenerationEnabled = true
        };
        config.Clamp();

        Assert.True(config.GenerationEnabled);
        Assert.True(config.LlmGenerationReady is false); // no endpoint yet
    }

    [Fact]
    public void LlmGenerationReady_RequiresEndpointConsentAndToggle()
    {
        var config = new GenerationConfig
        {
            ExternalInferenceConsent = true,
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
            ExternalInferenceConsent = true,
            GenerationEnabled = true
        };

        var snapshot = original.Clone();
        snapshot.CategoryScope["violence"] = false;
        snapshot.LlmModel = "changed";

        Assert.Equal("qwen3", original.LlmModel);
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
