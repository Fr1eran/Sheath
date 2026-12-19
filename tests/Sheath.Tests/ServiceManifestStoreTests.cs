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
            systemScopeLibexecDir: Path.Combine(_tempRoot, "system-libexec"),
            systemConfigDir: Path.Combine(_tempRoot, "etc-sheath", "config")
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
        if (OperatingSystem.IsWindows())
        {
            string commonAppData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            string expectedRoot = Path.Combine(
                string.IsNullOrWhiteSpace(commonAppData) ? @"C:\ProgramData" : commonAppData,
                "sheath"
            );
            string expectedBin = Path.Combine(expectedRoot, "bin");

            Assert.Equal(expectedRoot, defaultPaths.SystemScopeLibDir);
            Assert.Equal(expectedBin, defaultPaths.SystemScopeLibexecDir);
            Assert.Equal(
                Path.Combine(expectedBin, SheathPaths.CoreExecutableName),
                defaultPaths.SystemServiceBinaryPath
            );
            Assert.Equal(
                Path.Combine(expectedBin, SheathPaths.HostExecutableName),
                defaultPaths.SystemServiceHostBinaryPath
            );
            Assert.Equal(
                Path.Combine(expectedRoot, "service-manifest.json"),
                defaultPaths.SystemServiceManifestPath
            );
            Assert.Equal(Path.Combine(expectedRoot, "state"), defaultPaths.SystemDefaultStateDir);
            Assert.Equal(Path.Combine(expectedRoot, "config"), defaultPaths.SystemConfigDir);
        }
        else
        {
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
            Assert.Equal("/etc/sheath/config", defaultPaths.SystemConfigDir);
        }

        Assert.Equal(
            Path.Combine(_paths.SystemScopeLibexecDir, SheathPaths.CoreExecutableName),
            _paths.SystemServiceBinaryPath
        );
        Assert.Equal(
            Path.Combine(_paths.SystemScopeLibDir, "service-manifest.json"),
            _paths.SystemServiceManifestPath
        );
        Assert.Equal(
            Path.Combine(_tempRoot, "etc-sheath", "config"),
            _paths.SystemConfigDir
        );
    }

    [Fact]
    public async Task LoadAsync_WhenManifestDoesNotExist_ReturnsNull()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        Assert.False(_store.Exists());
        Assert.Null(await _store.LoadAsync(ct));
    }

    [Fact]
    public async Task SaveAndLoadAsync_SystemManifest_RoundTrips()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        DateTimeOffset installedAt = new(2026, 12, 15, 8, 30, 0, TimeSpan.Zero);

        var systemManifest = new ServiceManifestDto
        {
            CoreVersion = "1.14.0",
            CoreSha256 = "abc123",
            CoreBinaryPath = _paths.SystemServiceBinaryPath,
            ConfigPath = "/etc/sheath/config/config.json",
            IsConfigDirectory = false,
            WorkingDirectory = _paths.SystemDefaultStateDir,
            InstalledAtUtc = installedAt,
        };

        await _store.SaveAsync(systemManifest, ct);

        Assert.True(_store.Exists());
        Assert.True(File.Exists(_paths.SystemServiceManifestPath));

        ServiceManifestDto? loadedSystem = await _store.LoadAsync(ct);

        Assert.NotNull(loadedSystem);
        Assert.Equal(1, loadedSystem.SchemaVersion);
        Assert.Equal("1.14.0", loadedSystem.CoreVersion);
        Assert.Equal("abc123", loadedSystem.CoreSha256);
        Assert.Equal(_paths.SystemServiceBinaryPath, loadedSystem.CoreBinaryPath);
        Assert.Equal("/etc/sheath/config/config.json", loadedSystem.ConfigPath);
        Assert.False(loadedSystem.IsConfigDirectory);
        Assert.Equal(_paths.SystemDefaultStateDir, loadedSystem.WorkingDirectory);
        Assert.Equal(installedAt, loadedSystem.InstalledAtUtc);

        string systemRawJson = await File.ReadAllTextAsync(_paths.SystemServiceManifestPath, ct);
        using JsonDocument doc = JsonDocument.Parse(systemRawJson);
        Assert.Equal(1, doc.RootElement.GetProperty("schema_version").GetInt32());
        Assert.Equal("1.14.0", doc.RootElement.GetProperty("core_version").GetString());
        Assert.Equal("abc123", doc.RootElement.GetProperty("core_sha256").GetString());
        Assert.Equal(_paths.SystemServiceBinaryPath, doc.RootElement.GetProperty("core_binary_path").GetString());
        Assert.Equal("/etc/sheath/config/config.json", doc.RootElement.GetProperty("config_path").GetString());
        Assert.False(doc.RootElement.GetProperty("is_config_directory").GetBoolean());
        Assert.Equal(_paths.SystemDefaultStateDir, doc.RootElement.GetProperty("working_directory").GetString());
    }

    [Theory]
    [InlineData("null")]
    [InlineData(
        """{"schema_version": 0, "core_sha256": "a", "core_binary_path": "b", "config_path": "c", "working_directory": "d"}""")]
    [InlineData(
        """{"schema_version": 2, "core_sha256": "a", "core_binary_path": "b", "config_path": "c", "working_directory": "d"}""")]
    public async Task LoadAsync_InvalidSchemaVersionOrNull_ThrowsInvalidDataException(
        string json
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Path.GetDirectoryName(_paths.SystemServiceManifestPath)!);
        await File.WriteAllTextAsync(_paths.SystemServiceManifestPath, json, ct);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _store.LoadAsync(ct)
        );
    }

    [Fact]
    public async Task Delete_RemovesManifestAndIsIdempotent()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await _store.SaveAsync(
            new ServiceManifestDto
            {
                CoreVersion = "1.14.0",
                CoreSha256 = "abc",
                CoreBinaryPath = _paths.SystemServiceBinaryPath,
                ConfigPath = "/etc/sheath/config/config.json",
                WorkingDirectory = _paths.SystemDefaultStateDir,
                InstalledAtUtc = DateTimeOffset.UtcNow,
            },
            ct
        );

        Assert.True(_store.Exists());

        _store.Delete();
        _store.Delete();

        Assert.False(_store.Exists());
        Assert.False(File.Exists(_paths.SystemServiceManifestPath));
        Assert.Null(await _store.LoadAsync(ct));
    }
}
