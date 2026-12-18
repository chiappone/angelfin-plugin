using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Analysis.Llm;
using AngelFin.Plugin.Generation.Analysis.Trickplay;
using AngelFin.Plugin.Generation.Analysis.Vision;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Analysis.Vision;

/// <summary>
/// Vision confirmation tests (PLG-100a): verdict confirm/drop/unverified
/// rules incl. the 0.6 boundary, lenient verdict parsing (think blocks,
/// malformed JSON), 60 s window grouping, 3-sheet cap, and the never-throw
/// guarantees. The LLM is faked at the HTTP seam (same pattern as
/// <c>LlmChatClientTests</c>); sheets are fixture JPEGs in temp dirs.
/// </summary>
public sealed class VisionConfirmServiceTests : IDisposable
{
    private const string Endpoint = "http://llm.local/v1";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "angelfin-vision-confirm-" + Guid.NewGuid().ToString("N"));

    public VisionConfirmServiceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private static VisionConfirmService CreateService(FakeVisionHandler handler)
    {
        var chat = new LlmChatClient(new HttpClient(handler));
        return new VisionConfirmService(new TrickplaySheetReader(), chat);
    }

    private static int CountOccurrences(string haystack, string needle) =>
        haystack.Split(needle).Length - 1;

    [Fact]
    public async Task Confirm_ConfidentContent_StripsReviewPrefixAndSetsSkip()
    {
        var set = VisionSheetFixture.CreateSet(_root, sheetsOnDisk: 1);
        var review = VisionSheetFixture.Entry(0, 8000, "sexNudity", "[REVIEW] bed scene");
        var language = VisionSheetFixture.Entry(60000, 64000, "language", "swearing", "mute");
        var handler = new FakeVisionHandler();
        handler.Reply("""{"nudity": true, "sexual": false, "violence": false, "confidence": 0.9}""");
        var service = CreateService(handler);

        var result = await service.ConfirmAsync(set, new FilterEntry[] { language, review }, "m", Endpoint, "k", default);

        Assert.Equal(1, result.Confirmed);
        Assert.Equal(0, result.Dropped);
        Assert.Equal(0, result.Unverified);
        Assert.Equal(1, result.WindowsAnalyzed);
        Assert.Equal(2, result.Entries.Count); // order preserved, both kept
        Assert.Same(review, result.Entries[1]);
        Assert.Equal("bed scene", review.Label); // "[REVIEW] " prefix stripped
        Assert.Equal("skip", review.RecommendedAction);
        Assert.Equal("swearing", language.Label); // non-review entry untouched
        Assert.Equal("mute", language.RecommendedAction);
        // Evidence candidate recorded at the confirmed entry's start timestamp.
        var confirmedEntry = Assert.Single(result.ConfirmedEntries!);
        Assert.Equal(review.StartMs, confirmedEntry.HitStartMs);
        Assert.Equal("sexNudity", confirmedEntry.Type);
        Assert.Equal(0.9, confirmedEntry.Confidence);
    }

    [Fact]
    public async Task Confirm_ConfidentNoContent_DropsEntry()
    {
        var set = VisionSheetFixture.CreateSet(_root, sheetsOnDisk: 1);
        var review = VisionSheetFixture.Entry(0, 8000, "violence", "[REVIEW] suspected fight");
        var keep = VisionSheetFixture.Entry(30000, 34000, "language", "swearing", "mute");
        var handler = new FakeVisionHandler();
        handler.Reply("""{"nudity": false, "sexual": false, "violence": false, "confidence": 0.95}""");
        var service = CreateService(handler);

        var result = await service.ConfirmAsync(set, new FilterEntry[] { keep, review }, "m", Endpoint, "k", default);

        Assert.Equal(0, result.Confirmed);
        Assert.Equal(1, result.Dropped);
        Assert.Equal(0, result.Unverified);
        var kept = Assert.Single(result.Entries);
        Assert.Same(keep, kept); // dropped entry removed, survivor order kept
    }

    [Fact]
    public async Task Confirm_LowConfidence_KeepsEntryUnverified()
    {
        var set = VisionSheetFixture.CreateSet(_root, sheetsOnDisk: 1);
        var review = VisionSheetFixture.Entry(0, 8000, "sexNudity", "[REVIEW] dark bedroom");
        var handler = new FakeVisionHandler();
        handler.Reply("""{"nudity": true, "sexual": false, "violence": false, "confidence": 0.5}""");
        var service = CreateService(handler);

        var result = await service.ConfirmAsync(set, new[] { review }, "m", Endpoint, "k", default);

        Assert.Equal(0, result.Confirmed);
        Assert.Equal(0, result.Dropped);
        Assert.Equal(1, result.Unverified);
        Assert.Equal(1, result.WindowsAnalyzed);
        Assert.Equal("[REVIEW] dark bedroom", review.Label); // [REVIEW] marker kept
    }

    /// <summary>
    /// Summary disclosure must distinguish a real visual verdict from replies
    /// that merely contain braces or confidence. Non-verdict replies must not
    /// count as analyzed windows; candidate decisions stay unchanged.
    /// </summary>
    [Theory]
    [InlineData("{}", 0, 0, 1)]
    [InlineData("{\"error\":\"image unavailable\"}", 0, 0, 1)]
    [InlineData("{\"confidence\":0.9}", 0, 1, 0)]
    [InlineData("{not a verdict}", 0, 0, 1)]
    [InlineData("{nudity: maybe}", 0, 0, 1)]
    [InlineData("plain prose with no braces", 0, 0, 1)]
    [InlineData("<think>{\"nudity\": true, \"confidence\": 0.99}</think>", 0, 0, 1)]
    [InlineData("{no_nudity: false}", 0, 0, 1)]
    [InlineData("{error: \"Image unavailable; expected violence: false\"}", 0, 0, 1)]
    [InlineData("{\"error\":\"image unavailable\",\"violence\":false}", 0, 0, 1)]
    [InlineData("{\"errors\":[\"image unavailable\"],\"violence\":false}", 0, 0, 1)]
    [InlineData("{errors: [\"image unavailable\"], violence: false}", 0, 0, 1)]
    [InlineData("{violence: false, errors: [\"image unavailable\"]}", 0, 0, 1)]
    public async Task Confirm_NonVerdictReply_DoesNotCountAsAnalyzedWindow(
        string reply, int expectedConfirmed, int expectedDropped, int expectedUnverified)
    {
        var set = VisionSheetFixture.CreateSet(_root, sheetsOnDisk: 1);
        var review = VisionSheetFixture.Entry(0, 8000, "sexNudity", "[REVIEW] scene");
        var handler = new FakeVisionHandler();
        handler.Reply(reply);
        var service = CreateService(handler);

        var result = await service.ConfirmAsync(set, new[] { review }, "m", Endpoint, "k", default);

        Assert.Equal(0, result.WindowsAnalyzed);
        Assert.Equal(expectedConfirmed, result.Confirmed);
        Assert.Equal(expectedDropped, result.Dropped);
        Assert.Equal(expectedUnverified, result.Unverified);
    }

    /// <summary>
    /// Positive controls: any reply carrying at least one content verdict
    /// field counts as an analyzed window even when next to an explicit false,
    /// a low confidence or an absent/null confidence.
    /// </summary>
    [Theory]
    [InlineData("{\"nudity\": false, \"sexual\": false, \"violence\": false, \"confidence\": 0.9}", 0, 1, 0)]
    [InlineData("{\"nudity\": true, \"sexual\": false, \"violence\": false, \"confidence\": 0.5}", 0, 0, 1)]
    [InlineData("{\"nudity\": true, \"sexual\": false, \"violence\": false}", 0, 0, 1)]
    [InlineData("{\"nudity\": true, \"confidence\": 0.9}", 1, 0, 0)]
    [InlineData("Verdict: {nudity: true, sexual: false, violence: false, confidence: 0.9}", 1, 0, 0)]
    [InlineData("{\"errors\":[],\"violence\":false,\"confidence\":0.9}", 0, 1, 0)]
    [InlineData("{errors: [], violence: true, confidence: 0.9}", 1, 0, 0)]
    public async Task Confirm_RecognizableVerdict_CountsAsAnalyzedWindow(
        string reply, int expectedConfirmed, int expectedDropped, int expectedUnverified)
    {
        var set = VisionSheetFixture.CreateSet(_root, sheetsOnDisk: 1);
        var review = VisionSheetFixture.Entry(0, 8000, "sexNudity", "[REVIEW] scene");
        var handler = new FakeVisionHandler();
        handler.Reply(reply);
        var service = CreateService(handler);

        var result = await service.ConfirmAsync(set, new[] { review }, "m", Endpoint, "k", default);

        Assert.Equal(1, result.WindowsAnalyzed);
        Assert.Equal(expectedConfirmed, result.Confirmed);
        Assert.Equal(expectedDropped, result.Dropped);
        Assert.Equal(expectedUnverified, result.Unverified);
    }

    /// <summary>
    /// A lone escaped surrogate in a field only the summary-disclosure observer
    /// reads must fail closed for summary evidence without escaping the
    /// observer, aborting generation, or altering legacy candidate decisions.
    /// </summary>
    [Fact]
    public async Task Confirm_LoneSurrogateInIgnoredErrorField_CompletesWithLegacyConfirmAndZeroEvidence()
    {
        var set = VisionSheetFixture.CreateSet(_root, sheetsOnDisk: 1);
        var review = VisionSheetFixture.Entry(0, 8000, "sexNudity", "[REVIEW] scene");
        var handler = new FakeVisionHandler();
        handler.Reply("""{"error":"\uD800","violence":true,"confidence":0.9}""");
        var service = CreateService(handler);

        var result = await service.ConfirmAsync(set, new[] { review }, "m", Endpoint, "k", default);

        Assert.Equal(1, result.Confirmed);
        Assert.Equal(0, result.Dropped);
        Assert.Equal(0, result.Unverified);
        Assert.Equal(0, result.WindowsAnalyzed);
        Assert.Equal("scene", review.Label);
        Assert.Equal("skip", review.RecommendedAction);
        Assert.Same(review, Assert.Single(result.Entries));
    }

    /// <summary>
    /// A malformed-Unicode failure in one reply must not discard trusted
    /// evidence carried by another reply's valid verdict.
    /// </summary>
    [Fact]
    public async Task Confirm_MalformedUnicodeReply_DoesNotEraseEvidenceFromOtherReplies()
    {
        var set = VisionSheetFixture.CreateSet(_root, sheetsOnDisk: 1);
        var first = VisionSheetFixture.Entry(0, 8000, "sexNudity", "[REVIEW] scene a");
        var second = VisionSheetFixture.Entry(70000, 78000, "sexNudity", "[REVIEW] scene b");
        var handler = new FakeVisionHandler();
        handler.Reply("""{"error":"\uD800","violence":true,"confidence":0.9}""");
        handler.Reply("""{"nudity":false,"sexual":false,"violence":false,"confidence":0.9}""");
        var service = CreateService(handler);

        var result = await service.ConfirmAsync(set, new[] { first, second }, "m", Endpoint, "k", default);

        Assert.Equal(1, result.Confirmed);
        Assert.Equal(1, result.Dropped);
        Assert.Equal(0, result.Unverified);
        Assert.Equal(1, result.WindowsAnalyzed);
    }

    /// <summary>
    /// Valid Unicode escapes (including a surrogate pair) still count as a
    /// recognizable verdict — only malformed-Unicode decoding fails closed.
    /// </summary>
    [Fact]
    public async Task Confirm_ValidUnicodeInIgnoredField_CountsAsAnalyzedWindow()
    {
        var set = VisionSheetFixture.CreateSet(_root, sheetsOnDisk: 1);
        var review = VisionSheetFixture.Entry(0, 8000, "sexNudity", "[REVIEW] scene");
        var handler = new FakeVisionHandler();
        handler.Reply("""{"caf\u00e9 \uD83D\uDE00":1,"violence":true,"confidence":0.9}""");
        var service = CreateService(handler);

        var result = await service.ConfirmAsync(set, new[] { review }, "m", Endpoint, "k", default);

        Assert.Equal(1, result.Confirmed);
        Assert.Equal(1, result.WindowsAnalyzed);
    }

    [Theory]
    [InlineData("{\"error\":\"\\uD800\",\"violence\":true,\"confidence\":0.9}")]
    [InlineData("{\"\\uD800\":1,\"violence\":true,\"confidence\":0.9}")]
    [InlineData("{\"note\":\"\\uD800\",\"violence\":true,\"confidence\":0.9}")]
    [InlineData("{error: \"\\uD800\", violence: true, confidence: 0.9}")]
    public void HasRecognizableVerdict_MalformedUnicode_FailsClosedWithoutThrowing(string reply)
    {
        Assert.False(VisionConfirmService.HasRecognizableVerdict(reply));
    }

    [Theory]
    [InlineData("{\"caf\\u00e9 \\uD83D\\uDE00\":1,\"violence\":true,\"confidence\":0.9}")]
    [InlineData("{\"note\":\"caf\\u00e9 \\uD83D\\uDE00\",\"violence\":false,\"confidence\":0.9}")]
    public void HasRecognizableVerdict_ValidUnicode_CountsAsRecognizable(string reply)
    {
        Assert.True(VisionConfirmService.HasRecognizableVerdict(reply));
    }

    [Theory]
    [InlineData("""{violence: true, confidence: 0.9, "\u0065rror": "image unavailable"}""")]
    [InlineData("""{violence: true, confidence: 0.9, "\u0065rrors": ["image unavailable"]}""")]
    public void HasRecognizableVerdict_MalformedWrapperEscapedErrorName_IsNotRecognizable(string reply)
    {
        Assert.False(VisionConfirmService.HasRecognizableVerdict(reply));
    }

    [Theory]
    [InlineData("""{violence: true, confidence: 0.9, error: null}""")]
    [InlineData("""{violence: true, confidence: 0.9, "\u0065rror": null}""")]
    [InlineData("""{violence: true, confidence: 0.9, errors: []}""")]
    public void HasRecognizableVerdict_MalformedWrapperWithoutMeaningfulError_IsRecognizable(string reply)
    {
        Assert.True(VisionConfirmService.HasRecognizableVerdict(reply));
    }

    [Fact]
    public void HasRecognizableVerdict_MalformedWrapperMalformedUnicodeName_FailsClosedWithoutThrowing()
    {
        Assert.False(VisionConfirmService.HasRecognizableVerdict(
            """{violence: true, confidence: 0.9, "\uD800": 1}"""));
    }

    [Fact]
    public async Task Confirm_BoundaryConfidence_ExactlyPointSix_ConfirmsAndDrops()
    {
        var set = VisionSheetFixture.CreateSet(_root, 8, 8, 4000, 128, sheetsOnDisk: 2);
        var confirmMe = VisionSheetFixture.Entry(0, 8000, "sexNudity", "[REVIEW] intimate scene");
        var dropMe = VisionSheetFixture.Entry(70000, 78000, "violence", "[REVIEW] suspected fight");
        var handler = new FakeVisionHandler();
        handler.Reply("""{"nudity": true, "sexual": false, "violence": false, "confidence": 0.6}""");
        handler.Reply("""{"nudity": false, "sexual": false, "violence": false, "confidence": 0.6}""");
        var service = CreateService(handler);

        var result = await service.ConfirmAsync(set, new[] { confirmMe, dropMe }, "m", Endpoint, "k", default);

        // 0.6 satisfies >= 0.6 in BOTH directions: confirm with content, drop without.
        Assert.Equal(1, result.Confirmed);
        Assert.Equal(1, result.Dropped);
        Assert.Equal(0, result.Unverified);
        Assert.Equal("intimate scene", confirmMe.Label);
        Assert.Equal("skip", confirmMe.RecommendedAction);
        Assert.Same(confirmMe, Assert.Single(result.Entries));
    }

    [Fact]
    public async Task Confirm_NonVisualCategoriesAndUnflaggedEntries_Ignored()
    {
        var set = VisionSheetFixture.CreateSet(_root, sheetsOnDisk: 1);
        var entries = new[]
        {
            VisionSheetFixture.Entry(0, 8000, "language", "[REVIEW] strong word", "mute"),
            VisionSheetFixture.Entry(10000, 18000, "substances", "[REVIEW] bottle"),
            VisionSheetFixture.Entry(20000, 28000, "sexNudity", "confirmed earlier"), // no [REVIEW] flag
        };
        var handler = new FakeVisionHandler();
        var service = CreateService(handler);

        var result = await service.ConfirmAsync(set, entries, "m", Endpoint, "k", default);

        Assert.Equal(0, handler.CallCount); // no vision calls at all
        Assert.Equal(0, result.Confirmed);
        Assert.Equal(0, result.Dropped);
        Assert.Equal(0, result.Unverified);
        Assert.Equal(3, result.Entries.Count);
        Assert.Equal("[REVIEW] strong word", entries[0].Label);
        Assert.Equal("[REVIEW] bottle", entries[1].Label);
        Assert.Equal("confirmed earlier", entries[2].Label);
    }

    [Fact]
    public async Task Confirm_GroupsWindowsWithinSixtySeconds_IntoSingleVisionCall()
    {
        var set = VisionSheetFixture.CreateSet(_root, sheetsOnDisk: 1);
        var first = VisionSheetFixture.Entry(0, 10000, "sexNudity", "[REVIEW] scene a");
        var second = VisionSheetFixture.Entry(40000, 50000, "sexNudity", "[REVIEW] scene b"); // gap 30 s
        var handler = new FakeVisionHandler();
        handler.Reply("""{"nudity": false, "sexual": false, "violence": false, "confidence": 0.9}""");
        var service = CreateService(handler);

        var result = await service.ConfirmAsync(set, new[] { first, second }, "m", Endpoint, "k", default);

        Assert.Equal(1, handler.CallCount); // one shared call for the group
        Assert.Equal(2, result.Dropped);
        Assert.Empty(result.Entries);
    }

    [Fact]
    public async Task Confirm_GapOfSixtySecondsOrMore_SplitsGroups()
    {
        var set = VisionSheetFixture.CreateSet(_root, sheetsOnDisk: 1);

        // gap = 70000 - 10000 = 60000 → NOT < 60000 → separate groups → 2 calls
        var handler = new FakeVisionHandler();
        handler.Reply("""{"nudity": false, "sexual": false, "violence": false, "confidence": 0.9}""");
        handler.Reply("""{"nudity": false, "sexual": false, "violence": false, "confidence": 0.9}""");
        var service = CreateService(handler);
        var far = VisionSheetFixture.Entry(70000, 80000, "sexNudity", "[REVIEW] b");
        var near = VisionSheetFixture.Entry(0, 10000, "sexNudity", "[REVIEW] a");
        await service.ConfirmAsync(set, new[] { near, far }, "m", Endpoint, "k", default);
        Assert.Equal(2, handler.CallCount);

        // gap = 59999 → merged into one call
        var handler2 = new FakeVisionHandler();
        handler2.Reply("""{"nudity": false, "sexual": false, "violence": false, "confidence": 0.9}""");
        var service2 = CreateService(handler2);
        var justInside = VisionSheetFixture.Entry(69999, 74999, "sexNudity", "[REVIEW] b");
        var first = VisionSheetFixture.Entry(0, 10000, "sexNudity", "[REVIEW] a");
        var result2 = await service2.ConfirmAsync(set, new[] { first, justInside }, "m", Endpoint, "k", default);
        Assert.Equal(1, handler2.CallCount);
        Assert.Equal(2, result2.Dropped);
    }

    [Fact]
    public async Task Confirm_ThinkBlockStripped_BeforeVerdictParse()
    {
        var set = VisionSheetFixture.CreateSet(_root, sheetsOnDisk: 1);
        var review = VisionSheetFixture.Entry(0, 8000, "sexNudity", "[REVIEW] scene");
        var handler = new FakeVisionHandler();
        // The think block contains its own JSON object with a confident true;
        // without stripping, the greedy {...} span would swallow it and the
        // entry would be (wrongly) confirmed instead of dropped.
        handler.Reply("""
            <think>{"nudity": true, "confidence": 0.99} let me reason about skin tones</think>
            {"nudity": false, "sexual": false, "violence": false, "confidence": 0.95}
            """);
        var service = CreateService(handler);

        var result = await service.ConfirmAsync(set, new[] { review }, "m", Endpoint, "k", default);

        Assert.Equal(1, result.Dropped);
        Assert.Equal(0, result.Confirmed);
    }

    [Fact]
    public async Task Confirm_MalformedVerdictJson_LenientFieldFallback()
    {
        var set = VisionSheetFixture.CreateSet(_root, sheetsOnDisk: 1);
        var review = VisionSheetFixture.Entry(0, 8000, "sexNudity", "[REVIEW] scene");
        var handler = new FakeVisionHandler();
        // Unquoted keys (invalid JSON): the {...} span parses fine as a span,
        // JSON parsing fails, and the per-field regex fallback still extracts
        // the verdict.
        handler.Reply("""Verdict: {nudity: true, sexual: false, violence: false, confidence: 0.9, reason: "bare skin"}""");
        var service = CreateService(handler);

        var result = await service.ConfirmAsync(set, new[] { review }, "m", Endpoint, "k", default);

        Assert.Equal(1, result.Confirmed);
        Assert.Equal("scene", review.Label);
        Assert.Equal("skip", review.RecommendedAction);
    }

    [Fact]
    public async Task Confirm_MissingSheetFiles_UnverifiedNeverThrows()
    {
        var set = VisionSheetFixture.CreateSet(_root, sheetsOnDisk: 0);
        var review = VisionSheetFixture.Entry(0, 8000, "sexNudity", "[REVIEW] scene");
        var handler = new FakeVisionHandler();
        var service = CreateService(handler);

        var result = await service.ConfirmAsync(set, new[] { review }, "m", Endpoint, "k", default);

        Assert.Equal(0, handler.CallCount);
        Assert.Equal(0, result.Confirmed);
        Assert.Equal(0, result.Dropped);
        Assert.Equal(1, result.Unverified);
        Assert.Equal("[REVIEW] scene", review.Label);
        Assert.Same(review, Assert.Single(result.Entries));
    }

    [Fact]
    public async Task Confirm_ChatFailure_UnverifiedNeverThrows()
    {
        var set = VisionSheetFixture.CreateSet(_root, sheetsOnDisk: 1);
        var review = VisionSheetFixture.Entry(0, 8000, "violence", "[REVIEW] scene");
        var handler = new FakeVisionHandler();
        handler.ReplyError(System.Net.HttpStatusCode.InternalServerError, "boom");
        var service = CreateService(handler);

        var result = await service.ConfirmAsync(set, new[] { review }, "m", Endpoint, "k", default);

        Assert.Equal(1, handler.CallCount);
        Assert.Equal(1, result.Unverified);
        Assert.Equal(0, result.Confirmed);
        Assert.Equal(0, result.Dropped);
        Assert.Equal("[REVIEW] scene", review.Label);
    }

    [Fact]
    public async Task Confirm_SendsVisionSystemPrompt_ImagesAndCapsThreeSheets()
    {
        // 320 thumbnails on an 8x8 grid → 5 sheets on disk; the window spans
        // them all, but at most 3 sheets may be sent (TS cap).
        var set = VisionSheetFixture.CreateSet(_root, 8, 8, 4000, 320, sheetsOnDisk: 5);
        var review = VisionSheetFixture.Entry(0, 1_280_000, "sexNudity", "[REVIEW] whole movie");
        var handler = new FakeVisionHandler();
        handler.Reply("""{"nudity": true, "sexual": false, "violence": false, "confidence": 0.9}""");
        var service = CreateService(handler);

        await service.ConfirmAsync(set, new[] { review }, "m", Endpoint, "k", default);

        Assert.Equal(1, handler.CallCount);
        var body = handler.LastBody;
        Assert.Contains("\"max_tokens\":2000", body);
        Assert.Contains("You classify movie frames for a family content filter.", body);
        Assert.Contains("For the frame(s) provided, decide whether they visibly contain", body);
        Assert.Contains("These are seek-bar thumbnail grid(s) from a movie.", body);
        Assert.Contains("They are consecutive sections of the film.", body);
        Assert.Contains("Look across all tiles.", body);
        Assert.Equal(3, CountOccurrences(body, "\"type\":\"image_url\""));
        Assert.Contains("data:image/jpeg;base64,", body);
    }

    [Fact]
    public async Task Confirm_NoReviewEntries_ReturnsInputUnchanged()
    {
        var set = VisionSheetFixture.CreateSet(_root, sheetsOnDisk: 1);
        var entry = VisionSheetFixture.Entry(0, 8000, "sexNudity", "plain label");
        var handler = new FakeVisionHandler();
        var service = CreateService(handler);

        var result = await service.ConfirmAsync(set, new[] { entry }, "m", Endpoint, "k", default);

        Assert.Equal(0, handler.CallCount);
        Assert.Equal(0, result.Confirmed);
        Assert.Equal(0, result.Dropped);
        Assert.Equal(0, result.Unverified);
        Assert.Equal(0, result.WindowsAnalyzed);
        Assert.Same(entry, Assert.Single(result.Entries));
    }

    [Fact]
    public async Task Confirm_DegenerateSet_AllGroupsUnverified()
    {
        var set = new TrickplaySheetSet("x", "x", 0, 8, 4000, 64, new[] { "0.jpg" });
        var review = VisionSheetFixture.Entry(0, 8000, "sexNudity", "[REVIEW] scene");
        var handler = new FakeVisionHandler();
        var service = CreateService(handler);

        var result = await service.ConfirmAsync(set, new[] { review }, "m", Endpoint, "k", default);

        Assert.Equal(0, handler.CallCount);
        Assert.Equal(1, result.Unverified);
        Assert.Same(review, Assert.Single(result.Entries));
    }
}
