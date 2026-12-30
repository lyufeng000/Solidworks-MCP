# SOLIDWORKS 2025 / 2026 兼容说明

按本机 SOLIDWORKS 主版本分别构建。**SOLIDWORKS 2026** 为当前主线基线（91 项工具），**SOLIDWORKS 2025** 已弃用并归档于 `v1.1.1`。每次验证只适用于记录的二进制与环境。当前验证状态及历史 [Issue #2](https://github.com/lyufeng000/Solidworks-MCP/issues/2) 结果见[实机验证记录](verification.md)。

### 调用方升级注意事项

本分支的[工具契约](tool-schema.json)和 [Skill](modeling-skill.md)面向 2026。使用 2025 时以历史归档中的接口为准。现有调用可省略 `expectations` 与 `fdmProfile`。读取以下字段的程序须处理新状态。

- `sw_document_open` 复用已打开的文档时要求读写模式一致。模式不符会报错，调用方应保留未保存的修改。
- `sw_docmgr` 缺少独立 API 许可时不可用。用 `sw doc headless --action status` 检查 `available`。常规 `sw doc open` 不依赖这项许可。
- `sw_sustainability` 标为实验性，只向已有目录中的新文件写入报告。内置引擎支持 JSON、CSV、XLSX、XML、GaBi、DOCX、Markdown，强制原生模式支持 DOCX、XLSX、GaBi。
- 疲劳分析在已有多个事件时拒绝整体替换。只有确实需要追加时才传 `replaceEvents=false`。写入中断后须检查材料和事件状态。
- 体积细分未收敛时，依赖该值的体积验收返回 `unknown`。网格体积无法可靠判断时不得把缺失读数当成零。
- `sw_bridge` 的 `undo_step` 只报告撤销命令是否已提交。`undo_events` 的 `clear` 保留当前页之后的记录。
- 安装和打包复用同一构建的服务端、桥接组件与启动器。旧构建缺少摘要时请先重新构建。若旧安装缺少可确认归属的清单，安装程序可能拒绝覆盖。
- 无活动驱动草图时 `sketchStatus=notApplicable`，`allSketchesFullyConstrained=false`。平展型式的系统草图保留明细。无活动组件时不报告全部约束。
- DFM 的 `manufacturable` 允许 null。`mode=all` 始终为 null，单工艺的 `warning` 或 `unknown` 也不作确定判断。未指定打印尺寸时不检验设备上限。
- 三维公差链超过精确枚举范围时 `worstCaseResultantPlusMinus=null`，改读明确标记的上界。分布和良率算法见[工程验收说明](engineering.md)。
- `sw batch` 的 `require` 由 CLI 实现。条件不满足时读取失败步的 `executed`、`type` 和 `data`，先检查实际状态再决定如何继续。

### 旧安装缺少受管清单时

在 PowerShell 7 x64 中使用来自可信 2.2.6 发行包或新版 Skill 的 `update.ps1`。先运行 `pwsh -NoProfile -File .\update.ps1 status`。只有旧版安装脚本标记、启动器副本、程序集、内置 Skill 和 SW 2026 目标一致，才会返回 `confirm_migration`。这些证据只能识别目录布局。请独立确认该命令入口来自可信安装。

获准后运行 `pwsh -NoProfile -File .\update.ps1 apply -Migrate`。旧版保留在原目录，原固定入口仅替换 `sw.cfg`。使用 `sw update rollback` 可切回旧版。老版本没有更新命令时，继续用独立脚本。自定义入口加 `-BinDir`。参见[更新与恢复](../skills/solidworks/references/installation.md#更新与恢复)。

对于从旧源码部署且没有 `.solidworks-managed.json` 或 `distribution-manifest.json` 的 CLI，无法识别的入口会拒绝迁移。不要递归删除原应用目录或整套命令目录。先确认 `Get-Command sw -All` 的路径和同目录 `sw.cfg` 中的 `APP_DIR`。有自定义文件时保留它们，使用新的空目录并行安装，验证新入口后再切换使用。

在源码根目录用 PowerShell 7 执行以下示例。它不会替换旧命令入口或全局 Skill。通过绝对路径调用新版本可避免 PATH 顺序造成混淆。

```powershell
$app = Join-Path $env:LOCALAPPDATA 'SolidworksCli\2.2.6\app'
$bin = Join-Path $env:LOCALAPPDATA 'SolidworksCli\2.2.6\commands'
.\scripts\install-cli.ps1 -TargetYear 2026 -AppDir $app -BinDir $bin -SkipSkillSync -SkipPathUpdate
& (Join-Path $bin 'sw.exe') doctor
```

### 版本对应关系

| 主版本 | 目标年份 | 插件 ProgID 后缀 | 安装数据目录 |
| --- | --- | --- | --- |
| 33 | 2025 | .33 | SOLIDWORKS 2025 |
| 34 | 2026 | .34 | SOLIDWORKS 2026 |

## 构建与分发

在对应机器上执行以下命令。把年份、路径和输出目录换成该机实际值。每次先导出再构建另一个版本，避免复用 artifacts/server。

~~~powershell
$year = 2026
$env:SW_INSTALL_DIR = 'D:\Program Files\SOLIDWORKS Corp\SOLIDWORKS'
.\scripts\build.ps1 -TargetYear $year -SwInstallDir $env:SW_INSTALL_DIR
.\deployment\export.ps1 -OutputDirectory "$PWD\dist\SW$year"
& "$PWD\dist\SW$year\deployment\doctor.ps1"
& "$PWD\dist\SW$year\deployment\probe.ps1"
~~~

构建校验九个 Interop 的主版本，写入 sw-target.json。启动、连接与切换实例时再次校验实际版本，混用时拒绝运行。目标年份记录在 distribution-manifest.json 的 targetYear 中。多版本共存时显式传入对应的安装目录和进程 ID。sw_capabilities.compatibility 报告编译目标、连接版本及插件注册状态。注册不代表许可证可用。

## 可执行范围

- Flow 会话绑定文档句柄和配置，首次保存不丢失，关闭或切换实例时清除。每次估算重测几何，即使 recalculate=false 也不会直接返回历史估算。边界面变化后重新选择并设置。
- sw_flow_setup 只配置会话估算，网格字段仅记录偏好。不同流量约束不一致时拒绝计算。检查 resultKind、converged、bulkTempResidualK、stopReason 和 boundaryBalance。工程估算只适用于其模型假设，不能代替 CFD 验收。
- SW 2026 SP5.2 的插件以[动作清单](tools.md#原生专项验收)为准。注册 COM 类、加载回调或读取向导可用性不能证明原厂分析可自动执行。服务不模拟界面操作。
- 使用 `sw_flow_project` 从模板新建、克隆或读取原生 Flow 工程。通过 `sw_flow_feature` 配置边界、局部网格和面目标。原生求解前须保存并激活目标配置。仅在明确指定 projectName、requireAddIn=true 和 nativeExistingProject=true 时调用 sw_flow_run 原生路径；`sw_flow` 的 `native_read` / `native_sync` 与 `sw_flow_run` 原生路径均会自动加载 `FW03.dll` 并带短重试附加 `NIKCommonApi2`。校验 PID、文件路径、活动配置和工程名，禁止与同名会话项目混用。不可读的初始条件字段（如 `solidTemperatureK`，`type=94` / `status=4`）会披露在 `unavailableParameters`，`native_sync` 显式写入不可用字段时原子拒绝、零部分写入；`LoadLastResults()` 正常加载全部 Goals 及全场极值，但仍不根据全场极值推断压降、均值或收敛。
- 原生 Flow 路径须连接常规启动的 `SLDWORKS.exe` 会话。自 2.2.5 起，`sw_connect(launch=true)` 在无现存进程时正常可见启动。旧客户端通过 COM 激活拉起的实例命令行可能含 `-Embedding` / `/Automation`（SW 打开文档后还会将其原地改写为无前缀 `  Embedding`），该模式下 `FW03.dll` 无法注册原生 ROT 且在有打开文档时调用 `LoadAddIn(FW03.dll)` 会触发 `0xC0000005` 崩溃；服务已在加载前拦截并给出明确诊断，不会影响 `requireAddIn=false` 的内置估算路径。
- sw_plastics 支持探测、材料查询与内置估算。原生批处理无法核实本次文档、材料、浇口和工艺参数，因此严格模式拒绝运行。未核验的结果不能用于生产放行。
- 服务不再按进程名终止求解器。closeEmptyInstances 仅保留兼容提示。releaseProcess 只会请求本会话启动且无文档的实例正常退出。须检查 processReleased 和 releaseWarning。

## 复验

~~~powershell
dotnet run --project tests/Offline
python tests/release_pipeline.py
python tests/protocol.py --dll .\artifacts\server\SolidworksMcp.dll --output "$PWD\test-results\protocol"
$env:SW_TEST_PROCESS_ID = '请替换成专用空实例的进程号'
python tests/compatibility.py --dll .\artifacts\server\SolidworksMcp.dll --output "$PWD\test-results\compat"
.\scripts\verify.ps1 -OutputDirectory "$PWD\test-results\release" -PrecisionPython 'D:\OCP\python.exe'
python scripts/audit-release.py --results "$PWD\test-results\release"
~~~

使用未占用的输出目录。实机测试期间请勿切换测试实例的文档。协议检查比较 docs/tool-schema.json 中的全部定义。完整发布还需要 scripts/suites.json 中的全部实测记录和独立 STEP 验证（`tests/occt_precision.py` 与 `tests/occt_freeform.py` 同时兼容 `cadquery-ocp-novtk` 7.9.x 与 `cadquery-ocp` 8.x，不放宽任何几何或体积容差）；Flow 原生路径与 COM `-Embedding` 防崩溃守卫可另用专项脚本 `tests/flow_native.py` 复验。既往 evidence 与本轮结果分开记录。如需核验归档，在审计命令后加 --history-root 和含 v0.5.0、v0.6.0 的目录。
