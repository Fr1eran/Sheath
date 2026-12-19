using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Sheath.Cli;
using Sheath.Core;

namespace Sheath.Platform.Linux;

internal sealed class LinuxServicePlatform : IServicePlatform
{
    internal const string UnitName = "sheath.service";
    private const int CrashLogLines = 10;

    private static readonly UnixFileMode Mode0644 =
        UnixFileMode.UserRead
        | UnixFileMode.UserWrite
        | UnixFileMode.GroupRead
        | UnixFileMode.OtherRead;

    private static readonly UnixFileMode Mode0755 =
        UnixFileMode.UserRead
        | UnixFileMode.UserWrite
        | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead
        | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead
        | UnixFileMode.OtherExecute;

    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(200);
    private readonly Func<bool> _isPrivilegedProcess;

    private readonly SheathPaths _paths;
    private readonly TimeSpan _pollInterval;
    private readonly IProcessPlatform _processPlatform;
    private readonly IProcessRunner _processRunner;

    public LinuxServicePlatform(
        SheathPaths paths,
        IProcessRunner processRunner,
        IProcessPlatform processPlatform,
        Func<bool>? isPrivilegedProcess = null,
        TimeSpan? pollInterval = null
    )
    {
        _paths = paths;
        _processRunner = processRunner;
        _processPlatform = processPlatform;
        _isPrivilegedProcess = isPrivilegedProcess ?? (static () => Environment.IsPrivilegedProcess);
        _pollInterval = pollInterval is { } interval && interval > TimeSpan.Zero
            ? interval
            : DefaultPollInterval;
    }

    public bool IsUnitInstalled() => File.Exists(_paths.SystemSystemdUnitPath);

    public async Task<ServiceInstallOutcome> InstallAsync(
        ServiceInstallRequest request,
        CancellationToken ct = default
    )
    {
        EnsurePrivileged();

        if (!File.Exists(request.CoreBinaryPath))
        {
            throw new CliCommandException(
                ExitCodes.GeneralError,
                $"Core binary not found: {request.CoreBinaryPath}"
            );
        }

        List<string> warnings = [];

        StoreHelper.CopyReplace(
            request.CoreBinaryPath,
            _paths.SystemServiceBinaryPath,
            Mode0755,
            Mode0755
        );

        string effectiveConfigPath = StoreHelper.MirrorConfig(
            request.ConfigPath,
            _paths.SystemConfigDir,
            request.IsConfigDirectory,
            Mode0644,
            Mode0755
        );

        bool useDefaultStateDir = string.IsNullOrWhiteSpace(request.StateDirectory);
        string effectiveStateDir = useDefaultStateDir
            ? _paths.SystemDefaultStateDir
            : Path.GetFullPath(request.StateDirectory!);

        string unitContent = BuildSystemUnitContent(
            _paths.SystemServiceBinaryPath,
            effectiveConfigPath,
            request.IsConfigDirectory,
            effectiveStateDir,
            includeStateDirectoryDirective: useDefaultStateDir
        );

        await WriteTextAtomicAsync(
            _paths.SystemSystemdUnitPath,
            unitContent,
            Mode0644,
            Mode0755,
            ct
        );

        await ApplySeLinuxContextAsync(warnings, ct);

        if (!useDefaultStateDir)
        {
            Directory.CreateDirectory(effectiveStateDir);
            _processPlatform.EnsureStateDirectoryWritable(effectiveStateDir);
        }

        await RunSystemctlAsync(["daemon-reload"], ct);
        if (request.Enable)
        {
            await RunSystemctlAsync(["enable", UnitName], ct);
        }

        return new ServiceInstallOutcome(
            _paths.SystemSystemdUnitPath,
            _paths.SystemServiceBinaryPath,
            effectiveConfigPath,
            effectiveStateDir,
            request.Enable,
            warnings
        );
    }

    public async Task RemoveAsync(CancellationToken ct = default)
    {
        EnsurePrivileged();

        await RunSystemctlAllowFailureAsync(["stop", UnitName], ct);
        await RunSystemctlAllowFailureAsync(["disable", UnitName], ct);

        StoreHelper.TryDeleteFile(_paths.SystemSystemdUnitPath);
        StoreHelper.TryDeleteFile(_paths.SystemServiceBinaryPath);
        StoreHelper.TryDeleteDirectory(_paths.SystemConfigDir);
        if (Path.GetDirectoryName(_paths.SystemConfigDir) is { } parentConfigDir)
        {
            TryDeleteDirectoryIfEmpty(parentConfigDir);
        }

        await RunSystemctlAsync(["daemon-reload"], ct);
    }

