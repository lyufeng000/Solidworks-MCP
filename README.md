<div align="center">

# Solidworks-MCP

### Windows 本机 SOLIDWORKS 的 AI 工程控制平面：薄 CLI + 热守护进程 + 渐进式 Skill

<p>
  让 AI Agent 以零上下文常驻开销驱动本机 SOLIDWORKS，完成参数化建模、装配配合、DFM 与公差核查、<br />
  FEA / Motion / Flow / Plastics 仿真、独立精度复核及人机实时协同。
</p>

<p>
  <img src="https://img.shields.io/badge/Platform-Windows%20x64-0078D4?style=flat-square" alt="Windows x64" />
  <img src="https://img.shields.io/badge/SOLIDWORKS-2025%20%7C%202026%20(Exp)-DA291C?style=flat-square" alt="SOLIDWORKS 2025 | 2026" />
  <img src="https://img.shields.io/badge/.NET-10%20Desktop-512BD4?style=flat-square" alt=".NET 10 Desktop" />
  <img src="https://img.shields.io/badge/Tools-70%20Commands%20%C2%B7%2010%20Groups-0F766E?style=flat-square" alt="70 Tools" />
  <img src="https://img.shields.io/badge/COM%20Catalog-694%20Interfaces-1E293B?style=flat-square" alt="694 COM Interfaces" />
  <img src="https://img.shields.io/badge/Verified-1%2C231%2F1%2C231%20Checks-16A34A?style=flat-square" alt="1,231 Verified Checks" />
  <a href="LICENSE"><img src="https://img.shields.io/github/license/lyufeng000/Solidworks-MCP?style=flat-square&color=475569" alt="MIT License" /></a>
</p>

<p>
  <a href="#架构演进">架构演进</a> &nbsp;·&nbsp;
  <a href="#系统架构">系统架构</a> &nbsp;·&nbsp;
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

> [!NOTE]
> 本项目已由常驻上下文的传统 stdio MCP 服务全面升级为 **极速薄 CLI（`sw`）+ 热命名管道守护进程 + 渐进式披露 Skill** 架构，**100% 保留全部 70 项底层能力**与 `sw mcp` 隐藏 stdio 兼容入口。
> 运行直接使用本机已安装的 SOLIDWORKS、模板及许可证；不修改安装文件，不随包分发达索 `SolidWorks.Interop.*`，不预加载 SW——仅在显式执行 `sw doc connect --launch true` 时才允许启动新 SOLIDWORKS 实例。

| 核心指标 | 数值 / 规格 | 说明 |
|---|---|---|
| **工程工具规模** | `70` 项命令 / `10` 个一级命令组 | 44 项核心建模装配核验 + 26 项工艺检查、公差链与多物理场仿真 |
| **原生 COM 逃生舱** | `694` 接口 · `10,835` 方法 · `4,481` 属性 · `1,409` 枚举 | SW 2025 SP5 主 API + 7 大官方分析插件 Interop 元数据覆盖（非逐项实机验收） |
| **客户端形态** | `~27 KB` 原生 Win32 启动器（`sw.exe`） | 零外部依赖，本地帮助与检索不启 Daemon、不加载 SW，热查询百毫秒级 |
| **实机验收基线** | `1,231 / 1,231` 断言 · `70 / 70` 工具覆盖 | SW 2025 SP5 14 套件全绿；OCCT 双版本独立 STEP 体积最大差 `0.000e+00 mm³` |

---

## 架构演进

当 CAD 工具扩展至 70 项时，传统 MCP 将全部 JSON Schema 常驻注入上下文并逐次工具往返，会带来显著的 Token 消耗与交互延迟。本项目采用 **CLI + Daemon + Skill** 分层架构解决这一瓶颈，同时保持对传统 MCP 客户端的完整兼容：

| 对比维度 | 传统常驻 MCP Server | `sw` CLI + 热守护进程 + 渐进式 Skill |
|---|---|---|
| **上下文开销** | 启动即注入全部 70 份工具 Schema，持续占用窗口 | **零常驻开销**；通过 `sw --help` / `sw schema` / `sw search` 三层按需披露 |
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

## 快速安装

### 方式一：一行命令安装（推荐给开发者与 AI 用户）

