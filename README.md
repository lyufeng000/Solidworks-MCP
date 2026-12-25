# Solidworks CLI + Skill（原 Solidworks MCP）

让安装了 SOLIDWORKS 的 Windows 电脑上的 AI Agent，通过**极速薄 CLI（`sw`）+ 热命名管道守护进程（Named Pipe Daemon）+ 渐进式披露 Skill** 精确创建、检查、仿真和修改模型。当前版本已全面从常驻上下文的 MCP 工具清单升级为 **CLI + Skill** 架构，零上下文常驻开销，同时 **100% 保留全部 70 项底层能力**与 `sw mcp` 隐藏兼容入口。

本分支共用一套源码，支持按本机安装的 **SOLIDWORKS 2025（基线）和 2026（实验支持）分别构建**，并在构建、启动与连接阶段校验 Interop 主版本。历史 1.0.0 验收仅对应旧 44 工具二进制；完整版本边界与复验要求见 [版本选择、测试与功能边界](docs/compatibility.md)。

本机 SOLIDWORKS 2025 SP5 下，底层 `ApiCatalog` 共接入主 API 与七大官方分析插件 Interop（`cosworks`、`swmotionstudy`、`gtswutilities`、`sldcostingapi`、`sustainability`、`dsgnchk`、`swdimxpert`），开放 **694 个接口、10,835 个方法、4,481 个属性、1,409 组枚举**给通用 COM 逃生舱。这些属于元数据覆盖数，不代表所有接口已逐项实机验证。

运行仍直接使用本机已安装的 SOLIDWORKS、模板及许可证。本项目不修改 SW 安装文件，不复制建模内核，不预加载 SW；仅在执行 `sw doc connect --launch true` 时才允许启动新 SOLIDWORKS 实例。

## 架构亮点

1. **三层渐进式披露（零 Daemon 启动、零 SW 加载）**：
   - `sw --help`：仅列出 10 个一级命令组与全局选项，绝不把 70 个工具定义全塞进上下文；
   - `sw <group> --help`：列出该分组子命令；
   - `sw <group> <action> --help` / `sw schema <group> <action>` / `sw search <keyword>`：按需查询精确参数、kebab-case flag、默认值与示例。
2. **极速薄 CLI + 热命名管道守护进程**：
   - CLI 客户端仅负责解析参数并通过 Windows 命名管道与 Daemon 通信，不初始化 Host 也不预加载 Interop；
   - 首次执行业务命令自动静默后台拉起 `sw daemon serve`，常驻保持 COM 连接与句柄池，热查询延迟低至百毫秒级，默认空闲 30 分钟优雅退出（绝不强杀用户打开的 SW）。
3. **SW 2025 / 2026 分版本构建与会话隔离**：
   - `scripts/build.ps1` 与 `scripts/install-cli.ps1` 按安装目录校验 9 个 Interop 主版本（`33` -> 2025、`34` -> 2026）并生成 `sw-target.json`；
   - Daemon 与 MCP 入口在加载 Interop 时强制核对主版本，多版本共存时拒绝混用；`sw doc capabilities` 返回 `compatibility` 目标版本与插件注册状态。
4. **声明式批处理（`sw batch`）**：
   - 单次提交多步建模流程（`--file` / `--stdin` / `--json`），在 Daemon 内零往返连续执行，支持 `$stepId.field` / `$prev.field` / `${stepId.field}` 动态插值。
