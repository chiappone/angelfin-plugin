using AngelFin.Plugin.Registry;
using AngelFin.Plugin.Security;
using AngelFin.Plugin.Tests.Registry;

namespace AngelFin.Plugin.Tests.Security;

public sealed class DeviceTokenStoreTests : IDisposable
{
    private readonly string _dataDir;

    public DeviceTokenStoreTests()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), "angelfin-token-tests", Guid.NewGuid().ToString("N"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public void Roundtrip_SaveAndLoad_PreservesTokenAndScope()
    {
        var store = new DeviceTokenStore(_dataDir);
        var original = new DeviceToken
        {
            Token = "devtok_abc123",
            Scope = TokenScope.Publish,
            CreatedAtUtc = new DateTimeOffset(2026, 11, 29, 0, 0, 0, TimeSpan.Zero)
        };

        store.Save(original);
        var loaded = store.Load();

        Assert.NotNull(loaded);
        Assert.Equal("devtok_abc123", loaded.Token);
        Assert.Equal(TokenScope.Publish, loaded.Scope);
        Assert.Equal(DeviceTokenState.Valid, loaded.State);
        Assert.Equal(original.CreatedAtUtc, loaded.CreatedAtUtc);
    }

    [Fact]
    public void Load_MissingFile_ReturnsNull()
    {
        Assert.Null(new DeviceTokenStore(_dataDir).Load());
    }

    [Fact]
    public void Load_CorruptFile_ReturnsNullAndWarns()
    {
        Directory.CreateDirectory(_dataDir);
        File.WriteAllText(Path.Combine(_dataDir, "device-token.json"), "{ broken json");
        string? warning = null;

        var loaded = new DeviceTokenStore(_dataDir, log: message => warning = message).Load();

        Assert.Null(loaded);
        Assert.NotNull(warning);
        Assert.Contains("unreadable", warning!, StringComparison.Ordinal);
    }

    [Fact]
    public void Save_UsesRestrictedPermissions_OnUnix()
    {
        if (!OperatingSystem.IsWindows())
        {
            var store = new DeviceTokenStore(_dataDir);
            store.Save(new DeviceToken { Token = "t" });

            var mode = File.GetUnixFileMode(store.TokenFilePath);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
        }
    }

    [Fact]
    public void Clear_RemovesTokenFile()
    {
        var store = new DeviceTokenStore(_dataDir);
        store.Save(new DeviceToken { Token = "t" });
        store.Clear();
        Assert.Null(store.Load());
    }

    [Fact]
    public void Revocation_401Response_MarksTokenInvalid()
    {
        var token = new DeviceToken { Token = "revoked-token", Scope = TokenScope.Read };
        Assert.Equal(DeviceTokenState.Valid, token.State);

        var invalid = DeviceTokenRevocation.MarkInvalid(token);

        Assert.Equal(DeviceTokenState.Invalid, invalid.State);
        Assert.Equal(DeviceTokenState.Valid, token.State); // original untouched (record copy)
    }

    [Fact]
    public void InvalidToken_IsNeverRetried_ScopeGateRejectsEvenReads()
    {
        var invalid = DeviceTokenRevocation.MarkInvalid(new DeviceToken { Token = "t", Scope = TokenScope.Publish });

        Assert.Throws<DeviceTokenUnauthorizedException>(() => ScopeGate.Require(invalid, TokenScope.Read));
        Assert.Throws<DeviceTokenUnauthorizedException>(() => ScopeGate.Require(invalid, TokenScope.Publish));
    }

    [Fact]
    public void ScopeGating_ReadOnlyTokenCannotPublish()
    {
        var readOnly = new DeviceToken { Token = "read-only", Scope = TokenScope.Read };

        // Read operations fine (and anonymous reads allowed per spec §8).
        ScopeGate.Require(readOnly, TokenScope.Read);
        ScopeGate.Require(null, TokenScope.Read);

        // Publish-scoped calls rejected with a read-only token.
        Assert.Throws<DeviceTokenUnauthorizedException>(() => ScopeGate.Require(readOnly, TokenScope.Publish));
        Assert.Throws<DeviceTokenUnauthorizedException>(() => ScopeGate.Require(null, TokenScope.Publish));

        // A publish token satisfies both.
        var publisher = new DeviceToken { Token = "publisher", Scope = TokenScope.Publish };
        ScopeGate.Require(publisher, TokenScope.Publish);
        ScopeGate.Require(publisher, TokenScope.Read);
    }

    [Fact]
    public void MatchService_FailClosed_InvalidTokenRejectedBeforeAnyNetworkCall()
    {
        var handler = new FakeRegistryHandler { Responder = _ => "{}" };
        var client = new JellyfinCommunityRegistryClient(new HttpClient(handler));
        var service = new RegistryMatchService(client, PrivacyMode.CommunityQueries);
        var invalid = DeviceTokenRevocation.MarkInvalid(new DeviceToken { Token = "t", Scope = TokenScope.Read });

        Assert.Throws<DeviceTokenUnauthorizedException>(
            () => service.FindMatchesAsync(
                new[] { new MatchQueryItem { ItemGuid = "g", TmdbId = "t1" } }, invalid)
                .GetAwaiter().GetResult());
        Assert.Empty(handler.Requests); // nothing was sent with the dead token
    }

    [Fact]
    public void Redaction_NoTokenSubstringInAnyLogOutput()
    {
        const string secret = "devtok_SUPERSECRET_value_42";
        var logLines = new List<string>();
        var safeLog = TokenRedactor.Wrap(logLines.Add, secret);

        // Simulate every place a token could leak: errors, requests, diagnostics.
        safeLog($"sending request with token {secret}");
        safeLog($"error: 401 for token={secret} scope=read");
        safeLog(TokenRedactor.Redact($"stored token: {secret}", secret));
        safeLog("no token involved here");

        Assert.Equal(4, logLines.Count);
        Assert.All(logLines, line => Assert.DoesNotContain(secret, line));
        Assert.Contains(TokenRedactor.Placeholder, logLines[0]);
        Assert.Contains(TokenRedactor.Placeholder, logLines[1]);
        Assert.Contains("no token involved here", logLines[3], StringComparison.Ordinal);
    }
}
