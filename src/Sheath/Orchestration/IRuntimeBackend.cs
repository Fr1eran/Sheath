using Sheath.Core;

namespace Sheath.Orchestration;

internal enum RuntimeInstanceState
{
    NotRunning,
    Running,
    Stale,
}

internal enum RuntimeStopOutcome
{
    NotRunning,
    Stopped,
    TimedOut,
}

internal sealed record RuntimeStatusSnapshot(
    RuntimeInstanceState State,
    int? Pid = null,
    DateTimeOffset? StartedAtUtc = null,
    TimeSpan? Uptime = null,
    long? RssBytes = null,
    bool Elevated = false,
    string? CoreVersion = null,
    CoreChannel? CoreChannel = null,
    string? ConfigPath = null,
    bool IsDirectory = false,
    string? WorkingDirectory = null,
    string? LogPath = null,
    IReadOnlyList<string>? RecentWarnings = null
)
{
    public bool IsRunning => State == RuntimeInstanceState.Running;

    public bool IsStale => State == RuntimeInstanceState.Stale;

    public IReadOnlyList<string> Warnings => RecentWarnings ?? [];
}

internal sealed record RuntimeStopResult(
    RuntimeStopOutcome Outcome,
    int? Pid = null,
    bool ForcedKill = false,
    bool StaleStateCleaned = false
);

internal interface IRuntimeBackend
{
    Task<RuntimeStatusSnapshot> ProbeAsync(CancellationToken ct = default);

    Task<RuntimeStopResult> StopAsync(
        TimeSpan? timeout = null,
        bool force = false,
        bool allowInteractivePrompt = false,
        CancellationToken ct = default
    );

    Task ReadLogsAsync(
        int lines = 100,
        bool follow = false,
        Func<string, CancellationToken, ValueTask>? onLine = null,
        CancellationToken ct = default
    );
}
