using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using AngelFin.Plugin.Filters;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests;

public sealed class FilterLoaderTests : IDisposable
{
    private static readonly string TestDir =
        Path.Combine(Path.GetTempPath(), "angelfin-plugin-tests", Guid.NewGuid().ToString("N"));

    private static readonly string ValidDocJson = """
        {
            "schemaVersion": 1,
            "filterId": "flt_01HQTEST",
            "revisionId": "rev_01HRTEST",
            "revision": 1,
            "supersedes": null,
            "someFutureTopLevelField": { "anything": true },
            "work": { "tmdbId": 1316092, "title": "Test Movie", "year": 2026, "mediaType": "movie" },
            "edition": { "name": "theatrical", "runtimeMs": 7200000, "frameRate": 23.976, "audioLanguage": "en" },
            "coverage": { "sexNudity": "partial", "language": "notAnalyzed" },
            "entries": [
                {
                    "startMs": 5273000,
                    "endMs": 5310000,
                    "recommendedAction": "skip",
                    "category": "sexNudity",
                    "severity": 3,
                    "label": "Brief nudity",
                    "provenance": { "source": "vision-sweep", "confidence": 0.8, "reviewed": false },
                    "someFutureEntryField": 42
                },
                {
                    "startMs": 6000000,
                    "endMs": 6030000,
                    "recommendedAction": "mute",
                    "category": "language",
                    "severity": 2,
                    "label": "Profanity"
                }
            ],
            "meta": { "label": "Family-friendly", "license": "CC-BY-4.0", "counts": { "mute": 1, "skip": 1 } }
        }
        """;

    private FilterLoader CreateLoader(FilterLoadOptions? options = null) =>
        new(NullLogger.Instance, options ?? new FilterLoadOptions { FilterDataDirectory = TestDir });

    private string WriteDoc(string fileName, string json)
    {
        Directory.CreateDirectory(TestDir);
        var path = Path.Combine(TestDir, fileName);
        File.WriteAllText(path, json);
        return path;
    }

    [Fact]
    public void ValidDoc_Loads()
    {
        WriteDoc("valid.json", ValidDocJson);
        var result = CreateLoader().LoadFromDirectory();

        var loaded = Assert.Single(result.Loaded);
        Assert.Equal("flt_01HQTEST", loaded.Document.FilterId);
        Assert.Equal(2, loaded.Document.Entries.Count);
        Assert.Empty(result.Quarantined);
    }

    [Fact]
    public void OverlappingEntries_SameStart_AreAllowed()
    {
        // Spec §3.2: overlapping raw annotations are allowed when sorted.
        var json = """
            {
                "schemaVersion": 1, "filterId": "flt_overlap",
                "edition": { "runtimeMs": 3600000 },
                "entries": [
                    { "startMs": 1000, "endMs": 5000, "recommendedAction": "skip", "category": "violence", "severity": 2 },
                    { "startMs": 1000, "endMs": 3000, "recommendedAction": "mute", "category": "language", "severity": 1 }
                ]
            }
            """;
        var doc = CreateLoader().TryParseJson(json, "memory");
        Assert.NotNull(doc);
        Assert.Empty(CreateLoader().Validate(doc!));
    }

    [Fact]
    public void UnsortedEntries_AreRejected()
    {
        var json = """
            {
                "schemaVersion": 1, "filterId": "flt_unsorted",
                "edition": { "runtimeMs": 3600000 },
                "entries": [
                    { "startMs": 5000, "endMs": 6000, "recommendedAction": "skip", "category": "violence", "severity": 2 },
                    { "startMs": 1000, "endMs": 2000, "recommendedAction": "skip", "category": "violence", "severity": 2 }
                ]
            }
            """;
        var doc = CreateLoader().TryParseJson(json, "memory");
        Assert.NotNull(doc);
        var errors = CreateLoader().Validate(doc!);
        Assert.Contains(errors, e => e.Contains("not sorted"));
    }

    [Fact]
    public void OversizedInterval_IsQuarantined()
    {
        // Single interval > 600,000ms cap.
        var json = """
            {
                "schemaVersion": 1, "filterId": "flt_cap",
                "edition": { "runtimeMs": 7200000 },
                "entries": [
                    { "startMs": 0, "endMs": 700000, "recommendedAction": "skip", "category": "violence", "severity": 2 }
                ]
            }
            """;
        WriteDoc("oversize.json", json);
        var result = CreateLoader().LoadFromDirectory();

        Assert.Empty(result.Loaded);
        var q = Assert.Single(result.Quarantined);
        Assert.Contains("exceeds cap", q.Reason);
    }

