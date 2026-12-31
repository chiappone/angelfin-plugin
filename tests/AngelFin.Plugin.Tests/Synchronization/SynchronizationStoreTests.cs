using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Synchronization;
using Xunit;
using SyncContext = AngelFin.Plugin.Synchronization.SynchronizationContext;

namespace AngelFin.Plugin.Tests.Synchronization;

public sealed class SynchronizationStoreTests : IDisposable
{
    private readonly string _dir;
    private readonly List<string> _warnings = new();

    public SynchronizationStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-sync-store-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private JsonSynchronizationStore NewStore() => new(_dir, _warnings.Add);

    private static SynchronizationKey Key(string filterId = "flt_movie", string revisionId = "rev-1") =>
        new(Guid.Parse("11111111-1111-1111-1111-111111111111"), "ms-1", string.Empty, filterId, revisionId);

    private static SynchronizationResult Result(SynchronizationKey key, long offset = 2300) => new()
    {
        MediaItemId = key.MediaItemId.ToString("D"),
        MediaSourceId = key.MediaSourceId,
        EpisodeKey = key.EpisodeKey,
        FilterId = key.FilterId,
        RevisionId = key.RevisionId,
        FileIdentity = "file-id",
        LocalRuntimeMs = 7_200_000,
        AudioTrackKey = "1",
        SubtitleKey = "sub-eng",
        Status = SynchronizationState.ConstantOffset,
        Method = SynchronizationMethod.SubtitleAnchors,
        OffsetMs = offset,
        ScaleFactor = 1.0,
        Confidence = 0.93,
        MatchedAnchors = 47,
        TotalAnchors = 49,
        MedianResidualMs = 84,
        P95ResidualMs = 140,
        TemporalCoverage = 0.91,
        RequiresReview = false,
        ManualOverrideMs = null,
        AlgorithmVersion = 1,
        AnalyzedAtUtc = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero),
        SettingsVersion = 1,
        ReviewReason = null,
        DiagnosticsJson = "{\"note\":\"ok\"}"
    };

    private static ManualTimingAdjustment Manual(SynchronizationKey key, long offset) => new()
    {
        MediaItemId = key.MediaItemId.ToString("D"),
        MediaSourceId = key.MediaSourceId,
        EpisodeKey = key.EpisodeKey,
        FilterId = key.FilterId,
        RevisionId = key.RevisionId,
        OffsetMs = offset,
        LocalRuntimeMs = 7_200_000,
        FileIdentity = "file-id",
        Disabled = false,
        CreatedAtUtc = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero),
        UpdatedAtUtc = new DateTimeOffset(2026, 12, 30, 12, 5, 0, TimeSpan.Zero)
    };

    [Fact]
    public void SaveResult_GetResult_RoundTrip()
    {
        var store = NewStore();
        var key = Key();
        var result = Result(key);

        store.SaveResult(result);
        var loaded = store.GetResult(key);

        Assert.NotNull(loaded);
        Assert.Equal(result.MediaItemId, loaded!.MediaItemId);
        Assert.Equal(result.FilterId, loaded.FilterId);
        Assert.Equal(result.RevisionId, loaded.RevisionId);
        Assert.Equal(result.Status, loaded.Status);
        Assert.Equal(result.Method, loaded.Method);
        Assert.Equal(result.OffsetMs, loaded.OffsetMs);
        Assert.Equal(result.ScaleFactor, loaded.ScaleFactor);
        Assert.Equal(result.Confidence, loaded.Confidence);
        Assert.Equal(result.MatchedAnchors, loaded.MatchedAnchors);
        Assert.Equal(result.TotalAnchors, loaded.TotalAnchors);
        Assert.Equal(result.MedianResidualMs, loaded.MedianResidualMs);
        Assert.Equal(result.P95ResidualMs, loaded.P95ResidualMs);
        Assert.Equal(result.TemporalCoverage, loaded.TemporalCoverage);
        Assert.Equal(result.FileIdentity, loaded.FileIdentity);
        Assert.Equal(result.LocalRuntimeMs, loaded.LocalRuntimeMs);
        Assert.Equal(result.DiagnosticsJson, loaded.DiagnosticsJson);
        Assert.Equal(result.AnalyzedAtUtc, loaded.AnalyzedAtUtc);
    }

    [Fact]
    public void SerializedJson_UsesExactCamelCaseFieldNames_AndEnumNames()
    {
        var store = NewStore();
        var key = Key();
        store.SaveResult(Result(key));

        var path = Path.Combine(_dir, "results", key.ToStorageKey() + ".json");
        Assert.True(File.Exists(path));
        var json = File.ReadAllText(path);

        foreach (var field in new[]
                 {
                     "\"mediaItemId\"", "\"mediaSourceId\"", "\"episodeKey\"", "\"filterId\"", "\"revisionId\"",
                     "\"fileIdentity\"", "\"localRuntimeMs\"", "\"audioTrackKey\"", "\"subtitleKey\"", "\"status\"",
                     "\"method\"", "\"offsetMs\"", "\"scaleFactor\"", "\"confidence\"", "\"matchedAnchors\"",
                     "\"totalAnchors\"", "\"medianResidualMs\"", "\"p95ResidualMs\"", "\"temporalCoverage\"",
                     "\"requiresReview\"", "\"manualOverrideMs\"", "\"algorithmVersion\"", "\"analyzedAtUtc\"",
                     "\"settingsVersion\"", "\"reviewReason\"", "\"diagnosticsJson\""
                 })
        {
            Assert.Contains(field, json);
        }

        Assert.Contains("\"status\": \"ConstantOffset\"", json);
        Assert.Contains("\"method\": \"SubtitleAnchors\"", json);
        Assert.DoesNotContain("\"MatchedAnchors\"", json);
        Assert.DoesNotContain("\"Status\"", json);
    }

    [Fact]
    public void TolerantLoad_CorruptFile_IsTreatedAsAbsent_WithWarning()
    {
        var store = NewStore();
        var key = Key();
        var resultsDir = Path.Combine(_dir, "results");
        Directory.CreateDirectory(resultsDir);
        File.WriteAllText(Path.Combine(resultsDir, key.ToStorageKey() + ".json"), "{ not valid json !!!");

        var loaded = store.GetResult(key);

        Assert.Null(loaded);
        Assert.NotEmpty(_warnings);
        Assert.Contains(_warnings, w => w.Contains("corrupt or unreadable", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CorruptManualAndSettings_AreTolerated()
    {
        var store = NewStore();
        var key = Key();
        Directory.CreateDirectory(Path.Combine(_dir, "manual"));
        File.WriteAllText(Path.Combine(_dir, "manual", key.ToStorageKey() + ".json"), "not-json");
        File.WriteAllText(Path.Combine(_dir, "settings.json"), "not-json");

        Assert.Null(store.GetManual(key));
        var settings = store.LoadSettings();
        Assert.True(settings.Enabled);
        Assert.False(settings.ReportOnly);
        Assert.Equal("automatic", settings.Mode);
        Assert.NotEmpty(_warnings);
    }

    [Fact]
    public void AtomicWrite_LeavesNoTempFiles()
    {
        var store = NewStore();
        var key = Key();
        store.SaveResult(Result(key));
        store.SaveManual(Manual(key, 500));
        store.SaveSettings(new SynchronizationSettings());

        var tempFiles = Directory.EnumerateFiles(_dir, "*.tmp", SearchOption.AllDirectories).ToList();
        Assert.Empty(tempFiles);
    }

    [Fact]
    public void ManualRecord_RoundTrip_AndRemove()
    {
        var store = NewStore();
        var key = Key();
        var manual = Manual(key, -425);

        store.SaveManual(manual);
        var loaded = store.GetManual(key);
        Assert.NotNull(loaded);
        Assert.Equal(-425, loaded!.OffsetMs);
        Assert.Equal(7_200_000, loaded.LocalRuntimeMs);
        Assert.Equal("file-id", loaded.FileIdentity);
        Assert.Equal(manual.CreatedAtUtc, loaded.CreatedAtUtc);

        Assert.True(store.RemoveManual(key));
        Assert.False(store.RemoveManual(key));
        Assert.Null(store.GetManual(key));
    }

    [Fact]
    public void LoadResults_And_LoadManual_ReturnAllSavedRecords()
    {
        var store = NewStore();
        var a = Key("flt_a", "rev-a");
        var b = Key("flt_b", "rev-b");
        store.SaveResult(Result(a, 100));
        store.SaveResult(Result(b, 200));
        store.SaveManual(Manual(a, 100));
        store.SaveManual(Manual(b, 200));

        var results = store.LoadResults();
        var manual = store.LoadManual();

        Assert.Equal(2, results.Count);
        Assert.Equal(2, manual.Count);
        Assert.Contains(results, r => r.FilterId == "flt_a" && r.OffsetMs == 100);
        Assert.Contains(manual, m => m.FilterId == "flt_b" && m.OffsetMs == 200);
    }

    [Fact]
    public void Settings_RoundTrip_And_Defaults()
    {
        var store = NewStore();
        var defaults = store.LoadSettings();
        Assert.Equal("automatic", defaults.Mode);
        Assert.True(defaults.Enabled);
        Assert.False(defaults.ReportOnly);
        Assert.True(defaults.AutoAnalyzeOnDownload);
        Assert.True(defaults.AutoAnalyzeOnMatch);
        Assert.True(defaults.AutoAcceptBinding);
        Assert.True(defaults.AutoApplyHighConfidence);
        Assert.True(defaults.EnableDriftCorrection);
        Assert.False(defaults.EnableAudioAnalysis);
        Assert.Equal(30_000, defaults.MaxAutomaticOffsetMs);
        Assert.Equal(0.06, defaults.MaxAutomaticScaleDelta);
        Assert.Equal(0.75, defaults.MinConfidence);
        Assert.Equal(1, defaults.BackgroundAnalysisConcurrency);
        Assert.Equal(300_000, defaults.ManualOffsetLimitMs);
        Assert.Equal(0.10, defaults.ExcessiveClippingEntryRatio);
        Assert.Equal(1, defaults.AlgorithmVersion);
        Assert.Equal(1, defaults.SettingsVersion);
        Assert.Equal(6, defaults.FingerprintMinMatchedAnchors);
        Assert.Equal(120_000, defaults.TermAnchorSearchRangeMs);

        var custom = new SynchronizationSettings
        {
            Enabled = false,
            ReportOnly = false,
            MaxAutomaticOffsetMs = 5_000,
            MaxAutomaticScaleDelta = 0.02,
            MinConfidence = 0.5,
            BackgroundAnalysisConcurrency = 2,
            ManualOffsetLimitMs = 10_000,
            ExcessiveClippingEntryRatio = 0.25,
            AlgorithmVersion = 3,
            SettingsVersion = 4,
            TermAnchorSearchRangeMs = 250_000
        };
        store.SaveSettings(custom);

        var loaded = store.LoadSettings();
        Assert.False(loaded.Enabled);
        Assert.False(loaded.ReportOnly);
        Assert.Equal(5_000, loaded.MaxAutomaticOffsetMs);
        Assert.Equal(0.02, loaded.MaxAutomaticScaleDelta);
        Assert.Equal(0.5, loaded.MinConfidence);
        Assert.Equal(2, loaded.BackgroundAnalysisConcurrency);
        Assert.Equal(10_000, loaded.ManualOffsetLimitMs);
        Assert.Equal(0.25, loaded.ExcessiveClippingEntryRatio);
        Assert.Equal(3, loaded.AlgorithmVersion);
        Assert.Equal(4, loaded.SettingsVersion);
        Assert.Equal(250_000, loaded.TermAnchorSearchRangeMs);

        var settingsJson = File.ReadAllText(Path.Combine(_dir, "settings.json"));
        Assert.Contains("\"reportOnly\"", settingsJson);
        Assert.Contains("\"manualOffsetLimitMs\"", settingsJson);
        Assert.Contains("\"termAnchorSearchRangeMs\"", settingsJson);
    }

    [Fact]
    public void SettingsClamp_SanitizesRanges()
    {
        var settings = new SynchronizationSettings
        {
            MaxAutomaticOffsetMs = -10,
            MaxAutomaticScaleDelta = 0.9,
            MinConfidence = 1.5,
            BackgroundAnalysisConcurrency = 9,
            ManualOffsetLimitMs = 99_999_999,
            ExcessiveClippingEntryRatio = -1,
            FingerprintMinMatchedAnchors = 99,
            TermAnchorSearchRangeMs = 999_999
        }.Clamp();

        Assert.Equal(0, settings.MaxAutomaticOffsetMs);
        Assert.Equal(0.5, settings.MaxAutomaticScaleDelta);
        Assert.Equal(1.0, settings.MinConfidence);
        Assert.Equal(4, settings.BackgroundAnalysisConcurrency);
        Assert.Equal(3_600_000, settings.ManualOffsetLimitMs);
        Assert.Equal(0, settings.ExcessiveClippingEntryRatio);
        Assert.Equal(32, settings.FingerprintMinMatchedAnchors);
        Assert.Equal(600_000, settings.TermAnchorSearchRangeMs);

        var low = new SynchronizationSettings
        {
            MaxAutomaticScaleDelta = -0.2,
            MinConfidence = -0.5,
            BackgroundAnalysisConcurrency = 0,
            ManualOffsetLimitMs = -5,
            FingerprintMinMatchedAnchors = 0,
            TermAnchorSearchRangeMs = 1
        }.Clamp();
        Assert.Equal(0, low.MaxAutomaticScaleDelta);
        Assert.Equal(0, low.MinConfidence);
        Assert.Equal(1, low.BackgroundAnalysisConcurrency);
        Assert.Equal(0, low.ManualOffsetLimitMs);
        Assert.Equal(1, low.FingerprintMinMatchedAnchors);
        Assert.Equal(10_000, low.TermAnchorSearchRangeMs);
    }

    [Fact]
    public void StorageKey_IsDeterministic_AndFilesystemSafe()
    {
        var key = new SynchronizationKey(
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            "media source/with spaces",
            "S01E01",
            "flt_a/b:c?d*e",
            "rev:1");

        var first = key.ToStorageKey();
        var second = key.ToStorageKey();

        Assert.Equal(first, second);
        Assert.Matches(new Regex("^[A-Za-z0-9_.|\\-]+$"), first);
        Assert.Equal(6, first.Split('|').Length);
        Assert.DoesNotContain(":", first);
        Assert.DoesNotContain("?", first);
        Assert.DoesNotContain("*", first);
        Assert.DoesNotContain(" ", first);
    }

    [Fact]
    public void StorageKey_DoesNotAliasKeysThatSanitizeIdentically()
    {
        var guid = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var keyA = new SynchronizationKey(guid, "ms/1", "", "flt a", "rev:1");
        var keyB = new SynchronizationKey(guid, "ms_1", "", "flt_a", "rev_1");

        // Sanitized readable parts are identical; the hash suffix must differ.
        var a = keyA.ToStorageKey();
        var b = keyB.ToStorageKey();
        Assert.NotEqual(a, b);
        Assert.Equal(a[..^16], b[..^16]);
        Assert.NotEqual(a[^16..], b[^16..]);
    }

    [Fact]
    public void StorageKey_TruncatesLongComponents_WithoutAliasing()
    {
        var guid = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var longA = new string('a', 120) + "X";
        var longB = new string('a', 120) + "Y";
        var keyA = new SynchronizationKey(guid, "", "", longA, null);
        var keyB = new SynchronizationKey(guid, "", "", longB, null);

        var a = keyA.ToStorageKey();
        var b = keyB.ToStorageKey();

        Assert.NotEqual(a, b);
        // Each component is capped at 96 chars (first component is the 36-char guid).
        var parts = a.Split('|');
        Assert.True(parts[3].Length <= 96);
        Assert.True(parts[4].Length <= 96);
    }

    [Fact]
    public void KeyFor_UsesEpisodeBlockCoordinates_AndDocumentRevision()
    {
        var ctx = new SyncContext(
            Guid.Parse("22222222-2222-2222-2222-222222222222"), "ms-x", "S01E02", 3_000_000);
        var doc = new FilterDocument
        {
            SchemaVersion = 3,
            FilterId = "flt_series",
            RevisionId = "rev-series",
            Episodes = new List<FilterEpisode>
            {
                new() { SeasonNumber = 1, EpisodeNumber = 2, Edition = new EditionInfo { RuntimeMs = 3_000_000 } }
            }
        };

        var key = SynchronizationKey.For(ctx, doc);

        Assert.Equal(ctx.ItemId, key.MediaItemId);
        Assert.Equal("ms-x", key.MediaSourceId);
        Assert.Equal("S01E02", key.EpisodeKey);
        Assert.Equal("flt_series", key.FilterId);
        Assert.Equal("rev-series", key.RevisionId);
        Assert.Equal("S01E02", SynchronizationKey.EpisodeKeyOf(doc.Episodes[0]));
        Assert.Equal(string.Empty, SynchronizationKey.EpisodeKeyOf(new FilterEpisode()));
    }
}
