using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Sheath.Core;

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

internal sealed class StubHttpMessageHandler(
    Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
    : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken) =>
        handler(request, cancellationToken);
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

    public int CallCount { get; private set; }
    public string? LastProgramName { get; private set; }
    public IReadOnlyList<string>? LastArguments { get; private set; }

    public Task<ProcessResult> RunAsync(
        string programName,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        CancellationToken ct = default)
    {
        CallCount++;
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

internal static class TestCoreHelpers
{
    public static async Task SetupManagedCoreAsync(
        SheathPaths paths,
        string version,
        CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string versionDir = paths.GetChannelVersionDir(CoreChannel.Stable, version);
        Directory.CreateDirectory(versionDir);

        string binaryPath = paths.GetChannelVersionBinaryPath(CoreChannel.Stable, version);
        byte[] dummyBytes = Encoding.UTF8.GetBytes($"dummy-{version}");
        await File.WriteAllBytesAsync(binaryPath, dummyBytes, ct);
        File.SetUnixFileMode(
            binaryPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        string sha256 = Convert.ToHexStringLower(SHA256.HashData(dummyBytes));
        var coreStore = new CoreStore(paths);
        await coreStore.RegisterInstalledAsync(CoreChannel.Stable, version, sha256, ct: ct);
        await coreStore.ActivateAsync(CoreChannel.Stable, version, switchActiveChannel: true, ct: ct);
    }
}