using System.CommandLine;
using Sheath.Cli;
using Sheath.Core;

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
            ct);
    }

    internal static async Task<int> InvokeAsync(
        RootCommand rootCommand,
        string[] args,
        CliOutput output,
        InvocationConfiguration? invocationConfig = null,
        CancellationToken ct = default)
    {
        var parseResult = rootCommand.Parse(args);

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
            int exitCode = await parseResult.InvokeAsync(effectiveConfig, ct);
            return parseResult.Errors.Count > 0 ? ExitCodes.InvalidArguments : exitCode;
        }
        catch (CliCommandException ex)
        {
            output.WriteError(ex.Message, ex.Hint);
            return ex.ExitCode;
        }
        catch (ArgumentException ex)
        {
            output.WriteError(ex.Message);
            return ExitCodes.InvalidArguments;
        }
        catch (UnauthorizedAccessException ex)
        {
            output.WriteError(ex.Message);
            return ExitCodes.PermissionDenied;
        }
        catch (OperationCanceledException)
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
            ServiceCommand.Build(runtime, yesOption),
            RunCommand.Build(runtime),
        };

        rootCommand.SetAction(async (_, ct) =>
        {
            var settings = await runtime.SettingsStore.LoadAsync(ct);
            var mirrorDisplay = string.IsNullOrWhiteSpace(settings.GitHubMirrorUrl)
                ? "direct (github.com)"
                : settings.GitHubMirrorUrl;
            var modeDisplay = settings.PreferSystemCore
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
}