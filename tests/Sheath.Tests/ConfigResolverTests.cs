using Sheath.Core;
using Sheath.Orchestration;

namespace Sheath.Tests;

public sealed class ConfigResolverTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly SheathPaths _paths;
    private readonly ProfileStore _store;
    private readonly ConfigResolver _resolver;

    public ConfigResolverTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sheath-resolver-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _paths = new SheathPaths(
            dataRoot: Path.Combine(_tempRoot, "data"),
            configRoot: Path.Combine(_tempRoot, "config")
        );
        _store = new ProfileStore(_paths);
        _resolver = new ConfigResolver(_store);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Level1_RejectsMutuallyExclusiveOptions()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<ArgumentException>(() =>
            _resolver.ResolveAsync(configFilePath: "a.json", profileName: "home", ct: ct)
        );
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _resolver.ResolveAsync(configDirectoryPath: "conf.d", profileName: "home", ct: ct)
        );
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _resolver.ResolveAsync(configFilePath: "a.json", configDirectoryPath: "conf.d", ct: ct)
        );
    }

    [Fact]
    public async Task Level1_ExplicitFileAndDirectoryTakePriorityWithoutModifyingSource()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string managedSrc = await WriteSourceFileAsync("managed.json", "{\"m\":1}", ct);
        await _store.ImportLocalAsync("managed", managedSrc, ct: ct);

        string explicitFile = await WriteSourceFileAsync("custom.json", "{\"custom\":true}", ct);
        string explicitShaBefore = await CoreInspector.ComputeSha256Async(explicitFile, ct);
        string relativeFile = Path.GetRelativePath(Directory.GetCurrentDirectory(), explicitFile);

        ResolvedConfig fileResolved = await _resolver.ResolveAsync(
            configFilePath: relativeFile,
            ct: ct
        );
        Assert.Equal(Path.GetFullPath(explicitFile), fileResolved.Path);
        Assert.False(fileResolved.IsDirectory);
        Assert.False(fileResolved.IsManaged);
        Assert.Null(fileResolved.ProfileName);
        Assert.Equal(explicitShaBefore, await CoreInspector.ComputeSha256Async(explicitFile, ct));

        string confDir = Path.Combine(_tempRoot, "conf.d");
        Directory.CreateDirectory(confDir);
        ResolvedConfig dirResolved = await _resolver.ResolveAsync(
            configDirectoryPath: confDir,
            ct: ct
        );
        Assert.Equal(Path.GetFullPath(confDir), dirResolved.Path);
        Assert.True(dirResolved.IsDirectory);
        Assert.False(dirResolved.IsManaged);

        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            _resolver.ResolveAsync(configFilePath: Path.Combine(_tempRoot, "missing.json"), ct: ct)
        );
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
            _resolver.ResolveAsync(configDirectoryPath: Path.Combine(_tempRoot, "missing-dir"), ct: ct)
        );
    }

    [Fact]
    public async Task Level2_ExplicitProfileOverridesActiveProfile()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string s1 = await WriteSourceFileAsync("s1.json", "{\"one\":1}", ct);
        string s2 = await WriteSourceFileAsync("s2.json", "{\"two\":2}", ct);
        await _store.ImportLocalAsync("alpha", s1, ct: ct);
        await _store.ImportLocalAsync("beta", s2, ct: ct);

        ResolvedConfig resolved = await _resolver.ResolveAsync(profileName: "beta", ct: ct);

        Assert.Equal(_paths.GetProfileFilePath("beta.json"), resolved.Path);
        Assert.False(resolved.IsDirectory);
        Assert.True(resolved.IsManaged);
        Assert.Equal("beta", resolved.ProfileName);

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            _resolver.ResolveAsync(profileName: "missing", ct: ct)
        );
    }

    [Fact]
    public async Task Level3_ActiveProfileUsedAndErrorsDoNotFallBackToLevel4()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string s1 = await WriteSourceFileAsync("s1.json", "{\"one\":1}", ct);
        string s2 = await WriteSourceFileAsync("s2.json", "{\"two\":2}", ct);
        await _store.ImportLocalAsync("alpha", s1, ct: ct);
        await _store.ImportLocalAsync("beta", s2, ct: ct);

        ResolvedConfig active = await _resolver.ResolveAsync(ct: ct);
        Assert.Equal("alpha", active.ProfileName);

        // Missing active profile file must throw, not silently select beta
        File.Delete(_paths.GetProfileFilePath("alpha.json"));
        await Assert.ThrowsAsync<FileNotFoundException>(() => _resolver.ResolveAsync(ct: ct));

        // Dangling active_profile must throw, not silently select beta
        string manifestPath = _paths.GetProfilesManifestPath();
        await File.WriteAllTextAsync(
            manifestPath,
            """
            {
              "schema_version": 1,
              "active_profile": "ghost",
              "profiles": {
                "beta": { "file_name": "beta.json" }
              }
            }
            """,
            ct
        );
        await Assert.ThrowsAsync<InvalidDataException>(() => _resolver.ResolveAsync(ct: ct));
    }

    [Fact]
    public async Task Level4_SingleAvailableProfileAutoSelectedWithoutPersistingActive()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string s1 = await WriteSourceFileAsync("s1.json", "{\"one\":1}", ct);
        string s2 = await WriteSourceFileAsync("s2.json", "{\"two\":2}", ct);
        await _store.ImportLocalAsync("alpha", s1, ct: ct);
        await _store.ImportLocalAsync("beta", s2, ct: ct);

        // Clear active_profile by removing alpha; only beta remains
        await _store.RemoveAsync("alpha", ct);
        Assert.Null((await _store.LoadManifestAsync(ct)).ActiveProfile);

        ResolvedConfig resolved = await _resolver.ResolveAsync(ct: ct);
        Assert.Equal("beta", resolved.ProfileName);
        Assert.Equal(_paths.GetProfileFilePath("beta.json"), resolved.Path);

        // Read-only guarantee: active_profile remains null in manifest
        Assert.Null((await _store.LoadManifestAsync(ct)).ActiveProfile);
    }

    [Fact]
    public async Task Level4_IgnoresMissingFilesWhenCountingAvailableProfiles()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string s1 = await WriteSourceFileAsync("s1.json", "{\"one\":1}", ct);
        string s2 = await WriteSourceFileAsync("s2.json", "{\"two\":2}", ct);
        await _store.ImportLocalAsync("alpha", s1, ct: ct);
        await _store.ImportLocalAsync("beta", s2, ct: ct);

        // Clear active_profile cleanly, then delete alpha.json on disk so only beta is usable
        await _store.SetActiveAsync("beta", ct);
        await _store.ImportLocalAsync("gamma", s1, ct: ct);
        await _store.RemoveAsync("beta", ct); // ActiveProfile is now null; alpha and gamma remain
        File.Delete(_paths.GetProfileFilePath("alpha.json"));

        ResolvedConfig resolved = await _resolver.ResolveAsync(ct: ct);
        Assert.Equal("gamma", resolved.ProfileName);

        // Delete remaining file: zero usable profiles throws FileNotFoundException
        File.Delete(_paths.GetProfileFilePath("gamma.json"));
        await Assert.ThrowsAsync<FileNotFoundException>(() => _resolver.ResolveAsync(ct: ct));
    }

    [Fact]
    public async Task Level5_MultipleAvailableProfilesInvokeSelectorOrThrowWhenNonInteractive()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string s1 = await WriteSourceFileAsync("s1.json", "{\"one\":1}", ct);
        string s2 = await WriteSourceFileAsync("s2.json", "{\"two\":2}", ct);
        await _store.ImportLocalAsync("alpha", s1, ct: ct);
        await _store.ImportLocalAsync("beta", s2, ct: ct);
        await _store.ImportLocalAsync("gamma", s1, ct: ct);
        await _store.RemoveAsync("alpha", ct); // Clears active_profile; beta and gamma remain

        ConfigDisambiguationRequiredException ex =
            await Assert.ThrowsAsync<ConfigDisambiguationRequiredException>(() =>
                _resolver.ResolveAsync(selectProfileAsync: null, ct: ct)
            );
        Assert.Equal(2, ex.AvailableProfiles.Count);

        IReadOnlyList<ProfileStatusRecord>? offered = null;
        ResolvedConfig selected = await _resolver.ResolveAsync(
            selectProfileAsync: (choices, _) =>
            {
                offered = choices;
                return Task.FromResult(choices[1]);
            },
            ct: ct
        );

        Assert.NotNull(offered);
        Assert.Equal(["beta", "gamma"], offered.Select(static c => c.Name));
        Assert.Equal("gamma", selected.ProfileName);
        Assert.Null((await _store.LoadManifestAsync(ct)).ActiveProfile);
    }

    [Fact]
    public async Task Level4_EmptyStoreThrowsFileNotFoundException()
    {
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            _resolver.ResolveAsync(ct: TestContext.Current.CancellationToken)
        );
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
