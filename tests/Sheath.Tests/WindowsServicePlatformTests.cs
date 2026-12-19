using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Sheath.Cli;
using Sheath.Core;
using Sheath.Platform;
using Sheath.Platform.Windows;

namespace Sheath.Tests;

public sealed class WindowsServicePlatformTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly SheathPaths _paths;

    public WindowsServicePlatformTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sheath-win-svc-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _paths = SheathPaths.CreateForPlatform(
            isWindows: true,
            programDataDir: Path.Combine(_tempRoot, "ProgramData"),
            dataRoot: Path.Combine(_tempRoot, "LocalAppData", "sheath"),
            configRoot: Path.Combine(_tempRoot, "AppData", "sheath")
        );
    }

    public void Dispose()
    {
        if (!Directory.Exists(_tempRoot))
        {
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            RestoreCurrentUserFullControl(_tempRoot);
        }

        Directory.Delete(_tempRoot, recursive: true);
    }

    [Fact]
    public async Task WriteOperations_WhenNotPrivileged_ThrowPermissionDeniedWithElevationHint()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var scm = new FakeWindowsScmClient();
        var platform = CreatePlatform(scm, isPrivileged: false);

        string corePath = await CreateFileAsync("sing-box.exe", "core", ct);
        string configPath = await CreateFileAsync("config.json", "{}", ct);

        CliCommandException installEx = await Assert.ThrowsAsync<CliCommandException>(() =>
            platform.InstallAsync(new ServiceInstallRequest(corePath, configPath, false, null, true), ct)
        );
        Assert.Equal(ExitCodes.PermissionDenied, installEx.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(installEx.Hint));

        CliCommandException removeEx = await Assert.ThrowsAsync<CliCommandException>(() =>
            platform.RemoveAsync(ct)
        );
        Assert.Equal(ExitCodes.PermissionDenied, removeEx.ExitCode);

        CliCommandException startEx = await Assert.ThrowsAsync<CliCommandException>(() =>
            platform.StartAsync(TimeSpan.FromSeconds(5), false, ct)
        );
        Assert.Equal(ExitCodes.PermissionDenied, startEx.ExitCode);

        CliCommandException stopEx = await Assert.ThrowsAsync<CliCommandException>(() =>
            platform.StopAsync(TimeSpan.FromSeconds(5), false, false, ct)
        );
        Assert.Equal(ExitCodes.PermissionDenied, stopEx.ExitCode);

        CliCommandException restartEx = await Assert.ThrowsAsync<CliCommandException>(() =>
            platform.RestartAsync(TimeSpan.FromSeconds(5), false, ct)
        );
        Assert.Equal(ExitCodes.PermissionDenied, restartEx.ExitCode);
    }

    [Fact]
    public async Task InstallAsync_MissingHostBinary_ThrowsGeneralError()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var scm = new FakeWindowsScmClient();
        var platform = CreatePlatform(
            scm,
            isPrivileged: true,
            hostBinaryLocator: () => Path.Combine(_tempRoot, "missing-sheath-host.exe")
        );

        string corePath = await CreateFileAsync("sing-box.exe", "core", ct);
        string configPath = await CreateFileAsync("config.json", "{}", ct);

        CliCommandException ex = await Assert.ThrowsAsync<CliCommandException>(() =>
            platform.InstallAsync(new ServiceInstallRequest(corePath, configPath, false, null, true), ct)
        );

        Assert.Equal(ExitCodes.GeneralError, ex.ExitCode);
        Assert.Contains("sheath-host.exe", ex.Message, StringComparison.Ordinal);
        Assert.Contains("incomplete", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InstallAsync_FreshInstall_CopiesBinariesMirrorsConfigHardensAclsAndRegistersScm()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("InstallAsync hardens Windows ACLs and requires Windows.");
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        var scm = new FakeWindowsScmClient();

        string corePath = await CreateFileAsync("src-sing-box.exe", "core-v1", ct);
        string hostPath = await CreateFileAsync("sheath-host.exe", "host-v1", ct);
        string configPath = await CreateFileAsync("config.json", "{\"log\":{}}", ct);

        var platform = CreatePlatform(
            scm,
            isPrivileged: true,
            hostBinaryLocator: () => hostPath
        );

        ServiceInstallOutcome outcome = await platform.InstallAsync(
            new ServiceInstallRequest(corePath, configPath, IsConfigDirectory: false, StateDirectory: null, Enable: true),
            ct
        );

        Assert.Equal(WindowsServicePlatform.UnitIdentifier, outcome.UnitFilePath);
        Assert.Equal(_paths.SystemServiceBinaryPath, outcome.EffectiveBinaryPath);
        Assert.Equal(Path.Combine(_paths.SystemConfigDir, "config.json"), outcome.EffectiveConfigPath);
        Assert.Equal(_paths.SystemDefaultStateDir, outcome.EffectiveStateDirectory);
        Assert.True(outcome.Enabled);
        Assert.Single(outcome.Warnings);
        Assert.Contains("sheath service start", outcome.Warnings[0], StringComparison.Ordinal);

        Assert.True(new DirectoryInfo(_paths.SystemScopeLibDir).GetAccessControl().AreAccessRulesProtected);
        Assert.Equal("core-v1", await File.ReadAllTextAsync(_paths.SystemServiceBinaryPath, ct));
        Assert.Equal("host-v1", await File.ReadAllTextAsync(_paths.SystemServiceHostBinaryPath, ct));
        Assert.Equal("{\"log\":{}}", await File.ReadAllTextAsync(outcome.EffectiveConfigPath, ct));
        Assert.True(Directory.Exists(_paths.SystemDefaultStateDir));

        Assert.NotNull(scm.LastRegisteredService);
        Assert.Equal("sheath", scm.LastRegisteredService.ServiceName);
        Assert.Equal(
            $"\"{_paths.SystemServiceHostBinaryPath}\" --manifest \"{_paths.SystemServiceManifestPath}\"",
            scm.LastRegisteredService.BinaryPathName
        );
        Assert.True(scm.LastRegisteredService.AutoStart);
        Assert.Equal(WindowsServicePlatform.RestartDelayMs, scm.LastRegisteredService.RestartDelayMs);
        Assert.Equal(WindowsServicePlatform.ResetPeriodSeconds, scm.LastRegisteredService.ResetPeriodSeconds);
    }

    [Fact]
    public async Task InstallAsync_UpgradeWhileRunning_StopsFirstAndSupportsReinstallingMirroredConfig()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("InstallAsync hardens Windows ACLs and requires Windows.");
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        var scm = new FakeWindowsScmClient();
        scm.SetStatus(new WindowsServiceStatusSnapshot(
            Exists: true,
            State: WindowsServiceState.Running,
            ProcessId: 1234,
            Win32ExitCode: 0,
            ServiceSpecificExitCode: 0,
            StartType: WindowsServiceStartType.AutoStart
        ));
        scm.OnSendControl = (_, code) =>
        {
            if (code == 1U)
            {
                scm.SetStatus(new WindowsServiceStatusSnapshot(
                    Exists: true,
                    State: WindowsServiceState.Stopped,
                    ProcessId: null,
                    Win32ExitCode: 0,
                    ServiceSpecificExitCode: 0,
                    StartType: WindowsServiceStartType.AutoStart
                ));
            }
        };

        string corePath = await CreateFileAsync("src-sing-box.exe", "core-v2", ct);
        string hostPath = await CreateFileAsync("sheath-host.exe", "host-v2", ct);

        Directory.CreateDirectory(_paths.SystemConfigDir);
        string existingMirroredConfig = Path.Combine(_paths.SystemConfigDir, "config.json");
        await File.WriteAllTextAsync(existingMirroredConfig, "{\"existing\":true}", ct);

        var platform = CreatePlatform(scm, isPrivileged: true, hostBinaryLocator: () => hostPath);

        ServiceInstallOutcome outcome = await platform.InstallAsync(
            new ServiceInstallRequest(corePath, existingMirroredConfig, IsConfigDirectory: false, StateDirectory: null, Enable: false),
            ct
        );

        Assert.Contains("control:1", scm.Calls);
        Assert.False(outcome.Enabled);
        Assert.Equal("{\"existing\":true}", await File.ReadAllTextAsync(existingMirroredConfig, ct));
        Assert.Contains("stopped for upgrade", outcome.Warnings[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RemoveAsync_StopsRunningServiceDeletesScmAndCleansFilesWhilePreservingStateDir()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var scm = new FakeWindowsScmClient();
        scm.SetStatus(new WindowsServiceStatusSnapshot(
            Exists: true,
            State: WindowsServiceState.Running,
            ProcessId: 4321,
            Win32ExitCode: 0,
            ServiceSpecificExitCode: 0,
            StartType: WindowsServiceStartType.AutoStart
        ));
        scm.OnSendControl = (_, _) =>
        {
            scm.SetStatus(new WindowsServiceStatusSnapshot(
                Exists: true,
                State: WindowsServiceState.Stopped,
                ProcessId: null,
                Win32ExitCode: 0,
                ServiceSpecificExitCode: 0,
                StartType: WindowsServiceStartType.AutoStart
            ));
        };

        Directory.CreateDirectory(_paths.SystemScopeLibexecDir);
        Directory.CreateDirectory(_paths.SystemConfigDir);
        Directory.CreateDirectory(_paths.SystemDefaultStateDir);
        await File.WriteAllTextAsync(_paths.SystemServiceBinaryPath, "core", ct);
        await File.WriteAllTextAsync(_paths.SystemServiceHostBinaryPath, "host", ct);
        await File.WriteAllTextAsync(Path.Combine(_paths.SystemConfigDir, "config.json"), "{}", ct);
        string stateFile = Path.Combine(_paths.SystemDefaultStateDir, "cache.db");
        await File.WriteAllTextAsync(stateFile, "keep-me", ct);

        var platform = CreatePlatform(scm, isPrivileged: true);
        await platform.RemoveAsync(ct);

        Assert.Contains("control:1", scm.Calls);
        Assert.Contains("delete", scm.Calls);
        Assert.False(File.Exists(_paths.SystemServiceBinaryPath));
        Assert.False(File.Exists(_paths.SystemServiceHostBinaryPath));
        Assert.False(Directory.Exists(_paths.SystemConfigDir));
        Assert.True(File.Exists(stateFile));
    }

    [Fact]
    public async Task StartAsync_PollsUntilRunning_AndHandlesCrashAndTimeoutWithTailLogs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // 1. Success after StartPending -> Running
        var okScm = new FakeWindowsScmClient();
        okScm.EnqueueStatus(new WindowsServiceStatusSnapshot(true, WindowsServiceState.StartPending, 100, 0, 0, WindowsServiceStartType.AutoStart));
        okScm.EnqueueStatus(new WindowsServiceStatusSnapshot(true, WindowsServiceState.Running, 100, 0, 0, WindowsServiceStartType.AutoStart));

        var okPlatform = CreatePlatform(okScm, isPrivileged: true);
        await okPlatform.StartAsync(TimeSpan.FromSeconds(5), noWait: false, ct);
        Assert.Contains("start", okScm.Calls);

        // 2. Crash during startup (Stopped with non-zero exit code)
        Directory.CreateDirectory(_paths.SystemDefaultStateDir);
        string logFile = Path.Combine(_paths.SystemDefaultStateDir, "sing-box.log");
        await File.WriteAllTextAsync(logFile, "[sheath-host] sing-box exited with code 2\n", ct);

        var crashScm = new FakeWindowsScmClient();
        crashScm.SetStatus(new WindowsServiceStatusSnapshot(true, WindowsServiceState.Stopped, null, 1066, 2, WindowsServiceStartType.AutoStart));
        var crashPlatform = CreatePlatform(crashScm, isPrivileged: true);

        CliCommandException crashEx = await Assert.ThrowsAsync<CliCommandException>(() =>
            crashPlatform.StartAsync(TimeSpan.FromSeconds(5), noWait: false, ct)
        );
        Assert.Equal(ExitCodes.GeneralError, crashEx.ExitCode);
        Assert.Contains("sing-box exited with code 2", crashEx.Hint, StringComparison.Ordinal);

        // 3. Timeout
        await File.WriteAllTextAsync(logFile, "still starting...\n", ct);
        var timeoutScm = new FakeWindowsScmClient();
        timeoutScm.SetStatus(new WindowsServiceStatusSnapshot(true, WindowsServiceState.StartPending, 200, 0, 0, WindowsServiceStartType.AutoStart));
        var timeoutPlatform = CreatePlatform(timeoutScm, isPrivileged: true);

        CliCommandException timeoutEx = await Assert.ThrowsAsync<CliCommandException>(() =>
            timeoutPlatform.StartAsync(TimeSpan.FromMilliseconds(40), noWait: false, ct)
        );
        Assert.Equal(ExitCodes.Timeout, timeoutEx.ExitCode);
        Assert.Contains("still starting...", timeoutEx.Hint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StopAsync_ForceSendsControl128AndFallsBackToKillProcessTree()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var scm = new FakeWindowsScmClient();
        scm.SetStatus(new WindowsServiceStatusSnapshot(true, WindowsServiceState.Running, 7777, 0, 0, WindowsServiceStartType.AutoStart));

        int? killedPid = null;
        var platform = CreatePlatform(
            scm,
            isPrivileged: true,
            killProcessTree: pid => killedPid = pid
        );

        await platform.StopAsync(TimeSpan.FromMilliseconds(40), noWait: false, force: true, ct);

        Assert.Contains("control:128", scm.Calls);
        Assert.Equal(7777, killedPid);
    }

    [Fact]
    public async Task GetStatusAsync_AndStreamLogsAsync_WorkWithoutAdminAndNeverFabricateRestartCount()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_paths.SystemDefaultStateDir);
        string logFile = Path.Combine(_paths.SystemDefaultStateDir, "sing-box.log");
        await File.WriteAllTextAsync(logFile, "line-a\nline-b\nline-c\n", ct);

        var scm = new FakeWindowsScmClient();
        scm.SetStatus(new WindowsServiceStatusSnapshot(
            Exists: true,
            State: WindowsServiceState.Running,
            ProcessId: Environment.ProcessId,
            Win32ExitCode: 0,
            ServiceSpecificExitCode: 0,
            StartType: WindowsServiceStartType.DemandStart
        ));

        using var logWriter = new StringWriter();
        var platform = CreatePlatform(
            scm,
            isPrivileged: false,
            logOutput: logWriter
        );

        ServiceStatusInfo status = await platform.GetStatusAsync(ct);
        Assert.True(status.IsInstalled);
        Assert.Equal("loaded", status.LoadState);
        Assert.Equal("active", status.ActiveState);
        Assert.Equal("running", status.SubState);
        Assert.Equal("manual", status.UnitFileState);
        Assert.Equal(Environment.ProcessId, status.MainPid);
        Assert.False(string.IsNullOrWhiteSpace(status.ActiveEnterTimestamp));
        Assert.Null(status.RestartCount);

        int exitCode = await platform.StreamLogsAsync(follow: false, lines: 2, ct);
        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal("line-b\nline-c\n", logWriter.ToString());
    }

    private WindowsServicePlatform CreatePlatform(
        FakeWindowsScmClient scm,
        bool isPrivileged,
        Func<string?>? hostBinaryLocator = null,
        TextWriter? logOutput = null,
        Action<int>? killProcessTree = null
    ) =>
        new(
            _paths,
            scmClient: scm,
            isPrivileged: () => isPrivileged,
            hostBinaryLocator: hostBinaryLocator,
            pollInterval: TimeSpan.FromMilliseconds(5),
            logOutput: logOutput ?? TextWriter.Null,
            killProcessTree: killProcessTree
        );

    [SupportedOSPlatform("windows")]
    private static void RestoreCurrentUserFullControl(string rootPath)
    {
        SecurityIdentifier? currentUser = WindowsIdentity.GetCurrent().User;
        if (currentUser is null)
        {
            return;
        }

        DirectoryInfo root = new(rootPath);
        DirectorySecurity rootSecurity = new();
        rootSecurity.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
        rootSecurity.AddAccessRule(
            new FileSystemAccessRule(
                currentUser,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow
            )
        );
        root.SetAccessControl(rootSecurity);

        foreach (
            FileSystemInfo entry in root.EnumerateFileSystemInfos(
                "*",
                new EnumerationOptions { RecurseSubdirectories = true }
            )
        )
        {
            if (entry is DirectoryInfo dir)
            {
                DirectorySecurity dirSec = new();
                dirSec.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
                dir.SetAccessControl(dirSec);
            }
            else if (entry is FileInfo file)
            {
                FileSecurity fileSec = new();
                fileSec.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
                file.SetAccessControl(fileSec);
            }
        }
    }

    private async Task<string> CreateFileAsync(string name, string content, CancellationToken ct)
    {
        string path = Path.Combine(_tempRoot, name);
        await File.WriteAllTextAsync(path, content, ct);
        return path;
    }

    private sealed record RegisteredServiceRecord(
        string ServiceName,
        string DisplayName,
        string Description,
        string BinaryPathName,
        bool AutoStart,
        uint RestartDelayMs,
        uint ResetPeriodSeconds
    );

    private sealed class FakeWindowsScmClient : IWindowsScmClient
    {
        private readonly Queue<WindowsServiceStatusSnapshot> _queuedStatuses = new();
        private WindowsServiceStatusSnapshot _currentStatus = new(
            Exists: false,
            State: WindowsServiceState.Stopped,
            ProcessId: null,
            Win32ExitCode: 0,
            ServiceSpecificExitCode: 0,
            StartType: WindowsServiceStartType.Other
        );

        public List<string> Calls { get; } = [];
        public RegisteredServiceRecord? LastRegisteredService { get; private set; }
        public Action<string, uint>? OnSendControl { get; set; }

        public void SetStatus(WindowsServiceStatusSnapshot status) => _currentStatus = status;

        public void EnqueueStatus(WindowsServiceStatusSnapshot status) => _queuedStatuses.Enqueue(status);

        public bool ServiceExists(string serviceName)
        {
            Calls.Add($"exists:{serviceName}");
            return _currentStatus.Exists;
        }

        public void CreateOrUpdateService(
            string serviceName,
            string displayName,
            string description,
            string binaryPathName,
            bool autoStart,
            uint restartDelayMs,
            uint resetPeriodSeconds
        )
        {
            Calls.Add($"register:{serviceName}");
            LastRegisteredService = new RegisteredServiceRecord(
                serviceName,
                displayName,
                description,
                binaryPathName,
                autoStart,
                restartDelayMs,
                resetPeriodSeconds
            );
            _currentStatus = new WindowsServiceStatusSnapshot(
                Exists: true,
                State: WindowsServiceState.Stopped,
                ProcessId: null,
                Win32ExitCode: 0,
                ServiceSpecificExitCode: 0,
                StartType: autoStart ? WindowsServiceStartType.AutoStart : WindowsServiceStartType.DemandStart
            );
        }

        public void DeleteService(string serviceName)
        {
            Calls.Add("delete");
            _currentStatus = _currentStatus with { Exists = false, State = WindowsServiceState.Stopped, ProcessId = null };
        }

        public void StartService(string serviceName)
        {
            Calls.Add("start");
        }

        public void SendControl(string serviceName, uint controlCode)
        {
            Calls.Add($"control:{controlCode}");
            OnSendControl?.Invoke(serviceName, controlCode);
        }

        public WindowsServiceStatusSnapshot QueryStatus(string serviceName)
        {
            if (_queuedStatuses.Count > 0)
            {
                _currentStatus = _queuedStatuses.Dequeue();
            }

            return _currentStatus;
        }
    }
}
