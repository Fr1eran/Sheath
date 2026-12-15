# Sheath 开发路线图

> **定位**：极薄的 `sing-box`（1.14+）跨平台管理外鞘（CLI + 原生服务托管）。专注内核下载校验、零侵入配置预检（`-c` / `-C`）、前台调试运行与 OS 原生服务生命周期管理；不托管配置文件，不重造进程管理器，不引入多内核运行时抽象。

---

## 1. 技术栈基线（已针对 2026-12 生态核查校准）

| 层级             | 选型                                                                                 | 关键约束与说明                                                                                                                                                                                                                         |
|:-----------------|:-------------------------------------------------------------------------------------|:---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| **运行时与编译** | `.NET 10 LTS` (`net10.0`, C# 14) + **NativeAOT**                                     | 开启 `PublishAot=true`、`TrimMode=full`、`EnableAotAnalyzer=true`、`EnableTrimAnalyzer=true`、`InvariantGlobalization=true`（无 `libicu` 依赖）、`TreatWarningsAsErrors=true`、`AllowUnsafeBlocks=true` 与 `[assembly: DisableRuntimeMarshalling]` |
| **CLI 解析层**   | `System.CommandLine` `3.0.1`                                                         | 原生兼容 AOT/裁剪；提供全局 `-y/--yes`；禁止全局 `--bin` 绕过内核发现；静态补全脚本留待 Post-M5 扩展（不使用 `dotnet-suggest`）                                                                                                      |
| **终端渲染层**   | `Spectre.Console`（仅核心渲染）                                                      | **严禁引入 `Spectre.Console.Cli`**、`AnsiConsole.WriteException()` 与静态 `AnsiConsole.*` 全局调用；所有输出经 `CliOutput` 封装；`CanPrompt => IsInteractive && !Console.IsInputRedirected`；严禁跨阶段嵌套组件                     |
| **配置与序列化** | STJ 源生成                                                                           | 原生 `sing-box` JSON/JSONC 配置完全由用户自行维护，Sheath 仅以 `-c`/`-C` 只读引用，合法性预检统一交由 `SingBoxConfigChecker`（外部 `sing-box check`）；内部清单用 `[JsonSerializable]` + `AllowDuplicateProperties = false`                 |
| **原生互操作**   | **BCL 优先** + Linux `[LibraryImport]` + **M5 按需引入 `Microsoft.Windows.CsWin32`** | M1–M4 先行交付 Linux 全链路（仅用 .NET 10 原生 BCL 与按需手写 Linux `[LibraryImport]`）；M5 接入 Windows 时再引入 `CsWin32`（`<CsWin32RunAsBuildTask>true</CsWin32RunAsBuildTask>` + `NativeMethods.json` `"allowMarshaling": false`）+ `SafeHandle` |
| **测试框架**     | `xunit.v3` + `Microsoft.Testing.Platform`                                            | `tests/Sheath.Tests` 通过 `global.json` 启用 MTP 运行器                                                                                                                                                                              |
| **显式禁用依赖** | —                                                                                    | 禁用 `Microsoft.Extensions.Hosting`、`System.ServiceProcess.ServiceController`（会拖入 `EventLog`）、`Spectre.Console.Cli`、`Mono.Posix`（破坏 NativeAOT）                                                                           |

### 1.1 原生互操作与 BCL 边界表

| 里程碑 | 能力触点                                                | 实现机制                                                       | 边界与说明                                                                                                                                                                                                                                                                                                                                                 |
|:-------|:--------------------------------------------------------|:---------------------------------------------------------------|:-----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| **M1** | Linux `+x` 权限、扁平版本库与配置预检                   | **纯 .NET BCL**                                                | `File.SetUnixFileMode`（`UnixFileMode`）、`HttpClient`、`ProcessRunner`；无 `current` 目录符号链接（由 `manifest.json` 解析 `current_version`）；`SingBoxConfigChecker` 调内核 `sing-box check`                                                                                                                                                            |
| **M2** | 纯前台运行（`run`）                                     | **纯 .NET BCL**                                                | 前台使用 `PosixSignalRegistration.Create`（Windows 预留 `Console.CancelKeyPress`）透传信号与子进程退出码；允许 `sudo sheath run`（通过 `XDG_*` / `getent passwd` / `/etc/passwd` 只读定位调用者内核，未传 `-D` 时自动隔离至 `/tmp/sheath-run-*` 临时目录并在退出时清理）                                                                                   |
| **M3** | Linux 权限与 UID 检测                                   | **BCL 优先**，按需 `[LibraryImport("libc")]`                   | 首选 `Environment.IsPrivilegedProcess`（`geteuid() == 0`）；仅在 `SUDO_UID`/CLI 探测不足时补充手写 `[LibraryImport("libc")]`                                                                                                                                                                                                                               |
| **M3** | `systemd` / SELinux / `journalctl`                      | **`ProcessRunner` + BCL 文件 API**                             | 调用 `systemctl`、`journalctl`、`getenforce`/`restorecon`；不生成 Polkit `.rules`（统一要求 `sudo`），不直接 P/Invoke `libsystemd.so` / `libselinux.so`                                                                                                                                                                                                    |
| **M4** | Linux GitHub Releases 自动化交付                        | **GitHub Actions + Shell 脚本**                                | 双架构（`linux-x64` / `linux-arm64`）NativeAOT `.tar.gz` + `.sha256` + Attestation + 用户目录 `install.sh`                                                                                                                                                                                                                                                 |
| **M5** | Win32 SCM 托管循环与服务控制（`_service` / `service`）  | **`CsWin32`** + `SafeScHandle`                                 | 配合 `[UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]` 实现 `ServiceMain` 与 `HandlerEx`（覆盖 `StartServiceCtrlDispatcherW`、`RegisterServiceCtrlHandlerExW`、`SetServiceStatus`、`OpenSCManagerW`、`CreateServiceW`、`OpenServiceW`、`StartServiceW`、`ControlService`、`QueryServiceStatusEx`、`ChangeServiceConfig2W`、`DeleteService`） |
| **M5** | 子进程独立进程组（`CREATE_NEW_PROCESS_GROUP`）          | **纯 .NET 10 BCL**                                             | 直接使用 .NET 10 新增的 `ProcessStartInfo.CreateNewProcessGroup = true`（`[SupportedOSPlatform("windows")]`）                                                                                                                                                                                                                                              |
| **M5** | Session 0 私有控制台与 `CTRL_BREAK_EVENT`               | **`CsWin32`**                                                  | `AllocConsole`、`FreeConsole`、`SetConsoleCtrlHandler`（`[UnmanagedCallersOnly]`）、`GenerateConsoleCtrlEvent(CTRL_BREAK_EVENT, (uint)process.Id)`                                                                                                                                                                                                         |
| **M5** | Job Object 进程树托管（`KILL_ON_JOB_CLOSE`）            | **`CsWin32`** + `SafeJobHandle` + **BCL `process.SafeHandle`** | `CreateJobObjectW`、`SetInformationJobObject`、`AssignProcessToJobObject(SafeJobHandle, SafeProcessHandle)`（直接传入 `process.SafeHandle`）、`TerminateJobObject`、`CloseHandle`；自定义 `SafeHandle` 需保留公开无参构造函数                                                                                                                              |
| **M5** | 服务状态与日志观测（`service status` / `service logs`） | **`CsWin32` (`QueryServiceStatusEx`) + 纯 BCL 轮转日志文件**   | `_service` 宿主将 `sing-box` 输出重定向至带大小轮转的 `sing-box.log`，`service status` 直接查询 SCM 状态，彻底省去命名管道 IPC 与 ACL/SDDL 复杂度                                                                                                                                                                                                          |
| **M5** | Windows 11 24H2+ 原生 `sudo` 与提权检测                 | **纯 .NET BCL**                                                | `Environment.IsPrivilegedProcess`、`OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100)`、`Microsoft.Win32.Registry` 与 `sudo.exe` 探测                                                                                                                                                                                                                  |

### 1.2 Spectre.Console 组件使用矩阵与非嵌套约束

所有渲染统一封装在 `CliOutput`（分别持有 stdout/stderr 的 `IAnsiConsole` 实例），并通过 `CanPrompt => IsInteractive && !Console.IsInputRedirected` 守卫交互能力。Spectre.Console 的实时/交互组件非线程安全且禁止嵌套，每个命令按以下非嵌套阶段顺序执行：

1. **不确定等待**（`Status` 微调器：API 拉取 / 预检 / 服务就绪探测）— 完全结束后进入下一阶段；
2. **确定性传输**（`Progress` 进度条：下载 / 校验 / 解压）— 完全结束后进入下一阶段；
3. **显式确认**（`ConfirmationPrompt`：高危删除确认）— 完全结束后进入下一阶段；
4. **静态输出**（`Panel` / `Tree` / `Table` / `WriteSuccess` / `WriteWarning`）。

> **交互原则**：取消所有缺参 `SelectionPrompt` 消歧弹窗。缺少必需参数时直接返回退出码 `2` 并提示明确 CLI 用法。

| 组件                     | 适用命令与场景                                                                                                              | 非 TTY / 重定向降级行为                                                |
|:-------------------------|:----------------------------------------------------------------------------------------------------------------------------|:-----------------------------------------------------------------------|
| **`Progress`**           | `core install`（存在 `Content-Length` 时的下载与解压）                                                                      | 降级为纯文本阶段日志行（`Downloading...`、`Verifying SHA-256...`、`Extracting...`） |
| **`Status`**             | `core` API 查询、`service start/stop/restart` 预检与就绪等待（非 `--no-wait`）                                              | 降级为单行静态文本提示（无 ANSI 光标控制序列）                         |
| **`Table`**              | `core list`                                                                                                                 | 使用 `TableBorder.Simple` 或纯文本对齐列（当 `!Capabilities.Ansi` 时不输出颜色转义码） |
| **`Panel` / `Tree`**     | `service status`（摘要 `Panel`；`--verbose` 展示内核 -> 服务锁定 -> 配置的 `Tree`）、配置预检输出汇总 `Panel`               | 降级为缩进式 `key: value` 纯文本行                                     |
| **`ConfirmationPrompt`** | 高危删除确认：`core cleanup`、`service remove`                                                                             | 若指定 `-y/--yes` 则直接执行；否则 `!CanPrompt` 时安全中止并返回退出码 `2` |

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
│   ├── Cli/                    # 命令定义（core / service / run）、全局标志 (-y/--yes)、退出码契约、CliOutput 封装
│   ├── Core/                   # sing-box 扁平版本库（versions/）、下载/校验/裁剪/回退、Tags 解析、SingBoxConfigChecker 预检
│   ├── Orchestration/          # 外部预检编排、前台运行编排
│   ├── Platform/
│   │   ├── Linux/              # 提权运行（M2）；systemd 模板、journalctl 封装、按需 [LibraryImport("libc")]（M3）
│   │   └── Windows/            # (M5 引入) CsWin32 互操作封装（SCM、Job Object、Session 0 控制台）+ 轮转日志文件与 BCL 平台桥接
└── tests/Sheath.Tests/         # xunit.v3 单元测试与 AOT/行为契约验证
```

---

## 3. CLI 命令契约、工作流与退出码

### 3.1 全局约定与核心策略

1. **极简命令树**：顶层仅设 `core`、`service`、`run` 三个入口（及隐藏内部命令 `_service`）；不提供 `sheath init` 交互向导；直接执行 `sheath`（无子命令）时输出精简状态摘要与 `--help` 指引。
2. **全局自动化标志**：所有命令支持 `-y / --yes`（跳过确认提示）；缺少必需参数或非交互终端（`!CanPrompt`）需要确认而未传 `-y` 时，打印明确提示并退出码 `2`。
3. **绝对零侵入配置**：Sheath 不提供内置配置托管或订阅管理；`run` 与 `service install` 必须显式传入 `-c <file>` 或 `-C <dir>`（二者互斥，同时传入或均未传入返回退出码 `2`）。用户配置保持绝对只读零修改，合法性预检统一委托 `SingBoxConfigChecker`（`sing-box check`）。
4. **单内核扁平版本库与服务锁定边界**：
   - 数据目录布局（单内核 `sing-box` 扁平存储，不设 `current` 软链与 `PendingVersion`）：
     - `cores/versions/<version>/`（不可变版本目录，含二进制与只读元信息）
     - `cores/manifest.json`（含 `schema_version = 1`、`current_version`、`previous_version`）
     - `state/`（默认工作目录 `-D`，存放 `cache.db`、Windows 服务轮转日志 `sing-box.log` 等可变运行时文件）
   - 版本校验与切换：`CoreVersion` 执行 SemVer 2.0 比较，`< 1.14` 硬拦截返回 `1`。
     - `sheath core install [version] [--pre] [--mirror <url>|--no-mirror]`：不传 `version` 时拉取最新正式版（`--pre` 允许拉取预发布版），传入 `version` 时安装指定版本；校验 SHA-256 并解压后，原子更新 `manifest.json` 激活。
     - `sheath core use <version> | --previous | --system`：切换 `current_version`、回切 `previous_version`，或在 `settings.json` 切换 `prefer_system_core = true`（仅 `core use` 改变 `prefer_system_core`）。
   - 自动裁剪与显式清理：`install` 激活后依据 `settings.json` 中 `max_keep_versions`（默认 `5`，`>= 0`）自动保留最近版本（强制保护 `Current`、`Previous`；Windows 上被占用的历史版本目录跳过并告警）。`core cleanup [--dry-run]` 显式清理除 `Current` 外的所有历史版本（包含 `Previous`，需确认或 `-y`）。
   - **用户态 vs 系统服务锁定边界**：系统服务在 `service install` 时由管理员将当前活动内核复制锁定至受保护目录并写入 `service-manifest.json`，同时将配置校验并只读复制镜像至 `/etc/sheath/config/`。`service start` / `restart` 始终运行已锁定的服务副本与镜像配置；当 `core install` / `core use` / `service status` 检测到用户态活动内核与服务锁定副本 SHA-256 不一致时，输出漂移告警并引导管理员重跑 `service install` 覆盖更新。
5. **Token、代理与镜像安全**：本地配置文件不落盘任何敏感凭证——GitHub API Token 仅从环境变量 `GITHUB_TOKEN` / `GH_TOKEN` 读取并仅发送至 `api.github.com`；网络请求全权依赖 .NET BCL 自动检测系统代理及标准环境变量（`HTTP_PROXY` / `HTTPS_PROXY` / `ALL_PROXY` / `NO_PROXY`）；下载镜像按 **`--mirror <url>` > `settings.json`（`github_mirror_url`）** 两层优先级生效（支持 `--no-mirror` 单次直连绕过持久配置），且仅重写 `github.com` 资源下载链接。

### 3.2 轻量命令树与退出码矩阵

```text
sheath
├── core
│   ├── install [version] [--pre] [--mirror <url> | --no-mirror]
│   ├── list
│   ├── use <version | --previous | --system>
│   └── cleanup [--dry-run] [-y]
│
├── service
│   ├── install (-c <file> | -C <dir>) [-D <dir>] [--no-enable]
│   ├── remove [-y]
│   ├── start [--no-wait] [--timeout <sec>]
│   ├── stop [--no-wait] [--timeout <sec>] [--force]
│   ├── restart [--no-wait] [--timeout <sec>]
│   ├── status [--verbose]
│   └── logs [-f] [-n <lines>]
│
└── run (-c <file> | -C <dir>) [-D <dir>]
```

| 命令与语法                                                                                              |        里程碑         | 核心职责与关键行为约束                                                                                                                                                              | 主要退出码                        |
|:--------------------------------------------------------------------------------------------------------|:---------------------:|:------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|:----------------------------------|
| `sheath core install [version] [--pre] [--mirror <url>\|--no-mirror]`                                   |          M1           | 从 GitHub Releases 拉取指定版本或最新正式版（`--pre` 含预发布版），校验 `>= 1.14`、SHA-256 与编译 `Tags`，流式解压并原子更新 `manifest.json` 激活，随后按 `max_keep_versions` 自动裁剪保留 5 版 | `0`, `1`, `2`                     |
| `sheath core list`                                                                                      |          M1           | 以 `Table` 展示已安装版本、`Current`/`Previous` 标记与系统内核回退状态                                                                                                            | `0`                               |
| `sheath core use <version \| --previous \| --system>`                                                   |          M1           | 切换活动版本、回切上一版本或切换系统 `PATH` 内核偏好（`prefer_system_core`）；缺参直接报错退出 `2`                                                                                  | `0`, `1`, `2`                     |
| `sheath core cleanup [--dry-run]`                                                                       |          M1           | 清理除 `Current` 外的全部历史版本（含 `Previous`）；遇占用目录跳过告警；需确认或 `-y`                                                                                               | `0`, `1`, `2`                     |
| `sheath run (-c <file>\|-C <dir>) [-D <dir>]`                                                           |          M2           | 纯前台运行 `sing-box run`（透传信号、stdio 与退出码）；支持直接 `sudo sheath run`（只读定位原用户内核并在未传 `-D` 时隔离至临时工作目录）                                        | `1..4`（启动前）；前台透传子进程退出码 |
| `sheath service install (-c <file>\|-C <dir>) [-D <dir>] [--no-enable]`          | M3 (Linux) / M5 (Win) | 幂等部署或覆盖更新系统服务（默认开启开机自启，传 `--no-enable` 跳过）；校验配置并将配置只读复制镜像至 `/etc/sheath/config/`；强制显式提权并复制锁定内核/宿主 | `0`, `1`, `2`, `3`, `4`           |
| `sheath service remove [-y]`                                                          | M3 (Linux) / M5 (Win) | 停止并卸载已安装服务、`/etc/sheath/config/` 镜像与锁定内核副本；需确认或 `-y`                                                                                      | `0`, `1`, `2`, `4`, `5`           |
| `sheath service <start\|stop\|restart> [--no-wait] [--timeout <sec>] [--force]` | M3 (Linux) / M5 (Win) | 控制已安装服务；`start`/`restart` 对已绑定配置预检先行（失败返回 `3` 且原进程不受影响），随后异步就绪/停止探针（崩溃/失败时附带 `journalctl` 尾部日志）；统一要求提权 | `0`, `1`, `2`, `3`, `4`, `5`, `6` |
| `sheath service status [--verbose]`                                              | M3 (Linux) / M5 (Win) | 查询服务存活、PID/状态、重启次数（`NRestarts`）、运行时长、活动内核版本/服务锁定漂移、绑定配置（`Panel` / `--verbose` `Tree`）                                | `0`, `2`, `5`                     |
| `sheath service logs [-f] [-n <lines>]`                                          | M3 (Linux) / M5 (Win) | 读取与跟踪服务日志（Linux 对接 `journalctl`，Windows 读取 `state/sing-box.log` 轮转日志）                                                                         | `0`, `2`, `4`, `5`                |
| `sheath _service --manifest <path>`                                                                     |          M5           | **隐藏内部命令**：Windows SCM 托管宿主入口，不面向用户直接调用                                                                                                                      | Win32 服务退出码                  |

- **退出码契约**：
  - `0` 成功；
  - `1` 通用/网络/完整性错误（含下载失败、SHA-256 校验失败、内核 `< 1.14`）；
  - `2` 参数或交互缺失错误（互斥标志 `-c` + `-C`、缺少必需参数、非 TTY 无法确认或未传 `-y`）；
  - `3` 配置预检失败（`sing-box check` 失败；`service install`/`start`/`restart` 拦截并返回 `3`）；
  - `4` 权限不足（未提权执行系统服务管理操作、非 TTY 下内核因权限不足退出、SELinux 拒绝或受保护目录越权）；
  - `5` 服务未安装或未运行；
  - `6` 启动、停止或重启超时。

### 3.3 典型端到端场景工作流

1. **首次安装与前台调试**
   ```text
   sheath core install [--mirror https://mirror.example/]   # 拉取最新正式版 (>= 1.14)，校验 SHA-256 并激活
   sheath run -c ./config.json                              # 前台运行调试（需要 TUN/特权端口时直接 sudo sheath run -c ./config.json）
   ```
2. **系统级服务部署与配置更新（客户端与服务端通用）**
   ```text
   sudo sheath service install -c /etc/sing-box/config.json   # 管理员锁定内核并将配置只读镜像至 /etc/sheath/config/
   sudo sheath service start                                  # 预检 -> 拉起 -> 异步就绪探针
   # 修改原配置后同步镜像并重启：
   sudo sheath service install -c /etc/sing-box/config.json   # 重新校验并更新 /etc/sheath/config/ 镜像
   sudo sheath service restart                                # 预检并重启生效（失败返回 3 且原进程不受影响）
   ```
3. **日常内核升级与服务更新**
   ```text
   sheath core install                                                       # 拉取最新正式版并原子更新 manifest.json 激活；若系统服务已锁定则提示漂移
   sudo sheath service install -c /etc/sing-box/config.json                  # 幂等覆盖更新已锁定的服务内核副本
   sudo sheath service restart                                               # 预检并重启生效
   ```

---

## 4. 分阶段开发里程碑

### **M1：工程骨架、设置管理与扁平内核管理（已完成待瘦身）**
- **交付范围**：
  1. `.NET 10 + NativeAOT` 工程（`TrimMode=full`、`TreatWarningsAsErrors=true`、`[assembly: DisableRuntimeMarshalling]`）、`tests/Sheath.Tests`（`xunit.v3` + MTP）与 `System.CommandLine 3.0.1` 根命令树（接入 `-y/--yes` 与 `CliOutput.CanPrompt`）。
  2. 精简 `SettingsStore`（不设独立 `config` / `mirror` 子命令）：在 `settings.json` 中使用带 `schema_version = 1` 的扁平结构，读取 `github_mirror_url`、`prefer_system_core` 与 `max_keep_versions`（默认 `5`，`>= 0`；零敏感凭证落盘），配合 `--mirror <url>` > `settings.json` 两层镜像优先级及 `--no-mirror`；GitHub Token 仅从环境变量 `GITHUB_TOKEN` / `GH_TOKEN` 读取并仅向 `api.github.com` 附带鉴权头；网络由 .NET BCL 自动检测系统代理及标准环境变量。
  3. 扁平内核管理 `sheath core <install|list|use|cleanup>` 与轻量 `SingBoxConfigChecker`（`sing-box check`）：
     - 目录结构扁平为 `cores/versions/<ver>/` 与 `cores/manifest.json`（含 `schema_version = 1`、`current_version`、`previous_version`），移除 `current` 软链、`PendingVersion`、`stable`/`unstable` 独立目录、`upgrade`/`downgrade`/`verify` 子命令以及整个 `profile` 子系统。
     - `GitHubReleaseClient` 支持 Releases 列表分页、`--pre` 预发布过滤、`assets[].digest`/正文 SHA-256 校验、流式解压（`ZipArchive` / `GZipStream` + `TarReader`）、自动系统代理与两层镜像优先级。
     - `CoreLocator`（支持 `prefer_system_core` 旁路、活动版本 > `PATH` > 平台默认路径）与 `CoreInspector`（完整 SemVer 2.0 比较、`>= 1.14` 硬拦截、编译 `Tags` 解析与 SHA-256 指纹）。
- **M1 验收门禁（DoD）**：
  - `dotnet test`（`xunit.v3`）全部通过。
  - 在 Linux（`linux-x64`）下执行 `dotnet publish -c Release`（`TrimMode=full` + `TreatWarningsAsErrors=true`）零警告通过，产物不依赖 `.NET` 运行时与 `libicu`。

### **M2：纯前台运行（已完成）**
- **交付范围**：
  1. 实现 `sheath run (-c <file>|-C <dir>) [-D <dir>]`：
     - 校验活动内核完整性与配置参数互斥，普通用户默认工作目录 `-D` 指向 `state/`。
     - **提权边界与只读解析（Linux）**：
       - **`SUDO_UID` / `DOAS_USER` 命令级拦截**：`sheath core` 检测到 `SUDO_UID` / `DOAS_USER` 时直接拦截返回退出码 `4`（纯 `root` 放行）；`sheath run` 与 `sheath service` 允许 `sudo` 执行。
       - **`sudo` 下只读定位调用者内核（零 P/Invoke）**：`sudo sheath run`（及 `sudo sheath service install`）按 `XDG_DATA_HOME`/`XDG_CONFIG_HOME` → `getent passwd` → `/etc/passwd` 只读解析原用户 `cores/` 与 `settings.json`（绝不写回原用户目录），未找到时回退系统 `PATH` 内核。
       - **`sudo` 下工作目录隔离**：未显式传入 `-D` 时将工作目录指向 `/tmp/sheath-run-<guid>` 并在退出时清理，避免在用户 `state/` 留下 root 属主文件。
     - **纯前台透传**：直接派生前台 `sing-box run`（不接管 TTY stdio，不调用 `setpriv`），通过 `PosixSignalRegistration`（Windows 预留 `Console.CancelKeyPress`）透传信号与子进程退出码。
- **M2 验收门禁（DoD）**：
  - `dotnet publish -c Release`（`TrimMode=full` + `TreatWarningsAsErrors=true`）零裁剪/AOT 警告。
  - 前台 `sheath run` 与 `sudo sheath run` 均可正常捕获信号优雅退出，且无权限污染。

### **M3：Linux / Fedora 原生系统服务（兼顾客户端与服务端）**
- **交付范围**：
  1. 实现 `sheath service <install|remove>`（管理操作要求 `Environment.IsPrivilegedProcess`；`install` 幂等覆盖更新且默认开启自启，`--no-enable` 跳过）：
      - 管理员将已校验内核复制锁定至受保护路径（`/usr/local/libexec/sheath/sing-box`，`bin_t`），将配置只读复制镜像至
        `/etc/sheath/config/`（`0755` 目录 / `0644` 文件，绝不修改用户原始 JSON/JSONC 内容），写入系统级
        `/usr/local/lib/sheath/service-manifest.json`（`schema_version = 1`），生成 `/etc/systemd/system/sheath.service`
        （对齐官方 `sing-box.service`：以 `root` + `StateDirectory=sheath` 默认 `-D /var/lib/sheath`，用户显式传 `-D`
        时尊重并校验可写性 + Capabilities：`CAP_NET_ADMIN`、`CAP_NET_RAW`、`CAP_NET_BIND_SERVICE`、`CAP_SYS_PTRACE`、
        `CAP_DAC_READ_SEARCH`），校验 SELinux 上下文（拦截 Enforcing 下非 `bin_t` 路径）；`remove` 同步清理
        `/etc/sheath/config/`。
  2. 通过 `ProcessRunner` + BCL 交付 `service <start|stop|restart|status|logs>`（`start`/`stop`/`restart` 要求提权，`status`/`logs` 只读查询允许普通用户或 `sudo`；`start`/`restart` 对已绑定配置预检先行 + `journald` 异步就绪探针，崩溃或失败时附带最近 `journalctl` 日志；`status` 展示 `NRestarts` 重启计数并检测服务内核 SHA-256 漂移；不生成 Polkit `.rules`，不直接 P/Invoke `libsystemd.so` / `libselinux.so`）。
- **M3 验收门禁（DoD）**：
  - 在 Fedora（SELinux Enforcing）环境中，可同时稳定运行客户端（`1.14+` TUN + `auto_redirect`）与服务端（`< 1024` 端口 + 本地证书/ACME）且无 AVC 拒绝日志。
  - 构造坏配置执行 `sheath service restart` 时预检拦截返回退出码 `3`，原运行中内核保持不受影响。

### **M4：Linux GitHub Releases 自动化交付**
- **交付范围**：
  1. 配置 GitHub Actions Linux 双架构原生构建矩阵：`ubuntu-24.04`（`linux-x64`）、`ubuntu-24.04-arm`（`linux-arm64`）。
  2. 自动打包 `.tar.gz` 至 GitHub Releases，附带 `.sha256` 校验文件与 Release Attestation 构建溯源证明。
  3. 提供轻量的 Linux 安装与卸载脚本（`install.sh` 默认安装至 `/usr/local/bin`，`uninstall.sh` 先卸载服务再删除二进制）；不实现内置 `self update` / `self uninstall`。
- **M4 验收门禁（DoD）**：
  - GitHub Actions Linux 双架构 NativeAOT 构建、`dotnet test` 与 Release Attestation 全部通过；通过 `install.sh` 部署后可完整跑通 `core`、`run` 与 `service` 链路。

### **M5：Windows 全量支持、Session 0 治理与四端交付**
- **交付范围**：
  1. **引入 `Microsoft.Windows.CsWin32`**：在 `Sheath.csproj` 启用 `CsWin32RunAsBuildTask=true` 与 `NativeMethods.json` `"allowMarshaling": false`。
  2. 通过 `CsWin32` 实现 Win32 SCM 托管循环（隐藏内部命令 `sheath _service --manifest <path>`），`service install/remove` 由管理员复制锁定内核与托管宿主至 `%ProgramData%\sheath\`（管理员独占可写，默认启用自启）；完善 `CoreStore` 裁剪跳过被锁旧版本目录逻辑。
  3. 实现 Session 0 私有控制台（`CsWin32`：`AllocConsole` + `FreeConsole` + `SetConsoleCtrlHandler` + `GenerateConsoleCtrlEvent`）+ .NET 10 BCL `ProcessStartInfo.CreateNewProcessGroup = true` + `CsWin32` Job Object（`CreateJobObjectW` / `SetInformationJobObject` `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` / `AssignProcessToJobObject(..., process.SafeHandle)` / `TerminateJobObject`）+ `CTRL_BREAK_EVENT` 优雅退出。
  4. 通过 `CsWin32`（`QueryServiceStatusEx`）+ 纯 BCL 大小轮转日志文件（`state/sing-box.log`）打通 `service <start|stop|restart|status|logs>`（不使用命名管道 IPC 与内存环形缓冲）。
  5. 适配 Windows 11 24H2+ 原生 `sudo` 探测（`OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100)` + `Registry`），提供 PowerShell 安装脚本，并将 `windows-2025`（`win-x64`）和 `windows-11-arm`（`win-arm64`）并入 GitHub Actions 四架构交付矩阵（`.zip` + `.sha256` + Attestation）。
- **M5 验收门禁（DoD）**：
  - 在**真实注册的 Windows Service（Session 0）**下实测 `sheath service stop`：Wintun 网卡与路由在宽限期内正常回收，未触发强杀；强杀托管进程时 Job Object 自动回收子进程无残留；低权账号无法改写清单或托管二进制；四架构 CI 发布矩阵全绿。

---

## 5. 未来演进规划（Post-M5）

- 基于 `System.CommandLine` `RootCommand` 遍历生成静态 Shell 补全脚本（不使用 `dotnet-suggest`）。
- 分发渠道扩展：Fedora COPR RPM 与 Windows Winget / Scoop 打包发布。
- 如未来确需支持多内核（`mihomo` / `xray`）或 `self update`，届时再按需设计迁移与抽象，不在 M1–M5 提前背负复杂度。