    public async Task StartAsync(
        TimeSpan timeout,
        bool noWait,
        CancellationToken ct = default
    )
    {
        EnsurePrivileged();

        await RunSystemctlAsync(["start", UnitName], ct);
        if (!noWait)
        {
            await WaitForActiveAsync(timeout, ct);
        }
    }

    public async Task RestartAsync(
        TimeSpan timeout,
        bool noWait,
        CancellationToken ct = default
    )
    {
        EnsurePrivileged();

        await RunSystemctlAsync(["restart", UnitName], ct);
        if (!noWait)
        {
            await WaitForActiveAsync(timeout, ct);
        }
    }

    public async Task StopAsync(
        TimeSpan timeout,
        bool noWait,
        bool force,
        CancellationToken ct = default
    )
    {
        EnsurePrivileged();

        if (force)
        {
            await RunSystemctlAllowFailureAsync(
                ["kill", "--signal=SIGKILL", UnitName],
                ct
            );
            await RunSystemctlAsync(["stop", UnitName], ct);
            return;
        }

        await RunSystemctlAsync(["stop", UnitName], ct);
        if (noWait)
        {
            return;
        }

        long startTimestamp = Stopwatch.GetTimestamp();
        while (true)
        {
            Dictionary<string, string> props = await QueryPropertiesAsync(
                ["ActiveState", "SubState", "MainPID"],
                ct
            );

            string activeState = GetProperty(props, "ActiveState");
            if (IsStoppedState(activeState))
            {
                return;
            }

            if (Stopwatch.GetElapsedTime(startTimestamp) >= timeout)
            {
                await RunSystemctlAllowFailureAsync(
                    ["kill", "--signal=SIGKILL", UnitName],
                    ct
                );
                throw new CliCommandException(
                    ExitCodes.Timeout,
                    $"Timed out after {StoreHelper.FormatSeconds(timeout)}s waiting for {UnitName} to stop; sent SIGKILL."
                );
            }

            await Task.Delay(_pollInterval, ct);
        }
    }

