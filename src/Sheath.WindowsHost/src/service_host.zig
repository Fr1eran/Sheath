const std = @import("std");
const manifest = @import("manifest.zig");
const log_rotator = @import("log_rotator.zig");
const win32 = @import("win32.zig");

const service_name_w = std.unicode.utf8ToUtf16LeStringLiteral("sheath");
const nul_device_w = std.unicode.utf8ToUtf16LeStringLiteral("NUL");
const graceful_stop_timeout_ms: win32.DWORD = 10_000;
const force_stop_wait_ms: win32.DWORD = 5_000;
const start_wait_hint_ms: win32.DWORD = 15_000;
const stop_wait_hint_ms: win32.DWORD = 15_000;

const ServiceOutcome = union(enum) {
    stopped_cleanly,
    failed: win32.DWORD,
};

const HostContext = struct {
    allocator: std.mem.Allocator,
    io: std.Io,
    manifest_path: []const u8,
    stop_event: win32.HANDLE,
    status_handle: ?win32.SERVICE_STATUS_HANDLE = null,
    force_stop: std.atomic.Value(bool) = std.atomic.Value(bool).init(false),
    status_lock: win32.SRWLOCK = .{},
    current_status: win32.SERVICE_STATUS = .{},
    stopped: bool = false,

    fn reportStatus(
        self: *HostContext,
        state: win32.DWORD,
        controls_accepted: win32.DWORD,
        win32_exit_code: win32.DWORD,
        service_specific_exit_code: win32.DWORD,
        wait_hint: win32.DWORD,
    ) void {
        win32.AcquireSRWLockExclusive(&self.status_lock);
        defer win32.ReleaseSRWLockExclusive(&self.status_lock);

        if (self.stopped) return;
        const handle = self.status_handle orelse return;
        const next_checkpoint: win32.DWORD = if (state == win32.SERVICE_RUNNING or state == win32.SERVICE_STOPPED)
            0
        else
            self.current_status.dwCheckPoint + 1;

        self.current_status = .{
            .dwServiceType = win32.SERVICE_WIN32_OWN_PROCESS,
            .dwCurrentState = state,
            .dwControlsAccepted = controls_accepted,
            .dwWin32ExitCode = win32_exit_code,
            .dwServiceSpecificExitCode = service_specific_exit_code,
            .dwCheckPoint = next_checkpoint,
            .dwWaitHint = wait_hint,
        };
        if (state == win32.SERVICE_STOPPED) {
            self.stopped = true;
        }
        _ = win32.SetServiceStatus(handle, &self.current_status);
    }

    fn reportCurrentStatus(self: *HostContext) void {
        win32.AcquireSRWLockExclusive(&self.status_lock);
        defer win32.ReleaseSRWLockExclusive(&self.status_lock);

        const handle = self.status_handle orelse return;
        _ = win32.SetServiceStatus(handle, &self.current_status);
    }
};

var g_host_ctx: ?*HostContext = null;

pub fn run(
    allocator: std.mem.Allocator,
    io: std.Io,
    manifest_path: []const u8,
    stderr: *std.Io.Writer,
) u8 {
    const stop_event = win32.CreateEventW(null, win32.TRUE, win32.FALSE, null) orelse {
        stderr.print(
            "sheath-host: CreateEventW failed with Win32 error {d}.\n",
            .{win32.GetLastError()},
        ) catch {};
        stderr.flush() catch {};
        return 1;
    };
    defer _ = win32.CloseHandle(stop_event);

    var ctx = HostContext{
        .allocator = allocator,
        .io = io,
        .manifest_path = manifest_path,
        .stop_event = stop_event,
    };
    g_host_ctx = &ctx;
    defer g_host_ctx = null;

    const service_table = [_]win32.SERVICE_TABLE_ENTRYW{
        .{
            .lpServiceName = service_name_w.ptr,
            .lpServiceProc = serviceMain,
        },
        .{
            .lpServiceName = null,
            .lpServiceProc = null,
        },
    };

    if (win32.StartServiceCtrlDispatcherW(&service_table) == win32.FALSE) {
        const err_code = win32.GetLastError();
        if (err_code == win32.ERROR_FAILED_SERVICE_CONTROLLER_CONNECT) {
            stderr.print(
                "sheath-host: must be started by Windows Service Control Manager (SCM), not directly from a console (Win32 error {d}).\n",
                .{err_code},
            ) catch {};
        } else {
            stderr.print(
                "sheath-host: StartServiceCtrlDispatcherW failed with Win32 error {d}.\n",
                .{err_code},
            ) catch {};
        }
        stderr.flush() catch {};
        return 1;
    }

    return 0;
}

