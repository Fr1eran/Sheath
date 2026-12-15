using System.CommandLine;
using Sheath.Orchestration;

namespace Sheath.Cli;

internal static class StopCommand
{
    private const int DefaultTimeoutSeconds = 10;

    public static Command Build(SheathRuntime runtime, Option<bool> yesOption)
    {
        _ = yesOption;

        var timeoutOption = new Option<int>("--timeout")
        {
            DefaultValueFactory = _ => DefaultTimeoutSeconds,
            Description = "Seconds to wait for graceful shutdown before forcing"
        };
        var forceOption = new Option<bool>("--force")
        {
            Description = "Send SIGKILL immediately without waiting for graceful shutdown"
        };

        var command = new Command("stop", "Stop the background sing-box instance")
        {
            timeoutOption,
            forceOption,
        };

        command.SetAction(async (parseResult, ct) =>
        {
            int timeoutSeconds = parseResult.GetValue(timeoutOption);
            if (timeoutSeconds < 0)
            {
                throw new CliCommandException(
                    ExitCodes.InvalidArguments,
                    "Option '--timeout' cannot be negative.");
            }

            bool force = parseResult.GetValue(forceOption);
            RuntimeStopResult result = await runtime.RuntimeBackend.StopAsync(
                TimeSpan.FromSeconds(timeoutSeconds),
                force,
                runtime.Output.CanPrompt,
                ct);

            switch (result.Outcome)
            {
                case RuntimeStopOutcome.Stopped:
                    string suffix = result.ForcedKill ? " (forced)" : string.Empty;
                    runtime.Output.WriteSuccess($"Stopped sing-box (PID {result.Pid}){suffix}.");
                    return ExitCodes.Success;

                case RuntimeStopOutcome.NotRunning:
                    runtime.Output.WriteWarning(result.StaleStateCleaned
                        ? "sing-box is not running (cleaned stale state)."
                        : "sing-box is not running.");
                    return ExitCodes.ServiceUnavailable;

                case RuntimeStopOutcome.TimedOut:
                    runtime.Output.WriteError(
                        $"Timed out waiting for sing-box (PID {result.Pid}) to stop.",
                        "Retry with 'sheath stop --force'.");
                    return ExitCodes.Timeout;

                default:
                    throw new InvalidOperationException($"Unexpected stop outcome: {result.Outcome}.");
            }
        });

        return command;
    }
}
