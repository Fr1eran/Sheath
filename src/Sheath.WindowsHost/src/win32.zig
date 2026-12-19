const std = @import("std");

pub const BOOL = c_int;
pub const TRUE: BOOL = 1;
pub const FALSE: BOOL = 0;
pub const WORD = u16;
pub const DWORD = u32;
pub const HANDLE = *anyopaque;
pub const SERVICE_STATUS_HANDLE = *anyopaque;
pub const LPCWSTR = [*:0]const u16;
pub const LPWSTR = [*:0]u16;
pub const LPVOID = *anyopaque;
pub const SIZE_T = usize;
pub const ULONG_PTR = usize;

pub const INVALID_HANDLE_VALUE: HANDLE = @ptrFromInt(std.math.maxInt(usize));

// Error codes
pub const NO_ERROR: DWORD = 0;
pub const ERROR_CALL_NOT_IMPLEMENTED: DWORD = 120;
pub const ERROR_FAILED_SERVICE_CONTROLLER_CONNECT: DWORD = 1063;
pub const ERROR_SERVICE_SPECIFIC_ERROR: DWORD = 1066;

// File / share / move flags
pub const GENERIC_READ: DWORD = 0x8000_0000;
pub const GENERIC_WRITE: DWORD = 0x4000_0000;
pub const FILE_SHARE_READ: DWORD = 0x0000_0001;
pub const FILE_SHARE_WRITE: DWORD = 0x0000_0002;
pub const FILE_SHARE_DELETE: DWORD = 0x0000_0004;
pub const CREATE_ALWAYS: DWORD = 2;
pub const OPEN_EXISTING: DWORD = 3;
pub const OPEN_ALWAYS: DWORD = 4;
pub const FILE_ATTRIBUTE_NORMAL: DWORD = 0x0000_0080;
pub const FILE_END: DWORD = 2;
pub const MOVEFILE_REPLACE_EXISTING: DWORD = 0x0000_0001;
pub const MOVEFILE_WRITE_THROUGH: DWORD = 0x0000_0008;

// Handle / process / job / wait flags
pub const HANDLE_FLAG_INHERIT: DWORD = 0x0000_0001;
pub const STARTF_USESTDHANDLES: DWORD = 0x0000_0100;
pub const CREATE_SUSPENDED: DWORD = 0x0000_0004;
pub const CREATE_NEW_PROCESS_GROUP: DWORD = 0x0000_0200;
pub const CTRL_BREAK_EVENT: DWORD = 1;
pub const INFINITE: DWORD = 0xFFFF_FFFF;
pub const WAIT_OBJECT_0: DWORD = 0x0000_0000;
pub const WAIT_FAILED: DWORD = 0xFFFF_FFFF;

// Job object info class & limit flags
pub const JobObjectExtendedLimitInformation: c_int = 9;
pub const JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE: DWORD = 0x0000_2000;

// Service Control Manager (SCM) constants
pub const SERVICE_WIN32_OWN_PROCESS: DWORD = 0x0000_0010;
pub const SERVICE_STOPPED: DWORD = 0x0000_0001;
pub const SERVICE_START_PENDING: DWORD = 0x0000_0002;
pub const SERVICE_STOP_PENDING: DWORD = 0x0000_0003;
pub const SERVICE_RUNNING: DWORD = 0x0000_0004;
pub const SERVICE_ACCEPT_STOP: DWORD = 0x0000_0001;
pub const SERVICE_ACCEPT_SHUTDOWN: DWORD = 0x0000_0004;
pub const SERVICE_CONTROL_STOP: DWORD = 0x0000_0001;
pub const SERVICE_CONTROL_INTERROGATE: DWORD = 0x0000_0004;
pub const SERVICE_CONTROL_SHUTDOWN: DWORD = 0x0000_0005;
pub const SERVICE_CONTROL_FORCE_STOP: DWORD = 128;

pub const SRWLOCK = extern struct {
    ptr: ?*anyopaque = null,
};

