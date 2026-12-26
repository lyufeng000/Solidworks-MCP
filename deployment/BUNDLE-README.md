# Solidworks CLI + Skill 可分发发行包

本目录包含预编译的 `sw` CLI、热驻留守护进程、配套 `skills/solidworks/` Agent Skill 及旧版 stdio MCP 兼容部署工具。运行要求 Windows x64 与已正常授权的对应主版本 SOLIDWORKS；包含 `runtime/` 目录的独立版（`standalone`）无需安装 .NET 10、SDK、Python、Git 或编译器。

## 快速安装（推荐：CLI + Skill）

- **机械工程师 / 双击安装**：直接双击本目录的 `install.cmd`（兼容 Windows 自带 PowerShell 5.1 与 PowerShell 7）。
- **命令行安装**：
  ```powershell
  .\install.ps1
  ```
  安装器会校验二进制哈希、部署运行本体到 `%USERPROFILE%\.local\apps\solidworks`、安装全局 `sw.exe` 到 `%USERPROFILE%\.local\bin` 并写入用户 `PATH`、自动同步 Skill 到本机已检测的 Agent 目录（Antigravity / Claude Code / Codex / Cursor / `.agents`），最后运行只读自检 `sw doctor`（不启动 SOLIDWORKS）。

- **便携只读检查（不安装也可直接运行）**：
  ```powershell
  .\bin\sw.exe doctor --pretty
  .\bin\sw.exe --help
  ```
- **卸载**：双击 `uninstall.cmd` 或运行 `.\uninstall.ps1`（默认同步卸载 Skill，保留 Skill 请加 `-KeepSkill`）。

## 传统 stdio MCP 兼容模式（可选）

如果客户端仍需通过 stdio MCP 接入，请在 PowerShell 7 x64 下运行：

```powershell
.\deployment\doctor.ps1
.\deployment\probe.ps1
.\deployment\configure.ps1
```

详细接入规则见 [AGENT_DEPLOYMENT.md](AGENT_DEPLOYMENT.md)、[工具索引](docs/tools.md)、[使用准入](docs/production-readiness.md)、[移植性说明](docs/portability.md) 与 [第三方声明](licenses/README.md)。

不要单独复制 `SolidworksMcp.dll`，也不要携带开发机的 `SolidWorks.Interop.*`、模板路径或绝对配置路径。
