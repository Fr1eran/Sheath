using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Sheath.Core;
using Sheath.Orchestration;
using Spectre.Console;

namespace Sheath.Cli;

internal static class ProfileCommands
{
    public static Command Build(
        SheathPaths paths,
        CliOutput output,
        Option<bool> yesOption,
        Func<HttpClient>? httpClientFactory = null,
        IProcessRunner? processRunner = null,
        CoreLocator? coreLocator = null,
        Func<Stream>? rawOutputStreamFactory = null)
    {
        Func<HttpClient> resolvedHttpFactory = httpClientFactory ?? ProfileFetcher.CreateHttpClient;
        IProcessRunner resolvedProcessRunner = processRunner ?? new ProcessRunner();

        var profileCommand = new Command("profile", "Manage sing-box profiles and subscriptions")
        {
            BuildAddCommand(paths, output, resolvedHttpFactory, resolvedProcessRunner, coreLocator),
            BuildListCommand(paths, output),
            BuildUseCommand(paths, output),
            BuildRemoveCommand(paths, output, yesOption),
            BuildShowCommand(paths, output, rawOutputStreamFactory),
            BuildUpdateCommand(paths, output, resolvedHttpFactory, resolvedProcessRunner, coreLocator),
        };

        return profileCommand;
    }

    private static Command BuildAddCommand(
        SheathPaths paths,
        CliOutput output,
        Func<HttpClient> httpClientFactory,
        IProcessRunner processRunner,
        CoreLocator? coreLocator)
    {
        var sourceArg = new Argument<string>("source")
        {
            Description = "Local config file path or HTTP/HTTPS subscription URL"
        };
        var nameOption = new Option<string?>("--name")
        {
            Description = "Custom name for the managed profile"
        };
        var forceOption = new Option<bool>("--force")
        {
            Description = "Overwrite an existing profile with the same name"
        };

        var command = new Command("add", "Import a local sing-box config or remote subscription URL")
        {
            sourceArg,
            nameOption,
            forceOption,
        };

        command.SetAction((parseResult, ct) => ExecuteAsync(output, async token =>
        {
            string? rawSource = parseResult.GetValue(sourceArg);
            if (string.IsNullOrWhiteSpace(rawSource))
            {
                throw new CliCommandException(
                    ExitCodes.InvalidArguments,
                    "Source path or URL cannot be empty.");
            }

            string source = rawSource.Trim();
            bool isRemote =
                source.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || source.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

            string? explicitName = GetOptionalNonEmptyOption(parseResult, nameOption);
            string profileName = ResolveAddProfileName(source, isRemote, explicitName);
            bool overwrite = parseResult.GetValue(forceOption);

            var profileStore = new ProfileStore(paths);
            ProfilesManifestDto beforeManifest = await profileStore.LoadManifestAsync(token);
            bool willAutoActivate = string.IsNullOrWhiteSpace(beforeManifest.ActiveProfile);
            bool isActiveAfter = willAutoActivate
                || string.Equals(beforeManifest.ActiveProfile, profileName, StringComparison.OrdinalIgnoreCase);

            using HttpClient httpClient = httpClientFactory();
            ProfileManager manager = CreateManager(paths, profileStore, httpClient, processRunner, coreLocator);

            string statusMessage = isRemote
                ? $"Fetching and validating '{profileName}'..."
                : $"Validating '{profileName}'...";

            ProfileOperationResult result = await output.RunStatusAsync(
                statusMessage,
                (_, statusCt) => isRemote
                    ? manager.AddRemoteAsync(profileName, source, overwrite, statusCt)
                    : manager.AddLocalAsync(profileName, source, overwrite, statusCt),
                token);

            if (!result.IsSuccess)
            {
                WriteValidationFailure(output, parseResult, result.CheckResult);
                return ExitCodes.ConfigCheckFailed;
            }

            WriteValidationWarningIfAny(output, result.CheckResult);

            string activeNote = willAutoActivate ? " (activated)" : string.Empty;
            output.WriteSuccess($"Added profile '{profileName}'{activeNote}.");
            output.WriteInfo(
                isActiveAfter
                    ? $"Next: run 'sheath profile show {profileName}' to inspect it."
                    : $"Next: run 'sheath profile use {profileName}' to activate it.");
            return ExitCodes.Success;
        }, ct));

        return command;
    }

