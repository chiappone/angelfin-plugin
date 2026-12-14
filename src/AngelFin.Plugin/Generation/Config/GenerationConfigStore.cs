using System;
using System.IO;
using System.Text.Json;

namespace AngelFin.Plugin.Generation.Config;

/// <summary>
/// Server-wide generation configuration store (PLG-108). The pipeline takes a
/// snapshot via <see cref="Get"/> when a generation job starts; later edits
/// affect only the next job.
/// </summary>
public interface IGenerationConfigStore
{
    /// <summary>Current configuration as an immutable snapshot (clamped).</summary>
    GenerationConfig Get();

    /// <summary>Persists the configuration (atomic write, clamped).</summary>
    void Save(GenerationConfig config);

    /// <summary>True when an explicitly-saved configuration file exists.</summary>
    bool IsCustomized();
}

/// <summary>
/// JSON-file-backed <see cref="IGenerationConfigStore"/> following the
/// <c>JsonUserPreferencesStore</c> convention (PLG-030): one document at
/// <c>&lt;directory&gt;/generation-config.json</c>, atomic replace-on-save,
/// corrupt or missing files fall back to defaults with a warning, never
/// throw. Forward-compatible: unknown JSON fields are ignored, missing
/// fields keep their defaults.
/// </summary>
public sealed class GenerationConfigStore : IGenerationConfigStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _filePath;
    private readonly Action<string>? _warn;

    public GenerationConfigStore(string directory, Action<string>? warn = null)
    {
        _filePath = Path.Combine(directory, "generation-config.json");
        _warn = warn;
    }

    /// <inheritdoc />
    public GenerationConfig Get()
    {
        var config = new GenerationConfig();
        var raw = ReadRaw();
        if (raw is not null)
        {
            ApplyJson(raw, config);
        }

        config.Clamp();
        return config;
    }

    /// <inheritdoc />
    public void Save(GenerationConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Clamp();
        Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
        var tempPath = _filePath + ".tmp";
        using (var stream = File.Create(tempPath))
        {
            JsonSerializer.Serialize(stream, config, SerializerOptions);
        }

        File.Move(tempPath, _filePath, overwrite: true);
    }

    /// <inheritdoc />
    public bool IsCustomized() => File.Exists(_filePath);

    private string? ReadRaw()
    {
        try
        {
            return File.Exists(_filePath) ? File.ReadAllText(_filePath) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _warn?.Invoke($"generation-config: unreadable file {_filePath}, using defaults ({ex.GetType().Name}: {ex.Message})");
            return null;
        }
    }

    private void ApplyJson(string json, GenerationConfig target)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            _warn?.Invoke($"generation-config: malformed JSON ignored ({ex.Message})");
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (var prop in root.EnumerateObject())
            {
                switch (prop.Name)
                {
                    case "llmEndpointUrl":
                        target.LlmEndpointUrl = prop.Value.GetString() ?? string.Empty;
                        break;
                    case "llmModel":
                        target.LlmModel = prop.Value.GetString() ?? string.Empty;
                        break;
                    case "llmProvider":
                        target.LlmProvider = prop.Value.GetString() ?? "openai";
                        break;
                    case "llmApiKey":
                        target.LlmApiKey = prop.Value.GetString() ?? string.Empty;
                        break;
                    case "llmModelAutoDetect":
                        target.LlmModelAutoDetect = prop.Value.GetBoolean();
                        break;
                    case "visionConfirmEnabled":
                        target.VisionConfirmEnabled = prop.Value.GetBoolean();
                        break;
                    case "visionSweepEnabled":
                        target.VisionSweepEnabled = prop.Value.GetBoolean();
                        break;
                    case "categoryScope":
                        var scope = prop.Value.Deserialize<Dictionary<string, bool>>(SerializerOptions);
                        if (scope is not null)
                        {
                            target.CategoryScope = scope;
                        }

                        break;
                    case "subtitleFallbackEnabled":
                        target.SubtitleFallbackEnabled = prop.Value.GetBoolean();
                        break;
                    case "generationEnabled":
                        target.GenerationEnabled = prop.Value.GetBoolean();
                        break;
                }
            }
        }
    }
}
