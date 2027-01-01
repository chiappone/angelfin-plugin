using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using AngelFin.Plugin.Telemetry;

namespace AngelFin.Plugin.Tests.Telemetry;

/// <summary>
/// PLG-073 installation identity: random UUID persisted under
/// &lt;DataPath&gt;/angelfin/installation-id.json with restricted permissions,
/// stable across loads, corrupt files regenerated, and fail-open (null id) when
/// the location is unusable.
/// </summary>
public sealed class InstallationIdentityTests : IDisposable
{
    private readonly string _tempDir;

    public InstallationIdentityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "angelfin-telemetry-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private string IdentityPath => Path.Combine(_tempDir, "angelfin", "installation-id.json");

    [Fact]
    public void LoadOrCreate_CreatesRandomUuid_AtExpectedPath()
    {
        var identity = InstallationIdentity.LoadOrCreate(_tempDir);

        Assert.True(identity.IsAvailable);
        Assert.NotNull(identity.Id);
        Assert.Matches(new Regex("^[A-Za-z0-9_-]{8,64}$"), identity.Id!);
        Assert.Equal(IdentityPath, identity.FilePath);
        Assert.True(File.Exists(IdentityPath));
        Assert.Contains("\"installationId\"", File.ReadAllText(IdentityPath));
    }

    [Fact]
    public void LoadOrCreate_SecondLoad_ReusesSameId()
    {
        var first = InstallationIdentity.LoadOrCreate(_tempDir);
        var second = InstallationIdentity.LoadOrCreate(_tempDir);

        Assert.NotNull(first.Id);
        Assert.Equal(first.Id, second.Id);
    }

    [Fact]
    public void LoadOrCreate_DistinctDirectories_GetDistinctIds()
    {
        var other = Path.Combine(_tempDir, "other-install");
        Directory.CreateDirectory(other);

        var first = InstallationIdentity.LoadOrCreate(_tempDir);
        var second = InstallationIdentity.LoadOrCreate(other);

        Assert.NotNull(first.Id);
        Assert.NotNull(second.Id);
        Assert.NotEqual(first.Id, second.Id);
    }

    [Fact]
    public void LoadOrCreate_CorruptFile_RegeneratesValidIdentity()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(IdentityPath)!);
        File.WriteAllText(IdentityPath, "not-json-at-all");

        var identity = InstallationIdentity.LoadOrCreate(_tempDir);

        Assert.True(identity.IsAvailable);
        Assert.Matches(new Regex("^[A-Za-z0-9_-]{8,64}$"), identity.Id!);
    }

    [Fact]
    public void LoadOrCreate_InvalidStoredId_Regenerates()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(IdentityPath)!);
        File.WriteAllText(IdentityPath, "{\"installationId\":\"bad id!\"}");

        var identity = InstallationIdentity.LoadOrCreate(_tempDir);

        Assert.True(identity.IsAvailable);
        Assert.Matches(new Regex("^[A-Za-z0-9_-]{8,64}$"), identity.Id!);
        Assert.NotEqual("bad id!", identity.Id);
    }

    [Fact]
    public void LoadOrCreate_UnusableDataDirectory_FailsOpenWithNullId()
    {
        // A regular file where the data directory should be makes
        // Directory.CreateDirectory fail with IOException — fail-open.
        var blocked = Path.Combine(_tempDir, "blocked");
        File.WriteAllText(blocked, "file not directory");

        var identity = InstallationIdentity.LoadOrCreate(blocked);

        Assert.False(identity.IsAvailable);
        Assert.Null(identity.Id);
    }

    [Fact]
    public void LoadOrCreate_UnwritableDirectory_FailsOpenWithNullId()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return; // Unix permission semantics only.
        }

        var directory = Path.Combine(_tempDir, "angelfin");
        Directory.CreateDirectory(directory);
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        try
        {
            // Only meaningful when the test process is not root (root ignores modes).
            if (Environment.UserName == "root")
            {
                return;
            }

            var identity = InstallationIdentity.LoadOrCreate(_tempDir);
            Assert.False(identity.IsAvailable);
        }
        finally
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void LoadOrCreate_RestrictsFilePermissions_OnUnix()
    {
        var identity = InstallationIdentity.LoadOrCreate(_tempDir);
        Assert.NotNull(identity.Id);

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return;
        }

        var mode = File.GetUnixFileMode(IdentityPath);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
    }
}
