namespace Sheath.Platform.Windows;

internal enum WindowsServiceState
{
    Stopped,
    StartPending,
    StopPending,
    Running,
    ContinuePending,
    PausePending,
    Paused,
    Unknown,
}

internal enum WindowsServiceStartType
{
    AutoStart,
    DemandStart,
    Disabled,
    Other,
}

internal sealed record WindowsServiceStatusSnapshot(
    bool Exists,
    WindowsServiceState State,
    int? ProcessId,
    uint Win32ExitCode,
    uint ServiceSpecificExitCode,
    WindowsServiceStartType StartType
);

internal interface IWindowsScmClient
{
    bool ServiceExists(string serviceName);

    void CreateOrUpdateService(
        string serviceName,
        string displayName,
        string description,
        string binaryPathName,
        bool autoStart,
        uint restartDelayMs,
        uint resetPeriodSeconds
    );

    void DeleteService(string serviceName);

    void StartService(string serviceName);

    void SendControl(string serviceName, uint controlCode);

    WindowsServiceStatusSnapshot QueryStatus(string serviceName);
}
