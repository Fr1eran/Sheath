using System.Text.Json;
using Sheath.Core;

namespace Sheath.Tests;

public sealed class ServiceManifestStoreTests : IDisposable
{
    private readonly SheathPaths _paths;
    private readonly ServiceManifestStore _store;
    private readonly string _tempRoot;

    public ServiceManifestStoreTests()
    {
        _tempRoot = Path.Combine(
            Path.GetTempPath(),
            $"sheath-service-manifest-test-{Guid.NewGuid():N}"
        );
        Directory.CreateDirectory(_tempRoot);
        _paths = new SheathPaths(
            dataRoot: Path.Combine(_tempRoot, "data"),
            configRoot: Path.Combine(_tempRoot, "config"),
            systemScopeLibDir: Path.Combine(_tempRoot, "system-lib"),
            systemSystemdUnitPath: Path.Combine(_tempRoot, "etc-systemd", "sheath.service"),
            systemDefaultStateDir: Path.Combine(_tempRoot, "var-lib-sheath"),
            userSystemdUnitPath: Path.Combine(_tempRoot, "user-systemd", "sheath.service"),
            systemScopeLibexecDir: Path.Combine(_tempRoot, "system-libexec")
        );
        _store = new ServiceManifestStore(_paths);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public void SheathPaths_ServicePaths_UseDefaultsAndConfigurableOverrides()
    {
        var defaultPaths = new SheathPaths();
        Assert.Equal("/usr/local/lib/sheath", defaultPaths.SystemScopeLibDir);
        Assert.Equal("/usr/local/libexec/sheath", defaultPaths.SystemScopeLibexecDir);
        Assert.Equal(
            Path.Combine("/usr/local/libexec/sheath", SheathPaths.CoreExecutableName),
            defaultPaths.SystemServiceBinaryPath
        );
        Assert.Equal(
            Path.Combine("/usr/local/lib/sheath", "service-manifest.json"),
            defaultPaths.SystemServiceManifestPath
        );
        Assert.Equal("/etc/systemd/system/sheath.service", defaultPaths.SystemSystemdUnitPath);
        Assert.Equal("/var/lib/sheath", defaultPaths.SystemDefaultStateDir);
        Assert.Equal(
            Path.Combine(defaultPaths.DataRoot, "service-manifest.json"),
            defaultPaths.UserServiceManifestPath
        );
        Assert.EndsWith(
            Path.Combine("systemd", "user", "sheath.service"),
            defaultPaths.UserSystemdUnitPath,
            StringComparison.Ordinal
        );

        Assert.Equal(
            Path.Combine(_paths.SystemScopeLibexecDir, SheathPaths.CoreExecutableName),
            _paths.SystemServiceBinaryPath
        );
        Assert.Equal(
            Path.Combine(_paths.SystemScopeLibDir, "service-manifest.json"),
            _paths.SystemServiceManifestPath
        );
        Assert.Equal(
            Path.Combine(_paths.DataRoot, "service-manifest.json"),
            _paths.UserServiceManifestPath
        );
        Assert.Equal(
            _paths.SystemServiceManifestPath,
            _paths.GetServiceManifestPath(ServiceScope.System)
        );
        Assert.Equal(
            _paths.UserServiceManifestPath,
            _paths.GetServiceManifestPath(ServiceScope.User)
        );
    }

    [Fact]
    public async Task LoadAsync_WhenManifestDoesNotExist_ReturnsNull()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        Assert.Null(await _store.LoadAsync(ServiceScope.System, ct));
        Assert.Null(await _store.LoadAsync(ServiceScope.User, ct));
    }

    [Fact]
    public async Task SaveAndLoadAsync_SystemAndUserManifests_RoundTripAtSeparatePaths()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        DateTimeOffset installedAt = new(2026, 12, 15, 8, 30, 0, TimeSpan.Zero);

        var systemManifest = new ServiceManifestDto
        {
            Scope = ServiceScope.System,
            CoreVersion = "1.14.0",
            CoreSha256 = "abc123",
            CoreBinaryPath = _paths.SystemServiceBinaryPath,
            ConfigPath = "/etc/sing-box/config.json",
            IsConfigDirectory = false,
            WorkingDirectory = _paths.SystemDefaultStateDir,
            InstalledAtUtc = installedAt,
        };

