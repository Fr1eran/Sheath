using System.CommandLine;
using System.Globalization;
using Sheath.Core;
using Sheath.Orchestration;

namespace Sheath.Cli;

internal static class StatusCommand
{
    public static Command Build(SheathRuntime runtime, Option<bool> yesOption)
    {
        _ = yesOption;

        var verboseOption = new Option<bool>("--verbose")
        {
            Description = "Show detailed runtime, core, config, and warning information"
        };

        var command = new Command("status", "Show sing-box runtime status")
        {
            verboseOption,
        };

        command.SetAction(async (parseResult, ct) =>
        {
            bool verbose = parseResult.GetValue(verboseOption);
            RuntimeStatusSnapshot snapshot = await runtime.RuntimeBackend.ProbeAsync(ct);
            CoreListResult coreList = await runtime.CreateCoreManager().ListAsync(ct: ct);
            ProfilesManifestDto profiles = await runtime.ProfileStore.LoadManifestAsync(ct);

            if (verbose)
            {
                runtime.Output.WriteTree(BuildVerboseTree(snapshot, coreList, profiles));
            }
            else
            {
                WriteSummaryPanel(runtime.Output, snapshot, coreList, profiles);
            }

            return snapshot.IsRunning
                ? ExitCodes.Success
                : ExitCodes.ServiceUnavailable;
        });

        return command;
    }

    private static void WriteSummaryPanel(
        CliOutput output,
        RuntimeStatusSnapshot snapshot,
        CoreListResult coreList,
        ProfilesManifestDto profiles)
    {
        (CoreListEntry? activeEntry, CoreListEntry? pendingEntry, string activeDisplay, string _) =
            ResolveCoreSummary(coreList);
        string configuredCoreDisplay = coreList.PreferSystemCore || activeEntry is null
            ? activeDisplay
            : $"{activeEntry.Version} ({coreList.ActiveChannel.ToString().ToLowerInvariant()})";

        var rows = new List<(string Key, string Value)>
        {
            ("State", FormatState(snapshot.State)),
        };

        if (snapshot.Pid is { } pid)
        {
            rows.Add(("PID", pid.ToString(CultureInfo.InvariantCulture)));
        }

        if (snapshot.IsRunning || snapshot.IsStale)
        {
            rows.Add(("Elevated", snapshot.Elevated ? "yes" : "no"));
        }

        if (snapshot.Uptime is { } uptime)
        {
            rows.Add(("Uptime", FormatUptime(uptime)));
        }

        if (snapshot.RssBytes is { } rssBytes)
        {
            rows.Add(("Memory", FormatBytes(rssBytes)));
        }

        if (!string.IsNullOrWhiteSpace(snapshot.CoreVersion))
        {
            string runningCoreDisplay = snapshot.CoreChannel is { } channel
                ? $"{snapshot.CoreVersion} ({channel.ToString().ToLowerInvariant()})"
                : snapshot.CoreVersion;
            bool hasActiveDrift = !coreList.PreferSystemCore
                && activeEntry is not null
                && !string.Equals(runningCoreDisplay, configuredCoreDisplay, StringComparison.Ordinal);
            rows.Add((
                "Core",
                hasActiveDrift
                    ? $"{runningCoreDisplay} (active: {configuredCoreDisplay})"
                    : runningCoreDisplay));
        }
        else
        {
            rows.Add(("Core", configuredCoreDisplay));
        }

        if (pendingEntry is not null)
        {
            rows.Add(("Pending", pendingEntry.Version));
        }

        rows.Add(("Profile", string.IsNullOrWhiteSpace(profiles.ActiveProfile) ? "none" : profiles.ActiveProfile));

        if (!string.IsNullOrWhiteSpace(snapshot.ConfigPath))
        {
            rows.Add((snapshot.IsDirectory ? "Config dir" : "Config", snapshot.ConfigPath));
        }

        if (!string.IsNullOrWhiteSpace(snapshot.LogPath))
        {
            rows.Add(("Log", snapshot.LogPath));
        }

        if (snapshot.Warnings.Count > 0)
        {
            rows.Add(("Warnings", $"{snapshot.Warnings.Count} ({string.Join("; ", snapshot.Warnings)})"));
        }

        output.WriteKeyValuePanel("sheath status", rows);
    }

