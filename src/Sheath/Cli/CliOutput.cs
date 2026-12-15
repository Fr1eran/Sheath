using Spectre.Console;

namespace Sheath.Cli;

internal sealed record CliTreeNode(
    string Label,
    string? Value = null,
    IReadOnlyList<CliTreeNode>? Children = null
);

internal sealed class CliOutput
{
    private readonly IAnsiConsole _errConsole;
    private readonly bool _isInputRedirected;
    private readonly IAnsiConsole _outConsole;
    private readonly TextWriter _stderr;
    private readonly TextWriter _stdout;

    public CliOutput(
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        bool? isInputRedirected = null)
    {
        _stdout = stdout ?? Console.Out;
        _stderr = stderr ?? Console.Error;
        _isInputRedirected = isInputRedirected ?? Console.IsInputRedirected;
        _outConsole = CreateConsole(
            _stdout,
            isUnredirectedConsole: ReferenceEquals(_stdout, Console.Out) && !Console.IsOutputRedirected);
        _errConsole = CreateConsole(
            _stderr,
            isUnredirectedConsole: ReferenceEquals(_stderr, Console.Error) && !Console.IsErrorRedirected);
    }

    public bool IsInteractive => _outConsole.Profile.Capabilities.Interactive;

    public bool CanPrompt => IsInteractive && !_isInputRedirected;

    private bool UseRichOutput => IsInteractive && _outConsole.Profile.Capabilities.Ansi;

    private static IAnsiConsole CreateConsole(TextWriter writer, bool isUnredirectedConsole)
    {
        var settings = new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(writer)
        };

        if (!isUnredirectedConsole)
        {
            settings.Ansi = AnsiSupport.No;
            settings.ColorSystem = ColorSystemSupport.NoColors;
            settings.Interactive = InteractionSupport.No;
        }

        return AnsiConsole.Create(settings);
    }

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

    public void WriteTree(Tree tree)
    {
        ArgumentNullException.ThrowIfNull(tree);

        if (!UseRichOutput)
        {
            tree.Guide = TreeGuide.Ascii;
        }

        _outConsole.Write(tree);
    }

    public void WriteTree(CliTreeNode root)
    {
        ArgumentNullException.ThrowIfNull(root);

        if (!UseRichOutput)
        {
            WritePlainTreeNode(root, depth: 0);
            return;
        }

        var tree = new Tree(FormatTreeNodeMarkup(root, isRoot: true));
        if (root.Children is { Count: > 0 } children)
        {
            AddRichTreeNodes(tree, children);
        }

        _outConsole.Write(tree);
    }

    private void WritePlainTreeNode(CliTreeNode node, int depth)
    {
        string indent = depth > 0 ? new string(' ', depth * 2) : string.Empty;
        string line = node.Value is null
            ? $"{indent}{node.Label}"
            : $"{indent}{node.Label}: {node.Value}";
        WriteInfo(line);

        if (node.Children is not { Count: > 0 } children)
        {
            return;
        }

        foreach (CliTreeNode child in children)
        {
            WritePlainTreeNode(child, depth + 1);
        }
    }

    private static void AddRichTreeNodes(IHasTreeNodes parent, IReadOnlyList<CliTreeNode> children)
    {
        foreach (CliTreeNode child in children)
        {
            TreeNode childNode = parent.AddNode(FormatTreeNodeMarkup(child, isRoot: false));
            if (child.Children is { Count: > 0 } grandChildren)
            {
                AddRichTreeNodes(childNode, grandChildren);
            }
        }
    }

    private static Markup FormatTreeNodeMarkup(CliTreeNode node, bool isRoot)
    {
        string escapedLabel = Markup.Escape(node.Label);
        string labelMarkup = isRoot ? $"[bold]{escapedLabel}[/]" : escapedLabel;
        return node.Value is null
            ? new Markup(labelMarkup)
            : new Markup($"{labelMarkup}: {Markup.Escape(node.Value)}");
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