5. **截图零 Base64 污染**：
   - `sw view capture` 默认将 PNG 落盘至 `D:\Data\.temp\sw-captures\`（可通过 `--out` 指定），stdout 仅返回精简 JSON（`path` / `format` / `width` / `height` / `view` / `bytes`），不向上下文倾倒大段 Base64。
6. **渐进式披露配套 Skill（`skills/solidworks/`）**：
   - 精简总入口 [SKILL.md](skills/solidworks/SKILL.md) + 5 份按需加载参考文档，融合完整机械建模、FDM 3D 打印 DFM 与公差规范、装配干涉、26 项分析仿真速查及底层 COM 逃生舱。

## 快速安装与构建

需要 Windows x64、PowerShell 7、可正常启动的 SOLIDWORKS（2025 或 2026）、.NET 10 SDK（构建）及 .NET 10 Desktop Runtime（运行；支持自动检测 `dist/` 自带私有运行时兜底）。

在 PowerShell 中一键构建、安装全局 `sw` 命令并同步全局 Skill：

```powershell
# 在仓库根目录运行；SW 2026 环境可加 -TargetYear 2026
.\scripts\install-cli.ps1
```

若 SOLIDWORKS 安装路径不同或需显式指定目标年份：

```powershell
.\scripts\install-cli.ps1 -TargetYear 2025 -SwInstallDir 'D:\Applications\SOLIDWORKS'
```

脚本会自动完成：
1. 优雅停止旧 Daemon 并调用 `scripts\build.ps1` 构建与校验目标版本（生成 `artifacts\server\sw-target.json`），随后部署运行本体到 `%USERPROFILE%\.local\apps\solidworks\`（与源码仓库解耦）；
2. 在用户 PATH 目录（默认 `%USERPROFILE%\.local\bin\sw.exe`）生成原生 Win32 转发器（自动注入默认 `SW_INSTALL_DIR` / `DOTNET_ROOT`，无损透传命令行、stdin/stdout 与退出码），并自动将 `%USERPROFILE%\.local\bin` 加入用户 PATH；
3. 镜像同步 `skills\solidworks\` 到 `%USERPROFILE%\.gemini\config\skills\solidworks\`。

安装完成后可在任意目录验证：

```powershell
sw --help
sw daemon status
sw search fillet
```

> 常用脚本开关：`-TargetYear 2025|2026`、`-SkipBuild`（跳过编译直接安装/同步 Skill）、`-SkipSkillSync`（仅安装 CLI）、`-BinDir <dir>`、`-SkillsDir <dir>`、`-DotnetRoot <dir>`。
> 如仍需生成传统 stdio MCP 客户端配置（调用 `SolidworksMcp.dll mcp`）或导出离线分发目录，见 [AGENT_DEPLOYMENT.md](AGENT_DEPLOYMENT.md)、[deployment/README.md](deployment/README.md) 与 [docs/portability.md](docs/portability.md)。

## CLI 快速上手

### 1. 标准探索与连接流程

```powershell
# 探测已有 SW 实例（默认不弹窗，跳过空窗口直连用户活动实例）
sw doc connect --launch false
sw doc list

