using System.CommandLine;
using System.Runtime.CompilerServices;
using Sheath.Cli;

[assembly: DisableRuntimeMarshalling]

namespace Sheath;

internal static class Program
{
    private static async Task<int> Main(string[] args) =>
        await BuildRootCommand().Parse(args).InvokeAsync();

    internal static RootCommand BuildRootCommand()
    {
        var rootCommand =
            new RootCommand("shealth - A cross-platform tool for managing the sing-box kernel and services");

        rootCommand.SetAction((_, _) =>
            {
                var output = new CliOutput();
                output.WriteInfo("using --help to view available commands");
                return Task.FromResult(ExitCodes.Success);
            }
        );

        return rootCommand;
    }
}