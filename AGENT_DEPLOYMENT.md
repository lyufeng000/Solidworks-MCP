# 给接收方 Agent 的部署说明

推荐从[标准 Agent Skill 安装流程](docs/modeling-skill.md)开始。可在安装好的 Skill 目录中运行 `pwsh -NoProfile -File .\scripts\setup.ps1 -Check -Json`，获得部署授权后再运行 `-Install -Json`。已有外部 Skill 时执行发行包的 `.\install.ps1 -SkipSkill`。下文的 MCP 配置只用于需要 stdio 的客户端。

当前分发基线为 **SOLIDWORKS 2026 / 91 项工具**。在安装 SOLIDWORKS 的同一台 Windows x64 电脑和同一交互式用户会话中运行服务。核对分发清单的 `targetYear`、`serverVersion` 和 `expectedToolCount`，并核对 Skill 版本。

## 已有安装

2.1.0 起使用 `sw update status` 和 `sw update plan`。收到升级授权后执行 `sw update apply`。旧版使用 2.2.5 发行资产中的 `update.ps1`，参见[迁移和恢复说明](skills/solidworks/references/installation.md#更新与恢复)。若使用固定命令入口，stdio 客户端的 `command` 设置为已验证的 `sw.exe` 绝对路径，`args` 设置为 `["mcp"]`。切换后重新连接。指向具体 DLL 的配置会固定在原构建。更新器不修改宿主配置。

## 先识别你收到的目录

| 文件 | 说明与下一步 |
|---|---|
| 根目录有 `distribution-manifest.json`、`server/` | 已准备好的分发目录，直接按以下步骤部署 |
| 根目录有 `src/`、`scripts/`、`artifacts/` | 完整源码项目；先阅读 `deployment/README.md`，由分发方导出目录 |
| 只有 `SolidworksMcp.dll` | 文件不完整；还需要全部服务依赖、部署脚本和清单，不能单独复制这一个 DLL |

接收电脑需要可正常使用的 SOLIDWORKS、有效模板及许可证；部署脚本需要 **PowerShell 7 x64**。`private-runtime` 分发目录自带 .NET 10 Desktop Runtime，不需要 SDK、Python、NuGet、网络下载或系统级 .NET 安装。许可证服务器等 SW 自身的联网需求仍由目标环境决定。`framework-dependent` 目录则需要目标电脑已有 .NET 10 Desktop Runtime x64。

## 按顺序部署

1. 将完整分发目录复制到最终本地路径。路径可包含中文、空格或 `&`。不要把它放在同步冲突目录中；尚未验证 UNC 网络路径。
2. 用 PowerShell 7 进入该目录，执行环境检查：

   ```powershell
   .\deployment\doctor.ps1
   ```

   脚本只检查清单、运行时、COM 注册与本机 Interop 元数据，不启动 SW、不创建文档。必须得到 `passed=true`。目标 Interop 主版本应为 `34`，完整实机验收另外执行。

3. 检查协议，再生成当前电脑的配置：

   ```powershell
   .\deployment\probe.ps1
   .\deployment\configure.ps1
   ```

   必须成功发现 **91 项工具**，且与清单 `expectedToolCount` 一致。`configure.ps1` 只向 stdout 输出 JSON，不修改 Agent 的全局配置。可用 `-OutputPath` 写入一个尚不存在的文件。将生成的 `mcpServers.solidworks` 合并到客户端支持的 MCP 配置入口，保留其他服务；若客户端采用 TOML 或其他结构，逐项转写 `command`、`args`、`env`，不能把命令和参数拼成一个 Shell 字符串。

4. 让客户端重新加载该 MCP 配置。在真实客户端中调用 `sw_capabilities`，核对 **91 项工具**和单位，再调用 `sw_connect`。只有用户已允许启动 SW 时才传 `launch=true`。若 SW 已手动启动，可先检查：

   ```powershell
   .\deployment\probe.ps1 -Connect
   ```

   该探测只连接已有进程并读取文档及窗口状态，不启动 SW、不改模型、不关闭 SW。

5. 调用 `sw_documents`，保留已有文档及未保存修改。用本机有效模板新建独立测试零件；完成尺寸、草图约束、实体数量、体积、保存重开验证后，再接收正式建模任务。装配任务还须检查自由度和干涉。协议连通不等于几何精度验收。

## 配套建模 Skill 与 CLI 一体化分发

当前由 `deployment/export.ps1` / `scripts/pack-release.ps1` 导出的发行包已完整内置 `bin/sw.exe`、`skills/solidworks/` 及双击安装器（`install.cmd` / `install.ps1` / `uninstall.cmd` / `uninstall.ps1`）：

- **推荐使用 CLI + Skill 模式**：双击 `install.cmd` 或运行 `.\install.ps1` 即可完成 `sw` 全局注册、多宿主 Skill 自动同步（支持 Antigravity / Claude Code / Codex / Cursor / `.agents`）与 `sw doctor` 只读自检；后续可用 `sw skill sync --target auto` 更新由 CLI 管理且未被修改的副本。
- **传统 stdio MCP 模式**：仍可按上方步骤通过 `deployment/configure.ps1` 生成带 `mcp` 参数的配置；Antigravity 用户装好 `sw` 后也可直接运行 `agy mcp add solidworks -- sw mcp` 接入。如仅手动分发 Skill 文件夹，放入目标 Agent 的 Skill 搜索目录即可（详情见 [Skill 使用说明](docs/modeling-skill.md)）。

源码方式接入 MCP 时，把 `config/mcp.json` 中的 `<PATH_TO_REPO>` 替换为仓库绝对路径，并按 JSON 规则转义反斜杠。保留 `args` 末尾的 `mcp`。需要指定安装位置时，通过服务进程环境变量 `SW_INSTALL_DIR` 传入。已安装 CLI 的使用者无需为此修改客户端配置。

## 非默认安装位置与多个版本

路径选择顺序是：显式 `-SwInstallDir` → 当前进程 `SW_INSTALL_DIR` → 64 位 `SldWorks.Application` 的 COM 注册目录。以下参数可用于 `doctor.ps1`、`configure.ps1`、`probe.ps1`：

```powershell
.\deployment\doctor.ps1 -SwInstallDir 'D:\CAD\SOLIDWORKS'
.\deployment\configure.ps1 -SwInstallDir 'D:\CAD\SOLIDWORKS'
```

该目录下必须存在 `SLDWORKS.exe` 和 `api\redist\SolidWorks.Interop.sldworks.dll`、`SolidWorks.Interop.swconst.dll`。**`SW_INSTALL_DIR` 只指定接口库来源，不能切换 SW 的 COM 注册版本。** 脚本会拒绝指定 EXE 与注册 EXE 内容不一致的配置；不要自行重注册 COM 或拷贝其他电脑的 SW DLL 来绕过错误。已启动进程的实际版本还应核对 `sw_connect` 的返回值。

分发目录提供私有 `runtime/dotnet.exe` 时默认使用它。精简目录可以通过 `-DotnetPath '目标绝对路径\dotnet.exe'` 指定 x64 主机；仅安装 .NET Core Runtime 而没有 WindowsDesktop 不满足要求。

## Agent 必须遵守的调用约定

- 高频工具使用 mm/deg；通用 API 使用 SW 原生 m/rad/kg。先 `sw_api_describe`，再按真实参数调用。
- 操作前读取目标文档，写入时使用其句柄。同一 SW 会话的建模步骤顺序执行，避免多个 Agent 交错修改同一文档。
- 正常建模结束调用 `sw_validate`，核对尺寸、约束、重建错误、实体和精度；装配还调用 `sw_interference`，核对 `complete` 和未解析组件。
- 原始 COM 调用超过三秒时，若客户端支持并发协议请求，可用 **独立只读** `sw_session_status` 每三秒检查窗口；不要并发第二个写操作。服务不会自行持续监控或自动点击弹窗。
- 超时、取消或断线不代表操作撤销。先观察进程、文档及输出文件，再决定恢复方式；不得直接重复上次写操作。
- MCP 操作暂时关闭 SW 事件声音并在结束后恢复。显式偏好写入、连接启动及外部插件不在统一静音范围内。
- 受控扭转 `mode=polynomial` 的结果是 BaseBody。源尺寸变化后须重新生成；不把它宣称为可自动随源参数重建的原生 Sweep。
- 不放宽验收容差：体积 `1e-4 mm³`、包围盒坐标 `1e-7 mm`、边界采样 `1e-6 mm`、装配平移 `1e-6 mm`、旋转矩阵系数 `1e-10`、干涉体积 `1e-5 mm³`。
- 所有 Agent 和子代理禁止使用隐藏实例和独立桌面。包括脚本和测试在内，只能在当前交互式默认桌面使用可见、不透明的 SOLIDWORKS 窗口。多实例用 `processId` 或 `targetDocument` 定位。可用 `sw_select(readOnly=true)` 读取用户选择。发现用户接手或任务外文档时，立即停止操作，保留文档和进程。恢复步骤见[会话保护](docs/session-monitoring.md)。
- 仅在确认归属且没有用户接手时，用 `sw_document_close(document, releaseProcess=true)` 关闭任务文档并释放本会话启动的空闲实例。

详细工具、参数和边界见 `docs/tools.md`、`docs/tool-schema.json`、`docs/agent-guide.md`、`docs/production-readiness.md`。

## 移动、升级、退出与反馈

移动整个目录后重新运行 `configure.ps1`，因为客户端最终使用的是该电脑的绝对路径；不要把上一台电脑生成的配置原样分发。源码中的 `config/mcp.json` 是第一阶段本机示例，不是跨电脑配置。

升级时把新目录放在独立路径，核对清单、运行 `doctor`/`probe` 后切换配置。不要覆盖仍在运行的服务 DLL。移除 MCP 配置并停止对应 MCP 客户端进程即可停止服务；MCP 退出不关闭 SW，不删除模型或修改安装注册。

反馈时提供分发清单 SHA-256、`doctor`/`probe` 输出、实际 SW 版本和失败工具的结构化错误。用户模型路径和完整调用日志可能含业务信息，仅在需要时提供。成功部署的 Agent 应记录：运行目录、运行时模式、实际 SW 版本、91 项工具发现、模板检查、建模冒烟及尚未验证范围。
