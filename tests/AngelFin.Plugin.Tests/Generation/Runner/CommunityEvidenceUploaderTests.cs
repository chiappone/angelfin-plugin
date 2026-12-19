using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Registry;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Runner;

/// <summary>
/// Reviewer-evidence uploader (series filters wave 3): manifest loading with
/// optional episode coordinates stamped on every item, and the prepared-items
/// upload entry point used by the series batch finalizer (best-effort — never
/// throws, empty list / blank ids are a silent no-op).
/// </summary>
public sealed class CommunityEvidenceUploaderTests : IDisposable
{
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x01, 0x02];

    private readonly string _dir;

    public CommunityEvidenceUploaderTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-evidence-uploader-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private const string OneFrameManifest =
        """[{"hitStartMs":300000,"type":"violence","confidence":0.74,"file":"evidence/frame-0000.jpg"}]""";

    private const string TwoFrameManifest =
        """[{"hitStartMs":300000,"type":"violence","confidence":0.74,"file":"evidence/frame-0000.jpg"},{"hitStartMs":420000,"type":"sexNudity","confidence":0.81,"file":"evidence/frame-0001.jpg"}]""";

    private string WriteWorkDir(string name, string manifestJson, params string[] frameNames)
    {
        var workDir = Path.Combine(_dir, name);
        var frames = Path.Combine(workDir, "evidence");
        Directory.CreateDirectory(frames);
        foreach (var frameName in frameNames)
        {
            File.WriteAllBytes(Path.Combine(frames, frameName), Jpeg);
        }

        File.WriteAllText(Path.Combine(workDir, "evidence.json"), manifestJson);
        return workDir;
    }

    private sealed class RecordingEvidenceClient : ICommunityDraftClient
    {
        public List<(string FilterId, string RevisionId, IReadOnlyList<CommunityEvidenceUploadItem> Items)> EvidenceCalls
        {
            get;
        } = [];

        public Exception? EvidenceException { get; init; }

        public Task<CommunityEvidenceUploadResult> UploadEvidenceAsync(
            string filterId, string revisionId,
            IReadOnlyList<CommunityEvidenceUploadItem> items,
            CancellationToken cancellationToken = default)
        {
            EvidenceCalls.Add((filterId, revisionId, items.ToList()));
            if (EvidenceException is not null)
            {
                throw EvidenceException;
            }

            return Task.FromResult(new CommunityEvidenceUploadResult(items.Count));
        }

        public Task<CommunityIngestResult> IngestDraftAsync(
            string jsonDocument, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CommunityFetchLatestResult> FetchLatestAsync(
            string filterId, string? cachedEtag = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CommunityPublishResult> PublishFilterAsync(
            string jsonDocument, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CommunityPublishResult> PublishRevisionAsync(
            string filterId, string jsonDocument, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CommunitySearchResult> SearchAsync(
            string? query, int page, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    [Fact]
    public void LoadItems_Default_LeavesEpisodeCoordinatesNull_ForMoviePath()
    {
        var workDir = WriteWorkDir("movie-job", OneFrameManifest, "frame-0000.jpg");

        var item = Assert.Single(CommunityEvidenceUploader.LoadItems(workDir));

        Assert.Equal(300_000, item.HitStartMs);
        Assert.Equal("violence", item.Type);
        Assert.Equal(0.74, item.Confidence);
        Assert.Equal(Convert.ToBase64String(Jpeg), item.ImageBase64);
        Assert.Null(item.SeasonNumber);
        Assert.Null(item.EpisodeNumber);
    }

    [Fact]
    public void LoadItems_WithCoordinates_StampsSeasonAndEpisodeOnEveryItem()
    {
        var workDir = WriteWorkDir("episode-job", TwoFrameManifest, "frame-0000.jpg", "frame-0001.jpg");

        var items = CommunityEvidenceUploader.LoadItems(workDir, seasonNumber: 2, episodeNumber: 5);

        Assert.Equal(2, items.Count);
        Assert.All(items, item =>
        {
            Assert.Equal(2, item.SeasonNumber);
            Assert.Equal(5, item.EpisodeNumber);
        });
        Assert.Equal(300_000, items[0].HitStartMs);
        Assert.Equal(420_000, items[1].HitStartMs);
    }

    [Fact]
    public async Task TryUploadItemsAsync_Success_SendsPreparedTaggedItems_AndReturnsSavedCount()
    {
        var client = new RecordingEvidenceClient();
        var items = new List<CommunityEvidenceUploadItem>
        {
            new(300_000, "violence", 0.74, Convert.ToBase64String(Jpeg), SeasonNumber: 1, EpisodeNumber: 1),
            new(420_000, "sexNudity", 0.81, Convert.ToBase64String(Jpeg), SeasonNumber: 1, EpisodeNumber: 2)
        };

        var (uploaded, error) = await CommunityEvidenceUploader.TryUploadItemsAsync(
            client, "flt_series_2008", "rev-7", items);

        Assert.Null(error);
        Assert.Equal(2, uploaded);
        var call = Assert.Single(client.EvidenceCalls);
        Assert.Equal("flt_series_2008", call.FilterId);
        Assert.Equal("rev-7", call.RevisionId);
        Assert.Equal(2, call.Items.Count);
        Assert.Equal((1, 1, 300_000L), (call.Items[0].SeasonNumber!.Value, call.Items[0].EpisodeNumber!.Value, call.Items[0].HitStartMs));
        Assert.Equal((1, 2, 420_000L), (call.Items[1].SeasonNumber!.Value, call.Items[1].EpisodeNumber!.Value, call.Items[1].HitStartMs));
    }

    [Fact]
    public async Task TryUploadItemsAsync_EmptyList_IsSilentNoOp_NoClientCall()
    {
        var client = new RecordingEvidenceClient();

        var (uploaded, error) = await CommunityEvidenceUploader.TryUploadItemsAsync(
            client, "flt-1", "rev-1", []);

        Assert.Null(uploaded);
        Assert.Null(error);
        Assert.Empty(client.EvidenceCalls);
    }

    [Fact]
    public async Task TryUploadItemsAsync_BlankIds_IsSilentNoOp_NoClientCall()
    {
        var client = new RecordingEvidenceClient();
        var items = new List<CommunityEvidenceUploadItem>
        {
            new(300_000, "violence", 0.74, Convert.ToBase64String(Jpeg), 1, 1)
        };

        var (uploadedFilter, errorFilter) = await CommunityEvidenceUploader.TryUploadItemsAsync(
            client, "", "rev-1", items);
        var (uploadedRevision, errorRevision) = await CommunityEvidenceUploader.TryUploadItemsAsync(
            client, "flt-1", " ", items);

        Assert.Null(uploadedFilter);
        Assert.Null(errorFilter);
        Assert.Null(uploadedRevision);
        Assert.Null(errorRevision);
        Assert.Empty(client.EvidenceCalls);
    }

    [Fact]
    public async Task TryUploadItemsAsync_ClientFailure_ReturnsErrorString_NeverThrows()
    {
        var client = new RecordingEvidenceClient
        {
            EvidenceException = new RegistryClientException("registry returned 500 Internal Server Error")
        };
        var items = new List<CommunityEvidenceUploadItem>
        {
            new(300_000, "violence", 0.74, Convert.ToBase64String(Jpeg), 1, 1)
        };

        var (uploaded, error) = await CommunityEvidenceUploader.TryUploadItemsAsync(
            client, "flt-1", "rev-1", items);

        Assert.Null(uploaded);
        Assert.NotNull(error);
        Assert.Contains("RegistryClientException", error);
        Assert.Contains("500", error);
        Assert.Single(client.EvidenceCalls);
    }

    [Fact]
    public async Task TryUploadAsync_EmptyWorkDirectory_IsSilentNoOp_NoClientCall()
    {
        var client = new RecordingEvidenceClient();
        var emptyDir = Path.Combine(_dir, "empty-job");
        Directory.CreateDirectory(emptyDir);

        var (uploaded, error) = await CommunityEvidenceUploader.TryUploadAsync(
            client, "flt-1", "rev-1", emptyDir);

        Assert.Null(uploaded);
        Assert.Null(error);
        Assert.Empty(client.EvidenceCalls);
    }
}