自动探测本机 SOLIDWORKS 年份（2025 / 2026）与 `.NET 10 Desktop Runtime`（无系统运行时自动选用自带运行时的 `standalone` 独立包），校验 `SHA-256` 并同步全部已检测的 Agent Skill：

```powershell
irm https://raw.githubusercontent.com/lyufeng000/Solidworks-MCP/main/scripts/install-remote.ps1 | iex
```

若使用离线压缩包部署：

```powershell
.\scripts\install-remote.ps1 -FromZip .\SolidworksCli-v1.1.0-sw2025-win-x64-standalone.zip
```

### 方式二：预编译独立包双击安装（面向机械工程师 / 离线环境）

无需 `.NET SDK`、Git 或任何编译器：

1. 从 GitHub Releases 下载与本机 SOLIDWORKS 年份匹配的 `standalone` 独立包（自带私有 `.NET 10 Desktop Runtime`）；
2. 解压至本地目录后直接双击 **`install.cmd`**（同时兼容 Windows PowerShell 5.1 与 PowerShell 7）；
3. 需要卸载时直接双击 **`uninstall.cmd`**。

### 方式三：从源码构建并安装

环境要求：**Windows x64** · **PowerShell 7** · **SOLIDWORKS 2025 或 2026** · **.NET 10 SDK**。

```powershell
# 在仓库根目录运行；SW 2026 环境可加 -TargetYear 2026
.\scripts\install-cli.ps1

# 显式指定目标年份与 SOLIDWORKS 安装路径
.\scripts\install-cli.ps1 -TargetYear 2025 -SwInstallDir 'D:\Applications\SOLIDWORKS'
```

安装脚本会自动完成：优雅停止旧 Daemon → 校验 9 个 Interop 主版本并构建服务与 `sw.exe` 启动器 → 部署统一运行目录至 `%USERPROFILE%\.local\apps\solidworks\` → 在 `%USERPROFILE%\.local\bin\` 注册 `sw.exe` 与 `sw.cfg` 并写入用户 `PATH` → 执行 `sw skill sync --target auto` 同步多宿主 Skill 并运行 `sw doctor` 只读自检。

### 安装验证

安装完成后在任意目录执行（以下只读检查均不启动 SOLIDWORKS）：

```powershell
sw doctor
sw skill status
sw --help
sw daemon status
sw search fillet
```

<details>
<summary><strong>查看高级安装开关、GitHub Release 打包与传统 stdio MCP 兼容接入</strong></summary>

- **源码安装脚本常用开关**：`-TargetYear 2025|2026`、`-SkipBuild`（跳过编译直接部署与同步 Skill）、`-SkipSkillSync`（仅安装 CLI）、`-SkillTarget auto|all|antigravity|claude|codex|agents|cursor|<path>`、`-BinDir <dir>`、`-SkillsDir <dir>`、`-DotnetRoot <dir>`。
- **双版本发行打包**：在 SW 2025 与 SW 2026 构建机上分别运行以下命令生成 `standalone` + `lite` + 纯 Skill 包与 `SHA256SUMS.txt` 并汇总至同一 Release：
  ```powershell
  .\scripts\pack-release.ps1 -Version v1.1.0
  ```
- **传统 stdio MCP 兼容模式**：如需直接接入仅支持 stdio MCP 的客户端，参阅 [AGENT_DEPLOYMENT.md](AGENT_DEPLOYMENT.md)、[deployment/README.md](deployment/README.md) 与 [docs/portability.md](docs/portability.md)。

</details>

---

## 快速上手

### 1. 渐进式探索与连接 SOLIDWORKS

```powershell
# 按需查阅命令分组与精确参数（毫秒级返回，不启 Daemon、不启 SW）
sw feature --help
sw feature extrude --help
sw schema feature extrude

# 只读探测并直连已有非空 SW 实例（跳过空窗口，默认不弹窗）
sw doc connect --launch false
sw doc list

