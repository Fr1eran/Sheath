using System.CommandLine;
using System.Runtime.CompilerServices;

[assembly: DisableRuntimeMarshalling]

namespace Sheath;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        var rootCommand = new RootCommand("sheath — 轻量、零侵入的 sing-box (1.14+) 内核与服务管理外鞘");

        var jsonOption = new Option<bool>("--json")
        {
            Description = "以结构化 JSON 输出结果（自动禁用富文本渲染）"
        };
        rootCommand.Options.Add(jsonOption);

        rootCommand.SetAction((parseResult, cancellationToken) =>
        {
            Console.WriteLine("sheath — 骨架已就绪。使用 --help 查看可用命令。");
            return Task.FromResult(0);
        });

        return await rootCommand.Parse(args).InvokeAsync();
    }
}
