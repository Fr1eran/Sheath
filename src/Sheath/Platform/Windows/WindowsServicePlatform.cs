using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Sheath.Cli;
using Sheath.Core;
using Windows.Win32;

namespace Sheath.Platform.Windows;

internal sealed class WindowsServicePlatform : IServicePlatform
{
    internal const string ServiceName = "sheath";
    internal const string DisplayName = "Sheath sing-box service";
    internal const string ServiceDescription = "Sheath managed sing-box proxy service";
    internal const string UnitIdentifier = "SCM service 'sheath'";
    internal const uint ControlCodeForceStop = 128U;
    internal const uint RestartDelayMs = 5000U;
    internal const uint ResetPeriodSeconds = 86400U;
    private const int CrashLogLines = 10;
    private const string LogFileName = "sing-box.log";

    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan DefaultUpgradeStopTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxForceControlWait = TimeSpan.FromSeconds(5);

    private readonly SheathPaths _paths;
    private readonly IWindowsScmClient _scmClient;
    private readonly Func<bool> _isPrivileged;
    private readonly Func<string?> _hostBinaryLocator;
    private readonly Action<int> _killProcessTree;
    private readonly TimeSpan _pollInterval;
    private readonly TextWriter _logOutput;

    public WindowsServicePlatform(SheathPaths paths)
        : this(paths, scmClient: null)
    {
    }

    internal WindowsServicePlatform(
        SheathPaths paths,
        IWindowsScmClient? scmClient = null,
        Func<bool>? isPrivileged = null,
        Func<string?>? hostBinaryLocator = null,
        TimeSpan? pollInterval = null,
        TextWriter? logOutput = null,
        Action<int>? killProcessTree = null
    )
    {
        _paths = paths;
        _scmClient = scmClient ?? CreateDefaultScmClient();
        _isPrivileged = isPrivileged ?? WindowsElevationHelper.IsElevated;
        _hostBinaryLocator = hostBinaryLocator ?? LocateAdjacentHostBinary;
        _killProcessTree = killProcessTree ?? KillProcessTreeById;
        _pollInterval = pollInterval is { } interval && interval > TimeSpan.Zero
            ? interval
            : DefaultPollInterval;
        _logOutput = logOutput ?? Console.Out;
    }

    public bool IsUnitInstalled() => _scmClient.ServiceExists(ServiceName);

    public async Task<ServiceInstallOutcome> InstallAsync(
        ServiceInstallRequest request,
        CancellationToken ct = default
    )
    {
        EnsurePrivileged("sheath service install");

        if (!File.Exists(request.CoreBinaryPath))
        {
            throw new CliCommandException(
                ExitCodes.GeneralError,
                $"Core binary not found: {request.CoreBinaryPath}"
            );
        }

        string? hostSourcePath = _hostBinaryLocator();
        if (string.IsNullOrWhiteSpace(hostSourcePath) || !File.Exists(hostSourcePath))
        {
            throw new CliCommandException(
                ExitCodes.GeneralError,
                $"Service host binary '{SheathPaths.HostExecutableName}' was not found next to the sheath executable. The installation package is incomplete."
            );
        }

        WindowsServiceStatusSnapshot existingStatus = _scmClient.QueryStatus(ServiceName);
        bool wasRunning = existingStatus.Exists && existingStatus.State is not WindowsServiceState.Stopped;
        if (wasRunning)
        {
            await StopAsync(DefaultUpgradeStopTimeout, noWait: false, force: false, ct);
        }

        StoreHelper.CopyReplace(request.CoreBinaryPath, _paths.SystemServiceBinaryPath);
        StoreHelper.CopyReplace(hostSourcePath, _paths.SystemServiceHostBinaryPath);

        string effectiveConfigPath = StoreHelper.MirrorConfig(
            request.ConfigPath,
            _paths.SystemConfigDir,
            request.IsConfigDirectory
        );

        string effectiveStateDir = string.IsNullOrWhiteSpace(request.StateDirectory)
            ? _paths.SystemDefaultStateDir
            : Path.GetFullPath(request.StateDirectory);

        Directory.CreateDirectory(effectiveStateDir);
        Directory.CreateDirectory(_paths.SystemDefaultStateDir);

        WindowsAclHardener.HardenServicePaths(_paths);

        string binaryPathName = BuildBinaryPathName(
            _paths.SystemServiceHostBinaryPath,
            _paths.SystemServiceManifestPath
        );

        _scmClient.CreateOrUpdateService(
            ServiceName,
            DisplayName,
            ServiceDescription,
            binaryPathName,
            autoStart: request.Enable,
            RestartDelayMs,
            ResetPeriodSeconds
        );

        List<string> warnings =
        [
            wasRunning
                ? "Service was stopped for upgrade and remains stopped. Run 'sheath service start' to start it."
                : "Service is installed in stopped state. Run 'sheath service start' to start it."
        ];

        return new ServiceInstallOutcome(
            UnitIdentifier,
            _paths.SystemServiceBinaryPath,
            effectiveConfigPath,
            effectiveStateDir,
            request.Enable,
            warnings
        );
    }