        var userManifest = new ServiceManifestDto
        {
            Scope = ServiceScope.User,
            CoreVersion = null,
            CoreSha256 = "def456",
            CoreBinaryPath = "/usr/bin/sing-box",
            ConfigPath = Path.Combine(_tempRoot, "conf.d"),
            IsConfigDirectory = true,
            WorkingDirectory = _paths.StateDir,
            InstalledAtUtc = installedAt.AddMinutes(5),
        };

        await _store.SaveAsync(systemManifest, ct);
        await _store.SaveAsync(userManifest, ct);

        Assert.True(File.Exists(_paths.SystemServiceManifestPath));
        Assert.True(File.Exists(_paths.UserServiceManifestPath));

        ServiceManifestDto? loadedSystem = await _store.LoadAsync(ServiceScope.System, ct);
        ServiceManifestDto? loadedUser = await _store.LoadAsync(ServiceScope.User, ct);

        Assert.NotNull(loadedSystem);
        Assert.Equal(1, loadedSystem.SchemaVersion);
        Assert.Equal(ServiceScope.System, loadedSystem.Scope);
        Assert.Equal("1.14.0", loadedSystem.CoreVersion);
        Assert.Equal("abc123", loadedSystem.CoreSha256);
        Assert.Equal(_paths.SystemServiceBinaryPath, loadedSystem.CoreBinaryPath);
        Assert.Equal("/etc/sing-box/config.json", loadedSystem.ConfigPath);
        Assert.False(loadedSystem.IsConfigDirectory);
        Assert.Equal(_paths.SystemDefaultStateDir, loadedSystem.WorkingDirectory);
        Assert.Equal(installedAt, loadedSystem.InstalledAtUtc);

        Assert.NotNull(loadedUser);
        Assert.Equal(1, loadedUser.SchemaVersion);
        Assert.Equal(ServiceScope.User, loadedUser.Scope);
        Assert.Null(loadedUser.CoreVersion);
        Assert.Equal("def456", loadedUser.CoreSha256);
        Assert.Equal("/usr/bin/sing-box", loadedUser.CoreBinaryPath);
        Assert.Equal(Path.Combine(_tempRoot, "conf.d"), loadedUser.ConfigPath);
        Assert.True(loadedUser.IsConfigDirectory);
        Assert.Equal(_paths.StateDir, loadedUser.WorkingDirectory);
        Assert.Equal(installedAt.AddMinutes(5), loadedUser.InstalledAtUtc);