    [Fact]
    public void SkipCapHardExceeded_IsQuarantined()
    {
        // Seven skips totalling 4,200,000ms (58.3% > 50% hard cap), each under the single-interval cap.
        var json = """
            {
                "schemaVersion": 1, "filterId": "flt_skipcap",
                "edition": { "runtimeMs": 7200000 },
                "entries": [
                    { "startMs": 0, "endMs": 600000, "recommendedAction": "skip", "category": "violence", "severity": 2 },
                    { "startMs": 700000, "endMs": 1300000, "recommendedAction": "skip", "category": "violence", "severity": 2 },
                    { "startMs": 1400000, "endMs": 2000000, "recommendedAction": "skip", "category": "violence", "severity": 2 },
                    { "startMs": 2100000, "endMs": 2700000, "recommendedAction": "skip", "category": "violence", "severity": 2 },
                    { "startMs": 2800000, "endMs": 3400000, "recommendedAction": "skip", "category": "violence", "severity": 2 },
                    { "startMs": 3500000, "endMs": 4100000, "recommendedAction": "skip", "category": "violence", "severity": 2 },
                    { "startMs": 4200000, "endMs": 4800000, "recommendedAction": "skip", "category": "violence", "severity": 2 }
                ]
            }
            """;
        WriteDoc("skipcap.json", json);
        var result = CreateLoader().LoadFromDirectory();

        Assert.Empty(result.Loaded);
        var q = Assert.Single(result.Quarantined);
        Assert.Contains("hard cap", q.Reason);
    }

    [Fact]
    public void SkipCapAtFiftyPercent_Loads_NotQuarantined()
    {
        // Six 600,000ms skips = 3,600,000ms = exactly 50% of 7,200,000ms → at cap, loads.
        var json = """
            {
                "schemaVersion": 1, "filterId": "flt_skipcap50",
                "edition": { "runtimeMs": 7200000 },
                "entries": [
                    { "startMs": 0, "endMs": 600000, "recommendedAction": "skip", "category": "violence", "severity": 2 },
                    { "startMs": 700000, "endMs": 1300000, "recommendedAction": "skip", "category": "violence", "severity": 2 },
                    { "startMs": 1400000, "endMs": 2000000, "recommendedAction": "skip", "category": "violence", "severity": 2 },
                    { "startMs": 2100000, "endMs": 2700000, "recommendedAction": "skip", "category": "violence", "severity": 2 },
                    { "startMs": 2800000, "endMs": 3400000, "recommendedAction": "skip", "category": "violence", "severity": 2 },
                    { "startMs": 3500000, "endMs": 4100000, "recommendedAction": "skip", "category": "violence", "severity": 2 }
                ]
            }
            """;
        WriteDoc("skipcap50.json", json);
        var result = CreateLoader().LoadFromDirectory();

        Assert.Single(result.Loaded);
        Assert.Empty(result.Quarantined);
    }

    [Fact]
    public void SkipCapWarningExceeded_LogsWarning_ButLoads()
    {
        // Total skip = 720,000ms = 20% of runtime: above 15% warning, below 50% hard cap.
        var json = """
            {
                "schemaVersion": 1, "filterId": "flt_warn",
                "edition": { "runtimeMs": 3600000 },
                "entries": [
                    { "startMs": 0, "endMs": 500000, "recommendedAction": "skip", "category": "violence", "severity": 2 },
                    { "startMs": 600000, "endMs": 820000, "recommendedAction": "skip", "category": "violence", "severity": 2 }
                ]
            }
            """;
        WriteDoc("warn.json", json);
        var result = CreateLoader().LoadFromDirectory();

        Assert.Single(result.Loaded);
        Assert.Empty(result.Quarantined);
    }

    [Fact]
    public void UnknownFields_AreIgnored()
    {
        var doc = CreateLoader().TryParseJson(ValidDocJson, "memory");
        Assert.NotNull(doc);
        Assert.Equal("flt_01HQTEST", doc!.FilterId);
        Assert.Equal(2, doc.Entries.Count);
        // Validation must also pass — unknown fields don't become errors.
        Assert.Empty(CreateLoader().Validate(doc));
    }

