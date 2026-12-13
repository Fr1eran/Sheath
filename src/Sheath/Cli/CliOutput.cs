using Spectre.Console;

namespace Sheath.Cli;

internal sealed class CliOutput(
    TextWriter? stdout = null,
    TextWriter? stderr = null,
    bool? isInputRedirected = null)
{
    private readonly IAnsiConsole _errConsole = CreateConsole(stderr ?? Console.Error);
    private readonly bool _isInputRedirected = isInputRedirected ?? Console.IsInputRedirected;
    private readonly IAnsiConsole _outConsole = CreateConsole(stdout ?? Console.Out);
    private readonly TextWriter _stderr = stderr ?? Console.Error;
    private readonly TextWriter _stdout = stdout ?? Console.Out;

    public bool IsInteractive => _outConsole.Profile.Capabilities.Interactive;

    public bool CanPrompt => IsInteractive && !_isInputRedirected;

    private static IAnsiConsole CreateConsole(TextWriter writer) =>
        AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(writer) });

    public void WriteInfo(string message) => _outConsole.WriteLine(message);

    public void WriteSuccess(string message) =>
        _outConsole.MarkupLine($"[green]OK:[/] {Markup.Escape(message)}");

    public void WriteWarning(string message) =>
        _errConsole.MarkupLine($"[yellow]WARN:[/] {Markup.Escape(message)}");

    public void WriteError(string message, string? detail = null)
    {
        var text = string.IsNullOrWhiteSpace(detail) ? message : $"{message} ({detail})";
        _errConsole.MarkupLine($"[red]ERROR:[/] {Markup.Escape(text)}");
    }

    public void WriteTable(Table table)
    {
        if (!IsInteractive)
        {
            table.Border = TableBorder.Simple;
        }

        _outConsole.Write(table);
    }

    public void WriteRawLine(string line) => _stdout.WriteLine(line);

    public void WriteErrorRawLine(string line) => _stderr.WriteLine(line);

    public void WriteKeyValuePanel(string title, IReadOnlyList<(string Key, string Value)> rows)
    {
        if (rows.Count == 0)
        {
            return;
        }

        int keyWidth = rows.Max(static r => r.Key.Length);
        if (IsInteractive)
        {
            string body = string.Join(
                Environment.NewLine,
                rows.Select(r => $"{Markup.Escape(r.Key.PadRight(keyWidth))}: {Markup.Escape(r.Value)}"));
            var panel = new Panel(new Markup(body)).Header(Markup.Escape(title));
            _outConsole.Write(panel);
            return;
        }

        foreach ((string key, string value) in rows)
        {
            WriteInfo($"{key.PadRight(keyWidth)}: {value}");
        }
    }

    public async Task<T> RunStatusAsync<T>(
        string statusMessage,
        Func<Action<string>, CancellationToken, Task<T>> action,
        CancellationToken ct = default)
    {
        if (!IsInteractive)
        {
            WriteInfo(statusMessage);
            return await action(WriteInfo, ct);
        }

        return await _outConsole.Status()
            .StartAsync(
                Markup.Escape(statusMessage),
                ctx => action(msg => ctx.Status = Markup.Escape(msg), ct)
            );
    }

    public Task RunStatusAsync(
        string statusMessage,
        Func<Action<string>, CancellationToken, Task> action,
        CancellationToken ct = default) =>
        RunStatusAsync<object?>(
            statusMessage,
            async (update, token) =>
            {
                await action(update, token);
                return null;
            },
            ct
        );

    public async Task RunProgressAsync(
        string description,
        Func<IProgress<(long Completed, long? Total)>, CancellationToken, Task> action,
        CancellationToken ct = default)
    {
        if (!IsInteractive)
        {
            WriteInfo(description);
            await action(new DirectProgress<(long, long?)>(_ => { }), ct);
            return;
        }

        await _outConsole.Progress()
            .Columns(
                new TaskDescriptionColumn(),
                new ProgressBarColumn(),
                new PercentageColumn(),
                new DownloadedColumn(),
                new TransferSpeedColumn(),
                new RemainingTimeColumn()
            )
            .StartAsync(async ctx =>
            {
                var task = ctx.AddTask(Markup.Escape(description), autoStart: true);
                task.IsIndeterminate = true;

                var progress = new DirectProgress<(long Completed, long? Total)>(report =>
                {
                    if (report.Total is { } total and > 0)
                    {
                        task.IsIndeterminate = false;
                        task.MaxValue = total;
                        task.Value = Math.Clamp(report.Completed, 0, total);
                    }
                    else
                    {
                        task.IsIndeterminate = true;
                    }
                });

                await action(progress, ct);

                if (task is { IsIndeterminate: false, MaxValue: > 0 })
                {
                    task.Value = task.MaxValue;
                }

                task.StopTask();
            });
    }

    public async Task<T> PromptSelectAsync<T>(
        string title,
        IReadOnlyList<T> choices,
        string nonInteractiveHint,
        Func<T, string>? converter = null,
        CancellationToken ct = default) where T : notnull
    {
        if (choices.Count == 0)
        {
            throw new ArgumentException("At least one choice is required.", nameof(choices));
        }

        if (!CanPrompt)
        {
            throw new CliCommandException(
                ExitCodes.InvalidArguments,
                $"Interactive selection required: {title}",
                nonInteractiveHint
            );
        }

        var prompt = new SelectionPrompt<T>()
            .Title(Markup.Escape(title))
            .AddChoices(choices);

        if (converter is not null)
        {
            prompt.UseConverter(item => Markup.Escape(converter(item)));
        }

        return await _outConsole.PromptAsync(prompt, ct);
    }

    public async Task<bool> PromptConfirmAsync(
        string message,
        bool assumeYes,
        string nonInteractiveHint,
        bool defaultValue = false,
        CancellationToken ct = default)
    {
        if (assumeYes)
        {
            return true;
        }

        if (!CanPrompt)
        {
            throw new CliCommandException(
                ExitCodes.InvalidArguments,
                $"Confirmation required: {message}",
                nonInteractiveHint
            );
        }

        var prompt = new ConfirmationPrompt(Markup.Escape(message))
        {
            DefaultValue = defaultValue
        };

        return await _outConsole.PromptAsync(prompt, ct);
    }

    private sealed class DirectProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }
}