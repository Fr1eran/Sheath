using System.CommandLine;
using Sheath.Cli;
using Sheath.Core;
using Sheath.Orchestration;
using Sheath.Platform;

namespace Sheath.Tests;

public sealed class RunManagerTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly SheathPaths _paths;

    public RunManagerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sheath-rm-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _paths = new SheathPaths(
            dataRoot: Path.Combine(_tempRoot, "data"),
            configRoot: Path.Combine(_tempRoot, "config")
        );
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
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
        await TestCoreSeeder.SeedManagedCoreAsync(_paths, "1.14.0", ct: ct);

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
            platform.RunCalls[^1].Arguments
        );
        Assert.Equal(_paths.StateDir, platform.RunCalls[^1].WorkingDirectory);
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
        (string callerBin, _) = await TestCoreSeeder.SeedManagedCoreAsync(
            callerPaths,
            "1.14.0",
            "caller-sing-box",
            ct: ct
        );

        var platform = new FakeProcessPlatform
        {
            IsSudo = true,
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
        Assert.Equal(callerBin, platform.RunCalls[^1].ExecutablePath);
        string workDir = platform.RunCalls[^1].WorkingDirectory;
        Assert.Contains("sheath-run-", Path.GetFileName(workDir), StringComparison.Ordinal);
        Assert.False(Directory.Exists(workDir));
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
        await TestCoreSeeder.SeedManagedCoreAsync(callerPaths, "1.14.0", "caller-sing-box", ct: ct);

        var platform = new FakeProcessPlatform
        {
            IsSudo = true,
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
        Assert.Equal(explicitDir, platform.RunCalls[^1].WorkingDirectory);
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
        Assert.Contains("-c", missingErr, StringComparison.Ordinal);

        (int bothCode, _, string bothErr) = await InvokeRunCliAsync(
            ["run", "-c", configFile, "-C", configDir],
            platform,
            ct
        );
        Assert.Equal(ExitCodes.InvalidArguments, bothCode);
        Assert.Contains("Cannot specify both", bothErr, StringComparison.Ordinal);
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
            processRunner: new FakeProcessRunner(new ProcessResult(0, string.Empty, string.Empty)),
            processPlatform: platform
        );
        RootCommand root = Program.BuildRootCommand(runtime, out _);
        int exitCode = await Program.InvokeAsync(
            root,
            args,
            output,
            new InvocationConfiguration { Output = stdout, Error = stderr },
            ct
        );
        return (exitCode, stdout.ToString(), stderr.ToString());
    }

    private RunManager CreateRunManager(IProcessPlatform platform) =>
        new(_paths, platform);

    private async Task<string> CreateDummyConfigFileAsync(CancellationToken ct)
    {
        string path = Path.Combine(_tempRoot, "config.json");
        await File.WriteAllTextAsync(path, "{}", ct);
        return path;
    }
}
