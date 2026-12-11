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
        Assert.Equal(SheathPaths.DefaultCoreId, settings.DefaultCore);
        Assert.Null(settings.GitHubMirrorUrl);
        Assert.Empty(settings.Cores);
        Assert.False(SettingsStore.GetPreferSystemCore(settings));
        Assert.Equal(CoreSettingsDto.DefaultMaxKeepVersions, SettingsStore.GetMaxKeepVersions(settings));
        Assert.Equal(5, new CoreSettingsDto().MaxKeepVersions);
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
        Assert.Equal(SheathPaths.DefaultCoreId, loaded.DefaultCore);
        Assert.True(SettingsStore.GetPreferSystemCore(loaded));
        Assert.True(loaded.Cores["SING-BOX"].PreferSystemCore);
        Assert.Equal("https://mirror.example/", loaded.GitHubMirrorUrl);

        string rawJson = await File.ReadAllTextAsync(
            _paths.SettingsFilePath,
            TestContext.Current.CancellationToken);
        using JsonDocument doc = JsonDocument.Parse(rawJson);
        Assert.Equal(1, doc.RootElement.GetProperty("schema_version").GetInt32());
        Assert.Equal("sing-box", doc.RootElement.GetProperty("default_core").GetString());
        Assert.True(
            doc.RootElement
                .GetProperty("cores")
                .GetProperty("sing-box")
                .GetProperty("prefer_system_core")
                .GetBoolean());
        Assert.Equal(
            5,
            doc.RootElement
                .GetProperty("cores")
                .GetProperty("sing-box")
                .GetProperty("max_keep_versions")
                .GetInt32());
    }

    [Fact]
    public async Task SetPreferSystemCoreAsync_IsolatesPerCoreSettings()
    {
        var store = new SettingsStore(_paths);
        CancellationToken ct = TestContext.Current.CancellationToken;

        await store.SetPreferSystemCoreAsync(true, coreId: SheathPaths.DefaultCoreId, ct: ct);
        await store.SetPreferSystemCoreAsync(false, coreId: "mihomo", ct: ct);

        SheathSettingsDto loaded = await store.LoadAsync(ct);
        Assert.True(SettingsStore.GetPreferSystemCore(loaded, SheathPaths.DefaultCoreId));
        Assert.False(SettingsStore.GetPreferSystemCore(loaded, "mihomo"));
        Assert.False(SettingsStore.GetPreferSystemCore(loaded, "xray"));

        await store.SetPreferSystemCoreAsync(true, coreId: "mihomo", ct: ct);
        await store.SetPreferSystemCoreAsync(false, coreId: SheathPaths.DefaultCoreId, ct: ct);

        SheathSettingsDto updated = await store.LoadAsync(ct);
        Assert.False(SettingsStore.GetPreferSystemCore(updated, SheathPaths.DefaultCoreId));
        Assert.True(SettingsStore.GetPreferSystemCore(updated, "mihomo"));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"schema_version": 0}""")]
    [InlineData("""{"schema_version": 2}""")]
    [InlineData("""{"schema_version": 1, "cores": {"sing-box": {"max_keep_versions": -1}}}""")]
    [InlineData("""{"schema_version": 1, "cores": {"mihomo": {"max_keep_versions": -5}}}""")]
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
              "cores": {
                "sing-box": { "prefer_system_core": true },
                "mihomo": { "max_keep_versions": 0 },
                "xray": { "max_keep_versions": 2 }
              }
            }
            """,
            ct);

        var store = new SettingsStore(_paths);
        SheathSettingsDto loaded = await store.LoadAsync(ct);

        Assert.True(SettingsStore.GetPreferSystemCore(loaded, "sing-box"));
        Assert.Equal(5, SettingsStore.GetMaxKeepVersions(loaded, "sing-box"));
        Assert.Equal(0, SettingsStore.GetMaxKeepVersions(loaded, "mihomo"));
        Assert.Equal(2, SettingsStore.GetMaxKeepVersions(loaded, "xray"));
    }

    [Fact]
    public async Task EnsureCoreInitializedAsync_CreatesMissingFileOrMissingCore_WithoutOverwritingExisting()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = new SettingsStore(_paths);

        // 1. Missing settings.json -> creates file with default sing-box entry
        SheathSettingsDto created = await store.EnsureCoreInitializedAsync(ct: ct);
        Assert.True(File.Exists(_paths.SettingsFilePath));
        Assert.Equal(5, SettingsStore.GetMaxKeepVersions(created));
        Assert.False(SettingsStore.GetPreferSystemCore(created));

        using (JsonDocument doc = JsonDocument.Parse(await File.ReadAllTextAsync(_paths.SettingsFilePath, ct)))
        {
            JsonElement coreElement = doc.RootElement.GetProperty("cores").GetProperty("sing-box");
            Assert.Equal(5, coreElement.GetProperty("max_keep_versions").GetInt32());
            Assert.False(coreElement.GetProperty("prefer_system_core").GetBoolean());
        }

        // 2. Existing settings.json missing target core -> adds target core while preserving mirror & other cores
        await File.WriteAllTextAsync(
            _paths.SettingsFilePath,
            """
            {
              "schema_version": 1,
              "github_mirror_url": "https://mirror.example/",
              "cores": {
                "mihomo": { "prefer_system_core": true, "max_keep_versions": 3 }
              }
            }
            """,
            ct);

        SheathSettingsDto added = await store.EnsureCoreInitializedAsync(ct: ct);
        Assert.Equal("https://mirror.example/", added.GitHubMirrorUrl);
        Assert.Equal(5, SettingsStore.GetMaxKeepVersions(added, SheathPaths.DefaultCoreId));
        Assert.True(SettingsStore.GetPreferSystemCore(added, "mihomo"));
        Assert.Equal(3, SettingsStore.GetMaxKeepVersions(added, "mihomo"));

        // 3. Existing core entry (even partial without max_keep_versions) -> does not overwrite or rewrite file
        const string userPartialJson = """
                                       {
                                         "schema_version": 1,
                                         "github_mirror_url": "https://custom.example/",
                                         "cores": {
                                           "sing-box": { "prefer_system_core": true }
                                         }
                                       }
                                       """;
        await File.WriteAllTextAsync(_paths.SettingsFilePath, userPartialJson, ct);

        SheathSettingsDto preserved = await store.EnsureCoreInitializedAsync(ct: ct);
        Assert.Equal("https://custom.example/", preserved.GitHubMirrorUrl);
        Assert.True(SettingsStore.GetPreferSystemCore(preserved));
        Assert.Equal(5, SettingsStore.GetMaxKeepVersions(preserved));
        Assert.Equal(userPartialJson, await File.ReadAllTextAsync(_paths.SettingsFilePath, ct));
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
              "cores": {
                "sing-box": { "prefer_system_core": true },
                "sing-box": { "prefer_system_core": false }
              }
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