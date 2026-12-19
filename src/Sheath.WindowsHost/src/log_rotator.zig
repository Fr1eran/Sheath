const std = @import("std");
const win32 = @import("win32.zig");

pub const default_max_bytes: u64 = 10 * 1024 * 1024; // 10 MiB
const default_rotation_backoff_bytes: u64 = 1024 * 1024; // 1 MiB

pub const LogRotator = struct {
    allocator: std.mem.Allocator,
    log_path_w: [:0]u16,
    backup_path_w: [:0]u16,
    max_bytes: u64,
    next_rotate_at: u64,
    handle: ?win32.HANDLE = null,
    current_size: u64 = 0,
    lock: win32.SRWLOCK = .{},

    pub fn init(
        allocator: std.mem.Allocator,
        io: std.Io,
        log_path: []const u8,
        max_bytes: u64,
    ) !LogRotator {
        if (std.Io.Dir.path.dirname(log_path)) |dir| {
            try std.Io.Dir.cwd().createDirPath(io, dir);
        }

        const backup_path = try allocator.print("{s}.1", .{log_path});
        defer allocator.free(backup_path);

        const log_path_w = try std.unicode.wtf8ToWtf16LeAllocZ(allocator, log_path);
        errdefer allocator.free(log_path_w);

        const backup_path_w = try std.unicode.wtf8ToWtf16LeAllocZ(allocator, backup_path);
        errdefer allocator.free(backup_path_w);

        var self = LogRotator{
            .allocator = allocator,
            .log_path_w = log_path_w,
            .backup_path_w = backup_path_w,
            .max_bytes = max_bytes,
            .next_rotate_at = max_bytes,
        };
        try self.openLocked(win32.OPEN_ALWAYS);
        return self;
    }

    pub fn deinit(self: *LogRotator) void {
        win32.AcquireSRWLockExclusive(&self.lock);
        self.closeLocked();
        win32.ReleaseSRWLockExclusive(&self.lock);

        self.allocator.free(self.log_path_w);
        self.allocator.free(self.backup_path_w);
    }

    pub fn write(self: *LogRotator, data: []const u8) !void {
        if (data.len == 0) return;

        win32.AcquireSRWLockExclusive(&self.lock);
        defer win32.ReleaseSRWLockExclusive(&self.lock);

        if (self.handle == null) {
            try self.openLocked(win32.OPEN_ALWAYS);
        }

        if (self.max_bytes > 0 and self.current_size > 0 and self.current_size +| data.len > self.next_rotate_at) {
            try self.rotateLocked(data.len);
        }

        try self.writeAllLocked(data);
    }

    pub fn writeHostMessage(self: *LogRotator, comptime fmt: []const u8, args: anytype) void {
        var buf: [1024]u8 = undefined;
        const msg = std.mem.print(&buf, "[sheath-host] " ++ fmt ++ "\r\n", args) catch "[sheath-host] (log message truncated)\r\n";
        self.write(msg) catch {};
    }

    fn openLocked(self: *LogRotator, creation_disposition: win32.DWORD) !void {
        const share_mode = win32.FILE_SHARE_READ | win32.FILE_SHARE_WRITE | win32.FILE_SHARE_DELETE;
        const h = win32.CreateFileW(
            self.log_path_w.ptr,
            win32.GENERIC_WRITE,
            share_mode,
            null,
            creation_disposition,
            win32.FILE_ATTRIBUTE_NORMAL,
            null,
        );
        if (h == win32.INVALID_HANDLE_VALUE) {
            return error.LogOpenFailed;
        }
        errdefer _ = win32.CloseHandle(h);

        var file_size: i64 = 0;
        if (win32.GetFileSizeEx(h, &file_size) == 0) {
            return error.LogStatFailed;
        }

        if (win32.SetFilePointerEx(h, 0, null, win32.FILE_END) == 0) {
            return error.LogSeekFailed;
        }

        self.handle = h;
        self.current_size = if (file_size > 0) @intCast(file_size) else 0;
    }

    fn closeLocked(self: *LogRotator) void {
        if (self.handle) |h| {
            _ = win32.CloseHandle(h);
            self.handle = null;
        }
    }

    fn rotateLocked(self: *LogRotator, pending_len: usize) !void {
        self.closeLocked();

        // Replace sing-box.log.1 atomically (single backup file per contract).
        if (win32.MoveFileExW(
            self.log_path_w.ptr,
            self.backup_path_w.ptr,
            win32.MOVEFILE_REPLACE_EXISTING | win32.MOVEFILE_WRITE_THROUGH,
        ) == 0) {
            // If rename fails (e.g. a reader holds .1 open without FILE_SHARE_DELETE or
            // transient antivirus lock), re-open current file and defer the next rotation
            // attempt by backoff bytes to avoid per-write close/rename/reopen thrashing.
            try self.openLocked(win32.OPEN_ALWAYS);
            const backoff = @min(self.max_bytes, default_rotation_backoff_bytes);
            self.next_rotate_at = (self.current_size +| pending_len) +| backoff;
            return;
        }

        try self.openLocked(win32.CREATE_ALWAYS);
        self.next_rotate_at = self.max_bytes;
    }

    fn writeAllLocked(self: *LogRotator, data: []const u8) !void {
        const h = self.handle orelse return error.LogNotOpen;
        var offset: usize = 0;
        while (offset < data.len) {
            const remaining = data[offset..];
            const chunk_len: win32.DWORD = @intCast(@min(remaining.len, std.math.maxInt(win32.DWORD)));
            var written: win32.DWORD = 0;
            if (win32.WriteFile(h, remaining.ptr, chunk_len, &written, null) == 0) {
                return error.LogWriteFailed;
            }
            if (written == 0) {
                return error.LogWriteFailed;
            }
            offset += written;
            self.current_size +|= written;
        }
    }
};

