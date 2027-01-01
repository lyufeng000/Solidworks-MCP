---
name: solidworks
description: 使用本机 `sw` CLI（极速薄客户端 + 热命名管道守护进程）驱动 SOLIDWORKS 完成机械零件建模、FDM 3D 打印建模与配合校准、装配体定位与干涉检查、工艺/DFM/公差分析、有限元/运动/流体/注塑仿真、半成品人机协同修改及底层 COM API 调用。凡涉及创建、修改、检查、仿真或导出 SOLIDWORKS 模型（.sldprt/.sldasm/.step/.stl/.3mf）时触发；也用于安装、检查或更新配套 sw CLI 和 Skill。纯 CAD 理论问答不触发。
metadata:
  compatibility: Windows x64, SOLIDWORKS 2026 and matching sw CLI. Use PowerShell 7 x64 for updates.
  author: lyufeng000
  version: "2.2.7"
---

# SOLIDWORKS 建模与工程分析（CLI 工作流）

通过全局 `sw` 命令驱动本机 SOLIDWORKS。所有业务命令自动通过 Windows 命名管道连接并按需拉起后台热守护进程（Daemon），stdout 仅输出干净 JSON，诊断日志走 stderr；退出码：`0` 成功、`1` 执行/COM 错误、`2` 参数/用法错误、`3` 守护进程/管道连接错误。`ok: true` 仅说明调用成功。按任务交付数值读回、适当视图和未验证事项。

## 0. 首次使用与环境检查

在 SOLIDWORKS 所在的 Windows 机器上操作。首次部署、环境异常或用户要求检查时，使用本 Skill 目录中的脚本。将 `<skill-dir>` 替换为实际绝对路径。

```powershell
pwsh -NoProfile -File "<skill-dir>\scripts\setup.ps1" -Check -Json
```

