using System.Buffers;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Sheath.Cli;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.Services;

namespace Sheath.Platform.Windows;

[SupportedOSPlatform("windows")]
[SuppressMessage(
    "Interoperability",
    "CA1416:Validate platform compatibility",
    Justification = ".NET 10 requires Windows 10+; CsWin32 emits windows5.1.2600 on Advapi32 APIs."
)]
internal sealed class WindowsScmClient : IWindowsScmClient
{
    public bool ServiceExists(string serviceName)
    {
        using CloseServiceHandleSafeHandle scm = OpenScManager(PInvoke.SC_MANAGER_CONNECT);
        using CloseServiceHandleSafeHandle? service = TryOpenService(
            scm,
            serviceName,
            PInvoke.SERVICE_QUERY_STATUS,
            out WIN32_ERROR error
        );

        if (service is not null)
        {
            return true;
        }

        if (error == WIN32_ERROR.ERROR_SERVICE_DOES_NOT_EXIST)
        {
            return false;
        }

        throw CreateWin32Exception(error, $"Failed to query service '{serviceName}'");
    }

    public unsafe void CreateOrUpdateService(
        string serviceName,
        string displayName,
        string description,
        string binaryPathName,
        bool autoStart,
        uint restartDelayMs,
        uint resetPeriodSeconds
    )
    {
        SERVICE_START_TYPE startType = autoStart
            ? SERVICE_START_TYPE.SERVICE_AUTO_START
            : SERVICE_START_TYPE.SERVICE_DEMAND_START;

        using CloseServiceHandleSafeHandle scm = OpenScManager(
            PInvoke.SC_MANAGER_CONNECT | PInvoke.SC_MANAGER_CREATE_SERVICE
        );
        using CloseServiceHandleSafeHandle service = OpenOrCreateService(
            scm,
            serviceName,
            displayName,
            startType,
            binaryPathName
        );

        if (!string.IsNullOrWhiteSpace(description))
        {
            fixed (char* descPtr = description)
            {
                var serviceDescription = new SERVICE_DESCRIPTIONW
                {
                    lpDescription = new PWSTR(descPtr),
                };

                BOOL descOk = PInvoke.ChangeServiceConfig2W(
                    service,
                    SERVICE_CONFIG.SERVICE_CONFIG_DESCRIPTION,
                    &serviceDescription
                );
                if (!descOk)
                {
                    throw CreateLastWin32Exception(
                        $"Failed to set description for Windows service '{serviceName}'"
                    );
                }
            }
        }

        SC_ACTION* actions = stackalloc SC_ACTION[3];
        for (int i = 0; i < 3; i++)
        {
            actions[i] = new SC_ACTION
            {
                Type = SC_ACTION_TYPE.SC_ACTION_RESTART,
                Delay = restartDelayMs,
            };
        }

        var failureActions = new SERVICE_FAILURE_ACTIONSW
        {
            dwResetPeriod = resetPeriodSeconds,
            lpRebootMsg = default,
            lpCommand = default,
            cActions = 3,
            lpsaActions = actions,
        };

        BOOL failureOk = PInvoke.ChangeServiceConfig2W(
            service,
            SERVICE_CONFIG.SERVICE_CONFIG_FAILURE_ACTIONS,
            &failureActions
        );
        if (!failureOk)
        {
            throw CreateLastWin32Exception(
                $"Failed to configure failure recovery for Windows service '{serviceName}'"
            );
        }

        var failureFlag = new SERVICE_FAILURE_ACTIONS_FLAG
        {
            fFailureActionsOnNonCrashFailures = true,
        };

        BOOL flagOk = PInvoke.ChangeServiceConfig2W(
            service,
            SERVICE_CONFIG.SERVICE_CONFIG_FAILURE_ACTIONS_FLAG,
            &failureFlag
        );
        if (!flagOk)
        {
            throw CreateLastWin32Exception(
                $"Failed to enable non-crash failure actions for Windows service '{serviceName}'"
            );
        }
    }

