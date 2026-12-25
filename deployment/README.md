# 分发方操作说明

当前构建按 SW 主版本区分。必须先执行对应目标的 scripts/build.ps1，导出后检查 distribution-manifest.json 的 targetYear。历史基线仅用于单独归档校验。

本目录为服务 **1.0.0**（含 **70 个 MCP 工具**）提供独立部署层（当前默认版本 **`1.0.0-deploy.2`**）。`stage1-manifest.json` 仍保留作为第一阶段 266 个基线文件的归档校验清单；如须验证未改动的第一阶段原始目录，可在导出时显式传入 `-VerifyStage1Baseline`。

## 生成可分发目录

在完整项目根目录使用 PowerShell 7：

```powershell
.\deployment\export.ps1 -OutputDirectory (Join-Path $PWD 'dist\SolidworksMcp-1.0.0-deploy.2-win-x64')
```

默认 `private-runtime` 模式：从分发机已安装的 .NET 10 x64 中收集版本一致的 `dotnet.exe`、`host/fxr`、NETCore、WindowsDesktop 和原始声明文件，并连同 `artifacts\server` 下当前构建的 **70 工具**服务端构建产物一并导出。**不重新编译服务**，不携带 SDK、ASP.NET、SW DLL、许可证、用户模板或模型，也不生成压缩包。需要输出目录不存在；失败会保留现场，不自动删除或覆盖文件。

精简模式适用于目标电脑已经有 .NET 10 Desktop Runtime x64 的情况：

```powershell
.\deployment\export.ps1 -Mode framework-dependent -OutputDirectory (Join-Path $PWD 'dist\SolidworksMcp-1.0.0-deploy.2-framework-dependent')
```

分发机需保留第一阶段服务、验收结果、构建 `obj/project.assets.json` 和相应 NuGet 缓存，以便验证基线并收集准确的第三方元数据；接收机不需要这些构建资料。`-DotnetRoot` 可指定分发机的另一套完整 .NET 10 x64 目录。

## 目录内容

| 路径 | 用途 |
|---|---|
| `AGENT_DEPLOYMENT.md` | 接收方 Agent 的独立操作入口 |
| `server/` | 第一阶段原样 DLL、依赖和运行配置，不含 PDB/本机配置 |
| `runtime/` | 可选的目录私有 .NET；不安装到系统、不改变系统 PATH |
| `deployment/` | 自检、配置生成、只读协议探测及基线标识 |
| `docs/` | 工具和使用指南；完整项目中未随附的原始记录标为来源说明 |
| `evidence/` | 第一阶段汇总和当时审计，保留原始哈希；不是本分发目录的审计结果 |
| `licenses/` | 第三方声明和依赖元数据 |
| `distribution-manifest.json` | 本分发目录逐文件哈希、版本、运行时版本 |

`doctor.ps1` 会检查所有清单文件，也拒绝 `server/`、`runtime/` 中额外的文件。哈希用于识别复制损坏或变更，不是数字签名；分发方可另外向接收方提供清单 SHA-256。第一阶段基线服务 DLL 哈希记录在 `stage1-manifest.json`（`a060cbf374b7148a5459345207cda6e5f3b0381056a352269424eba8abb05017`）；最新 **70 工具**服务端 DLL 哈希以导出生成的 `distribution-manifest.json` 为准。

不要分发完整开发目录里的 `config/mcp.json`、`obj/`、缓存、历史模型或测试日志。接收方必须在最终路径生成配置。脚本只输出配置片段，不主动通知其他 Agent，也不修改任何客户端的全局设置；把根目录 `AGENT_DEPLOYMENT.md` 交给对方即可。

## 源码构建与后续版本

自行开发时仍使用第一阶段 `scripts/build.ps1`，需要 `global.json` 指定的 SDK（10.0.400，允许后续 feature band）、本机 SW Interop 和锁定 NuGet 依赖。其他安装路径要同时传构建参数并配置运行环境。旧构建脚本会输出到 `artifacts/server`，因此不要在需要保持第一阶段原样的这个目录执行重新构建。

如果未来修改建模代码或升级依赖，应另设版本、运行相应实机回归并建立新的验收清单。不要更新旧清单来把未验收的 DLL 冒充第一阶段。私有 .NET 更新也应导出新目录并重新运行部署与建模冒烟；目标 SW 版本改变则需要完整几何复验。
