using System.CommandLine;
using System.Runtime.CompilerServices;
using Sheath.Cli;
using Sheath.Core;
using Sheath.Orchestration;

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
        var resolvedOutput = output ?? new CliOutput();
        var resolvedPaths = paths ?? new SheathPaths();
        var rootCommand = BuildRootCommand(resolvedOutput, resolvedPaths, out _);
        return await InvokeAsync(rootCommand, args, resolvedOutput, invocationConfig, ct);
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
        BuildRootCommand(new CliOutput(), new SheathPaths(), out _);

    internal static RootCommand BuildRootCommand(
        CliOutput output,
        SheathPaths paths,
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
            CoreCommand.Build(paths, output, yesOption),
            ProfileCommands.Build(paths, output, yesOption),
        };

        rootCommand.SetAction(async (_, ct) =>
        {
            var settings = await new SettingsStore(paths).LoadAsync(ct);
            var mirrorDisplay = string.IsNullOrWhiteSpace(settings.GitHubMirrorUrl)
                ? "direct (github.com)"
                : settings.GitHubMirrorUrl;
            var modeDisplay = SettingsStore.GetPreferSystemCore(settings)
                ? "system (PATH)"
                : "managed";

            output.WriteInfo("sheath - sing-box core and service manager");
            output.WriteInfo($"Core mode : {modeDisplay}");
            output.WriteInfo($"Mirror    : {mirrorDisplay}");
            output.WriteInfo("Use --help to view available commands.");
            return ExitCodes.Success;
        });

        return rootCommand;
    }
}