test "LogRotator rotates at threshold, keeps single .1 backup, and allows shared reader" {
    const allocator = std.testing.allocator;
    const io = std.testing.io;

    var tmp = std.testing.tmpDir(.{});
    defer tmp.cleanup();

    const tmp_root = try tmp.dir.realPathFileAlloc(io, ".", allocator);
    defer allocator.free(tmp_root);

    const log_path = try std.Io.Dir.path.join(allocator, &.{ tmp_root, "state", "sing-box.log" });
    defer allocator.free(log_path);

    const backup_path = try std.Io.Dir.path.join(allocator, &.{ tmp_root, "state", "sing-box.log.1" });
    defer allocator.free(backup_path);

    var rotator = try LogRotator.init(allocator, io, log_path, 32);
    defer rotator.deinit();

    // First write fits within 32 bytes.
    try rotator.write("aaaaaaaaaaaaaaaaaaaa"); // 20 bytes

    // Verify a concurrent reader can open sing-box.log while host holds it open.
    {
        const log_path_w = try std.unicode.wtf8ToWtf16LeAllocZ(allocator, log_path);
        defer allocator.free(log_path_w);
        const rh = win32.CreateFileW(
            log_path_w.ptr,
            win32.GENERIC_READ,
            win32.FILE_SHARE_READ | win32.FILE_SHARE_WRITE | win32.FILE_SHARE_DELETE,
            null,
            win32.OPEN_EXISTING,
            win32.FILE_ATTRIBUTE_NORMAL,
            null,
        );
        try std.testing.expect(rh != win32.INVALID_HANDLE_VALUE);
        _ = win32.CloseHandle(rh);
    }

    // Second write pushes past 32 bytes -> triggers rotation to .1.
    try rotator.write("bbbbbbbbbbbbbbbbbbbb"); // 20 bytes

    const backup_1 = try std.Io.Dir.cwd().readFileAlloc(io, backup_path, allocator, .limited(1024 * 1024));
    defer allocator.free(backup_1);
    try std.testing.expectEqualStrings("aaaaaaaaaaaaaaaaaaaa", backup_1);

    const current_1 = try std.Io.Dir.cwd().readFileAlloc(io, log_path, allocator, .limited(1024 * 1024));
    defer allocator.free(current_1);
    try std.testing.expectEqualStrings("bbbbbbbbbbbbbbbbbbbb", current_1);

    // Third write triggers second rotation -> overwrites .1 with previous current.
    try rotator.write("cccccccccccccccccccc"); // 20 bytes

    const backup_2 = try std.Io.Dir.cwd().readFileAlloc(io, backup_path, allocator, .limited(1024 * 1024));
    defer allocator.free(backup_2);
    try std.testing.expectEqualStrings("bbbbbbbbbbbbbbbbbbbb", backup_2);

    const current_2 = try std.Io.Dir.cwd().readFileAlloc(io, log_path, allocator, .limited(1024 * 1024));
    defer allocator.free(current_2);
    try std.testing.expectEqualStrings("cccccccccccccccccccc", current_2);
}