fn consoleCtrlHandler(ctrl_type: win32.DWORD) callconv(.winapi) win32.BOOL {
    // Absorb CTRL_BREAK_EVENT / CTRL_C_EVENT in the host itself so our own
    // GenerateConsoleCtrlEvent(CTRL_BREAK_EVENT, child_pid) does not kill sheath-host.
    _ = ctrl_type;
    return win32.TRUE;
}

fn serviceCtrlHandler(
    control: win32.DWORD,
    event_type: win32.DWORD,
    event_data: ?win32.LPVOID,
    context: ?win32.LPVOID,
) callconv(.winapi) win32.DWORD {
    _ = event_type;
    _ = event_data;

    const ctx: *HostContext = if (context) |ptr|
        @ptrCast(@alignCast(ptr))
    else
        g_host_ctx orelse return win32.NO_ERROR;

    switch (control) {
        win32.SERVICE_CONTROL_STOP, win32.SERVICE_CONTROL_SHUTDOWN => {
            ctx.reportStatus(win32.SERVICE_STOP_PENDING, 0, win32.NO_ERROR, 0, stop_wait_hint_ms);
            _ = win32.SetEvent(ctx.stop_event);
            return win32.NO_ERROR;
        },
        win32.SERVICE_CONTROL_FORCE_STOP => {
            ctx.force_stop.store(true, .release);
            ctx.reportStatus(win32.SERVICE_STOP_PENDING, 0, win32.NO_ERROR, 0, stop_wait_hint_ms);
            _ = win32.SetEvent(ctx.stop_event);
            return win32.NO_ERROR;
        },
        win32.SERVICE_CONTROL_INTERROGATE => {
            ctx.reportCurrentStatus();
            return win32.NO_ERROR;
        },
        else => return win32.ERROR_CALL_NOT_IMPLEMENTED,
    }
}

fn serviceMain(argc: win32.DWORD, argv: ?[*]win32.LPWSTR) callconv(.winapi) void {
    _ = argc;
    _ = argv;

    const ctx = g_host_ctx orelse return;
    ctx.status_handle = win32.RegisterServiceCtrlHandlerExW(
        service_name_w.ptr,
        serviceCtrlHandler,
        ctx,
    );
    if (ctx.status_handle == null) {
        return;
    }

    ctx.reportStatus(win32.SERVICE_START_PENDING, 0, win32.NO_ERROR, 0, start_wait_hint_ms);

    // Run body in a helper so all handles/rotator/job defers finish BEFORE reporting SERVICE_STOPPED.
    const outcome = runServiceBody(ctx) catch ServiceOutcome{ .failed = 1 };
    switch (outcome) {
        .stopped_cleanly => ctx.reportStatus(win32.SERVICE_STOPPED, 0, win32.NO_ERROR, 0, 0),
        .failed => |code| ctx.reportStatus(
            win32.SERVICE_STOPPED,
            0,
            win32.ERROR_SERVICE_SPECIFIC_ERROR,
            code,
            0,
        ),
    }
}