        string systemRawJson = await File.ReadAllTextAsync(_paths.SystemServiceManifestPath, ct);
        using JsonDocument doc = JsonDocument.Parse(systemRawJson);
        Assert.Equal(1, doc.RootElement.GetProperty("schema_version").GetInt32());
        Assert.Equal("System", doc.RootElement.GetProperty("scope").GetString());
        Assert.Equal("1.14.0", doc.RootElement.GetProperty("core_version").GetString());
        Assert.Equal("abc123", doc.RootElement.GetProperty("core_sha256").GetString());
        Assert.Equal(_paths.SystemServiceBinaryPath, doc.RootElement.GetProperty("core_binary_path").GetString());
        Assert.Equal("/etc/sing-box/config.json", doc.RootElement.GetProperty("config_path").GetString());
        Assert.False(doc.RootElement.GetProperty("is_config_directory").GetBoolean());
        Assert.Equal(_paths.SystemDefaultStateDir, doc.RootElement.GetProperty("working_directory").GetString());
    }

    [Theory]
    [InlineData("null")]
    [InlineData(
        """{"schema_version": 0, "scope": "User", "core_sha256": "a", "core_binary_path": "b", "config_path": "c", "working_directory": "d"}""")]
    [InlineData(
        """{"schema_version": 2, "scope": "User", "core_sha256": "a", "core_binary_path": "b", "config_path": "c", "working_directory": "d"}""")]
    [InlineData(
        """{"schema_version": 1, "scope": "System", "core_sha256": "a", "core_binary_path": "b", "config_path": "c", "working_directory": "d"}""")]
    public async Task LoadAsync_InvalidSchemaVersionNullOrMismatchedScope_ThrowsInvalidDataException(
        string json
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Path.GetDirectoryName(_paths.UserServiceManifestPath)!);
        await File.WriteAllTextAsync(_paths.UserServiceManifestPath, json, ct);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _store.LoadAsync(ServiceScope.User, ct)
        );
    }

    [Fact]
    public async Task Delete_RemovesOnlyTargetScopeManifestAndIsIdempotent()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await _store.SaveAsync(
            new ServiceManifestDto
            {
                Scope = ServiceScope.System,
                CoreVersion = "1.14.0",
                CoreSha256 = "abc",
                CoreBinaryPath = _paths.SystemServiceBinaryPath,
                ConfigPath = "/etc/sing-box/config.json",
                WorkingDirectory = _paths.SystemDefaultStateDir,
                InstalledAtUtc = DateTimeOffset.UtcNow,
            },
            ct
        );
        await _store.SaveAsync(
            new ServiceManifestDto
            {
                Scope = ServiceScope.User,
                CoreVersion = "1.14.1",
                CoreSha256 = "def",
                CoreBinaryPath = _paths.GetCoreVersionBinaryPath("1.14.1"),
                ConfigPath = "/home/user/.config/sing-box/config.json",
                WorkingDirectory = _paths.StateDir,
                InstalledAtUtc = DateTimeOffset.UtcNow,
            },
            ct
        );

        _store.Delete(ServiceScope.System);
        _store.Delete(ServiceScope.System);

        Assert.False(File.Exists(_paths.SystemServiceManifestPath));
        Assert.Null(await _store.LoadAsync(ServiceScope.System, ct));
        Assert.True(File.Exists(_paths.UserServiceManifestPath));
        Assert.NotNull(await _store.LoadAsync(ServiceScope.User, ct));

        _store.Delete(ServiceScope.User);
        Assert.False(File.Exists(_paths.UserServiceManifestPath));
        Assert.Null(await _store.LoadAsync(ServiceScope.User, ct));
    }

    [Fact]
    public async Task UserCoreVersionHelpers_DetectReferencedVersionOnlyForUserScope()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        Assert.Null(await _store.GetUserServiceCoreVersionAsync(ct));
        Assert.False(await _store.IsCoreVersionReferencedByUserServiceAsync("1.14.0", ct));

        await _store.SaveAsync(
            new ServiceManifestDto
            {
                Scope = ServiceScope.System,
                CoreVersion = "1.14.0",
                CoreSha256 = "abc",
                CoreBinaryPath = _paths.SystemServiceBinaryPath,
                ConfigPath = "/etc/sing-box/config.json",
                WorkingDirectory = _paths.SystemDefaultStateDir,
                InstalledAtUtc = DateTimeOffset.UtcNow,
            },
            ct
        );

        Assert.Null(await _store.GetUserServiceCoreVersionAsync(ct));
        Assert.False(await _store.IsCoreVersionReferencedByUserServiceAsync("1.14.0", ct));

        await _store.SaveAsync(
            new ServiceManifestDto
            {
                Scope = ServiceScope.User,
                CoreVersion = "1.14.2",
                CoreSha256 = "def",
                CoreBinaryPath = _paths.GetCoreVersionBinaryPath("1.14.2"),
                ConfigPath = "/home/user/.config/sing-box/config.json",
                WorkingDirectory = _paths.StateDir,
                InstalledAtUtc = DateTimeOffset.UtcNow,
            },
            ct
        );

        Assert.Equal("1.14.2", await _store.GetUserServiceCoreVersionAsync(ct));
        Assert.True(await _store.IsCoreVersionReferencedByUserServiceAsync("1.14.2", ct));
        Assert.False(await _store.IsCoreVersionReferencedByUserServiceAsync("1.14.0", ct));
    }
}