    private static CliTreeNode BuildVerboseTree(
        RuntimeStatusSnapshot snapshot,
        CoreListResult coreList,
        ProfilesManifestDto profiles)
    {
        (_, _, string activeDisplay, string pendingDisplay) = ResolveCoreSummary(coreList);

        var coreNode = new CliTreeNode(
            "Core",
            Children:
            [
                new CliTreeNode("Mode", coreList.PreferSystemCore ? "system" : "managed"),
                new CliTreeNode("Channel", coreList.ActiveChannel.ToString().ToLowerInvariant()),
                new CliTreeNode("Active", activeDisplay),
                new CliTreeNode("Pending", pendingDisplay),
            ]);

        var configNode = new CliTreeNode(
            "Config",
            Children:
            [
                new CliTreeNode("Profile", string.IsNullOrWhiteSpace(profiles.ActiveProfile) ? "none" : profiles.ActiveProfile),
                new CliTreeNode("Path", snapshot.ConfigPath ?? "n/a"),
                new CliTreeNode(
                    "Type",
                    snapshot.ConfigPath is null
                        ? "n/a"
                        : (snapshot.IsDirectory ? "directory" : "file")),
            ]);

        var runtimeNode = new CliTreeNode(
            "Runtime",
            Children:
            [
                new CliTreeNode("State", FormatState(snapshot.State)),
                new CliTreeNode("PID", snapshot.Pid?.ToString(CultureInfo.InvariantCulture) ?? "n/a"),
                new CliTreeNode("Elevated", snapshot.Elevated ? "yes" : "no"),
                new CliTreeNode("Uptime", snapshot.Uptime is { } u ? FormatUptime(u) : "n/a"),
                new CliTreeNode("Memory", snapshot.RssBytes is { } r ? FormatBytes(r) : "n/a"),
                new CliTreeNode("Working dir", snapshot.WorkingDirectory ?? "n/a"),
                new CliTreeNode("Log", snapshot.LogPath ?? "n/a"),
            ]);

        CliTreeNode[] warningChildren = snapshot.Warnings.Count == 0
            ? [new CliTreeNode("None")]
            : [.. snapshot.Warnings.Select(static w => new CliTreeNode(w))];

        var warningsNode = new CliTreeNode("Recent warnings", Children: warningChildren);

        return new CliTreeNode(
            "sheath status",
            Children: [coreNode, configNode, runtimeNode, warningsNode]);
    }

    private static (CoreListEntry? ActiveEntry, CoreListEntry? PendingEntry, string ActiveDisplay, string PendingDisplay)
        ResolveCoreSummary(CoreListResult coreList)
    {
        CoreListEntry? activeEntry = coreList.Entries.FirstOrDefault(static e => e.IsActive);
        CoreListEntry? pendingEntry = coreList.Entries.FirstOrDefault(e =>
            e.IsPending && e.Channel == coreList.ActiveChannel);

        string activeDisplay = coreList.PreferSystemCore
            ? coreList.ExternalCore?.BinaryPath ?? "system (not found)"
            : activeEntry?.Version ?? "none";

        string pendingDisplay = pendingEntry?.Version ?? "none";
        return (activeEntry, pendingEntry, activeDisplay, pendingDisplay);
    }

    private static string FormatState(RuntimeInstanceState state) =>
        state switch
        {
            RuntimeInstanceState.Running => "running",
            RuntimeInstanceState.Stale => "stale (process exited)",
            _ => "not running",
        };

    private static string FormatUptime(TimeSpan uptime)
    {
        if (uptime.TotalDays >= 1)
        {
            return $"{(int)uptime.TotalDays}d {uptime.Hours}h {uptime.Minutes}m {uptime.Seconds}s";
        }

        if (uptime.TotalHours >= 1)
        {
            return $"{(int)uptime.TotalHours}h {uptime.Minutes}m {uptime.Seconds}s";
        }

        if (uptime.TotalMinutes >= 1)
        {
            return $"{(int)uptime.TotalMinutes}m {uptime.Seconds}s";
        }

        return $"{(int)uptime.TotalSeconds}s";
    }

    private static string FormatBytes(long bytes)
    {
        const double kB = 1024.0;
        const double mB = kB * 1024.0;
        const double gB = mB * 1024.0;

        if (bytes >= gB)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:0.00} GiB", bytes / gB);
        }

        if (bytes >= mB)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:0.0} MiB", bytes / mB);
        }

        if (bytes >= kB)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:0.0} KiB", bytes / kB);
        }

        return string.Format(CultureInfo.InvariantCulture, "{0} B", bytes);
    }
}