- `-Check` 只读、离线。核对 `ok`、`ready`、`cli.path` 和版本。首次安装需用户授权。仅 `install_cli` 使用 `-Install`。对已有安装使用[更新与恢复](references/installation.md#更新与恢复)。
- 每次会话首次使用已安装的 2.1.0 及以上 CLI 时，运行一次 `sw update agent`。用户要求离线或仅做本机检查时跳过。默认 `notify` 最多每 24 小时查一次远端。仅当 `nextAction=apply_update` 时提示当前版本和兼容版本。更新无需阻塞原任务。
- 用户明确要求更新时先运行 `sw update plan`，确认目标符合请求后运行 `sw update apply`。仅在用户明确授权持续自动维护后使用 `auto`。不要自动接管无清单安装、改动外部 Skill 或启用测试渠道。
- `wait_until_idle` 表示有活动进程。保留会话，空闲时重试。更新失败时核实原版本可用再继续，报告失败原因。`requiresMcpReconnect=true` 时提醒用户重连，说明直接指定旧 DLL 的配置不会跟随切换。不要通过界面操作进行更新。

使用 2.2.0 起提供的原生专项扩展前，用 `sw doc capabilities` 核对 `actionSupport`。TolAnalyst 的 `solve` 只支持串联平面尺寸链。Plastics 的 `batch` 只生成任务文件。仅凭任务文件、预检通过或已有结果，不能报告本轮求解成功。详见[原生工作流](references/native-workflows.md)。

## 1. 三层渐进式命令探索（零 Daemon 冷开销）

严禁臆造子命令、flag 或枚举值；所有帮助与检索在本地毫秒级返回，不启动 Daemon 也不加载 SOLIDWORKS：

```powershell
sw --help                        # 第 1 层：查看 10 个一级命令组与全局选项
sw <group> --help                # 第 2 层：查看该分组全部子命令
sw <group> <action> --help       # 第 3 层：查看具体命令完整参数、类型、默认值与示例
sw schema <group> <action>       # 获取机器可读 JSON Schema（兼容 sw schema <legacy_sw_name>）
sw search <keyword>              # 按关键词跨全部 91 项能力检索对应命令
sw doctor                        # 只读检查本机 SW、Interop、三桥接组件、运行时与 Skill 同步状态
sw skill status                  # 检查内置 Skill 与各 Agent 宿主目录同步状态
```

下列命令组包含 91 项工具及守护进程和批处理命令。
- `daemon`：守护进程管理（`status` / `orphans` / `start` / `stop` / `restart` / `serve`，支持 `--idle-minutes N`）
- `doc`（16）包含会话与文档、Tier 3 常驻桥接/撤销/追踪、无头文档读写、插件、工程图和标注、事件与工具调用记录。可用操作为 `drawing` / `drawing-annotation` / `events` / `headless` / `bridge` / `coverage` / `capabilities` / `addins` / `connect` / `status` / `list` / `new` / `open` / `activate` / `save` / `close`。
- `sketch`（8）包含二维草图、三维点线、样条、几何关系、驱动尺寸和完全定义。可用操作为 `begin` / `entities` / `spline` / `relation` / `dim-add` / `dim-set` / `fully-define` / `end`。
- `feature`（12）包含三维特征、ScanTo3D 网格拟合与已有特征读取。可用操作为 `list` / `plane` / `extrude` / `revolve` / `fillet` / `chamfer` / `linear-pattern` / `circular-pattern` / `sweep` / `loft` / `recognize` / `scan`。
- `asm`（8）包含组件定位、配合与干涉检查、Toolbox、Routing。可用操作为 `add` / `list` / `transform` / `entity` / `mate` / `interference` / `routing` / `toolbox`。
- `view`（5）包含视图、几何与精度核验、Visualize 渲染与动画。可用操作为 `visualize` / `capture` / `geometry` / `validate` / `curve-check`。
- `select`（7）包含选择集、持久引用与通用 COM 查询及调用。可用操作为 `select` / `ref-create` / `ref-resolve` / `api-search` / `api-describe` / `api-invoke` / `array-read`。
- `inspect`（15）包含Inspection、DFMXpress、几何与工艺分析、DimXpert、TolAnalyst。可用操作为 `inspection` / `dfmxpress` / `dfm` / `undercut` / `symmetry` / `geometry-analysis` / `thickness` / `compare` / `draft` / `hole-alignment` / `curvature` / `design-checker` / `dimxpert` / `tol-study` / `tolanalyst`。
- `sim`（20）包含Simulation、Motion、Flow、Plastics、CAM、Costing、Sustainability。可用操作为 `cam` / `flow-feature` / `flow-results` / `flow-project` / `motion-legacy` / `fea` / `fea-setup` / `fea-run` / `fea-results` / `fea-advanced` / `motion` / `motion-setup` / `motion-run` / `flow` / `flow-setup` / `flow-run` / `plastics-study` / `plastics` / `costing` / `sustainability`。
- `batch`：声明式批处理（`sw batch --file <path>` / `--stdin` / `--json '<json>'`）

**工具状态与调用范围**

47 个工具已通过指定用例复验，2.2.3 移除了它们的实验性标记。`data.experimental.pendingTools` 为空数组。按常规流程调用这些工具并核对结果。使用其他版本时，以 `sw doc capabilities` 返回的状态为准。

- **Document Manager 缺少独立 API 许可时不可用。** 先检查 `sw doc capabilities` 的 `data.availability.sw_docmgr`。若 `available=false`，跳过无头读写和缩略图导出。任务允许启动 SOLIDWORKS 时可用 `sw doc open`。
- **Sustainability 为实验性功能。** 使用 `sw sim sustainability` 时报告返回的 `engine`。区分内置估算 `lca_native` 和原厂结果 `sustainability_addin`。

[工程图、原生插件与事件](references/native-workflows.md) 列出各动作的实际支持范围。按 `data.actionSupport` 核对支持的动作。对 `data.experimental.pendingActions` 和 `data.experimental.pendingScenarios` 列出的动作或场景，先用样件核验。同一工具的其他操作可按常规流程调用。未实现动作不可执行，不得用界面操作补齐。收到 `FEATURE_NOT_IMPLEMENTED` 时停止该动作，说明缺失能力。不得用鼠标、键盘、控件操作或人工代做补齐步骤，不得把独立估算写成原厂求解。

**SOLIDWORKS 2026**　自动化新建或打开文档时，优先使用空实例。CLI 临时停用已加载的 CAM，以避免原生退出。通过同一会话关闭最后一个文档后确认 `camRestoreWarning` 为空。若在界面关闭文档或重启了守护进程，检查 `sw doc addins`，必要时在空实例执行 `sw doc addins --action restore_cam`。保留 CAM 新建零件可用 `sw doc new --kind part --keep-cam true`，不要在有未保存工作的实例测试装配体创建。

**传参规则**：参数默认 `--kebab-case`（同时兼容 `--camelCase`）；布尔支持 `--flag`、`--flag true/false`、`--no-flag`；字符串数组支持 JSON 数组或重复传参（如 `--entities '["<ref1>","<ref2>"]'` 或 `--entities <ref1> --entities <ref2>`），数值数组支持 JSON 数组或逗号分隔（如 `--position-mm 10,20,0`）；支持 `--json` / `--json-file` / `--stdin` 与命令行 flags 混合（flags 优先覆盖）。应急兼容直通：`sw call <legacy_sw_name>`。

## 2. 守护进程与 `sw batch` 批处理套路

- **热守护进程（Daemon）**：首次执行任意业务命令时自动在后台静默拉起 `sw daemon serve`，常驻持有 COM 连接与句柄池（默认空闲 30 分钟优雅退出，不强杀用户 SW）。常用维护：`sw daemon status` / `sw daemon restart` / `sw daemon stop`。
- **声明式批处理**：连续多步建模优先打包为一次 `sw batch` 在 Daemon 内顺序执行，消除多次进程往返：

```powershell
sw batch --file .\job.json
Get-Content -Raw .\job.json | sw batch --stdin
sw batch --json '[{"id":"c","cmd":"doc capabilities"}]'
```

```json
{
  "stopOnError": true,
  "steps": [
    { "id": "doc", "cmd": "doc new", "args": { "kind": "part" } },
    { "id": "sk", "cmd": "sketch begin", "args": { "document": "$doc.document", "planeIndex": 1 } },
    { "id": "rect", "cmd": "sketch entities", "args": { "document": "$doc.document", "entities": [{ "kind": "rectangle", "start": [0, 0], "end": [40, 30] }] } },
    { "id": "def", "cmd": "sketch fully-define", "args": { "document": "$doc.document" }, "require": { "constrainedStatus": 3 } },
    { "id": "end", "cmd": "sketch end", "args": { "document": "$doc.document" }, "require": { "constrainedStatus": 3 } },
    { "id": "boss", "cmd": "feature extrude", "args": { "document": "$doc.document", "sketch": "$prev.feature.ref", "depthMm": 10 }, "require": { "validation.rebuild": true, "validation.featureIssues": [], "validation.solidBodies": 1 } }
  ]
}
```

- `cmd` 支持 `"<group> <action>"` 或旧名 `"sw_*"`；`args` 兼容 camelCase 与 kebab-case。
- 插值：整值 `"$s1.document"`、`"$prev.feature.ref"`、`"$s2.entities[0].objects[0].ref"` 保留原始 JSON 类型；字符串内嵌用 `"${s1.title}.sldprt"`；引用根默认指向步骤返回的 `data`（兼容 `$s1.data.xxx`）。
- 每个步骤的 `id` 必须唯一，不区分大小写。可用英文字母、数字、下划线和短横线。不要用纯数字或 `prev`。省略时自动分配 `step1` 等名称。
- 在步骤顶层写 `require`。如 `{"constrainedStatus":3}`、`{"acceptance.status":"pass","volumeMm3":{"value":12000,"absTol":0.001}}`。路径相对于本步 `data`。字段缺失或不满足时保留读数，立即停止后续写入，即使 `stopOnError=false` 也会停止。实际操作已执行，检查活动草图后再恢复。
- `phase=preflight` 表示输入检查失败，尚未执行任何步骤。运行时失败时先检查 `failedStep` 和 `results`。已执行的步骤不会自动回滚；需要合并为单个撤销记录时可在对象顶层传 `"atomicUndo": true`（首个建模步骤自动调用 `StartRecordingUndoObject`，结束或异常时安全封口，仍不自动回滚）。
- 句柄绑定当前服务会话。守护进程重启后重新连接并读取文档和实体。禁止手写、截断或复用旧句柄。
- CLI 默认等待业务响应 600 秒。长任务可在启动客户端前设置 `SW_CLI_TIMEOUT_SECONDS`（1 到 86400 秒）。超时或断连后不要重发写请求。运行中的 COM 调用仍可能完成。先用 `sw doc status` 检查窗口，再核对文档和模型。
- 截图请指定新 PNG 文件或目录。CLI 拒绝覆盖已有文件。选择失败后，用 `sw select --document <doc> --read-only true` 核对选择集。
- 内置成本查询返回 `stale=true` 或 `hasAnalysis=false` 时，使用原工艺参数重新执行 `sw sim costing` 的 `analyze` 操作。

## 3. 可见会话与文档归属

**所有 Agent 和子代理禁止使用隐藏实例和独立桌面。** 本规则适用于 CLI、MCP、COM、宏、自编脚本、批处理、调试和验收，包括已在运行的旧版。只能在用户当前交互式默认桌面使用可见、不透明的 SOLIDWORKS 主窗口和工作文档。禁止隐藏启动、`Visible=false`、`DocumentVisible(false, …)`、`KeepInvisible`、透明化、移出屏幕或切换桌面。仅可正常最小化本任务的窗口。不得强制显示或改变用户窗口。正常的零部件透明度、后台 CLI 守护进程、无须启动 SW 的计算及干涉进度静默不受影响。

1. 先执行 `sw doc status`。`status` 不访问 COM（`documentOwnershipChecked=false`），只核对进程和窗口弹窗；多实例时指定 `sw doc connect --process-id <PID>` 或 `--target-document <绝对路径>`（指定 `--target-document` 时仅授权匹配文档，不影响同实例其他文档）。确认没有运行进程后才能用 `sw doc connect --launch true` 正常启动。再执行 `sw doc list`，核对 `authorized`、`external`、`configuration`、活动文档和修改状态。
2. 同实例多文档协同时按文档级边界区分处理：
   - **安全放行**：即使用户在同一实例打开了任务外参考图，仍可直接执行 `sw doc list` 诊断，并对**已授权目标文档**（及其装配引用子模型）执行不切窗口、不改选择集、不重建的只读查询（如 `sw asm list`、`sw feature list`、`sw view geometry`、`sw select --read-only true` 及安全只读 `sw select api-invoke` 质量/重心读取），无需反复确认重连。
   - **自动暂停（不抢焦点）**：如果当前活动窗口位于任务外文档，变更、重建、激活或截图操作会返回 `SW_SESSION_PAUSED`；用户切回已授权文档后即可直接继续，无需重新连接，不得自动重放失败的写请求。
   - **严格阻断**：遇到 `SW_INTERACTIVE_SESSION_REQUIRED`、窗口状态不明、目标句柄已失效（关闭重开或路径变化）、装配体存在与任务外文档共享的未保存修改零件，或试图操作未授权文档时，立即停止后续写操作，不得换桌面、不得代为保存/关闭未授权文档或退出共享进程；需要新增授权目标时，经用户确认后执行 `sw doc connect --process-id <原PID> --target-document <已确认的文档>`。
3. 协同时核对 `runningCommand`、`activeSketch` 和 `selectionCount`。用 `sw select --document <doc> --read-only true` 读取用户选择。仅在获授权后原地保存，保持用户的文档和窗口打开。
4. 单独处理文件时，先核验模型并完成保存和截图。只清理本任务文档。确认无人接手后在原会话执行 `sw doc close --document <doc> --release-process true`。只有 `processReleased=true`、`releasedProcessId` 与本次启动 PID 一致且 `releaseWarning` 为空时，才报告成功释放。
5. 2.2.6 起，用 `sw daemon orphans --pretty` 只读巡检。对照连接时的 `launchTaskId`、进程 PID 和启动时间。`possibleOrphan`、`preserved`、`unconfirmed` 和 `unknown` 都须保留并报告。`untrackedProcessIds` 包括用户和外部脚本实例。服务启动巡检不会接管旧实例。正常停服只尝试退出无人操作、独占、无文档的本会话实例。不要依赖停服代替显式释放。
6. 自编 COM 脚本也必须登记任务标识、来源、原始进程 PID 和启动时间。成功、失败、中断都要检查归属、文档、用户接手和其他任务占用。确认独占且为空才能请求正常退出。记录请求后用原进程句柄确认退出，超时保留记录并报告，不重复请求或强杀。旧版 CLI 没有巡检命令时只读核对系统进程和任务日志。

## 4. 核心建模、单位与截图验收纪律

按以下层级确定验收条件，先写下目标再读实际值。用户给出的图纸、工艺、模板和验收规范优先于通用建议。

- **必须核实**。确认目标文档、活动配置、基准、用途和关键接口。改件先查 `sw feature list`、驱动尺寸、方程、外部引用与现有问题。保留既有模板和单位。新建优先 MMGS。高层建模按字段用 mm、deg。Flow 边界常用 SI，Plastics 参数含 °C、MPa、mm、s，原生 COM 按成员核对。
- **必须验收**。`sw view validate` 强制重建，核对 `featureIssues`、`sketchStatus`、`activeConfiguration`、`documentUnitSystem`、实体数和目标尺寸。`expectations` 只检查传入的目标，另用 `sw view geometry` 核对功能面、孔位、方向和截面。报告原有与新增问题。装配另查组件清单、设计自由度、间隙及 `sw asm interference` 完整性。
- **设计建议**。依功能基准、对称性和设计意图安排草图与特征。优先明确关系和驱动尺寸。活动驱动草图应完全定义，禁用整图固定掩盖欠约束。临时探索、系统派生、抑制或特意保留的自由度逐项说明。装饰修边通常后置，功能圆角按依赖安排。
- **工艺条件**。按指定工艺调用 `sw inspect dfm`。`all` 只汇总风险。FDM 用 `mode=fdm`，打印尺寸由用户提供，缺失时只报告所需空间，标记未核实，不自动拆件。按切片、试片和载荷核实配合与强度。
- **视图与交付**。用 `sw view capture --document <doc>` 获取 PNG，通过可用图像查看工具实际查看关键视图。内腔、遮挡区需要截面或几何证据。图像不可用时明确标记未目视复核。保存前后检查读数、路径及引用，关键模型重开复验，用户正在编辑的窗口保持打开。

- 验证原生 Costing 和 Design Checker 时，使用 `--require-add-in true` 并核对 `engine`。先用 `sw sim costing --action templates` 查看模板。按模板选材，不能替换用户指定的牌号。无加工特征的方坯可能只有材料费。
- 用 `sw inspect design-checker --document session --action standards` 查找 `.swstd`。核对 `design_checker_addin` 的 `errorCode` 和 XML 报告。检查执行成功时，`passed=false` 表示模型有不符合标准的项目。

## 5. 按需加载参考文档

仅在任务涉及对应领域时读取下列文档，保持上下文精简：

| 当前任务 | 按需读取 |
|---|---|
| FDM 成形方向、用户提供的设备包络、校准试片、配合和装拆 | [3D 打印与 DFM 规范](references/3d-print.md) |
| 机械零件、草图样条、解析导引/扭转、`sw batch` 实战与数值回归 | [零件建模与批处理](references/parts-and-batch.md) |
| 装配体插入、组件上下文映射、配合自由度、变换矩阵与完整干涉检查 | [装配建模与干涉](references/assemblies.md) |
| DFM/倒扣/壁厚/拔模/公差链、FEA/Motion/Flow/Plastics/成本/环保/合规 | [分析与仿真速查](references/analysis-and-sim.md) |
| 只读选集、持久引用、底层 COM `api-search/describe/invoke`、弹窗与故障恢复 | [底层 API 与恢复](references/api-escape-hatch.md) |