fn runServiceBody(ctx: *HostContext) !ServiceOutcome {
    const log_path = try manifest.resolveLogPath(ctx.allocator, ctx.manifest_path);
    defer ctx.allocator.free(log_path);

    var rotator = try log_rotator.LogRotator.init(
        ctx.allocator,
        ctx.io,
        log_path,
        log_rotator.default_max_bytes,
    );
    defer rotator.deinit();

    var loaded_manifest = manifest.loadFromFile(ctx.allocator, ctx.io, ctx.manifest_path) catch |err| {
        rotator.writeHostMessage("failed to load service manifest '{s}': {s}", .{ ctx.manifest_path, @errorName(err) });
        return err;
    };
    defer loaded_manifest.deinit();

    const m = loaded_manifest.value;

    // Ensure Session 0 private console so GenerateConsoleCtrlEvent(CTRL_BREAK_EVENT) works.
    const allocated_console = win32.AllocConsole() != win32.FALSE;
    if (!allocated_console) {
        rotator.writeHostMessage("AllocConsole failed (Win32 error {d}); continuing", .{win32.GetLastError()});
    }
    defer if (allocated_console) {
        _ = win32.FreeConsole();
    };
    _ = win32.SetConsoleCtrlHandler(consoleCtrlHandler, win32.TRUE);
    defer _ = win32.SetConsoleCtrlHandler(consoleCtrlHandler, win32.FALSE);

    const job = createKillOnCloseJob() orelse {
        rotator.writeHostMessage("failed to create Job Object (Win32 error {d})", .{win32.GetLastError()});
        return error.JobCreationFailed;
    };
    defer _ = win32.CloseHandle(job);

    // Single anonymous pipe merging child stdout + stderr into LogRotator.
    var inheritable_sa = win32.SECURITY_ATTRIBUTES{
        .bInheritHandle = win32.TRUE,
    };
    var pipe_read: ?win32.HANDLE = null;
    var pipe_write: ?win32.HANDLE = null;
    if (win32.CreatePipe(&pipe_read, &pipe_write, &inheritable_sa, 0) == win32.FALSE) {
        rotator.writeHostMessage("failed to create log pipe (Win32 error {d})", .{win32.GetLastError()});
        return error.PipeCreationFailed;
    }
    const read_h = pipe_read.?;
    var write_h: ?win32.HANDLE = pipe_write.?;
    defer _ = win32.CloseHandle(read_h);
    defer if (write_h) |wh| {
        _ = win32.CloseHandle(wh);
    };

    // Only the write end should be inherited by sing-box.exe.
    if (win32.SetHandleInformation(read_h, win32.HANDLE_FLAG_INHERIT, 0) == win32.FALSE) {
        rotator.writeHostMessage("failed to configure pipe read handle (Win32 error {d})", .{win32.GetLastError()});
        return error.PipeConfigureFailed;
    }

    // Give sing-box.exe a clean NUL stdin handle (EOF on read).
    var nul_stdin: ?win32.HANDLE = blk: {
        const h = win32.CreateFileW(
            nul_device_w.ptr,
            win32.GENERIC_READ,
            win32.FILE_SHARE_READ | win32.FILE_SHARE_WRITE,
            &inheritable_sa,
            win32.OPEN_EXISTING,
            win32.FILE_ATTRIBUTE_NORMAL,
            null,
        );
        break :blk if (h != win32.INVALID_HANDLE_VALUE) h else null;
    };
    defer if (nul_stdin) |nh| {
        _ = win32.CloseHandle(nh);
    };

    const app_path_w = std.unicode.wtf8ToWtf16LeAllocZ(ctx.allocator, m.core_binary_path) catch |err| {
        rotator.writeHostMessage("failed to encode core binary path to UTF-16LE: {s}", .{@errorName(err)});
        return err;
    };
    defer ctx.allocator.free(app_path_w);

    const cmd_line_utf8 = buildSingBoxCommandLine(ctx.allocator, m) catch |err| {
        rotator.writeHostMessage("failed to build sing-box command line: {s}", .{@errorName(err)});
        return err;
    };
    defer ctx.allocator.free(cmd_line_utf8);

    const cmd_line_w = std.unicode.wtf8ToWtf16LeAllocZ(ctx.allocator, cmd_line_utf8) catch |err| {
        rotator.writeHostMessage("failed to encode command line to UTF-16LE: {s}", .{@errorName(err)});
        return err;
    };
    defer ctx.allocator.free(cmd_line_w);

    const work_dir_w = std.unicode.wtf8ToWtf16LeAllocZ(ctx.allocator, m.working_directory) catch |err| {
        rotator.writeHostMessage("failed to encode working directory to UTF-16LE: {s}", .{@errorName(err)});
        return err;
    };
    defer ctx.allocator.free(work_dir_w);

    var startup_info = win32.STARTUPINFOW{
        .dwFlags = win32.STARTF_USESTDHANDLES,
        .hStdInput = nul_stdin,
        .hStdOutput = write_h,
        .hStdError = write_h,
    };
    var proc_info = win32.PROCESS_INFORMATION{};

    // Start suspended so we bind to the Job Object before sing-box executes any instruction.
    // Do NOT pass CREATE_NO_WINDOW or DETACHED_PROCESS so sing-box shares our Session 0
    // private console and receives GenerateConsoleCtrlEvent(CTRL_BREAK_EVENT).
    const creation_flags = win32.CREATE_NEW_PROCESS_GROUP | win32.CREATE_SUSPENDED;
    if (win32.CreateProcessW(
        app_path_w.ptr,
        cmd_line_w.ptr,
        null,
        null,
        win32.TRUE,
        creation_flags,
        null,
        work_dir_w.ptr,
        &startup_info,
        &proc_info,
    ) == win32.FALSE) {
        rotator.writeHostMessage(
            "failed to spawn sing-box '{s}' (Win32 error {d})",
            .{ m.core_binary_path, win32.GetLastError() },
        );
        return error.SpawnFailed;
    }

    const child_process = proc_info.hProcess.?;
    const child_thread = proc_info.hThread.?;
    const child_pid = proc_info.dwProcessId;
    defer _ = win32.CloseHandle(child_process);
    defer _ = win32.CloseHandle(child_thread);

    // Close parent's copies of inherited child handles immediately so pipe hits EOF when child exits.
    if (write_h) |wh| {
        _ = win32.CloseHandle(wh);
        write_h = null;
    }
    if (nul_stdin) |nh| {
        _ = win32.CloseHandle(nh);
        nul_stdin = null;
    }

    if (win32.AssignProcessToJobObject(job, child_process) == win32.FALSE) {
        rotator.writeHostMessage("failed to assign sing-box to Job Object (Win32 error {d})", .{win32.GetLastError()});
        _ = win32.TerminateProcess(child_process, 1);
        return error.AssignJobFailed;
    }

    if (win32.ResumeThread(child_thread) == std.math.maxInt(win32.DWORD)) {
        rotator.writeHostMessage("failed to resume sing-box main thread (Win32 error {d})", .{win32.GetLastError()});
        _ = win32.TerminateJobObject(job, 1);
        return error.ResumeThreadFailed;
    }

    const pipe_thread = std.Thread.spawn(.{}, drainPipeThread, .{ read_h, &rotator }) catch |err| {
        rotator.writeHostMessage("failed to spawn log reader thread: {s}", .{@errorName(err)});
        _ = win32.TerminateJobObject(job, 1);
        return err;
    };

    ctx.reportStatus(
        win32.SERVICE_RUNNING,
        win32.SERVICE_ACCEPT_STOP | win32.SERVICE_ACCEPT_SHUTDOWN,
        win32.NO_ERROR,
        0,
        0,
    );

    // Put stop_event at index 0 so an intentional stop takes precedence if child exits simultaneously.
    const wait_handles = [_]win32.HANDLE{ ctx.stop_event, child_process };
    const wait_result = win32.WaitForMultipleObjects(2, &wait_handles, win32.FALSE, win32.INFINITE);

    if (wait_result == win32.WAIT_FAILED) {
        rotator.writeHostMessage("WaitForMultipleObjects failed (Win32 error {d}); terminating job object", .{win32.GetLastError()});
        if (!terminateJobAndWait(job, child_process, 1)) {
            _ = win32.CancelIoEx(read_h, null);
        }
        pipe_thread.join();
        return .{ .failed = 1 };
    }

    if (wait_result == win32.WAIT_OBJECT_0 + 1) {
        // sing-box exited unexpectedly without a stop command.
        var exit_code: win32.DWORD = 1;
        _ = win32.GetExitCodeProcess(child_process, &exit_code);
        rotator.writeHostMessage("sing-box exited unexpectedly with exit code {d}", .{exit_code});

        // Reap any grandchildren that might still hold pipe_write open.
        if (win32.TerminateJobObject(job, 0) == win32.FALSE) {
            _ = win32.CancelIoEx(read_h, null);
        }
        pipe_thread.join();

        const specific_code: win32.DWORD = if (exit_code != 0) exit_code else 1;
        return .{ .failed = specific_code };
    }

    // Stop / shutdown / force-stop (128) requested.
    ctx.reportStatus(win32.SERVICE_STOP_PENDING, 0, win32.NO_ERROR, 0, stop_wait_hint_ms);

    var terminated_ok = true;
    if (ctx.force_stop.load(.acquire)) {
        rotator.writeHostMessage("received force stop (control code 128); terminating job object", .{});
        terminated_ok = terminateJobAndWait(job, child_process, 1);
    } else if (win32.GenerateConsoleCtrlEvent(win32.CTRL_BREAK_EVENT, child_pid) == win32.FALSE) {
        rotator.writeHostMessage(
            "GenerateConsoleCtrlEvent(CTRL_BREAK_EVENT) failed (Win32 error {d}); terminating job object",
            .{win32.GetLastError()},
        );
        ctx.reportStatus(win32.SERVICE_STOP_PENDING, 0, win32.NO_ERROR, 0, stop_wait_hint_ms);
        terminated_ok = terminateJobAndWait(job, child_process, 1);
    } else if (win32.WaitForSingleObject(child_process, graceful_stop_timeout_ms) == win32.WAIT_OBJECT_0) {
        // Child exited cleanly; still reap any grandchildren that might hold pipe_write open.
        if (win32.TerminateJobObject(job, 0) == win32.FALSE) {
            terminated_ok = false;
        }
    } else {
        rotator.writeHostMessage("graceful stop timed out after 10s; terminating job object", .{});
        ctx.reportStatus(win32.SERVICE_STOP_PENDING, 0, win32.NO_ERROR, 0, stop_wait_hint_ms);
        terminated_ok = terminateJobAndWait(job, child_process, 1);
    }

    if (!terminated_ok) {
        _ = win32.CancelIoEx(read_h, null);
    }
    pipe_thread.join();

    // Report NO_ERROR on intentional stop (including --force) so SCM does NOT trigger failure recovery.
    return .stopped_cleanly;
}