    private static Command BuildListCommand(SheathPaths paths, CliOutput output)
    {
        var command = new Command("list", "List managed sing-box profiles");

        command.SetAction((_, ct) => ExecuteAsync(output, async token =>
        {
            var profileStore = new ProfileStore(paths);
            IReadOnlyList<ProfileStatusRecord> items = await profileStore.ListAsync(token);

            if (items.Count == 0)
            {
                output.WriteInfo("No profiles found. Run 'sheath profile add <path|url>' to add one.");
                return ExitCodes.Success;
            }

            var table = new Table();
            table.AddColumn("Name");
            table.AddColumn("Type");
            table.AddColumn("Status");
            table.AddColumn("Updated");

            foreach (ProfileStatusRecord item in items)
            {
                string nameDisplay = item.IsActive ? $"* {item.Name}" : item.Name;
                string typeDisplay = item.Entry.Remote is null ? "local" : "remote";
                string statusDisplay = item.Exists ? "Ready" : "Missing";
                string updatedDisplay = item.Entry.Remote is { } remote
                    ? remote.UpdatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                    : "-";

                table.AddRow(
                    Markup.Escape(nameDisplay),
                    Markup.Escape(typeDisplay),
                    Markup.Escape(statusDisplay),
                    Markup.Escape(updatedDisplay));
            }

            output.WriteTable(table);
            return ExitCodes.Success;
        }, ct));

        return command;
    }

    private static Command BuildUseCommand(SheathPaths paths, CliOutput output)
    {
        var nameArg = new Argument<string?>("name")
        {
            Arity = ArgumentArity.ZeroOrOne,
            Description = "Profile name to activate"
        };

        var command = new Command("use", "Set the active sing-box profile")
        {
            nameArg,
        };

        command.SetAction((parseResult, ct) => ExecuteAsync(output, async token =>
        {
            string? targetName = GetOptionalNonEmptyArgument(parseResult, nameArg);
            var profileStore = new ProfileStore(paths);

            if (targetName is null)
            {
                List<ProfileStatusRecord> available =
                [
                    .. (await profileStore.ListAsync(token)).Where(static r => r.Exists)
                ];

                if (available.Count == 0)
                {
                    throw new CliCommandException(
                        ExitCodes.GeneralError,
                        "No usable profiles found.",
                        "Run 'sheath profile add <path|url>' to import one first.");
                }

                ProfileStatusRecord selected = await output.PromptSelectAsync(
                    "Select a profile to activate:",
                    available,
                    "Pass a profile name: 'sheath profile use <name>'.",
                    static r => $"{r.Name} ({(r.Entry.Remote is null ? "local" : "remote")})",
                    token);

                targetName = selected.Name;
            }

            (string activatedName, _) = await profileStore.SetActiveAsync(targetName, token);
            output.WriteSuccess($"Activated profile '{activatedName}'.");
            output.WriteInfo($"Next: run 'sheath profile show {activatedName}' to inspect it.");
            return ExitCodes.Success;
        }, ct));

        return command;
    }

