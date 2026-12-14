using System.Text.Json;
using AngelFin.Plugin.Generation.Config;

namespace AngelFin.Plugin.Tests.Generation.Config;

public sealed class GenerationConfigStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "angelfin-genconfig-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private GenerationConfigStore NewStore() => new(_directory, warn: message => Warnings.Add(message));

    private List<string> Warnings { get; } = new();

    [Fact]
    public void Get_NoFile_ReturnsClampedDefaults()
    {
        var config = NewStore().Get();

        Assert.False(config.GenerationEnabled);
        Assert.Equal("openai", config.LlmProvider);
        Assert.Equal(1, GenerationConfig.FixedConcurrency);
        Assert.False(NewStore().IsCustomized());
    }

    [Fact]
    public void SaveThenGet_RoundTripsAllFields()
    {
        var store = NewStore();
        store.Save(new GenerationConfig
        {
            LlmEndpointUrl = "http://localhost:11434/v1",
            LlmModel = "qwen3:8b",
            LlmProvider = "anthropic",
            LlmApiKey = "sk-test",
            LlmModelAutoDetect = false,
            VisionConfirmEnabled = false,
            VisionSweepEnabled = false,
            CategoryScope = new Dictionary<string, bool> { ["language"] = true, ["violence"] = false },
            SubtitleFallbackEnabled = false,
            GenerationEnabled = true
        });

        var loaded = NewStore().Get();
        Assert.Equal("http://localhost:11434/v1", loaded.LlmEndpointUrl);
        Assert.Equal("qwen3:8b", loaded.LlmModel);
        Assert.Equal("anthropic", loaded.LlmProvider);
        Assert.Equal("sk-test", loaded.LlmApiKey);
        Assert.False(loaded.LlmModelAutoDetect);
        Assert.False(loaded.VisionConfirmEnabled);
        Assert.False(loaded.VisionSweepEnabled);
        Assert.Equal(["language", "violence"], loaded.CategoryScope.Keys);
        Assert.False(loaded.SubtitleFallbackEnabled);
        Assert.True(loaded.GenerationEnabled);
        Assert.True(NewStore().IsCustomized());
    }

    [Fact]
    public void Get_CorruptFile_FallsBackToDefaultsWithWarning()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "generation-config.json"), "{ not json ]");

        var config = NewStore().Get();

        Assert.False(config.GenerationEnabled);
        Assert.Single(Warnings);
    }

    [Fact]
    public void Get_LegacyConsentField_IsIgnored()
    {
        // Pre-consent-removal files carry externalInferenceConsent; unknown
        // fields are ignored and generationEnabled is read as written.
        Directory.CreateDirectory(_directory);
        File.WriteAllText(
            Path.Combine(_directory, "generation-config.json"),
            """{"externalInferenceConsent": false, "generationEnabled": true}""");

        Assert.True(NewStore().Get().GenerationEnabled);
    }

    [Fact]
    public void Get_UnknownFields_AreIgnored()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(
            Path.Combine(_directory, "generation-config.json"),
            """{"llmModel": "m1", "someFutureField": {"a": 1}}""");

        Assert.Equal("m1", NewStore().Get().LlmModel);
    }

    [Fact]
    public void Get_ReturnsIndependentSnapshot_EachCall()
    {
        var store = NewStore();
        store.Save(new GenerationConfig { GenerationEnabled = true });

        var first = store.Get();
        first.GenerationEnabled = false;

        Assert.True(store.Get().GenerationEnabled);
    }

    [Fact]
    public void PersistedDocument_HasNoTokenField_AndPersistsApiKey()
    {
        var store = NewStore();
        store.Save(new GenerationConfig { LlmApiKey = "sk-test", GenerationEnabled = true });

        var json = File.ReadAllText(Path.Combine(_directory, "generation-config.json"));
        using var doc = JsonDocument.Parse(json);

        // The LLM API key persists deliberately, but no device-token material ever does.
        Assert.DoesNotContain(doc.RootElement.EnumerateObject(), p =>
            p.Name.Contains("token", StringComparison.OrdinalIgnoreCase));
        Assert.True(doc.RootElement.TryGetProperty("llmApiKey", out var key));
        Assert.Equal("sk-test", key.GetString());
    }
}
