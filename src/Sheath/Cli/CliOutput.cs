using Spectre.Console;

namespace Sheath.Cli
{
    internal sealed class CliOutput
    {
        private readonly IAnsiConsole _outConsole;
        private readonly IAnsiConsole _errConsole;

        public CliOutput(TextWriter? stdout = null, TextWriter? stderr = null)
        {
            _outConsole = CreateConsole(stdout ?? Console.Out);
            _errConsole = CreateConsole(stderr ?? Console.Error);
        }

        private static IAnsiConsole CreateConsole(TextWriter writer) =>
            AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(writer) });

        public bool IsInteractive => _outConsole.Profile.Capabilities.Interactive;

        public IAnsiConsole Out => _outConsole;

        public void WriteInfo(string message) => _outConsole.WriteLine(message);

        public void WriteSuccess(string message) =>
            _outConsole.MarkupLine($"[green]OK:[/] {Markup.Escape(message)}");

        public void WriteWarning(string message) =>
            _errConsole.MarkupLine($"[yellow]WARN:[/] {Markup.Escape(message)}");

        public void WriteError(string message, string? detail = null)
        {
            string text = string.IsNullOrWhiteSpace(detail) ? message : $"{message} ({detail})";
            _errConsole.MarkupLine($"[red]ERROR:[/] {Markup.Escape(text)}");
        }
    }
}
