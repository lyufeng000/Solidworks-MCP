# Solidworks MCP 1.0.0 可分发目录

**接收方 Agent 请先阅读 [AGENT_DEPLOYMENT.md](AGENT_DEPLOYMENT.md)。** 该目录携带第一阶段已验收的原样服务及部署工具，分发目录版本为 `1.0.0-deploy.1`。

在本目录用 PowerShell 7 x64 执行：

```powershell
.\deployment\doctor.ps1
.\deployment\probe.ps1
.\deployment\configure.ps1
```

将最后生成的配置片段合并到你的 MCP 客户端。SW 已运行时可额外执行 `deployment/probe.ps1 -Connect`，确认当前交互会话连接。所有命令都不修改客户端的全局配置。

必须安装并能正常使用 SOLIDWORKS。`runtime/` 存在时无需另装 .NET；没有该目录时需要 .NET 10 Desktop Runtime x64。启动服务不需要 Python、SDK 或 NuGet。

完整工具说明见 [工具索引](docs/tools.md)，精度与支持范围见 [使用准入](docs/production-readiness.md)，迁移边界见 [移植性说明](docs/portability.md)。第一阶段汇总见 [stage1-summary.json](evidence/stage1-summary.json)，第三方声明见 [licenses/README.md](licenses/README.md)。

移动目录或换电脑后重新生成 MCP 配置。不要单独复制 DLL，不要携带上一台电脑的 SW 接口库、模板路径和客户端绝对路径。
