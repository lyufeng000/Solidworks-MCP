# 分发方操作说明

当前目标是 **SOLIDWORKS 2026 / 91 项工具**。导出前运行 `scripts/build.ps1 -TargetYear 2026`，核对 `artifacts/build-manifest.json` 与实际产物。导出后检查 `distribution-manifest.json` 的 `targetYear`、服务版本、Skill 版本和工具清单。历史 `stage1-manifest.json` 仅用于原始目录的归档校验。

## 生成可分发目录与 GitHub Release 压缩包

在目标年份的构建机上执行统一发版脚本。版本由 Skill 元数据决定。复用验收产物时须加 `-SkipBuild`。输出目录须为空，保留上次产物时用 `-OutputRoot` 指定新目录。

```powershell
.\scripts\pack-release.ps1 -TargetYear 2026
```

脚本会在 `dist\releases\v<version>\` 下生成对应年份的 `standalone`（自带私有 .NET 10 Desktop Runtime）、`lite`（依赖系统 .NET 10）、纯 Skill 包 `solidworks-skill-v<version>.zip` 及 `SHA256SUMS.txt`，纯 Skill 包含独立检查与部署脚本。两种 CLI 包均内置预编译原生 `bin\sw.exe`、`skills\solidworks\`、双击安装/卸载器（`install.cmd` / `install.ps1` / `uninstall.cmd` / `uninstall.ps1`，兼容 PowerShell 5.1 与 7）与旧版 stdio MCP 部署脚本。

若仅导出未压缩目录（如用于 `deployment/test_portability.py`），可继续直接运行：

```powershell
.\deployment\export.ps1 -OutputDirectory (Join-Path $PWD 'dist\SolidworksCli-2026-win-x64')
```

默认 `private-runtime` 模式：从分发机已安装的 .NET 10 x64 中收集版本一致的 `dotnet.exe`、`host/fxr`、NETCore、WindowsDesktop 和原始声明文件，并连同 `artifacts\server` 下当前构建的 **91 项工具**服务端构建产物一并导出。**不重新编译服务**，不携带 SDK、ASP.NET、SW DLL、许可证、用户模板或模型，也不生成压缩包。需要输出目录不存在；失败会保留现场，不自动删除或覆盖文件。

精简模式适用于目标电脑已经有 .NET 10 Desktop Runtime x64 的情况：

```powershell
.\deployment\export.ps1 -Mode framework-dependent -OutputDirectory (Join-Path $PWD 'dist\SolidworksMcp-2026-framework-dependent')
```

分发机需保留候选服务和构建 `obj/project.assets.json` 和相应 NuGet 缓存，以便验证基线并收集准确的第三方元数据；接收机不需要这些构建资料。`-DotnetRoot` 可指定分发机的另一套完整 .NET 10 x64 目录。

## 目录内容

| 路径 | 用途 |
|---|---|
| `install.cmd` / `install.ps1` | 双击/命令行一键安装器（兼容 PS 5.1/7）：校验哈希、部署 CLI、同步多宿主 Skill 并运行 `sw doctor` |
| `uninstall.cmd` / `uninstall.ps1` | 清理守护进程、全局 `sw` 入口与 Skill（不触碰 SOLIDWORKS 及模型文件） |
| `bin/sw.exe` | 零外部依赖预编译原生 Win32 启动器（支持 `sw.cfg` 与便携免安装模式） |
| `skills/solidworks/` | 内置完整 Agent Skill（离线供 `sw skill sync` 与跨宿主同步） |
| `AGENT_DEPLOYMENT.md` | 接收方 Agent 的独立操作入口 |
| `server/` | 目标 SW 主版本服务端 DLL、依赖和运行配置，不含 `SolidWorks.Interop.*`、PDB 或本机配置 |
| `runtime/` | 可选的目录私有 .NET 10 Desktop Runtime；不安装到系统、不改变系统 PATH |
| `deployment/` | 传统 MCP 自检、配置生成、只读协议探测及基线标识 |
| `docs/` | 工具和使用指南；完整项目中未随附的原始记录标为来源说明 |
| `licenses/` | 第三方声明和依赖元数据 |
| `distribution-manifest.json` | 本分发目录逐文件哈希、目标 SW 年份、版本、运行时版本 |

`doctor.ps1` 会检查所有清单文件，也拒绝 `server/`、`runtime/` 中额外的文件。哈希用于识别复制损坏或变更，不是数字签名；分发方可另外向接收方提供清单 SHA-256。第一阶段基线服务 DLL 哈希记录在 `stage1-manifest.json`（`a060cbf374b7148a5459345207cda6e5f3b0381056a352269424eba8abb05017`）；最新 **91 项工具**服务端 DLL 哈希以导出生成的 `distribution-manifest.json` 为准。

历史验收报告可能含有本机路径，导出仅保留基线哈希和文件清单。不要分发完整开发目录里的 `config/mcp.json`、`obj/`、缓存、历史模型或测试日志。接收方必须在最终路径生成配置。脚本只输出配置片段，不主动通知其他 Agent，也不修改任何客户端的全局设置；把根目录 `AGENT_DEPLOYMENT.md` 交给对方即可。

## 源码构建与后续版本

自行开发时使用 `scripts/build.ps1`，需要 `global.json` 指定的 SDK（10.0.400，允许后续 feature band）、本机 SW Interop 和锁定 NuGet 依赖。其他安装路径要同时传构建参数并配置运行环境。构建脚本会输出到 `artifacts/server`，因此不要在需要保持第一阶段原样的这个目录执行重新构建。

如果未来修改建模代码或升级依赖，应另设版本、运行相应实机回归并建立新的验收清单。不要更新旧清单来把未验收的 DLL 冒充第一阶段。私有 .NET 更新也应导出新目录并重新运行部署与建模冒烟；目标 SW 版本改变则需要完整几何复验。

## 安装与卸载保护

安装器根据受管文件清单和哈希判定文件归属。未登记文件应保留。发现同名未知入口、已改动的受管文件或无法安全判断的目录时，先解决冲突或改用空目录。旧安装如缺少可核验的清单，不能直接覆盖。不要把安装目录、命令目录指向磁盘根或用户主目录。

## 隔离更新

新版包提供 `update.ps1` 与单独的 SHA-256 文件。与 `sw update` 共用同一脚本，更新器要求 PowerShell 7 x64。固定入口 `sw.exe` 使用已核实的原启动器，激活指针为同目录 `sw.cfg`。新版本安装在 `<BinDir>.sw-update\versions` 下，`state.json` 记录策略、历史与未完成的切换。受管目录内的启动器和固定入口分别校验。更新完成后请用 `sw update` 继续管理该入口。需要卸载时，先运行 `sw update status`，使用 `activeDirectory` 对应目录内的 `uninstall.ps1`。卸载保留原安装和其他并行版本。

使用 `python tests/update_install.py <本版打包目录> --previous-packages <较早的 SW 2026 包目录>` 验证并行版本、回滚、服务占用、损坏修复、迁移和清理。`tests/agent_install.py` 另行覆盖传统安装路径。

## 安装回归

`skills/solidworks/SKILL.md` 的 `metadata.version` 决定发行包版本。显式传入不同的 `-Version` 会失败。更新 `setup.ps1` 后，同步更新 `scripts/install-remote.ps1` 中的 `$setupHash` 为 `Get-FileHash .\skills\solidworks\scripts\setup.ps1 -Algorithm SHA256` 返回的哈希。打包时会核对该值并导出可独立使用的安装器。仓库中的安装入口优先复用本地脚本，单独下载入口时会先验证引导脚本哈希。

要检查真实升级，在安装测试命令后追加 `--previous-packages <可信的较早版本 SW 2026 包目录>`。同一版本重装和模拟旧文件检查不能替代这一步。

在有对应年份 SW 和 .NET 10 Desktop 的机器上，使用本次打包产生的单版本目录运行 `python tests/agent_install.py <打包输出目录> --year 2026`。测试使用临时应用、命令和 Skill 目录，跳过用户 PATH 写入，用本地响应模拟 GitHub 下载并校验真实 ZIP。它还会执行卸载器，请在没有活跃 CLI 任务时验证。该测试不发布任何文件。