fn terminateJobAndWait(job: win32.HANDLE, child_process: win32.HANDLE, exit_code: c_uint) bool {
    if (win32.TerminateJobObject(job, exit_code) == win32.FALSE) {
        return false;
    }
    return win32.WaitForSingleObject(child_process, force_stop_wait_ms) == win32.WAIT_OBJECT_0;
}

fn createKillOnCloseJob() ?win32.HANDLE {
    const job = win32.CreateJobObjectW(null, null) orelse return null;
    var info = win32.JOBOBJECT_EXTENDED_LIMIT_INFORMATION{};
    info.BasicLimitInformation.LimitFlags = win32.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
    if (win32.SetInformationJobObject(
        job,
        win32.JobObjectExtendedLimitInformation,
        &info,
        @sizeOf(win32.JOBOBJECT_EXTENDED_LIMIT_INFORMATION),
    ) == win32.FALSE) {
        _ = win32.CloseHandle(job);
        return null;
    }
    return job;
}

fn drainPipeThread(read_handle: win32.HANDLE, rotator: *log_rotator.LogRotator) void {
    var buf: [4096]u8 = undefined;
    while (true) {
        var bytes_read: win32.DWORD = 0;
        if (win32.ReadFile(read_handle, &buf, buf.len, &bytes_read, null) == win32.FALSE) {
            break;
        }
        if (bytes_read == 0) {
            break;
        }
        rotator.write(buf[0..bytes_read]) catch {};
    }
}

