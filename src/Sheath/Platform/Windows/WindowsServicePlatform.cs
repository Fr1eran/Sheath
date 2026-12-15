namespace Sheath.Platform.Windows;

internal sealed class WindowsServicePlatform : IServicePlatform
{
    private static PlatformNotSupportedException NotImplemented() =>
        new("Windows service platform support is planned for M5.");

    public bool IsUnitInstalled() => throw NotImplemented();

    public Task<ServiceInstallOutcome> InstallAsync(
        ServiceInstallRequest request,
        CancellationToken ct = default
    ) => throw NotImplemented();

    public Task RemoveAsync(CancellationToken ct = default) =>
        throw NotImplemented();

    public Task StartAsync(
        TimeSpan timeout,
        bool noWait,
        CancellationToken ct = default
    ) => throw NotImplemented();

    public Task StopAsync(
        TimeSpan timeout,
        bool noWait,
        bool force,
        CancellationToken ct = default
    ) => throw NotImplemented();

    public Task RestartAsync(
        TimeSpan timeout,
        bool noWait,
        CancellationToken ct = default
    ) => throw NotImplemented();

    public Task<ServiceStatusInfo> GetStatusAsync(
        CancellationToken ct = default
    ) => throw NotImplemented();

    public Task<int> StreamLogsAsync(
        bool follow,
        int lines,
        CancellationToken ct = default
    ) => throw NotImplemented();

    public Task<IReadOnlyList<string>> ValidateSystemConfigAsync(
        string coreBinaryPath,
        string configPath,
        bool isConfigDirectory,
        string? workingDirectory,
        CancellationToken ct = default
    ) => throw NotImplemented();
}