    public async Task RemoveAsync(CancellationToken ct = default)
    {
        EnsurePrivileged("sheath service remove");

        WindowsServiceStatusSnapshot status = _scmClient.QueryStatus(ServiceName);
        if (status.Exists && status.State is not WindowsServiceState.Stopped)
        {
            await StopAsync(DefaultUpgradeStopTimeout, noWait: false, force: false, ct);
        }

        _scmClient.DeleteService(ServiceName);

        StoreHelper.TryDeleteFile(_paths.SystemServiceBinaryPath);
        StoreHelper.TryDeleteFile(_paths.SystemServiceHostBinaryPath);
        StoreHelper.TryDeleteDirectory(_paths.SystemConfigDir);
    }

    public async Task StartAsync(
        TimeSpan timeout,
        bool noWait,
        CancellationToken ct = default
    )
    {
        EnsurePrivileged("sheath service start");

        _scmClient.StartService(ServiceName);
        if (noWait)
        {
            return;
        }

        long startTimestamp = Stopwatch.GetTimestamp();
        while (true)
        {
            WindowsServiceStatusSnapshot status = _scmClient.QueryStatus(ServiceName);
            if (status.State == WindowsServiceState.Running)
            {
                return;
            }

            if (status.State == WindowsServiceState.Stopped
                && (status.Win32ExitCode != 0 || status.ServiceSpecificExitCode != 0))
            {
                string? logs = await TryReadTailLogAsync(ct);
                throw new CliCommandException(
                    ExitCodes.GeneralError,
                    $"Service '{ServiceName}' stopped unexpectedly during startup (Win32ExitCode={status.Win32ExitCode}, ServiceExitCode={status.ServiceSpecificExitCode}).",
                    logs
                );
            }

            if (Stopwatch.GetElapsedTime(startTimestamp) >= timeout)
            {
                string? logs = await TryReadTailLogAsync(ct);
                throw new CliCommandException(
                    ExitCodes.Timeout,
                    $"Timed out after {StoreHelper.FormatSeconds(timeout)}s waiting for service '{ServiceName}' to start (last state: {status.State}).",
                    logs
                );
            }

            await Task.Delay(_pollInterval, ct);
        }
    }

    public async Task StopAsync(
        TimeSpan timeout,
        bool noWait,
        bool force,
        CancellationToken ct = default
    )
    {
        EnsurePrivileged("sheath service stop");

        if (force)
        {
            _scmClient.SendControl(ServiceName, ControlCodeForceStop);
            if (noWait)
            {
                return;
            }

            TimeSpan controlWait = timeout < MaxForceControlWait ? timeout : MaxForceControlWait;
            WindowsServiceStatusSnapshot? remaining = await WaitForStoppedAsync(controlWait, ct);
            if (remaining is null)
            {
                return;
            }

            if (remaining.ProcessId is int pid and > 0)
            {
                _killProcessTree(pid);
                return;
            }

            throw new CliCommandException(
                ExitCodes.Timeout,
                $"Timed out after {StoreHelper.FormatSeconds(timeout)}s waiting for service '{ServiceName}' to force-stop (last state: {remaining.State})."
            );
        }

        _scmClient.SendControl(ServiceName, PInvoke.SERVICE_CONTROL_STOP);
        if (noWait)
        {
            return;
        }

        WindowsServiceStatusSnapshot? lastStatus = await WaitForStoppedAsync(timeout, ct);
        if (lastStatus is not null)
        {
            throw new CliCommandException(
                ExitCodes.Timeout,
                $"Timed out after {StoreHelper.FormatSeconds(timeout)}s waiting for service '{ServiceName}' to stop (last state: {lastStatus.State})."
            );
        }
    }

    private async Task<WindowsServiceStatusSnapshot?> WaitForStoppedAsync(
        TimeSpan timeout,
        CancellationToken ct
    )
    {
        long startTimestamp = Stopwatch.GetTimestamp();
        while (true)
        {
            WindowsServiceStatusSnapshot status = _scmClient.QueryStatus(ServiceName);
            if (!status.Exists || status.State == WindowsServiceState.Stopped)
            {
                return null;
            }

            if (Stopwatch.GetElapsedTime(startTimestamp) >= timeout)
            {
                return status;
            }

            await Task.Delay(_pollInterval, ct);
        }
    }

