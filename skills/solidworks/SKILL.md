---
name: solidworks
description: 使用本机 `sw` CLI（极速薄客户端 + 热命名管道守护进程）驱动 SOLIDWORKS 完成机械零件建模、FDM 3D 打印建模与拆件配合、装配体定位与干涉检查、工艺/DFM/公差分析、有限元/运动/流体/注塑仿真、半成品人机协同修改及底层 COM API 调用。凡涉及创建、修改、检查、仿真或导出 SOLIDWORKS 模型（.sldprt/.sldasm/.step/.stl/.3mf）时触发；纯 CAD 理论问答或软件安装排错不触发。
---

# SOLIDWORKS 建模与工程分析（CLI 工作流）

通过全局 `sw` 命令驱动本机 SOLIDWORKS。所有业务命令自动通过 Windows 命名管道连接并按需拉起后台热守护进程（Daemon），stdout 仅输出干净 JSON，诊断日志走 stderr；退出码：`0` 成功、`1` 执行/COM 错误、`2` 参数/用法错误、`3` 守护进程/管道连接错误。**绝不把 `ok: true` 当作模型正确**，必须基于实际读回数值与视觉截图交付。

## 0. 环境前置检查（未装 `sw` 时先引导安装）

若首次在本机使用或怀疑环境/版本异常，先运行只读自检（不启动 Daemon 也不打开 SOLIDWORKS）：

```powershell
sw doctor
```

- 如果终端提示找不到 `sw` 命令：本 Skill 依赖配套 `sw` CLI（Windows x64，按 SW 2025 / 2026 主版本匹配）。引导用户运行一键安装脚本，或从 GitHub Releases（`lyufeng000/Solidworks-MCP`）下载对应年份发行包解压后双击 `install.cmd`（独立版自带私有 .NET 10 运行时，零外部依赖）。
- 如果 `sw doctor` 提示 Skill 版本漂移，可运行 `sw skill sync --target auto` 同步本机全部已检测的 Agent 宿主目录。

## 1. 三层渐进式命令探索（零 Daemon 冷开销）

严禁臆造子命令、flag 或枚举值；所有帮助与检索在本地毫秒级返回，不启动 Daemon 也不加载 SOLIDWORKS：

```powershell
sw --help                        # 第 1 层：查看 10 个一级命令组与全局选项
sw <group> --help                # 第 2 层：查看该分组全部子命令
sw <group> <action> --help       # 第 3 层：查看具体命令完整参数、类型、默认值与示例
sw schema <group> <action>       # 获取机器可读 JSON Schema（兼容 sw schema <legacy_sw_name>）
sw search <keyword>              # 按关键词跨全部 70 项能力检索对应命令
sw doctor                        # 只读检查本机 SW、Interop、运行时与 Skill 同步状态
sw skill status                  # 检查内置 Skill 与各 Agent 宿主目录同步状态
```

一级命令组总览（覆盖全部 70 项底层能力 + 守护进程与批处理）：
- `daemon`：守护进程管理（`status` / `start` / `stop` / `restart` / `serve`，支持 `--idle-minutes N`）
- `doc`（9）：会话与文档（`capabilities` / `connect` / `status` / `list` / `new` / `open` / `activate` / `save` / `close`）
- `sketch`（8）：二维草图（`begin` / `entities` / `spline` / `relation` / `dim-add` / `dim-set` / `fully-define` / `end`）
- `feature`（10）：三维特征（`list` / `plane` / `extrude` / `revolve` / `fillet` / `chamfer` / `linear-pattern` / `circular-pattern` / `sweep` / `loft`）
- `asm`（6）：装配体（`add` / `list` / `transform` / `entity` / `mate` / `interference`）
- `view`（4）：视图与几何核验（`capture` / `geometry` / `validate` / `curve-check`）
- `select`（7）：选择集、持久引用与原生 API（`select` / `ref-create` / `ref-resolve` / `api-search` / `api-describe` / `api-invoke` / `array-read`）
- `inspect`（12）：工艺与质量分析（`dfm` / `undercut` / `symmetry` / `geometry-analysis` / `thickness` / `compare` / `draft` / `hole-alignment` / `curvature` / `design-checker` / `dimxpert` / `tolanalyst`）
- `sim`（14）：仿真与工程核算（`fea*` / `motion*` / `flow*` / `plastics` / `costing` / `sustainability`）
- `batch`：声明式批处理（`sw batch --file <path>` / `--stdin` / `--json '<json>'`）

