using Sheath.Core;

namespace Sheath.Platform;

internal sealed record ServiceInstallRequest(
    ServiceScope Scope,
    string CoreBinaryPath,
    string ConfigPath,
    bool IsConfigDirectory,
    string? StateDirectory,
    bool Enable
);

internal sealed record ServiceInstallOutcome(
    string UnitFilePath,
    string EffectiveBinaryPath,
    string EffectiveStateDirectory,
    bool Enabled,
    IReadOnlyList<string> Warnings
);

internal sealed record ServiceStatusInfo(
    ServiceScope Scope,
    bool IsInstalled,
    string LoadState,
    string ActiveState,
    string SubState,
    string UnitFileState,
    int? MainPid,
    string? ActiveEnterTimestamp
);

internal interface IServicePlatform
{
    bool IsUnitInstalled(ServiceScope scope);

    Task<ServiceInstallOutcome> InstallAsync(
        ServiceInstallRequest request,
        CancellationToken ct = default
    );

    Task RemoveAsync(ServiceScope scope, CancellationToken ct = default);

    Task StartAsync(
        ServiceScope scope,
        TimeSpan timeout,
        bool noWait,
        CancellationToken ct = default
    );

    Task StopAsync(
        ServiceScope scope,
        TimeSpan timeout,
        bool noWait,
        bool force,
        CancellationToken ct = default
    );

    Task RestartAsync(
        ServiceScope scope,
        TimeSpan timeout,
        bool noWait,
        CancellationToken ct = default
    );

    Task<ServiceStatusInfo> GetStatusAsync(ServiceScope scope, CancellationToken ct = default);

    Task<int> StreamLogsAsync(
        ServiceScope scope,
        bool follow,
        int lines,
        CancellationToken ct = default
    );

    Task<IReadOnlyList<string>> ValidateSystemConfigAsync(
        string coreBinaryPath,
        string configPath,
        bool isConfigDirectory,
        string? workingDirectory,
        CancellationToken ct = default
    );
}