# 离线按需启动新实例并新建零件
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
    { "id": "rect", "cmd": "sketch entities",     "args": { "document": "$doc.document", "entities": [{ "kind": "rectangle", "start": [-20, -15], "end": [20, 15] }] } },
    { "id": "def",  "cmd": "sketch fully-define", "args": { "document": "$doc.document" } },
    { "id": "end",  "cmd": "sketch end",          "args": { "document": "$doc.document" } },
    { "id": "boss", "cmd": "feature extrude",     "args": { "document": "$doc.document", "sketch": "$prev.feature.ref", "depthMm": 10 } },
    { "id": "val",  "cmd": "view validate",       "args": { "document": "$doc.document", "precise": true } }
  ]
}
```

### 3. 调用约定与退出码

| 项目 | 约定说明 |
|---|---|
| **参数风格** | 默认 `--kebab-case`（如 `--depth-mm 20`、`--read-only true`、`--require-add-in false`），同时兼容 `--camelCase` |
| **布尔与数组** | 布尔支持 `--flag` / `--flag true|false` / `--no-flag`；数组支持 JSON 字符串或逗号分隔（如 `--entities sw:1,sw:2`、`--translation-mm 0,0,0`） |
| **混合输入** | 支持 `--json '{...}'` / `--json-file <path>` / `--stdin` 与命令行 flags 混用（命令行 flags 优先覆盖） |
| **输出流隔离** | stdout 始终仅输出干净 JSON（`--help` 除外），诊断日志统一输出至 stderr |
| **退出码** | `0` 成功 · `1` 执行 / COM 错误 · `2` 参数 / 用法错误 · `3` 守护进程 / 管道连接错误 |
| **兼容与统计** | `sw call <legacy_sw_name>` 直通任意旧 `sw_*` 工具；`sw mcp`（或 `dotnet SolidworksMcp.dll mcp`）启用 stdio MCP；`sw --catalog-stats` 输出 Interop 统计 |

---

## 能力体系

### 10 个一级命令组

| 命令组 | 工具数 | 领域与职责 |
|---|---:|---|
| `daemon` | — | 热命名管道守护进程管理：`status` / `start [--idle-minutes N]` / `stop` / `restart` / `serve` |
| `doc` | 9 | 会话连接、多实例状态探针、文档新建 / 打开 / 激活 / 保存 / 导出 / 受控关闭 |
| `sketch` | 8 | 二维草图开关、基础图元（支持 `--infer-relations`）、三次 B-spline、几何关系、驱动尺寸与完全定义 |
| `feature` | 10 | 特征树查询、参考基准面、拉伸、旋转、圆角、倒角、一/二维阵列、扫描与放样 |
| `asm` | 6 | 装配组件插入、位姿列表、变换矩阵、上下文实体映射、基础配合与全装配干涉检查 |
| `view` | 4 | 落盘 PNG 截图（无 Base64 刷屏）、实体/面/边分页枚举、重建与精确体积包围盒核验、曲线偏差采样 |
| `select` | 7 | 只读/写入选择集（快捷 `sw select`）、持久引用、`api-search/describe/invoke` 通用 COM 逃生舱与大数组分页 |
| `inspect` | 12 | DFM、倒扣、对称、几何缺陷、壁厚、双零件对比、拔模、孔同轴、曲率、Design Checker、DimXpert、TolAnalyst |
| `sim` | 14 | Simulation 有限元与高级算例、Motion 多体动力学、Flow 估算与受控参数同步、Plastics 估算与 PRC 读写、Costing、Sustainability |
| `batch` | — | 声明式多步批处理与 `$stepId.field` / `$prev.field` / `${stepId.field}` 动态插值 |

> 底层 `ApiCatalog` 在 SW 2025 SP5 下接入主 API 及七大官方分析插件 Interop（`cosworks`、`swmotionstudy`、`gtswutilities`、`sldcostingapi`、`sustainability`、`dsgnchk`、`swdimxpert`），为通用 COM 逃生舱提供 **694 接口 / 10,835 方法 / 4,481 属性 / 1,409 枚举**元数据索引。

<details>
<summary><strong>展开查看全部 44 项核心建模、装配、核验与通用 COM API 命令映射</strong></summary>

<br />

| 分组 | CLI 命令 | 兼容旧名 | 能力说明 |
|---|---|---|---|
| `doc` | `sw doc capabilities` | `sw_capabilities` | 查询能力规模、单位规范、目标版本兼容性与 Interop 加载统计 |
| `doc` | `sw doc connect` | `sw_connect` | 按 ROT/Z-order 连接已有 SW（跳过空窗口）或按需启动新实例 |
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
| `asm` | `sw asm add` | `sw_component_add` | 向装配体插入零件/子装配并按平移与固定选项定位（`mm`） |
| `asm` | `sw asm list` | `sw_components` | 读取装配体组件列表、固定状态、真实约束状态与变换矩阵 |
| `asm` | `sw asm transform` | `sw_component_transform` | 设置组件平移与旋转变换矩阵并读回验证（`mm`） |
| `asm` | `sw asm entity` | `sw_component_entity` | 将源零件几何实体映射至装配体对应组件实例上下文句柄 |
| `asm` | `sw asm mate` | `sw_mate_add` | 添加重合/同心（含锁转）/垂直/平行/相切/距离（含反转）/角度配合 |
| `asm` | `sw asm interference` | `sw_interference` | 全装配干涉检查，返回干涉体积（`mm³`）与完整性状态 `complete` |
| `view` | `sw view capture` | `sw_view_capture` | 捕获标准视角/等轴测视图并落盘 PNG，stdout 仅输出精简 JSON |
| `view` | `sw view geometry` | `sw_geometry` | 分页枚举零件实体、面或边线，读取面积、法向与拓扑信息 |
| `view` | `sw view validate` | `sw_validate` | 重建并校验草图约束、特征错误、解析导引状态、精确体积与极值包围盒 |
| `view` | `sw view curve-check` | `sw_curve_check` | 只读采样计算裁剪草图曲线到实体边或面的最大偏差距离（`mm`） |
| `select` | `sw select select`（快捷 `sw select`） | `sw_select` | 设置/追加选择集，或 `--read-only true` 读回用户鼠标选中实体 |
| `select` | `sw select ref-create` | `sw_reference_create` | 从对象句柄生成跨会话持久引用 Base64 |
| `select` | `sw select ref-resolve` | `sw_reference_resolve` | 将持久引用 Base64 还原为当前文档内 COM 对象句柄 |
| `select` | `sw select api-search` | `sw_api_search` | 分页检索主 API 与七大官方分析插件接口、方法、属性与枚举 |
| `select` | `sw select api-describe` | `sw_api_describe` | 获取接口/枚举完整成员签名、参数类型、out/ref 标记与官方文档链接 |
| `select` | `sw select api-invoke` | `sw_api_invoke` | 对 COM 句柄执行属性读写或方法调用（原生 SI 单位） |
| `select` | `sw select array-read` | `sw_array_read` | 分页读取超过 200 项的数组返回句柄 |

</details>

<details>
<summary><strong>展开查看全部 26 项工艺检查、公差链、仿真与工程核算命令映射</strong></summary>

<br />

| 分组 | CLI 命令 | 兼容旧名 | 核心能力与引擎 |
|---|---|---|---|
| `inspect` | `sw inspect dfm` | `sw_dfm_check` | 全维度 DFM 检查（`all` / `cnc` / `injection_mold` / `sheet_metal`），原生 B-rep + 射线 |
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
| `inspect` | `sw inspect tolanalyst` | `sw_tolanalyst` | 1D/3D 公差叠加（WC/RSS/MRSS/Cp/Cpk/Yield，原生或内置公差链引擎） |
| `sim` | `sw sim fea` | `sw_simulation` | 读取 Simulation 算例列表、网格统计、材料、约束/载荷、云图与句柄 |
| `sim` | `sw sim fea-setup` | `sw_simulation_setup` | 创建/激活/删除静力、模态、屈曲、热算例并配置材料与边界 |
| `sim` | `sw sim fea-run` | `sw_simulation_run` | 划分网格（`solid`/`shell`/`beam`/`mixed`）并执行 FEA 求解 |
| `sim` | `sw sim fea-results` | `sw_simulation_results` | 读取应力/位移/应变/安全系数/支反力/模态/屈曲/温度并激活云图 |
| `sim` | `sw sim fea-advanced` | `sw_simulation_advanced` | 跌落、非线性、动力学、疲劳、压力容器、拓扑与设计优化 7 类高级算例 |
| `sim` | `sw sim motion` | `sw_motion` | 读取装配体运动算例类型、时长、帧率、特征元素与句柄 |
| `sim` | `sw sim motion-setup` | `sw_motion_setup` | 配置 Animation / Basic / Analysis 及马达、引力、弹簧、阻尼、接触与外力 |
| `sim` | `sw sim motion-run` | `sw_motion_run` | 求解并提取位移、质心、速度、加速度、力矩、功率与支反力时序 |
| `sim` | `sw sim flow` | `sw_flow` | 管理会话水热估算项目，或通过 `native_read` / `native_sync` 读写并回读原生工程参数（全 SI） |
| `sim` | `sw sim flow-setup` | `sw_flow_setup` | 设置会话边界、工程目标与网格偏好（仅用于会话估算，不生成实际 CFD 网格） |
| `sim` | `sw sim flow-run` | `sw_flow_run` | 运行内置水热估算，或显式传 `--native-existing-project true` 求解已保存原生活动工程（两条路径隔离） |
| `sim` | `sw sim plastics` | `sw_plastics` | 检索 `File.MAL` 材料库、内置注塑估算，或通过 `prc_read` / `prc_sync` 读写 `.PRC` 工艺文件副本（不改原文件） |
| `sim` | `sw sim costing` | `sw_costing` | 机加工/钣金/注塑/铸造/3D打印/结构件成本分解（`sldcostingapi` / `brep_costing`） |
| `sim` | `sw sim sustainability` | `sw_sustainability` | 碳足迹、总能耗、酸化与富营养化四指标及材料对比（`sustainability` / `lca_native`） |

</details>

---

## 配套 Skill

仓库内置渐进式披露 Agent Skill（`skills/solidworks/`），将本项目的命令行套路、建模规范、FDM 3D 打印公差标准与交付纪律按领域拆分为精简入口 + 5 份按需参考文档，避免单次注入冗长规则。

### 多宿主一键同步

使用内置 `sw skill` 命令自动管理本机全部 AI 编程宿主（自动识别软链 / 目录联接并去重）：

```powershell
sw skill status                     # 查看内置 Skill 与各宿主同步一致性
sw skill sync --target auto         # 同步至本机全部已检测到的 Agent 宿主目录
sw skill install --target claude    # 安装至指定宿主（支持逗号分隔或自定义路径）
sw skill uninstall --target cursor  # 从指定宿主移除
```

| 宿主标识（`--target`） | 默认同步路径 |
|---|---|
| `antigravity` | `~/.gemini/config/skills/solidworks` |
| `claude` | `~/.claude/skills/solidworks` |
| `codex` | `~/.codex/skills/solidworks` |
| `agents` | `~/.agents/skills/solidworks` |
| `cursor` | `~/.cursor/skills/solidworks` |
| `<path>` | 任意自定义目录路径 |

### 渐进式参考文档结构

| 文件 | 职责与加载时机 |
|---|---|
| [SKILL.md](skills/solidworks/SKILL.md) | 精简总入口：环境自检、三层 CLI 探索、Daemon 与 `sw batch`、双模式交付铁律与路由索引 |
| [references/3d-print.md](skills/solidworks/references/3d-print.md) | FDM 3D 打印规范（`280×280×280mm`、壁厚/悬垂、榫卯/六边形孔、紧配 `+0.20mm` / 滑配 `+0.35~0.40mm`、目录保存） |
| [references/parts-and-batch.md](skills/solidworks/references/parts-and-batch.md) | 机械零件、草图样条、解析导引/扭转、`sw batch` 实战与精密验收阈值 |
| [references/assemblies.md](skills/solidworks/references/assemblies.md) | 装配插入、组件上下文映射、配合自由度、变换矩阵与完整干涉检查 |
| [references/analysis-and-sim.md](skills/solidworks/references/analysis-and-sim.md) | `inspect`（12 项）与 `sim`（14 项）分析仿真命令速查、双引擎与估算/原生边界 |
| [references/api-escape-hatch.md](skills/solidworks/references/api-escape-hatch.md) | 只读选集、持久引用、底层 COM `api-search/describe/invoke`、SI 单位陷阱与弹窗恢复 |

---

## 实机验证与兼容性

### 版本支持矩阵

单套源码按目标机实际安装的 SOLIDWORKS 主版本分别构建，禁止跨版本混用二进制产物。历史 1.0.0 验收仅对应旧 44 工具基线；完整边界与分版本构建流程见 [docs/compatibility.md](docs/compatibility.md)。

| 目标版本 | Interop 主版本 | ProgID 后缀 | 状态 |
|---|:---:|:---:|---|
| **SOLIDWORKS 2025** | `33` | `.33` | **基线支持**（SW Premium 2025 SP5.0 `33.5.0.53` 全量 14 套件实机通过） |
| **SOLIDWORKS 2026** | `34` | `.34` | **实验支持**（同源码分版本构建与 Interop 强校验，须在目标机独立复验） |

### SW 2025 SP5 实机复验摘要

当前分支在 Windows x64、SOLIDWORKS Premium 2025 SP5.0、`.NET 10` 与 Python 3.13 上完成了完整实机回归与发布审计，**所有几何与体积容差均未放宽**（详细数据见 [docs/verification.md](docs/verification.md)）：

| 验证项 | 状态 | 核心实测结果 |
|---|:---:|---|
| 离线单测（`tests/Offline`） | 通过 | `42 / 42`（版本 Profile、内置 Flow、不可读参数拒绝、`VT_VOID` 与 `-Embedding` 守卫） |
| 发布门禁与兼容套件（`release_pipeline.py` / `compatibility.py`） | 通过 | 70 工具 / 14 套件校验 + `11 / 11` 隔离与跨版本拦截测试 |
| Flow 原生专项实机（`tests/flow_native.py`） | 通过 | COM `-Embedding` 防崩溃守卫 `7 / 7` + 常规冷启动（`native_read` / `native_sync` / `sw_flow_run`）`16 / 16` |
| 全量 14 套件回归（`scripts/verify.ps1`） | 通过 | **1,231 / 1,231** 断言 · **70 / 70** 工具覆盖 · 11,070 次调用 · `fullAcceptancePassed=true` |
| 独立 OCCT 双版本 STEP 精度复核 | 通过 | `cadquery-ocp 8.0.1.1.0` & `7.9.3.1.1` 双全绿；30 项可比 STEP 体积最大差 `0.000e+00 mm³`（容差 `1e-4 mm³`） |
| 发布审计（`scripts/audit-release.py`） | 通过 | `392 / 392` 检查 · `passed=true`（绑定二进制 SHA-256、源码、实测产物与全部文档链接） |
| CLI / Daemon 端到端（`tests/cli_e2e.py`） | 通过 | `24 / 24`（含 README 与 Skill 全部 `sw` 命令及 flag 与实际 CLI 100% 匹配校验） |

### 快速复验命令

```powershell
dotnet run --project tests/Offline
python tests/release_pipeline.py
python tests/protocol.py --dll .\artifacts\server\SolidworksMcp.dll --output "$PWD\test-results\protocol"
python tests/cli_e2e.py
```

---

## 工程边界与交付纪律

> [!IMPORTANT]
> **验证而非假设**：命令返回 `ok: true` 仅代表调用成功，不足以证明模型正确。正式交付前必须通过 `sw view validate`、`sw view geometry`、`sw asm interference` 与 `sw view capture` 落盘截图交叉核验。

- **严格单位隔离**：高层建模命令默认使用 `mm / deg`；`sw sim flow*`、`sw sim plastics` 与底层 `sw select api-invoke` 原生使用 SI 国际单位（`m / rad / kg / Pa / K`），严禁混用。
- **估算与原生求解器隔离**：`sw sim flow*` 与 `sw sim plastics` 明确区分内置工程估算路径与原生插件路径；估算结果不得冒充原生求解器验收结论，`native_sync` 与 `prc_sync` 不会自动保存文档或触发求解。
- **精度机制与显式模式**：同轴圆锥体采用实际 B-rep 圆边界有向积分；复杂交叉孔默认 `--precise true` 在临时副本上细分周期面（验收体积绝对容差 `1e-4 mm³`）；`sectionwise`、`analytic`、`polynomial` 均为具有明确边界条件的显式构造模式。
- **双模式交付纪律**：
  - **后台离线托管**：交付前须执行 `sw doc close --document <doc> --release-process true` 关闭目标文档并仅尝试退出本会话启动的空闲 SW 实例（核查 `processReleased` / `releaseWarning`），释放文件独占锁。
  - **人机实时协同**：附着用户已打开窗口配合画图时，原地保存后保持用户的文档与窗口打开，不擅自清空用户鼠标选择集。
- **非事务与弹窗处置**：多步建模（含 `sw batch`）非事务，中途失败时先读回模型状态再修补；疑似弹窗阻塞时通过 `sw doc status` 绕过 COM 队列只读探查，禁止盲目重发同一写操作。

---

## 文档与目录导航

### 核心文档

| 分类 | 文档 | 内容简介 |
|---|---|---|
| **架构与工具** | [docs/architecture.md](docs/architecture.md) · [docs/tools.md](docs/tools.md) | STA COM 调度、句柄生命周期、数据流与 70 项工具详细定义 |
| **兼容与验证** | [docs/compatibility.md](docs/compatibility.md) · [docs/verification.md](docs/verification.md) · [docs/production-readiness.md](docs/production-readiness.md) | SW 2025/2026 分版本策略、完整实机证据与正式准入范围 |
| **高级建模与精度** | [docs/precision.md](docs/precision.md) · [docs/guided-modeling.md](docs/guided-modeling.md) · [docs/freeform-modeling.md](docs/freeform-modeling.md) | 细分积分、解析导引、三次样条与受控扭转的算法边界 |
| **Skill 与部署** | [docs/modeling-skill.md](docs/modeling-skill.md) · [AGENT_DEPLOYMENT.md](AGENT_DEPLOYMENT.md) · [deployment/README.md](deployment/README.md) · [docs/portability.md](docs/portability.md) | Skill 编排说明、离线分发目录导出与传统 stdio MCP 接入 |
| **排错与变更** | [docs/troubleshooting.md](docs/troubleshooting.md) · [CHANGELOG.md](CHANGELOG.md) · [startup-optimization/README.md](startup-optimization/README.md) | 常见故障排查、版本演进记录与 SW 冷启动提速独立实验资料 |

### 仓库目录

```text
Solidworks-MCP/
├── src/
│   ├── SolidworksMcp/        # C# 薄 CLI（含 doctor/skill）、热命名管道 Daemon、批处理引擎、SW 2025/2026 兼容层与 COM 调度
│   └── SwLauncher/           # ~27 KB 零外部依赖原生 Win32 启动器源码（sw_launcher.c）
├── skills/
│   └── solidworks/           # 渐进式披露 Agent Skill 源码（SKILL.md + 5 份按需参考文档）
├── scripts/
│   ├── install-cli.ps1       # 源码一键构建、部署统一应用目录、注册 sw.exe 并多宿主同步 Skill
│   ├── install-remote.ps1    # GitHub Releases 一键在线 / 离线安装器（自动探测年份与 .NET 10，校验 SHA-256）
│   ├── pack-release.ps1      # 发行打包脚本（输出 standalone / lite / 纯 Skill Zip 与 SHA256SUMS.txt）
│   ├── build.ps1             # 按目标年份（2025/2026）与锁定依赖编译至 artifacts/server/
│   ├── build-launcher.ps1    # 编译并校验 x64 原生 sw.exe 启动器
│   ├── verify.ps1            # 顺序执行真实实机多套件回归测试
│   └── audit-release.py      # 发布审计脚本（校验二进制、源码、实测产物与文档链接）
├── deployment/               # 独立分发目录导出脚本与面向终端用户的双击安装/卸载器
├── docs/                     # 架构、兼容性、工具规范、精度边界、实机证据与故障排除文档
├── tests/                    # Offline 离线单测、cli_e2e.py 端到端测试及 14 套实机回归套件
└── startup-optimization/     # SOLIDWORKS 主程序冷启动提速实验与原始数据（独立资料）
```

---

## 开源协议与声明

本项目基于 [MIT License](LICENSE) 开源。项目代码与相关文档仅供学习与工程研究使用；运行所需的 SOLIDWORKS 主程序、Interop 组件及各类模板均需由用户自行在本机合法获取并授权使用。如有侵权，请通过 GitHub Issue 或联系 `1191058133@qq.com` 告知下架。
