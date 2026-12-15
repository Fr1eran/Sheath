using Sheath.Cli;
using Sheath.Core;
using Sheath.Platform;

namespace Sheath.Orchestration;

internal sealed record ServiceInstallCommandRequest(
    string? ConfigFilePath = null,
    string? ConfigDirectoryPath = null,
    string? WorkingDirectory = null,
    ServiceScope? Scope = null,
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
    ServiceScope Scope,
    ServiceInstallOutcome Outcome,
    string? CoreVersion,
    string CoreSha256,
    string ConfigPath,
    bool IsConfigDirectory
);

internal sealed record ServiceControlResult(
    ServiceScope Scope,
    CoreDriftInfo? Drift = null
);

internal sealed record ServiceStatusResult(
    ServiceScope Scope,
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
    CoreLocator? coreLocator = null,
    Func<bool>? isPrivilegedProcess = null
)
{
    private readonly Func<bool> _isPrivilegedProcess =
        isPrivilegedProcess ?? (static () => Environment.IsPrivilegedProcess);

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

        ServiceScope scope = ResolveInstallScope(request.Scope);
        if (scope == ServiceScope.User)
        {
            processPlatform.EnsureNotSudoInvocation();
        }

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
                scope,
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
            Scope = scope,
            CoreVersion = coreBinary.Version,
            CoreSha256 = coreSha256,
            CoreBinaryPath = outcome.EffectiveBinaryPath,
            ConfigPath = configPath,
            IsConfigDirectory = isConfigDirectory,
            WorkingDirectory = outcome.EffectiveStateDirectory,
            InstalledAtUtc = DateTimeOffset.UtcNow,
        };
        await manifestStore.SaveAsync(manifest, ct);

        return new ServiceInstallResult(
            scope,
            outcome,
            coreBinary.Version,
            coreSha256,
            configPath,
            isConfigDirectory
        );
    }

    public ServiceScope ResolveExistingScope(ServiceScope? requestedScope)
    {
        if (requestedScope == ServiceScope.User)
        {
            processPlatform.EnsureNotSudoInvocation();
        }

        if (requestedScope is { } explicitScope)
        {
            if (!IsScopeInstalled(explicitScope))
            {
                string scopeText = FormatScope(explicitScope);
                throw new CliCommandException(
                    ExitCodes.ServiceUnavailable,
                    $"Service is not installed for scope '{scopeText}'.",
                    $"Run 'sheath service install --scope {scopeText} (-c <file> | -C <dir>)' first."
                );
            }

            return explicitScope;
        }

        bool isSudo = processPlatform.IsSudoInvocation();
        bool systemInstalled = IsScopeInstalled(ServiceScope.System);
        bool userInstalled = !isSudo && IsScopeInstalled(ServiceScope.User);

        return (systemInstalled, userInstalled) switch
        {
            (true, false) => ServiceScope.System,
            (false, true) => ServiceScope.User,
            (false, false) => throw new CliCommandException(
                ExitCodes.ServiceUnavailable,
                "No sheath service is installed.",
                "Run 'sheath service install (-c <file> | -C <dir>)' first."
            ),
            (true, true) => throw new CliCommandException(
                ExitCodes.InvalidArguments,
                "Both 'system' and 'user' services are installed.",
                "Specify '--scope system' or '--scope user'."
            ),
        };
    }

    public async Task<ServiceScope> RemoveAsync(
        ServiceScope? requestedScope = null,
        CancellationToken ct = default
    )
    {
        ServiceScope scope = ResolveExistingScope(requestedScope);
        await servicePlatform.RemoveAsync(scope, ct);
        manifestStore.Delete(scope);
        if (scope == ServiceScope.System)
        {
            TryDeleteDirectoryIfEmpty(paths.SystemScopeLibDir);
            TryDeleteDirectoryIfEmpty(paths.SystemScopeLibexecDir);
        }

        return scope;
    }

    public async Task<ServiceControlResult> StartAsync(
        ServiceScope? requestedScope,
        TimeSpan timeout,
        bool noWait,
        CancellationToken ct = default
    )
    {
        ServiceScope scope = ResolveExistingScope(requestedScope);
        ServiceManifestDto manifest = await LoadRequiredManifestAsync(scope, ct);

        await ValidateServiceConfigAsync(scope, manifest, ct);

        CoreDriftInfo? drift = await DetectCoreDriftAsync(manifest, ct);
        await servicePlatform.StartAsync(scope, timeout, noWait, ct);
        return new ServiceControlResult(scope, drift);
    }

    public async Task<ServiceControlResult> StopAsync(
        ServiceScope? requestedScope,
        TimeSpan timeout,
        bool noWait,
        bool force,
        CancellationToken ct = default
    )
    {
        ServiceScope scope = ResolveExistingScope(requestedScope);
        await servicePlatform.StopAsync(scope, timeout, noWait, force, ct);
        return new ServiceControlResult(scope);
    }

    public async Task<ServiceControlResult> RestartAsync(
        ServiceScope? requestedScope,
        TimeSpan timeout,
        bool noWait,
        CancellationToken ct = default
    )
    {
        ServiceScope scope = ResolveExistingScope(requestedScope);
        ServiceManifestDto manifest = await LoadRequiredManifestAsync(scope, ct);

        await ValidateServiceConfigAsync(scope, manifest, ct);

        CoreDriftInfo? drift = await DetectCoreDriftAsync(manifest, ct);
        await servicePlatform.RestartAsync(scope, timeout, noWait, ct);
        return new ServiceControlResult(scope, drift);
    }

    public async Task<ServiceStatusResult> GetStatusAsync(
        ServiceScope? requestedScope = null,
        CancellationToken ct = default
    )
    {
        ServiceScope scope = ResolveExistingScope(requestedScope);
        ServiceManifestDto manifest = await LoadRequiredManifestAsync(scope, ct);
        ServiceStatusInfo status = await servicePlatform.GetStatusAsync(scope, ct);
        CoreDriftInfo? drift = await DetectCoreDriftAsync(manifest, ct);

        return new ServiceStatusResult(scope, status, manifest, drift);
    }

    public Task<int> StreamLogsAsync(
        ServiceScope? requestedScope,
        bool follow,
        int lines,
        CancellationToken ct = default
    )
    {
        ServiceScope scope = ResolveExistingScope(requestedScope);
        return servicePlatform.StreamLogsAsync(scope, follow, lines, ct);
    }

    private ServiceScope ResolveInstallScope(ServiceScope? requestedScope)
    {
        if (requestedScope is { } explicitScope)
        {
            return explicitScope;
        }

        if (_isPrivilegedProcess() && !processPlatform.IsSudoInvocation())
        {
            return ServiceScope.System;
        }

        bool systemInstalled = IsScopeInstalled(ServiceScope.System);
        bool userInstalled = IsScopeInstalled(ServiceScope.User);
        if (systemInstalled != userInstalled)
        {
            return systemInstalled ? ServiceScope.System : ServiceScope.User;
        }

        return ServiceScope.User;
    }

    private bool IsScopeInstalled(ServiceScope scope) =>
        servicePlatform.IsUnitInstalled(scope) || File.Exists(paths.GetServiceManifestPath(scope));

    private async Task<ServiceManifestDto> LoadRequiredManifestAsync(
        ServiceScope scope,
        CancellationToken ct
    )
    {
        ServiceManifestDto? manifest = await manifestStore.LoadAsync(scope, ct);
        if (manifest is null)
        {
            string scopeText = FormatScope(scope);
            throw new CliCommandException(
                ExitCodes.ServiceUnavailable,
                $"Service manifest for scope '{scopeText}' was not found.",
                $"Run 'sheath service install --scope {scopeText} (-c <file> | -C <dir>)' first."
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
        ServiceScope scope,
        ServiceManifestDto manifest,
        CancellationToken ct
    )
    {
        string? workingDir = Directory.Exists(manifest.WorkingDirectory)
            ? manifest.WorkingDirectory
            : null;

        if (scope == ServiceScope.System)
        {
            IReadOnlyList<string> warnings = await servicePlatform.ValidateSystemConfigAsync(
                manifest.CoreBinaryPath,
                manifest.ConfigPath,
                manifest.IsConfigDirectory,
                workingDir,
                ct
            );

            // If runuser was unavailable (fallback warning returned), still run SingBoxConfigChecker.
            if (warnings.Count > 0)
            {
                await EnsureConfigValidAsync(
                    manifest.CoreBinaryPath,
                    manifest.ConfigPath,
                    manifest.IsConfigDirectory,
                    workingDir,
                    ct
                );
            }

            return;
        }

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

        string scopeArg = FormatScope(manifest.Scope);
        string configFlag = manifest.IsConfigDirectory ? "-C" : "-c";
        string installCommand = manifest.Scope == ServiceScope.System
            ? $"sudo sheath service install --scope {scopeArg} {configFlag} {manifest.ConfigPath}"
            : $"sheath service install --scope {scopeArg} {configFlag} {manifest.ConfigPath}";

        string warning =
            $"Core drift detected: {scopeArg} service is locked to SHA-256 {ShortSha(manifest.CoreSha256)}, " +
            $"while active core is {ShortSha(activeSha256)}. Re-run '{installCommand}' to update.";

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

    internal static string FormatScope(ServiceScope scope) =>
        scope switch
        {
            ServiceScope.System => "system",
            ServiceScope.User => "user",
            _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, "Unsupported service scope."),
        };

    private static string ShortSha(string sha256) =>
        sha256.Length > 12 ? sha256[..12] : sha256;
}