    public async Task<ServiceStatusInfo> GetStatusAsync(
        CancellationToken ct = default
    )
    {
        Dictionary<string, string> props = await QueryPropertiesAsync(
            [
                "LoadState",
                "ActiveState",
                "SubState",
                "UnitFileState",
                "MainPID",
                "ActiveEnterTimestamp",
                "NRestarts",
            ],
            ct
        );

        string loadState = GetProperty(props, "LoadState");
        string activeState = GetProperty(props, "ActiveState");
        string subState = GetProperty(props, "SubState");
        string unitFileState = GetProperty(props, "UnitFileState");
        string mainPidRaw = GetProperty(props, "MainPID");
        string activeEnterRaw = GetProperty(props, "ActiveEnterTimestamp");
        string nRestartsRaw = GetProperty(props, "NRestarts");

        int? mainPid =
            int.TryParse(mainPidRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid)
            && pid > 0
                ? pid
                : null;

        string? activeEnterTimestamp = string.IsNullOrWhiteSpace(activeEnterRaw)
            ? null
            : activeEnterRaw.Trim();

        int restartCount =
            int.TryParse(nRestartsRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int restarts)
            && restarts > 0
                ? restarts
                : 0;

        bool isInstalled =
            IsUnitInstalled()
            || (!string.IsNullOrWhiteSpace(loadState)
                && !string.Equals(loadState, "not-found", StringComparison.OrdinalIgnoreCase));

        return new ServiceStatusInfo(
            isInstalled,
            loadState,
            activeState,
            subState,
            unitFileState,
            mainPid,
            activeEnterTimestamp,
            restartCount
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

        List<string> args =
        [
            "-u",
            UnitName,
            "-n",
            lines.ToString(CultureInfo.InvariantCulture),
        ];

        if (follow)
        {
            args.Add("-f");
        }

        args.Add("--no-pager");

        return _processPlatform.RunForegroundAsync(
            "journalctl",
            args,
            Environment.CurrentDirectory,
            ct
        );
    }

    private async Task ApplySeLinuxContextAsync(List<string> warnings, CancellationToken ct)
    {
        ProcessResult? getenforceResult = await RunOptionalProcessAsync("getenforce", [], ct);
        if (getenforceResult is null || getenforceResult.ExitCode != 0)
        {
            return;
        }

        string mode = getenforceResult.StandardOutput.Trim();
        bool isEnforcing = string.Equals(mode, "Enforcing", StringComparison.OrdinalIgnoreCase);
        bool isPermissive = string.Equals(mode, "Permissive", StringComparison.OrdinalIgnoreCase);
        if (!isEnforcing && !isPermissive)
        {
            return;
        }

        ProcessResult? restoreconResult = await RunOptionalProcessAsync(
            "restorecon",
            ["-F", _paths.SystemServiceBinaryPath, _paths.SystemSystemdUnitPath],
            ct
        );

        if (restoreconResult is null)
        {
            if (isEnforcing)
            {
                throw new CliCommandException(
                    ExitCodes.PermissionDenied,
                    "SELinux is Enforcing, but 'restorecon' was not found to label the installed service binary and unit."
                );
            }

            warnings.Add(
                "SELinux is Permissive, but 'restorecon' was not found to relabel service files."
            );
            return;
        }

        if (restoreconResult.ExitCode != 0)
        {
            string details = FirstNonEmpty(
                restoreconResult.StandardError,
                restoreconResult.StandardOutput
            );
            if (isEnforcing)
            {
                throw new CliCommandException(
                    ExitCodes.PermissionDenied,
                    $"SELinux context restoration failed under Enforcing mode: {details}"
                );
            }

            warnings.Add($"SELinux restorecon failed under Permissive mode: {details}");
        }
    }

    private async Task WaitForActiveAsync(
        TimeSpan timeout,
        CancellationToken ct
    )
    {
        long startTimestamp = Stopwatch.GetTimestamp();
        while (true)
        {
            Dictionary<string, string> props = await QueryPropertiesAsync(
                ["ActiveState", "SubState", "MainPID", "NRestarts"],
                ct
            );

            string activeState = GetProperty(props, "ActiveState");
            string subState = GetProperty(props, "SubState");
            string nRestartsRaw = GetProperty(props, "NRestarts");
            int.TryParse(nRestartsRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int nRestarts);

            if (string.Equals(activeState, "active", StringComparison.OrdinalIgnoreCase)
                && string.Equals(subState, "running", StringComparison.OrdinalIgnoreCase)
                && nRestarts == 0)
            {
                return;
            }

            bool isFailed = string.Equals(activeState, "failed", StringComparison.OrdinalIgnoreCase);
            bool isAutoRestart =
                string.Equals(activeState, "activating", StringComparison.OrdinalIgnoreCase)
                && string.Equals(subState, "auto-restart", StringComparison.OrdinalIgnoreCase);

            if (isFailed || isAutoRestart || nRestarts > 0)
            {
                string? logs = await TryGetRecentJournalLogsAsync(ct);
                string message = isFailed
                    ? $"Service {UnitName} entered failed state (SubState={subState})."
                    : $"Service {UnitName} crashed or restarted during startup (ActiveState={activeState}, SubState={subState}, NRestarts={nRestarts}).";
                throw new CliCommandException(
                    ExitCodes.GeneralError,
                    message,
                    logs
                );
            }

            if (Stopwatch.GetElapsedTime(startTimestamp) >= timeout)
            {
                string? logs = await TryGetRecentJournalLogsAsync(ct);
                throw new CliCommandException(
                    ExitCodes.Timeout,
                    $"Timed out after {StoreHelper.FormatSeconds(timeout)}s waiting for {UnitName} to reach active/running (last state: {activeState}/{subState}).",
                    logs
                );
            }

            await Task.Delay(_pollInterval, ct);
        }
    }

    private async Task<string?> TryGetRecentJournalLogsAsync(CancellationToken ct)
    {
        ProcessResult? result = await RunOptionalProcessAsync(
            "journalctl",
            ["-u", UnitName, "-n", CrashLogLines.ToString(CultureInfo.InvariantCulture), "--no-pager"],
            ct
        );

        if (result is null || result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            return null;
        }

        return result.StandardOutput.Trim();
    }

    private async Task<Dictionary<string, string>> QueryPropertiesAsync(
        IReadOnlyList<string> propertyNames,
        CancellationToken ct
    )
    {
        List<string> args = ["show", UnitName];
        foreach (string property in propertyNames)
        {
            args.Add("-p");
            args.Add(property);
        }

        ProcessResult result = await RunSystemctlAsync(args, ct);
        Dictionary<string, string> properties = new(StringComparer.OrdinalIgnoreCase);
        foreach (string rawLine in result.StandardOutput.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            int eqIndex = line.IndexOf('=');
            if (eqIndex <= 0)
            {
                continue;
            }

            string key = line[..eqIndex].Trim();
            string value = line[(eqIndex + 1)..];
            properties[key] = value;
        }

        return properties;
    }

    private async Task<ProcessResult> RunSystemctlAsync(
        IReadOnlyList<string> subArguments,
        CancellationToken ct
    )
    {
        ProcessResult result = await RunSystemctlAllowFailureAsync(subArguments, ct);
        if (result.ExitCode != 0)
        {
            string details = FirstNonEmpty(result.StandardError, result.StandardOutput);
            throw new CliCommandException(
                ExitCodes.GeneralError,
                $"systemctl {string.Join(' ', subArguments)} failed (exit {result.ExitCode}): {details}"
            );
        }

        return result;
    }

    private Task<ProcessResult> RunSystemctlAllowFailureAsync(
        IReadOnlyList<string> subArguments,
        CancellationToken ct
    ) =>
        _processRunner.RunAsync("systemctl", subArguments, ct: ct);

    private async Task<ProcessResult?> RunOptionalProcessAsync(
        string programName,
        IReadOnlyList<string> arguments,
        CancellationToken ct
    )
    {
        try
        {
            return await _processRunner.RunAsync(programName, arguments, ct: ct);
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    private void EnsurePrivileged()
    {
        if (!_isPrivilegedProcess())
        {
            throw new UnauthorizedAccessException(
                "System service management requires root privileges. Re-run with sudo."
            );
        }
    }

    internal static string BuildSystemUnitContent(
        string binaryPath,
        string configPath,
        bool isConfigDirectory,
        string stateDirectory,
        bool includeStateDirectoryDirective
    )
    {
        string configFlag = isConfigDirectory ? "-C" : "-c";
        var sb = new StringBuilder();
        sb.Append("[Unit]\n");
        sb.Append("Description=Sheath sing-box service\n");
        sb.Append("After=network-online.target nss-lookup.target\n");
        sb.Append("Wants=network-online.target\n");
        sb.Append('\n');
        sb.Append("[Service]\n");
        sb.Append("Type=simple\n");
        sb.Append(
            "AmbientCapabilities=CAP_NET_ADMIN CAP_NET_RAW CAP_NET_BIND_SERVICE CAP_SYS_PTRACE CAP_DAC_READ_SEARCH\n"
        );
        sb.Append(
            "CapabilityBoundingSet=CAP_NET_ADMIN CAP_NET_RAW CAP_NET_BIND_SERVICE CAP_SYS_PTRACE CAP_DAC_READ_SEARCH\n"
        );
        if (includeStateDirectoryDirective)
        {
            sb.Append("StateDirectory=sheath\n");
        }

        sb.Append(
            $"ExecStart={FormatSystemdArg(binaryPath)} run {configFlag} {FormatSystemdArg(configPath)} -D {FormatSystemdArg(stateDirectory)}\n"
        );
        sb.Append("Restart=on-failure\n");
        sb.Append("RestartSec=5s\n");
        sb.Append('\n');
        sb.Append("[Install]\n");
        sb.Append("WantedBy=multi-user.target\n");
        return sb.ToString();
    }

    private static string FormatSystemdArg(string value)
    {
        if (!value.Any(char.IsWhiteSpace) && !value.Contains('"', StringComparison.Ordinal))
        {
            return value;
        }

        string escaped = value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }

    private static Task WriteTextAtomicAsync(
        string destinationPath,
        string content,
        UnixFileMode? fileUnixMode = null,
        UnixFileMode? directoryUnixMode = null,
        CancellationToken ct = default
    ) =>
        StoreHelper.WriteAsync(
            destinationPath,
            (tempPath, token) => File.WriteAllTextAsync(tempPath, content, token),
            fileUnixMode,
            directoryUnixMode,
            ct
        );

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

    private static bool IsStoppedState(string activeState) =>
        string.Equals(activeState, "inactive", StringComparison.OrdinalIgnoreCase)
        || string.Equals(activeState, "failed", StringComparison.OrdinalIgnoreCase)
        || string.IsNullOrWhiteSpace(activeState);

    private static string GetProperty(Dictionary<string, string> props, string key) =>
        props.TryGetValue(key, out string? value) ? value : string.Empty;

    private static string FirstNonEmpty(string primary, string fallback) =>
        !string.IsNullOrWhiteSpace(primary) ? primary.Trim() : fallback.Trim();
}