using Sheath.Cli;
using Sheath.Core;
using Sheath.Platform;
using Sheath.Platform.Windows;

namespace Sheath.Orchestration;

internal sealed record ServiceInstallCommandRequest(
    string? ConfigFilePath = null,
    string? ConfigDirectoryPath = null,
    string? WorkingDirectory = null,
    bool NoEnable = false
);

internal sealed record CoreDriftInfo(
    string ServiceCoreSha256,
    string ActiveCoreSha256,
    string? ActiveCoreVersion,
    CoreSource ActiveCoreSource,
    string WarningMessage
);

internal sealed record ServiceInstallResult(
    ServiceInstallOutcome Outcome,
    string? CoreVersion,
    string CoreSha256,
    string ConfigPath,
    bool IsConfigDirectory
);

internal sealed record ServiceControlResult(
    CoreDriftInfo? Drift = null
);

internal sealed record ServiceStatusResult(
    ServiceStatusInfo Status,
    ServiceManifestDto Manifest,
    CoreDriftInfo? Drift = null
);

internal sealed class ServiceManager(
    SheathPaths paths,
    IProcessPlatform processPlatform,
    IServicePlatform servicePlatform,
    ServiceManifestStore manifestStore,
    SingBoxConfigChecker configChecker,
    CoreLocator? coreLocator = null
)
{
    public async Task<ServiceInstallResult> InstallAsync(
        ServiceInstallCommandRequest request,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(request);

        (string configPath, bool isConfigDirectory) = ResolveConfig(
            request.ConfigFilePath,
            request.ConfigDirectoryPath
        );

        string? workingDir = string.IsNullOrWhiteSpace(request.WorkingDirectory)
            ? null
            : Path.GetFullPath(request.WorkingDirectory.Trim());

        SheathPaths callerPaths = processPlatform.IsSudoInvocation()
            ? processPlatform.ResolveCallerPaths(paths)
            : paths;

        CoreBinaryResolver resolver = CreateBinaryResolver(callerPaths);
        ResolvedCoreBinary coreBinary = await resolver.ResolveAsync(verifyIntegrity: true, ct: ct);
        string coreSha256 = await CoreInspector.ComputeSha256Async(coreBinary.BinaryPath, ct);

        await EnsureConfigValidAsync(
            coreBinary.BinaryPath,
            configPath,
            isConfigDirectory,
            workingDir,
            ct
        );

        ServiceInstallOutcome outcome = await servicePlatform.InstallAsync(
            new ServiceInstallRequest(
                coreBinary.BinaryPath,
                configPath,
                isConfigDirectory,
                workingDir,
                Enable: !request.NoEnable
            ),
            ct
        );

        var manifest = new ServiceManifestDto
        {
            SchemaVersion = SheathJsonContext.SupportedSchemaVersion,
            CoreVersion = coreBinary.Version,
            CoreSha256 = coreSha256,
            CoreBinaryPath = outcome.EffectiveBinaryPath,
            ConfigPath = outcome.EffectiveConfigPath,
            IsConfigDirectory = isConfigDirectory,
            WorkingDirectory = outcome.EffectiveStateDirectory,
            InstalledAtUtc = DateTimeOffset.UtcNow,
        };
        await manifestStore.SaveAsync(manifest, ct);

        return new ServiceInstallResult(
            outcome,
            coreBinary.Version,
            coreSha256,
            outcome.EffectiveConfigPath,
            isConfigDirectory
        );
    }

    public void EnsureInstalled()
    {
        if (!IsInstalled())
        {
            throw new CliCommandException(
                ExitCodes.ServiceUnavailable,
                "Sheath service is not installed.",
                FormatInstallFirstHint()
            );
        }
    }

    public async Task RemoveAsync(CancellationToken ct = default)
    {
        EnsureInstalled();
        await servicePlatform.RemoveAsync(ct);
        manifestStore.Delete();
        TryDeleteDirectoryIfEmpty(paths.SystemScopeLibDir);
        TryDeleteDirectoryIfEmpty(paths.SystemScopeLibexecDir);
        TryDeleteDirectoryIfEmpty(paths.SystemConfigDir);
        if (Path.GetDirectoryName(paths.SystemConfigDir) is { } parentConfigDir)
        {
            TryDeleteDirectoryIfEmpty(parentConfigDir);
        }
    }

    public async Task<ServiceControlResult> StartAsync(
        TimeSpan timeout,
        bool noWait,
        CancellationToken ct = default
    )
    {
        EnsureInstalled();
        ServiceManifestDto manifest = await LoadRequiredManifestAsync(ct);

        await ValidateServiceConfigAsync(manifest, ct);

        CoreDriftInfo? drift = await DetectCoreDriftAsync(manifest, ct);
        await servicePlatform.StartAsync(timeout, noWait, ct);
        return new ServiceControlResult(drift);
    }

    public async Task<ServiceControlResult> StopAsync(
        TimeSpan timeout,
        bool noWait,
        bool force,
        CancellationToken ct = default
    )
    {
        EnsureInstalled();
        await servicePlatform.StopAsync(timeout, noWait, force, ct);
        return new ServiceControlResult();
    }

    public async Task<ServiceControlResult> RestartAsync(
        TimeSpan timeout,
        bool noWait,
        CancellationToken ct = default
    )
    {
        EnsureInstalled();
        ServiceManifestDto manifest = await LoadRequiredManifestAsync(ct);

        await ValidateServiceConfigAsync(manifest, ct);

        CoreDriftInfo? drift = await DetectCoreDriftAsync(manifest, ct);
        await servicePlatform.RestartAsync(timeout, noWait, ct);
        return new ServiceControlResult(drift);
    }

    public async Task<ServiceStatusResult> GetStatusAsync(
        CancellationToken ct = default
    )
    {
        EnsureInstalled();
        ServiceManifestDto manifest = await LoadRequiredManifestAsync(ct);
        ServiceStatusInfo status = await servicePlatform.GetStatusAsync(ct);
        CoreDriftInfo? drift = await DetectCoreDriftAsync(manifest, ct);

        return new ServiceStatusResult(status, manifest, drift);
    }

    public Task<int> StreamLogsAsync(
        bool follow,
        int lines,
        CancellationToken ct = default
    )
    {
        EnsureInstalled();
        return servicePlatform.StreamLogsAsync(follow, lines, ct);
    }

    private bool IsInstalled() =>
        servicePlatform.IsUnitInstalled() || manifestStore.Exists();

    private async Task<ServiceManifestDto> LoadRequiredManifestAsync(
        CancellationToken ct
    )
    {
        ServiceManifestDto? manifest = await manifestStore.LoadAsync(ct);
        if (manifest is null)
        {
            throw new CliCommandException(
                ExitCodes.ServiceUnavailable,
                "Service manifest was not found.",
                FormatInstallFirstHint()
            );
        }

        return manifest;
    }

    private async Task EnsureConfigValidAsync(
        string binaryPath,
        string configPath,
        bool isConfigDirectory,
        string? workingDirectory,
        CancellationToken ct
    )
    {
        ConfigCheckResult result = isConfigDirectory
            ? await configChecker.CheckDirectoryAsync(binaryPath, configPath, workingDirectory, ct)
            : await configChecker.CheckFileAsync(binaryPath, configPath, workingDirectory, ct);

        if (!result.IsValid)
        {
            throw new CliCommandException(
                ExitCodes.ConfigCheckFailed,
                "Configuration check failed.",
                string.IsNullOrWhiteSpace(result.Output) ? null : result.Output
            );
        }
    }

    private async Task ValidateServiceConfigAsync(
        ServiceManifestDto manifest,
        CancellationToken ct
    )
    {
        string? workingDir = Directory.Exists(manifest.WorkingDirectory)
            ? manifest.WorkingDirectory
            : null;

        await EnsureConfigValidAsync(
            manifest.CoreBinaryPath,
            manifest.ConfigPath,
            manifest.IsConfigDirectory,
            workingDir,
            ct
        );
    }

    private static void TryDeleteDirectoryIfEmpty(string directoryPath)
    {
        try
        {
            if (Directory.Exists(directoryPath) && !Directory.EnumerateFileSystemEntries(directoryPath).Any())
            {
                Directory.Delete(directoryPath, recursive: false);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private async Task<CoreDriftInfo?> DetectCoreDriftAsync(
        ServiceManifestDto manifest,
        CancellationToken ct
    )
    {
        SheathPaths callerPaths = processPlatform.IsSudoInvocation()
            ? processPlatform.ResolveCallerPaths(paths)
            : paths;

        CoreBinaryResolver resolver = CreateBinaryResolver(callerPaths);

        ResolvedCoreBinary activeCore;
        try
        {
            activeCore = await resolver.ResolveAsync(verifyIntegrity: false, ct: ct);
        }
        catch (Exception ex) when (ex is FileNotFoundException or IOException or InvalidDataException)
        {
            return null;
        }

        if (!File.Exists(activeCore.BinaryPath))
        {
            return null;
        }

        string activeSha256 = await CoreInspector.ComputeSha256Async(activeCore.BinaryPath, ct);
        if (string.Equals(manifest.CoreSha256, activeSha256, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string warning = FormatCoreDriftWarning(
            manifest.CoreSha256,
            activeSha256,
            manifest.ConfigPath,
            manifest.IsConfigDirectory
        );

        return new CoreDriftInfo(
            manifest.CoreSha256,
            activeSha256,
            activeCore.Version,
            activeCore.Source,
            warning
        );
    }

    private CoreBinaryResolver CreateBinaryResolver(SheathPaths targetPaths) =>
        ReferenceEquals(targetPaths, paths) && coreLocator is not null
            ? new CoreBinaryResolver(targetPaths, coreLocator)
            : new CoreBinaryResolver(targetPaths);

    private static (string Path, bool IsDirectory) ResolveConfig(
        string? configFilePath,
        string? configDirectoryPath
    )
    {
        bool hasFile = !string.IsNullOrWhiteSpace(configFilePath);
        bool hasDir = !string.IsNullOrWhiteSpace(configDirectoryPath);

        if (hasFile && hasDir)
        {
            throw new CliCommandException(
                ExitCodes.InvalidArguments,
                "Cannot specify both '-c/--config' and '-C/--config-directory'."
            );
        }

        if (!hasFile && !hasDir)
        {
            throw new CliCommandException(
                ExitCodes.InvalidArguments,
                "Specify '-c/--config' or '-C/--config-directory'."
            );
        }

        return hasFile
            ? (Path.GetFullPath(configFilePath!.Trim()), false)
            : (Path.GetFullPath(configDirectoryPath!.Trim()), true);
    }

    internal static string FormatInstallFirstHint() =>
        FormatInstallFirstHint(
            OperatingSystem.IsWindows(),
            OperatingSystem.IsWindows() && WindowsElevationHelper.IsNativeSudoEnabled()
        );

    internal static string FormatInstallFirstHint(bool isWindows, bool windowsNativeSudoEnabled)
    {
        const string installCommand = "sheath service install (-c <file> | -C <dir>)";
        return isWindows
            ? WindowsElevationHelper.BuildElevationHint(installCommand, windowsNativeSudoEnabled)
            : $"Run 'sudo {installCommand}' first.";
    }

    internal static string FormatCoreDriftWarning(
        string serviceCoreSha256,
        string activeCoreSha256,
        string configPath,
        bool isConfigDirectory
    ) =>
        FormatCoreDriftWarning(
            serviceCoreSha256,
            activeCoreSha256,
            configPath,
            isConfigDirectory,
            OperatingSystem.IsWindows(),
            OperatingSystem.IsWindows() && WindowsElevationHelper.IsNativeSudoEnabled()
        );

    internal static string FormatCoreDriftWarning(
        string serviceCoreSha256,
        string activeCoreSha256,
        string configPath,
        bool isConfigDirectory,
        bool isWindows,
        bool windowsNativeSudoEnabled
    )
    {
        string configFlag = isConfigDirectory ? "-C" : "-c";
        string baseCommand = $"sheath service install {configFlag} {configPath}";
        string guidance = isWindows
            ? WindowsElevationHelper.BuildElevationHint(baseCommand, windowsNativeSudoEnabled)
            : $"Re-run 'sudo {baseCommand}' to update.";

        return $"Core drift detected: system service is locked to SHA-256 {ShortSha(serviceCoreSha256)}, " +
               $"while active core is {ShortSha(activeCoreSha256)}. {guidance}";
    }

    private static string ShortSha(string sha256) =>
        sha256.Length > 12 ? sha256[..12] : sha256;
}