pub const SECURITY_ATTRIBUTES = extern struct {
    nLength: DWORD = @sizeOf(SECURITY_ATTRIBUTES),
    lpSecurityDescriptor: ?LPVOID = null,
    bInheritHandle: BOOL = FALSE,
};

pub const STARTUPINFOW = extern struct {
    cb: DWORD = @sizeOf(STARTUPINFOW),
    lpReserved: ?LPWSTR = null,
    lpDesktop: ?LPWSTR = null,
    lpTitle: ?LPWSTR = null,
    dwX: DWORD = 0,
    dwY: DWORD = 0,
    dwXSize: DWORD = 0,
    dwYSize: DWORD = 0,
    dwXCountChars: DWORD = 0,
    dwYCountChars: DWORD = 0,
    dwFillAttribute: DWORD = 0,
    dwFlags: DWORD = 0,
    wShowWindow: WORD = 0,
    cbReserved2: WORD = 0,
    lpReserved2: ?*u8 = null,
    hStdInput: ?HANDLE = null,
    hStdOutput: ?HANDLE = null,
    hStdError: ?HANDLE = null,
};

pub const PROCESS_INFORMATION = extern struct {
    hProcess: ?HANDLE = null,
    hThread: ?HANDLE = null,
    dwProcessId: DWORD = 0,
    dwThreadId: DWORD = 0,
};

pub const JOBOBJECT_BASIC_LIMIT_INFORMATION = extern struct {
    PerProcessUserTimeLimit: i64 = 0,
    PerJobUserTimeLimit: i64 = 0,
    LimitFlags: DWORD = 0,
    MinimumWorkingSetSize: SIZE_T = 0,
    MaximumWorkingSetSize: SIZE_T = 0,
    ActiveProcessLimit: DWORD = 0,
    Affinity: ULONG_PTR = 0,
    PriorityClass: DWORD = 0,
    SchedulingClass: DWORD = 0,
};

pub const IO_COUNTERS = extern struct {
    ReadOperationCount: u64 = 0,
    WriteOperationCount: u64 = 0,
    OtherOperationCount: u64 = 0,
    ReadTransferCount: u64 = 0,
    WriteTransferCount: u64 = 0,
    OtherTransferCount: u64 = 0,
};

pub const JOBOBJECT_EXTENDED_LIMIT_INFORMATION = extern struct {
    BasicLimitInformation: JOBOBJECT_BASIC_LIMIT_INFORMATION = .{},
    IoInfo: IO_COUNTERS = .{},
    ProcessMemoryLimit: SIZE_T = 0,
    JobMemoryLimit: SIZE_T = 0,
    PeakProcessMemoryUsed: SIZE_T = 0,
    PeakJobMemoryUsed: SIZE_T = 0,
};

pub const SERVICE_STATUS = extern struct {
    dwServiceType: DWORD = SERVICE_WIN32_OWN_PROCESS,
    dwCurrentState: DWORD = SERVICE_STOPPED,
    dwControlsAccepted: DWORD = 0,
    dwWin32ExitCode: DWORD = NO_ERROR,
    dwServiceSpecificExitCode: DWORD = 0,
    dwCheckPoint: DWORD = 0,
    dwWaitHint: DWORD = 0,
};

pub const LPSERVICE_MAIN_FUNCTIONW = *const fn (
    dwNumServicesArgs: DWORD,
    lpServiceArgVectors: ?[*]LPWSTR,
) callconv(.winapi) void;

pub const LPHANDLER_FUNCTION_EX = *const fn (
    dwControl: DWORD,
    dwEventType: DWORD,
    lpEventData: ?LPVOID,
    lpContext: ?LPVOID,
) callconv(.winapi) DWORD;

pub const PHANDLER_ROUTINE = *const fn (
    dwCtrlType: DWORD,
) callconv(.winapi) BOOL;

pub const SERVICE_TABLE_ENTRYW = extern struct {
    lpServiceName: ?LPCWSTR,
    lpServiceProc: ?LPSERVICE_MAIN_FUNCTIONW,
};

