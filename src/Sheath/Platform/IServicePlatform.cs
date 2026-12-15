namespace Sheath.Platform;

internal sealed record ServiceInstallRequest(
    string CoreBinaryPath,
    string ConfigPath,
    bool IsConfigDirectory,
    string? StateDirectory,
    bool Enable
);

internal sealed record ServiceInstallOutcome(
    string UnitFilePath,
    string EffectiveBinaryPath,
    string EffectiveConfigPath,
    string EffectiveStateDirectory,
    bool Enabled,
    IReadOnlyList<string> Warnings
);

internal sealed record ServiceStatusInfo(
    bool IsInstalled,
    string LoadState,
    string ActiveState,
    string SubState,
    string UnitFileState,
    int? MainPid,
    string? ActiveEnterTimestamp,
    int RestartCount = 0
);

internal interface IServicePlatform
{
    bool IsUnitInstalled();

    Task<ServiceInstallOutcome> InstallAsync(
        ServiceInstallRequest request,
        CancellationToken ct = default
    );

    Task RemoveAsync(CancellationToken ct = default);

    Task StartAsync(
        TimeSpan timeout,
        bool noWait,
        CancellationToken ct = default
    );

    Task StopAsync(
        TimeSpan timeout,
        bool noWait,
        bool force,
        CancellationToken ct = default
    );

    Task RestartAsync(
        TimeSpan timeout,
        bool noWait,
        CancellationToken ct = default
    );

    Task<ServiceStatusInfo> GetStatusAsync(CancellationToken ct = default);

    Task<int> StreamLogsAsync(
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
