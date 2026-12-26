using System;
using System.IO;
using AngelFin.Plugin.Taglines;
using Xunit;

namespace AngelFin.Plugin.Tests.Taglines;

/// <summary>State-file round trip, atomic write and missing/corrupt tolerance.</summary>
public sealed class TaglineStateStoreTests : IDisposable
{
    private readonly string _dir;

    public TaglineStateStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-tagline-state-tests", Guid.NewGuid().ToString("N"));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, recursive: true);
            }
        }
        catch
        {
            // best effort
        }
    }

    [Fact]
    public void MissingFile_YieldsEmptyState()
    {
        var store = new TaglineStateStore(_dir);

        var state = store.Load();

        Assert.NotNull(state);
        Assert.Empty(state.Records);
    }

    [Fact]
    public void RoundTrip_PreservesRecordFields()
    {
        var store = new TaglineStateStore(_dir);
        var appliedUtc = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        var state = new TaglineIndicatorState();
        state.Records["290fed73cf9bb53cb387da3ed40523a2"] = new TaglineRecord
        {
            OriginalTagline = "Come undone.",
            AppliedText = TaglineIndicator.AppliedText,
            AppliedUtc = appliedUtc
        };
        state.Records["00000000000000000000000000000000"] = new TaglineRecord
        {
            OriginalTagline = null,
            AppliedText = TaglineIndicator.AppliedText,
            AppliedUtc = appliedUtc
        };

        store.Save(state);
        var loaded = store.Load();

        Assert.Equal(2, loaded.Records.Count);
        var record = loaded.Records["290fed73cf9bb53cb387da3ed40523a2"];
        Assert.Equal("Come undone.", record.OriginalTagline);
        Assert.Equal(TaglineIndicator.AppliedText, record.AppliedText);
        Assert.Equal(appliedUtc, record.AppliedUtc);
        Assert.Null(loaded.Records["00000000000000000000000000000000"].OriginalTagline);
    }

    [Fact]
    public void Load_IsCaseInsensitiveOnItemKeys()
    {
        var store = new TaglineStateStore(_dir);
        var state = new TaglineIndicatorState();
        state.Records["ABCDEF00000000000000000000000000"] = new TaglineRecord
        {
            OriginalTagline = "orig",
            AppliedText = TaglineIndicator.AppliedText,
            AppliedUtc = DateTimeOffset.UtcNow
        };
        store.Save(state);

        var loaded = store.Load();

        Assert.True(loaded.Records.ContainsKey("abcdef00000000000000000000000000"));
    }

    [Fact]
    public void CorruptFile_YieldsEmptyState_NoThrow()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "tagline-indicator.json"), "{ not valid json !!");
        var store = new TaglineStateStore(_dir);

        var state = store.Load();

        Assert.NotNull(state);
        Assert.Empty(state.Records);
    }

    [Fact]
    public void Save_IsAtomic_LeavesNoTempFile_AndValidJson()
    {
        var store = new TaglineStateStore(_dir);
        var state = new TaglineIndicatorState();
        state.Records["290fed73cf9bb53cb387da3ed40523a2"] = new TaglineRecord
        {
            OriginalTagline = "orig",
            AppliedText = TaglineIndicator.AppliedText,
            AppliedUtc = DateTimeOffset.UtcNow
        };

        store.Save(state);

        Assert.True(File.Exists(store.FilePath));
        Assert.False(File.Exists(store.FilePath + ".tmp"));
        var json = File.ReadAllText(store.FilePath);
        Assert.Contains("\"originalTagline\"", json);
        Assert.Contains("\"appliedText\"", json);
        Assert.Contains("\"appliedUtc\"", json);
    }

    [Fact]
    public void Save_WhenDirectoryPathIsAFile_DoesNotThrow()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_dir)!);
        File.WriteAllText(_dir, "not a directory");
        var store = new TaglineStateStore(_dir);

        var exception = Record.Exception(() => store.Save(new TaglineIndicatorState()));

        Assert.Null(exception);
    }

    [Fact]
    public void Load_EmptyOrNullRecordsInFile_YieldsEmptyState()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "tagline-indicator.json"), "{\"records\": null}");
        var store = new TaglineStateStore(_dir);

        var state = store.Load();

        Assert.Empty(state.Records);
    }
}