pub fn buildSingBoxCommandLine(
    allocator: std.mem.Allocator,
    m: manifest.ServiceManifest,
) ![]u8 {
    var out: std.ArrayList(u8) = .empty;
    errdefer out.deinit(allocator);

    try appendQuotedWindowsArg(allocator, &out, m.core_binary_path);
    try out.appendSlice(allocator, " run ");
    try out.appendSlice(allocator, if (m.is_config_directory) "-C " else "-c ");
    try appendQuotedWindowsArg(allocator, &out, m.config_path);
    try out.appendSlice(allocator, " -D ");
    try appendQuotedWindowsArg(allocator, &out, m.working_directory);

    return out.toOwnedSlice(allocator);
}

fn appendQuotedWindowsArg(
    allocator: std.mem.Allocator,
    out: *std.ArrayList(u8),
    arg: []const u8,
) !void {
    try out.append(allocator, '"');
    var backslashes: usize = 0;
    for (arg) |ch| {
        if (ch == '\\') {
            backslashes += 1;
        } else if (ch == '"') {
            try out.appendNTimes(allocator, '\\', backslashes * 2 + 1);
            try out.append(allocator, '"');
            backslashes = 0;
        } else {
            if (backslashes > 0) {
                try out.appendNTimes(allocator, '\\', backslashes);
                backslashes = 0;
            }
            try out.append(allocator, ch);
        }
    }
    if (backslashes > 0) {
        try out.appendNTimes(allocator, '\\', backslashes * 2);
    }
    try out.append(allocator, '"');
}

