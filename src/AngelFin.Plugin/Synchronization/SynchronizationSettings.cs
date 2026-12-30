using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AngelFin.Plugin.Synchronization;

/// <summary>Admin-controlled synchronization settings persisted as camelCase JSON.</summary>
public sealed class SynchronizationSettings
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("reportOnly")]
    public bool ReportOnly { get; set; } = true;

    [JsonPropertyName("autoAnalyzeOnDownload")]
    public bool AutoAnalyzeOnDownload { get; set; }

    [JsonPropertyName("autoApplyHighConfidence")]
    public bool AutoApplyHighConfidence { get; set; }

    [JsonPropertyName("enableDriftCorrection")]
    public bool EnableDriftCorrection { get; set; }

    [JsonPropertyName("enableAudioAnalysis")]
    public bool EnableAudioAnalysis { get; set; }

    [JsonPropertyName("maxAutomaticOffsetMs")]
    public long MaxAutomaticOffsetMs { get; set; } = 30_000;

    [JsonPropertyName("maxAutomaticScaleDelta")]
    public double MaxAutomaticScaleDelta { get; set; } = 0.01;

    [JsonPropertyName("minConfidence")]
    public double MinConfidence { get; set; } = 0.80;

    [JsonPropertyName("backgroundAnalysisConcurrency")]
    public int BackgroundAnalysisConcurrency { get; set; } = 1;

    [JsonPropertyName("manualOffsetLimitMs")]
    public long ManualOffsetLimitMs { get; set; } = 300_000;

    [JsonPropertyName("excessiveClippingEntryRatio")]
    public double ExcessiveClippingEntryRatio { get; set; } = 0.10;

    [JsonPropertyName("algorithmVersion")]
    public int AlgorithmVersion { get; set; } = 1;

    [JsonPropertyName("settingsVersion")]
    public int SettingsVersion { get; set; } = 1;

    /// <summary>Sanitizes ranges in place and returns this instance.</summary>
    public SynchronizationSettings Clamp()
    {
        MaxAutomaticOffsetMs = Math.Max(0, MaxAutomaticOffsetMs);
        MaxAutomaticScaleDelta = Math.Clamp(MaxAutomaticScaleDelta, 0.0, 0.5);
        MinConfidence = Math.Clamp(MinConfidence, 0.0, 1.0);
        BackgroundAnalysisConcurrency = Math.Clamp(BackgroundAnalysisConcurrency, 1, 4);
        ManualOffsetLimitMs = Math.Clamp(ManualOffsetLimitMs, 0, 3_600_000);
        ExcessiveClippingEntryRatio = Math.Clamp(ExcessiveClippingEntryRatio, 0.0, 1.0);
        AlgorithmVersion = Math.Max(1, AlgorithmVersion);
        SettingsVersion = Math.Max(1, SettingsVersion);
        return this;
    }

    /// <summary>Deep copy of the settings (safe to mutate before saving).</summary>
    public SynchronizationSettings Copy() => new()
    {
        Enabled = Enabled,
        ReportOnly = ReportOnly,
        AutoAnalyzeOnDownload = AutoAnalyzeOnDownload,
        AutoApplyHighConfidence = AutoApplyHighConfidence,
        EnableDriftCorrection = EnableDriftCorrection,
        EnableAudioAnalysis = EnableAudioAnalysis,
        MaxAutomaticOffsetMs = MaxAutomaticOffsetMs,
        MaxAutomaticScaleDelta = MaxAutomaticScaleDelta,
        MinConfidence = MinConfidence,
        BackgroundAnalysisConcurrency = BackgroundAnalysisConcurrency,
        ManualOffsetLimitMs = ManualOffsetLimitMs,
        ExcessiveClippingEntryRatio = ExcessiveClippingEntryRatio,
        AlgorithmVersion = AlgorithmVersion,
        SettingsVersion = SettingsVersion
    };
}

/// <summary>
/// Tolerant JSON store for <see cref="SynchronizationSettings"/> at
/// <c>DataPath/angelfin/synchronization/settings.json</c>. Corrupt/unreadable
/// files fall back to defaults with a warning; writes are atomic.
/// </summary>
public sealed class SynchronizationSettingsStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _filePath;
    private readonly Action<string>? _warn;
    private readonly object _sync = new();

    public SynchronizationSettingsStore(string directory, Action<string>? warn = null)
    {
        _filePath = Path.Combine(directory ?? throw new ArgumentNullException(nameof(directory)), "settings.json");
        _warn = warn;
    }

    /// <summary>Path of the settings file (diagnostics/tests).</summary>
    public string FilePath => _filePath;

    /// <summary>Loads settings, falling back to defaults on missing/corrupt files.</summary>
    public SynchronizationSettings Load()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                return new SynchronizationSettings().Clamp();
            }

            var json = File.ReadAllText(_filePath);
            var settings = JsonSerializer.Deserialize<SynchronizationSettings>(json, SerializerOptions);
            return (settings ?? new SynchronizationSettings()).Clamp();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException
                                       or NotSupportedException)
        {
            _warn?.Invoke(
                $"synchronization settings: corrupt or unreadable file {_filePath}, using defaults ({ex.GetType().Name}: {ex.Message})");
            return new SynchronizationSettings().Clamp();
        }
    }

    /// <summary>Clamps and atomically writes settings.</summary>
    public void Save(SynchronizationSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Clamp();
        lock (_sync)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
                var tempPath = _filePath + ".tmp";
                using (var stream = File.Create(tempPath))
                {
                    JsonSerializer.Serialize(stream, settings, SerializerOptions);
                }

                File.Move(tempPath, _filePath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                _warn?.Invoke(
                    $"synchronization settings: failed to write {_filePath} ({ex.GetType().Name}: {ex.Message})");
            }
        }
    }
}
