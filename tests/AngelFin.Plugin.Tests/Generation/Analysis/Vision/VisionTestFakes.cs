using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Analysis.Trickplay;

namespace AngelFin.Plugin.Tests.Generation.Analysis.Vision;

/// <summary>
/// HttpMessageHandler fake for <c>LlmChatClient</c> — the same seam
/// <c>LlmChatClientTests.RecordingHandler</c> uses (the client is sealed, so
/// tests fake the HTTP transport, not the client). Records every request
/// body and replies with canned chat-completions envelopes in order,
/// repeating the last reply once exhausted.
/// </summary>
internal sealed class FakeVisionHandler : HttpMessageHandler
{
    private readonly List<(HttpStatusCode Status, string Body)> _replies = new();

    public List<string> Bodies { get; } = new();

    public int CallCount => Bodies.Count;

    public string LastBody => Bodies[^1];

    public static string Envelope(string content) => JsonSerializer.Serialize(
        new { choices = new[] { new { message = new { content } } } });

    public void Reply(string content) => _replies.Add((HttpStatusCode.OK, Envelope(content)));

    public void ReplyError(HttpStatusCode status, string body = "error") =>
        _replies.Add((status, body));

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Bodies.Add(request.Content!.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult());
        var reply = _replies.Count == 0
            ? (Status: HttpStatusCode.OK, Body: Envelope(string.Empty))
            : _replies[Math.Min(Bodies.Count - 1, _replies.Count - 1)];
        return Task.FromResult(new HttpResponseMessage(reply.Status)
        {
            Content = new StringContent(reply.Body, Encoding.UTF8, "application/json"),
        });
    }
}

/// <summary>
/// Builds fixture <c>TrickplaySheetSet</c>s with REAL sheet JPEGs on disk in
/// temp directories (same pattern as <c>TrickplaySheetReaderTests</c>) and a
/// NON-default geometry (8x8 grid, 4000 ms interval) so any assumed Jellyfin
/// default (10x10 / 5000 ms) fails loudly.
/// </summary>
internal static class VisionSheetFixture
{
    private const string TinyJpegBase64 = "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAA0JCgsKCA0LCgsODg0PEyAVExISEyccHhcgLikxMC4pLSwzOko+MzZGNywtQFdBRkxOUlNSMj5aYVpQYEpRUk//2wBDAQ4ODhMREyYVFSZPNS01T09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT0//wAARCAAYACADASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwDCooorzj7EKKKKACiiigAooooA/9k=";

    public static byte[] TinyJpeg() => Convert.FromBase64String(TinyJpegBase64);

    public static TrickplaySheetSet CreateSet(
        string root,
        int cols = 8,
        int rows = 8,
        int intervalMs = 4000,
        int thumbnailCount = 64,
        int sheetsOnDisk = 1,
        string itemId = "it-vision-1")
    {
        var tilesPerSheet = cols * rows;
        var sheetCount = (thumbnailCount + tilesPerSheet - 1) / tilesPerSheet;
        var dir = Path.Combine(
            root, "trickplay", itemId, $"320 - {cols.ToString(CultureInfo.InvariantCulture)}x{rows.ToString(CultureInfo.InvariantCulture)}");
        Directory.CreateDirectory(dir);

        var paths = new string[sheetCount];
        for (var i = 0; i < sheetCount; i++)
        {
            paths[i] = Path.Combine(dir, i.ToString(CultureInfo.InvariantCulture) + ".jpg");
            if (i < sheetsOnDisk)
            {
                File.WriteAllBytes(paths[i], TinyJpeg());
            }
        }

        return new TrickplaySheetSet(itemId, dir, cols, rows, intervalMs, thumbnailCount, paths);
    }

    public static FilterEntry Entry(
        long startMs, long endMs, string category, string label, string action = "skip") =>
        new()
        {
            StartMs = startMs,
            EndMs = endMs,
            RecommendedAction = action,
            Category = category,
            Severity = 3,
            Label = label,
            Provenance = new ProvenanceInfo { Source = "llm", Reviewed = false },
        };
}