// kernel32.dll
pub extern "kernel32" fn GetLastError() callconv(.winapi) DWORD;
pub extern "kernel32" fn CloseHandle(hObject: HANDLE) callconv(.winapi) BOOL;
pub extern "kernel32" fn AcquireSRWLockExclusive(SRWLock: *SRWLOCK) callconv(.winapi) void;
pub extern "kernel32" fn ReleaseSRWLockExclusive(SRWLock: *SRWLOCK) callconv(.winapi) void;

pub extern "kernel32" fn CreateFileW(
    lpFileName: LPCWSTR,
    dwDesiredAccess: DWORD,
    dwShareMode: DWORD,
    lpSecurityAttributes: ?*SECURITY_ATTRIBUTES,
    dwCreationDisposition: DWORD,
    dwFlagsAndAttributes: DWORD,
    hTemplateFile: ?HANDLE,
) callconv(.winapi) HANDLE;

pub extern "kernel32" fn WriteFile(
    hFile: HANDLE,
    lpBuffer: [*]const u8,
    nNumberOfBytesToWrite: DWORD,
    lpNumberOfBytesWritten: ?*DWORD,
    lpOverlapped: ?LPVOID,
) callconv(.winapi) BOOL;

pub extern "kernel32" fn ReadFile(
    hFile: HANDLE,
    lpBuffer: [*]u8,
    nNumberOfBytesToRead: DWORD,
    lpNumberOfBytesRead: ?*DWORD,
    lpOverlapped: ?LPVOID,
) callconv(.winapi) BOOL;

pub extern "kernel32" fn CancelIoEx(
    hFile: HANDLE,
    lpOverlapped: ?LPVOID,
) callconv(.winapi) BOOL;

pub extern "kernel32" fn GetFileSizeEx(
    hFile: HANDLE,
    lpFileSize: *i64,
) callconv(.winapi) BOOL;

pub extern "kernel32" fn SetFilePointerEx(
    hFile: HANDLE,
    liDistanceToMove: i64,
    lpNewFilePointer: ?*i64,
    dwMoveMethod: DWORD,
) callconv(.winapi) BOOL;

pub extern "kernel32" fn MoveFileExW(
    lpExistingFileName: LPCWSTR,
    lpNewFileName: ?LPCWSTR,
    dwFlags: DWORD,
) callconv(.winapi) BOOL;

pub extern "kernel32" fn CreatePipe(
    hReadPipe: *?HANDLE,
    hWritePipe: *?HANDLE,
    lpPipeAttributes: ?*SECURITY_ATTRIBUTES,
    nSize: DWORD,
) callconv(.winapi) BOOL;

pub extern "kernel32" fn SetHandleInformation(
    hObject: HANDLE,
    dwMask: DWORD,
    dwFlags: DWORD,
) callconv(.winapi) BOOL;

pub extern "kernel32" fn AllocConsole() callconv(.winapi) BOOL;
pub extern "kernel32" fn FreeConsole() callconv(.winapi) BOOL;
pub extern "kernel32" fn SetConsoleCtrlHandler(
    HandlerRoutine: ?PHANDLER_ROUTINE,
    Add: BOOL,
) callconv(.winapi) BOOL;
pub extern "kernel32" fn GenerateConsoleCtrlEvent(
    dwCtrlEvent: DWORD,
    dwProcessGroupId: DWORD,
) callconv(.winapi) BOOL;

pub extern "kernel32" fn CreateJobObjectW(
    lpJobAttributes: ?*SECURITY_ATTRIBUTES,
    lpName: ?LPCWSTR,
) callconv(.winapi) ?HANDLE;

pub extern "kernel32" fn SetInformationJobObject(
    hJob: HANDLE,
    JobObjectInformationClass: c_int,
    lpJobObjectInformation: LPVOID,
    cbJobObjectInformationLength: DWORD,
) callconv(.winapi) BOOL;