    private static Command BuildRemoveCommand(
        SheathPaths paths,
        CliOutput output,
        Option<bool> yesOption)
    {
        var nameArg = new Argument<string?>("name")
        {
            Arity = ArgumentArity.ZeroOrOne,
            Description = "Profile name to remove"
        };

        var command = new Command("remove", "Remove a managed sing-box profile")
        {
            nameArg,
        };

        command.SetAction((parseResult, ct) => ExecuteAsync(output, async token =>
        {
            string? targetName = GetOptionalNonEmptyArgument(parseResult, nameArg);
            bool assumeYes = parseResult.GetValue(yesOption);
            var profileStore = new ProfileStore(paths);

            string canonicalName;
            bool wasActive;
            if (targetName is null)
            {
                IReadOnlyList<ProfileStatusRecord> items = await profileStore.ListAsync(token);
                if (items.Count == 0)
                {
                    throw new CliCommandException(
                        ExitCodes.GeneralError,
                        "No profiles found to remove.");
                }

                ProfileStatusRecord selected = await output.PromptSelectAsync(
                    "Select a profile to remove:",
                    items,
                    "Pass a profile name: 'sheath profile remove <name>'.",
                    static r => r.Exists ? r.Name : $"{r.Name} (missing)",
                    token);

                canonicalName = selected.Name;
                wasActive = selected.IsActive;
            }
            else
            {
                ProfilesManifestDto manifest = await profileStore.LoadManifestAsync(token);
                string validated = ProfileName.Validate(targetName);
                if (!ProfileStore.TryFindEntry(manifest, validated, out string? foundName, out _))
                {
                    throw new KeyNotFoundException($"Profile '{validated}' does not exist.");
                }

                canonicalName = foundName;
                wasActive = string.Equals(
                    manifest.ActiveProfile,
                    canonicalName,
                    StringComparison.OrdinalIgnoreCase);
            }

            bool confirmed = await output.PromptConfirmAsync(
                $"Remove profile '{canonicalName}'?",
                assumeYes,
                "Pass '--yes' ('-y') to confirm removal in non-interactive mode.",
                defaultValue: false,
                token);

            if (!confirmed)
            {
                output.WriteInfo("Removal cancelled.");
                return ExitCodes.Success;
            }

            (string removedName, _) = await profileStore.RemoveAsync(canonicalName, token);
            output.WriteSuccess($"Removed profile '{removedName}'.");

            if (wasActive)
            {
                output.WriteWarning(
                    "Active profile was cleared; no profile is currently active. Run 'sheath profile use <name>' to select another.");
            }

            return ExitCodes.Success;
        }, ct));

        return command;
    }

    private static Command BuildShowCommand(
        SheathPaths paths,
        CliOutput output,
        Func<Stream>? rawOutputStreamFactory)
    {
        var nameArg = new Argument<string?>("name")
        {
            Arity = ArgumentArity.ZeroOrOne,
            Description = "Profile name to inspect (defaults to active profile)"
        };
        var pathOption = new Option<bool>("--path")
        {
            Description = "Print the absolute path of the profile file"
        };
        var rawOption = new Option<bool>("--raw")
        {
            Description = "Write raw configuration bytes directly to stdout"
        };
        var showUrlOption = new Option<bool>("--show-url")
        {
            Description = "Display the full unredacted subscription URL for a remote profile"
        };

        var command = new Command("show", "Show details or raw contents of a sing-box profile")
        {
            nameArg,
            pathOption,
            rawOption,
            showUrlOption,
        };

        command.SetAction((parseResult, ct) => ExecuteAsync(output, async token =>
        {
            bool printPath = parseResult.GetValue(pathOption);
            bool printRaw = parseResult.GetValue(rawOption);
            bool showFullUrl = parseResult.GetValue(showUrlOption);

            int modeCount = (printPath ? 1 : 0) + (printRaw ? 1 : 0) + (showFullUrl ? 1 : 0);
            if (modeCount > 1)
            {
                throw new CliCommandException(
                    ExitCodes.InvalidArguments,
                    "Options '--path', '--raw', and '--show-url' are mutually exclusive.",
                    "Specify at most one output mode flag.");
            }

            string? requestedName = GetOptionalNonEmptyArgument(parseResult, nameArg);
            var profileStore = new ProfileStore(paths);

            ProfileStatusRecord record = requestedName is not null
                ? await profileStore.GetAsync(requestedName, token)
                : await profileStore.ResolveActiveAsync(token)
                  ?? throw new CliCommandException(
                      ExitCodes.InvalidArguments,
                      "No active profile is set.",
                      "Specify a profile name or run 'sheath profile use <name>' first.");

            if (printPath)
            {
                await parseResult.InvocationConfiguration.Output.WriteLineAsync(record.FilePath);
                return ExitCodes.Success;
            }

            if (printRaw)
            {
                await using FileStream source = File.OpenRead(record.FilePath);
                Stream rawOut = rawOutputStreamFactory?.Invoke() ?? Console.OpenStandardOutput();
                await source.CopyToAsync(rawOut, token);
                await rawOut.FlushAsync(token);
                return ExitCodes.Success;
            }

            if (showFullUrl && record.Entry.Remote is null)
            {
                throw new CliCommandException(
                    ExitCodes.InvalidArguments,
                    $"Profile '{record.Name}' is a local profile and has no remote URL.");
            }

            WriteProfileDetails(output, record, showFullUrl);
            return ExitCodes.Success;
        }, ct));

        return command;
    }

