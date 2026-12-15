using System.CommandLine;
using System.ComponentModel;
using Sheath.Cli;
using Sheath.Core;
using Sheath.Orchestration;
using Sheath.Platform;
using Sheath.Platform.Linux;
using Sheath.Platform.Windows;
using Spectre.Console;

namespace Sheath.Tests;

public sealed class CliInfrastructureTests : IDisposable
{
    private readonly string _tempRoot;

    public CliInfrastructureTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sheath-cli-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, true);
        }
    }

    [Fact]
    public void CliOutput_RoutesStreamsCorrectly()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var output = new CliOutput(stdout, stderr, isInputRedirected: true);

        output.WriteSuccess("success");
        output.WriteWarning("warn");
        output.WriteError("error", "reason");
        output.WriteInfo("info");

        var outText = stdout.ToString();
        var errText = stderr.ToString();

        Assert.Contains("OK: success", outText);
        Assert.DoesNotContain("WARN", outText);
        Assert.DoesNotContain("ERROR", outText);
        Assert.DoesNotContain("\u001b[", outText);

        Assert.Contains("WARN: warn", errText);
        Assert.Contains("ERROR: error (reason)", errText);
        Assert.DoesNotContain("OK", errText);
        Assert.DoesNotContain("\u001b[", errText);

        Assert.False(output.IsInteractive);
        Assert.False(output.CanPrompt);
    }

    [Fact]
    public void CliOutput_WithTermXterm256Color_AndStringWriters_DisablesAnsiAndInteractive()
    {
        string? originalTerm = Environment.GetEnvironmentVariable("TERM");
        try
        {
            Environment.SetEnvironmentVariable("TERM", "xterm-256color");

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var output = new CliOutput(stdout, stderr, isInputRedirected: false);

            Assert.False(output.IsInteractive);
            Assert.False(output.CanPrompt);

            output.WriteSuccess("success");
            output.WriteInfo("info");
            output.WriteWarning("warn");
            output.WriteError("error", "reason");

            var table = new Table();
            table.AddColumn("Name");
            table.AddRow("[green]core[/]");
            output.WriteTable(table);
            Assert.Equal(TableBorder.Simple, table.Border);

            output.WriteTree(new CliTreeNode("Root", Children: [new CliTreeNode("Key", "value")]));
            output.WriteKeyValuePanel("Summary", [("State", "running")]);

            string outText = stdout.ToString();
            string errText = stderr.ToString();

            Assert.DoesNotContain("\u001b[", outText, StringComparison.Ordinal);
            Assert.DoesNotContain("\u001b[", errText, StringComparison.Ordinal);
            Assert.Contains("OK: success", outText);
            Assert.Contains("State: running", outText);
            Assert.Contains("WARN: warn", errText);
            Assert.Contains("ERROR: error (reason)", errText);

            using var isolatedStderr = new StringWriter();
            var stderrOnlyRedirected = new CliOutput(Console.Out, isolatedStderr, isInputRedirected: true);
            stderrOnlyRedirected.WriteWarning("isolated warn");
            stderrOnlyRedirected.WriteError("isolated error", "detail");
            string isolatedErrText = isolatedStderr.ToString();
            Assert.DoesNotContain("\u001b[", isolatedErrText, StringComparison.Ordinal);
            Assert.Contains("WARN: isolated warn", isolatedErrText);
            Assert.Contains("ERROR: isolated error (detail)", isolatedErrText);

            using var isolatedStdout = new StringWriter();
            var stdoutOnlyRedirected = new CliOutput(isolatedStdout, Console.Error, isInputRedirected: false);
            Assert.False(stdoutOnlyRedirected.IsInteractive);
            Assert.False(stdoutOnlyRedirected.CanPrompt);
            stdoutOnlyRedirected.WriteSuccess("isolated success");
            string isolatedOutText = isolatedStdout.ToString();
            Assert.DoesNotContain("\u001b[", isolatedOutText, StringComparison.Ordinal);
            Assert.Contains("OK: isolated success", isolatedOutText);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TERM", originalTerm);
        }
    }

    [Fact]
    public void CliOutput_EscapesMarkupBracketsSafely()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var output = new CliOutput(stdout, stderr, isInputRedirected: true);

        output.WriteSuccess("listening on [::1]:8080");
        output.WriteError("bad [tag] value");

        Assert.Contains("[::1]:8080", stdout.ToString());
        Assert.Contains("[tag]", stderr.ToString());
    }

    [Fact]
    public async Task CliOutput_PromptConfirmAsync_WhenCannotPrompt_ThrowsExitCode2WithHint()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var output = new CliOutput(stdout, stderr, isInputRedirected: true);
        var ct = TestContext.Current.CancellationToken;

        var confirmEx = await Assert.ThrowsAsync<CliCommandException>(() =>
            output.PromptConfirmAsync(
                "Clean cache?",
                assumeYes: false,
                "Pass --yes to confirm.",
                ct: ct));
        Assert.Equal(ExitCodes.InvalidArguments, confirmEx.ExitCode);
        Assert.Equal("Pass --yes to confirm.", confirmEx.Hint);
    }

    [Fact]
    public async Task CliOutput_PromptConfirmAsync_WithAssumeYes_ReturnsTrueWithoutPrompting()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var output = new CliOutput(stdout, stderr, isInputRedirected: true);

        bool confirmed = await output.PromptConfirmAsync(
            "Delete history?",
            assumeYes: true,
            "Pass --yes to confirm.",
            ct: TestContext.Current.CancellationToken);

        Assert.True(confirmed);
    }

    [Fact]
    public async Task CliOutput_RunStatusAndProgress_FallbackToPlainLinesInNonTty()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var output = new CliOutput(stdout, stderr, isInputRedirected: true);
        var ct = TestContext.Current.CancellationToken;

        int result = await output.RunStatusAsync(
            "Querying releases...",
            (_, _) => Task.FromResult(42),
            ct);

        await output.RunProgressAsync(
            "Downloading archive...",
            (progress, _) =>
            {
                progress.Report((50, 100));
                return Task.CompletedTask;
            },
            ct);

        Assert.Equal(42, result);
        string outText = stdout.ToString();
        Assert.Contains("Querying releases...", outText);
        Assert.Contains("Downloading archive...", outText);
    }

    [Fact]
    public async Task CliOutput_RunStatusAsync_EmitsInitialAndUpdatedMessagesInNonTty()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var output = new CliOutput(stdout, stderr, isInputRedirected: true);
        var ct = TestContext.Current.CancellationToken;
        CancellationToken forwardedToken = default;

        await output.RunStatusAsync(
            "Step 1: Fetching [tag]...",
            (update, token) =>
            {
                forwardedToken = token;
                update("Step 2: Verifying...");
                update("Step 2: Verifying...");
                update(string.Empty);
                update("Step 3: Done");
                return Task.CompletedTask;
            },
            ct);

        Assert.Equal(ct, forwardedToken);
        Assert.Empty(stderr.ToString());

        string[] lines = stdout.ToString()
            .TrimEnd('\r', '\n')
            .Split(["\r\n", "\n"], StringSplitOptions.None);

        Assert.Equal(
            [
                "Step 1: Fetching [tag]...",
                "Step 2: Verifying...",
                "Step 2: Verifying...",
                "",
                "Step 3: Done"
            ],
            lines);
    }

    [Fact]
    public async Task Program_RunAsync_BareCommand_PrintsSummaryAndReturnsZero()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var output = new CliOutput(stdout, stderr, isInputRedirected: true);
        var paths = new SheathPaths(
            dataRoot: Path.Combine(_tempRoot, "data"),
            configRoot: Path.Combine(_tempRoot, "config"));

        int exitCode = await Program.RunAsync(
            [],
            output,
            paths,
            new InvocationConfiguration { Output = stdout, Error = stderr },
            TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exitCode);
        string text = stdout.ToString();
        Assert.Contains("sheath - sing-box core and service manager", text);
        Assert.Contains("Core mode : managed", text);
        Assert.Contains("Mirror    : direct (github.com)", text);
    }

    [Fact]
    public async Task Program_RunAsync_UnknownOption_ReturnsExitCode2()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var output = new CliOutput(stdout, stderr, isInputRedirected: true);
        var paths = new SheathPaths(
            dataRoot: Path.Combine(_tempRoot, "data"),
            configRoot: Path.Combine(_tempRoot, "config"));

        int exitCode = await Program.RunAsync(
            ["--unknown-flag"],
            output,
            paths,
            new InvocationConfiguration { Output = stdout, Error = stderr },
            TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.InvalidArguments, exitCode);
        Assert.False(string.IsNullOrWhiteSpace(stderr.ToString()));
    }

    [Fact]
    public async Task Program_RunAsync_BareCommand_ShowsSystemModeWhenPreferSystemCoreSet()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var output = new CliOutput(stdout, stderr, isInputRedirected: true);
        var paths = new SheathPaths(
            dataRoot: Path.Combine(_tempRoot, "data"),
            configRoot: Path.Combine(_tempRoot, "config"));

        await new SettingsStore(paths).SetPreferSystemCoreAsync(
            true,
            ct: TestContext.Current.CancellationToken);

        int exitCode = await Program.RunAsync(
            [],
            output,
            paths,
            new InvocationConfiguration { Output = stdout, Error = stderr },
            TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Contains("Core mode : system (PATH)", stdout.ToString());
    }

    [Fact]
    public async Task Program_RunAsync_InvalidSettingsSchema_ReturnsGeneralError()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var output = new CliOutput(stdout, stderr, isInputRedirected: true);
        var paths = new SheathPaths(
            dataRoot: Path.Combine(_tempRoot, "data"),
            configRoot: Path.Combine(_tempRoot, "config"));

        Directory.CreateDirectory(paths.ConfigRoot);
        await File.WriteAllTextAsync(
            paths.SettingsFilePath,
            """{"schema_version": 2}""",
            TestContext.Current.CancellationToken);

        int exitCode = await Program.RunAsync(
            [],
            output,
            paths,
            new InvocationConfiguration { Output = stdout, Error = stderr },
            TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.GeneralError, exitCode);
        Assert.Contains("ERROR:", stderr.ToString());
    }

    [Fact]
    public async Task Program_RunAsync_CancelledToken_WritesWarningAndReturnsGeneralError()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var output = new CliOutput(stdout, stderr, isInputRedirected: true);
        var paths = new SheathPaths(
            dataRoot: Path.Combine(_tempRoot, "data"),
            configRoot: Path.Combine(_tempRoot, "config"));

        Directory.CreateDirectory(paths.ConfigRoot);
        await File.WriteAllTextAsync(
            paths.SettingsFilePath,
            """{"schema_version": 1}""",
            TestContext.Current.CancellationToken);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        int exitCode = await Program.RunAsync(
            [],
            output,
            paths,
            new InvocationConfiguration { Output = stdout, Error = stderr },
            cts.Token);

        Assert.Equal(ExitCodes.GeneralError, exitCode);
        Assert.Contains("Operation cancelled.", stderr.ToString());
    }

    [Fact]
    public async Task Program_InvokeAsync_MapsExceptionsToExpectedExitCodes()
    {
        static async Task<(int ExitCode, string Stderr)> InvokeThrowingAsync(Exception ex)
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var output = new CliOutput(stdout, stderr, isInputRedirected: true);
            var cmd = new Command("boom");
            cmd.SetAction((_, _) => throw ex);
            var root = new RootCommand { cmd };

            int code = await Program.InvokeAsync(
                root,
                ["boom"],
                output,
                new InvocationConfiguration { Output = stdout, Error = stderr },
                TestContext.Current.CancellationToken);

            return (code, stderr.ToString());
        }

        (int permCode, string permErr) = await InvokeThrowingAsync(new UnauthorizedAccessException("denied"));
        Assert.Equal(ExitCodes.PermissionDenied, permCode);
        Assert.Contains("ERROR: denied", permErr);

        (int win32Code, string win32Err) = await InvokeThrowingAsync(new Win32Exception("exec failed"));
        Assert.Equal(ExitCodes.GeneralError, win32Code);
        Assert.Contains("ERROR: exec failed", win32Err);

        (int tceCode, string tceErr) = await InvokeThrowingAsync(
            new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout."));
        Assert.Equal(ExitCodes.GeneralError, tceCode);
        Assert.Contains("ERROR:", tceErr);
        Assert.DoesNotContain("Operation cancelled.", tceErr);
    }

    [Fact]
    public void CliOutput_WriteTree_StructuredModel_RendersPlainIndentedLinesWithoutAnsiInNonTty()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var output = new CliOutput(stdout, stderr, isInputRedirected: true);

        var tree = new CliTreeNode(
            "sheath status",
            Children:
            [
                new CliTreeNode(
                    "Runtime",
                    Children:
                    [
                        new CliTreeNode("State", "running"),
                        new CliTreeNode("Listen", "[::1]:8080"),
                    ]),
                new CliTreeNode("Core", "1.14.9 (stable)"),
            ]);

        output.WriteTree(tree);

        string outText = stdout.ToString();
        Assert.DoesNotContain("\u001b[", outText, StringComparison.Ordinal);
        Assert.Empty(stderr.ToString());

        string[] lines = outText
            .TrimEnd('\r', '\n')
            .Split(["\r\n", "\n"], StringSplitOptions.None);

        Assert.Equal(
            [
                "sheath status",
                "  Runtime",
                "    State: running",
                "    Listen: [::1]:8080",
                "  Core: 1.14.9 (stable)",
            ],
            lines);
    }

    [Fact]
    public void CliOutput_WriteTree_SpectreTree_UsesAsciiGuideInNonTty()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var output = new CliOutput(stdout, stderr, isInputRedirected: true);

        var tree = new Tree("Root");
        tree.AddNode("Child: value");

        output.WriteTree(tree);

        string outText = stdout.ToString();
        Assert.Equal(TreeGuide.Ascii, tree.Guide);
        Assert.DoesNotContain("\u001b[", outText, StringComparison.Ordinal);
        Assert.Contains("Root", outText);
        Assert.Contains("Child: value", outText);
    }

    [Fact]
    public void SheathRuntime_DefaultsAndFactoryHelpers_CreateExpectedInstances()
    {
        var paths = new SheathPaths(
            dataRoot: Path.Combine(_tempRoot, "data"),
            configRoot: Path.Combine(_tempRoot, "config"));
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var output = new CliOutput(stdout, stderr, isInputRedirected: true);

        var runtime = new SheathRuntime(paths, output);

        if (OperatingSystem.IsWindows())
        {
            Assert.IsType<WindowsProcessPlatform>(runtime.ProcessPlatform);
        }
        else
        {
            Assert.IsType<LinuxProcessPlatform>(runtime.ProcessPlatform);
        }

        Assert.NotNull(runtime.CreateCoreManager());
        Assert.NotNull(runtime.CreateRunManager());
    }

    [Fact]
    public async Task Program_InvokeAsync_DoesNotGloballyEnforceSudoGuard()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var output = new CliOutput(stdout, stderr, isInputRedirected: true);
        var paths = new SheathPaths(
            dataRoot: Path.Combine(_tempRoot, "data"),
            configRoot: Path.Combine(_tempRoot, "config"));
        var runtime = new SheathRuntime(
            paths,
            output,
            processPlatform: new ThrowingSudoProcessPlatform());
        RootCommand root = Program.BuildRootCommand(runtime, out _);

        int exitCode = await Program.InvokeAsync(
            root,
            [],
            output,
            new InvocationConfiguration { Output = stdout, Error = stderr },
            TestContext.Current.CancellationToken,
            runtime.ProcessPlatform);

        Assert.Equal(ExitCodes.Success, exitCode);
    }

    private sealed class ThrowingSudoProcessPlatform : IProcessPlatform
    {
        public bool IsSudoInvocation() => true;

        public void EnsureNotSudoInvocation() =>
            throw new UnauthorizedAccessException("sudo not allowed");

        public SheathPaths ResolveCallerPaths(SheathPaths defaultPaths) => defaultPaths;

        public void EnsureStateDirectoryWritable(string stateDir)
        {
        }

        public Task<int> RunForegroundAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            CancellationToken ct = default) => Task.FromResult(0);
    }
}