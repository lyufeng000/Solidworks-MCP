<div align="center">

# Solidworks-MCP

### 用 AI Agent 操作本机 SOLIDWORKS

通过 `sw` 命令和 Skill 创建零件、装配模型、检查干涉，或运行工程分析与仿真。

<p>
  <img src="https://img.shields.io/badge/Platform-Windows%20x64-0078D4?style=flat-square" alt="Windows x64" />
  <img src="https://img.shields.io/badge/SOLIDWORKS-2026%20(Baseline)%20%7C%202025%20(Legacy)-DA291C?style=flat-square" alt="SOLIDWORKS 2026 | 2025 Legacy" />
  <img src="https://img.shields.io/badge/.NET-10%20Desktop-512BD4?style=flat-square" alt=".NET 10 Desktop" />
  <img src="https://img.shields.io/badge/Tools-91%20Commands%20%C2%B7%2010%20Groups-0F766E?style=flat-square" alt="91 Tools" />
  <img src="https://img.shields.io/badge/COM%20Catalog-Local%20Interop%20%2B%20TLB-1E293B?style=flat-square" alt="Local COM catalog" />
  <img src="https://img.shields.io/badge/Version-2.2.7-315B8A?style=flat-square" alt="Version 2.2.7" />
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MITNC--1.0-B91C1C?style=flat-square" alt="MITNC-1.0 License" /></a>
</p>

<p>
  <a href="#架构演进">架构演进</a> &nbsp;·&nbsp;
  <a href="#系统架构">系统架构</a> &nbsp;·&nbsp;
  <a href="#实验性功能">实验性功能</a> &nbsp;·&nbsp;
  <a href="#快速安装">快速安装</a> &nbsp;·&nbsp;
  <a href="#快速上手">快速上手</a> &nbsp;·&nbsp;
  <a href="#能力体系">能力体系</a> &nbsp;·&nbsp;
  <a href="#配套-skill">配套 Skill</a> &nbsp;·&nbsp;
  <a href="#实机验证与兼容性">实机验证</a> &nbsp;·&nbsp;
  <a href="#工程边界与交付纪律">工程边界</a> &nbsp;·&nbsp;
  <a href="#文档与目录导航">文档导航</a>
</p>

</div>

---

本项目使用本机 SOLIDWORKS、模板和许可证，不随包分发专有 Interop。帮助与搜索命令不会启动 SOLIDWORKS。传统 MCP 客户端可通过 `sw mcp` [接入](AGENT_DEPLOYMENT.md)。

## 实验性功能

**2.2.7** 面向 Windows x64 和已授权的 **SOLIDWORKS 2026**。保留 91 项工具，将多文档可见会话保护升级为文档级安全边界：出现任务外文档时继续保留进程，同时放行 `sw doc list` 诊断与对已授权文档（及其装配引用子模型）的无副作用只读查询；仅在活动窗口位于任务外文档时暂停变更与激活，切回已授权文档后自动恢复。升级前请检查原生插件动作。依赖鼠标、键盘或控件操作的旧路径已经移除。