test "buildSingBoxCommandLine formats file and directory configs with Windows quoting" {
    const file_manifest = manifest.ServiceManifest{
        .schema_version = 1,
        .core_binary_path = "C:\\ProgramData\\sheath\\bin\\sing-box.exe",
        .config_path = "C:\\ProgramData\\sheath\\config\\config.json",
        .is_config_directory = false,
        .working_directory = "C:\\ProgramData\\sheath\\state",
    };

    const cmd_file = try buildSingBoxCommandLine(std.testing.allocator, file_manifest);
    defer std.testing.allocator.free(cmd_file);
    try std.testing.expectEqualStrings(
        "\"C:\\ProgramData\\sheath\\bin\\sing-box.exe\" run -c \"C:\\ProgramData\\sheath\\config\\config.json\" -D \"C:\\ProgramData\\sheath\\state\"",
        cmd_file,
    );

    const dir_manifest = manifest.ServiceManifest{
        .schema_version = 1,
        .core_binary_path = "C:\\My Path\\sing-box.exe",
        .config_path = "C:\\ProgramData\\sheath\\config\\",
        .is_config_directory = true,
        .working_directory = "C:\\ProgramData\\sheath\\state\\",
    };

    const cmd_dir = try buildSingBoxCommandLine(std.testing.allocator, dir_manifest);
    defer std.testing.allocator.free(cmd_dir);
    try std.testing.expectEqualStrings(
        "\"C:\\My Path\\sing-box.exe\" run -C \"C:\\ProgramData\\sheath\\config\\\\\" -D \"C:\\ProgramData\\sheath\\state\\\\\"",
        cmd_dir,
    );
}
