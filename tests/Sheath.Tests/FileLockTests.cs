using System.Text.Json;
using Sheath.Core;

namespace Sheath.Tests;

public sealed class FileLockTests : IDisposable
{
    private readonly string _tempRoot;

    public FileLockTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sheath-lock-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task AcquireAsync_CreatesSecuredFileAndBlocksUntilDisposed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string lockPath = Path.Combine(_tempRoot, "state", "sing-box", ".lock");

        await using (FileLock first = await FileLock.AcquireAsync(lockPath, TimeSpan.FromSeconds(2), ct))
        {
            Assert.True(File.Exists(lockPath));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                    File.GetUnixFileMode(Path.GetDirectoryName(lockPath)!)
                );
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    File.GetUnixFileMode(lockPath)
                );
            }

            await Assert.ThrowsAsync<TimeoutException>(() =>
                FileLock.AcquireAsync(lockPath, TimeSpan.FromMilliseconds(80), ct)
            );
        }

        await using FileLock second = await FileLock.AcquireAsync(lockPath, TimeSpan.FromSeconds(1), ct);
        Assert.NotNull(second);
    }

    [Fact]
    public async Task AcquireAsync_RespectsCancellationWhileWaiting()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string lockPath = Path.Combine(_tempRoot, ".lock");

        await using FileLock held = await FileLock.AcquireAsync(lockPath, TimeSpan.FromSeconds(2), ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(50);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            FileLock.AcquireAsync(lockPath, TimeSpan.FromSeconds(5), cts.Token)
        );
    }

    [Fact]
    public void SheathPaths_RunPathsAndRunStateDto_RoundTripWithSnakeCase()
    {
        var paths = new SheathPaths(
            dataRoot: Path.Combine(_tempRoot, "data"),
            configRoot: Path.Combine(_tempRoot, "config")
        );

        string stateDir = paths.GetCoreStateDir();
        Assert.Equal(Path.Combine(stateDir, "run-state.json"), paths.GetRunStateFilePath());
        Assert.Equal(Path.Combine(stateDir, "sing-box.log"), paths.GetRunLogFilePath());
        Assert.Equal(Path.Combine(stateDir, ".lock"), paths.GetRunLockFilePath());

        var dto = new RunStateDto
        {
            Pid = 12345,
            StartTimeTicks = 987654321L,
            ConfigPath = "/etc/sing-box/config.json",
            IsDirectory = false,
            WorkingDirectory = "/var/lib/sing-box",
            Elevated = true,
            LogPath = paths.GetRunLogFilePath(),
            StartedAtUtc = DateTimeOffset.Parse("2026-12-14T14:00:00Z"),
            CoreVersion = "1.14.0",
            CoreChannel = CoreChannel.Stable,
        };

        string json = JsonSerializer.Serialize(dto, SheathJsonContext.Default.RunStateDto);
        Assert.Contains("\"schema_version\": 1", json);
        Assert.Contains("\"start_time_ticks\": 987654321", json);
        Assert.Contains("\"config_path\":", json);
        Assert.Contains("\"core_channel\": \"stable\"", json);

        RunStateDto? roundTripped = JsonSerializer.Deserialize(json, SheathJsonContext.Default.RunStateDto);
        Assert.NotNull(roundTripped);
        Assert.Equal(dto.Pid, roundTripped.Pid);
        Assert.Equal(dto.StartTimeTicks, roundTripped.StartTimeTicks);
        Assert.Equal(dto.ConfigPath, roundTripped.ConfigPath);
        Assert.Equal(dto.WorkingDirectory, roundTripped.WorkingDirectory);
        Assert.Equal(dto.Elevated, roundTripped.Elevated);
        Assert.Equal(dto.LogPath, roundTripped.LogPath);
        Assert.Equal(dto.StartedAtUtc, roundTripped.StartedAtUtc);
        Assert.Equal(dto.CoreVersion, roundTripped.CoreVersion);
        Assert.Equal(dto.CoreChannel, roundTripped.CoreChannel);
    }
}