    private static Command BuildUpdateCommand(
        SheathPaths paths,
        CliOutput output,
        Func<HttpClient> httpClientFactory,
        IProcessRunner processRunner,
        CoreLocator? coreLocator)
    {
        var nameArg = new Argument<string?>("name")
        {
            Arity = ArgumentArity.ZeroOrOne,
            Description = "Remote profile name to update (defaults to active profile)"
        };

        var command = new Command("update", "Re-fetch and validate a remote subscription profile")
        {
            nameArg,
        };

        command.SetAction((parseResult, ct) => ExecuteAsync(output, async token =>
        {
            string? requestedName = GetOptionalNonEmptyArgument(parseResult, nameArg);
            var profileStore = new ProfileStore(paths);

            string targetName;
            if (requestedName is not null)
            {
                targetName = requestedName;
            }
            else
            {
                ProfileStatusRecord active = await profileStore.ResolveActiveAsync(token)
                    ?? throw new CliCommandException(
                        ExitCodes.InvalidArguments,
                        "No active profile is set.",
                        "Specify a profile name or run 'sheath profile use <name>' first.");
                targetName = active.Name;
            }

            using HttpClient httpClient = httpClientFactory();
            ProfileManager manager = CreateManager(paths, profileStore, httpClient, processRunner, coreLocator);

            ProfileOperationResult result = await output.RunStatusAsync(
                $"Updating profile '{targetName}'...",
                (_, statusCt) => manager.UpdateAsync(targetName, statusCt),
                token);

            if (!result.IsSuccess)
            {
                WriteValidationFailure(output, parseResult, result.CheckResult);
                return ExitCodes.ConfigCheckFailed;
            }

            WriteValidationWarningIfAny(output, result.CheckResult);
            output.WriteSuccess($"Updated profile '{targetName}'.");
            output.WriteInfo($"Next: run 'sheath profile show {targetName}' to inspect details.");
            return ExitCodes.Success;
        }, ct));

        return command;
    }

    private static ProfileManager CreateManager(
        SheathPaths paths,
        ProfileStore profileStore,
        HttpClient httpClient,
        IProcessRunner processRunner,
        CoreLocator? coreLocator)
    {
        var fetcher = new ProfileFetcher(httpClient);
        var checker = new SingBoxConfigChecker(processRunner);
        var resolver = coreLocator is null ? null : new CoreBinaryResolver(paths, coreLocator);
        return new ProfileManager(paths, profileStore, fetcher, checker, resolver);
    }

    private static string ResolveAddProfileName(string source, bool isRemote, string? explicitName)
    {
        if (explicitName is not null)
        {
            return ProfileName.Validate(explicitName);
        }

        string? derived = isRemote
            ? ProfileName.DeriveFromUrl(ProfileFetcher.ValidateAndParseUrl(source))
            : ProfileName.DeriveFromLocalPath(source);

        if (derived is null)
        {
            throw new CliCommandException(
                ExitCodes.InvalidArguments,
                "Could not derive a valid profile name from the source.",
                "Specify a name explicitly with '--name <name>'.");
        }

        return derived;
    }

