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
    internal const string DefaultSysusersConfPath = "/usr/lib/sysusers.d/sheath.conf";
    private const string ServiceUserName = "sing-box";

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

    private readonly SheathPaths _paths;
    private readonly IProcessRunner _processRunner;
    private readonly IProcessPlatform _processPlatform;
    private readonly Func<bool> _isPrivilegedProcess;
    private readonly Func<string?> _getCurrentUser;
    private readonly string _sysusersConfPath;
    private readonly TimeSpan _pollInterval;

    public LinuxServicePlatform(
        SheathPaths paths,
        IProcessRunner processRunner,
        IProcessPlatform processPlatform,
        Func<bool>? isPrivilegedProcess = null,
        Func<string?>? getCurrentUser = null,
        string? sysusersConfPath = null,
        TimeSpan? pollInterval = null
    )
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(processRunner);
        ArgumentNullException.ThrowIfNull(processPlatform);

        _paths = paths;
        _processRunner = processRunner;
        _processPlatform = processPlatform;
        _isPrivilegedProcess = isPrivilegedProcess ?? (static () => Environment.IsPrivilegedProcess);
        _getCurrentUser = getCurrentUser ?? (static () => Environment.UserName);
        _sysusersConfPath = string.IsNullOrWhiteSpace(sysusersConfPath)
            ? DefaultSysusersConfPath
            : sysusersConfPath;
        _pollInterval = pollInterval is { } interval && interval > TimeSpan.Zero
            ? interval
            : DefaultPollInterval;
    }

    public bool IsUnitInstalled(ServiceScope scope) => File.Exists(GetUnitPath(scope));

    public async Task<ServiceInstallOutcome> InstallAsync(
        ServiceInstallRequest request,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.CoreBinaryPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ConfigPath);

        if (!File.Exists(request.CoreBinaryPath))
        {
            throw new CliCommandException(
                ExitCodes.GeneralError,
                $"Core binary not found: {request.CoreBinaryPath}"
            );
        }

        return request.Scope switch
        {
            ServiceScope.System => await InstallSystemAsync(request, ct),
            ServiceScope.User => await InstallUserAsync(request, ct),
            _ => throw new ArgumentOutOfRangeException(
                nameof(request),
                request.Scope,
                "Unsupported service scope."
            ),
        };
    }

    public async Task RemoveAsync(ServiceScope scope, CancellationToken ct = default)
    {
        EnsureScopeOperationAllowed(scope, isReadOnly: false);

        await RunSystemctlAllowFailureAsync(scope, ["stop", UnitName], ct);
        await RunSystemctlAllowFailureAsync(scope, ["disable", UnitName], ct);

        StoreHelper.TryDeleteFile(GetUnitPath(scope));
        if (scope == ServiceScope.System)
        {
            StoreHelper.TryDeleteFile(_paths.SystemServiceBinaryPath);
            StoreHelper.TryDeleteFile(_sysusersConfPath);
        }

        await RunSystemctlAsync(scope, ["daemon-reload"], ct);
    }

    public async Task StartAsync(
        ServiceScope scope,
        TimeSpan timeout,
        bool noWait,
        CancellationToken ct = default
    )
    {
        EnsureScopeOperationAllowed(scope, isReadOnly: false);

        await RunSystemctlAsync(scope, ["start", UnitName], ct);
        if (!noWait)
        {
            await WaitForActiveAsync(scope, timeout, ct);
        }
    }

    public async Task RestartAsync(
        ServiceScope scope,
        TimeSpan timeout,
        bool noWait,
        CancellationToken ct = default
    )
    {
        EnsureScopeOperationAllowed(scope, isReadOnly: false);

        await RunSystemctlAsync(scope, ["restart", UnitName], ct);
        if (!noWait)
        {
            await WaitForActiveAsync(scope, timeout, ct);
        }
    }

    public async Task StopAsync(
        ServiceScope scope,
        TimeSpan timeout,
        bool noWait,
        bool force,
        CancellationToken ct = default
    )
    {
        EnsureScopeOperationAllowed(scope, isReadOnly: false);

        if (force)
        {
            await RunSystemctlAllowFailureAsync(
                scope,
                ["kill", "--signal=SIGKILL", UnitName],
                ct
            );
            await RunSystemctlAsync(scope, ["stop", UnitName], ct);
            return;
        }

        await RunSystemctlAsync(scope, ["stop", UnitName], ct);
        if (noWait)
        {
            return;
        }

        long startTimestamp = Stopwatch.GetTimestamp();
        while (true)
        {
            Dictionary<string, string> props = await QueryPropertiesAsync(
                scope,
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
                    scope,
                    ["kill", "--signal=SIGKILL", UnitName],
                    ct
                );
                throw new CliCommandException(
                    ExitCodes.Timeout,
                    $"Timed out after {FormatSeconds(timeout)}s waiting for {UnitName} to stop; sent SIGKILL."
                );
            }

            await Task.Delay(_pollInterval, ct);
        }
    }

    public async Task<ServiceStatusInfo> GetStatusAsync(
        ServiceScope scope,
        CancellationToken ct = default
    )
    {
        EnsureScopeOperationAllowed(scope, isReadOnly: true);

        Dictionary<string, string> props = await QueryPropertiesAsync(
            scope,
            [
                "LoadState",
                "ActiveState",
                "SubState",
                "UnitFileState",
                "MainPID",
                "ActiveEnterTimestamp",
            ],
            ct
        );

        string loadState = GetProperty(props, "LoadState");
        string activeState = GetProperty(props, "ActiveState");
        string subState = GetProperty(props, "SubState");
        string unitFileState = GetProperty(props, "UnitFileState");
        string mainPidRaw = GetProperty(props, "MainPID");
        string activeEnterRaw = GetProperty(props, "ActiveEnterTimestamp");

        int? mainPid =
            int.TryParse(mainPidRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid)
            && pid > 0
                ? pid
                : null;

        string? activeEnterTimestamp = string.IsNullOrWhiteSpace(activeEnterRaw)
            ? null
            : activeEnterRaw.Trim();

        bool isInstalled =
            IsUnitInstalled(scope)
            || (!string.IsNullOrWhiteSpace(loadState)
                && !string.Equals(loadState, "not-found", StringComparison.OrdinalIgnoreCase));

        return new ServiceStatusInfo(
            scope,
            isInstalled,
            loadState,
            activeState,
            subState,
            unitFileState,
            mainPid,
            activeEnterTimestamp
        );
    }

    public Task<int> StreamLogsAsync(
        ServiceScope scope,
        bool follow,
        int lines,
        CancellationToken ct = default
    )
    {
        EnsureScopeOperationAllowed(scope, isReadOnly: true);

        if (lines < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(lines),
                lines,
                "Line count must be non-negative."
            );
        }

        List<string> args = [];
        if (scope == ServiceScope.User)
        {
            args.Add("--user");
        }

        args.Add("-u");
        args.Add(UnitName);
        args.Add("-n");
        args.Add(lines.ToString(CultureInfo.InvariantCulture));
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

    private async Task<ServiceInstallOutcome> InstallSystemAsync(
        ServiceInstallRequest request,
        CancellationToken ct
    )
    {
        EnsureScopeOperationAllowed(ServiceScope.System, isReadOnly: false);

        List<string> warnings = [];

        await EnsureSystemServiceUserAsync(ct);

        StoreHelper.CopyReplace(
            request.CoreBinaryPath,
            _paths.SystemServiceBinaryPath,
            Mode0755,
            Mode0755
        );

        bool useDefaultStateDir = string.IsNullOrWhiteSpace(request.StateDirectory);
        string effectiveStateDir = useDefaultStateDir
            ? _paths.SystemDefaultStateDir
            : Path.GetFullPath(request.StateDirectory!);

        string unitContent = BuildSystemUnitContent(
            _paths.SystemServiceBinaryPath,
            request.ConfigPath,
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
            await ValidateDirectoryAccessibleAsServiceUserAsync(effectiveStateDir, warnings, ct);
        }

        IReadOnlyList<string> checkWarnings = await ValidateSystemConfigAsync(
            _paths.SystemServiceBinaryPath,
            request.ConfigPath,
            request.IsConfigDirectory,
            !useDefaultStateDir ? effectiveStateDir : null,
            ct
        );
        warnings.AddRange(checkWarnings);

        await RunSystemctlAsync(ServiceScope.System, ["daemon-reload"], ct);
        if (request.Enable)
        {
            await RunSystemctlAsync(ServiceScope.System, ["enable", UnitName], ct);
        }

        return new ServiceInstallOutcome(
            _paths.SystemSystemdUnitPath,
            _paths.SystemServiceBinaryPath,
            effectiveStateDir,
            request.Enable,
            warnings
        );
    }

    private async Task<ServiceInstallOutcome> InstallUserAsync(
        ServiceInstallRequest request,
        CancellationToken ct
    )
    {
        EnsureScopeOperationAllowed(ServiceScope.User, isReadOnly: false);

        List<string> warnings = [];

        string effectiveBinaryPath = request.CoreBinaryPath;
        string effectiveStateDir = string.IsNullOrWhiteSpace(request.StateDirectory)
            ? _paths.StateDir
            : Path.GetFullPath(request.StateDirectory!);

        Directory.CreateDirectory(effectiveStateDir);
        _processPlatform.EnsureStateDirectoryWritable(effectiveStateDir);

        string unitContent = BuildUserUnitContent(
            effectiveBinaryPath,
            request.ConfigPath,
            request.IsConfigDirectory,
            effectiveStateDir
        );

        await WriteTextAtomicAsync(_paths.UserSystemdUnitPath, unitContent, ct: ct);

        await RunSystemctlAsync(ServiceScope.User, ["daemon-reload"], ct);
        if (request.Enable)
        {
            await RunSystemctlAsync(ServiceScope.User, ["enable", UnitName], ct);
        }

        await CheckUserLingerAsync(warnings, ct);

        return new ServiceInstallOutcome(
            _paths.UserSystemdUnitPath,
            effectiveBinaryPath,
            effectiveStateDir,
            request.Enable,
            warnings
        );
    }

    private async Task EnsureSystemServiceUserAsync(CancellationToken ct)
    {
        ProcessResult idResult = await _processRunner.RunAsync("id", ["-u", ServiceUserName], ct: ct);
        if (idResult.ExitCode == 0)
        {
            return;
        }

        string sysusersContent = $"u {ServiceUserName} - \"sing-box service user\"\n";
        await WriteTextAtomicAsync(_sysusersConfPath, sysusersContent, Mode0644, Mode0755, ct);

        ProcessResult sysusersResult = await _processRunner.RunAsync(
            "systemd-sysusers",
            [_sysusersConfPath],
            ct: ct
        );
        if (sysusersResult.ExitCode != 0)
        {
            throw new CliCommandException(
                ExitCodes.GeneralError,
                $"Failed to create system user '{ServiceUserName}' with systemd-sysusers: {FirstNonEmpty(sysusersResult.StandardError, sysusersResult.StandardOutput)}"
            );
        }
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

    private async Task CheckUserLingerAsync(List<string> warnings, CancellationToken ct)
    {
        string? user = _getCurrentUser();
        if (string.IsNullOrWhiteSpace(user))
        {
            return;
        }

        ProcessResult? result = await RunOptionalProcessAsync(
            "loginctl",
            ["show-user", user, "-p", "Linger"],
            ct
        );
        if (result is null || result.ExitCode != 0)
        {
            return;
        }

        foreach (string line in result.StandardOutput.Split('\n'))
        {
            if (string.Equals(line.Trim(), "Linger=no", StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add(
                    $"User lingering is disabled (Linger=no) for '{user}'. The user service will stop on logout; run 'sudo loginctl enable-linger {user}' to keep it running."
                );
                break;
            }
        }
    }

    private async Task WaitForActiveAsync(
        ServiceScope scope,
        TimeSpan timeout,
        CancellationToken ct
    )
    {
        long startTimestamp = Stopwatch.GetTimestamp();
        while (true)
        {
            Dictionary<string, string> props = await QueryPropertiesAsync(
                scope,
                ["ActiveState", "SubState", "MainPID"],
                ct
            );

            string activeState = GetProperty(props, "ActiveState");
            string subState = GetProperty(props, "SubState");

            if (string.Equals(activeState, "active", StringComparison.OrdinalIgnoreCase)
                && string.Equals(subState, "running", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (string.Equals(activeState, "failed", StringComparison.OrdinalIgnoreCase))
            {
                throw new CliCommandException(
                    ExitCodes.GeneralError,
                    $"Service {UnitName} entered failed state (SubState={subState})."
                );
            }

            if (Stopwatch.GetElapsedTime(startTimestamp) >= timeout)
            {
                throw new CliCommandException(
                    ExitCodes.Timeout,
                    $"Timed out after {FormatSeconds(timeout)}s waiting for {UnitName} to reach active/running (last state: {activeState}/{subState})."
                );
            }

            await Task.Delay(_pollInterval, ct);
        }
    }

    private async Task<Dictionary<string, string>> QueryPropertiesAsync(
        ServiceScope scope,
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

        ProcessResult result = await RunSystemctlAsync(scope, args, ct);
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
        ServiceScope scope,
        IReadOnlyList<string> subArguments,
        CancellationToken ct
    )
    {
        ProcessResult result = await RunSystemctlAllowFailureAsync(scope, subArguments, ct);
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
        ServiceScope scope,
        IReadOnlyList<string> subArguments,
        CancellationToken ct
    )
    {
        List<string> args = scope == ServiceScope.User
            ? ["--user", .. subArguments]
            : [.. subArguments];

        return _processRunner.RunAsync("systemctl", args, ct: ct);
    }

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

    private void EnsureScopeOperationAllowed(ServiceScope scope, bool isReadOnly)
    {
        switch (scope)
        {
            case ServiceScope.System:
                if (!isReadOnly && !_isPrivilegedProcess())
                {
                    throw new UnauthorizedAccessException(
                        "System service management requires root privileges. Re-run with sudo."
                    );
                }
                break;

            case ServiceScope.User:
                _processPlatform.EnsureNotSudoInvocation();
                break;

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(scope),
                    scope,
                    "Unsupported service scope."
                );
        }
    }

    private string GetUnitPath(ServiceScope scope) =>
        scope switch
        {
            ServiceScope.System => _paths.SystemSystemdUnitPath,
            ServiceScope.User => _paths.UserSystemdUnitPath,
            _ => throw new ArgumentOutOfRangeException(
                nameof(scope),
                scope,
                "Unsupported service scope."
            ),
        };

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
        sb.AppendLine("[Unit]");
        sb.AppendLine("Description=Sheath sing-box service");
        sb.AppendLine("After=network-online.target nss-lookup.target");
        sb.AppendLine("Wants=network-online.target");
        sb.AppendLine();
        sb.AppendLine("[Service]");
        sb.AppendLine("Type=simple");
        sb.AppendLine($"User={ServiceUserName}");
        sb.AppendLine("AmbientCapabilities=CAP_NET_ADMIN CAP_NET_RAW CAP_NET_BIND_SERVICE");
        sb.AppendLine("CapabilityBoundingSet=CAP_NET_ADMIN CAP_NET_RAW CAP_NET_BIND_SERVICE");
        sb.AppendLine("NoNewPrivileges=yes");
        if (includeStateDirectoryDirective)
        {
            sb.AppendLine("StateDirectory=sheath");
        }
        sb.AppendLine(
            $"ExecStart={FormatSystemdArg(binaryPath)} run {configFlag} {FormatSystemdArg(configPath)} -D {FormatSystemdArg(stateDirectory)}"
        );
        sb.AppendLine("Restart=on-failure");
        sb.AppendLine("RestartSec=5s");
        sb.AppendLine();
        sb.AppendLine("[Install]");
        sb.AppendLine("WantedBy=multi-user.target");
        return sb.ToString();
    }

    internal static string BuildUserUnitContent(
        string binaryPath,
        string configPath,
        bool isConfigDirectory,
        string stateDirectory
    )
    {
        string configFlag = isConfigDirectory ? "-C" : "-c";
        var sb = new StringBuilder();
        sb.AppendLine("[Unit]");
        sb.AppendLine("Description=Sheath sing-box user service");
        sb.AppendLine("After=network-online.target nss-lookup.target");
        sb.AppendLine("Wants=network-online.target");
        sb.AppendLine();
        sb.AppendLine("[Service]");
        sb.AppendLine("Type=simple");
        sb.AppendLine(
            $"ExecStart={FormatSystemdArg(binaryPath)} run {configFlag} {FormatSystemdArg(configPath)} -D {FormatSystemdArg(stateDirectory)}"
        );
        sb.AppendLine("Restart=on-failure");
        sb.AppendLine("RestartSec=5s");
        sb.AppendLine();
        sb.AppendLine("[Install]");
        sb.AppendLine("WantedBy=default.target");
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
            (tempPath, token) => File.WriteAllTextAsync(tempPath, content, Encoding.UTF8, token),
            fileUnixMode,
            directoryUnixMode,
            ct
        );

    public async Task<IReadOnlyList<string>> ValidateSystemConfigAsync(
        string coreBinaryPath,
        string configPath,
        bool isConfigDirectory,
        string? workingDirectory,
        CancellationToken ct = default
    )
    {
        List<string> warnings = [];
        List<string> args =
        [
            "-u",
            ServiceUserName,
            "--",
            coreBinaryPath,
            "check",
            isConfigDirectory ? "-C" : "-c",
            configPath,
        ];

        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            args.Add("-D");
            args.Add(workingDirectory);
        }

        ProcessResult? result = await RunOptionalProcessAsync("runuser", args, ct);
        if (result is null)
        {
            warnings.Add(
                $"'runuser' was not found; skipped running 'sing-box check' as service user '{ServiceUserName}'."
            );
            return warnings;
        }

        if (result.ExitCode != 0)
        {
            string details = FirstNonEmpty(result.StandardError, result.StandardOutput);
            throw new CliCommandException(
                ExitCodes.ConfigCheckFailed,
                $"Configuration check as service user '{ServiceUserName}' failed.",
                string.IsNullOrWhiteSpace(details) ? null : details
            );
        }

        return warnings;
    }

    private async Task ValidateDirectoryAccessibleAsServiceUserAsync(
        string stateDir,
        List<string> warnings,
        CancellationToken ct
    )
    {
        ProcessResult? result = await RunOptionalProcessAsync(
            "runuser",
            ["-u", ServiceUserName, "--", "test", "-w", stateDir, "-a", "-x", stateDir],
            ct
        );
        if (result is null)
        {
            _processPlatform.EnsureStateDirectoryWritable(stateDir);
            warnings.Add(
                $"'runuser' was not found; could not verify write/execute access to '{stateDir}' as '{ServiceUserName}'."
            );
            return;
        }

        if (result.ExitCode != 0)
        {
            throw new CliCommandException(
                ExitCodes.PermissionDenied,
                $"State directory '{stateDir}' is not writable or traversable by service user '{ServiceUserName}'.",
                $"Ensure '{ServiceUserName}' has execute (x) permission on parent directories and write (w) permission on '{stateDir}'."
            );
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

    private static string FormatSeconds(TimeSpan duration) =>
        duration.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture);
}
