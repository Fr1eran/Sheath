using Sheath.Core;

namespace Sheath.Platform.Windows;

internal sealed class WindowsServicePlatform : IServicePlatform
{
    private static PlatformNotSupportedException NotImplemented() =>
        new("Windows service platform support is planned for M5.");

    public bool IsUnitInstalled(ServiceScope scope) => throw NotImplemented();

    public Task<ServiceInstallOutcome> InstallAsync(
        ServiceInstallRequest request,
        CancellationToken ct = default
    ) => throw NotImplemented();

    public Task RemoveAsync(ServiceScope scope, CancellationToken ct = default) =>
        throw NotImplemented();

    public Task StartAsync(
        ServiceScope scope,
        TimeSpan timeout,
        bool noWait,
        CancellationToken ct = default
    ) => throw NotImplemented();

    public Task StopAsync(
        ServiceScope scope,
        TimeSpan timeout,
        bool noWait,
        bool force,
        CancellationToken ct = default
    ) => throw NotImplemented();

    public Task RestartAsync(
        ServiceScope scope,
        TimeSpan timeout,
        bool noWait,
        CancellationToken ct = default
    ) => throw NotImplemented();

    public Task<ServiceStatusInfo> GetStatusAsync(
        ServiceScope scope,
        CancellationToken ct = default
    ) => throw NotImplemented();

    public Task<int> StreamLogsAsync(
        ServiceScope scope,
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
