# Sheath 开发路线图

> **定位**：极薄的 `sing-box`（1.14+）跨平台管理外鞘（CLI + 原生服务托管）。专注内核下载校验、零侵入配置预检（`-c` / `-C`）、前台调试运行与 OS 原生服务生命周期管理；不托管配置文件，不重造进程管理器，不引入多内核运行时抽象。

---

## 1. 技术栈基线（已针对 2026-12 生态核查校准）

| 层级             | 选型                                                                                | 关键约束与说明                                                                                                                                                                                                                                                                  |
|:-----------------|:------------------------------------------------------------------------------------|:--------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| **CLI 主程序**   | `.NET 10 LTS` (`net10.0`, C# 14) + **NativeAOT**                                    | 开启 `PublishAot=true`、`TrimMode=full`、`EnableAotAnalyzer=true`、`EnableTrimAnalyzer=true`、`InvariantGlobalization=true`（无 `libicu` 依赖）、`TreatWarningsAsErrors=true`、`AllowUnsafeBlocks=true` 与 `[assembly: DisableRuntimeMarshalling]`                              |
| **Win 服务宿主** | **Zig `0.17.1`**（`ReleaseSafe` + 零外部依赖 + 手写最小 `win32.zig`）               | M5 引入的独立极薄宿主 `sheath-host.exe`（位于 `src/Sheath.WindowsHost/`）；锁定 Zig `0.17.1` 工具链，使用标准库 `std.json` 与手写最小 `win32.zig`（仅声明所需 ~15 个 Win32 API 与结构体，零第三方包与 Windows SDK 依赖），以 `-Doptimize=ReleaseSafe` 静态编译（零 VC++ Redist 依赖），由 `Sheath.csproj` 条件 MSBuild Target 自动联动 `zig build`（传入目标架构与 `-Dversion=$(Version)`）并拷贝至输出/发布目录 |
| **CLI 解析层**   | `System.CommandLine` `3.0.1`                                                        | 原生兼容 AOT/裁剪；提供全局 `-y/--yes`；禁止全局 `--bin` 绕过内核发现；静态补全脚本留待 Post-M5 扩展（不使用 `dotnet-suggest`）                                                                                                                                                 |
| **终端渲染层**   | `Spectre.Console`（仅核心渲染）                                                     | **严禁引入 `Spectre.Console.Cli`**、`AnsiConsole.WriteException()` 与静态 `AnsiConsole.*` 全局调用；所有输出经 `CliOutput` 封装；`CanPrompt => IsInteractive && !Console.IsInputRedirected`；严禁跨阶段嵌套组件                                                                 |
| **配置与序列化** | STJ 源生成                                                                          | 原生 `sing-box` JSON/JSONC 配置完全由用户自行维护，Sheath 仅以 `-c`/`-C` 只读引用，合法性预检统一交由 `SingBoxConfigChecker`（外部 `sing-box check`）；内部清单用 `[JsonSerializable]` + `AllowDuplicateProperties = false`                                                     |
| **原生互操作**   | **BCL 优先** + Linux `[LibraryImport]` + M5 `Microsoft.Windows.CsWin32`（仅控制面） | Linux 全链路仅用 .NET 10 BCL + `ProcessRunner`；M5 Windows 控制面引入 `CsWin32`（`CsWin32RunAsBuildTask=true` + `"allowMarshaling": false`）+ `SafeScHandle` 封装 SCM 操作；Session 0 托管循环与 Job Object 下沉至 Zig `sheath-host.exe`                                       |
| **测试框架**     | `xunit.v3` + `Microsoft.Testing.Platform`                                           | `tests/Sheath.Tests` 通过 `global.json` 启用 MTP 运行器                                                                                                                                                                                                                         |
| **显式禁用依赖** | —                                                                                   | 禁用 `Microsoft.Extensions.Hosting`、`System.ServiceProcess.ServiceController`（会拖入 `EventLog`）、`Spectre.Console.Cli`、`Mono.Posix`（破坏 NativeAOT）                                                                                                                      |

### 1.1 原生互操作与 BCL 边界表

| 里程碑 | 能力触点                                                                 | 实现机制                                                   | 边界与说明                                                                                                                                                                                                                                                                                                             |
|:-------|:-------------------------------------------------------------------------|:-----------------------------------------------------------|:-----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| **M1** | Linux `+x` 权限、扁平版本库与配置预检                                    | **纯 .NET BCL**                                            | `File.SetUnixFileMode`（`UnixFileMode`）、`HttpClient`、`ProcessRunner`；无 `current` 目录符号链接（由 `manifest.json` 解析 `current_version`）；`SingBoxConfigChecker` 调内核 `sing-box check`                                                                                                                        |
| **M2** | 纯前台运行（`run`）                                                      | **纯 .NET BCL**                                            | 前台使用 `PosixSignalRegistration.Create`（Windows 使用 `Console.CancelKeyPress` 设 `e.Cancel = true`，不设 `CreateNewProcessGroup = true` 以自然透传 `CTRL_C_EVENT` 优雅关闭 TUN，二次 `Ctrl+C` 回退 `Kill(entireProcessTree: true)`）透传信号与子进程退出码；Linux 支持 `sudo sheath run`（只读定位调用者内核并隔离临时 `-D`）；Windows 需 TUN 时由用户在管理员终端或原生 `sudo` 下运行 |
| **M3** | Linux 权限与 UID 检测                                                    | **BCL 优先**，按需 `[LibraryImport("libc")]`               | 首选 `Environment.IsPrivilegedProcess`（`geteuid() == 0`）；仅在 `SUDO_UID`/CLI 探测不足时补充手写 `[LibraryImport("libc")]`                                                                                                                                                                                           |
| **M3** | `systemd` / SELinux / `journalctl`                                       | **`ProcessRunner` + BCL 文件 API**                         | 调用 `systemctl`、`journalctl`、`getenforce`/`restorecon`；不生成 Polkit `.rules`（统一要求 `sudo`），不直接 P/Invoke `libsystemd.so` / `libselinux.so`                                                                                                                                                                |
| **M4** | Linux GitHub Releases 自动化交付                                         | **GitHub Actions + Shell 脚本**                            | 双架构（`linux-x64` / `linux-arm64`）NativeAOT `.tar.gz` + `.sha256` + Attestation + `install.sh` / `uninstall.sh`                                                                                                                                                                                                     |
| **M5** | Windows 11 24H2+ 原生 `sudo` 探测与提权提示                              | **纯 .NET BCL**                                            | `Environment.IsPrivilegedProcess`、`OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100)` + 只读查询 `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Sudo\Enabled`；仅在退出码 `4` 提示中给出精准引导，不内置修改系统开关的命令                                                                                       |
| **M5** | Windows 服务控制面（`service install/remove/start/stop/restart/status`） | **C# `CsWin32`** + `SafeScHandle`                          | `OpenSCManagerW`、`CreateServiceW`、`ChangeServiceConfigW`、`ChangeServiceConfig2W`、`OpenServiceW`、`StartServiceW`、`ControlService`（含自定义控制码 `128` 触发强制停机）、`QueryServiceStatusEx`、`QueryServiceConfigW`、`DeleteService`；不涉及 `ServiceMain` 回调                                                 |
| **M5** | `%ProgramData%\sheath\` 权限加固                                         | **BCL `DirectorySecurity` 或 `icacls.exe`（标准 SID）**    | 显式收紧 `bin\`、`config\` 与清单目录 DACL（仅 `SYSTEM` 与 `Administrators` 可写，普通用户只读）；优先验证 BCL ACL 在 NativeAOT 下零裁剪警告，否则通过 `ProcessRunner` 调 `icacls.exe` 搭配语言无关 SID（`*S-1-5-18`、`*S-1-5-32-544`、`*S-1-5-32-545`）                                                               |
| **M5** | Win32 SCM 宿主、Session 0 控制台、Job Object 与轮转日志                  | **Zig 独立宿主 `sheath-host.exe`（手写最小 `win32.zig`）** | 实现 `StartServiceCtrlDispatcherW`、`RegisterServiceCtrlHandlerExW`、`SetServiceStatus`、`AllocConsole`/`FreeConsole`、`SetConsoleCtrlHandler`、`GenerateConsoleCtrlEvent(CTRL_BREAK_EVENT)`、`CreateJobObjectW`（`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`）、`CreateProcessW`（`CREATE_NEW_PROCESS_GROUP`）与大小轮转日志 |
| **M5** | Windows 服务日志读取（`service logs [-f] [-n]`）                         | **纯 .NET BCL**                                            | 以 `FileShare.ReadWrite \| FileShare.Delete` 只读读取 `%ProgramData%\sheath\state\sing-box.log`，支持倒序尾行与 `-f` 轮转感知追踪；彻底省去命名管道 IPC 与内存环形缓冲                                                                                                                                                 |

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
├── global.json                      # 启用 Microsoft.Testing.Platform 测试运行器
├── scripts/
│   ├── install.sh / uninstall.sh    # (M4) Linux 安装与卸载脚本
│   └── install.ps1 / uninstall.ps1  # (M5c) Windows PowerShell 安装与卸载脚本
├── src/
│   ├── Sheath/
│   │   ├── Sheath.csproj            # NativeAOT、TrimMode=full、TreatWarningsAsErrors（M5b 引入 CsWin32 与 Zig 构建联动 Target）
│   │   ├── NativeMethods.txt        # (M5b) CsWin32 按需生成的 Windows SCM 控制面 API 白名单
│   │   ├── NativeMethods.json       # (M5b) { "allowMarshaling": false }，兼容 DisableRuntimeMarshalling
│   │   ├── Program.cs               # [assembly: DisableRuntimeMarshalling]、System.CommandLine 根命令装配
│   │   ├── Cli/                     # 命令定义（core / service / run）、全局标志 (-y/--yes)、退出码契约、CliOutput 封装
│   │   ├── Core/                    # sing-box 扁平版本库（versions/）、下载/校验/裁剪/回退、Tags 解析、SingBoxConfigChecker 预检
│   │   ├── Orchestration/           # 内核管理、前台运行、服务管理编排
│   │   └── Platform/
│   │       ├── Linux/               # 提权运行（M2）；systemd 模板、journalctl 封装（M3）
│   │       └── Windows/             # (M5a/M5b) 前台运行、Win11 sudo 探测、CsWin32 SCM 控制面与轮转日志读取
│   └── Sheath.WindowsHost/          # (M5b) Zig 0.17.1 独立 Windows 服务宿主（sheath-host.exe）
│       ├── build.zig                # ReleaseSafe 静态构建（支持 x86_64/aarch64-windows、-Dversion 注入与 zig build test）
│       └── src/
│           ├── main.zig             # --manifest / --version 参数解析与 StartServiceCtrlDispatcherW 入口
│           ├── win32.zig            # 零依赖手写最小 Win32 API 声明（SCM、Job Object、Console、Process）
│           ├── manifest.zig         # 基于 std.json 的 service-manifest.json 只读解析与 schema 校验
│           ├── service_host.zig     # SCM 状态机、Session 0 私有控制台、Job Object、CTRL_BREAK_EVENT / 强杀停机
│           └── log_rotator.zig      # stdout/stderr 管道读取与 sing-box.log 大小轮转
└── tests/Sheath.Tests/              # xunit.v3 单元测试与 AOT/行为契约验证
```

---

## 3. CLI 命令契约、工作流与退出码

### 3.1 全局约定与核心策略

1. **极简命令树**：顶层仅设 `core`、`service`、`run` 三个入口（无隐藏内部子命令，Windows 后台托管由独立二进制
   `sheath-host.exe` 承担）；不提供 `sheath init` 交互向导；直接执行 `sheath`（无子命令）时输出精简状态摘要与 `--help` 指引。
2. **全局自动化标志**：所有命令支持 `-y / --yes`（跳过确认提示）；缺少必需参数或非交互终端（`!CanPrompt`）需要确认而未传 `-y` 时，打印明确提示并退出码 `2`。
3. **绝对零侵入配置**：Sheath 不提供内置配置托管或订阅管理；`run` 与 `service install` 必须显式传入 `-c <file>` 或 `-C <dir>`（二者互斥，同时传入或均未传入返回退出码 `2`）。用户配置保持绝对只读零修改，合法性预检统一委托 `SingBoxConfigChecker`（`sing-box check`）。
4. **单内核扁平版本库与服务锁定边界**：
    - 用户态数据目录布局（单内核 `sing-box` 扁平存储，不设 `current` 软链与 `PendingVersion`）：
     - `cores/versions/<version>/`（不可变版本目录，含二进制与只读元信息）
     - `cores/manifest.json`（含 `schema_version = 1`、`current_version`、`previous_version`）
     - `state/`（普通用户前台默认工作目录 `-D`，存放 `cache.db` 等可变运行时文件）
   - 版本校验与切换：`CoreVersion` 执行 SemVer 2.0 比较，`< 1.14` 硬拦截返回 `1`。
     - `sheath core install [version] [--pre] [--mirror <url>|--no-mirror]`：不传 `version` 时拉取最新正式版（`--pre` 允许拉取预发布版），传入 `version` 时安装指定版本；校验 SHA-256 并解压后，原子更新 `manifest.json` 激活。
     - `sheath core use <version> | --previous | --system`：切换 `current_version`、回切 `previous_version`，或在 `settings.json` 切换 `prefer_system_core = true`（仅 `core use` 改变 `prefer_system_core`）。
   - 自动裁剪与显式清理：`install` 激活后依据 `settings.json` 中 `max_keep_versions`（默认 `5`，`>= 0`）自动保留最近版本（强制保护 `Current`、`Previous`；Windows 上被占用的历史版本目录跳过并告警）。`core cleanup [--dry-run]` 显式清理除 `Current` 外的所有历史版本（包含 `Previous`，需确认或 `-y`）。
    - **用户态 vs 系统服务锁定边界**：系统服务在 `service install` 时由管理员将当前活动内核（及 Windows 下的
      `sheath-host.exe`）复制锁定至受保护目录并写入 `service-manifest.json`，同时将配置校验并只读复制镜像至系统配置目录。
      `service start` / `restart` 始终运行已锁定的服务副本与镜像配置；当 `core install` / `core use` / `service status`
      检测到用户态活动内核与服务锁定副本 SHA-256 不一致时，输出漂移告警并引导管理员重跑 `service install` 覆盖更新。
5. **跨平台系统服务目录对照表**：

| 逻辑用途           | Linux（Fedora / systemd）                     | Windows（SCM + `sheath-host.exe`）                                | 权限边界                              |
|:-------------------|:----------------------------------------------|:------------------------------------------------------------------|:--------------------------------------|
| 锁定二进制目录     | `/usr/local/libexec/sheath/`（`sing-box`）    | `%ProgramData%\sheath\bin\`（`sing-box.exe` + `sheath-host.exe`） | 仅管理员 / `root` / `SYSTEM` 可写，普通用户只读 |
| 服务清单路径       | `/usr/local/lib/sheath/service-manifest.json` | `%ProgramData%\sheath\service-manifest.json`                      | 仅管理员 / `root` / `SYSTEM` 可写，普通用户只读 |
| 只读配置镜像目录   | `/etc/sheath/config/`                         | `%ProgramData%\sheath\config\`                                    | 仅管理员 / `root` / `SYSTEM` 可写，普通用户只读 |
| 默认运行态目录     | `/var/lib/sheath/`                            | `%ProgramData%\sheath\state\`                                     | 服务进程可写（卸载时保留）            |
| 服务日志来源       | `journald`（`journalctl -u sheath`）          | `%ProgramData%\sheath\state\sing-box.log`（及 `.1` 轮转备份）     | 普通用户只读                          |

6. **Token、代理与镜像安全**：本地配置文件不落盘任何敏感凭证——GitHub API Token 仅从环境变量 `GITHUB_TOKEN` / `GH_TOKEN`
   读取并仅发送至 `api.github.com`；网络请求全权依赖 .NET BCL 自动检测系统代理及标准环境变量（`HTTP_PROXY` /
   `HTTPS_PROXY` / `ALL_PROXY` / `NO_PROXY`）；下载镜像按 **`--mirror <url>` > `settings.json`（`github_mirror_url`）**
   两层优先级生效（支持 `--no-mirror` 单次直连绕过持久配置），且仅重写 `github.com` 资源下载链接。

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

| 命令与语法                                                                      |         里程碑         | 核心职责与关键行为约束                                                                                                                                                                                                 | 主要退出码                             |
|:--------------------------------------------------------------------------------|:----------------------:|:-----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|:---------------------------------------|
| `sheath core install [version] [--pre] [--mirror <url>\|--no-mirror]`           |           M1           | 从 GitHub Releases 拉取指定版本或最新正式版（`--pre` 含预发布版），校验 `>= 1.14`、SHA-256 与编译 `Tags`，流式解压并原子更新 `manifest.json` 激活，随后按 `max_keep_versions` 自动裁剪保留 5 版                        | `0`, `1`, `2`                          |
| `sheath core list`                                                              |           M1           | 以 `Table` 展示已安装版本、`Current`/`Previous` 标记与系统内核回退状态                                                                                                                                                 | `0`                                    |
| `sheath core use <version \| --previous \| --system>`                           |           M1           | 切换活动版本、回切上一版本或切换系统 `PATH` 内核偏好（`prefer_system_core`）；缺参直接报错退出 `2`                                                                                                                     | `0`, `1`, `2`                          |
| `sheath core cleanup [--dry-run]`                                               |           M1           | 清理除 `Current` 外的全部历史版本（含 `Previous`）；遇占用目录跳过告警；需确认或 `-y`                                                                                                                                  | `0`, `1`, `2`                          |
| `sheath run (-c <file>\|-C <dir>) [-D <dir>]`                                   | M2 (Linux) / M5a (Win) | 纯前台运行 `sing-box run`（透传信号、stdio 与退出码）；Linux 支持直接 `sudo sheath run`；Windows 需要 TUN/进程分流时在管理员终端或 Win11 原生 `sudo` 下运行                                                            | `1..4`（启动前）；前台透传子进程退出码 |
| `sheath service install (-c <file>\|-C <dir>) [-D <dir>] [--no-enable]`         | M3 (Linux) / M5b (Win) | 幂等部署或覆盖更新系统服务（默认开启开机自启，传 `--no-enable` 跳过）；校验配置并将配置只读镜像至系统配置目录；强制显式提权并复制锁定内核（Windows 运行中时先停再换，替换后保持停止并提示 `service start`）            | `0`, `1`, `2`, `3`, `4`                |
| `sheath service remove [-y]`                                                    | M3 (Linux) / M5b (Win) | 停止并卸载已安装服务、镜像配置与锁定副本（含 Windows `sheath-host.exe`）；需确认或 `-y`                                                                                                                                | `0`, `1`, `2`, `4`, `5`                |
| `sheath service <start\|stop\|restart> [--no-wait] [--timeout <sec>] [--force]` | M3 (Linux) / M5b (Win) | 控制已安装服务；`start`/`restart` 对已绑定配置预检先行（失败返回 `3` 且原进程不受影响），随后异步就绪/停止探针；Windows `--force` 先发控制码 `128` 触发 `TerminateJobObject`，超时未退再 `Kill` 宿主；统一要求显式提权 | `0`, `1`, `2`, `3`, `4`, `5`, `6`      |
| `sheath service status [--verbose]`                                             | M3 (Linux) / M5b (Win) | 查询服务存活、PID/状态、运行时长、活动内核版本/服务锁定漂移、绑定配置（`Panel` / `--verbose` `Tree`）；Linux 额外展示 `NRestarts`，Windows 不伪造重启计数                                                              | `0`, `2`, `5`                          |
| `sheath service logs [-f] [-n <lines>]`                                         | M3 (Linux) / M5b (Win) | 读取与跟踪服务日志（Linux 对接 `journalctl`，Windows 读取 `%ProgramData%\sheath\state\sing-box.log` 轮转日志）；普通用户只读免提权                                                                                     | `0`, `2`, `4`, `5`                     |

- **退出码契约**：
  - `0` 成功；
  - `1` 通用/网络/完整性错误（含下载失败、SHA-256 校验失败、内核 `< 1.14`、Windows 发行包缺失 `sheath-host.exe`）；
  - `2` 参数或交互缺失错误（互斥标志 `-c` + `-C`、缺少必需参数、非 TTY 无法确认或未传 `-y`）；
  - `3` 配置预检失败（`sing-box check` 失败；`service install`/`start`/`restart` 拦截并返回 `3`）；
  - `4` 权限不足（未提权执行系统服务管理操作、非 TTY 下内核因权限不足退出、SELinux 拒绝或受保护目录越权）；
  - `5` 服务未安装或未运行；
  - `6` 启动、停止或重启超时。

### 3.3 典型端到端场景工作流

1. **首次安装与前台调试**
   ```text
   sheath core install [--mirror https://mirror.example/]   # 拉取最新正式版 (>= 1.14)，校验 SHA-256 并激活
   sheath run -c ./config.json                              # 前台运行调试（需要 TUN/特权端口时在提权终端或 sudo 下运行）
   ```
2. **系统级服务部署与配置更新（客户端与服务端通用）**
   ```text
   sudo sheath service install -c /etc/sing-box/config.json   # 管理员锁定内核并将配置只读镜像至系统配置目录
   sudo sheath service start                                  # 预检 -> 拉起 -> 异步就绪探针
   # 修改原配置后同步镜像并重启：
   sudo sheath service install -c /etc/sing-box/config.json   # 重新校验并更新配置镜像
   sudo sheath service restart                                # 预检并重启生效（失败返回 3 且原进程不受影响）
   ```
3. **日常内核升级与服务更新**
   ```text
   sheath core install                                        # 拉取最新正式版并原子更新 manifest.json 激活；若系统服务已锁定则提示漂移
   sudo sheath service install -c /etc/sing-box/config.json   # 幂等覆盖更新已锁定的服务内核副本
   sudo sheath service restart                                # 预检并重启生效（Windows 若安装时已停服务则执行 service start）
   ```

### 3.4 Windows `sheath.exe` ↔ `sheath-host.exe` 接口契约（M5）

`sheath.exe`（C# 控制面）与 `sheath-host.exe`（Zig 后台宿主）之间无 IPC 协议，完全通过 SCM 与静态文件解耦：

1. **服务名与启动命令行**：
    - SCM 服务名固定为 `sheath`。
    - `lpBinaryPathName` 固定格式（路径全程双引号包裹，防止空格路径劫持）：
      ```text
      "C:\ProgramData\sheath\bin\sheath-host.exe" --manifest "C:\ProgramData\sheath\service-manifest.json"
      ```
    - `sheath-host.exe` 仅支持 `--manifest <path>` 与 `--version`；在非 SCM 环境下手动执行 `--manifest` 时，捕获
      `ERROR_FAILED_SERVICE_CONTROLLER_CONNECT (1063)` 输出提示并退出。
2. **清单文件（`service-manifest.json`，单向只读）**：
    - `sheath.exe` 在 `service install` 时原子写入，`sheath-host.exe` 严格只读，复用现有 `schema_version = 1` 的
      `snake_case` 字段：`schema_version`（必须为 `1`）、`core_binary_path`、`config_path`、`is_config_directory`、
      `working_directory`，忽略其余字段以保持向前兼容。
    - **不做二次 SHA-256 校验**：`sheath-host.exe` 启动时信任 `%ProgramData%\sheath\bin\` 与清单的管理员独占 ACL，直接拉起
      `core_binary_path` 以保持极简与快速冷启动。
3. **日志文件与轮转契约**：
    - 日志固定落盘于清单同级 `state\sing-box.log`（生产路径为 `%ProgramData%\sheath\state\sing-box.log`，不随自定义 `-D`
      漂移）。
    - 宿主以 `FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE` 打开日志文件；单文件达到 `10 MiB` 时将
      `sing-box.log` 覆盖重命名为 `sing-box.log.1`（保留 1 份历史备份）并重建新文件。
    - 宿主自身的关键生命周期错误（清单解析失败、派生子进程失败、停机超时触发强杀）以 `[sheath-host]` 前缀写入同一日志，供
      `sheath service start` 失败诊断与 `sheath service logs` 展示。
4. **SCM 生命周期、宽限期、强杀与崩溃上报**：
    - 启动时先上报 `SERVICE_START_PENDING`，完成私有控制台、Job Object（`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`）与
      `sing-box.exe` 绑定后上报 `SERVICE_RUNNING`。
    - 收到 `SERVICE_CONTROL_STOP` / `SERVICE_CONTROL_SHUTDOWN` 后上报 `SERVICE_STOP_PENDING`，发送
      `GenerateConsoleCtrlEvent(CTRL_BREAK_EVENT, childPid)` 并等待 **`10s`** 宽限期；超时未退则调用 `TerminateJobObject`
      强杀兜底，释放资源后上报 `SERVICE_STOPPED`。
    - 收到自定义强制停机控制码 **`128`**（`SERVICE_CONTROL_FORCE_STOP`，由 `sheath service stop --force` 触发）后上报
      `SERVICE_STOP_PENDING`，跳过宽限期并立即调用 `TerminateJobObject` 终止子进程树，正常上报 `SERVICE_STOPPED`（
      `dwWin32ExitCode = NO_ERROR`）以避免触发 SCM 故障自动重启；若宿主自身无响应超时，控制面直接 `Kill` 宿主进程并由 Job
      Object 兜底清理。
    - 若 `sing-box.exe` 异常退出，宿主上报 `SERVICE_STOPPED` 并设置非零
      `dwWin32ExitCode = ERROR_SERVICE_SPECIFIC_ERROR (1066)` + `dwServiceSpecificExitCode`（透传子进程退出码），确保触发
      SCM 的 `SERVICE_CONFIG_FAILURE_ACTIONS` 自动重启。
5. **宿主发现与部署**：
    - 构建期由 `Sheath.csproj` 在 Windows 目标下通过条件 MSBuild Target 自动联动 `zig build`（传入目标架构与 `-Dversion=$(Version)`，Release/Publish 采用 `-Doptimize=ReleaseSafe`）编译并拷贝 `sheath-host.exe` 至输出/发布目录。
    - `sheath.exe` 在 `service install` 时从 `Environment.ProcessPath` 同级目录查找 `sheath-host.exe`；缺失则返回退出码
      `1` 并提示安装包不完整。
    - 若目标服务正在运行，`service install` 先停止服务再将 `sheath-host.exe` 与 `sing-box.exe` 原子复制至
      `%ProgramData%\sheath\bin\` 并应用同一套管理员独占 ACL，替换完成后保持停止并提示用户执行 `sheath service start`。

---

## 4. 分阶段开发里程碑

### **M1：工程骨架、设置管理与扁平内核管理（已完成）**
- **交付范围**：
  1. `.NET 10 + NativeAOT` 工程（`TrimMode=full`、`TreatWarningsAsErrors=true`、`[assembly: DisableRuntimeMarshalling]`）、`tests/Sheath.Tests`（`xunit.v3` + MTP）与 `System.CommandLine 3.0.1` 根命令树（接入 `-y/--yes` 与 `CliOutput.CanPrompt`）。
  2. 精简 `SettingsStore`（不设独立 `config` / `mirror` 子命令）：在 `settings.json` 中使用带 `schema_version = 1` 的扁平结构，读取 `github_mirror_url`、`prefer_system_core` 与 `max_keep_versions`（默认 `5`，`>= 0`；零敏感凭证落盘），配合 `--mirror <url>` > `settings.json` 两层镜像优先级及 `--no-mirror`；GitHub Token 仅从环境变量 `GITHUB_TOKEN` / `GH_TOKEN` 读取并仅向 `api.github.com` 附带鉴权头；网络由 .NET BCL 自动检测系统代理及标准环境变量。
  3. 扁平内核管理 `sheath core <install|list|use|cleanup>` 与轻量 `SingBoxConfigChecker`（`sing-box check`）：
      - 目录结构扁平为 `cores/versions/<ver>/` 与 `cores/manifest.json`（含 `schema_version = 1`、`current_version`、
        `previous_version`）。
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
     - **纯前台透传**：直接派生前台 `sing-box run`（不接管 TTY stdio，不调用 `setpriv`），通过 `PosixSignalRegistration`
       透传信号与子进程退出码。
- **M2 验收门禁（DoD）**：
  - `dotnet publish -c Release`（`TrimMode=full` + `TreatWarningsAsErrors=true`）零裁剪/AOT 警告。
  - 前台 `sheath run` 与 `sudo sheath run` 均可正常捕获信号优雅退出，且无权限污染。

### **M3：Linux / Fedora 原生系统服务（已完成）**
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

### **M4：Linux GitHub Releases 自动化交付（已完成）**
- **交付范围**：
  1. 配置 GitHub Actions Linux 双架构原生构建矩阵：`ubuntu-24.04`（`linux-x64`）、`ubuntu-24.04-arm`（`linux-arm64`）。
  2. 自动打包 `.tar.gz` 至 GitHub Releases，附带 `.sha256` 校验文件与 Release Attestation 构建溯源证明。
  3. 提供轻量的 Linux 安装与卸载脚本（`install.sh` 默认安装至 `/usr/local/bin`，`uninstall.sh` 先卸载服务再删除二进制）；不实现内置 `self update` / `self uninstall`。
- **M4 验收门禁（DoD）**：
  - GitHub Actions Linux 双架构 NativeAOT 构建、`dotnet test` 与 Release Attestation 全部通过；通过 `install.sh` 部署后可完整跑通 `core`、`run` 与 `service` 链路。

### **M5：Windows 全量支持、独立 Zig 宿主与四端交付（已完成）**

#### **M5a：跨平台底座、Windows CI 与纯 BCL 前台**
- **交付范围**：
    1. 改造 `SheathPaths` 系统级路径为跨平台分支（Windows 映射至 `%ProgramData%\sheath\` 体系），适配 `ServiceManager`
       提权与漂移提示文案，并同步清理 `AGENTS.md` 中的过时约束。
    2. 将 `windows-2025`（`win-x64`）和 `windows-11-arm`（`win-arm64`）接入 `.github/workflows/ci.yml`，第一时间跑通 Windows
       单元测试与 NativeAOT 零警告构建。
    3. 补齐 `WindowsProcessPlatform`（纯 BCL）：实现 `EnsureStateDirectoryWritable`、`RunForegroundAsync`（
       `Console.CancelKeyPress` 设 `e.Cancel = true`，不设 `CreateNewProcessGroup = true` 让 `sing-box.exe` 自然接收 `CTRL_C_EVENT` 优雅关闭 TUN，二次 `Ctrl+C` 回退 `Kill(entireProcessTree: true)` 并透传退出码），以及 Windows 11
       24H2+ 原生 `sudo` 只读注册表探测（用于退出码 `4` 精准提示）。
    4. 补充 Windows 单元测试，验证 `.zip` 流式解压与 `CoreStore` 裁剪跳过被占用旧版本目录逻辑。
- **M5a 验收门禁**：四架构 `ci.yml` 全绿；Windows 上可完整跑通 `core` 与前台 `run`（含管理员终端 / `sudo` TUN 调试）。

#### **M5b：独立 Zig 宿主（`sheath-host.exe`）与 Windows SCM 控制面**

- **交付范围**：
    1. 新增 `src/Sheath.WindowsHost/`（锁定 Zig `0.17.1` + `build.zig` + 标准库 `std.json` + 手写最小 `win32.zig`，发布采用 `-Doptimize=ReleaseSafe`），按第
       3.4 节契约实现 `sheath-host.exe` 并编写 `zig build test` 单元测试（覆盖参数校验、清单解析与 `10 MiB` 日志轮转）：
        - Win32 SCM 托管循环（`StartServiceCtrlDispatcherW` / `RegisterServiceCtrlHandlerExW` / `SetServiceStatus`
          ，支持自定义控制码 `128` 触发强制停机）；
        - Session 0 私有控制台（`AllocConsole` / `SetConsoleCtrlHandler` / `GenerateConsoleCtrlEvent(CTRL_BREAK_EVENT)` /
          `FreeConsole`）+ `CREATE_NEW_PROCESS_GROUP` + Job Object（`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` /
          `TerminateJobObject`）；
        - 管道读取与 `state\sing-box.log` 大小轮转（`10 MiB` + 1 份 `.1` 备份，
          `FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE`）。
    2. 在 `Sheath.csproj` 引入 `Microsoft.Windows.CsWin32`（`CsWin32RunAsBuildTask=true` + `"allowMarshaling": false`）与条件
       MSBuild Zig Target（自动联动 `zig build` 传入目标架构与 `-Dversion=$(Version)` 并拷贝 `sheath-host.exe` 至输出/发布目录），并在 Windows CI 节点（`windows-2025` / `windows-11-arm`）锁定安装 Zig `0.17.1` 运行 `zig build test`，实现 `WindowsServicePlatform`：
        - `service install`：管理员校验 → 若服务运行中则先优雅停止 → 原子复制锁定 `sing-box.exe` 与同级 `sheath-host.exe`
          至 `%ProgramData%\sheath\bin\`、镜像配置至 `%ProgramData%\sheath\config\` → 收紧 DACL（仅 `SYSTEM` /
          `Administrators` 可写，普通用户只读）→ 通过 `SafeScHandle` 注册/更新服务与失败自动重启策略 → 保持停止并提示执行
          `sheath service start`。
        - `service <start|stop|restart|remove|status|logs>`：打通预检先行、SCM 状态轮询、`--force`（先发控制码 `128` 触发
          `TerminateJobObject`，超时未退再 `Kill` 宿主兜底）、只读状态查询（运行时长取自宿主 PID，不伪造 `NRestarts`）与纯 BCL
          轮转感知日志跟踪。
- **M5b 验收门禁**：Windows CI（`x64` / `arm64`，锁定 Zig `0.17.1`）下 `zig build test` 通过且 `sheath-host.exe` 零警告 `ReleaseSafe` 静态编译；C# 侧 NativeAOT + `CsWin32` 零裁剪/AOT
  警告；双端契约测试通过。

#### **M5c：真机 Session 0 验收、PowerShell 脚本与四架构 Release**

- **交付范围**：
    1. 在**真实注册的 Windows Service（Session 0）**环境下完成端到端实测验收。
    2. 编写 `scripts/install.ps1` 与 `scripts/uninstall.ps1`（校验 `.sha256`、默认安装 `sheath.exe` 与 `sheath-host.exe` 至
       `%LOCALAPPDATA%\Programs\sheath\` 并加入用户 `PATH`；卸载前先调用 `sheath service remove`）。
    3. 扩展 `.github/workflows/release.yml` 并入 `windows-2025`（`win-x64`）和 `windows-11-arm`（`win-arm64`），锁定安装 Zig `0.17.1`，同时构建并打包
       `sheath.exe` + `sheath-host.exe` 为 `.zip` + `.sha256` + Release Attestation。
- **M5c 最终验收门禁（DoD）**：
    - 真实 Session 0 服务下实测 `sheath service stop`：Wintun 网卡与路由在 `10s` 宽限期内正常回收，未触发强杀；
    - 强杀 `sheath-host.exe` 时 Job Object 自动回收 `sing-box.exe` 无残留；
    - 低权账号无法改写 `%ProgramData%\sheath\` 下的锁定二进制、镜像配置或 `service-manifest.json`；
    - 坏配置执行 `sheath service restart` 预检拦截返回 `3`，原服务不受影响；
    - 四架构 CI 与 Release 矩阵（`.tar.gz` + `.zip` + `.sha256` + Attestation）全绿。

---

## 5. 未来演进规划（Post-M5）

- 基于 `System.CommandLine` `RootCommand` 遍历生成静态 Shell 补全脚本（不使用 `dotnet-suggest`）。
- 分发渠道扩展：Fedora COPR RPM 与 Windows Winget / Scoop 打包发布。
- 如未来确需支持多内核（`mihomo` / `xray`）或 `self update`，届时再按需设计迁移与抽象，不在 M1–M5 提前背负复杂度。
