# Sheath

轻量、零侵入、安全优先的 `sing-box` (1.14+) 跨平台内核与系统服务管理外鞘（CLI 工具）。

---

## 安装（Linux）

当前提供 `linux-x64` 与 `linux-arm64` 预编译 NativeAOT 二进制包。

### 方式一：一键脚本安装（推荐）

默认安装最新正式版至 `/usr/local/bin`（目录不可写时会自动通过 `sudo` 安装，使 `sudo sheath` 开箱即用）：

```sh
curl -fsSL https://raw.githubusercontent.com/Fr1eran/Sheath/main/scripts/install.sh | sh
```

常用参数与环境变量：

- 指定版本：`--version <tag>` 或 `SHEATH_VERSION=<tag>`
- 指定安装目录：`--dir <path>` 或 `SHEATH_INSTALL_DIR=<path>`

```sh
# 安装指定版本
curl -fsSL https://raw.githubusercontent.com/Fr1eran/Sheath/main/scripts/install.sh | sh -s -- --version v0.1.0

# 安装至用户目录（仅使用 core / run 时可选）
curl -fsSL https://raw.githubusercontent.com/Fr1eran/Sheath/main/scripts/install.sh | sh -s -- --dir "$HOME/.local/bin"
```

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
sudo install -Dm755 sheath /usr/local/bin/sheath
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

### 3. 安装与管理 `systemd` 系统服务

`sheath service` 统一以系统级 `systemd` 服务运行（`/etc/systemd/system/sheath.service`，需 `sudo`）：

- `service install` 会先校验配置，再将配置文件或目录**只读复制镜像**到 `/etc/sheath/config/`（绝不修改用户原始 JSON/JSONC 内容），同时将当前 `sing-box` 内核复制锁定到 `/usr/local/libexec/sheath/sing-box`，并授予与官方 `sing-box.service` 一致的 Capabilities（`CAP_NET_ADMIN`、`CAP_NET_RAW`、`CAP_NET_BIND_SERVICE`、`CAP_SYS_PTRACE`、`CAP_DAC_READ_SEARCH`）。
- 修改原始配置文件后，重新执行 `sudo sheath service install -c <path>`（或 `-C <dir>`）同步配置镜像，再运行 `sudo sheath service restart` 生效。

```sh
# 安装并启用系统级服务（支持 -c <file> 或 -C <dir>）
sudo sheath service install -c /etc/sing-box/config.json
sudo sheath service start
sudo sheath service status --verbose
sudo sheath service logs -f -n 100

# 修改原始配置后：重新同步配置镜像并重启
sudo sheath service install -c /etc/sing-box/config.json
sudo sheath service restart

# 停止服务 / 卸载服务单元（支持 -y 跳过交互确认）
sudo sheath service stop
sudo sheath service remove -y
```

---

## 卸载

使用 `scripts/uninstall.sh` 卸载 `sheath`（**请以普通用户身份运行，切勿使用 `sudo sh`**；脚本在需要移除系统级服务、系统目录二进制、`/var/lib/sheath` 或 `/etc/sheath` 时会自动调用 `sudo`）：

```sh
curl -fsSL https://raw.githubusercontent.com/Fr1eran/Sheath/main/scripts/uninstall.sh | sh
```

- **先卸载服务再删除二进制**：脚本会先检查并移除已安装的系统级 `systemd` 服务（`/etc/systemd/system/sheath.service`），再删除
  `sheath` 二进制文件；若服务移除失败或被取消，脚本会中止执行，防止留下孤立的 systemd 单元、`/etc/sheath/config/` 镜像或受保护内核副本。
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
