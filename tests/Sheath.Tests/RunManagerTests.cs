using System.CommandLine;
using System.Security.Cryptography;
using System.Text;
using Sheath.Cli;
using Sheath.Core;
using Sheath.Orchestration;
using Sheath.Platform;

namespace Sheath.Tests;

public sealed class RunManagerTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly SheathPaths _paths;
    private readonly CoreStore _coreStore;

    public RunManagerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sheath-rm-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _paths = new SheathPaths(
            dataRoot: Path.Combine(_tempRoot, "data"),
            configRoot: Path.Combine(_tempRoot, "config")
        );
        _coreStore = new CoreStore(_paths);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task RunAsync_WhenStateDirUnwritable_ThrowsUnauthorizedAccess()
    {
        var platform = new FakeProcessPlatform { RejectStateDirWritable = true };
        RunManager manager = CreateRunManager(platform);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => manager.RunAsync(new RunRequest(), TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    public async Task RunAsync_RequiresExactlyOneOfConfigFileOrDirectory()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string configFile = await CreateDummyConfigFileAsync(ct);
        string configDir = Path.Combine(_tempRoot, "conf-dir");
        Directory.CreateDirectory(configDir);

        var platform = new FakeProcessPlatform();
        RunManager manager = CreateRunManager(platform);

        await Assert.ThrowsAsync<ArgumentException>(
            () => manager.RunAsync(new RunRequest(), ct)
        );

        await Assert.ThrowsAsync<ArgumentException>(
            () => manager.RunAsync(new RunRequest(ConfigFilePath: configFile, ConfigDirectoryPath: configDir), ct)
        );
    }

    [Fact]
    public async Task RunAsync_Foreground_WithConfigDirAndDefaultWorkingDir_PassesExpectedArguments()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string configDir = Path.Combine(_tempRoot, "conf-dir");
        Directory.CreateDirectory(configDir);
        await InstallDummyVersionAsync("1.14.0", ct);

        var platform = new FakeProcessPlatform { ForegroundExitCode = 0 };
        RunManager manager = CreateRunManager(platform);

        RunResult result = await manager.RunAsync(
            new RunRequest(ConfigDirectoryPath: configDir),
            ct
        );

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(configDir, result.ConfigPath);
        Assert.True(result.IsDirectory);
        Assert.Equal(_paths.StateDir, result.WorkingDirectory);
        Assert.Equal(
            ["run", "-C", configDir, "-D", _paths.StateDir],
            platform.LastArguments
        );
        Assert.Equal(_paths.StateDir, platform.LastWorkingDirectory);
    }

    [Fact]
    public async Task RunAsync_WhenSudoInvocation_ResolvesCallerPathsAndIsolatesTempWorkingDir()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string configFile = await CreateDummyConfigFileAsync(ct);

        var callerPaths = new SheathPaths(
            dataRoot: Path.Combine(_tempRoot, "caller-data"),
            configRoot: Path.Combine(_tempRoot, "caller-config")
        );
        string callerBin = callerPaths.GetCoreVersionBinaryPath("1.14.0");
        Directory.CreateDirectory(Path.GetDirectoryName(callerBin)!);
        byte[] content = Encoding.UTF8.GetBytes("caller-sing-box");
        await File.WriteAllBytesAsync(callerBin, content, ct);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                callerBin,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            );
        }
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(content));
        await new CoreStore(callerPaths).CommitInstallAsync("1.14.0", sha256, ct: ct);

        var platform = new FakeProcessPlatform
        {
            SudoInvocation = true,
            CallerPathsOverride = callerPaths,
            RejectStateDirWritable = true,
            ForegroundExitCode = 0,
        };
        RunManager manager = CreateRunManager(platform);

        RunResult result = await manager.RunAsync(
            new RunRequest(ConfigFilePath: configFile),
            ct
        );

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(callerBin, platform.LastExecutablePath);
        Assert.NotNull(platform.LastWorkingDirectory);
        Assert.Contains("sheath-run-", Path.GetFileName(platform.LastWorkingDirectory), StringComparison.Ordinal);
        Assert.False(Directory.Exists(platform.LastWorkingDirectory));
        Assert.False(Directory.Exists(callerPaths.StateDir));
        Assert.False(Directory.Exists(_paths.StateDir));
    }

    [Fact]
    public async Task RunAsync_WhenSudoInvocationWithExplicitWorkingDir_UsesExplicitWorkingDirWithoutDeleting()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string configFile = await CreateDummyConfigFileAsync(ct);
        string explicitDir = Path.Combine(_tempRoot, "explicit-work");
        Directory.CreateDirectory(explicitDir);

        var callerPaths = new SheathPaths(
            dataRoot: Path.Combine(_tempRoot, "caller-data"),
            configRoot: Path.Combine(_tempRoot, "caller-config")
        );
        string callerBin = callerPaths.GetCoreVersionBinaryPath("1.14.0");
        Directory.CreateDirectory(Path.GetDirectoryName(callerBin)!);
        byte[] content = Encoding.UTF8.GetBytes("caller-sing-box");
        await File.WriteAllBytesAsync(callerBin, content, ct);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                callerBin,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            );
        }
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(content));
        await new CoreStore(callerPaths).CommitInstallAsync("1.14.0", sha256, ct: ct);

        var platform = new FakeProcessPlatform
        {
            SudoInvocation = true,
            CallerPathsOverride = callerPaths,
            ForegroundExitCode = 0,
        };
        RunManager manager = CreateRunManager(platform);

        RunResult result = await manager.RunAsync(
            new RunRequest(ConfigFilePath: configFile, WorkingDirectory: explicitDir),
            ct
        );

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(explicitDir, result.WorkingDirectory);
        Assert.Equal(explicitDir, platform.LastWorkingDirectory);
        Assert.True(Directory.Exists(explicitDir));
    }

    [Fact]
    public async Task RunCommand_MissingOrMutuallyExclusiveConfigFlags_ReturnsExitCode2()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string configFile = await CreateDummyConfigFileAsync(ct);
        string configDir = Path.Combine(_tempRoot, "conf-dir");
        Directory.CreateDirectory(configDir);

        var platform = new FakeProcessPlatform();

        (int missingCode, _, string missingErr) = await InvokeRunCliAsync(["run"], platform, ct);
        Assert.Equal(ExitCodes.InvalidArguments, missingCode);
        Assert.Contains("Specify '-c/--config' or '-C/--config-directory'", missingErr, StringComparison.Ordinal);

        (int bothCode, _, string bothErr) = await InvokeRunCliAsync(
            ["run", "-c", configFile, "-C", configDir],
            platform,
            ct
        );
        Assert.Equal(ExitCodes.InvalidArguments, bothCode);
        Assert.Contains("Cannot specify both", bothErr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunCommand_UnknownElevateFlag_ReturnsExitCode2()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string configFile = await CreateDummyConfigFileAsync(ct);
        await InstallDummyVersionAsync("1.14.0", ct);

        var platform = new FakeProcessPlatform { ForegroundExitCode = 0 };

        (int exitCode, _, string stderr) = await InvokeRunCliAsync(
            ["run", "-c", configFile, "--elevate"],
            platform,
            ct
        );

        Assert.Equal(ExitCodes.InvalidArguments, exitCode);
        Assert.Equal(0, platform.ForegroundCallCount);
        Assert.False(string.IsNullOrWhiteSpace(stderr));
    }

    private async Task<(int ExitCode, string Stdout, string Stderr)> InvokeRunCliAsync(
        string[] args,
        IProcessPlatform platform,
        CancellationToken ct
    )
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var output = new CliOutput(stdout, stderr, isInputRedirected: true);
        var runtime = new SheathRuntime(
            _paths,
            output,
            processRunner: new NoOpProcessRunner(),
            processPlatform: platform
        );
        RootCommand root = Program.BuildRootCommand(runtime, out _);
        int exitCode = await Program.InvokeAsync(
            root,
            args,
            output,
            new InvocationConfiguration { Output = stdout, Error = stderr },
            ct,
            platform
        );
        return (exitCode, stdout.ToString(), stderr.ToString());
    }

    private RunManager CreateRunManager(IProcessPlatform platform) =>
        new(
            _paths,
            new CoreBinaryResolver(_paths),
            platform
        );

    private async Task<string> CreateDummyConfigFileAsync(CancellationToken ct)
    {
        string path = Path.Combine(_tempRoot, "config.json");
        await File.WriteAllTextAsync(path, "{}", ct);
        return path;
    }

    private async Task InstallDummyVersionAsync(string version, CancellationToken ct)
    {
        string binPath = _paths.GetCoreVersionBinaryPath(version);
        Directory.CreateDirectory(Path.GetDirectoryName(binPath)!);
        byte[] content = Encoding.UTF8.GetBytes($"dummy-{version}");
        await File.WriteAllBytesAsync(binPath, content, ct);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                binPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            );
        }

        string sha256 = Convert.ToHexStringLower(SHA256.HashData(content));
        await _coreStore.CommitInstallAsync(version, sha256, ct: ct);
    }

    private sealed class NoOpProcessRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            string? workingDirectory = null,
            CancellationToken ct = default
        ) => Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
    }

    private sealed class FakeProcessPlatform : IProcessPlatform
    {
        public bool SudoInvocation { get; set; }
        public SheathPaths? CallerPathsOverride { get; set; }
        public bool RejectStateDirWritable { get; set; }
        public int ForegroundExitCode { get; set; }
        public int ForegroundCallCount { get; private set; }
        public string? LastExecutablePath { get; private set; }
        public IReadOnlyList<string>? LastArguments { get; private set; }
        public string? LastWorkingDirectory { get; private set; }

        public bool IsSudoInvocation() => SudoInvocation;

        public void EnsureNotSudoInvocation()
        {
            if (SudoInvocation)
            {
                throw new UnauthorizedAccessException("sudo sheath is forbidden");
            }
        }

        public SheathPaths ResolveCallerPaths(SheathPaths defaultPaths) =>
            CallerPathsOverride ?? defaultPaths;

        public void EnsureStateDirectoryWritable(string stateDir)
        {
            if (RejectStateDirWritable)
            {
                throw new UnauthorizedAccessException("state dir unwritable");
            }
        }

        public Task<int> RunForegroundAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            CancellationToken ct = default
        )
        {
            ForegroundCallCount++;
            LastExecutablePath = executablePath;
            LastArguments = arguments;
            LastWorkingDirectory = workingDirectory;
            return Task.FromResult(ForegroundExitCode);
        }
    }
}
