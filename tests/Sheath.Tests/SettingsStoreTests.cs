using System.Text.Json;
using Sheath.Core;

namespace Sheath.Tests;

public sealed class SettingsStoreTests : IDisposable
{
    private readonly SheathPaths _paths;
    private readonly string _tempRoot;

    public SettingsStoreTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sheath-settings-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _paths = new SheathPaths(
            dataRoot: Path.Combine(_tempRoot, "data"),
            configRoot: Path.Combine(_tempRoot, "config"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, true);
        }
    }

    [Fact]
    public async Task LoadAsync_WhenFileDoesNotExist_ReturnsDefaults()
    {
        var store = new SettingsStore(_paths);

        SheathSettingsDto settings = await store.LoadAsync(TestContext.Current.CancellationToken);

        Assert.Equal(SheathJsonContext.SupportedSchemaVersion, settings.SchemaVersion);
        Assert.Null(settings.GitHubMirrorUrl);
        Assert.False(settings.PreferSystemCore);
        Assert.Equal(SheathSettingsDto.DefaultMaxKeepVersions, settings.MaxKeepVersions);
        Assert.Equal(5, new SheathSettingsDto().MaxKeepVersions);
    }

    [Fact]
    public async Task SetPreferSystemCoreAsync_PersistsAndPreservesManualMirror()
    {
        Directory.CreateDirectory(_paths.ConfigRoot);
        await File.WriteAllTextAsync(
            _paths.SettingsFilePath,
            """
            {
              "schema_version": 1,
              "github_mirror_url": "https://mirror.example/"
            }
            """,
            TestContext.Current.CancellationToken);

        var store = new SettingsStore(_paths);
        await store.SetPreferSystemCoreAsync(true, ct: TestContext.Current.CancellationToken);

        SheathSettingsDto loaded = await store.LoadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, loaded.SchemaVersion);
        Assert.True(loaded.PreferSystemCore);
        Assert.Equal("https://mirror.example/", loaded.GitHubMirrorUrl);

        string rawJson = await File.ReadAllTextAsync(
            _paths.SettingsFilePath,
            TestContext.Current.CancellationToken);
        using JsonDocument doc = JsonDocument.Parse(rawJson);
        Assert.Equal(1, doc.RootElement.GetProperty("schema_version").GetInt32());
        Assert.True(doc.RootElement.GetProperty("prefer_system_core").GetBoolean());
        Assert.Equal(5, doc.RootElement.GetProperty("max_keep_versions").GetInt32());
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"schema_version": 0}""")]
    [InlineData("""{"schema_version": 2}""")]
    [InlineData("""{"schema_version": 1, "max_keep_versions": -1}""")]
    [InlineData("""{"schema_version": 1, "max_keep_versions": -5}""")]
    public async Task LoadAsync_InvalidSchemaVersionNullOrNegativeMaxKeep_ThrowsInvalidDataException(string json)
    {
        Directory.CreateDirectory(_paths.ConfigRoot);
        await File.WriteAllTextAsync(
            _paths.SettingsFilePath,
            json,
            TestContext.Current.CancellationToken);

        var store = new SettingsStore(_paths);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.LoadAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task LoadAsync_PartialAndCustomMaxKeepVersions_ParsesExpectedValues()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_paths.ConfigRoot);
        await File.WriteAllTextAsync(
            _paths.SettingsFilePath,
            """
            {
              "schema_version": 1,
              "prefer_system_core": true
            }
            """,
            ct);

        var store = new SettingsStore(_paths);
        SheathSettingsDto loaded = await store.LoadAsync(ct);

        Assert.True(loaded.PreferSystemCore);
        Assert.Equal(5, loaded.MaxKeepVersions);

        await File.WriteAllTextAsync(
            _paths.SettingsFilePath,
            """
            {
              "schema_version": 1,
              "max_keep_versions": 0
            }
            """,
            ct);

        SheathSettingsDto zeroKeep = await store.LoadAsync(ct);
        Assert.False(zeroKeep.PreferSystemCore);
        Assert.Equal(0, zeroKeep.MaxKeepVersions);
    }

    [Fact]
    public async Task LoadAsync_DuplicateJsonProperty_ThrowsJsonException()
    {
        Directory.CreateDirectory(_paths.ConfigRoot);
        await File.WriteAllTextAsync(
            _paths.SettingsFilePath,
            """
            {
              "schema_version": 1,
              "prefer_system_core": true,
              "prefer_system_core": false
            }
            """,
            TestContext.Current.CancellationToken);

        var store = new SettingsStore(_paths);
        await Assert.ThrowsAsync<JsonException>(() =>
            store.LoadAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ResolveEffectiveMirrorUrl_RespectsCliOverSettingsAndNoMirror()
    {
        var settings = new SheathSettingsDto
        {
            GitHubMirrorUrl = "https://persisted.example"
        };

        Assert.Equal(
            "https://persisted.example/",
            SettingsStore.ResolveEffectiveMirrorUrl(null, noMirror: false, settings));

        Assert.Equal(
            "https://cli.example/",
            SettingsStore.ResolveEffectiveMirrorUrl("https://cli.example", noMirror: false, settings));

        Assert.Null(
            SettingsStore.ResolveEffectiveMirrorUrl(null, noMirror: true, settings));

        Assert.Throws<ArgumentException>(() =>
            SettingsStore.ResolveEffectiveMirrorUrl("https://cli.example", noMirror: true, settings));
    }

    [Theory]
    [InlineData("https://mirror.example", "https://mirror.example/")]
    [InlineData("https://mirror.example/", "https://mirror.example/")]
    [InlineData("https://mirror.example/fetch?u={url}", "https://mirror.example/fetch?u={url}")]
    public void ValidateAndNormalizeMirrorUrl_AcceptsValidUrls(string raw, string expected)
    {
        Assert.Equal(expected, SettingsStore.ValidateAndNormalizeMirrorUrl(raw));
    }

    [Theory]
    [InlineData("")]
    [InlineData("ftp://mirror.example/")]
    [InlineData("https:///no-host")]
    [InlineData("not-a-url")]
    public void ValidateAndNormalizeMirrorUrl_RejectsInvalidUrls(string raw)
    {
        Assert.Throws<ArgumentException>(() => SettingsStore.ValidateAndNormalizeMirrorUrl(raw));
    }

    [Fact]
    public void RewriteGitHubDownloadUrl_OnlyRewritesGitHubCom()
    {
        string releaseAsset = "https://github.com/SagerNet/sing-box/releases/download/v1.14.0/sing-box.tar.gz";
        string apiUrl = "https://api.github.com/repos/SagerNet/sing-box/releases/latest";

        Assert.Equal(
            $"https://mirror.example/{releaseAsset}",
            SettingsStore.RewriteGitHubDownloadUrl(releaseAsset, "https://mirror.example/"));

        Assert.Equal(
            apiUrl,
            SettingsStore.RewriteGitHubDownloadUrl(apiUrl, "https://mirror.example/"));
    }
}