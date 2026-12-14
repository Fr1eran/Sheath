using System.CommandLine;
using System.CommandLine.Help;
using System.Runtime.CompilerServices;
using Sheath.Cli;
using Sheath.Core;
using Sheath.Orchestration;
using Sheath.Platform;
using Sheath.Platform.Linux;
using Sheath.Platform.Windows;

[assembly: DisableRuntimeMarshalling]

namespace Sheath;

internal static class Program
{
    private static async Task<int> Main(string[] args) =>
        await RunAsync(args);

    internal static async Task<int> RunAsync(
        string[] args,
        CliOutput? output = null,
        SheathPaths? paths = null,
        InvocationConfiguration? invocationConfig = null,
        CancellationToken ct = default)
    {
        var runtime = new SheathRuntime(paths, output);
        var rootCommand = BuildRootCommand(runtime, out _);
        return await InvokeAsync(
            rootCommand,
            args,
            runtime.Output,
            invocationConfig,
            ct,
            runtime.ProcessPlatform);
    }

    internal static async Task<int> InvokeAsync(
        RootCommand rootCommand,
        string[] args,
        CliOutput output,
        InvocationConfiguration? invocationConfig = null,
        CancellationToken ct = default,
        IProcessPlatform? processPlatform = null)
    {
        var parseResult = rootCommand.Parse(args);
        IProcessPlatform effectivePlatform = processPlatform ?? (OperatingSystem.IsWindows()
            ? new WindowsProcessPlatform()
            : new LinuxProcessPlatform());

        InvocationConfiguration effectiveConfig = invocationConfig is null
            ? new InvocationConfiguration { EnableDefaultExceptionHandler = false }
            : new InvocationConfiguration
            {
                Output = invocationConfig.Output,
                Error = invocationConfig.Error,
                ProcessTerminationTimeout = invocationConfig.ProcessTerminationTimeout,
                EnableDefaultExceptionHandler = false,
            };

        try
        {
            if (parseResult.Errors.Count == 0 && !IsHelpOrVersionAction(rootCommand, parseResult))
            {
                effectivePlatform.EnsureNotSudoInvocation();
            }

            int exitCode = await parseResult.InvokeAsync(effectiveConfig, ct);
            return parseResult.Errors.Count > 0 ? ExitCodes.InvalidArguments : exitCode;
        }
        catch (CliCommandException ex)
        {
            output.WriteError(ex.Message, ex.Hint);
            return ex.ExitCode;
        }
        catch (RuntimeAlreadyRunningException ex)
        {
            output.WriteError(ex.Message);
            return ExitCodes.GeneralError;
        }
        catch (Exception ex) when (ex is ArgumentException or ConfigDisambiguationRequiredException)
        {
            output.WriteError(ex.Message);
            return ExitCodes.InvalidArguments;
        }
        catch (UnauthorizedAccessException ex)
        {
            output.WriteError(ex.Message);
            return ExitCodes.PermissionDenied;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            output.WriteWarning("Operation cancelled.");
            return ExitCodes.GeneralError;
        }
        catch (Exception ex)
        {
            output.WriteError(ex.Message);
            return ExitCodes.GeneralError;
        }
    }

    internal static RootCommand BuildRootCommand() =>
        BuildRootCommand(new SheathRuntime(), out _);

    internal static RootCommand BuildRootCommand(
        CliOutput output,
        SheathPaths paths,
        out Option<bool> yesOption) =>
        BuildRootCommand(new SheathRuntime(paths, output), out yesOption);

    internal static RootCommand BuildRootCommand(
        SheathRuntime runtime,
        out Option<bool> yesOption)
    {
        yesOption = new Option<bool>("--yes", "-y")
        {
            Description = "Automatically confirm interactive prompts",
            Recursive = true
        };

        var rootCommand = new RootCommand(
            "sheath - A cross-platform tool for managing sing-box cores and services")
        {
            yesOption,
            CoreCommand.Build(runtime, yesOption),
            ProfileCommands.Build(runtime, yesOption),
            RunCommand.Build(runtime, yesOption),
            StatusCommand.Build(runtime, yesOption),
            StopCommand.Build(runtime, yesOption),
            LogsCommand.Build(runtime),
        };

        rootCommand.SetAction(async (_, ct) =>
        {
            var settings = await runtime.SettingsStore.LoadAsync(ct);
            var mirrorDisplay = string.IsNullOrWhiteSpace(settings.GitHubMirrorUrl)
                ? "direct (github.com)"
                : settings.GitHubMirrorUrl;
            var modeDisplay = SettingsStore.GetPreferSystemCore(settings)
                ? "system (PATH)"
                : "managed";

            runtime.Output.WriteInfo("sheath - sing-box core and service manager");
            runtime.Output.WriteInfo($"Core mode : {modeDisplay}");
            runtime.Output.WriteInfo($"Mirror    : {mirrorDisplay}");
            runtime.Output.WriteInfo("Use --help to view available commands.");
            return ExitCodes.Success;
        });

        return rootCommand;
    }

    private static bool IsHelpOrVersionAction(RootCommand rootCommand, ParseResult parseResult) =>
        parseResult.Action is HelpAction
        || rootCommand.Options.OfType<VersionOption>()
            .Any(v => ReferenceEquals(parseResult.Action, v.Action));
}