test "LogRotator backs off rotation when .1 is locked without FILE_SHARE_DELETE" {
    const allocator = std.testing.allocator;
    const io = std.testing.io;

    var tmp = std.testing.tmpDir(.{});
    defer tmp.cleanup();

    const tmp_root = try tmp.dir.realPathFileAlloc(io, ".", allocator);
    defer allocator.free(tmp_root);

    const log_path = try std.Io.Dir.path.join(allocator, &.{ tmp_root, "state", "sing-box.log" });
    defer allocator.free(log_path);

    const backup_path = try std.Io.Dir.path.join(allocator, &.{ tmp_root, "state", "sing-box.log.1" });
    defer allocator.free(backup_path);

    var rotator = try LogRotator.init(allocator, io, log_path, 32);
    defer rotator.deinit();

    // Seed .1 with an initial rotation.
    try rotator.write("aaaaaaaaaaaaaaaaaaaa"); // 20 bytes
    try rotator.write("bbbbbbbbbbbbbbbbbbbb"); // 20 bytes -> rotates 'a' to .1, current has 'b' (20 bytes)

    // Hold .1 open without FILE_SHARE_DELETE so MoveFileExW fails.
    const backup_path_w = try std.unicode.wtf8ToWtf16LeAllocZ(allocator, backup_path);
    defer allocator.free(backup_path_w);
    const lock_h = win32.CreateFileW(
        backup_path_w.ptr,
        win32.GENERIC_READ,
        win32.FILE_SHARE_READ | win32.FILE_SHARE_WRITE,
        null,
        win32.OPEN_EXISTING,
        win32.FILE_ATTRIBUTE_NORMAL,
        null,
    );
    try std.testing.expect(lock_h != win32.INVALID_HANDLE_VALUE);
    var lock_open = true;
    defer if (lock_open) {
        _ = win32.CloseHandle(lock_h);
    };

    // Exceeds 32 bytes -> rotation fails -> next_rotate_at deferred to (20 + 20) + 32 = 72.
    try rotator.write("cccccccccccccccccccc"); // 20 bytes -> current is 40 bytes
    try std.testing.expectEqual(@as(u64, 72), rotator.next_rotate_at);
    try std.testing.expectEqual(@as(u64, 40), rotator.current_size);

    // Subsequent write within backoff window (40 + 20 = 60 <= 72) appends without retrying rotation.
    try rotator.write("dddddddddddddddddddd"); // 20 bytes -> current is 60 bytes
    try std.testing.expectEqual(@as(u64, 72), rotator.next_rotate_at);
    try std.testing.expectEqual(@as(u64, 60), rotator.current_size);

    // Release the .1 lock; next write pushing past 72 bytes succeeds and resets next_rotate_at to 32.
    _ = win32.CloseHandle(lock_h);
    lock_open = false;

    try rotator.write("eeeeeeeeeeeeeeeeeeee"); // 20 bytes -> 60 + 20 = 80 > 72 -> rotates!
    try std.testing.expectEqual(@as(u64, 32), rotator.next_rotate_at);

    const backup_after = try std.Io.Dir.cwd().readFileAlloc(io, backup_path, allocator, .limited(1024 * 1024));
    defer allocator.free(backup_after);
    try std.testing.expectEqualStrings(
        "bbbbbbbbbbbbbbbbbbbbccccccccccccccccccccdddddddddddddddddddd",
        backup_after,
    );

    const current_after = try std.Io.Dir.cwd().readFileAlloc(io, log_path, allocator, .limited(1024 * 1024));
    defer allocator.free(current_after);
    try std.testing.expectEqualStrings("eeeeeeeeeeeeeeeeeeee", current_after);
}

test "LogRotator writeHostMessage prefixes [sheath-host]" {
    const allocator = std.testing.allocator;
    const io = std.testing.io;

    var tmp = std.testing.tmpDir(.{});
    defer tmp.cleanup();

    const tmp_root = try tmp.dir.realPathFileAlloc(io, ".", allocator);
    defer allocator.free(tmp_root);

    const log_path = try std.Io.Dir.path.join(allocator, &.{ tmp_root, "state", "sing-box.log" });
    defer allocator.free(log_path);

    var rotator = try LogRotator.init(allocator, io, log_path, default_max_bytes);
    defer rotator.deinit();

    rotator.writeHostMessage("test code={d}", .{42});

    const content = try std.Io.Dir.cwd().readFileAlloc(io, log_path, allocator, .limited(1024 * 1024));
    defer allocator.free(content);
    try std.testing.expectEqualStrings("[sheath-host] test code=42\r\n", content);
}