| 标记 | 使用建议 |
|---|---|
| 缺许可时不可用 | **Document Manager** 需要独立的 API 许可。用 `sw doc headless --action status` 检查。若 `available=false`，跳过无头读写与缩略图导出。常规打开和保存不受影响。 |
| 实验性 | **Sustainability** 可用内置引擎估算环境影响。检查 `engine`，区分 `lca_native` 内置估算和 `sustainability_addin` 原厂结果。 |
| 部分实验性 | 标记只覆盖[具体动作或场景](docs/tools.md#实验性功能)。例如工程图的自动出图待复验，常规视图与标注保持原有用法。 |
| 实验性 · 未实现 | 2.2.7 有 9 个动作暂不可用，较 2.1.0 减少 2 个。调用会在操作文档前返回 `FEATURE_NOT_IMPLEMENTED`，不会转为界面操作。 |

**2.2.6 新增进程巡检。** 运行 `sw daemon orphans --pretty` 核对 MCP 启动的 SOLIDWORKS 进程、任务标识和退出状态。此命令不启动守护进程，不连接或结束 SOLIDWORKS。`possibleOrphan` 表示原服务已退出或其 PID 已复用，仍需人工核对。`untrackedProcessIds` 包括用户和外部脚本打开的实例，不能据此清理。

- 独立文件任务完成后，在确认无人接手时用 `sw doc close --document <句柄> --release-process true`。检查 `processReleased`、`releasedProcessId` 和 `releaseWarning`。仅关闭文档不能证明进程已经退出。
- 守护进程或 MCP 正常结束时，只有原会话独占且无人操作的空实例才会尝试正常退出。启动或退出超时、用户接手或归属不明时保留现场。后续启动只核对历史记录，不接管旧实例。详见[进程巡检和退出确认](docs/session-monitoring.md#进程巡检和退出确认)。

**自 2.2.5 起禁止隐藏实例和独立桌面。** 所有 Agent 和子代理，包括通过 CLI、MCP、COM、宏、临时脚本或测试启动 SOLIDWORKS 的任务，都必须使用当前用户默认桌面上可见、不透明的主窗口和工作文档。允许正常最小化本任务的窗口。禁止透明化、移出屏幕或强制显示用户窗口。模型零部件的透明度不受影响。

- `visible=false` 会被拒绝。首次连接有多个可用实例时，指定 `--process-id` 或 `--target-document`。文件已在另一实例打开时不会自动切换。
- 发现任务外的文档窗口后，保留文档和进程（不再自动退出）；自 2.2.7 起按文档级边界处理：允许 `sw doc list` 与已授权文档的无副作用只读查询，仅在活动窗口位于任务外文档时暂停变更与激活，切回已授权文档后自动恢复。详见[会话保护和恢复](docs/session-monitoring.md)。
- CLI 守护进程可以在后台运行。无需启动 SOLIDWORKS 的离线计算和 Document Manager 仍可使用。

**从 2.2.4 起默认静默装配干涉检查的进度窗口。** `sw asm interference` 和 `sw_interference` 会临时关闭 SOLIDWORKS 的干涉进度提示，结束时恢复原设置。无需增加参数。计算期间无法通过该窗口取消。详见[使用说明](skills/solidworks/references/assemblies.md#3-全装配干涉与接触检查)和[干涉专项记录](https://github.com/lyufeng000/Solidworks-MCP/releases/tag/v2.2.4)。

**2.2.3 已移除 47 个工具的实验性标记。** 这些工具在 SOLIDWORKS 2026 SP5.2 上通过了 2.2.1 的指定用例，覆盖建模、装配、几何检查和仿真。详见[复验清单](docs/verification.md)。本次标记调整不改变调用参数或执行逻辑。请查阅[对应版本的发布说明](https://github.com/lyufeng000/Solidworks-MCP/releases/tag/v2.2.3)了解发行包的验证范围。

**2.2.1 修复了矩形偶发变成正方形的问题。** SOLIDWORKS 2026 有时会给新建矩形加上等长关系，即使草图显示完全约束，尺寸也可能有误。现在会核对四边长度。只有在空草图中能确认冲突来自新矩形自身时才自动修正，其他不符情况会报错。详见[草图检查](skills/solidworks/references/parts-and-batch.md)。

**2.2.0 为五个工具增加了以下实验性能力。** 使用 2.1.0 时请先核对版本和可用动作。

| CLI 动作 | 适用范围 |
|---|---|
| `sw feature recognize --action reconstruct` | 从单实体或本地 Parasolid 文件重建拉伸、台阶、回转件、复合沉孔和部分倒角、圆角。结果放在新零件中。 |
| `sw feature scan --action surface` | 从矩形投影的开口网格拟合双三次 B 样条。给定公差时可按误差对规则网格分区并拼接，默认只预览。 |
| `sw inspect tol-study --action map` | 验证装配顺序与 DimXpert 面引用，给出装配坐标下的名义投影距离。 |
| `sw inspect tol-study --action solve` | 用本机 TolAnalyst 原厂引擎求解 2–32 件串联的平面尺寸链。返回极限值、RSS 上下限和贡献项，不写入研究。 |
| `sw inspect dfmxpress --action drill` | 独立检查孔径、深径比、平底、斜孔口、部分孔和本机标准孔径，返回尺寸、面引用和违规项。 |
| `sw sim plastics-study --action preflight` | 预检已有算例的网格单元、材料和边界记录。支持按路径离线读取和复核输入哈希。 |
| `sw sim plastics-study --action batch` | 预检 1–32 个工况，经确认在新目录生成各自的 BatchSW 任务和输入清单。不会自动提交求解。 |

[输入约束和验收指标](docs/tools.md#原生专项验收)适用于当前源码。以上操作不会启动交互向导。`solve` 仅计算直接标注的平面尺寸公差，不计形位公差、浮动或孔阵列。

2.2.7 仍禁用 Plastics 的算例准备、网格、运行与收尾，DFMXpress 的启动、运行、取结果与关闭，以及 FeatureWorks 原厂自动识别。

使用 `sw doc capabilities` 查看 `data.experimental`，用 `data.actionSupport` 核对支持的动作。MCP 客户端可调用 `sw_capabilities` 或查看 `tools/list` 的说明。

## 快速安装

**2.2.7 源码安装**需要 PowerShell 7 和 .NET 10 SDK。如需保留现有版本，先按[并行安装说明](docs/compatibility.md)指定独立目录。仅在确实要安装到默认位置时，才在仓库根目录运行 `pwsh -NoProfile -File .\scripts\install-cli.ps1 -TargetYear 2026`。在线安装以 [Releases](https://github.com/lyufeng000/Solidworks-MCP/releases) 中实际提供的包为准。下文固定版本的命令以 2.2.7 为例。

**只选一种方式。** 已装过 `sw` 的用户先运行 `sw doctor` 和 `sw skill status`。旧安装如果缺少文件归属清单，请先查阅[升级说明](docs/compatibility.md)。仅在对应年份的发行包可用时使用在线安装，源码构建不依赖该发行包。

| 使用场景 | 安装方式 | 以后怎么更新 |
|---|---|---|
| Antigravity（推荐） | `agy plugin install` 安装插件 | 重新安装后让 Agent 检查 CLI |
| Codex（推荐） | 用 `npx skills` 安装 Skill | 更新 Skill 后让 Agent 检查 CLI |
| 安装 CLI / 离线电脑 | 先核对校验值，再运行安装脚本 | 使用 `sw update`，支持离线 ZIP |
| 开发者 | 从源码构建 | 拉取新代码后重新构建 |

### 用 Agent 安装（推荐）

**Antigravity** 用户直接安装插件，不需要 Node.js 或额外安装 PowerShell 7：

```powershell
agy plugin install https://github.com/lyufeng000/Solidworks-MCP
```

**Codex** 用户先装好 Node.js，再安装 Skill：

```powershell
npx skills add lyufeng000/Solidworks-MCP --skill solidworks -g -a codex -y
```

安装完成后，把这句话发给 Agent（Antigravity 也可直接输入 `/solidworks`）：

> 使用 solidworks Skill，检查本机环境，安装缺少的配套 CLI 并验证。

### 让 Agent 更新 CLI、MCP 和 Skill

Windows x64 上的更新器需要 PowerShell 7。安装 2.1.0 或更高版本后，可直接告诉 Agent “检查 Solidworks MCP 的兼容版本。空闲时升级，保留我的配置，完成后报告版本和重连要求。”

```powershell
sw update status
sw update check
sw update plan
# 确认要更新后执行
sw update apply
```

- **选择版本**　默认检查 GitHub Releases 的 `stable` 渠道，只选 SW 2026 包。本机有 .NET 10 Desktop x64 时优先 `lite`，否则使用 `standalone`。支持 `--version v2.2.7`。无匹配包时保留现有版本。
- **保护会话**　发现目标目录的 MCP、Daemon 或 CLI 仍在运行时，返回 `wait_until_idle`。在工作结束、宿主断开旧会话后重试。更新器不会关闭 SOLIDWORKS、重写 PATH 或编辑宿主配置。
- **切换与回滚**　新版本单独安装。通过文件、运行时、Skill 和 MCP 握手及工具清单检查后，原子替换固定启动器的 `sw.cfg`。切换后自检失败会恢复原配置和本次同步的受管 Skill。使用 `sw update rollback` 手动回退，`sw update history` 查看记录。回退后更新策略转为 `manual`。
- **重新连接**　让宿主使用固定 `sw.exe` 和参数 `mcp`，切换后重新连接。直接指定旧 DLL 的配置会继续使用旧版。外部插件、链接目录和本地修改的 Skill 保持原样。
- **自动提示**　Skill 在会话首次使用时运行 `sw update agent`。默认 `notify` 只提示，检查结果缓存 24 小时。运行 `sw update policy --policy manual` 可停用主动检查。仅在明确授权后启用 `sw update policy --policy auto`。没有后台常驻更新服务。

**从 2.0.0 或更早版本升级**　从可信的 [Releases](https://github.com/lyufeng000/Solidworks-MCP/releases) 获取 2.1.0 或更高版本的 `update.ps1` 并校验摘要，也可用新版 Skill 中的同名脚本。先执行 `pwsh -NoProfile -File .\update.ps1 status`。受管安装可执行 `pwsh -NoProfile -File .\update.ps1 apply`。缺少清单时先核对[迁移条件](docs/compatibility.md#旧安装缺少受管清单时)，确认来源可信后才加 `-Migrate`。

**离线更新**　保留发行包原文件名和同目录的 `.zip.sha256`，再用 `sw update apply --from-zip .\SolidworksCli-v2.2.7-sw2026-win-x64-lite.zip`。可用 `--expected-sha256` 指定从独立可信渠道核对过的摘要。相同下载渠道的哈希仅用于完整性校验。更多信息见[更新、修复与恢复](skills/solidworks/references/installation.md#更新与恢复)。

### 更新外部 Skill 与其他安装方式

- **Antigravity 更新**：重新运行上面的 `agy plugin install` 命令，再让 Agent 检查配套 CLI。
- **Codex 更新**：运行 `npx skills update solidworks -g -y`，再让 Agent 检查配套 CLI（详见[版本检查和迁移](docs/modeling-skill.md)）。

<details>
<summary>其他安装方式（一键脚本 / 离线包 / 源码）</summary>

初次安装时，从 [Releases](https://github.com/lyufeng000/Solidworks-MCP/releases) 取得 `install-remote.ps1`。核对来源和 SHA-256 后，在下载目录运行下列命令。

```powershell
pwsh -NoProfile -File .\install-remote.ps1 -Version v2.2.7
```

**离线安装**时，从 [Releases](https://github.com/lyufeng000/Solidworks-MCP/releases) 下载 `standalone` 包，核对校验值后解压。双击 `install.cmd` 安装，双击 `uninstall.cmd` 卸载。已装 .NET 10 Desktop Runtime 的电脑也可选 `lite`。

已有外部工具管理的 Skill 时，加 `-SkipSkillSync` 只装 CLI。使用本地 ZIP 时，参见[安装脚本说明](skills/solidworks/references/installation.md)。

</details>

### 安装验证

打开新终端运行以下命令。它们不会启动 SOLIDWORKS。

```powershell
sw doctor
sw skill status
```

`sw doctor` 的 `passed=true` 表示环境检查通过。用插件或 `npx skills` 安装时，`ownership` 显示 `plugin` 或 `external` 正常。若提示重复目录，先[核对重复目录](docs/modeling-skill.md#升级和迁移)。

<details>
<summary><strong>查看高级安装开关、GitHub Release 打包与传统 stdio MCP 兼容接入</strong></summary>

- **源码安装脚本常用开关**：`-TargetYear 2026`、`-SkipBuild`（跳过编译直接部署与同步 Skill）、`-SkipSkillSync`（仅安装 CLI）、`-SkillTarget auto|all|antigravity|claude|codex|agents|cursor|<path>`、`-BinDir <dir>`、`-SkillsDir <dir>`、`-DotnetRoot <dir>`。
- 在 SOLIDWORKS 2026 构建机运行 `.\scripts\pack-release.ps1 -TargetYear 2026` 可生成 `standalone`、`lite`、纯 Skill 包与校验清单。发布前按[准入说明](docs/production-readiness.md)核对候选证据。
- **传统 stdio MCP 兼容模式**：如需直接接入仅支持 stdio MCP 的客户端，参阅 [AGENT_DEPLOYMENT.md](AGENT_DEPLOYMENT.md)、[deployment/README.md](deployment/README.md) 与 [docs/portability.md](docs/portability.md)。

</details>

---

## 架构演进

当 CAD 工具扩展至 91 项时，传统 MCP 将全部 JSON Schema 常驻注入上下文并逐次工具往返，会带来显著的 Token 消耗与交互延迟。本项目采用 **CLI + Daemon + Skill** 分层架构解决这一瓶颈，同时保持对传统 MCP 客户端的完整兼容：

| 对比维度 | 传统常驻 MCP Server | `sw` CLI + 热守护进程 + 渐进式 Skill |
|---|---|---|
| **上下文开销** | 启动即注入全部 91 份工具 Schema，持续占用窗口 | **零常驻开销**；通过 `sw --help` / `sw schema` / `sw search` 三层按需披露 |
| **建模吞吐** | 每步几何操作独立往返，反复触发 LLM 推理轮次 | 原生 `sw.exe` 直连热命名管道 Daemon；`sw batch` 单次提交多步流水线 |
| **视图截图** | Base64 图像直出易撑爆模型上下文 | `sw view capture` 默认落盘 `%TEMP%\sw-captures\` PNG，stdout 仅返回精简 JSON |
| **版本隔离** | 多版本 Interop 混用易在运行期崩溃 | 构建、启动、连接三阶段校验 9 个 Interop 主版本（`33` → 2025 / `34` → 2026） |
| **宿主生态** | 仅限支持 MCP 的客户端 | 支持多宿主 Agent Skill 自动同步，同时保留 `sw mcp`（stdio）与 `sw call` 直通入口 |

### 核心设计亮点

- **三层渐进式披露（零 Daemon、零 SW 加载）**：`sw --help` 仅展示 10 个一级命令组，`sw <group> --help` 展示分组子命令，`sw <group> <action> --help`、`sw schema <group> <action>` 与 `sw search <keyword>` 按需返回精确参数、默认值与示例。
- **极速薄 CLI + 热命名管道守护进程**：客户端仅解析参数并通过 Windows 命名管道通信；首次业务调用静默拉起 `sw daemon serve`，常驻保持 COM 连接与句柄池，默认空闲 30 分钟优雅退出，不强杀用户打开的 SOLIDWORKS。
- **声明式批处理（`sw batch`）**：支持 `--file` / `--stdin` / `--json` 单次连续执行整条建模与校验链路，内置 `$stepId.field`、`$prev.field` 与 `${stepId.field}` 动态插值。
- **版本强校验与防崩溃守卫**：`scripts/build.ps1` 与 `scripts/install-cli.ps1` 校验 9 个 Interop 主版本并写入 `sw-target.json`，运行期拒绝跨版本混用；内置非阻塞弹窗分级探测与 Flow 原生 COM `-Embedding` 防崩溃守卫。
- **开箱即用的内置运维命令**：提供 `sw doctor`（只读体检 SW 版本、Interop、运行时与 Skill 一致性，不启动 SW）和 `sw skill`（自动探测并镜像同步多个 Agent 宿主目录，支持软链/目录联接去重）。

---

## 系统架构

```mermaid
flowchart LR
    subgraph Client["AI Agent 与调用入口"]
        A1["多宿主 Skill (Antigravity / Claude / Codex / Cursor)"]
        A2["终端 / 自动化脚本"]
        A3["传统 MCP 客户端"]
    end

    subgraph ThinCLI["薄 CLI 层 (零冷启动开销)"]
        C1["sw.exe (~27 KB 原生 Win32 启动器)"]
        C2["本地只读命令 (--help / schema / search / doctor / skill)"]
        C3["兼容入口 (sw mcp stdio JSON-RPC)"]
    end

    subgraph Daemon["热命名管道守护进程 (sw daemon serve)"]
        D1["Named Pipe IPC 与 sw batch 流水线引擎"]
        D2["专用 STA 线程 / OLE 消息过滤 / 跨进程 Mutex"]
        D3["COM 句柄池 / 持久引用 / PNG 落盘 / ApiCatalog"]
    end

    subgraph Runtime["版本守卫与执行层 (sw-target.json)"]
        E1["主 API + 7 大官方插件 Interop (v33 / v34)"]
        E2["内置 B-rep / 射线 / 公差链 / 工程估算回退引擎"]
        SW["本机 SOLIDWORKS 进程 (按需连接或受控启动)"]
    end

    A1 --> C1
    A2 --> C1
    A3 --> C3
    C1 --> C2
    C1 -- "Named Pipe" --> D1
    C3 -- "JSON-RPC" --> D2
    D1 --> D2
    D2 --> D3
    D3 --> E1
    D3 --> E2
    E1 --> SW
    E2 --> SW
```

---

## 快速上手

### 1. 渐进式探索与连接 SOLIDWORKS

```powershell
# 按需查阅命令分组与精确参数（毫秒级返回，不启 Daemon、不启 SW）
sw feature --help
sw feature extrude --help
sw schema feature extrude

# 先查状态。单个可用实例可直接连接，多实例请指定 --process-id <PID>
sw doc status
sw doc connect --launch false
sw doc list

# 没有现存进程时，可按需正常启动可见实例并新建零件
sw doc connect --launch true
sw doc new --kind part
```

### 2. 声明式批处理建模（`sw batch`）

将「建件 → 草图 → 矩形 → 完全定义 → 拉伸 → 精确校验」合并为单次管道调用，在 Daemon 内零往返顺序执行：

```powershell
Get-Content -Raw .\plate.json | sw batch --stdin
```

```json
{
  "stopOnError": true,
  "steps": [
    { "id": "doc",  "cmd": "doc new",             "args": { "kind": "part" } },
    { "id": "sk",   "cmd": "sketch begin",        "args": { "document": "$doc.document", "planeIndex": 1 } },
    { "id": "rect", "cmd": "sketch entities",     "args": { "document": "$doc.document", "entities": [{ "kind": "rectangle", "start": [0, 0], "end": [40, 30] }] } },
    { "id": "def",  "cmd": "sketch fully-define", "args": { "document": "$doc.document" }, "require": { "constrainedStatus": 3 } },
    { "id": "end",  "cmd": "sketch end",          "args": { "document": "$doc.document" }, "require": { "constrainedStatus": 3 } },
    { "id": "boss", "cmd": "feature extrude",     "args": { "document": "$doc.document", "sketch": "$prev.feature.ref", "depthMm": 10 }, "require": { "validation.rebuild": true, "validation.featureIssues": [], "validation.solidBodies": 1 } },
    { "id": "val",  "cmd": "view validate",       "args": { "document": "$doc.document", "precise": true, "expectations": { "solidBodies": 1, "volumeMm3": 12000, "volumeToleranceMm3": 0.001 } }, "require": { "acceptance.status": "pass", "sketchStatus": "pass" } }
  ]
}
```

示例在已确认基准面的模板上创建 40 × 30 × 10 mm 基板。`require` 从本步返回的 `data` 检查字段。条件不满足时保留实测值并停止后续写入，即使 `stopOnError=false` 也会停止。已经执行的操作不会自动回滚。完整示例和边界见[建模与工程验收](docs/engineering.md)。

批处理先检查全部步骤的命令、参数结构和引用顺序。步骤 ID 不区分大小写，禁止重复、纯数字或 `prev`。
预检失败时 `phase=preflight` 且 `completed=0`。运行时仍需验证动态引用、几何和约束。失败后按 `results` 检查已执行的步骤。

### 3. 调用约定与退出码

句柄仅在当前服务会话有效。重启后重新连接并读取句柄。截图只能写入新 PNG 文件。
CLI 业务请求默认等待 600 秒。Visualize 动画按每项 120 秒加每帧 180 秒估算等待时间，批处理累加各动画任务，最短 600 秒，最长 86400 秒。用 `SW_CLI_TIMEOUT_SECONDS` 明确设置 1 到 86400 秒时优先使用指定值。
超时或断连时客户端不会自动重发。正在执行的 COM 操作仍可能完成，先核对文档状态。

| 项目 | 约定说明 |
|---|---|
| **参数风格** | 默认 `--kebab-case`（如 `--depth-mm 20`、`--read-only true`、`--require-add-in false`），同时兼容 `--camelCase` |
| **布尔与数组** | 布尔支持 `--flag` / `--flag true|false` / `--no-flag`；数组支持 JSON 字符串或逗号分隔（如 `--entities <ref1>,<ref2>`、`--translation-mm 0,0,0`） |
| **混合输入** | 支持 `--json '{...}'` / `--json-file <path>` / `--stdin` 与命令行 flags 混用（命令行 flags 优先覆盖） |
| **输出流隔离** | stdout 始终仅输出干净 JSON（`--help` 除外），诊断日志统一输出至 stderr |
| **退出码** | `0` 成功 · `1` 执行 / COM 错误 · `2` 参数 / 用法错误 · `3` 守护进程 / 管道连接错误 |
| **兼容与统计** | `sw call <legacy_sw_name>` 直通任意旧 `sw_*` 工具；`sw mcp`（或 `dotnet SolidworksMcp.dll mcp`）启用 stdio MCP；`sw --catalog-stats` 输出 Interop 统计 |

---

## 能力体系

### 10 个一级命令组

| 命令组 | 工具数 | 领域与职责 |
|---|---:|---|
| `daemon` | — | 热命名管道守护进程管理：`status` / `orphans` / `start [--idle-minutes N]` / `stop` / `restart` / `serve` |
| `doc` | 16 | 会话与文档、常驻桥接/撤销/追踪、无头文档读写、插件、工程图和标注、事件与工具调用记录 |
| `sketch` | 8 | 二维草图、三维点线、样条、几何关系、驱动尺寸和完全定义 |
| `feature` | 12 | 三维特征、ScanTo3D 网格拟合与已有特征读取 |
| `asm` | 8 | 组件定位、配合与干涉检查、Toolbox、Routing |
| `view` | 5 | 视图、几何与精度核验、Visualize 渲染与动画 |
| `select` | 7 | 选择集、持久引用与通用 COM 查询及调用 |
| `inspect` | 15 | Inspection、DFMXpress、几何与工艺分析、DimXpert、TolAnalyst |
| `sim` | 20 | Simulation、Motion、Flow、Plastics、CAM、Costing、Sustainability |
| `batch` | — | 声明式多步批处理与 `$stepId.field` / `$prev.field` / `${stepId.field}` 动态插值 |

### SW 2026 原生工作流

先读[工程图、原生插件与事件](skills/solidworks/references/native-workflows.md)，再用 `sw schema <组> <命令>` 核对参数。本机插件、语言、许可、模型和版本影响可执行范围。工具数量只统计入口。

- 工程图可创建剖视、局部视图及明细表，排版后添加技术要求和公差。2.2.0 还支持 DFMXpress 孔规则检查、TolAnalyst 平面尺寸链求解和 Plastics 批处理文件生成。
- CAM 支持技术数据库查刀、文档刀库、毛坯、工序、原生差异仿真和离线后处理。NC 文件须人工复核，禁止直接上机。
- Flow 可从模板建工程、按面配置边界与目标、控制网格、求解并读回场数据。另有独立的估算命令。
- Routing、Toolbox、ScanTo3D、FeatureWorks 和 Visualize 的输入、确认条件和回读要求各不相同。旧版 Motion 诊断与现代 Motion 算例使用不同接口。

**自动化边界**。服务使用 COM、进程内接口、独立计算和文件读写。不会操作鼠标、键盘或点击控件。部分操作仍需运行可见的 SOLIDWORKS。用 `sw doc capabilities` 返回的 `data.actionSupport` 核对可用动作。未实现的动作在进入 COM 队列前返回 `FEATURE_NOT_IMPLEMENTED`。详见[原生专项及未实现的动作](docs/tools.md#原生专项验收)。

### 查询本机接口与插件

`sw doc capabilities` 列出本机加载的 Interop 库和可检索的原生类型库。除 9 个必需库外，还按安装情况索引 FeatureWorks、Toolbox、3D 打印、Browser、命令枚举、Document Manager、发布接口、Routing 和 Inspection。`sw doc addins` 列出注册项，连接后还能查看 Simulation 命令及 CAM 状态。注册记录不保证插件已加载或已取得许可。

```powershell
sw doc addins
sw select api-search --library SWRoutingLib --query IRouteManager
sw select api-search --library camworks --query "ICWApp5 GetVersion"
```

`metadataOnly=true` 的库仅供检索。其他库仍需正确的 COM 对象、签名和许可。`sw_api_invoke` 禁止模拟鼠标、键盘或操纵界面控件，也禁止使用 `JournalManager` 和运行宏。调用这些成员会返回 `API_MEMBER_BLOCKED`，元数据仍可只读检索。详见[工具接口](docs/tools.md#插件和版本保护)。

**SW 2026 SP5.2 注意事项**　加载 CAM 时，自动重开文件或新建装配可能导致 SW 退出。CLI 默认在空实例创建或打开首个文档前临时停用 CAM，通过同一会话关闭最后一个文档后恢复。保留 CAM 的交互式操作请先阅读上述保护说明。

<details>
<summary><strong>展开查看全部 56 项核心建模、装配、核验与通用 COM API 命令映射</strong></summary>

<br />

| 分组 | CLI 命令 | 兼容旧名 | 能力说明 |
|---|---|---|---|
| `doc` | `sw doc drawing` | `sw_drawing` | **部分实验性** 工程图视图、剖视、局部放大、自动排版、尺寸与 SW 2026 `auto_probe`/`auto_generate` 自动出图 |
| `doc` | `sw doc drawing-annotation` | `sw_drawing_annotation` | 明细表、技术要求与模型尺寸公差 |
| `doc` | `sw doc events` | `sw_events` | 订阅或读取应用、文档及可选活动视图事件 |
| `doc` | `sw doc headless` | `sw_docmgr` | **缺少独立 API 许可时不可用**。无头读写文档属性、查询配置、引用及 BOM，导出预览图。状态查询始终保留。 |
| `doc` | `sw doc bridge` | `sw_bridge` | Tier 3 统一常驻桥接器状态、进程内 B-Rep/装配位姿批读、事务撤销与跨重建内存态拓扑追踪 |
| `doc` | `sw doc coverage` | `sw_coverage` | 查询当前服务的工具调用成功与失败统计 |
| `doc` | `sw doc capabilities` | `sw_capabilities` | 查询能力规模、单位规范、目标版本兼容性与 Interop 加载统计 |
| `doc` | `sw doc addins` | `sw_addins` | **部分实验性** 查询或绑定插件、选择 Simulation 许可、读取 CAM 版本与控制临时停用 |
| `doc` | `sw doc connect` | `sw_connect` | 连接当前桌面的可见实例，或在没有进程时正常启动 |
| `doc` | `sw doc status` | `sw_session_status` | 绕过 COM 队列只读查看 SW 进程列表（`allProcesses`）与弹窗状态 |
| `doc` | `sw doc list` | `sw_documents` | 列出当前打开文档、活动状态、`activeSketch` 与 `selectionCount` |
| `doc` | `sw doc new` | `sw_document_new` | 新建零件、装配体或工程图文档 |
| `doc` | `sw doc open` | `sw_document_open` | 打开原生 SOLIDWORKS 文档（默认 `--read-only true` 保护） |
| `doc` | `sw doc activate` | `sw_document_activate` | 显式激活指定文档为当前工作文档 |
| `doc` | `sw doc save` | `sw_document_save` | 原地保存或导出 STEP 等格式（默认 `--precise true`） |
| `doc` | `sw doc close` | `sw_document_close` | 关闭文档释放文件锁；`--release-process true` 仅尝试退出本会话启动的空闲 SW 实例 |
| `sketch` | `sw sketch begin` | `sw_sketch_begin` | 在指定基准面或平面上开启二维草图编辑 |
| `sketch` | `sw sketch entities` | `sw_sketch_entities` | 创建直线、中心线、矩形、圆与圆弧（`mm`，支持 `--infer-relations false` 关闭自动推理） |
| `sketch` | `sw sketch spline` | `sw_sketch_spline` | 创建二维三次 B-spline，校验节点矢量并读回真实形状（`mm`） |
| `sketch` | `sw sketch relation` | `sw_sketch_relation` | 添加水平/竖直/重合/相切/穿透（`sgATPIERCE`）等几何关系 |
| `sketch` | `sw sketch dim-add` | `sw_dimension_add` | 创建驱动尺寸并返回全名与 `localName`（`mm` / `deg`） |
| `sketch` | `sw sketch dim-set` | `sw_dimension_set` | 修改已有驱动尺寸数值并触发重建（`mm` / `deg`） |
| `sketch` | `sw sketch fully-define` | `sw_sketch_fully_define` | 自动补齐欠约束草图尺寸与可选几何关系 |
| `sketch` | `sw sketch end` | `sw_sketch_end` | 退出草图编辑并返回草图特征句柄（`feature.ref`） |
| `feature` | `sw feature recognize` | `sw_featureworks` | **部分实验性** 读取特征，独立重建拉伸、回转件与复合孔，原厂 recognize 未实现 |
| `feature` | `sw feature scan` | `sw_scanto3d` | **部分实验性** ScanTo3D 网格导入导出、规则拟合与自适应双三次曲面重建 |
| `feature` | `sw feature list` | `sw_features` | 读回特征树、子特征、驱动尺寸（含 `localName`）与重建错误 |
| `feature` | `sw feature plane` | `sw_reference_plane` | 相对基准面或平面面创建带偏置距离的参考基准面（`mm`） |
| `feature` | `sw feature extrude` | `sw_extrude` | 创建拉伸凸台或拉伸切除（`mm`） |
| `feature` | `sw feature revolve` | `sw_revolve` | 绕指定轴线创建旋转实体或旋转切除（`deg`） |
| `feature` | `sw feature fillet` | `sw_fillet` | 对选中边线创建统一半径圆角（`mm`） |
| `feature` | `sw feature chamfer` | `sw_chamfer` | 对选中边线创建距离-角度倒角（`mm` / `deg`） |
| `feature` | `sw feature linear-pattern` | `sw_linear_pattern` | 创建一维或二维线性特征阵列（`mm`） |
| `feature` | `sw feature circular-pattern` | `sw_circular_pattern` | 绕基准轴创建圆周特征阵列（`deg`） |
| `feature` | `sw feature sweep` | `sw_sweep` | 创建扫描特征，支持 `native` / `analytic` / `polynomial` 扭转构造 |
| `feature` | `sw feature loft` | `sw_loft` | 创建整体放样、逐段放样（`sectionwise`）或 `analytic` 解析构造 |
| `asm` | `sw asm routing` | `sw_routing` | **部分实验性** 管路、线束、连接点、导线自动布设和 PCF 导出 |
| `asm` | `sw asm toolbox` | `sw_toolbox` | Toolbox 标准与规格查询、独立配置、识别安装孔及自动配合 |
| `asm` | `sw asm add` | `sw_component_add` | 向装配体插入零件/子装配并按平移与固定选项定位（`mm`） |
| `asm` | `sw asm list` | `sw_components` | 读取装配体组件列表、固定状态、真实约束状态与变换矩阵 |
| `asm` | `sw asm transform` | `sw_component_transform` | 设置组件平移与旋转变换矩阵并读回验证（`mm`） |
| `asm` | `sw asm entity` | `sw_component_entity` | 将源零件几何实体映射至装配体对应组件实例上下文句柄 |
| `asm` | `sw asm mate` | `sw_mate_add` | 添加重合/同心（含锁转）/垂直/平行/相切/距离（含反转）/角度配合 |
| `asm` | `sw asm interference` | `sw_interference` | 核对当前配置、组件清单、干涉体积（`mm³`）、解析完整性及指定实例间隙 |
| `view` | `sw view visualize` | `sw_visualize` | 编辑 Visualize 外观/场景/灯光/相机，导出工程、图像和动画 |
| `view` | `sw view capture` | `sw_view_capture` | 捕获标准视角/等轴测视图并落盘 PNG，stdout 仅输出精简 JSON |
| `view` | `sw view geometry` | `sw_geometry` | 分页枚举零件实体、面或边线，读取面积、法向与拓扑信息 |
| `view` | `sw view validate` | `sw_validate` | 重建、草图分类、配置与单位、体积估计、整体极值包围盒，可按目标核对关键尺寸和孔位 |
| `view` | `sw view curve-check` | `sw_curve_check` | 只读采样计算裁剪草图曲线到实体边或面的最大偏差距离（`mm`） |
| `select` | `sw select select`（快捷 `sw select`） | `sw_select` | 设置/追加选择集，或 `--read-only true` 读回用户鼠标选中实体 |
| `select` | `sw select ref-create` | `sw_reference_create` | 从对象句柄生成跨会话持久引用 Base64 |
| `select` | `sw select ref-resolve` | `sw_reference_resolve` | 将持久引用 Base64 还原为当前文档内 COM 对象句柄 |
| `select` | `sw select api-search` | `sw_api_search` | 分页检索主 API 与七大官方分析插件接口、方法、属性与枚举 |
| `select` | `sw select api-describe` | `sw_api_describe` | 获取接口/枚举完整成员签名、参数类型、out/ref 标记与官方文档链接 |
| `select` | `sw select api-invoke` | `sw_api_invoke` | 调用受限 COM 方法或读写属性（SI 单位） |
| `select` | `sw select array-read` | `sw_array_read` | 分页读取超过 200 项的数组返回句柄 |

</details>

<details>
<summary><strong>展开查看全部 35 项工艺检查、公差链、仿真与工程核算命令映射</strong></summary>

<br />

| 分组 | CLI 命令 | 兼容旧名 | 核心能力与引擎 |
|---|---|---|---|
| `inspect` | `sw inspect inspection` | `sw_inspection_project` | **部分实验性** 创建 Inspection 项目、提取特征并生成气泡 |
| `inspect` | `sw inspect dfmxpress` | `sw_dfmxpress` | **部分实验性** 按 DFMXpress 配置独立检查孔径、孔口、孔底和部分孔，start/run/results/close 未实现 |
| `inspect` | `sw inspect tol-study` | `sw_tolanalyst_study` | **部分实验性** 读取 DimXpert、映射装配投影，调用 TolAnalyst 原厂引擎求解串联平面尺寸链 |
| `inspect` | `sw inspect dfm` | `sw_dfm_check` | 工艺筛查（`cnc` / `injection_mold` / `sheet_metal` / `fdm`），`all` 只汇总跨工艺风险 |
| `inspect` | `sw inspect undercut` | `sw_undercut_check` | 双向 `RayIntersections` 射线定量检测倒扣与 6 向候选开模方向评估 |
| `inspect` | `sw inspect symmetry` | `sw_symmetry_check` | 平面镜像重合体积对比与旋转对称检查（临时副本零污染释放） |
| `inspect` | `sw inspect geometry-analysis` | `sw_geometry_analysis` | 短边、小面、狭长银面、刀刃边/尖角顶点与拓扑故障（`utilities_addin` / `brep_native`） |
| `inspect` | `sw inspect thickness` | `sw_thickness_analysis` | 零件薄壁/厚壁分布与临界风险面识别（`utilities_addin` / `brep_native`） |
| `inspect` | `sw inspect compare` | `sw_compare_documents` | 双打开零件特征差异与公共/新增/切除体积差异（`utilities_addin` / `brep_native`） |
| `inspect` | `sw inspect draft` | `sw_draft_analysis` | 按脱模方向分类正拔模、负拔模、需拔模竖直壁与跨立面 |
| `inspect` | `sw inspect hole-alignment` | `sw_hole_alignment` | 装配体跨组件孔轴线同轴度、偏心偏差与轴向间距检查 |
| `inspect` | `sw inspect curvature` | `sw_curvature_check` | 曲面主曲率极值、高斯/平均曲率与最小可加工圆角半径检查 |
| `inspect` | `sw inspect design-checker` | `sw_design_checker` | 核查单位/草图/特征/属性/工程图并导出报告（`dsgnchk` / `native_standards`） |
| `inspect` | `sw inspect dimxpert` | `sw_dimxpert` | DimXpert `inspect` / `auto_scheme` 自动尺寸方案、基准与形位公差标注 |
| `inspect` | `sw inspect tolanalyst` | `sw_tolanalyst` | 1D/3D 公差叠加，区分合成偏差与上界、分布模型及良率估计 |
| `sim` | `sw sim cam` | `sw_cam` | 查 CAM 技术数据库、换刀、设置毛坯和工序、仿真过切与未切、离线后处理 |
| `sim` | `sw sim flow-feature` | `sw_flow_feature` | 按面句柄添加 Flow 边界、局部网格和面目标 |
| `sim` | `sw sim flow-results` | `sw_flow_results` | 读取 FLD 场量与目标历史、核对判据，提取测点和规则网格 |
| `sim` | `sw sim flow-project` | `sw_flow_project` | 用模板创建或克隆 Flow 工程，调整网格、边界和计算域 |
| `sim` | `sw sim motion-legacy` | `sw_motion_legacy` | 读取旧版 Motion 运行对象、活动装配体和机构状态 |
| `sim` | `sw sim plastics-study` | `sw_plastics_study` | **部分实验性** 读取与预检算例，隔离生成 BatchSW 任务，prepare/mesh/run/finish 未实现 |
| `sim` | `sw sim fea` | `sw_simulation` | 读取 Simulation 算例列表、网格统计、材料、约束/载荷、云图与句柄 |
| `sim` | `sw sim fea-setup` | `sw_simulation_setup` | 创建/激活/删除静力、模态、屈曲、热算例并配置材料与边界 |
| `sim` | `sw sim fea-run` | `sw_simulation_run` | 划分网格（`solid`/`shell`/`beam`/`mixed`）并执行 FEA 求解 |
| `sim` | `sw sim fea-results` | `sw_simulation_results` | 读取应力/位移/应变/安全系数/支反力/模态/屈曲/温度并激活云图 |
| `sim` | `sw sim fea-advanced` | `sw_simulation_advanced` | 跌落、非线性、动力学、疲劳、压力容器、拓扑与设计优化 7 类高级算例 |
| `sim` | `sw sim motion` | `sw_motion` | 读取装配体运动算例类型、时长、帧率、特征元素与句柄 |
| `sim` | `sw sim motion-setup` | `sw_motion_setup` | **部分实验性** 配置 Animation / Basic / Analysis 及马达、引力、弹簧、阻尼、接触与外力 |
| `sim` | `sw sim motion-run` | `sw_motion_run` | 求解并提取位移、质心、速度、加速度、力矩、功率与支反力时序 |
| `sim` | `sw sim flow` | `sw_flow` | 管理会话水热估算项目，或通过 `native_read` / `native_sync` 读写并回读原生工程参数（全 SI） |
| `sim` | `sw sim flow-setup` | `sw_flow_setup` | 设置会话边界、工程目标与网格偏好（仅用于会话估算，不生成实际 CFD 网格） |
| `sim` | `sw sim flow-run` | `sw_flow_run` | 运行内置水热估算，或显式传 `--native-existing-project true` 求解已保存原生活动工程（两条路径隔离） |
| `sim` | `sw sim plastics` | `sw_plastics` | 检索 `File.MAL` 材料库、内置注塑估算，或通过 `prc_read` / `prc_sync` 读写 `.PRC` 工艺文件副本（不改原文件） |
| `sim` | `sw sim costing` | `sw_costing` | 机加工/钣金/注塑/铸造/3D打印/结构件成本分解（`sldcostingapi` / `brep_costing`） |
| `sim` | `sw sim sustainability` | `sw_sustainability` | **实验性**。评估碳足迹、总能耗、酸化与富营养化，比较材料（`sustainability_addin` / `lca_native`） |

</details>

---

## 配套 Skill

[solidworks Skill](skills/solidworks/SKILL.md) 负责指导 Agent，实际建模由本机 `sw` 执行。

- 用 `npx skills` 安装的 Skill，按[更新外部 Skill](#更新外部-skill-与其他安装方式)维护。
- 用 `sw` 安装的 Skill，运行 `sw skill sync --target auto` 同步未修改的受管副本。
- 需要指定宿主或处理旧副本，见[安装与迁移指南](docs/modeling-skill.md)。

### 按任务查阅

| 文件 | 职责与加载时机 |
|---|---|
| [SKILL.md](skills/solidworks/SKILL.md) | 精简总入口：环境自检、三层 CLI 探索、Daemon 与 `sw batch`、双模式交付铁律与路由索引 |
| [references/installation.md](skills/solidworks/references/installation.md) | 首次部署、版本选择、环境诊断与恢复 |
| [references/3d-print.md](skills/solidworks/references/3d-print.md) | FDM 成形方向、用户提供的打印尺寸、壁厚与悬垂、配合试片和交付 |
| [references/parts-and-batch.md](skills/solidworks/references/parts-and-batch.md) | 机械零件、草图样条、解析导引/扭转、`sw batch` 实战与精密验收阈值 |
| [references/assemblies.md](skills/solidworks/references/assemblies.md) | 装配插入、组件上下文映射、配合自由度、变换矩阵与完整干涉检查 |
| [references/native-workflows.md](skills/solidworks/references/native-workflows.md) | 工程图与插件的输入、执行顺序、实机复核和限制 |
| [references/analysis-and-sim.md](skills/solidworks/references/analysis-and-sim.md) | `inspect`（15 项）与 `sim`（20 项）分析仿真命令速查、双引擎与估算/原生边界 |
| [references/api-escape-hatch.md](skills/solidworks/references/api-escape-hatch.md) | 只读选集、持久引用、底层 COM `api-search/describe/invoke`、SI 单位陷阱与弹窗恢复 |

---

## 实机验证与兼容性

### 版本支持矩阵

单套源码按目标机实际安装的 SOLIDWORKS 主版本分别构建，禁止跨版本混用二进制产物。历史 1.0.0 验收仅对应旧 44 工具基线；完整边界与分版本构建流程见 [docs/compatibility.md](docs/compatibility.md)。

| 目标版本 | Interop 主版本 | ProgID 后缀 | 状态 |
|---|:---:|:---:|---|
| **SOLIDWORKS 2026** | `34` | `.34` | **当前主线基线**（91 项工具与原生工作流面向 SW 2026 构建；完整实机回归状态见 [docs/verification.md](docs/verification.md)） |
| **SOLIDWORKS 2025** | `33` | `.33` | **已弃用 / 历史归档**（`v1.1.1` 为最终 SW 2025 归档版，曾在 SW 2025 SP5.0 完成 70 工具 14 套件实机验收） |

### v1.1.0 历史实测结果

在 SOLIDWORKS 2025 SP5 上，14 套测试的 **1,323** 项断言全部通过，覆盖 **70/70** 个工具，共调用 11,326 次。跌落仿真期间 SOLIDWORKS 曾退出，换用空白实例后，分析插件套件 57 项全部通过。

CLI 端到端检查通过 **26/26** 项。两版 OCCT 复核了 52 份 STEP，体积读数一致。8 个发布文件均已下载并核对 SHA-256。详见[实机验证记录](docs/verification.md)。

<details>
<summary>开发者复验命令（按需选择，CLI 端到端测试会操作 SOLIDWORKS）</summary>

```powershell
dotnet run --project tests/Offline
python tests/release_pipeline.py
python tests/protocol.py --dll .\artifacts\server\SolidworksMcp.dll --output "$PWD\test-results\protocol"
python tests/cli_e2e.py
```

</details>

---

## 工程边界与交付纪律

> [!IMPORTANT]
> **按独立目标验收**。`ok: true` 仅说明调用成功。用 `sw view validate` 与 `sw view geometry` 核对设计尺寸和几何，装配另查 `sw asm interference`、位置、间隙和自由度，结合 `sw view capture` 与必要的截面检查。详见[工程验收说明](docs/engineering.md)。

- **打印尺寸由用户提供**。`sw inspect dfm --mode fdm --document <doc>` 在缺少 `fdmProfile.buildVolumeMm` 时只给候选摆放所需空间，包络状态为 `unknown`，不自动拆件。配合按实际工艺与试片校准。
- **工艺筛查**。`mode=all` 保留分项明细，`manufacturable=null`。使用方须处理 `warning`、`unknown`、`notApplicable`，并区分工艺筛查、图纸公差和数值回归标准。

- **严格单位隔离**：高层建模命令默认使用 `mm / deg`；Flow 边界通常使用 SI。`sw sim plastics` 按字段使用 °C、MPa、mm 和 s。`sw select api-invoke` 按 COM 成员核对单位。
- **估算与原生求解器隔离**：`sw sim flow*` 与 `sw sim plastics` 明确区分内置工程估算路径与原生插件路径；估算结果不得冒充原生求解器验收结论，`native_sync` 与 `prc_sync` 不会自动保存文档或触发求解。
- **精度机制与显式模式**：同轴圆锥体采用实际 B-rep 圆边界有向积分；复杂交叉孔默认 `--precise true` 在临时副本上细分周期面（该回归夹具体积绝对容差 `1e-4 mm³`）；`sectionwise`、`analytic`、`polynomial` 均为具有明确边界条件的显式构造模式。
- **双模式交付纪律**：
  - **可见实例中的文件任务**　在确认没有用户接手后，交付前执行 `sw doc close --document <doc> --release-process true` 关闭目标文档并仅尝试退出本会话启动的空闲 SW 实例（核查 `processReleased` / `releaseWarning`），释放文件独占锁。
  - **人机实时协同**：附着用户已打开窗口配合画图时，按授权保存并保持用户的文档与窗口打开，不擅自清空用户鼠标选择集。
- **非事务与弹窗处置**：多步建模（含 `sw batch`）非事务，中途失败时先读回模型状态再修补；疑似弹窗阻塞时通过 `sw doc status` 绕过 COM 队列只读探查，禁止盲目重发同一写操作。

---

## 文档与目录导航

### 核心文档

| 分类 | 文档 | 内容简介 |
|---|---|---|
| **架构与工具** | [docs/architecture.md](docs/architecture.md) · [docs/tools.md](docs/tools.md) | STA COM 调度、Tier 3 桥接架构、句柄生命周期、数据流与 91 项工具详细定义 |
| **工程验收** | [docs/engineering.md](docs/engineering.md) | 配置与尺寸目标、孔位、装配间隙、工艺筛查、公差链与批处理条件 |
| **兼容与验证** | [docs/compatibility.md](docs/compatibility.md) · [docs/verification.md](docs/verification.md) · [docs/production-readiness.md](docs/production-readiness.md) | 当前基线与历史版本、完整实机证据与正式准入范围 |
| **高级建模与精度** | [docs/precision.md](docs/precision.md) · [docs/guided-modeling.md](docs/guided-modeling.md) · [docs/freeform-modeling.md](docs/freeform-modeling.md) | 细分积分、解析导引、三次样条与受控扭转的算法边界 |
| **Skill 与部署** | [docs/modeling-skill.md](docs/modeling-skill.md) · [AGENT_DEPLOYMENT.md](AGENT_DEPLOYMENT.md) · [deployment/README.md](deployment/README.md) · [docs/portability.md](docs/portability.md) | Skill 编排说明、离线分发目录导出与传统 stdio MCP 接入 |
| **排错与变更** | [docs/troubleshooting.md](docs/troubleshooting.md) · [CHANGELOG.md](CHANGELOG.md) · [startup-optimization/README.md](startup-optimization/README.md) | 常见故障排查、版本演进记录与 SW 冷启动提速独立实验资料 |

### 仓库目录

```text
Solidworks-MCP/
├── src/
│   ├── SolidworksMcp/        # C# 薄 CLI（含 doctor/skill）、热命名管道 Daemon、批处理引擎、SW 2026 版本检查与 COM 调度
│   └── SwLauncher/           # ~27 KB 零外部依赖原生 Win32 启动器源码（sw_launcher.c）
├── skills/
│   └── solidworks/           # 渐进式披露 Agent Skill 源码（SKILL.md + 7 份按需参考文档）
├── scripts/
│   ├── install-cli.ps1       # 源码一键构建、部署统一应用目录、注册 sw.exe 并多宿主同步 Skill
│   ├── install-remote.ps1    # GitHub Releases 一键在线 / 离线安装器（自动探测年份与 .NET 10，校验 SHA-256）
│   ├── pack-release.ps1      # 发行打包脚本（输出 standalone / lite / 纯 Skill Zip 与 SHA256SUMS.txt）
│   ├── build.ps1             # 按目标年份和锁定依赖编译至 artifacts/server/
│   ├── build-launcher.ps1    # 编译并校验 x64 原生 sw.exe 启动器
│   ├── verify.ps1            # 顺序执行真实实机多套件回归测试
│   └── audit-release.py      # 发布审计脚本（校验服务端/启动器二进制、源码、实测产物与文档链接/#anchor）
├── deployment/               # 独立分发目录导出脚本与面向终端用户的双击安装/卸载器
├── docs/                     # 架构、兼容性、工具规范、精度边界、实机证据与故障排除文档
├── tests/                    # Offline 离线单测、cli_e2e.py 端到端测试、常规回归与原生专项
└── startup-optimization/     # SOLIDWORKS 主程序冷启动提速实验与原始数据（独立资料）
```

---

## 许可证与声明

本项目采用 [MITNC-1.0](LICENSE)（MIT + NO CLAUDE，源码可用协议）发布，不向 Anthropic 及其关联方、产品与模型授予任何使用或训练许可。项目代码与相关文档仅供学习与工程研究使用；运行所需的 SOLIDWORKS 主程序、Interop 组件及各类模板均需由用户自行在本机合法获取并授权使用。如有侵权，请通过 GitHub Issue 或联系 `1191058133@qq.com` 告知下架。
