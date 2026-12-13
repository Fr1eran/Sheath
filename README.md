# Sheath

轻量、零侵入、安全优先的 `sing-box` (1.14+) 跨平台内核与系统服务管理外鞘（CLI 工具）。

- **命令名称**：`sheath`（“护套/薄鞘”：极薄包裹外部 `sing-box` 内核，绝不触碰用户配置）
- **目标平台**：Linux（优先 Fedora 验证交付）与 Windows（`x64` / `arm64`）
- **核心原则**：
    1. **配置绝对零侵入**：绝不生成、改写、合并或格式化用户的 JSON/JSONC 配置，配置校验完全委托外部 `sing-box check`。
  2. **外部内核解耦 + 指纹锁定**：复用外部官方 `sing-box`（1.14+）二进制，注册服务时锁定绝对路径与 SHA-256 指纹。
  3. **零任意执行 IPC**：绝不监听本地 HTTP/TCP 端口，绝不接受外部动态 `bin_path` 提权执行。
  4. **OS 原生机制优先**：Linux 委托 `systemd` + `Polkit` + `journald`（同时支持 `--scope system` 与 `--scope user`）；Windows 采用单二进制 `_service` 托管 SCM + Job Object + 只读 ACL 命名管道。

详细技术栈与实施路线请见 [ROADMAP.md](./ROADMAP.md)。
