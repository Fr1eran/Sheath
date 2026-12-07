# Sheath 开发路线图

## 1. 技术栈基线（已针对 2026-12 生态核查校准）

| 层级 | 选型 | 关键约束与说明 |
| :--- | :--- | :--- |
| **运行时与编译** | `.NET 10 LTS` (`net10.0`, C# 14) + **NativeAOT** | 开启 `PublishAot=true`、`TrimMode=full`、`InvariantGlobalization=true`（无 `libicu` 依赖）、`TreatWarningsAsErrors=true` |
| **CLI 解析层** | `System.CommandLine` `3.0.0` | 2026-11 稳定版，原生兼容 AOT/裁剪；通过遍历 `RootCommand` 树静态生成补全脚本，不使用 `dotnet-suggest` |
| **终端渲染层** | `Spectre.Console`（仅核心渲染） | **严禁引入 `Spectre.Console.Cli`**（反射与 `TypeConverter` 不兼容 `TrimMode=full`）；`--json` 或非 TTY 管道下自动旁路富文本 |
| **配置与序列化** | `Utf8JsonReader` + `System.Text.Json` 源生成 | 用户配置仅用 `Utf8JsonReader` 只读扫描；内部清单与 `--json` 输出使用 `[JsonSerializable]` + `.NET 10` `AllowDuplicateProperties = false` |
| **原生互操作** | 手写 `[LibraryImport]` + `SafeHandle` | 配合 `[assembly: DisableRuntimeMarshalling]`，零外部生成任务风险，体积最小 |
| **显式禁用依赖** | — | 禁用 `Microsoft.Extensions.Hosting`、`System.ServiceProcess.ServiceController`（会拖入 `EventLog`）、`Spectre.Console.Cli` |

---

## 2. 目录结构

```text
Sheath/
├── src/Sheath/
│   ├── Cli/             # System.CommandLine 命令树、退出码、静态补全、Spectre/JSON 输出适配
│   ├── Core/            # sing-box 发现、版本/Tags 解析、Utf8JsonReader 只读旁路审计、SHA-256 核验
│   ├── Orchestration/   # 外部预检编排、安全重载状态机、异步就绪探针、有界日志环形缓冲
│   ├── Platform/
│   │   ├── Linux/       # systemd (system/user) 模板、sysusers.d 检测、Polkit 规则、journalctl 封装
│   │   └── Windows/     # [LibraryImport] SCM 循环、Job Object、CTRL_BREAK_EVENT、只读 ACL 命名管道
│   └── Diagnostics/     # doctor 综合体检引擎、recover 残留预览与受控清理
└── tests/Sheath.Tests/
```

---

## 3. CLI 命令契约与退出码

- **退出码契约**：`0` 成功、`1` 通用错误、`2` 参数错误、`3` 配置预检失败、`4` 权限不足、`5` 服务未安装或未运行、`6` 启动或停止超时。
- **核心子命令**：
  - `sheath check [-c | -C] [-D] [--as-service]`：调用外部 `sing-box check` 并附带只读旁路审计（`.jsonc` 目录加载预警、尾随逗号风险、路径逃逸、权限需求推断、废弃字段温和提示）。
  - `sheath run [-c | -C] [-D]`：预检通过后前台派生 `sing-box run`，透传信号与 stdout/stderr。
  - `sheath service install / uninstall / re-pin [--scope system|user]`：校验内核与配置并锁定 SHA-256；Linux 生成独立单元 `sheath-sing-box.service`（可选 `--polkit-group wheel`），Windows 注册 `_service` 托管与 `%ProgramData%\sheath\service.json`。
  - `sheath start / stop / restart / reload [--no-wait] [--timeout <sec>]`：预检先行 + 异步就绪探测（解决 `Type=simple` 假就绪与 `#4745` 大配置校验超时）。
  - `sheath status [--json]` / `sheath logs [-f] [-n]`：普通用户只读查询状态、PID、内核指纹、就绪态与日志。
  - `sheath doctor [--json]` / `sheath recover [--dry-run]`：平台专项只读自检与受控残留清理。
  - `sheath schema [-o]` / `sheath completion <bash|zsh|fish|powershell>`：透传 `sing-box schema` 与输出零依赖静态补全脚本。

---

## 4. 分阶段开发里程碑

### **M1：跨平台核心骨架与零侵入旁路引擎**
- **交付范围**：
  1. 搭建 `.NET 10 + NativeAOT` 工程与 `System.CommandLine 3.0.0` + `Spectre.Console`（TTY 感知输出适配器）。
  2. 实现外部 `sing-box` 发现、版本校验（`≥ 1.14`）、编译标签解析与 SHA-256 指纹计算。
  3. 实现 `Utf8JsonReader` 只读旁路扫描器及 `check` / `run` / `schema` / `completion` 基础命令。
- **验收门禁（DoD）**：
  - `dotnet publish -c Release` 开启 `TrimMode=full` 与 `TreatWarningsAsErrors=true` 零警告通过。
  - 产物不依赖 `.NET` 运行时与 `libicu`。
  - 对含注释、自定义缩进、尾随逗号的 JSON/JSONC 执行命令后，原文件字节 SHA-256 零变化。

### **M2：Linux / Fedora 原生服务（系统级 + 用户级）与深度诊断（优先验证）**
- **交付范围**：
  1. `--scope system`：生成 `/etc/systemd/system/sheath-sing-box.service`（`User=sing-box` + 最小 Capabilities + `NoNewPrivileges=yes`），检测并触发 `systemd-sysusers`，拦截 SELinux Enforcing 下非 `bin_t` 路径（如 `/home`、`/tmp`）。
  2. `--scope user`：生成 `~/.config/systemd/user/sheath-sing-box.service`，支持 `sing-box 1.14+` `tun.netns` 全链路零特权运行。
  3. 精细化 Polkit 规则生成（仅匹配 `org.freedesktop.systemd1.manage-units` 单一单元与 `start/stop/restart/reload`；安装/启用强制显式 `sudo`）。
  4. `start/stop/restart/reload`（严格匹配服务用户上下文的预检 + `journald` 异步就绪探针）与 `logs` 封装。
  5. Fedora 专项 `doctor`（SELinux、`rp_filter`、`firewalld`、`systemd-resolved` D-Bus 策略）与 `recover`。
- **验收门禁（DoD）**：
  - 在 Fedora（SELinux Enforcing）环境中，`--scope system` 一次拉起 `1.14+` TUN + `auto_redirect` 无 AVC 拒绝日志；`--scope user` 正常运行。
  - 配置 Polkit 后普通用户免密 `start/stop/reload` 成功，越权操作其他 systemd 单元被 Polkit 拒绝。
  - 构造坏配置执行 `sheath reload` 时预检拦截返回退出码 `3`，原运行中内核 PID 不变、零断流。

### **M3：Windows SCM 托管与 Session 0 治理**
- **交付范围**：
  1. 手写 `[LibraryImport]` 实现 Win32 SCM 托管循环（`sheath _service --manifest <path>`）与管理员独占可写的 `%ProgramData%\sheath\service.json`。
  2. 实现 Session 0 私有控制台（`AllocConsole` + `SetConsoleCtrlHandler`）+ `CREATE_NEW_PROCESS_GROUP` + Job Object（`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`）+ `CTRL_BREAK_EVENT` 优雅退出与 `TerminateJobObject` 兜底。
  3. 实现 `PipeOptions.FirstPipeInstance` + 严格 DACL（SYSTEM / Administrators / 安装用户 SID）的只读状态命名管道与 `status` / `logs` 集成。
  4. 适配 Windows 11 24H2+ 原生 `sudo` 提示（不自行弹隐藏 UAC），完成 Windows 版 `doctor` / `recover`（Wintun / 路由 / DNS / Teredo 冲突）。
- **验收门禁（DoD）**：
  - 在**真实注册的 Windows Service（Session 0）**下实测 `sheath stop`：Wintun 网卡与路由在宽限期内正常回收，未触发强杀；强杀托管进程时 Job Object 自动回收子进程无残留；低权账号无法改写清单或访问非授权管道。

### **M4：GitHub Releases 自动化交付**
- **交付范围**：
  1. 配置 GitHub Actions 四架构原生构建矩阵：`ubuntu-24.04`（`linux-x64`）、`ubuntu-24.04-arm`（`linux-arm64`）、`windows-2025`（`win-x64`）、`windows-11-arm`（`win-arm64`）。
  2. 自动打包 `.tar.gz` / `.zip` 至 GitHub Releases，附带 `.sha256` 校验文件与 Release Attestation 构建溯源证明。
  - *注：Fedora COPR RPM 与 Windows Winget / Scoop 渠道留待后续版本按需接入。*