# 按需离线新建零件
sw doc connect --launch true
sw doc new --kind part
```

### 2. 传参规则与退出码

- **参数命名**：所有参数默认支持 `--kebab-case`（如 `--depth-mm 20`、`--read-only true`、`--require-add-in false`），同时兼容 `--camelCase`。
- **布尔与数组**：布尔支持 `--flag` / `--flag true|false` / `--no-flag`；数组支持 JSON 字符串或逗号分隔（如 `--entities sw:1,sw:2`、`--translation-mm 0,0,0`）。
- **混合输入**：支持 `--json '{...}'` / `--json-file <path>` / `--stdin` 与命令行 flags 混用（命令行 flags 优先覆盖）。
- **输出与退出码**：stdout 永远只输出干净 JSON（`--help` 除外），诊断日志走 stderr。退出码：`0` 成功、`1` 执行/COM 错误、`2` 参数/用法错误、`3` 守护进程/管道连接错误。
- **兼容入口**：`sw call <legacy_sw_name>` 可直通任意旧版 `sw_*` 工具名；`sw mcp`（或 `dotnet SolidworksMcp.dll mcp`）保留 stdio MCP 兼容模式；`sw --catalog-stats` 输出 Interop 元数据统计。

### 3. `sw batch` 批处理示例

```powershell
Get-Content -Raw .\plate.json | sw batch --stdin
```

```json
{
  "stopOnError": true,
  "steps": [
    { "id": "doc", "cmd": "doc new", "args": { "kind": "part" } },
    { "id": "sk", "cmd": "sketch begin", "args": { "document": "$doc.document", "planeIndex": 1 } },
    { "id": "rect", "cmd": "sketch entities", "args": { "document": "$doc.document", "entities": [{ "kind": "rectangle", "start": [-20, -15], "end": [20, 15] }] } },
    { "id": "def", "cmd": "sketch fully-define", "args": { "document": "$doc.document" } },
    { "id": "end", "cmd": "sketch end", "args": { "document": "$doc.document" } },
    { "id": "boss", "cmd": "feature extrude", "args": { "document": "$doc.document", "sketch": "$prev.feature.ref", "depthMm": 10 } },
    { "id": "val", "cmd": "view validate", "args": { "document": "$doc.document", "precise": true } }
  ]
}
```

## 命令组与 70 项能力总览

### 10 个一级命令组

| 命令组 | 数量 | 核心职责 |
|---|---:|---|
| `daemon` | — | 守护进程管理：`status` / `start [--idle-minutes N]` / `stop` / `restart` / `serve` |
| `doc` | 9 | 会话连接、多实例状态探针、文档新建/打开/激活/保存/导出/受控关闭 |
| `sketch` | 8 | 二维草图开关、基础图元（支持 `--infer-relations`）、三次 B-spline、几何关系、驱动尺寸与完全定义 |
| `feature` | 10 | 特征树查询、参考基准面、拉伸、旋转、圆角、倒角、一/二维阵列、扫描与放样 |
| `asm` | 6 | 装配组件插入、位姿列表、变换矩阵、上下文实体映射、基础配合与全装配干涉 |
| `view` | 4 | 落盘 PNG 截图（无 base64 刷屏）、实体/面/边枚举、重建与精确体积包围盒核验、曲线偏差采样 |
| `select` | 7 | 只读/写入选择集（快捷 `sw select`）、持久引用、`api-search/describe/invoke` 通用 COM 与大数组分页 |
| `inspect` | 12 | DFM、倒扣、对称、几何缺陷、壁厚、双零件对比、拔模、孔同轴、曲率、Design Checker、DimXpert、TolAnalyst |
| `sim` | 14 | Simulation 有限元与高级算例、Motion 多体动力学、Flow 估算与受控参数同步、Plastics 估算与 PRC 读写、Costing、Sustainability |
| `batch` | — | 声明式多步批处理与 `$stepId.field` / `$prev.field` / `${stepId.field}` 动态插值 |

### 全部 70 项命令精确映射

#### 1. 核心建模、装配、核验与通用 API（44 项）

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

#### 2. 工艺检查、公差链、仿真与工程核算（26 项）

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

## 配套 Skill 目录结构（`skills/solidworks/`）

| 文件 | 定位 |
|---|---|
| [SKILL.md](skills/solidworks/SKILL.md) | 精简总入口：触发条件、三层 CLI 探索、Daemon 与 `sw batch`、双模式交付纪律与索引 |
| [references/3d-print.md](skills/solidworks/references/3d-print.md) | FDM 3D 打印建模规范（`280×280×280mm`、壁厚/悬垂、榫卯/六边形孔、紧配 `+0.20mm` / 滑配 `+0.35~0.40mm`、保存目录） |
| [references/parts-and-batch.md](skills/solidworks/references/parts-and-batch.md) | 机械零件、草图样条、解析导引/扭转、`sw batch` 实战与精密验收阈值 |
| [references/assemblies.md](skills/solidworks/references/assemblies.md) | 装配插入、组件上下文映射、配合自由度、变换矩阵与完整干涉检查 |
| [references/analysis-and-sim.md](skills/solidworks/references/analysis-and-sim.md) | `inspect`（12 项）与 `sim`（14 项）分析仿真命令速查、双引擎及估算/原生边界 |
| [references/api-escape-hatch.md](skills/solidworks/references/api-escape-hatch.md) | 只读选集、持久引用、底层 COM `api-search/describe/invoke`、SI 单位陷阱与故障恢复 |

## 文档与目录

| 路径 | 内容 |
|---|---|
| `src/SolidworksMcp/` | C# 薄 CLI、热命名管道 Daemon、批处理引擎、SW 2025/2026 兼容层、COM 调度与 API 元数据代码 |
| `scripts/install-cli.ps1` | 一键构建、安装全局 `sw.exe` 到 PATH 并同步全局 Skill |
| `scripts/build.ps1` | 按目标版本（2025/2026）与锁定依赖构建本机程序到 `artifacts/server/` |
| `scripts/verify.ps1` | 顺序执行真实实机回归测试 |
| `skills/solidworks/` | 渐进式披露 Agent Skill 源码目录（使用说明见 [docs/modeling-skill.md](docs/modeling-skill.md)） |
| `tests/` | `Offline/` 离线单测、`cli_e2e.py` CLI/Daemon 端到端测试及 `protocol.py`/`compatibility.py`/`flow_native.py`/`native_prc.py` 等回归套件 |
| [docs/compatibility.md](docs/compatibility.md) | SW 2025 / 2026 分版本构建、原生/估算隔离边界与复验命令 |
| `docs/` | 详细工具文档、架构设计、导引/自由曲面建模、精度边界与故障排除 |
| `startup-optimization/` | SW 主程序冷启动提速实验与原始数据（独立资料，见 [startup-optimization/README.md](startup-optimization/README.md)） |
| `deployment/` | 独立分发目录导出脚本与说明（见 [AGENT_DEPLOYMENT.md](AGENT_DEPLOYMENT.md) 与 [deployment/README.md](deployment/README.md)） |

## 复验

离线与 CLI 端到端基础验证：

```powershell
dotnet run --project tests/Offline
python tests/release_pipeline.py
python tests/protocol.py --dll .\artifacts\server\SolidworksMcp.dll --output "$PWD\test-results\protocol"
python tests/cli_e2e.py
```

完整实机多套件回归与发布审计流程见 [docs/compatibility.md](docs/compatibility.md) 与 [docs/verification.md](docs/verification.md)。

## 精度策略与使用边界

- **单位约定**：高频建模命令默认 `mm / deg`；`sw sim flow*`、`sw sim plastics` 与底层 `sw select api-invoke` 原生使用 SI（`m / rad / kg / Pa / K`），不得混用。
- **验证而非假设**：命令返回 `ok: true` 不足证明模型正确；必须通过 `sw view validate`、`sw view geometry`、`sw asm interference` 与 `sw view capture` 落盘截图确认。
- **估算与原生隔离**：`sw sim flow*` 与 `sw sim plastics` 明确区分内置工程估算与原生插件路径；估算结果不可冒充原生求解器验收结论，`native_sync` 与 `prc_sync` 不自动保存或触发求解。
- **精度机制**：同轴圆锥体采用实际 B-rep 圆边界有向积分；复杂交叉孔默认 `--precise true` 在临时副本上细分周期面（验收体积绝对容差 `1e-4 mm³`）。`sectionwise`、`analytic`、`polynomial` 均为有边界的显式构造模式。
- **双模式交付**：
  - **后台离线托管**：交付前必须调用 `sw doc close --document <doc> --release-process true` 关闭目标文档并仅尝试退出本会话启动的空闲 SW 实例（核查 `processReleased` / `releaseWarning`），防止文件独占锁；
  - **人机实时协同**：附着用户已打开窗口配合画图时，原地保存后保持用户的文档与窗口打开。
- **非事务与弹窗**：多步建模（含 `sw batch`）非事务，失败时先查模型实际状态再修补；疑似弹窗阻塞时用 `sw doc status` 无阻塞探查，禁止并发盲目重发同一写操作。

## 开源协议与声明

本项目基于 [MIT License](LICENSE) 开源。项目代码与相关文档仅供学习交流使用；运行所需的 SOLIDWORKS 主程序、Interop 组件及各类模板均需由用户自行在本机合法获取并授权使用。如有侵权，请通过 GitHub Issue 或联系 `1191058133@qq.com` 告知下架。
