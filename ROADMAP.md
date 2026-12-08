# Sheath 开发路线图

## 1. 技术栈基线（已针对 2026-12 生态核查校准）

| 层级 | 选型 | 关键约束与说明 |
| :--- | :--- | :--- |
| **运行时与编译** | `.NET 10 LTS` (`net10.0`, C# 14) + **NativeAOT** | 开启 `PublishAot=true`、`TrimMode=full`、`InvariantGlobalization=true`（无 `libicu` 依赖）、`TreatWarningsAsErrors=true` |
| **CLI 解析层** | `System.CommandLine` `3.0.0` | 2026-11 稳定版，原生兼容 AOT/裁剪；禁止全局 `--bin` 绕过内核发现 |
| **终端渲染层** | `Spectre.Console`（仅核心渲染） | **严禁引入 `Spectre.Console.Cli`** 与 `WriteException()`；严禁 `Live`/`Progress` 与 `SelectionPrompt` 嵌套；非 TTY 下自动旁路富文本 |
| **配置与序列化** | `Utf8JsonReader` + `JsonNode` + STJ 源生成 | 手写 `-c/-C` 仅用 `Utf8JsonReader` 只读审计；托管合并用 `JsonNode` + `Utf8JsonWriter`；内部清单用 `[JsonSerializable]` + `AllowDuplicateProperties = false` |
| **原生互操作** | 手写 `[LibraryImport]` + `SafeHandle` | 配合 `[assembly: DisableRuntimeMarshalling]`，零外部生成任务风险，体积最小 |
| **显式禁用依赖** | — | 禁用 `Microsoft.Extensions.Hosting`、`System.ServiceProcess.ServiceController`（会拖入 `EventLog`）、`Spectre.Console.Cli` |

---

## 2. 目录结构

```text
Sheath/
├── src/Sheath/
│   ├── Cli/             # System.CommandLine 命令树、退出码、Spectre 输出适配
│   ├── Core/            # sing-box 下载/升级/回退、版本/Tags 解析、Utf8JsonReader 旁路审计、profile 缓存与合并
│   ├── Orchestration/   # 外部预检编排、安全重载状态机、异步就绪探针、有界日志环形缓冲
│   ├── Platform/
│   │   ├── Linux/       # systemd (system/user) 模板、sysusers.d 检测、Polkit 规则、journalctl 封装
│   │   └── Windows/     # [LibraryImport] SCM 循环、Job Object、CTRL_BREAK_EVENT、只读 ACL 命名管道
│   └── Diagnostics/     # doctor 综合体检引擎、recover 残留预览与受控清理
└── tests/Sheath.Tests/
```

---

## 3. CLI 命令契约与退出码

- **退出码契约**：`0` 成功、`1` 通用/网络错误、`2` 参数错误、`3` 配置预检/校验失败、`4` 权限不足、`5` 服务未安装或未运行、`6` 启动或停止超时。
- **核心子命令**：
  - `sheath core <install|upgrade|list|use|verify|downgrade>`：从 GitHub Releases 下载与校验（`assets[].digest` / 正文 SHA-256）、流式解压、代理/镜像支持；`upgrade` 支持提示“立即替换”或“下次重启自动生效”，备份旧版供 `downgrade` 回退。
  - `sheath profile <add|list|use|remove|show|update|diff>`：本地配置复制缓存（Windows: `%APPDATA%/sheath/profiles`，Linux: `~/.config/sheath/profiles`）；M2 起支持原生 JSON 订阅、Base64/URI 离线解析与 JSON 模板覆写合并（不提供内置 `edit` 命令）。
  - `sheath check [-c | -C] [-D] [-p | --profile <name>] [--as-service]`：以调用外部 `sing-box check` 为核心（失败返回 `3`），附加 `Utf8JsonReader` 轻量旁路审计（如 `-C` 目录 `.jsonc` 提醒、1.14+ 废弃字段与服务权限上下文检查）。
  - `sheath run [-c | -C] [-D] [-p | --profile <name>] [--check]`：默认直接派生前台 `sing-box run` 并透传信号与 stdout/stderr（仅 `--check` 时先预检）；未显式指定配置时，单缓存自动加载、多缓存 TTY 下交互选择。
  - `sheath service <install|uninstall|re-pin> [--scope system|user]`：系统服务注册与管理；`install` / `re-pin` 由管理员将已校验内核（及 Windows 托管宿主）复制并锁定 SHA-256 至系统受保护目录。
  - `sheath start / stop / restart / reload [--no-wait] [--timeout <sec>]`：预检先行 + 异步就绪探测。
  - `sheath status` / `sheath logs [-f] [-n]`：内核与系统服务状态及日志观测（复杂节点与流量监控由外部 Web Dashboard 负责）。
  - `sheath doctor` / `sheath recover [--dry-run]`：平台专项只读自检与受控残留清理。
  - `sheath self update` / `sheath uninstall [--keep-config]`：M5 交付用户目录安装脚本与自更新/卸载清理能力。

---

## 4. 分阶段开发里程碑

### **M1：核心骨架、内核管理与本地运行**
- **交付范围**：
  1. 搭建 `.NET 10 + NativeAOT` 工程、`tests/Sheath.Tests`（xUnit）与 `System.CommandLine 3.0.0` + `Spectre.Console`（TTY 感知输出适配器）。
  2. 实现 `sheath core <install|upgrade|list|use|verify|downgrade>`：GitHub Releases API 解析、`assets[].digest`/正文 SHA-256 校验、流式解压（`ZipFile` / `GZipStream`+`TarReader`）、代理/镜像支持、`upgrade` 立即/延迟替换与 `downgrade` 回退。
  3. 实现内核发现（Sheath 托管目录 > `PATH` > 平台默认路径）、版本校验（`≥ 1.14` 硬拦截）、编译标签解析与 SHA-256 指纹计算。
  4. 实现 `sheath profile <add|list|use|remove|show>`（本地复制缓存）及 `sheath check` / `sheath run`。
- **验收门禁（DoD）**：
  - `dotnet test` 全部通过；`dotnet publish -c Release` 开启 `TrimMode=full` 与 `TreatWarningsAsErrors=true` 零警告通过。
  - 产物不依赖 `.NET` 运行时与 `libicu`。
  - 对用户手写 `-c/-C` 配置执行命令后，原文件字节 SHA-256 零变化。

### **M2：订阅导入与模板合并**
- **交付范围**：
  1. 扩展 `sheath profile` 支持 `sing-box` 原生 JSON 订阅 URL 与通用 Base64/URI 协议本地离线解析（纯 BCL，100% NativeAOT 安全）。
  2. 实现 JSON 模板覆写合并（`JsonNode` + `Utf8JsonWriter`）、`profile update / diff`、安全清洗（禁默认 `0.0.0.0` `external_controller`、路径逃逸拦截）与 `sing-box check` 预检保护（坏订阅不覆盖可用配置）。
- **验收门禁（DoD）**：
  - 离线解析与合并无反射/AOT 警告；合并产物通过 `sing-box check` 后才允许生效。

### **M3：Linux / Fedora 原生服务（系统级 + 用户级）与深度诊断**
- **交付范围**：
  1. `--scope system`：管理员复制并锁定内核至受保护目录（`/usr/local/lib/sheath/`，`bin_t`），生成 `/etc/systemd/system/sheath-sing-box.service`（`User=sing-box` + 最小 Capabilities + `NoNewPrivileges=yes`），检测并触发 `systemd-sysusers`，拦截 SELinux Enforcing 下非 `bin_t` 路径。
  2. `--scope user`：生成 `~/.config/systemd/user/sheath-sing-box.service`，支持 `sing-box 1.14+` `tun.netns` 全链路零特权运行与 `loginctl enable-linger` 检查。
  3. 精细化 Polkit 规则生成（仅匹配 `org.freedesktop.systemd1.manage-units` 单一单元与 `start/stop/restart/reload`；`install/uninstall/re-pin/enable/disable` 强制显式 `sudo`）。
  4. `start/stop/restart/reload`（预检 + `journald` 异步就绪探针）、`status`、`logs` 与 Fedora 专项 `doctor` / `recover`。
- **验收门禁（DoD）**：
  - 在 Fedora（SELinux Enforcing）环境中，`--scope system` 一次拉起 `1.14+` TUN + `auto_redirect` 无 AVC 拒绝日志；`--scope user` 正常运行。
  - 配置 Polkit 后普通用户免密 `start/stop/reload` 成功，越权操作其他 systemd 单元被 Polkit 拒绝。
  - 构造坏配置执行 `sheath reload` 时预检拦截返回退出码 `3`，原运行中内核 PID 不变、零断流。

### **M4：Windows SCM 托管与 Session 0 治理**
- **交付范围**：
  1. 手写 `[LibraryImport]` 实现 Win32 SCM 托管循环（`sheath _service --manifest <path>`），由管理员将已校验内核与托管宿主复制锁定至 `%ProgramData%\sheath\`（管理员独占可写）。
  2. 实现 Session 0 私有控制台（`AllocConsole` + `SetConsoleCtrlHandler`）+ `CREATE_NEW_PROCESS_GROUP` + Job Object（`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`）+ `CTRL_BREAK_EVENT` 优雅退出与 `TerminateJobObject` 兜底。
  3. 实现 `PipeOptions.FirstPipeInstance` + 严格 DACL（SYSTEM / Administrators / 安装用户 SID）的只读状态命名管道与 `status` / `logs` 集成。
  4. 适配 Windows 11 24H2+ 原生 `sudo` 提示，完成 Windows 版 `doctor` / `recover`（Wintun / 路由 / DNS / Teredo 冲突）。
- **验收门禁（DoD）**：
  - 在**真实注册的 Windows Service（Session 0）**下实测 `sheath stop`：Wintun 网卡与路由在宽限期内正常回收，未触发强杀；强杀托管进程时 Job Object 自动回收子进程无残留；低权账号无法改写清单、托管二进制或访问非授权管道。

### **M5：GitHub Releases 自动化交付与自管理**
- **交付范围**：
  1. 配置 GitHub Actions 四架构原生构建矩阵：`ubuntu-24.04`（`linux-x64`）、`ubuntu-24.04-arm`（`linux-arm64`）、`windows-2025`（`win-x64`）、`windows-11-arm`（`win-arm64`）。
  2. 自动打包 `.tar.gz` / `.zip` 至 GitHub Releases，附带 `.sha256` 校验文件与 Release Attestation 构建溯源证明。
  3. 仿照 `uv` 提供用户目录安装脚本、`sheath self update` 与 `sheath uninstall [--keep-config]`。
  - *注：Clash YAML 订阅转换、Fedora COPR RPM 与 Windows Winget / Scoop 渠道留待后续版本按需扩展。*
