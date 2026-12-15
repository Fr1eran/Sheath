using System.Diagnostics;
using System.Runtime.InteropServices;
using Sheath.Core;

namespace Sheath.Platform.Linux;

internal sealed partial class LinuxProcessPlatform : IProcessPlatform
{
    private const int SigInt = 2;
    private const int SigTerm = 15;
    private const int WOk = 2;
    private const int XOk = 1;
    private const int EPerm = 1;
    private const int EAcces = 13;
    private const int ERofs = 30;

    public bool IsSudoInvocation() =>
        IsSudoInvocation(Environment.IsPrivilegedProcess, Environment.GetEnvironmentVariable);

    internal static bool IsSudoInvocation(
        bool isPrivilegedProcess,
        Func<string, string?> getEnvironmentVariable
    ) =>
        isPrivilegedProcess
        && (!string.IsNullOrEmpty(getEnvironmentVariable("SUDO_UID"))
            || !string.IsNullOrEmpty(getEnvironmentVariable("DOAS_USER")));

    public void EnsureNotSudoInvocation()
    {
        if (IsSudoInvocation())
        {
            throw new UnauthorizedAccessException(
                "Running this command under sudo or doas is not supported. Run it as your normal user."
            );
        }
    }

    public SheathPaths ResolveCallerPaths(SheathPaths defaultPaths) =>
        ResolveCallerPaths(
            defaultPaths,
            Environment.IsPrivilegedProcess,
            Environment.GetEnvironmentVariable
        );

    internal static SheathPaths ResolveCallerPaths(
        SheathPaths defaultPaths,
        bool isPrivilegedProcess,
        Func<string, string?> getEnvironmentVariable,
        Func<string, string?>? tryGetentPasswd = null,
        Func<IEnumerable<string>>? readEtcPasswd = null
    )
    {
        ArgumentNullException.ThrowIfNull(defaultPaths);
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);

        if (!isPrivilegedProcess)
        {
            return defaultPaths;
        }

        string? callerKey =
            GetNonEmptyEnv(getEnvironmentVariable, "SUDO_UID")
            ?? GetNonEmptyEnv(getEnvironmentVariable, "SUDO_USER")
            ?? GetNonEmptyEnv(getEnvironmentVariable, "DOAS_USER");

        if (callerKey is null)
        {
            return defaultPaths;
        }

        string? xdgDataHome = GetNonEmptyEnv(getEnvironmentVariable, "XDG_DATA_HOME");
        string? xdgConfigHome = GetNonEmptyEnv(getEnvironmentVariable, "XDG_CONFIG_HOME");

        string? dataRoot = xdgDataHome is not null ? Path.Combine(xdgDataHome, "sheath") : null;
        string? configRoot = xdgConfigHome is not null ? Path.Combine(xdgConfigHome, "sheath") : null;

        if (dataRoot is null || configRoot is null)
        {
            string? homeDir = ResolveCallerHomeDirectory(
                callerKey,
                tryGetentPasswd ?? TryGetentPasswdLine,
                readEtcPasswd ?? ReadEtcPasswdLines
            );

            if (!string.IsNullOrWhiteSpace(homeDir))
            {
                dataRoot ??= Path.Combine(homeDir, ".local", "share", "sheath");
                configRoot ??= Path.Combine(homeDir, ".config", "sheath");
            }
        }

        if (dataRoot is null && configRoot is null)
        {
            return defaultPaths;
        }