    public void DeleteService(string serviceName)
    {
        using CloseServiceHandleSafeHandle scm = OpenScManager(PInvoke.SC_MANAGER_CONNECT);
        using CloseServiceHandleSafeHandle? service = TryOpenService(
            scm,
            serviceName,
            (uint)FILE_ACCESS_RIGHTS.DELETE,
            out WIN32_ERROR openError
        );

        if (service is null)
        {
            if (openError == WIN32_ERROR.ERROR_SERVICE_DOES_NOT_EXIST)
            {
                return;
            }

            throw CreateWin32Exception(openError, $"Failed to open Windows service '{serviceName}' for deletion");
        }

        if (!PInvoke.DeleteService(service))
        {
            var deleteError = (WIN32_ERROR)Marshal.GetLastPInvokeError();
            if (deleteError == WIN32_ERROR.ERROR_SERVICE_MARKED_FOR_DELETE)
            {
                return;
            }

            throw CreateWin32Exception(deleteError, $"Failed to delete Windows service '{serviceName}'");
        }
    }

    public void StartService(string serviceName)
    {
        using CloseServiceHandleSafeHandle scm = OpenScManager(PInvoke.SC_MANAGER_CONNECT);
        using CloseServiceHandleSafeHandle service = OpenRequiredService(scm, serviceName, PInvoke.SERVICE_START);

        if (!PInvoke.StartService(service))
        {
            var error = (WIN32_ERROR)Marshal.GetLastPInvokeError();
            if (error == WIN32_ERROR.ERROR_SERVICE_ALREADY_RUNNING)
            {
                return;
            }

            throw CreateWin32Exception(error, $"Failed to start Windows service '{serviceName}'");
        }
    }

    public void SendControl(string serviceName, uint controlCode)
    {
        uint desiredAccess = controlCode == PInvoke.SERVICE_CONTROL_STOP
            ? PInvoke.SERVICE_STOP
            : PInvoke.SERVICE_USER_DEFINED_CONTROL;

        using CloseServiceHandleSafeHandle scm = OpenScManager(PInvoke.SC_MANAGER_CONNECT);
        using CloseServiceHandleSafeHandle service = OpenRequiredService(scm, serviceName, desiredAccess);

        if (!PInvoke.ControlService(service, controlCode, out _))
        {
            var error = (WIN32_ERROR)Marshal.GetLastPInvokeError();
            if (error == WIN32_ERROR.ERROR_SERVICE_NOT_ACTIVE)
            {
                return;
            }

            throw CreateWin32Exception(
                error,
                $"Failed to send control code {controlCode} to Windows service '{serviceName}'"
            );
        }
    }

