using Sheath.Core;
using Sheath.Platform;

namespace Sheath.Orchestration;

internal sealed record RunRequest(
    string? ConfigFilePath = null,
    string? ConfigDirectoryPath = null,
    string? WorkingDirectory = null,
    bool Elevate = false,
    bool NonInteractive = false
);

internal sealed record RunResult(
    int ExitCode,
    string? ConfigPath = null,
    bool IsDirectory = false,
    string? WorkingDirectory = null
);

internal sealed class RunManager(
    SheathPaths paths,
    CoreBinaryResolver coreBinaryResolver,
    IProcessPlatform processPlatform
)
{
    private const UnixFileMode StateDirMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public RunManager(
        SheathPaths paths,
        CoreManager coreManager,
        IProcessPlatform processPlatform
    ) : this(paths, new CoreBinaryResolver(paths), processPlatform)
    {
        ArgumentNullException.ThrowIfNull(coreManager);
    }

    public async Task<RunResult> RunAsync(RunRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        processPlatform.EnsureNotSudoInvocation();

        string stateDir = paths.StateDir;
        processPlatform.EnsureStateDirectoryWritable(stateDir);

        (string Path, bool IsDirectory) config = ResolveConfig(
            request.ConfigFilePath,
            request.ConfigDirectoryPath
        );

        string workingDirectory = !string.IsNullOrWhiteSpace(request.WorkingDirectory)
            ? Path.GetFullPath(request.WorkingDirectory.Trim())
            : stateDir;

        ResolvedCoreBinary coreBinary = await coreBinaryResolver.ResolveAsync(ct: ct);
        StoreHelper.EnsureDirectory(stateDir, StateDirMode);

        string[] foregroundArgs = BuildSingBoxRunArguments(config, workingDirectory);
        int exitCode = await processPlatform.RunForegroundAsync(
            coreBinary.BinaryPath,
            foregroundArgs,
            workingDirectory,
            request.Elevate,
            request.NonInteractive,
            ct
        );

        return new RunResult(
            ExitCode: exitCode,
            ConfigPath: config.Path,
            IsDirectory: config.IsDirectory,
            WorkingDirectory: workingDirectory
        );
    }

    private static (string Path, bool IsDirectory) ResolveConfig(
        string? configFilePath,
        string? configDirectoryPath
    )
    {
        bool hasFile = !string.IsNullOrWhiteSpace(configFilePath);
        bool hasDir = !string.IsNullOrWhiteSpace(configDirectoryPath);

        if (hasFile && hasDir)
        {
            throw new ArgumentException("Cannot specify both '-c/--config' and '-C/--config-directory'.");
        }

        if (!hasFile && !hasDir)
        {
            throw new ArgumentException("Specify '-c/--config' or '-C/--config-directory'.");
        }

        return hasFile
            ? (Path.GetFullPath(configFilePath!.Trim()), false)
            : (Path.GetFullPath(configDirectoryPath!.Trim()), true);
    }

    private static string[] BuildSingBoxRunArguments((string Path, bool IsDirectory) config, string workingDirectory) =>
    [
        "run",
        config.IsDirectory ? "-C" : "-c",
        config.Path,
        "-D",
        workingDirectory,
    ];
}