        return new SheathPaths(
            dataRoot ?? defaultPaths.DataRoot,
            configRoot ?? defaultPaths.ConfigRoot
        );
    }

    public void EnsureStateDirectoryWritable(string stateDir)
    {
        if (!Directory.Exists(stateDir))
        {
            return;
        }

        if (Access(stateDir, WOk | XOk) != 0)
        {
            int errno = Marshal.GetLastPInvokeError();
            if (IsPermissionErrno(errno))
            {
                throw CreateUnwritableStateException(stateDir, stateDir);
            }
        }

        EnumerationOptions options = new()
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };

        foreach (string file in Directory.EnumerateFiles(stateDir, "*", options))
        {
            EnsureFileWritable(file, stateDir);
        }
    }

    private static void EnsureFileWritable(string filePath, string stateDir)
    {
        if (Access(filePath, WOk) != 0)
        {
            int errno = Marshal.GetLastPInvokeError();
            if (IsPermissionErrno(errno))
            {
                throw CreateUnwritableStateException(filePath, stateDir);
            }
        }
    }

    internal static ProcessStartInfo BuildForegroundStartInfo(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory
    )
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
        };

        foreach (string arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        return startInfo;
    }

    public async Task<int> RunForegroundAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        CancellationToken ct = default
    )
    {
        ProcessStartInfo startInfo = BuildForegroundStartInfo(
            executablePath,
            arguments,
            workingDirectory
        );

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException($"Cannot start process '{startInfo.FileName}'.");
        }

        int childPid = process.Id;

        void ForwardSignal(PosixSignalContext context, int signal)
        {
            context.Cancel = true;
            TryForwardSignal(childPid, signal);
        }

        using var sigIntReg = PosixSignalRegistration.Create(
            PosixSignal.SIGINT,
            context => ForwardSignal(context, SigInt)
        );
        using var sigTermReg = PosixSignalRegistration.Create(
            PosixSignal.SIGTERM,
            context => ForwardSignal(context, SigTerm)
        );

        try
        {
            await process.WaitForExitAsync(ct);
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            TryForwardSignal(childPid, SigTerm);
            throw;
        }
    }

    private static void TryForwardSignal(int pid, int signal)
    {
        if (pid > 0)
        {
            _ = Kill(pid, signal);
        }
    }

    private static string? GetNonEmptyEnv(Func<string, string?> getEnv, string name)
    {
        string? value = getEnv(name);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static string? ResolveCallerHomeDirectory(
        string callerKey,
        Func<string, string?> tryGetentPasswd,
        Func<IEnumerable<string>> readEtcPasswd
    )
    {
        string? getentLine = tryGetentPasswd(callerKey);
        if (!string.IsNullOrWhiteSpace(getentLine))
        {
            string? home = ParsePasswdHomeDirectory(getentLine);
            if (!string.IsNullOrWhiteSpace(home))
            {
                return home;
            }
        }

        foreach (string line in readEtcPasswd())
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
            {
                continue;
            }

            string[] parts = line.Split(':');
            if (parts.Length >= 6
                && (string.Equals(parts[0], callerKey, StringComparison.Ordinal)
                    || string.Equals(parts[2], callerKey, StringComparison.Ordinal))
                && !string.IsNullOrWhiteSpace(parts[5]))
            {
                return parts[5];
            }
        }

        return null;
    }

    internal static string? ParsePasswdHomeDirectory(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        string[] parts = line.TrimEnd('\r', '\n').Split(':');
        return parts.Length >= 6 && !string.IsNullOrWhiteSpace(parts[5])
            ? parts[5]
            : null;
    }

    private static string? TryGetentPasswdLine(string callerKey)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "getent",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            startInfo.ArgumentList.Add("passwd");
            startInfo.ArgumentList.Add(callerKey);

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }

            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(5000);
            if (!process.HasExited || process.ExitCode != 0)
            {
                return null;
            }

            using var reader = new StringReader(output);
            return reader.ReadLine();
        }
        catch
        {
            return null;
        }
    }

    private static IEnumerable<string> ReadEtcPasswdLines() =>
        File.Exists("/etc/passwd") ? File.ReadLines("/etc/passwd") : [];

    private static bool IsPermissionErrno(int errno) =>
        errno is EAcces or EPerm or ERofs;

    private static UnauthorizedAccessException CreateUnwritableStateException(string targetPath, string stateDir) =>
        new(
            $"State path '{targetPath}' is not writable by the current user. Fix ownership with: sudo chown -R {Environment.UserName} \"{stateDir}\""
        );

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int Kill(int pid, int sig);

    [LibraryImport("libc", EntryPoint = "access", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Access(string pathname, int mode);
}
