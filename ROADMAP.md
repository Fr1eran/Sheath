# Sheath 开发路线图

## 1. 技术栈基线（已针对 2026-12 生态核查校准）

| 层级             | 选型                                                                                 | 关键约束与说明                                                                                                                                                                                                                                       |
|:-----------------|:-------------------------------------------------------------------------------------|:-----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| **运行时与编译** | `.NET 10 LTS` (`net10.0`, C# 14) + **NativeAOT**                                     | 开启 `PublishAot=true`、`TrimMode=full`、`EnableAotAnalyzer=true`、`EnableTrimAnalyzer=true`、`InvariantGlobalization=true`（无 `libicu` 依赖）、`TreatWarningsAsErrors=true`、`AllowUnsafeBlocks=true` 与 `[assembly: DisableRuntimeMarshalling]`   |
| **CLI 解析层**   | `System.CommandLine` `3.0.1`                                                         | 原生兼容 AOT/裁剪；提供全局 `-y/--yes`；禁止全局 `--bin` 绕过内核发现；静态补全脚本留待 M5 之后扩展（不使用 `dotnet-suggest`）                                                                                                                       |
| **终端渲染层**   | `Spectre.Console`（仅核心渲染）                                                      | **严禁引入 `Spectre.Console.Cli`**、`AnsiConsole.WriteException()` 与静态 `AnsiConsole.*` 全局调用；所有输出经 `CliOutput` 封装；`CanPrompt => IsInteractive && !Console.IsInputRedirected`；严禁跨阶段嵌套组件                                      |
| **配置与序列化** | STJ 源生成                                                                           | 原生 `sing-box` JSON/JSONC 配置保持只读零改写，合法性预检统一交由 `SingBoxConfigChecker`（外部 `sing-box check`）；内部清单与状态报文用 `[JsonSerializable]` + `AllowDuplicateProperties = false`                                                    |
| **原生互操作**   | **BCL 优先** + Linux `[LibraryImport]` + **M5 按需引入 `Microsoft.Windows.CsWin32`** | M1–M4 先行交付 Linux 全链路（仅用 .NET 10 原生 BCL 与按需手写 Linux `[LibraryImport]`）；M5 接入 Windows 时再引入 `CsWin32`（`<CsWin32RunAsBuildTask>true</CsWin32RunAsBuildTask>` + `NativeMethods.json` `"allowMarshaling": false`）+ `SafeHandle` |
| **测试框架**     | `xunit.v3` + `Microsoft.Testing.Platform`                                            | `tests/Sheath.Tests` 通过 `global.json` 启用 MTP 运行器                                                                                                                                                                                              |
| **显式禁用依赖** | —                                                                                    | 禁用 `Microsoft.Extensions.Hosting`、`System.ServiceProcess.ServiceController`（会拖入 `EventLog`）、`Spectre.Console.Cli`、`Mono.Posix`（破坏 NativeAOT）                                                                                           |

### 1.1 原生互操作与 BCL 边界表

| 里程碑   | 能力触点                                                                  | 实现机制                                                                                      | 边界与说明                                                                                                                                                                                                                                                                                                                                                 |
|:---------|:--------------------------------------------------------------------------|:----------------------------------------------------------------------------------------------|:-----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| **M1-A** | Linux 目录符号链接与 `+x` 权限                                            | **纯 .NET BCL**                                                                               | `Directory.CreateSymbolicLink` + `File.SetUnixFileMode`（`UnixFileMode`）；保留现有纯 BCL 跨平台逻辑，新增目录链接的 Windows 分支暂抛 `PlatformNotSupportedException` 占位                                                                                                                                                                                 |
| **M1-B** | 原生配置抓取、存储与预检（`profile`）                                     | **纯 .NET BCL**                                                                               | `HttpClient`、`ProcessRunner`，零互操作；原生 JSON/JSONC 配置保持只读零改写，预检由 `SingBoxConfigChecker` 调内核 `sing-box check` 完成                                                                                                                                                                                                                    |
| **M2**   | 非服务运行、被动提权、互斥锁与状态监控（`run` / `status` / `stop` / `logs`） | **纯 .NET BCL**                                                                               | 前台使用 `PosixSignalRegistration.Create`（Windows 预留 `Console.CancelKeyPress`）；后台采用 `setsid` 会话脱离、`/proc/<pid>/stat` 启动时间戳指纹校验、平台无关提权接口（Linux 内部仅对 `sing-box` 子进程调用 `sudo`）、`state/sing-box/.lock` 本地文件锁与日志流式读取；M2 严禁 `sudo sheath`（检测到 `SUDO_UID` 返回退出码 `4`，纯 `root` 放行） |
| **M3**   | Linux 权限与 UID 检测                                                     | **BCL 优先**，按需 `[LibraryImport("libc")]`                                                  | 首选 `Environment.IsPrivilegedProcess`（`geteuid() == 0`）；仅在 `SUDO_UID`/CLI 探测不足时补充手写 `[LibraryImport("libc")]`                                                                                                                                                                                                                               |
| **M3**   | `systemd` / `sysusers` / Polkit / SELinux / `journalctl`                  | **`ProcessRunner` + BCL 文件 API**                                                            | 调用 `systemctl`、`systemd-sysusers`、`loginctl`、`journalctl`、`getenforce`/`restorecon` 并原子写入 Polkit `.rules`；不直接 P/Invoke `libsystemd.so` / `libselinux.so`                                                                                                                                                                                    |
| **M4**   | Linux 自更新与卸载                                                        | **纯 .NET BCL**                                                                               | `Environment.ProcessPath`、原子替换与复用 M3 服务清理路径                                                                                                                                                                                                                                                                                                  |
| **M5**   | Windows NTFS 目录联接（`current` -> `versions/<ver>`）                    | **`CsWin32`** + `SafeFileHandle`                                                              | `Directory.CreateSymbolicLink` 在 Windows 需要管理员或开发者模式；Junction（`CreateFileW` + `DeviceIoControl` / `FSCTL_SET_REPARSE_POINT`）支持非特权创建，读取由 BCL `DirectoryInfo.LinkTarget` / `ResolveLinkTarget()` 承担                                                                                                                              |
| **M5**   | Win32 SCM 托管循环与服务控制（`_service` / `service` / `start` / `stop`） | **`CsWin32`** + `SafeScHandle`                                                                | 配合 `[UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]` 实现 `ServiceMain` 与 `HandlerEx`（覆盖 `StartServiceCtrlDispatcherW`、`RegisterServiceCtrlHandlerExW`、`SetServiceStatus`、`OpenSCManagerW`、`CreateServiceW`、`OpenServiceW`、`StartServiceW`、`ControlService`、`QueryServiceStatusEx`、`ChangeServiceConfig2W`、`DeleteService`） |
| **M5**   | 子进程独立进程组（`CREATE_NEW_PROCESS_GROUP`）                            | **纯 .NET 10 BCL**                                                                            | 直接使用 .NET 10 新增的 `ProcessStartInfo.CreateNewProcessGroup = true`（`[SupportedOSPlatform("windows")]`）                                                                                                                                                                                                                                              |
| **M5**   | Session 0 私有控制台与 `CTRL_BREAK_EVENT`                                 | **`CsWin32`**                                                                                 | `AllocConsole`、`FreeConsole`、`SetConsoleCtrlHandler`（`[UnmanagedCallersOnly]`）、`GenerateConsoleCtrlEvent(CTRL_BREAK_EVENT, (uint)process.Id)`                                                                                                                                                                                                         |
| **M5**   | Job Object 进程树托管（`KILL_ON_JOB_CLOSE`）                              | **`CsWin32`** + `SafeJobHandle` + **BCL `process.SafeHandle`**                                | `CreateJobObjectW`、`SetInformationJobObject`、`AssignProcessToJobObject(SafeJobHandle, SafeProcessHandle)`（直接传入 `process.SafeHandle`）、`TerminateJobObject`、`CloseHandle`；自定义 `SafeHandle` 需保留公开无参构造函数                                                                                                                              |
| **M5**   | 只读状态命名管道与严格 DACL（禁 `WorldSid`）                              | **BCL `NamedPipeServerStreamAcl.Create`（需 Windows AOT CI 验证）** + **`CsWin32` SDDL 回退** | `OperatingSystem.IsWindows()` 守卫并在 `windows-2025` 验证 `TrimMode=full` 无 `IL2026`/`IL3050` 告警；若触发裁剪告警则回退至 `CsWin32`（`ConvertStringSecurityDescriptorToSecurityDescriptorW` + `CreateNamedPipeW` `FILE_FLAG_FIRST_PIPE_INSTANCE` -> `SafePipeHandle`）                                                                                  |
| **M5**   | Windows 11 24H2+ 原生 `sudo` 与提权检测                                   | **纯 .NET BCL**                                                                               | `Environment.IsPrivilegedProcess`、`OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100)`、`Microsoft.Win32.Registry` 与 `sudo.exe` 探测                                                                                                                                                                                                                  |
| **M5**   | Windows 自更新锁替换                                                      | **Pure BCL**                                                                                  | Windows 可执行文件运行中重命名自替换                                                                                                                                                                                                                                                                                                                       |

### 1.2 Spectre.Console 组件使用矩阵与非嵌套约束

所有渲染统一封装在 `CliOutput`（分别持有 stdout/stderr 的 `IAnsiConsole` 实例），并通过
`CanPrompt => IsInteractive && !Console.IsInputRedirected` 守卫交互能力。Spectre.Console 的实时/交互组件非线程安全且禁止嵌套，每个命令
**必须严格按 5 阶段顺序执行**：

1. **输入消歧**（`SelectionPrompt`）— 完全结束后进入下一阶段；
2. **不确定等待**（`Status` 微调器：API 拉取 / 预检 / 服务就绪探测）— 完全结束后进入下一阶段；
3. **确定性传输**（`Progress` 进度条：下载 / 校验 / 解压）— 完全结束后进入下一阶段；
4. **后置确认与决策**（`ConfirmationPrompt` / 后置 `SelectionPrompt`：如破坏性操作确认、`core upgrade` 传输后询问立即应用或延迟生效）—
   完全结束后进入下一阶段；
5. **静态输出**（`Panel` / `Tree` / `Table` / `WriteSuccess` / `WriteWarning`）。

| 组件                     | 适用命令与场景                                                                                                                                                                           | 非 TTY / 重定向降级行为                                                                                                                                  |
|:-------------------------|:-----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|:---------------------------------------------------------------------------------------------------------------------------------------------------------|
| **`Progress`**           | `core install`、`core upgrade`、`self update`（存在 `Content-Length` 时的下载与解压）                                                                                                    | 降级为纯文本阶段日志行（`Downloading...`、`Verifying SHA-256...`、`Extracting...`）                                                                      |
| **`Status`**             | `core` API 查询、`profile add/update` 拉取与预检、`start/stop/restart/reload` 就绪等待（非 `--no-wait`）                                                                                | 降级为单行静态文本提示（无 ANSI 光标控制序列）                                                                                                           |
| **`Table`**              | `core list`、`profile list`                                                                                                                                                              | 使用 `TableBorder.Simple` 或纯文本对齐列（当 `!Capabilities.Ansi` 时不输出颜色转义码）                                                                   |
| **`Panel` / `Tree`**     | `status`（摘要 `Panel`；`--verbose` 展示核心 -> 渠道 -> 服务锁定 -> 配置的 `Tree`）、`core verify` / 配置预检输出汇总 `Panel`                                                            | 降级为缩进式 `key: value` 纯文本行                                                                                                                       |
| **`SelectionPrompt`**    | 缺省参数消歧：`run`（多缓存且无激活配置）、`core use`（未指定版本）、`core upgrade`（立即应用 vs 延迟生效）、`profile use/remove`（未指定名称）、服务操作（同时存在 `system` 与 `user`） | **严禁调用**；`!CanPrompt` 时快速失败返回退出码 `2` 并提示明确 CLI 参数（`core upgrade` 非 TTY 时默认尝试立即应用，文件锁定则自动回退 `PendingVersion`） |
| **`ConfirmationPrompt`** | 破坏性/状态变更及被动提权操作：`core cleanup`、`profile remove`、`run` 权限不足后询问特权重启、`service remove`、`self uninstall`                                                        | 若指定 `-y/--yes` 则直接执行；否则 `!CanPrompt` 时安全中止（权限不足返回退出码 `4`，其余返回退出码 `2`）                                                 |

---

## 2. 目录结构

```text
Sheath/
├── global.json                 # 启用 Microsoft.Testing.Platform 测试运行器
├── src/Sheath/
│   ├── Sheath.csproj           # NativeAOT、TrimMode=full、TreatWarningsAsErrors（M5 引入 CsWin32RunAsBuildTask=true）
│   ├── NativeMethods.txt       # (M5 引入) CsWin32 按需生成的 Windows Win32 API 白名单
│   ├── NativeMethods.json      # (M5 引入) { "allowMarshaling": false }，兼容 DisableRuntimeMarshalling
│   ├── Program.cs              # [assembly: DisableRuntimeMarshalling]、System.CommandLine 根命令装配
│   ├── Cli/                    # 命令定义、全局标志 (-y/--yes)、退出码契约、CliOutput 5 阶段适配
│   ├── Core/                   # sing-box 双渠道版本库（stable/unstable）、目录链接切换、下载/校验/裁剪/回退、Tags 解析、SingBoxConfigChecker 预检、原生 profile 缓存与订阅拉取
│   ├── Orchestration/          # 5 级配置解析、外部预检编排、非服务后台托管状态机、安全重载状态机、异步就绪探针、有界日志环形缓冲
│   ├── Platform/
│   │   ├── Linux/              # 进程脱离与指纹、信号提权（M2）；systemd (system/user) 模板、sysusers.d 检测、Polkit 规则、journalctl 封装、按需 [LibraryImport("libc")]（M3）
│   │   └── Windows/            # (M5 引入) CsWin32 互操作封装（NTFS Junction、SCM、Job Object、Session 0 控制台、管道 ACL）+ BCL 平台桥接
└── tests/Sheath.Tests/         # xunit.v3 单元测试与 AOT/行为契约验证
```

---

## 3. CLI 命令契约、工作流与退出码

### 3.1 全局约定与核心策略

1. **无向导纯组合设计**：不提供 `sheath init` 交互向导；直接执行 `sheath`（无子命令）时输出精简状态摘要与 `--help`
   指引，各命令执行后输出上下文“下一步提示”（next-step hints）。
2. **全局自动化标志**：所有命令支持 `-y / --yes`（跳过确认提示）；在非交互终端（`!CanPrompt`
   ）下遇到无法交互获取的输入时，打印明确提示引导用户传入对应参数并退出码 `2`。
3. **统一 5 级配置解析优先级**（适用于 `run`、`start`、`restart`、`reload`、`service install`）：
    1. 显式 `-c <file>` / `-C <dir>`（与 `-p/--profile` 互斥，同时传入返回退出码 `2`；用户手写文件绝对只读零修改）；
    2. 显式 `-p <name>` / `--profile <name>`；
    3. 当前激活配置（由 `sheath profile use <name>` 持久化）；
    4. 本地仅存在 1 个缓存配置时自动选中；
    5. TTY 下弹出 `SelectionPrompt` 选择（非 TTY 下提示传 `-p` 或先执行 `profile use`，返回退出码 `2`）。
4. **双渠道内核库与 `PendingVersion` / `re-pin` 边界**：
    - 目录结构（预留多核隔离命名空间，当前仅实现 `sing-box`）：`cores/<core_id>/stable/{versions,current}` 与
      `cores/<core_id>/unstable/{versions,current}`（即 `cores/sing-box/...`），搭配独立清单 `cores/sing-box/manifest.json`
      （含 `SchemaVersion=1`、`ActiveChannel`、`Stable`、`Unstable` 渠道状态），**不设顶层 `cores/current` 或全局
      `cores.json`**；同时隔离可变运行时工作目录 `state/sing-box/` 与托管配置目录 `profiles/sing-box/`。`current` 在 Linux
      为符号链接，Windows NTFS Junction（`CsWin32`）于 M5 接入（M1-A 先抛 `PlatformNotSupportedException` 占位）。
    - 严格渠道过滤与版本校验：`stable` 仅拉取 `!prerelease`，`unstable` 仅拉取 `prerelease`；`CoreVersion` 执行 SemVer 2.0
      比较，`< 1.14` 硬拦截返回 `1`。
    - 渠道选择与切换：命令支持 `--stable` / `--unstable`（省略时作用于 `ActiveChannel`，首次安装默认 `stable`）。
      `core use <version>` 跨渠道自动匹配目标版本并同步切换 `ActiveChannel`；`core use --stable|--unstable` 切换活动渠道；
      `core use --system` 在 `settings.json`（含 `schema_version=1`、`default_core`、`cores.<id>`）写入
      `cores["sing-box"].prefer_system_core = true`（保留 `cores/sing-box/` 与 `CurrentVersion` 不删除，仅切换发现优先级）。
      **仅 `core use` 会改变 `ActiveChannel` 或 `prefer_system_core`**。
    - 自动裁剪与显式清理：`install` / `upgrade` 激活后按渠道依据 `settings.json` 中 `cores.<id>.max_keep_versions`（默认
      `5`，`>= 0`）自动保留最近版本（强制保护 `Current`、`Previous`、`Pending`；Windows 上被占用的历史版本目录跳过并告警）。
      `core cleanup [--stable|--unstable] [--dry-run]` 显式清理除 `Current` 与 `Pending` 外的所有历史版本（**包含
      `Previous`**，需确认或 `-y`）。
    - **用户态 vs 系统服务锁定边界**：`PendingVersion` 仅作用于用户态——`sheath run` 与 `sheath service install/re-pin`
      在执行前消费 `PendingVersion`；`sheath start` / `restart` 始终运行系统受保护目录中的已锁定服务副本，**不消费**用户态
      `PendingVersion`。当 `core upgrade` / `core use` / `status` 检测到用户态活动内核与已锁定服务副本 SHA-256
      不一致时，输出明确漂移告警并引导管理员执行 `service re-pin`。
5. **Token、代理与镜像安全**：M1 本地配置文件不落盘任何敏感凭证——GitHub API Token 仅从环境变量 `GITHUB_TOKEN` / `GH_TOKEN`
   读取并仅发送至 `api.github.com`；网络请求全权依赖 .NET BCL 自动检测系统代理及标准环境变量（`HTTP_PROXY` /
   `HTTPS_PROXY` / `ALL_PROXY` / `NO_PROXY`）；下载镜像参考 `uv` 极简设计，不设专门的 `config`/`mirror` 子命令，按
   **`--mirror <url>` > `settings.json`（`github_mirror_url`）** 两层优先级生效（支持 `--no-mirror` 单次直连绕过持久配置），且仅重写
   `github.com` 资源下载链接。

### 3.2 命令与退出码矩阵

| 命令与语法                                                                                          |        里程碑         | 核心职责与关键行为约束                                                                                                                                                                                                                                                   | 主要退出码                        |
|:----------------------------------------------------------------------------------------------------|:---------------------:|:-------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|:----------------------------------|
| `sheath core install [version] [--stable\|--unstable] [--mirror <url>\|--no-mirror]`                |         M1-A          | 从 GitHub Releases 拉取对应渠道（默认 `ActiveChannel`/`stable`）版本，校验 `>= 1.14` 与 SHA-256、流式解压并激活，随后按渠道裁剪保留 5 版；`--mirror` 仅本次覆盖 `settings.json`                                                                                          | `0`, `1`, `2`                     |
| `sheath core upgrade [--stable\|--unstable] [--apply\|--defer] [--mirror <url>\|--no-mirror]`       |         M1-A          | 升级渠道最新版本；TTY 下通过 `SelectionPrompt` 询问立即替换或延迟至下次启动；非 TTY 尝试立即应用（锁定时回退 `PendingVersion`）；若服务已锁定且版本漂移则提示 `re-pin`                                                                                                   | `0`, `1`, `2`                     |
| `sheath core list [--stable\|--unstable]`                                                           |         M1-A          | 以 `Table` 展示双渠道已安装版本、`Current`/`Previous`/`Pending` 标记与系统内核回退状态                                                                                                                                                                                   | `0`                               |
| `sheath core use [<version> \| --stable \| --unstable \| --previous \| --system]`                   |         M1-A          | 切换活动版本（自动匹配渠道并更新 `ActiveChannel`）、切换渠道、回切上一版本或切换系统 `PATH` 内核偏好（`prefer_system_core`）                                                                                                                                             | `0`, `1`, `2`                     |
| `sheath core verify [version] [--stable\|--unstable]`                                               |         M1-A          | 校验本地内核文件完整性（SHA-256 与清单一致）、版本号 `>= 1.14` 及编译 `Tags`                                                                                                                                                                                             | `0`, `1`, `2`                     |
| `sheath core downgrade [--stable\|--unstable]`                                                      |         M1-A          | 回退当前/指定渠道至 `PreviousVersion`（若被锁则写入 `PendingVersion`）                                                                                                                                                                                                   | `0`, `1`, `2`                     |
| `sheath core cleanup [--stable\|--unstable] [--dry-run]`                                            |         M1-A          | 清理当前/指定渠道除 `Current` 与 `Pending` 外的全部历史版本（含 `Previous`）；需确认或 `-y`                                                                                                                                                                              | `0`, `1`, `2`                     |
| `sheath profile add <path\|url> [--name <name>]`                                                    |         M1-B          | 支持本地单文件快照复制与原生 `sing-box` JSON/JSONC 远程订阅 URL（记录 `file_name` 与远端 `url`/`updated_at_utc`），暂存经 `SingBoxConfigChecker` 预检通过后以 `0600` 扁平写入 `0700` 托管目录                                                                            | `0`, `1`, `2`, `3`                |
| `sheath profile <list\|use\|remove\|show> [name]`                                                   |         M1-B          | 管理本地托管 `profiles/sing-box/` 缓存（`profiles.json` + 扁平 `<name>.json`/`.jsonc`）；`use` 设定当前激活配置；`remove` 需确认或 `-y`                                                                                                                                  | `0`, `1`, `2`                     |
| `sheath profile update [name]`                                                                      |         M1-B          | 重新拉取已绑定订阅 URL，在暂存副本运行 `SingBoxConfigChecker` 预检，通过后原子更新（失败返回 `3` 且不覆盖可用配置）                                                                                                                                                      | `0`, `1`, `2`, `3`                |
| `sheath run [-c <file>\|-C <dir>] [-D <dir>] [-p <name>] [-d\|--daemon] [--elevate]`                |          M2           | 启动前消费 `PendingVersion`；按 5 级规则解析配置；被动提权为主（权限不足秒退时 TTY 弹出平台无关 `ConfirmationPrompt` 询问特权重启），`--elevate` 可直接提权 `sing-box`；`-d/--daemon` 脱离终端后台长驻并记录 `run-state.json`                                                                                             | `1..4`（启动前）；前台透传子进程退出码 |
| `sheath service <install\|remove\|re-pin\|enable\|disable> [--scope system\|user] [-c\|-C\|-p]`     | M3 (Linux) / M5 (Win) | 系统服务生命周期与内核锁定；仅存在单 scope 时自动检测，`install`/`re-pin` 消费用户态 `PendingVersion` 并校验配置与证书路径可读性，由管理员复制锁定内核/宿主；`--scope system` 强制显式提权且包含 `CAP_NET_BIND_SERVICE` 兼顾服务端特权端口                               | `0`, `1`, `2`, `3`, `4`, `5`      |
| `sheath stop [--scope system\|user] [--no-wait] [--timeout <sec>] [--force]`                        |  M2 (M3/M5 扩展服务)  | M2 校验 `run-state.json` 与 `/proc/<pid>/stat` 启动时间戳防 PID 复用，发 `SIGTERM` 优雅关闭非服务后台实例（`elevated=true` 或权限不足时自动按平台提权发信号），超时升级 `SIGKILL`；M3/M5 扩展系统服务停止                                                                | `0`, `1`, `2`, `4`, `5`, `6`      |
| `sheath <start\|restart\|reload> [--scope system\|user] [-c\|-C\|-p] [--no-wait] [--timeout <sec>]` | M3 (Linux) / M5 (Win) | 服务启动、重启与重载（单 scope 自动检测）；预检先行（失败返回 `3` 且保持运行中进程零断流），随后异步就绪/停止探针                                                                                                                                                        | `0`, `1`, `2`, `3`, `4`, `5`, `6` |
| `sheath status [--scope system\|user] [--verbose]`                                                  |  M2 (M3/M5 扩展服务)  | M2 校验非服务后台实例存活、PID、运行时长、内存 RSS、提权状态、活动内核版本/`PendingVersion` 漂移、绑定配置与最近日志告警；M3/M5 扩展自动区分后台实例与系统服务状态（`Panel` / `--verbose` `Tree`）                                                                       | `0`, `2`, `5`                     |
| `sheath logs [--scope system\|user] [-f] [-n <lines>]`                                              |  M2 (M3/M5 扩展服务)  | M2 读取与实时跟踪非服务后台日志 `state/sing-box/sing-box.log`；M3 扩展 Linux `journald`、M5 扩展 Windows 只读状态管道与日志缓冲                                                                                                                                          | `0`, `2`, `4`, `5`                |
| `sheath self <update [--mirror <url>\|--no-mirror]\|uninstall [--keep-config]>`                     | M4 (Linux) / M5 (Win) | 自我更新与卸载；`self uninstall` 检测到已安装服务时先引导或清理后再移除自身                                                                                                                                                                                              | `0`, `1`, `2`, `4`                |
| `sheath _service --manifest <path>`                                                                 |          M5           | **隐藏内部命令**：Windows SCM 托管宿主入口，不面向用户直接调用                                                                                                                                                                                                           | Win32 服务退出码                  |

- **退出码契约**：
    - `0` 成功；
    - `1` 通用/网络/完整性错误（含下载失败、SHA-256 校验失败、内核 `< 1.14`）；
    - `2` 参数或交互缺失错误（互斥标志 `-c` + `-p`、缺少必需参数、非 TTY 无法消歧或未传 `-y`）；
    - `3` 配置预检失败（`sing-box check` 失败；`reload`/`profile update` 拦截并返回 `3`）；
    - `4` 权限不足（未提权执行 `--scope system` 管理操作、非 TTY 下内核因权限不足退出、SELinux 拒绝或受保护目录/管道越权）；
    - `5` 服务未安装或未运行；
    - `6` 启动、停止或重载超时。
    - *注：`sheath run` 在配置解析与内核准备阶段遵循 `1..4`；成功启动 `sing-box run` 后直接透传子进程退出码。*

### 3.3 典型端到端场景工作流

1. **首次安装与配置（客户端 / 服务端通用，非系统服务常驻）**
   ```text
   sheath core install [--mirror https://mirror.example/]   # 默认拉取最新 stable (>= 1.14)，校验 SHA-256 并激活
   sheath profile add ./config.json                         # 本地导入（或传入原生 JSON 订阅 URL）；自动预检并设为激活配置
   sheath run -d && sheath status && sheath stop            # 后台长驻（权限不足时交互确认特权重启，或直接传 --elevate）、监控与优雅关闭
   ```
2. **日常内核升级与配置切换（Daily Switch & Upgrade）**
   ```text
   sheath core upgrade                 # 校验下载；TTY 选择立即替换或写入 PendingVersion；若服务漂移则提示 re-pin
   sheath profile update               # 拉取订阅并先跑暂存 sing-box check，失败返回 3 不破坏现有配置
   sheath reload                       # M3 服务化后预检零断流重载（若已升级内核且需服务生效，先执行 sudo sheath service re-pin）
   ```
3. **安全服务部署与零断流重载（客户端与服务端适用）**
   ```text
   sudo sheath service install --scope system   # 管理员锁定内核与配置（含 CAP_NET_BIND_SERVICE/CAP_NET_ADMIN 与证书可读性校验）
   sheath start                                 # Linux 配好 Polkit 后免密启动：预检 -> 拉起 -> 异步就绪探针
   sheath reload                                # 修改配置后重载：先跑 sing-box check，失败返回 3 且原 PID 零断流
   ```
4. **运行观测与服务清理（Observability & Cleanup）**
   ```text
   sheath status --verbose             # 检查内核渠道、re-pin 漂移标记、激活配置与运行态/服务状态
   sheath logs -n 100                  # 查看近期运行日志
   sudo sheath service remove          # 移除已部署的系统/用户服务与关联规则
   ```

---

## 4. 分阶段开发里程碑

### **M1-A：工程骨架、设置管理与双渠道内核管理（Linux 优先）**
- **交付范围**：
    1. 完善 `.NET 10 + NativeAOT` 工程（`TrimMode=full`、`TreatWarningsAsErrors=true`、
       `[assembly: DisableRuntimeMarshalling]`）、`tests/Sheath.Tests`（`xunit.v3` + MTP）与 `System.CommandLine 3.0.1`
       根命令树（修正 `Program.cs` 命令描述拼写，接入 `-y/--yes` 与 `CliOutput.CanPrompt` + 5 阶段非嵌套封装）；**本阶段暂不引入
       `Microsoft.Windows.CsWin32`**。
    2. 精简 `SettingsStore`（不设独立 `config` / `mirror` 子命令）：在 `settings.json` 中使用带 `schema_version = 1` 与
       `default_core = "sing-box"` 的结构，读取 `github_mirror_url` 与持久化 `cores.<id>`（含 `prefer_system_core` 与
       `max_keep_versions`，默认 `5`，`>= 0`；零敏感凭证落盘），配合 `--mirror <url>` > `settings.json` 两层镜像优先级及
       `--no-mirror`；GitHub Token 仅从环境变量 `GITHUB_TOKEN` / `GH_TOKEN` 读取并仅向 `api.github.com` 附带鉴权头；网络由
       .NET BCL 自动检测系统代理及标准环境变量。
    3. 改造并完善 `sheath core <install|upgrade|list|use|verify|downgrade|cleanup>`：
        - 将当前 `SheathPaths` / `CoreManifestDto` / `CoreStore` 升级为面向未来多核扩展的隔离目录与双渠道结构（
          `cores/sing-box/{stable,unstable}/{versions,current}`、`cores/sing-box/manifest.json`（含 `schema_version = 1`
          ），预留 `state/sing-box/` 与 `profiles/sing-box/` 路径方法，移除顶层 `cores/cores.json` 与 `cores/current`）。
        - 实现跨平台目录链接抽象：Linux 侧使用 `Directory.CreateSymbolicLink`，Windows 分支暂抛
          `PlatformNotSupportedException` 占位（M5 再引入 `CsWin32` NTFS Junction）；现有 `Core/` 中的纯 BCL Windows
          逻辑保持不变。
        - 扩展 `GitHubReleaseClient` 支持 Releases 列表分页与严格 `prerelease` 渠道过滤、`assets[].digest`/正文 SHA-256
          校验、流式解压（`ZipArchive` / `GZipStream` + `TarReader`）、自动系统代理与两层镜像优先级（`--mirror` >
          `settings.json`，支持 `--no-mirror`）。
        - 实现 `upgrade` 交互选择 / `--apply` / `--defer` / 写入 `PendingVersion`、按渠道保留最近 5 版自动裁剪、`use`
          （版本/渠道/`--previous`/`--system`）、`verify`、`downgrade` 与 `cleanup [--dry-run]`。
    4. 完善 `CoreLocator`（支持 `prefer_system_core` 旁路、渠道 `current` > `PATH` > 平台默认路径）与 `CoreInspector`（完整
       SemVer 2.0 比较、`>= 1.14` 硬拦截、编译 `Tags` 解析与 SHA-256 指纹）。

### **M1-B：原生配置管理（本地 + 远程订阅）（Linux 优先）**

- **交付范围**：
    1. 实现 `sheath profile <add|list|use|remove|show|update>` 与 `profiles/sing-box/` 扁平隔离存储（`profiles.json` 含
       `schema_version = 1` + 扁平配置文件 `<name>.json`/`.jsonc`，目录 `0700`、文件 `0600`）：
         - **本地文件导入**：复制单文件快照至托管目录（`remote = null`，禁止无绑定 URL 直接 `update`
           ；多文件目录配置通过零侵入 `-C <dir>` 直接运行，服务端外部证书使用绝对路径）。
         - **原生远程订阅**：仅接收 `sing-box` 原生 JSON/JSONC URL（不支持 Base64/URI 转换或模板覆写合并；非 JSON
           直接报错说明），记录订阅 URL 与更新时间（`remote: { url, updated_at_utc }`）。
         - **暂存预检**：通过轻量 `SingBoxConfigChecker` 调用内核 `sing-box check` 并收集输出（支持 `-c`/`-C` 与可选 `-D`
           ），导入与 `update` 均在暂存文件通过预检后才原子落盘（失败返回 `3` 且绝不覆盖可用配置）。
    2. 实现统一 5 级配置解析引擎（服务于后续 `run`、`start`、`restart`、`reload`、`service install`）。
- **M1 验收门禁（DoD）**：
    - `dotnet test`（`xunit.v3`）全部通过。
    - 在 Linux（`linux-x64`）下执行 `dotnet publish -c Release`（`TrimMode=full` + `TreatWarningsAsErrors=true`）零警告通过。
    - 产物不依赖 `.NET` 运行时与 `libicu`；非 TTY / 重定向输入下所有命令不挂起、无 ANSI 乱码。
    - 对用户手写 `-c/-C` 配置与导入的原生配置均保持内容零改写，执行任意命令后用户原文件字节 SHA-256 零变化。

### **M2：非系统服务运行（客户端/服务端通用）、被动提权与状态监控关闭（Linux 优先）**

- **交付范围**：
    1. 实现 `sheath run [-c|-C] [-D] [-p|--profile] [-d|--daemon] [--elevate]`：
         - 启动前在 `state/sing-box/.lock` 互斥锁保护下消费 `PendingVersion` 并校验活动内核完整性，按 5 级配置解析规则解析配置（工作目录 `-D` 默认指向 `state/sing-box/`）。
         - **提权边界与属主防护（Linux）**：
             - **禁止 `sudo sheath`**：所有命令检测到 `SUDO_UID` 时直接拦截并返回退出码 `4`（`run` 引导改用 `sheath run --elevate` 或被动提权），纯 `root`（无 `SUDO_UID`）正常放行；M2 无需 `SUDO_UID` 还原与 `chown` 胶水代码。
             - **仅提权 `sing-box` 子进程**：`sheath` 自身保持原用户身份完成 `PendingVersion` 消费、5 级配置解析、`state/sing-box/.lock`（`FileShare.None` 本地文件互斥锁，防止并发 `run -d`/`stop`/`PendingVersion` 消费竞态）与 `run-state.json` 写入，仅通过 `sudo` 拉起 `sing-box`；后台模式在脱离终端前先验证凭据（`sudo -v`）并由原用户预创建 `sing-box.log` 以保持用户属主。
             - **`state/sing-box/` 不可写文件自检**：普通用户态启动前（或内核秒退时）快速自检 `state/sing-box/` 是否存在当前用户不可写的常规文件，若存在则明确报错并给出修复命令（`sudo chown -R ...`），被动提权仅保留给真正的内核特权失败特征。
         - **被动提权为主 + `--elevate` 为辅**：默认直接以当前权限尝试启动；若内核启动秒退且输出匹配权限不足特征（覆盖客户端
           TUN、服务端 `< 1024` 特权端口等所有越权场景），交互终端下通过 `ConfirmationPrompt` 以平台无关文案询问是否以特权模式重启（
           `-y` 自动确认，`!CanPrompt` 返回退出码 `4`）；传入 `--elevate` 时直接以平台提权机制启动 `sing-box`（Linux 内部调用 `sudo`
           ，后台模式先验证凭据）。
         - **前台模式（默认）**：直接派生前台 `sing-box run`，通过 `PosixSignalRegistration`（Windows 预留
           `Console.CancelKeyPress`）透传信号与 stdout/stderr，并透传子进程退出码。
         - **后台常驻模式（`-d / --daemon`）**：不驻留额外 `sheath` 守护进程，在 `state/sing-box/.lock` 互斥锁保护下检查单实例冲突后以独立会话（`setsid`）脱离终端并重定向
           stdio 至预创建的 `state/sing-box/sing-box.log`（启动新实例时截断或按大小轮转旧日志）；短时启动探针确认未秒退后，将 PID、
           `/proc/<pid>/stat` 启动时间戳指纹、配置路径、`elevated` 标记与日志路径原子写入 `state/sing-box/run-state.json`。
    2. 提前交付 `sheath status`、`sheath stop [--timeout <sec>] [--force]`、`sheath logs [-f] [-n <lines>]`
       （优先对接非系统服务后台实例，后续 M3 接入 `systemd` 时平滑扩展为统一自动检测并区分“后台实例 vs 系统服务”）：
         - `status`：校验 `run-state.json` 与 `/proc/<pid>/stat` 启动时间戳防 PID 复用，展示进程存活、PID、运行时长、内存
           RSS、提权状态、活动内核版本/`PendingVersion` 漂移、绑定配置与最近日志告警。
         - `stop`：校验进程时间戳指纹后发送 `SIGTERM` 优雅关闭（若 `elevated = true` 或普通权限返回 `EPERM`
           则自动通过平台提权方式发送信号），等待至 `--timeout` 超时后方才升级 `SIGKILL` 并清理 `run-state.json`。
         - `logs`：读取并实时流式跟踪（`-f`）`state/sing-box/sing-box.log`。
- **M2 验收门禁（DoD）**：
    - `dotnet publish -c Release`（`TrimMode=full` + `TreatWarningsAsErrors=true`）零裁剪/AOT 警告。
    - 非系统服务下 `sheath run -d` 可脱离终端长驻运行（兼顾客户端 TUN 被动/显式提权与服务端运行），`sheath status` /
      `sheath logs` 可随时观测运行状态与日志，且 `sheath stop` 能精确校验进程指纹并优雅回收进程与网卡/端口资源（不误杀复用
      PID）。

### **M3：Linux / Fedora 原生服务（系统级 + 用户级，兼顾客户端与服务端）**
- **交付范围**：
    1. 实现 `sheath service <install|remove|re-pin|enable|disable> [--scope system|user]`（仅单 scope
       安装时自动检测；系统级管理强制显式提权；服务清理收口至 `service remove`）：
        - `--scope system`：管理员消费 `PendingVersion` 并将已校验内核复制锁定至受保护目录（`/usr/local/lib/sheath/`，
          `bin_t`），写入带 `schema_version = 1` 与 `core_id` 的受保护 `service-manifest.json`，生成
          `/etc/systemd/system/sheath.service`（`User=sing-box` + 最小 Capabilities：包含 `CAP_NET_ADMIN`、`CAP_NET_RAW` 与
          **`CAP_NET_BIND_SERVICE`**，兼顾客户端 TUN 与服务端 `443`/`80` 等特权端口；`-D` 状态目录对 `sing-box` 可写以支持
          `cache.db` 与服务端 ACME 证书；`NoNewPrivileges=yes`），检测并触发 `systemd-sysusers`，校验配置及引用证书路径的可读性与
          SELinux 上下文（拦截 Enforcing 下非 `bin_t` 路径）；生成精细化 Polkit 规则（仅匹配
          `org.freedesktop.systemd1.manage-units` 单一单元与 `start/stop/restart/reload` 四动词）。
        - `--scope user`：生成 `~/.config/systemd/user/sheath.service`，支持 `sing-box 1.14+` `tun.netns` 或非特权服务端监听的零特权运行与
          `loginctl enable-linger` 检查。
    2. 通过 `ProcessRunner` + BCL 扩展 M2 的 `status`、`stop`、`logs` 以统一自动检测并区分“非服务后台实例 vs systemd
       服务”，并新增 `start/restart/reload`（预检先行 + `journald` 异步就绪探针，检测并提示服务 `re-pin` 指纹漂移）（不直接
       P/Invoke `libsystemd.so` / `libselinux.so`）。
- **M3 验收门禁（DoD）**：
    - 在 Fedora（SELinux Enforcing）环境中，`--scope system` 可同时稳定运行客户端（`1.14+` TUN + `auto_redirect`）与服务端（
      `< 1024` 端口 + 本地证书/ACME）且无 AVC 拒绝日志；`--scope user` 正常运行。
  - 配置 Polkit 后普通用户免密 `start/stop/reload` 成功，越权操作其他 systemd 单元被 Polkit 拒绝。
  - 构造坏配置执行 `sheath reload` 时预检拦截返回退出码 `3`，原运行中内核 PID 不变、零断流。

### **M4：Linux GitHub Releases 自动化交付与自管理**
- **交付范围**：
    1. 配置 GitHub Actions Linux 双架构原生构建矩阵：`ubuntu-24.04`（`linux-x64`）、`ubuntu-24.04-arm`（`linux-arm64`）。
    2. 自动打包 `.tar.gz` 至 GitHub Releases，附带 `.sha256` 校验文件与 Release Attestation 构建溯源证明。
    3. 仿照 `uv` 提供 Linux 用户目录安装脚本（`install.sh`）、`sheath self update [--mirror <url>|--no-mirror]` 与
       `sheath self uninstall [--keep-config]`（检测到 M3 已安装服务时先引导或清理后再移除自身）。
- **M4 验收门禁（DoD）**：
    - GitHub Actions Linux 双架构 NativeAOT 构建、`dotnet test` 与 Release Attestation 全部通过；通过安装脚本部署后可完成
      `sheath self update` 与 `sheath self uninstall` 闭环验证。

### **M5：Windows 全量支持、Session 0 治理与四端交付**
- **交付范围**：
    1. **引入 `Microsoft.Windows.CsWin32` 与 Windows NativeAOT CI 前置门禁**：在 `Sheath.csproj` 启用
       `CsWin32RunAsBuildTask=true` 与 `NativeMethods.json` `"allowMarshaling": false`；在 `windows-2025`（
       `TrimMode=full` + `TreatWarningsAsErrors=true`）实测 `NamedPipeServerStreamAcl` 与 `Microsoft.Win32.Registry` 无
       `IL2026`/`IL3050` 裁剪告警（若存在裁剪告警则切换为 `CsWin32` SDDL 兜底方案）。
    2. 补齐 M1-A 预留的 Windows 目录链接：通过 `CsWin32`（`CreateFileW` + `DeviceIoControl` `FSCTL_SET_REPARSE_POINT` +
       `SafeFileHandle`）实现非特权 Windows NTFS Directory Junction，并完善 `CoreStore` 裁剪跳过被锁旧版本目录逻辑与
       `upgrade` 文件锁回退 `PendingVersion`。
    3. 通过 `CsWin32` 实现 Win32 SCM 托管循环（隐藏内部命令 `sheath _service --manifest <path>`），
       `service install/remove/re-pin/enable/disable` 由管理员消费 `PendingVersion` 并复制锁定内核与托管宿主至
       `%ProgramData%\sheath\`（管理员独占可写）。
    4. 实现 Session 0 私有控制台（`CsWin32`：`AllocConsole` + `FreeConsole` + `SetConsoleCtrlHandler` +
       `GenerateConsoleCtrlEvent`）+ .NET 10 BCL `ProcessStartInfo.CreateNewProcessGroup = true` + `CsWin32` Job Object（
       `CreateJobObjectW` / `SetInformationJobObject` `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` /
       `AssignProcessToJobObject(..., process.SafeHandle)` / `TerminateJobObject`）+ `CTRL_BREAK_EVENT` 优雅退出。
    5. 实现 `PipeOptions.FirstPipeInstance` + 严格 DACL（SYSTEM / Administrators / 安装用户 SID，严禁 `WorldSid`
       ）的只读状态与日志命名管道，打通 `start/stop/restart/reload`、`status` / `logs` 与 `--scope` 自动检测。
    6. 适配 Windows 11 24H2+ 原生 `sudo` 探测（`OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100)` + `Registry`），完成
       Windows `self update`（运行中重命名自替换）与 PowerShell 安装脚本，并把 `windows-2025`（`win-x64`）和
       `windows-11-arm`（`win-arm64`）并入 GitHub Actions 四架构交付矩阵（`.zip` + `.sha256` + Attestation）。
- **M5 验收门禁（DoD）**：
    - 在**真实注册的 Windows Service（Session 0）**下实测 `sheath stop`：Wintun 网卡与路由在宽限期内正常回收，未触发强杀；强杀托管进程时
      Job Object 自动回收子进程无残留；低权账号无法改写清单、托管二进制或访问非授权管道；四架构 CI 发布矩阵全绿。

---

## 5. 未来演进规划（Post-M5：多代理内核支持与生态扩展）

> **当前边界说明**：M1–M5 阶段严格聚焦于 `sing-box`（1.14+）单内核与 Linux / Windows 跨平台闭环交付，不提前引入多内核运行时复杂度。以下多内核架构与生态能力留待
> M5 完成后按需演进。

### 5.1 多代理内核持久化与运行时架构（规划基线：`sing-box` / `mihomo` / `xray`）

1. **核心激活与路由语义**：
    - 各内置内核独立维护自己的激活版本与偏好（`CurrentVersion`、`PreviousVersion`、`PendingVersion`、`ActiveChannel`、
      `PreferSystemCore`），同时在 `settings.json` 中记录全局 `default_core`（默认 `sing-box`）。
    - 运行时优先按配置绑定或显式参数路由到目标内核，未指定时回退至 `default_core`。
2. **渠道统一与核心注册表**：
    - 所有支持内核统一采用 `stable` / `unstable` 双渠道发布规则（`!prerelease` vs `prerelease`），保持 `--stable` /
      `--unstable` CLI 心智一致。
    - 代码层通过内置核心描述符注册表区分各内核的可执行文件名、版本探测命令、Release 匹配规则（含滚动 tag 映射为 `SourceTag`
      ）、预检命令及伴随资产过滤规则。
3. **目录布局、读写分离与配置隔离**：
    - **不可变内核库**：按核心拆分为 `cores/<core_id>/manifest.json` 与
      `cores/<core_id>/{stable,unstable}/{versions,current}`，保持只读不可变与 SHA-256 完整性校验；随附只读数据文件（如
      `xray` 发行包自带的 `geoip.dat`、`geosite.dat`）纳入伴随文件哈希清单。
    - **可变运行时工作目录**：将内核运行时写入的动态数据与缓存（如 `mihomo` 的 `cache.db`、`providers/`、自动更新的 geo
      数据库）统一隔离至 `DataRoot/state/<core_id>/`，避免污染不可变版本目录与破坏哈希校验。
    - **配置物理隔离**：不同内核配置互不兼容，`ConfigRoot/profiles/` 按 `profiles/<core_id>/<name>.json` 扁平隔离存储，并为每个内核独立维护
      `active_profile`；手写 `-c / -C` 仍保持绝对只读零侵入。
4. **单槽位系统服务锁定**：
    - 维持单一系统/用户服务槽位（统一服务单元与单单元 Polkit 规则），在受保护目录中的 `service-manifest.json` 显式记录当前锁定的
      `core_id`、主二进制及伴随资产 SHA-256、绑定配置路径与只读工作目录；跨内核切换服务通过 `service install / re-pin`
      原子替换。
5. **Schema 版本化与零迁移演进**：
    - 所有持久化清单（`cores/<core_id>/manifest.json`、`settings.json`、`profiles/<core_id>/profiles.json`、
      `service-manifest.json`）自 M1 起统一采用 `schema_version = 1` 并按多核目录命名空间落盘（M1–M5 仅启用 `sing-box`）。
    - Post-M5 接入 `mihomo` / `xray` 时无需对既有 `cores/sing-box/`、`profiles/sing-box/`、`state/sing-box/` 或
      `settings.json` 执行目录搬迁；写入并发继续沿用 `StoreHelper` 临时文件 + `Flush(true)` + `File.Move` 单次写入原子替换策略。

### 5.2 其余 Post-M5 生态扩展

- 基于 `System.CommandLine` `RootCommand` 遍历生成静态 Shell 补全脚本（不使用 `dotnet-suggest`）。
- 订阅转换扩展（如 Clash YAML 订阅转换，随 `mihomo` / 多核配置生态一并评估）。
- 分发渠道扩展：Fedora COPR RPM 与 Windows Winget / Scoop 打包发布。
