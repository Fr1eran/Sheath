using Sheath.Core;
using Sheath.Platform;

namespace Sheath.Orchestration;

internal sealed record RunRequest(
    string? ConfigFilePath = null,
    string? ConfigDirectoryPath = null,
    string? WorkingDirectory = null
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

        bool isSudoInvocation = processPlatform.IsSudoInvocation();
        if (!isSudoInvocation)
        {
            processPlatform.EnsureStateDirectoryWritable(paths.StateDir);
        }

        (string Path, bool IsDirectory) config = ResolveConfig(
            request.ConfigFilePath,
            request.ConfigDirectoryPath
        );

        bool hasExplicitWorkingDir = !string.IsNullOrWhiteSpace(request.WorkingDirectory);

        SheathPaths effectiveCorePaths = isSudoInvocation
            ? processPlatform.ResolveCallerPaths(paths)
            : paths;

        CoreBinaryResolver effectiveResolver = isSudoInvocation && !ReferenceEquals(effectiveCorePaths, paths)
            ? new CoreBinaryResolver(effectiveCorePaths)
            : coreBinaryResolver;

        ResolvedCoreBinary coreBinary = await effectiveResolver.ResolveAsync(ct: ct);

        string? tempWorkingDir = null;
        string workingDirectory;
        if (hasExplicitWorkingDir)
        {
            workingDirectory = Path.GetFullPath(request.WorkingDirectory!.Trim());
        }
        else if (isSudoInvocation)
        {
            tempWorkingDir = Path.Combine(Path.GetTempPath(), $"sheath-run-{Guid.NewGuid():N}");
            StoreHelper.EnsureDirectory(tempWorkingDir, StateDirMode);
            workingDirectory = tempWorkingDir;
        }
        else
        {
            string stateDir = paths.StateDir;
            StoreHelper.EnsureDirectory(stateDir, StateDirMode);
            workingDirectory = stateDir;
        }

        try
        {
            string[] foregroundArgs = BuildSingBoxRunArguments(config, workingDirectory);
            int exitCode = await processPlatform.RunForegroundAsync(
                coreBinary.BinaryPath,
                foregroundArgs,
                workingDirectory,
                ct
            );

            return new RunResult(
                ExitCode: exitCode,
                ConfigPath: config.Path,
                IsDirectory: config.IsDirectory,
                WorkingDirectory: workingDirectory
            );
        }
        finally
        {
            if (tempWorkingDir is not null && Directory.Exists(tempWorkingDir))
            {
                try
                {
                    Directory.Delete(tempWorkingDir, recursive: true);
                }
                catch
                {
                    // Best-effort cleanup of temporary working directory
                }
            }
        }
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
