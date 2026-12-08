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
        var rootCommand = new RootCommand("shealth - 跨平台 sing-box 内核和服务管理工具");

        rootCommand.SetAction(
            (_, _) =>
            {
                var output = new CliOutput();
                output.WriteInfo("使用 --help 查看可用命令");
                return Task.FromResult(ExitCodes.Success);
            }
        );

        return rootCommand;
    }
}
