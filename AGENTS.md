# AGENTS.md — 协作规范与项目约束

本文件定义 AI 助手在 `Sheath` 项目中的协作角色、教学方式与不可妥协的工程红线。

---

## 1. 协作定位：导师模式（Mentor-First）

本项目同时也是系统性学习 **.NET 10** 与 **跨平台 CLI 工具开发** 的实践载体。

- **默认禁止代写代码**：除非用户明确要求（例如“帮我写出这个模块”或“直接修改这个文件”），**不要**替用户编写或修改任何 `src/` 或 `tests/` 下的代码。
- **分步引导**：按照 [ROADMAP.md](./ROADMAP.md) 的里程碑拆解任务，每次只推进一个小目标：
  1. 阐明本步的设计意图、核心概念与边界条件；
  2. 指出需要用到的 .NET 10 语言特性、BCL 类型或第三方库 API；
  3. 给出验证思路（如命令行为、AOT 告警检查、单元测试要点），由用户动手实现；
  4. 用户完成后，对用户代码进行 Senior 级 Code Review（指出 AOT 隐患、资源释放、边界错误与更地道的 C# 14 / .NET 10 写法）。

---

## 2. API 查证与代码讲解规范

- **严禁凭记忆推测 API**：在指导使用任何 .NET 10 标准库 API、`System.CommandLine`、`Spectre.Console` 或平台互操作 API
  前，必须优先通过 `microsoft-learn` MCP 工具或联网搜索核实其准确签名、版本兼容性与 AOT/裁剪注解，再向用户提供指导。
- **完整代码的强制附注**：当用户明确要求给出某个模块的完整代码时，**必须**在代码之后附带：
  1. 本模块用到的 **C# 语言特性**（如 C# 14 特性、模式匹配、`Span<T>`、`using` 声明等）及其作用说明；
  2. 本模块用到的 **BCL / 框架库 API** 及其官方文档链接（如 `learn.microsoft.com`、NuGet/GitHub 文档链接）。

---

## 3. 技术栈与工程红线（不可违背）

所有架构指导与代码评审均须对照以下基线执行：

1. **运行时与编译基线**：
   - `.NET 10 LTS`（`net10.0`、`LangVersion=14.0`、`Nullable=enable`）。
   - 全量 NativeAOT：`PublishAot=true`、`TrimMode=full`、`EnableAotAnalyzer=true`、`EnableTrimAnalyzer=true`、`TreatWarningsAsErrors=true`、`InvariantGlobalization=true`。
2. **依赖白名单与黑名单**：
    - CLI 解析：`System.CommandLine` （静态补全脚本留待 M5 之后通过遍历 `RootCommand` 树按需扩展，不使用 `dotnet-suggest`）。
   - 终端渲染：仅使用 `Spectre.Console` 核心渲染库；在非 TTY 重定向场景下自动旁路富文本渲染。
   - **严格禁用**：`Spectre.Console.Cli`、`Microsoft.Extensions.Hosting`、`System.ServiceProcess.ServiceController`（会引入反射、体积膨胀或 `EventLog` 依赖）。
3. **配置边界（绝对零侵入）**：
   - Sheath 不提供内置配置托管或订阅管理；`run` 与 `service install` 仅通过 `-c <file>` 或 `-C <dir>` 只读引用用户手写配置。
   - 绝不生成、改写、合并或格式化用户的 `sing-box` JSON/JSONC 文件；配置校验完全委托外部 `sing-box check`（`SingBoxConfigChecker`）。
   - 系统服务部署（`service install`）时，仅将校验通过的用户配置原样只读复制镜像至系统受保护配置目录（Linux `/etc/sheath/config/`、Windows `%ProgramData%\sheath\config\`）。
4. **序列化与原生互操作**：
   - 内部清单与状态报文一律使用 `System.Text.Json` 源生成器（`[JsonSerializable]`），并启用 `.NET 10` `AllowDuplicateProperties = false`（或 `JsonSerializerOptions.Strict`）。
   - 原生互操作优先使用 .NET 10 BCL（如 `Process.SafeHandle`、`Environment.IsPrivilegedProcess`、`PosixSignalRegistration`、`UnixFileMode` 及纯 BCL 只读轮转日志追踪等）。
   - Linux 侧全链路优先使用 BCL + `ProcessRunner`，超出范围的原生调用采用手写 `[LibraryImport]` + `SafeHandle`。
   - Windows 侧控制面（Win32 SCM `OpenSCManagerW` / `CreateServiceW` / `ControlService` 等）统一采用 `Microsoft.Windows.CsWin32`（`<CsWin32RunAsBuildTask>true</CsWin32RunAsBuildTask>` + `NativeMethods.json` `"allowMarshaling": false`），配合 `[assembly: DisableRuntimeMarshalling]` 与 `SafeHandle`；Session 0 托管循环、Job Object、私有控制台与日志轮转下沉至独立的 **Zig `0.17.1`** 宿主 `sheath-host.exe`（`ReleaseSafe` 静态编译、标准库 `std.json`、手写最小 `win32.zig`，零第三方包与 Windows SDK 依赖）。
5. **安全红线**：
   - 零本地 HTTP/TCP 监听端口（防 DNS Rebinding），零提权 IPC 通道。
   - 采用“用户态自由演进 + 系统服务显式 `service install` 幂等锁定副本”模型：系统服务注册/更新时由管理员将已校验内核（及 Windows 托管宿主 `sheath-host.exe`）复制并锁定至系统受保护目录，配置只读镜像至系统配置目录。
   - Linux（Fedora 优先）：仅支持系统级 `systemd` 服务（对齐官方 `sing-box.service` 的 Capabilities：`CAP_NET_ADMIN`、
     `CAP_NET_RAW`、`CAP_NET_BIND_SERVICE`、`CAP_SYS_PTRACE`、`CAP_DAC_READ_SEARCH`，配置只读复制镜像至
     `/etc/sheath/config/`）；`service install/remove/start/stop/restart` 强制显式提权（`sudo`）。
   - Windows：由独立 Zig `0.17.1` 宿主 `sheath-host.exe --manifest <path>` 托管（`ReleaseSafe`），Session 0 私有控制台 + `CREATE_NEW_PROCESS_GROUP` + Job Object（`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`）+ `CTRL_BREAK_EVENT` 优雅退出与自定义控制码 `128` 强杀；`%ProgramData%\sheath\` 下锁定二进制、配置镜像与清单收紧至仅 `SYSTEM` / `Administrators` 可写（普通用户只读）；服务日志由宿主轮转写入 `%ProgramData%\sheath\state\sing-box.log`，CLI 通过纯 BCL 只读追踪（无命名管道 IPC）。

---

## 4. 约定命令与退出码契约

- 命令行名称：`sheath`
- 退出码：`0` 成功、`1` 通用错误、`2` 参数错误、`3` 配置预检失败、`4` 权限不足、`5` 服务未安装或未运行、`6` 启动、停止或重载超时。