pub extern "kernel32" fn AssignProcessToJobObject(
    hJob: HANDLE,
    hProcess: HANDLE,
) callconv(.winapi) BOOL;

pub extern "kernel32" fn TerminateJobObject(
    hJob: HANDLE,
    uExitCode: c_uint,
) callconv(.winapi) BOOL;

pub extern "kernel32" fn TerminateProcess(
    hProcess: HANDLE,
    uExitCode: c_uint,
) callconv(.winapi) BOOL;

pub extern "kernel32" fn CreateProcessW(
    lpApplicationName: ?LPCWSTR,
    lpCommandLine: ?LPWSTR,
    lpProcessAttributes: ?*SECURITY_ATTRIBUTES,
    lpThreadAttributes: ?*SECURITY_ATTRIBUTES,
    bInheritHandles: BOOL,
    dwCreationFlags: DWORD,
    lpEnvironment: ?LPVOID,
    lpCurrentDirectory: ?LPCWSTR,
    lpStartupInfo: *STARTUPINFOW,
    lpProcessInformation: *PROCESS_INFORMATION,
) callconv(.winapi) BOOL;

pub extern "kernel32" fn ResumeThread(hThread: HANDLE) callconv(.winapi) DWORD;
pub extern "kernel32" fn GetExitCodeProcess(hProcess: HANDLE, lpExitCode: *DWORD) callconv(.winapi) BOOL;
pub extern "kernel32" fn WaitForSingleObject(hHandle: HANDLE, dwMilliseconds: DWORD) callconv(.winapi) DWORD;
pub extern "kernel32" fn WaitForMultipleObjects(
    nCount: DWORD,
    lpHandles: [*]const HANDLE,
    bWaitAll: BOOL,
    dwMilliseconds: DWORD,
) callconv(.winapi) DWORD;

pub extern "kernel32" fn CreateEventW(
    lpEventAttributes: ?*SECURITY_ATTRIBUTES,
    bManualReset: BOOL,
    bInitialState: BOOL,
    lpName: ?LPCWSTR,
) callconv(.winapi) ?HANDLE;
pub extern "kernel32" fn SetEvent(hEvent: HANDLE) callconv(.winapi) BOOL;

// advapi32.dll
pub extern "advapi32" fn StartServiceCtrlDispatcherW(
    lpServiceStartTable: [*]const SERVICE_TABLE_ENTRYW,
) callconv(.winapi) BOOL;

pub extern "advapi32" fn RegisterServiceCtrlHandlerExW(
    lpServiceName: LPCWSTR,
    lpHandlerProc: LPHANDLER_FUNCTION_EX,
    lpContext: ?LPVOID,
) callconv(.winapi) ?SERVICE_STATUS_HANDLE;

pub extern "advapi32" fn SetServiceStatus(
    hServiceStatus: SERVICE_STATUS_HANDLE,
    lpServiceStatus: *const SERVICE_STATUS,
) callconv(.winapi) BOOL;

test "Win32 64-bit ABI struct sizes match Windows SDK" {
    if (@sizeOf(usize) == 8) {
        try std.testing.expectEqual(@as(usize, 24), @sizeOf(SECURITY_ATTRIBUTES));
        try std.testing.expectEqual(@as(usize, 104), @sizeOf(STARTUPINFOW));
        try std.testing.expectEqual(@as(usize, 24), @sizeOf(PROCESS_INFORMATION));
        try std.testing.expectEqual(@as(usize, 64), @sizeOf(JOBOBJECT_BASIC_LIMIT_INFORMATION));
        try std.testing.expectEqual(@as(usize, 48), @sizeOf(IO_COUNTERS));
        try std.testing.expectEqual(@as(usize, 144), @sizeOf(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
        try std.testing.expectEqual(@as(usize, 28), @sizeOf(SERVICE_STATUS));
        try std.testing.expectEqual(@as(usize, 16), @sizeOf(SERVICE_TABLE_ENTRYW));
    }
}
