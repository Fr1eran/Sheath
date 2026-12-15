# Sheath

轻量、零侵入、安全优先的 `sing-box` (1.14+) 跨平台内核与系统服务管理外鞘（CLI 工具）。

- **命令名称**：`sheath`（“护套/薄鞘”：极薄包裹外部 `sing-box` 内核，绝不触碰用户配置）
- **目标平台**：Linux（优先 Fedora 验证交付）与 Windows（`x64` / `arm64`）
- **核心原则**：
    1. **配置绝对零侵入**：绝不生成、改写、合并或格式化用户的 JSON/JSONC 配置，配置校验完全委托外部 `sing-box check`。
  2. **外部内核解耦 + 指纹锁定**：复用外部官方 `sing-box`（1.14+）二进制，注册服务时锁定绝对路径与 SHA-256 指纹。
  3. **零任意执行 IPC**：绝不监听本地 HTTP/TCP 端口，绝不接受外部动态 `bin_path` 提权执行。
    4. **OS 原生机制优先**：Linux 委托 `systemd` + `journald`（同时支持 `--scope system` 与 `--scope user`
       ）；Windows（M5）采用单二进制 `_service` 托管 SCM + Job Object + 轮转日志文件。

详细技术栈与实施路线请见 [ROADMAP.md](./ROADMAP.md)。

---

## 安装（Linux）

当前提供 `linux-x64` 与 `linux-arm64` 预编译 NativeAOT 二进制包。

### 方式一：一键脚本安装（推荐）

默认安装最新正式版至 `$HOME/.local/bin`：

```sh
curl -fsSL https://raw.githubusercontent.com/Fr1eran/Sheath/main/scripts/install.sh | sh
```

常用参数与环境变量：

- 指定版本：`--version <tag>` 或 `SHEATH_VERSION=<tag>`
- 指定安装目录：`--dir <path>` 或 `SHEATH_INSTALL_DIR=<path>`

```sh
# 安装指定版本
curl -fsSL https://raw.githubusercontent.com/Fr1eran/Sheath/main/scripts/install.sh | sh -s -- --version v0.1.0

# 安装至系统目录（推荐用于 --scope system 系统级服务）
curl -fsSL https://raw.githubusercontent.com/Fr1eran/Sheath/main/scripts/install.sh | sudo SHEATH_INSTALL_DIR=/usr/local/bin sh
```

> [!NOTE]
> 若计划使用 `sudo sheath service install --scope system` 管理全局系统服务，建议将 `sheath` 安装到 `/usr/local/bin`（
`SHEATH_INSTALL_DIR=/usr/local/bin`），避免因 `sudo` 默认 `secure_path` 不包含 `$HOME/.local/bin` 而找不到命令。

### 方式二：手动下载与校验

从 [GitHub Releases](https://github.com/Fr1eran/Sheath/releases) 下载对应架构的压缩包与 `.sha256` 校验文件（以 `v0.1.0` /
`linux-x64` 为例）：

```sh
# 下载发布包与 SHA-256 校验文件
curl -fsSLO https://github.com/Fr1eran/Sheath/releases/download/v0.1.0/sheath-v0.1.0-linux-x64.tar.gz
curl -fsSLO https://github.com/Fr1eran/Sheath/releases/download/v0.1.0/sheath-v0.1.0-linux-x64.tar.gz.sha256

# 1. 校验 SHA-256 摘要
sha256sum -c sheath-v0.1.0-linux-x64.tar.gz.sha256

# 2. （可选）使用 GitHub CLI 校验构建来源证明（Build Provenance Attestation）
gh attestation verify sheath-v0.1.0-linux-x64.tar.gz --repo Fr1eran/Sheath

# 3. 解压并安装到 PATH 目录
tar -xzf sheath-v0.1.0-linux-x64.tar.gz sheath
install -Dm755 sheath "$HOME/.local/bin/sheath"
```

---

## 快速开始

### 1. 安装并管理 `sing-box` 内核

```sh
# 下载并安装最新正式版 sing-box（>= 1.14）
sheath core install

# 或安装指定版本 / 包含预发布版 / 使用 GitHub 镜像
sheath core install 1.14.0
sheath core install --pre
sheath core install --mirror https://gh-proxy.example.com

# 查看已安装版本与当前激活内核
sheath core list

# 切换版本（指定版本 / 回切上一版本 / 优先使用系统 PATH 中的 sing-box）
sheath core use 1.14.0
sheath core use --previous
sheath core use --system

# 清理除当前激活版本外的历史内核（支持 --dry-run 预览与 -y 自动确认）
sheath core cleanup --dry-run
sheath core cleanup -y
```

### 2. 前台调试运行

必须显式通过 `-c`（配置文件）或 `-C`（配置目录）传入你自行维护的 `sing-box` 配置（可选 `-D` 指定工作目录）：

```sh
sheath run -c /path/to/config.json
sheath run -C /path/to/confdir -D /path/to/workdir

# 需要 TUN 网卡或 <1024 特权端口时，直接使用 sudo 运行
sudo sheath run -c /path/to/config.json
```

### 3. 安装与管理 `systemd` 服务

`sheath service` 支持用户级（`--scope user`）与系统级（`--scope system`，需 `sudo`）两种作用域：

```sh
# 用户级服务（systemd --user）
sheath service install -c ~/.config/sing-box/config.json --scope user
sheath service start --scope user
sheath service status --scope user --verbose
sheath service logs --scope user -f -n 100

# 系统级服务（systemd system，需 sudo，将复制并锁定内核指纹）
sudo sheath service install -c /etc/sing-box/config.json --scope system
sudo sheath service start --scope system
sudo sheath service restart --scope system
sudo sheath service stop --scope system
sudo sheath service status --scope system --verbose
sudo sheath service logs --scope system -f

# 卸载服务单元（支持 -y 跳过交互确认）
sheath service remove --scope user -y
sudo sheath service remove --scope system -y
```

---

## 卸载

使用 `scripts/uninstall.sh` 卸载 `sheath`（**请以普通用户身份运行，切勿使用 `sudo sh`**；脚本在需要移除 `--scope system`
服务、系统目录二进制或 `/var/lib/sheath` 时会自动调用 `sudo`）：

```sh
curl -fsSL https://raw.githubusercontent.com/Fr1eran/Sheath/main/scripts/uninstall.sh | sh
```

- **先卸载服务再删除二进制**：脚本会先检查并移除已安装的 `systemd` 服务（`--scope user` / `--scope system`），再删除
  `sheath` 二进制文件；若服务移除失败或被取消，脚本会中止执行，防止留下孤立的 systemd 单元或受保护内核副本。
- **常用参数**：
    - `--dir <path>` / `SHEATH_INSTALL_DIR=<path>`：指定 `sheath` 所在目录
    - `--purge`：同时清理 `sheath` 托管的数据与配置目录（默认保留；不会触碰用户手写的 `sing-box` 配置文件）
    - `-y` / `--yes`：非交互模式下自动确认清理操作

```sh
# 非交互式卸载并清理 sheath 托管数据
curl -fsSL https://raw.githubusercontent.com/Fr1eran/Sheath/main/scripts/uninstall.sh | sh -s -- --purge -y
```

---

## 许可证

本项目基于 [MIT License](./LICENSE) 开源。