    [Fact]
    public void BadSchemaVersion_IsQuarantined()
    {
        var json = """
            {
                "schemaVersion": 4, "filterId": "flt_v4",
                "edition": { "runtimeMs": 3600000 },
                "entries": []
            }
            """;
        WriteDoc("v4.json", json);
        var result = CreateLoader().LoadFromDirectory();

        Assert.Empty(result.Loaded);
        var q = Assert.Single(result.Quarantined);
        Assert.Contains("schemaVersion", q.Reason);
    }

    [Fact]
    public void EntryBeyondRuntime_IsQuarantined()
    {
        var json = """
            {
                "schemaVersion": 1, "filterId": "flt_runtime",
                "edition": { "runtimeMs": 3600000 },
                "entries": [
                    { "startMs": 3500000, "endMs": 3700000, "recommendedAction": "skip", "category": "violence", "severity": 2 }
                ]
            }
            """;
        WriteDoc("runtime.json", json);
        var result = CreateLoader().LoadFromDirectory();

        Assert.Empty(result.Loaded);
        var q = Assert.Single(result.Quarantined);
        Assert.Contains("exceeds edition runtimeMs", q.Reason);
    }

    [Fact]
    public void RuntimeClamp_OverridesEditionRuntime()
    {
        // Document claims runtimeMs 7200000; local file is only 3600000ms.
        var json = """
            {
                "schemaVersion": 1, "filterId": "flt_clamp",
                "edition": { "runtimeMs": 7200000 },
                "entries": [
                    { "startMs": 3500000, "endMs": 3700000, "recommendedAction": "skip", "category": "violence", "severity": 2 }
                ]
            }
            """;
        WriteDoc("clamp.json", json);
        var result = CreateLoader(new FilterLoadOptions
        {
            FilterDataDirectory = TestDir,
            RuntimeClampMs = 3_600_000
        }).LoadFromDirectory();

        Assert.Empty(result.Loaded);
        var q = Assert.Single(result.Quarantined);
        Assert.Contains("exceeds edition runtimeMs 3600000", q.Reason);
    }

    [Fact]
    public void NegativeStart_IsQuarantined()
    {
        var json = """
            {
                "schemaVersion": 1, "filterId": "flt_negative",
                "edition": { "runtimeMs": 3600000 },
                "entries": [
                    { "startMs": -1000, "endMs": 2000, "recommendedAction": "mute", "category": "language", "severity": 1 }
                ]
            }
            """;
        WriteDoc("negative.json", json);
        var result = CreateLoader().LoadFromDirectory();

        Assert.Empty(result.Loaded);
        var q = Assert.Single(result.Quarantined);
        Assert.Contains("forward-only", q.Reason);
    }

    [Fact]
    public void UnknownActionOrCategory_IsQuarantined()
    {
        var json = """
            {
                "schemaVersion": 1, "filterId": "flt_action",
                "edition": { "runtimeMs": 3600000 },
                "entries": [
                    { "startMs": 1000, "endMs": 2000, "recommendedAction": "fastforward", "category": "jokes", "severity": 1 }
                ]
            }
            """;
        WriteDoc("action.json", json);
        var result = CreateLoader().LoadFromDirectory();

        Assert.Empty(result.Loaded);
        var q = Assert.Single(result.Quarantined);
        Assert.Contains("unknown recommendedAction", q.Reason);
        Assert.Contains("unknown category", q.Reason);
    }

    [Fact]
    public void MalformedJson_IsQuarantined()
    {
        WriteDoc("broken.json", "{ this is not json ");
        var result = CreateLoader().LoadFromDirectory();

        Assert.Empty(result.Loaded);
        var q = Assert.Single(result.Quarantined);
        Assert.Contains("JSON parse error", q.Reason);
    }

    [Fact]
    public void CountsInMeta_AreDeserialized()
    {
        var doc = CreateLoader().TryParseJson(ValidDocJson, "memory");
        Assert.NotNull(doc);
        Assert.NotNull(doc!.Meta?.Counts);
        Assert.Equal(1, doc.Meta!.Counts!.Mute);
        Assert.Equal(1, doc.Meta.Counts.Skip);
    }

    public void Dispose()
    {
        if (Directory.Exists(TestDir))
        {
            Directory.Delete(TestDir, recursive: true);
        }
    }
}