    private static void WriteProfileDetails(
        CliOutput output,
        ProfileStatusRecord record,
        bool showFullUrl)
    {
        long sizeBytes = new FileInfo(record.FilePath).Length;
        var lines = new List<string>
        {
            $"Name     : {record.Name}",
            $"Active   : {(record.IsActive ? "yes" : "no")}",
            $"Type     : {(record.Entry.Remote is null ? "local" : "remote")}",
            $"Path     : {record.FilePath}",
            $"Size     : {sizeBytes.ToString(CultureInfo.InvariantCulture)} bytes",
        };

        if (record.Entry.Remote is { } remote)
        {
            string urlText = showFullUrl ? remote.Url : RedactUrl(remote.Url);
            string updatedText = remote.UpdatedAtUtc.ToLocalTime()
                .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            lines.Add($"URL      : {urlText}");
            lines.Add($"Updated  : {updatedText}");
        }

        if (output.IsInteractive)
        {
            var panel = new Panel(new Markup(string.Join(Environment.NewLine, lines.Select(Markup.Escape))))
                .Header($"Profile: {Markup.Escape(record.Name)}");
            output.WriteRenderable(panel);
            return;
        }

        foreach (string line in lines)
        {
            output.WriteInfo(line);
        }
    }

    internal static string RedactUrl(string rawUrl)
    {
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out Uri? uri))
        {
            return "(invalid url)";
        }

        var builder = new UriBuilder(uri)
        {
            UserName = string.Empty,
            Password = string.Empty,
            Query = string.Empty,
            Fragment = string.Empty,
        };

        return builder.Uri.AbsoluteUri;
    }

    private static void WriteValidationFailure(
        CliOutput output,
        ParseResult parseResult,
        ConfigCheckResult checkResult)
    {
        output.WriteError("Configuration validation failed.");
        if (!string.IsNullOrWhiteSpace(checkResult.Output))
        {
            parseResult.InvocationConfiguration.Error.WriteLine(checkResult.Output);
        }
    }

    private static void WriteValidationWarningIfAny(CliOutput output, ConfigCheckResult checkResult)
    {
        if (!string.IsNullOrWhiteSpace(checkResult.Output))
        {
            output.WriteWarning(checkResult.Output);
        }
    }

    private static string? GetOptionalNonEmptyArgument(
        ParseResult parseResult,
        Argument<string?> argument)
    {
        string? value = parseResult.GetValue(argument);
        if (parseResult.GetResult(argument) is not null && string.IsNullOrWhiteSpace(value))
        {
            throw new CliCommandException(
                ExitCodes.InvalidArguments,
                $"Argument '{argument.Name}' cannot be empty.");
        }

        return value?.Trim();
    }

    private static string? GetOptionalNonEmptyOption(
        ParseResult parseResult,
        Option<string?> option)
    {
        string? value = parseResult.GetValue(option);
        if (parseResult.GetResult(option) is not null && string.IsNullOrWhiteSpace(value))
        {
            throw new CliCommandException(
                ExitCodes.InvalidArguments,
                $"Option '{option.Name}' cannot be empty.");
        }

        return value?.Trim();
    }

    private static async Task<int> ExecuteAsync(
        CliOutput output,
        Func<CancellationToken, Task<int>> action,
        CancellationToken ct)
    {
        try
        {
            return await action(ct);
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
        catch (Exception ex) when (
            ex is KeyNotFoundException
                or FileNotFoundException
                or InvalidOperationException
                or HttpRequestException
                or TimeoutException
                or InvalidDataException
                or JsonException)
        {
            output.WriteError(ex.Message);
            return ExitCodes.GeneralError;
        }
    }
}
