const std = @import("std");

pub const supported_schema_version: i64 = 1;
const max_manifest_bytes: usize = 1024 * 1024;

pub const ServiceManifest = struct {
    schema_version: i64,
    core_binary_path: []const u8,
    config_path: []const u8,
    is_config_directory: bool,
    working_directory: []const u8,
};

pub fn parseSlice(allocator: std.mem.Allocator, json_bytes: []const u8) !std.json.Parsed(ServiceManifest) {
    var parsed = try std.json.parseFromSlice(
        ServiceManifest,
        allocator,
        json_bytes,
        .{
            .ignore_unknown_fields = true,
            .duplicate_field_behavior = .@"error",
            .allocate = .alloc_always,
        },
    );
    errdefer parsed.deinit();

    const m = parsed.value;
    if (m.schema_version != supported_schema_version) {
        return error.UnsupportedSchemaVersion;
    }
    if (std.mem.trim(u8, m.core_binary_path, " \t\r\n").len == 0) {
        return error.EmptyCoreBinaryPath;
    }
    if (std.mem.trim(u8, m.config_path, " \t\r\n").len == 0) {
        return error.EmptyConfigPath;
    }
    if (std.mem.trim(u8, m.working_directory, " \t\r\n").len == 0) {
        return error.EmptyWorkingDirectory;
    }

    return parsed;
}

pub fn loadFromFile(
    allocator: std.mem.Allocator,
    io: std.Io,
    manifest_path: []const u8,
) !std.json.Parsed(ServiceManifest) {
    const bytes = try std.Io.Dir.cwd().readFileAlloc(
        io,
        manifest_path,
        allocator,
        .limited(max_manifest_bytes),
    );
    defer allocator.free(bytes);

    return parseSlice(allocator, bytes);
}

/// Resolves the fixed service log path `<manifest_dir>\state\sing-box.log`
/// per ROADMAP Section 3.4.3 (never drifts with custom working_directory).
pub fn resolveLogPath(allocator: std.mem.Allocator, manifest_path: []const u8) ![]u8 {
    const dir = std.Io.Dir.path.dirname(manifest_path) orelse ".";
    return std.Io.Dir.path.join(allocator, &.{ dir, "state", "sing-box.log" });
}

test "parseSlice accepts valid manifest and ignores unknown fields" {
    const raw =
        \\{
        \\  "schema_version": 1,
        \\  "core_version": "1.14.0",
        \\  "core_sha256": "deadbeef",
        \\  "core_binary_path": "C:\\ProgramData\\sheath\\bin\\sing-box.exe",
        \\  "config_path": "C:\\ProgramData\\sheath\\config\\config.json",
        \\  "is_config_directory": false,
        \\  "working_directory": "C:\\ProgramData\\sheath\\state",
        \\  "future_field": { "nested": true }
        \\}
    ;

    var loaded = try parseSlice(std.testing.allocator, raw);
    defer loaded.deinit();

    const m = loaded.value;
    try std.testing.expectEqual(@as(i64, 1), m.schema_version);
    try std.testing.expectEqualStrings("C:\\ProgramData\\sheath\\bin\\sing-box.exe", m.core_binary_path);
    try std.testing.expectEqualStrings("C:\\ProgramData\\sheath\\config\\config.json", m.config_path);
    try std.testing.expectEqual(false, m.is_config_directory);
    try std.testing.expectEqualStrings("C:\\ProgramData\\sheath\\state", m.working_directory);
}

test "parseSlice rejects unsupported schema version" {
    const raw =
        \\{
        \\  "schema_version": 2,
        \\  "core_binary_path": "C:\\bin\\sing-box.exe",
        \\  "config_path": "C:\\cfg\\config.json",
        \\  "is_config_directory": false,
        \\  "working_directory": "C:\\state"
        \\}
    ;
    try std.testing.expectError(error.UnsupportedSchemaVersion, parseSlice(std.testing.allocator, raw));
}

test "parseSlice rejects empty required paths" {
    const empty_core =
        \\{
        \\  "schema_version": 1,
        \\  "core_binary_path": "   ",
        \\  "config_path": "C:\\cfg\\config.json",
        \\  "is_config_directory": false,
        \\  "working_directory": "C:\\state"
        \\}
    ;
    try std.testing.expectError(error.EmptyCoreBinaryPath, parseSlice(std.testing.allocator, empty_core));

    const empty_cfg =
        \\{
        \\  "schema_version": 1,
        \\  "core_binary_path": "C:\\bin\\sing-box.exe",
        \\  "config_path": "",
        \\  "is_config_directory": true,
        \\  "working_directory": "C:\\state"
        \\}
    ;
    try std.testing.expectError(error.EmptyConfigPath, parseSlice(std.testing.allocator, empty_cfg));

    const empty_wd =
        \\{
        \\  "schema_version": 1,
        \\  "core_binary_path": "C:\\bin\\sing-box.exe",
        \\  "config_path": "C:\\cfg",
        \\  "is_config_directory": true,
        \\  "working_directory": "\t"
        \\}
    ;
    try std.testing.expectError(error.EmptyWorkingDirectory, parseSlice(std.testing.allocator, empty_wd));
}

test "parseSlice rejects duplicate fields" {
    const raw =
        \\{
        \\  "schema_version": 1,
        \\  "schema_version": 1,
        \\  "core_binary_path": "C:\\bin\\sing-box.exe",
        \\  "config_path": "C:\\cfg\\config.json",
        \\  "is_config_directory": false,
        \\  "working_directory": "C:\\state"
        \\}
    ;
    try std.testing.expectError(error.DuplicateField, parseSlice(std.testing.allocator, raw));
}

test "resolveLogPath places log under manifest sibling state directory" {
    const log_path = try resolveLogPath(
        std.testing.allocator,
        "C:\\ProgramData\\sheath\\service-manifest.json",
    );
    defer std.testing.allocator.free(log_path);

    try std.testing.expectEqualStrings(
        "C:\\ProgramData\\sheath\\state\\sing-box.log",
        log_path,
    );
}