    public async Task RestartAsync(
        TimeSpan timeout,
        bool noWait,
        CancellationToken ct = default
    )
    {
        EnsurePrivileged("sheath service restart");

        WindowsServiceStatusSnapshot status = _scmClient.QueryStatus(ServiceName);
        if (status.Exists && status.State is not WindowsServiceState.Stopped)
        {
            await StopAsync(timeout, noWait: false, force: false, ct);
        }

        await StartAsync(timeout, noWait, ct);
    }

    public Task<ServiceStatusInfo> GetStatusAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        WindowsServiceStatusSnapshot status = _scmClient.QueryStatus(ServiceName);
        bool failedStop = status.State == WindowsServiceState.Stopped
            && (status.Win32ExitCode != 0 || status.ServiceSpecificExitCode != 0);

        string loadState = status.Exists ? "loaded" : "not-found";
        string activeState = status.State switch
        {
            WindowsServiceState.Running => "active",
            WindowsServiceState.StartPending or WindowsServiceState.ContinuePending => "activating",
            WindowsServiceState.StopPending or WindowsServiceState.PausePending => "deactivating",
            WindowsServiceState.Paused => "paused",
            WindowsServiceState.Stopped => failedStop ? "failed" : "inactive",
            _ => "unknown",
        };
        string subState = status.State switch
        {
            WindowsServiceState.Running => "running",
            WindowsServiceState.StartPending => "start-pending",
            WindowsServiceState.StopPending => "stop-pending",
            WindowsServiceState.ContinuePending => "continue-pending",
            WindowsServiceState.PausePending => "pause-pending",
            WindowsServiceState.Paused => "paused",
            WindowsServiceState.Stopped => failedStop ? "failed" : "stopped",
            _ => "unknown",
        };
        string unitFileState = status.StartType switch
        {
            WindowsServiceStartType.AutoStart => "enabled",
            WindowsServiceStartType.DemandStart => "manual",
            WindowsServiceStartType.Disabled => "disabled",
            _ => "unknown",
        };

        int? mainPid = status.State == WindowsServiceState.Running ? status.ProcessId : null;
        string? activeEnterTimestamp = null;
        if (mainPid is int pid and > 0)
        {
            DateTimeOffset? startTime = TryGetProcessStartTimeUtc(pid);
            if (startTime is { } utcStart)
            {
                activeEnterTimestamp = utcStart.ToUniversalTime()
                    .ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
            }
        }

        return Task.FromResult(
            new ServiceStatusInfo(
                IsInstalled: status.Exists,
                LoadState: loadState,
                ActiveState: activeState,
                SubState: subState,
                UnitFileState: unitFileState,
                MainPid: mainPid,
                ActiveEnterTimestamp: activeEnterTimestamp,
                RestartCount: null
            )
        );
    }

    public Task<int> StreamLogsAsync(
        bool follow,
        int lines,
        CancellationToken ct = default
    )
    {
        if (lines < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(lines),
                lines,
                "Line count must be non-negative."
            );
        }

        string logPath = ResolveLogPath();
        return WindowsLogReader.StreamLogsAsync(logPath, follow, lines, _logOutput, ct);
    }

    internal static string BuildBinaryPathName(string hostBinaryPath, string manifestPath) =>
        $"\"{hostBinaryPath}\" --manifest \"{manifestPath}\"";

    private string ResolveLogPath() => Path.Combine(_paths.SystemDefaultStateDir, LogFileName);

    private async Task<string?> TryReadTailLogAsync(CancellationToken ct)
    {
        try
        {
            string? text = await WindowsLogReader.TryReadTailTextAsync(ResolveLogPath(), CrashLogLines, ct);
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void EnsurePrivileged(string command)
    {
        if (!_isPrivileged())
        {
            throw new CliCommandException(
                ExitCodes.PermissionDenied,
                "System service management requires Administrator privileges.",
                WindowsElevationHelper.BuildElevationHint(command)
            );
        }
    }

    private static IWindowsScmClient CreateDefaultScmClient()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException(
                "WindowsServicePlatform is only supported on Windows."
            );
        }

        return new WindowsScmClient();
    }

    private static string? LocateAdjacentHostBinary()
    {
        string? processPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(processPath))
        {
            return null;
        }

        string? directory = Path.GetDirectoryName(processPath);
        return string.IsNullOrWhiteSpace(directory)
            ? null
            : Path.Combine(directory, SheathPaths.HostExecutableName);
    }

    private static void KillProcessTreeById(int pid)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
        }
    }

    private static DateTimeOffset? TryGetProcessStartTimeUtc(int pid)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            return new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }
}
