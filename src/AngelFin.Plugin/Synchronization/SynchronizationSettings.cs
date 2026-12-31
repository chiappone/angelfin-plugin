using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AngelFin.Plugin.Synchronization;

/// <summary>Admin-controlled synchronization settings persisted as camelCase JSON.</summary>
public sealed class SynchronizationSettings
{
    /// <summary>
    /// Wave 7 mode preset: <c>off</c>, <c>analyze</c> or <c>automatic</c> (default).
    /// </summary>
    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "automatic";

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("reportOnly")]
    public bool ReportOnly { get; set; }

    [JsonPropertyName("autoAnalyzeOnDownload")]
    public bool AutoAnalyzeOnDownload { get; set; } = true;

    [JsonPropertyName("autoAnalyzeOnMatch")]
    public bool AutoAnalyzeOnMatch { get; set; } = true;

    [JsonPropertyName("autoAcceptBinding")]
    public bool AutoAcceptBinding { get; set; } = true;

    [JsonPropertyName("autoApplyHighConfidence")]
    public bool AutoApplyHighConfidence { get; set; } = true;

    [JsonPropertyName("enableDriftCorrection")]
    public bool EnableDriftCorrection { get; set; } = true;

    [JsonPropertyName("enableAudioAnalysis")]
    public bool EnableAudioAnalysis { get; set; }

    [JsonPropertyName("maxAutomaticOffsetMs")]
    public long MaxAutomaticOffsetMs { get; set; } = 30_000;

    [JsonPropertyName("maxAutomaticScaleDelta")]
    public double MaxAutomaticScaleDelta { get; set; } = 0.06;

    [JsonPropertyName("minConfidence")]
    public double MinConfidence { get; set; } = 0.75;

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

    // ---- Wave 2 analyzer gates / tolerances (spec §11 defaults) ----

    [JsonPropertyName("minMatchedAnchors")]
    public int MinMatchedAnchors { get; set; } = 10;

    [JsonPropertyName("minTemporalCoverage")]
    public double MinTemporalCoverage { get; set; } = 0.60;

    [JsonPropertyName("minInlierRatio")]
    public double MinInlierRatio { get; set; } = 0.80;

    [JsonPropertyName("minHoldoutCoverage")]
    public double MinHoldoutCoverage { get; set; } = 0.60;

    [JsonPropertyName("maxMedianResidualMs")]
    public long MaxMedianResidualMs { get; set; } = 200;

    [JsonPropertyName("maxP95ResidualMs")]
    public long MaxP95ResidualMs { get; set; } = 500;

    [JsonPropertyName("alreadyAlignedToleranceMs")]
    public long AlreadyAlignedToleranceMs { get; set; } = 50;

    [JsonPropertyName("minInlierToleranceMs")]
    public long MinInlierToleranceMs { get; set; } = 150;

    [JsonPropertyName("maxInlierToleranceMs")]
    public long MaxInlierToleranceMs { get; set; } = 400;

    [JsonPropertyName("enableTimingOnlyMatching")]
    public bool EnableTimingOnlyMatching { get; set; }

    [JsonPropertyName("enableSubtitlecatFallbackForSync")]
    public bool EnableSubtitlecatFallbackForSync { get; set; }

    // ---- Wave 3: drift / edition-change / timing-only settings ----

    [JsonPropertyName("driftMinAnchorsPerThird")]
    public int DriftMinAnchorsPerThird { get; set; } = 2;

    [JsonPropertyName("editionChangeMinJumpMs")]
    public long EditionChangeMinJumpMs { get; set; } = 1500;

    [JsonPropertyName("editionChangeMinAnchorsPerSegment")]
    public int EditionChangeMinAnchorsPerSegment { get; set; } = 4;

    [JsonPropertyName("editionChangeMinSegments")]
    public int EditionChangeMinSegments { get; set; } = 2;

    [JsonPropertyName("driftSnapTolerance")]
    public double DriftSnapTolerance { get; set; } = 0.0008;

    [JsonPropertyName("timingOnlyMaxConfidence")]
    public double TimingOnlyMaxConfidence { get; set; } = 0.60;

    // ---- Wave 4: timing fingerprint matching gate ----

    [JsonPropertyName("fingerprintMinMatchedAnchors")]
    public int FingerprintMinMatchedAnchors { get; set; } = 6;

    // ---- Wave 6: profanity-term anchor candidate search range ----

    [JsonPropertyName("termAnchorSearchRangeMs")]
    public long TermAnchorSearchRangeMs { get; set; } = 120_000;

    // ---- Wave 8: per-entry snap for coarse (VidAngel/JCF 6 s grid) timelines ----

    [JsonPropertyName("enableCoarseEntrySnap")]
    public bool EnableCoarseEntrySnap { get; set; } = true;

    [JsonPropertyName("coarseSnapWindowMs")]
    public long CoarseSnapWindowMs { get; set; } = 6_500;

    [JsonPropertyName("coarseSnapPadMs")]
    public long CoarseSnapPadMs { get; set; } = 120;

    // ---- Wave 5: optional audio provider (disabled by default) ----

    [JsonPropertyName("ffmpegPath")]
    public string FfmpegPath { get; set; } = string.Empty;

    [JsonPropertyName("audioMinConfidence")]
    public double AudioMinConfidence { get; set; } = 0.5;

    [JsonPropertyName("audioWindowCount")]
    public int AudioWindowCount { get; set; } = 8;

    [JsonPropertyName("audioWindowSeconds")]
    public int AudioWindowSeconds { get; set; } = 30;

    [JsonPropertyName("audioValidationToleranceMs")]
    public long AudioValidationToleranceMs { get; set; } = 250;

    /// <summary>Normalizes <see cref="Mode"/> to one of off / analyze / automatic.</summary>
    public static string NormalizeMode(string? mode)
    {
        var value = (mode ?? string.Empty).Trim().ToLowerInvariant();
        return value switch
        {
            "off" => "off",
            "analyze" => "analyze",
            "automatic" => "automatic",
            _ => "automatic"
        };
    }

    /// <summary>
    /// Wave 7: applies the named mode preset (off / analyze / automatic) to the
    /// switches it controls. Explicit per-field overrides applied afterwards are
    /// preserved until the next preset application.
    /// </summary>
    public SynchronizationSettings ApplyModePreset()
    {
        Mode = NormalizeMode(Mode);
        switch (Mode)
        {
            case "off":
                Enabled = false;
                ReportOnly = true;
                AutoApplyHighConfidence = false;
                AutoAnalyzeOnDownload = false;
                AutoAnalyzeOnMatch = false;
                AutoAcceptBinding = false;
                EnableDriftCorrection = false;
                break;
            case "analyze":
                Enabled = true;
                ReportOnly = true;
                AutoApplyHighConfidence = false;
                AutoAnalyzeOnDownload = true;
                AutoAnalyzeOnMatch = true;
                AutoAcceptBinding = false;
                EnableDriftCorrection = true;
                break;
            default:
                Mode = "automatic";
                Enabled = true;
                ReportOnly = false;
                AutoApplyHighConfidence = true;
                AutoAnalyzeOnDownload = true;
                AutoAnalyzeOnMatch = true;
                AutoAcceptBinding = true;
                EnableDriftCorrection = true;
                break;
        }

        return this;
    }

    /// <summary>Sanitizes ranges in place and returns this instance.</summary>
    public SynchronizationSettings Clamp()
    {
        var normalizedMode = NormalizeMode(Mode);
        if (!string.Equals(normalizedMode, Mode, StringComparison.Ordinal))
        {
            Mode = normalizedMode;
            ApplyModePreset();
        }

        MaxAutomaticOffsetMs = Math.Max(0, MaxAutomaticOffsetMs);
        MaxAutomaticScaleDelta = Math.Clamp(MaxAutomaticScaleDelta, 0.0, 0.5);
        MinConfidence = Math.Clamp(MinConfidence, 0.0, 1.0);
        BackgroundAnalysisConcurrency = Math.Clamp(BackgroundAnalysisConcurrency, 1, 4);
        ManualOffsetLimitMs = Math.Clamp(ManualOffsetLimitMs, 0, 3_600_000);
        ExcessiveClippingEntryRatio = Math.Clamp(ExcessiveClippingEntryRatio, 0.0, 1.0);
        AlgorithmVersion = Math.Max(1, AlgorithmVersion);
        SettingsVersion = Math.Max(1, SettingsVersion);
        MinMatchedAnchors = Math.Clamp(MinMatchedAnchors, 1, 1000);
        MinTemporalCoverage = Math.Clamp(MinTemporalCoverage, 0.0, 1.0);
        MinInlierRatio = Math.Clamp(MinInlierRatio, 0.0, 1.0);
        MinHoldoutCoverage = Math.Clamp(MinHoldoutCoverage, 0.0, 1.0);
        MaxMedianResidualMs = Math.Max(0, MaxMedianResidualMs);
        MaxP95ResidualMs = Math.Max(0, MaxP95ResidualMs);
        AlreadyAlignedToleranceMs = Math.Max(0, AlreadyAlignedToleranceMs);
        MinInlierToleranceMs = Math.Max(0, MinInlierToleranceMs);
        MaxInlierToleranceMs = Math.Max(MinInlierToleranceMs, MaxInlierToleranceMs);
        DriftMinAnchorsPerThird = Math.Clamp(DriftMinAnchorsPerThird, 0, 100);
        EditionChangeMinJumpMs = Math.Clamp(EditionChangeMinJumpMs, 100, 60_000);
        EditionChangeMinAnchorsPerSegment = Math.Clamp(EditionChangeMinAnchorsPerSegment, 2, 100);
        EditionChangeMinSegments = Math.Clamp(EditionChangeMinSegments, 2, 10);
        DriftSnapTolerance = Math.Clamp(DriftSnapTolerance, 0.0, 0.01);
        TimingOnlyMaxConfidence = Math.Clamp(TimingOnlyMaxConfidence, 0.0, 1.0);
        FingerprintMinMatchedAnchors = Math.Clamp(FingerprintMinMatchedAnchors, 1, 32);
        TermAnchorSearchRangeMs = Math.Clamp(TermAnchorSearchRangeMs, 10_000, 600_000);
        CoarseSnapWindowMs = Math.Clamp(CoarseSnapWindowMs, 1000, 15_000);
        CoarseSnapPadMs = Math.Clamp(CoarseSnapPadMs, 0, 1000);
        FfmpegPath = (FfmpegPath ?? string.Empty).Trim();
        if (FfmpegPath.Length > 1024)
        {
            FfmpegPath = FfmpegPath.Substring(0, 1024);
        }

        AudioMinConfidence = Math.Clamp(AudioMinConfidence, 0.0, 1.0);
        AudioWindowCount = Math.Clamp(AudioWindowCount, 1, 16);
        AudioWindowSeconds = Math.Clamp(AudioWindowSeconds, 5, 120);
        AudioValidationToleranceMs = Math.Clamp(AudioValidationToleranceMs, 50, 2000);
        return this;
    }

    /// <summary>Deep copy of the settings (safe to mutate before saving).</summary>
    public SynchronizationSettings Copy() => new()
    {
        Mode = Mode,
        Enabled = Enabled,
        ReportOnly = ReportOnly,
        AutoAnalyzeOnDownload = AutoAnalyzeOnDownload,
        AutoAnalyzeOnMatch = AutoAnalyzeOnMatch,
        AutoAcceptBinding = AutoAcceptBinding,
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
        SettingsVersion = SettingsVersion,
        MinMatchedAnchors = MinMatchedAnchors,
        MinTemporalCoverage = MinTemporalCoverage,
        MinInlierRatio = MinInlierRatio,
        MinHoldoutCoverage = MinHoldoutCoverage,
        MaxMedianResidualMs = MaxMedianResidualMs,
        MaxP95ResidualMs = MaxP95ResidualMs,
        AlreadyAlignedToleranceMs = AlreadyAlignedToleranceMs,
        MinInlierToleranceMs = MinInlierToleranceMs,
        MaxInlierToleranceMs = MaxInlierToleranceMs,
        EnableTimingOnlyMatching = EnableTimingOnlyMatching,
        EnableSubtitlecatFallbackForSync = EnableSubtitlecatFallbackForSync,
        DriftMinAnchorsPerThird = DriftMinAnchorsPerThird,
        EditionChangeMinJumpMs = EditionChangeMinJumpMs,
        EditionChangeMinAnchorsPerSegment = EditionChangeMinAnchorsPerSegment,
        EditionChangeMinSegments = EditionChangeMinSegments,
        DriftSnapTolerance = DriftSnapTolerance,
        TimingOnlyMaxConfidence = TimingOnlyMaxConfidence,
        FingerprintMinMatchedAnchors = FingerprintMinMatchedAnchors,
        TermAnchorSearchRangeMs = TermAnchorSearchRangeMs,
        EnableCoarseEntrySnap = EnableCoarseEntrySnap,
        CoarseSnapWindowMs = CoarseSnapWindowMs,
        CoarseSnapPadMs = CoarseSnapPadMs,
        FfmpegPath = FfmpegPath,
        AudioMinConfidence = AudioMinConfidence,
        AudioWindowCount = AudioWindowCount,
        AudioWindowSeconds = AudioWindowSeconds,
        AudioValidationToleranceMs = AudioValidationToleranceMs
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
                return new SynchronizationSettings().ApplyModePreset().Clamp();
            }

            var json = File.ReadAllText(_filePath);
            var hasMode = HasModeProperty(json);
            var settings = JsonSerializer.Deserialize<SynchronizationSettings>(json, SerializerOptions)
                           ?? new SynchronizationSettings();
            if (!hasMode)
            {
                // Wave 7 legacy migration: a settings file written before the
                // mode preset existed flips to automatic on first load.
                settings.Mode = "automatic";
                settings.ApplyModePreset();
            }

            return settings.Clamp();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException
                                       or NotSupportedException)
        {
            _warn?.Invoke(
                $"synchronization settings: corrupt or unreadable file {_filePath}, using defaults ({ex.GetType().Name}: {ex.Message})");
            return new SynchronizationSettings().ApplyModePreset().Clamp();
        }
    }

    private static bool HasModeProperty(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (string.Equals(property.Name, "mode", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch (JsonException)
        {
            // Let the caller's deserialize path report the corrupt file.
        }

        return false;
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