    public WindowsServiceStatusSnapshot QueryStatus(string serviceName)
    {
        using CloseServiceHandleSafeHandle scm = OpenScManager(PInvoke.SC_MANAGER_CONNECT);
        using CloseServiceHandleSafeHandle? service = TryOpenService(
            scm,
            serviceName,
            PInvoke.SERVICE_QUERY_STATUS | PInvoke.SERVICE_QUERY_CONFIG,
            out WIN32_ERROR openError
        );

        if (service is null)
        {
            if (openError == WIN32_ERROR.ERROR_SERVICE_DOES_NOT_EXIST)
            {
                return new WindowsServiceStatusSnapshot(
                    Exists: false,
                    State: WindowsServiceState.Stopped,
                    ProcessId: null,
                    Win32ExitCode: 0,
                    ServiceSpecificExitCode: 0,
                    StartType: WindowsServiceStartType.Other
                );
            }

            throw CreateWin32Exception(openError, $"Failed to query Windows service '{serviceName}'");
        }

        SERVICE_STATUS_PROCESS statusProcess = default;
        Span<byte> statusBuffer = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref statusProcess, 1));
        if (!PInvoke.QueryServiceStatusEx(
                service,
                SC_STATUS_TYPE.SC_STATUS_PROCESS_INFO,
                statusBuffer,
                out _))
        {
            throw CreateLastWin32Exception($"Failed to query status for Windows service '{serviceName}'");
        }

        WindowsServiceStartType startType = QueryStartType(service, serviceName);
        int? processId = statusProcess.dwProcessId > 0 ? unchecked((int)statusProcess.dwProcessId) : null;

        return new WindowsServiceStatusSnapshot(
            Exists: true,
            State: MapState(statusProcess.dwCurrentState),
            ProcessId: processId,
            Win32ExitCode: statusProcess.dwWin32ExitCode,
            ServiceSpecificExitCode: statusProcess.dwServiceSpecificExitCode,
            StartType: startType
        );
    }

    private static CloseServiceHandleSafeHandle OpenScManager(uint desiredAccess)
    {
        CloseServiceHandleSafeHandle handle = PInvoke.OpenSCManager(null, null, desiredAccess);
        if (handle.IsInvalid)
        {
            Exception ex = CreateLastWin32Exception("Failed to open Windows Service Control Manager");
            handle.Dispose();
            throw ex;
        }

        return handle;
    }

    private static CloseServiceHandleSafeHandle? TryOpenService(
        CloseServiceHandleSafeHandle scm,
        string serviceName,
        uint desiredAccess,
        out WIN32_ERROR error
    )
    {
        CloseServiceHandleSafeHandle handle = PInvoke.OpenService(scm, serviceName, desiredAccess);
        if (handle.IsInvalid)
        {
            error = (WIN32_ERROR)Marshal.GetLastPInvokeError();
            handle.Dispose();
            return null;
        }

        error = WIN32_ERROR.NO_ERROR;
        return handle;
    }

    private static CloseServiceHandleSafeHandle OpenRequiredService(
        CloseServiceHandleSafeHandle scm,
        string serviceName,
        uint desiredAccess
    )
    {
        CloseServiceHandleSafeHandle? service = TryOpenService(scm, serviceName, desiredAccess, out WIN32_ERROR error);
        if (service is not null)
        {
            return service;
        }

        if (error == WIN32_ERROR.ERROR_SERVICE_DOES_NOT_EXIST)
        {
            throw new CliCommandException(
                ExitCodes.ServiceUnavailable,
                $"Windows service '{serviceName}' is not installed."
            );
        }

        throw CreateWin32Exception(error, $"Failed to open Windows service '{serviceName}'");
    }

    private static CloseServiceHandleSafeHandle OpenOrCreateService(
        CloseServiceHandleSafeHandle scm,
        string serviceName,
        string displayName,
        SERVICE_START_TYPE startType,
        string binaryPathName
    )
    {
        const uint desiredAccess = PInvoke.SERVICE_CHANGE_CONFIG | PInvoke.SERVICE_START;
        CloseServiceHandleSafeHandle? existing = TryOpenService(
            scm,
            serviceName,
            desiredAccess,
            out WIN32_ERROR openError
        );
        if (existing is not null)
        {
            BOOL updated = PInvoke.ChangeServiceConfig(
                existing,
                ENUM_SERVICE_TYPE.SERVICE_WIN32_OWN_PROCESS,
                startType,
                SERVICE_ERROR.SERVICE_ERROR_NORMAL,
                binaryPathName,
                lpLoadOrderGroup: null,
                lpDependencies: null,
                lpServiceStartName: null,
                lpPassword: null,
                lpDisplayName: displayName
            );
            if (!updated)
            {
                Exception ex = CreateLastWin32Exception($"Failed to update Windows service '{serviceName}'");
                existing.Dispose();
                throw ex;
            }

            return existing;
        }

        if (openError != WIN32_ERROR.ERROR_SERVICE_DOES_NOT_EXIST)
        {
            throw CreateWin32Exception(openError, $"Failed to open Windows service '{serviceName}'");
        }

        CloseServiceHandleSafeHandle created = PInvoke.CreateService(
            scm,
            serviceName,
            displayName,
            desiredAccess,
            ENUM_SERVICE_TYPE.SERVICE_WIN32_OWN_PROCESS,
            startType,
            SERVICE_ERROR.SERVICE_ERROR_NORMAL,
            binaryPathName,
            lpLoadOrderGroup: null,
            lpDependencies: null,
            lpServiceStartName: null,
            lpPassword: null
        );
        if (created.IsInvalid)
        {
            Exception ex = CreateLastWin32Exception($"Failed to create Windows service '{serviceName}'");
            created.Dispose();
            throw ex;
        }

        return created;
    }

    private static unsafe WindowsServiceStartType QueryStartType(CloseServiceHandleSafeHandle service, string serviceName)
    {
        _ = PInvoke.QueryServiceConfig(service, null, 0, out uint bytesNeeded);
        var firstError = (WIN32_ERROR)Marshal.GetLastPInvokeError();
        if (firstError != WIN32_ERROR.ERROR_INSUFFICIENT_BUFFER || bytesNeeded == 0)
        {
            throw CreateWin32Exception(
                firstError,
                $"Failed to determine config buffer size for Windows service '{serviceName}'"
            );
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent((int)bytesNeeded);
        try
        {
            fixed (byte* bufferPtr = buffer)
            {
                if (!PInvoke.QueryServiceConfig(
                        service,
                        (QUERY_SERVICE_CONFIGW*)bufferPtr,
                        bytesNeeded,
                        out _))
                {
                    throw CreateLastWin32Exception($"Failed to query config for Windows service '{serviceName}'");
                }
            }

            QUERY_SERVICE_CONFIGW config = MemoryMarshal.Read<QUERY_SERVICE_CONFIGW>(buffer);
            return config.dwStartType switch
            {
                SERVICE_START_TYPE.SERVICE_AUTO_START => WindowsServiceStartType.AutoStart,
                SERVICE_START_TYPE.SERVICE_DEMAND_START => WindowsServiceStartType.DemandStart,
                SERVICE_START_TYPE.SERVICE_DISABLED => WindowsServiceStartType.Disabled,
                _ => WindowsServiceStartType.Other,
            };
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static WindowsServiceState MapState(SERVICE_STATUS_CURRENT_STATE state) =>
        state switch
        {
            SERVICE_STATUS_CURRENT_STATE.SERVICE_STOPPED => WindowsServiceState.Stopped,
            SERVICE_STATUS_CURRENT_STATE.SERVICE_START_PENDING => WindowsServiceState.StartPending,
            SERVICE_STATUS_CURRENT_STATE.SERVICE_STOP_PENDING => WindowsServiceState.StopPending,
            SERVICE_STATUS_CURRENT_STATE.SERVICE_RUNNING => WindowsServiceState.Running,
            SERVICE_STATUS_CURRENT_STATE.SERVICE_CONTINUE_PENDING => WindowsServiceState.ContinuePending,
            SERVICE_STATUS_CURRENT_STATE.SERVICE_PAUSE_PENDING => WindowsServiceState.PausePending,
            SERVICE_STATUS_CURRENT_STATE.SERVICE_PAUSED => WindowsServiceState.Paused,
            _ => WindowsServiceState.Unknown,
        };

    private static Exception CreateLastWin32Exception(string context) =>
        CreateWin32Exception((WIN32_ERROR)Marshal.GetLastPInvokeError(), context);

    private static Exception CreateWin32Exception(WIN32_ERROR error, string context)
    {
        if (error == WIN32_ERROR.ERROR_ACCESS_DENIED)
        {
            return new UnauthorizedAccessException(
                $"{context}: access denied. {WindowsElevationHelper.BuildGeneralElevationHint()}"
            );
        }

        var win32 = new Win32Exception(unchecked((int)error));
        return new CliCommandException(
            ExitCodes.GeneralError,
            $"{context} (Win32 error {(uint)error}): {win32.Message}"
        );
    }
}
