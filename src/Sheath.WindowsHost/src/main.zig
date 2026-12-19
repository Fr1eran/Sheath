const std = @import("std");
const build_options = @import("build_options");
const manifest = @import("manifest.zig");
const log_rotator = @import("log_rotator.zig");
const service_host = @import("service_host.zig");
const win32 = @import("win32.zig");

pub const Command = union(enum) {
    version,
    run_service: []const u8,
};

pub const ParseError = error{
    MissingCommand,
    MissingManifestPath,
    EmptyManifestPath,
    UnexpectedArgument,
    UnknownArgument,
};

pub fn parseArgs(args: []const [:0]const u8) ParseError!Command {
    if (args.len <= 1) {
        return error.MissingCommand;
    }

    const flag: []const u8 = args[1];

    if (std.mem.eql(u8, flag, "--version")) {
        if (args.len != 2) {
            return error.UnexpectedArgument;
        }
        return .version;
    }

    if (std.mem.eql(u8, flag, "--manifest")) {
        if (args.len < 3) {
            return error.MissingManifestPath;
        }
        if (args.len > 3) {
            return error.UnexpectedArgument;
        }

        const raw_path: []const u8 = args[2];
        if (std.mem.trim(u8, raw_path, " \t\r\n").len == 0) {
            return error.EmptyManifestPath;
        }
        return .{ .run_service = raw_path };
    }

    return error.UnknownArgument;
}

fn writeUsage(stderr: *std.Io.Writer, err: ParseError) void {
    stderr.print(
        "sheath-host: invalid arguments ({s}).\nUsage: sheath-host --manifest <path> | --version\n",
        .{@errorName(err)},
    ) catch {};
    stderr.flush() catch {};
}

pub fn main(init: std.process.Init) !u8 {
    const arena = init.arena.allocator();
    const args = try init.minimal.args.toSlice(arena);

    var stdout_buf: [512]u8 = undefined;
    var stdout_writer = std.Io.File.stdout().writerStreaming(init.io, &stdout_buf);
    const stdout = &stdout_writer.interface;

    var stderr_buf: [1024]u8 = undefined;
    var stderr_writer = std.Io.File.stderr().writerStreaming(init.io, &stderr_buf);
    const stderr = &stderr_writer.interface;

    const cmd = parseArgs(args) catch |err| {
        writeUsage(stderr, err);
        return 2;
    };

    switch (cmd) {
        .version => {
            try stdout.print("sheath-host {s}\n", .{build_options.version});
            try stdout.flush();
            return 0;
        },
        .run_service => |manifest_path| {
            return service_host.run(init.gpa, init.io, manifest_path, stderr);
        },
    }
}

test "parseArgs handles --version" {
    const args = [_][:0]const u8{ "sheath-host.exe", "--version" };
    const cmd = try parseArgs(args[0..]);
    try std.testing.expectEqual(Command.version, cmd);
}

test "parseArgs handles --manifest path" {
    const args = [_][:0]const u8{
        "sheath-host.exe",
        "--manifest",
        "C:\\ProgramData\\sheath\\service-manifest.json",
    };
    const cmd = try parseArgs(args[0..]);
    switch (cmd) {
        .run_service => |path| try std.testing.expectEqualStrings(
            "C:\\ProgramData\\sheath\\service-manifest.json",
            path,
        ),
        else => return error.TestUnexpectedResult,
    }
}

test "parseArgs rejects missing or invalid arguments" {
    const empty_args = [_][:0]const u8{"sheath-host.exe"};
    try std.testing.expectError(error.MissingCommand, parseArgs(empty_args[0..]));

    const missing_path = [_][:0]const u8{ "sheath-host.exe", "--manifest" };
    try std.testing.expectError(error.MissingManifestPath, parseArgs(missing_path[0..]));

    const blank_path = [_][:0]const u8{ "sheath-host.exe", "--manifest", "   \t " };
    try std.testing.expectError(error.EmptyManifestPath, parseArgs(blank_path[0..]));

    const extra_version = [_][:0]const u8{ "sheath-host.exe", "--version", "--manifest", "a.json" };
    try std.testing.expectError(error.UnexpectedArgument, parseArgs(extra_version[0..]));

    const extra_manifest = [_][:0]const u8{ "sheath-host.exe", "--manifest", "a.json", "extra" };
    try std.testing.expectError(error.UnexpectedArgument, parseArgs(extra_manifest[0..]));

    const unknown_flag = [_][:0]const u8{ "sheath-host.exe", "--help" };
    try std.testing.expectError(error.UnknownArgument, parseArgs(unknown_flag[0..]));
}

test {
    // Pull in tests from all submodules when running `zig build test`.
    _ = manifest;
    _ = log_rotator;
    _ = service_host;
    _ = win32;
}
