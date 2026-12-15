using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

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
    private const string SetprivCaps = "-all,+net_admin,+net_bind_service,+sys_ptrace,+dac_read_search";

    internal bool IsSudoInvocation() =>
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
                "Running sheath under sudo is not supported. Run sheath directly (use 'sheath run --elevate' to elevate sing-box)."
            );
        }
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
        string workingDirectory,
        bool elevate,
        bool nonInteractive = false,
        uint? uid = null,
        uint? gid = null
    )
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = elevate ? "sudo" : executablePath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
        };

        if (elevate)
        {
            if (nonInteractive)
            {
                startInfo.ArgumentList.Add("-n");
            }

            startInfo.ArgumentList.Add("--");
            AddSetprivArguments(startInfo.ArgumentList, uid ?? GetUid(), gid ?? GetGid());
            startInfo.ArgumentList.Add(executablePath);
        }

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
        bool elevate,
        bool nonInteractive = false,
        CancellationToken ct = default
    )
    {
        ProcessStartInfo startInfo = BuildForegroundStartInfo(
            executablePath,
            arguments,
            workingDirectory,
            elevate,
            nonInteractive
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

    private static void AddSetprivArguments(IList<string> argumentList, uint uid, uint gid)
    {
        argumentList.Add("setpriv");
        argumentList.Add($"--reuid={uid.ToString(CultureInfo.InvariantCulture)}");
        argumentList.Add($"--regid={gid.ToString(CultureInfo.InvariantCulture)}");
        argumentList.Add("--init-groups");
        argumentList.Add("--no-new-privs");
        argumentList.Add("--reset-env");
        argumentList.Add($"--inh-caps={SetprivCaps}");
        argumentList.Add($"--ambient-caps={SetprivCaps}");
        argumentList.Add($"--bounding-set={SetprivCaps}");
        argumentList.Add("--");
    }

    private static bool IsPermissionErrno(int errno) =>
        errno is EAcces or EPerm or ERofs;

    private static UnauthorizedAccessException CreateUnwritableStateException(string targetPath, string stateDir) =>
        new(
            $"State path '{targetPath}' is not writable by the current user. Fix ownership with: sudo chown -R {Environment.UserName} \"{stateDir}\""
        );

    [LibraryImport("libc", EntryPoint = "getuid")]
    private static partial uint GetUid();

    [LibraryImport("libc", EntryPoint = "getgid")]
    private static partial uint GetGid();

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int Kill(int pid, int sig);

    [LibraryImport("libc", EntryPoint = "access", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Access(string pathname, int mode);
}
