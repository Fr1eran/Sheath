using System.Text.Json;
using Sheath.Core;

namespace Sheath.Tests;

public sealed class ProfileStoreTests : IDisposable
{
    private readonly SheathPaths _paths;
    private readonly ProfileStore _store;
    private readonly string _tempRoot;

    public ProfileStoreTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sheath-profile-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _paths = new SheathPaths(
            dataRoot: Path.Combine(_tempRoot, "data"),
            configRoot: Path.Combine(_tempRoot, "config")
        );
        _store = new ProfileStore(_paths);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData("home")]
    [InlineData("My_Server-01.prod")]
    [InlineData("a")]
    public void ProfileName_TryValidate_AcceptsValidNames(string name)
    {
        bool valid = ProfileName.TryValidate(name, out string? error);
        Assert.True(valid);
        Assert.Null(error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".hidden")]
    [InlineData("-flag")]
    [InlineData("foo.")]
    [InlineData("profiles")]
    [InlineData("Profiles")]
    [InlineData("con")]
    [InlineData("NUL")]
    [InlineData("com1")]
    [InlineData("LPT9")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("hello world")]
    [InlineData("name$1")]
    public void ProfileName_TryValidate_RejectsInvalidAndReservedNames(string? name)
    {
        bool valid = ProfileName.TryValidate(name, out string? error);
        Assert.False(valid);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void ProfileName_TryValidate_RejectsOverMaxLength()
    {
        string maxValid = new('a', ProfileName.MaxLength);
        string tooLong = new('a', ProfileName.MaxLength + 1);

        Assert.True(ProfileName.TryValidate(maxValid, out _));
        Assert.False(ProfileName.TryValidate(tooLong, out _));
    }

    [Theory]
    [InlineData("config.json", ".json")]
    [InlineData("config.JSONC", ".jsonc")]
    [InlineData("config", ".json")]
    [InlineData(".jsonc", ".jsonc")]
    public void ProfileName_NormalizeExtension_HandlesJsonAndJsonc(string input, string expected)
    {
        Assert.Equal(expected, ProfileName.NormalizeExtension(input));
    }

    [Fact]
    public void ProfileName_NormalizeExtension_RejectsUnsupportedExtension()
    {
        Assert.Throws<ArgumentException>(() => ProfileName.NormalizeExtension("clash.yaml"));
    }

    [Theory]
    [InlineData("./my config (v2).json", "my-config-v2")]
    [InlineData("./.hidden.json", "hidden")]
    [InlineData("./foo..json", "foo")]
    [InlineData("./profiles.json", null)]
    [InlineData("./con.json", null)]
    [InlineData("./---.json", null)]
    public void ProfileName_DeriveFromLocalPath_SanitizesOrReturnsNull(
        string path,
        string? expected
    )
    {
        Assert.Equal(expected, ProfileName.DeriveFromLocalPath(path));
    }

    [Theory]
    [InlineData("https://sub.example.com/alice.json?token=secret", "alice")]
    [InlineData("https://sub.example.com/", "sub.example.com")]
    [InlineData("https://sub.example.com/profiles.json", "sub.example.com")]
    public void ProfileName_DeriveFromUrl_DerivesExpectedName(string url, string expected)
    {
        Assert.Equal(expected, ProfileName.DeriveFromUrl(new Uri(url)));
    }

    [Theory]
    [InlineData("../escape.json")]
    [InlineData("sub/config.json")]
    [InlineData("sub\\config.json")]
    [InlineData(".")]
    [InlineData("..")]
    public void SheathPaths_GetProfileFilePath_RejectsEscapingNames(string fileName)
    {
        Assert.Throws<ArgumentException>(() => _paths.GetProfileFilePath(fileName));
    }

    [Fact]
    public async Task LoadManifestAsync_WhenMissing_ReturnsDefaultSchemaVersion1()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ProfilesManifestDto manifest = await _store.LoadManifestAsync(ct);

        Assert.Equal(SheathJsonContext.SupportedSchemaVersion, manifest.SchemaVersion);
        Assert.Null(manifest.ActiveProfile);
        Assert.Empty(manifest.Profiles);
    }

    [Fact]
    public async Task LoadManifestAsync_RejectsDuplicateJsonPropertiesAndBadSchemaVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string manifestPath = _paths.GetProfilesManifestPath();
        Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);

        await File.WriteAllTextAsync(
            manifestPath,
            """
            {
              "schema_version": 1,
              "schema_version": 1,
              "profiles": {}
            }
            """,
            ct
        );
        await Assert.ThrowsAsync<JsonException>(() => _store.LoadManifestAsync(ct));

        await File.WriteAllTextAsync(
            manifestPath,
            """
            {
              "schema_version": 99,
              "profiles": {}
            }
            """,
            ct
        );
        await Assert.ThrowsAsync<InvalidDataException>(() => _store.LoadManifestAsync(ct));
    }

    [Fact]
    public async Task ImportLocalAsync_CopiesWithoutModifyingSource_AutoActivatesFirst_AndSetsUnixModes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string source1 = await WriteSourceFileAsync("src1.json", "{\"log\":{\"level\":\"info\"}}", ct);
        string source2 = await WriteSourceFileAsync("src2.jsonc", "// comment\n{}", ct);
        string source1ShaBefore = await CoreInspector.ComputeSha256Async(source1, ct);

        ProfileEntryDto first = await _store.ImportLocalAsync("Home", source1, ct: ct);
        ProfileEntryDto second = await _store.ImportLocalAsync("Work", source2, ct: ct);

        Assert.Equal(source1ShaBefore, await CoreInspector.ComputeSha256Async(source1, ct));
        Assert.Equal("Home.json", first.FileName);
        Assert.Null(first.Remote);

        Assert.Equal("Work.jsonc", second.FileName);

        ProfilesManifestDto manifest = await _store.LoadManifestAsync(ct);
        Assert.Equal("Home", manifest.ActiveProfile);

        string manifestJson = await File.ReadAllTextAsync(_paths.GetProfilesManifestPath(), ct);
        Assert.DoesNotContain("remote", manifestJson, StringComparison.Ordinal);

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(
                ProfileStore.ProfilesDirectoryMode,
                File.GetUnixFileMode(_paths.GetProfilesDir())
            );
            Assert.Equal(
                ProfileStore.ProfileFileMode,
                File.GetUnixFileMode(_paths.GetProfilesManifestPath())
            );
            Assert.Equal(
                ProfileStore.ProfileFileMode,
                File.GetUnixFileMode(_paths.GetProfileFilePath("Home.json"))
            );
            Assert.Equal(
                ProfileStore.ProfileFileMode,
                File.GetUnixFileMode(_paths.GetProfileFilePath("Work.jsonc"))
            );
        }
    }

    [Fact]
    public async Task ImportLocalAsync_RespectsOverwriteAndCleansSupersededExtensionOrCase()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string sourceJson = await WriteSourceFileAsync("v1.json", "{\"v\":1}", ct);
        string sourceJsonc = await WriteSourceFileAsync("v2.jsonc", "{\"v\":2}", ct);

        await _store.ImportLocalAsync("home", sourceJson, ct: ct);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _store.ImportLocalAsync("Home", sourceJsonc, overwrite: false, ct: ct)
        );

        ProfileEntryDto updated = await _store.ImportLocalAsync(
            "Home",
            sourceJsonc,
            overwrite: true,
            ct: ct
        );

        Assert.Equal("Home.jsonc", updated.FileName);
        Assert.False(File.Exists(_paths.GetProfileFilePath("home.json")));
        Assert.True(File.Exists(_paths.GetProfileFilePath("Home.jsonc")));

        ProfilesManifestDto manifest = await _store.LoadManifestAsync(ct);
        Assert.Equal("Home", manifest.ActiveProfile);
        Assert.True(manifest.Profiles.ContainsKey("Home"));
    }

    [Fact]
    public async Task SaveRemoteAsync_StoresRemoteMetadata_AndRemoveActiveClearsWithoutSwitching()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string localSource = await WriteSourceFileAsync("local.json", "{\"a\":1}", ct);
        string remoteStaging = await WriteSourceFileAsync("remote.json", "{\"b\":2}", ct);

        await _store.ImportLocalAsync("local-one", localSource, ct: ct);
        ProfileEntryDto remote = await _store.SaveRemoteAsync(
            "sub-one",
            remoteStaging,
            "https://sub.example.com/s.json?token=abc",
            ct: ct
        );

        Assert.NotNull(remote.Remote);
        Assert.Equal("https://sub.example.com/s.json?token=abc", remote.Remote.Url);

        await _store.SetActiveAsync("sub-one", ct);
        await _store.RemoveAsync("sub-one", ct);

        ProfilesManifestDto manifest = await _store.LoadManifestAsync(ct);
        Assert.Null(manifest.ActiveProfile);
        Assert.False(File.Exists(_paths.GetProfileFilePath("sub-one.json")));
        Assert.Single(manifest.Profiles);
    }

    [Fact]
    public async Task InconsistencyHandling_MissingModifiedDanglingActiveAndUntrackedFiles()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string s1 = await WriteSourceFileAsync("s1.json", "{\"one\":1}", ct);
        string s2 = await WriteSourceFileAsync("s2.json", "{\"two\":2}", ct);

        await _store.ImportLocalAsync("alpha", s1, ct: ct);
        await _store.ImportLocalAsync("beta", s2, ct: ct);

        // Untracked file must never be deleted by ProfileStore
        string untrackedPath = _paths.GetProfileFilePath("stray.json");
        await File.WriteAllTextAsync(untrackedPath, "{\"stray\":true}", ct);

        // Delete alpha on disk
        File.Delete(_paths.GetProfileFilePath("alpha.json"));

        IReadOnlyList<ProfileStatusRecord> items = await _store.ListAsync(ct);
        Assert.Equal(2, items.Count);
        Assert.Equal("alpha", items[0].Name);
        Assert.True(items[0].IsActive);
        Assert.False(items[0].Exists);

        Assert.Equal("beta", items[1].Name);
        Assert.False(items[1].IsActive);
        Assert.True(items[1].Exists);

        await Assert.ThrowsAsync<FileNotFoundException>(() => _store.GetAsync("alpha", ct));
        await Assert.ThrowsAsync<FileNotFoundException>(() => _store.ResolveActiveAsync(ct));
        await Assert.ThrowsAsync<FileNotFoundException>(() => _store.SetActiveAsync("alpha", ct));

        // Removing missing profile cleans up orphan entry cleanly
        await _store.RemoveAsync("alpha", ct);
        Assert.True(File.Exists(untrackedPath));

        // Unmanaged file on disk with matching name is blocked unless overwrite is requested
        string s3 = await WriteSourceFileAsync("s3.json", "{\"stray\":false}", ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _store.ImportLocalAsync("stray", s3, overwrite: false, ct: ct)
        );
        Assert.Equal("{\"stray\":true}", await File.ReadAllTextAsync(untrackedPath, ct));

        ProfileEntryDto adopted = await _store.ImportLocalAsync(
            "stray",
            s3,
            overwrite: true,
            ct: ct
        );
        Assert.Equal("stray.json", adopted.FileName);
        Assert.Equal("{\"stray\":false}", await File.ReadAllTextAsync(untrackedPath, ct));

        // Dangling active_profile in manifest: ListAsync tolerates it, ResolveActiveAsync throws,
        // ImportLocalAsync does not silently overwrite it, and SetActiveAsync repairs it.
        string manifestPath = _paths.GetProfilesManifestPath();
        await File.WriteAllTextAsync(
            manifestPath,
            """
            {
              "schema_version": 1,
              "active_profile": "ghost",
              "profiles": {}
            }
            """,
            ct
        );
        Assert.Empty(await _store.ListAsync(ct));
        await Assert.ThrowsAsync<InvalidDataException>(() => _store.ResolveActiveAsync(ct));

        string s4 = await WriteSourceFileAsync("s4.json", "{\"four\":4}", ct);
        await _store.ImportLocalAsync("delta", s4, ct: ct);
        ProfilesManifestDto danglingManifest = await _store.LoadManifestAsync(ct);
        Assert.Equal("ghost", danglingManifest.ActiveProfile);
        IReadOnlyList<ProfileStatusRecord> afterImport = await _store.ListAsync(ct);
        Assert.Single(afterImport);
        Assert.False(afterImport[0].IsActive);

        await _store.SetActiveAsync("delta", ct);
        ProfileStatusRecord? repaired = await _store.ResolveActiveAsync(ct);
        Assert.NotNull(repaired);
        Assert.Equal("delta", repaired.Name);
    }

    private async Task<string> WriteSourceFileAsync(
        string fileName,
        string content,
        CancellationToken ct
    )
    {
        string path = Path.Combine(_tempRoot, "sources", fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content, ct);
        return path;
    }
}