**传参规则**：参数默认 `--kebab-case`（同时兼容 `--camelCase`）；布尔支持 `--flag`、`--flag true/false`、`--no-flag`；数组支持 JSON 字符串或逗号分隔（如 `--entities sw:1,sw:2`、`--position-mm 10,20,0`）；支持 `--json` / `--json-file` / `--stdin` 与命令行 flags 混合（flags 优先覆盖）。应急兼容直通：`sw call <legacy_sw_name>`。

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
    { "id": "rect", "cmd": "sketch entities", "args": { "document": "$doc.document", "entities": [{ "kind": "rectangle", "start": [-20, -15], "end": [20, 15] }] } },
    { "id": "def", "cmd": "sketch fully-define", "args": { "document": "$doc.document" } },
    { "id": "end", "cmd": "sketch end", "args": { "document": "$doc.document" } },
    { "id": "boss", "cmd": "feature extrude", "args": { "document": "$doc.document", "sketch": "$prev.feature.ref", "depthMm": 10 } }
  ]
}
```

- `cmd` 支持 `"<group> <action>"` 或旧名 `"sw_*"`；`args` 兼容 camelCase 与 kebab-case。
- 插值：整值 `"$s1.document"`、`"$prev.feature.ref"`、`"$s2.entities[0].objects[0].ref"` 保留原始 JSON 类型；字符串内嵌用 `"${s1.title}.sldprt"`；引用根默认指向步骤返回的 `data`（兼容 `$s1.data.xxx`）。
- 多步建模不是事务：中途失败时查看返回 `{ok, completed, total, failedStep, results}`，先读模型状态再修复，禁盲目重发。

## 3. 双模式协同与交付铁律

每次任务开始必须先只读探测，禁止盲目新起 SOLIDWORKS 窗口：

```powershell
sw doc connect --launch false
sw doc list
```

- **人机实时协同模式（用户已开非空窗口 / 正在画图）**：直连用户活动实例，核对 `runningCommand`、`activeSketch`、`selectionCount`；用户指代「这个面/边」时用 `sw select --document <doc> --read-only true` 读回鼠标选中集，**严禁清空用户选择集**；交付仅原地保存（`sw doc save --document <doc> --path "" --overwrite true`），**保持用户文档与 SW 窗口打开**。
- **后台离线托管模式（用户未开软件或离线新建/改图）**：按需 `sw doc connect --launch true` 启动；完成建模、数值验收、保存与截图确认后，向用户交付前**必须**执行 `sw doc close --document <doc> --release-process true` 关闭目标文档并释放本会话启动的空闲 `SLDWORKS.exe` 进程（核对 `processReleased` / `releaseWarning`），消除文件独占锁（不关闭任务外未保存文档，也不强杀非本会话启动的实例）。

## 4. 核心建模、单位与截图验收纪律

- **单位制**：所有文档统一 **MMGS**（`mm / g / s`）；CLI 高层命令用 `mm / deg`；`sw sim flow*`、`sw sim plastics` 与底层 `sw select api-invoke` 原生 COM API 使用 **SI**（`m / rad / kg / Pa / K`），严禁混用。
- **建模硬标准**：默认以**上视基准面（Top Plane）**为第一基准面/热床底面、原点对称；草图必须**完全定义**（`constrainedStatus=3`，不用全体 `sgFIXED` 掩盖欠约束）；先做主体骨架与孔槽，**圆角/倒角一律放到主体完成后再加**；改已有模型前先查特征树（`sw feature list`）与包围盒。
- **数值核验**：零件必跑 `sw view validate`（`needsRebuild=true` 时由此触发重建）与 `sw view geometry`；装配必跑 `sw asm interference`（核对 `complete=true`）。
- **视觉截图必看**：关键节点与收尾必跑 `sw view capture --document <doc>`（默认落盘 `%TEMP%\sw-captures\` PNG，可用 `--out` 或环境变量 `SW_CAPTURE_DIR` 覆盖；stdout 仅返回精简 JSON `{path,format,width,height,view,bytes}` 不输出 base64），**必须用 `read_file` 打开 PNG 肉眼确认**后再交付。

## 5. 按需加载参考文档

仅在任务涉及对应领域时读取下列文档，保持上下文精简：

| 当前任务 | 按需读取 |
|---|---|
| FDM 3D 打印件设计、拆件、榫卯/六边形孔与默认配合公差、目录保存规范 | [3D 打印与 DFM 规范](references/3d-print.md) |
| 机械零件、草图样条、解析导引/扭转、`sw batch` 实战示例与精密验收阈值 | [零件建模与批处理](references/parts-and-batch.md) |
| 装配体插入、组件上下文映射、配合自由度、变换矩阵与完整干涉检查 | [装配建模与干涉](references/assemblies.md) |
| DFM/倒扣/壁厚/拔模/公差链、FEA/Motion/Flow/Plastics/成本/环保/合规 | [分析与仿真速查](references/analysis-and-sim.md) |
| 只读选集、持久引用、底层 COM `api-search/describe/invoke`、弹窗与故障恢复 | [底层 API 与恢复](references/api-escape-hatch.md) |
