using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Sheath.Cli;
using Sheath.Core;
using Sheath.Platform;

namespace Sheath.Tests;

internal sealed record RecordedHttpRequest(Uri? RequestUri, AuthenticationHeaderValue? Authorization);

internal sealed class FakeHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
    : HttpMessageHandler
{
    public List<RecordedHttpRequest> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        Requests.Add(new RecordedHttpRequest(request.RequestUri, request.Headers.Authorization));
        return Task.FromResult(responder(request));
    }
}

internal sealed class FakeProcessRunner : IProcessRunner
{
    private readonly Func<string, IReadOnlyList<string>, ProcessResult> _handler;

    public FakeProcessRunner(ProcessResult result)
        : this((_, _) => result)
    {
    }

    public FakeProcessRunner(Func<string, IReadOnlyList<string>, ProcessResult> handler) =>
        _handler = handler;

    public Task<ProcessResult> RunAsync(
        string programName,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        CancellationToken ct = default) =>
        Task.FromResult(_handler(programName, arguments));
}

internal sealed class RecordingProcessRunner : IProcessRunner
{
    private readonly Func<string, IReadOnlyList<string>, CancellationToken, Task<ProcessResult>> _callback;
    private ProcessResult? _overrideResult;

    public RecordingProcessRunner(ProcessResult result)
        : this((_, _, _) => Task.FromResult(result))
    {
    }

    public RecordingProcessRunner(
        Func<string, IReadOnlyList<string>, CancellationToken, Task<ProcessResult>> callback) =>
        _callback = callback;

    public List<(string ProgramName, IReadOnlyList<string> Arguments)> Calls { get; } = [];
    public int CallCount => Calls.Count;
    public string? LastProgramName { get; private set; }
    public IReadOnlyList<string>? LastArguments { get; private set; }

    public Task<ProcessResult> RunAsync(
        string programName,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        CancellationToken ct = default)
    {
        Calls.Add((programName, arguments.ToArray()));
        LastProgramName = programName;
        LastArguments = arguments;
        return _overrideResult is { } overridden
            ? Task.FromResult(overridden)
            : _callback(programName, arguments, ct);
    }

    public void SetResult(ProcessResult result) => _overrideResult = result;
}

internal sealed class DelayedProcessRunner(TaskCompletionSource? started = null) : IProcessRunner
{
    public async Task<ProcessResult> RunAsync(
        string programName,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        CancellationToken ct = default)
    {
        started?.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        return new ProcessResult(0, string.Empty, string.Empty);
    }
}

internal sealed class FakeProcessPlatform : IProcessPlatform
{
    public bool IsSudo { get; set; }
    public bool ThrowOnEnsureNotSudo { get; set; }
    public int EnsureNotSudoCallCount { get; private set; }
    public SheathPaths? CallerPathsOverride { get; set; }
    public bool RejectStateDirWritable { get; set; }
    public List<string> CheckedStateDirs { get; } = [];
    public int ForegroundExitCode { get; set; }
    public Func<string, IReadOnlyList<string>, string, CancellationToken, Task<int>>? ForegroundHandler { get; set; }
    public List<(string ExecutablePath, IReadOnlyList<string> Arguments, string WorkingDirectory)> RunCalls { get; } = [];

    public bool IsSudoInvocation() => IsSudo;

    public void EnsureNotSudoInvocation()
    {
        EnsureNotSudoCallCount++;
        if (ThrowOnEnsureNotSudo || IsSudo)
        {
            throw new CliCommandException(
                ExitCodes.PermissionDenied,
                "Refusing to run this command under sudo."
            );
        }
    }

    public SheathPaths ResolveCallerPaths(SheathPaths defaultPaths) =>
        CallerPathsOverride ?? defaultPaths;

    public void EnsureStateDirectoryWritable(string stateDir)
    {
        CheckedStateDirs.Add(stateDir);
        if (RejectStateDirWritable)
        {
            throw new UnauthorizedAccessException($"State path '{stateDir}' is not writable.");
        }
    }

    public Task<int> RunForegroundAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        CancellationToken ct = default)
    {
        RunCalls.Add((executablePath, arguments.ToArray(), workingDirectory));
        return ForegroundHandler is not null
            ? ForegroundHandler(executablePath, arguments, workingDirectory, ct)
            : Task.FromResult(ForegroundExitCode);
    }
}

internal static class TestCoreSeeder
{
    public static async Task<(string BinaryPath, string Sha256)> SeedManagedCoreAsync(
        SheathPaths paths,
        string version,
        string content = "dummy-binary",
        int maxKeep = int.MaxValue,
        CancellationToken ct = default)
    {
        string binaryPath = paths.GetCoreVersionBinaryPath(version);
        Directory.CreateDirectory(Path.GetDirectoryName(binaryPath)!);
        byte[] bytes = Encoding.UTF8.GetBytes(content);
        await File.WriteAllBytesAsync(binaryPath, bytes, ct);

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                binaryPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            );
        }

        string sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var store = new CoreStore(paths);
        await store.CommitInstallAsync(version, sha256, maxKeep: maxKeep, ct: ct);
        return (binaryPath, sha256);
    }
}