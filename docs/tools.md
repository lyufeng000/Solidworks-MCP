# 工具接口

实际 JSON Schema 由 MCP `tools/list` 返回，参数名采用文中 camelCase。工具均返回文本 JSON 和相同的 `structuredContent`；图像工具另外返回 `image/png` 内容块。

当前主线面向 SOLIDWORKS 2026，91 个 MCP 工具的 Schema 快照见 [tool-schema.json](tool-schema.json)。

成功时返回 `ok=true` 和 `data`。失败时返回 `ok=false` 和 `error`，并设置 MCP `isError=true`。按返回内容检查 `errorCode`、`type`、`hresult` 和 `recovery`。

2.2.1 起，`sw_sketch_entities` 创建矩形后核对四边长度。仅在空草图首个矩形的两条相邻边出现意外等长关系且能独立修正对角点时，才会移除该关系、重新定位并复核四角。此时对应的 `entities[]` 条目返回 `correctedEqualLength=true`。请求正方形时保留等长关系。无法安全修正的尺寸偏差会报错，已创建的图元可能仍在草图中，请回读后再处理。

## 实验性功能

用 `sw_capabilities` 或 `sw_coverage` 查询工具状态。两者均返回 `data.availability` 和 `data.experimental`。标记不改变参数、许可要求、写入确认或错误保护。

- **Document Manager 缺少独立 API 许可时不可用**。`data.availability.sw_docmgr` 返回 `available`、`licenseKeyConfigured` 和不可用时的 `reason`。环境就绪只表示已检测到组件和密钥配置，密钥有效性取决于实际调用。缺许可时仍可查询 `status`，读取返回 `available=false`，写入与缩略图导出被拒绝。
- **Sustainability 为实验性功能**。`data.experimental.tools` 单独列出 `sw_sustainability`。要求原厂结果时传 `requireAddIn=true`，并检查 `engine` 是否为 `sustainability_addin`。

### 本轮待复验

`data.experimental.evidenceCommit` 指向历史基线 `ace106e`。2.2.2 将上述两个工具从 `pendingTools` 移出。其余 47 个工具沿用原有标记，已在 2.2.1 完成[指定用例复验](verification.md)。

| CLI 分组 | 实验性 · 待复验 |
|---|---|
| `asm` | `sw_component_transform` |
| `doc` | `sw_bridge` |
| `feature` | `sw_chamfer`、`sw_circular_pattern`、`sw_features`、`sw_fillet`、`sw_linear_pattern`、`sw_loft`、`sw_reference_plane`、`sw_revolve`、`sw_sweep` |
| `inspect` | `sw_compare_documents`、`sw_curvature_check`、`sw_design_checker`、`sw_dfm_check`、`sw_dimxpert`、`sw_draft_analysis`、`sw_geometry_analysis`、`sw_hole_alignment`、`sw_symmetry_check`、`sw_thickness_analysis`、`sw_tolanalyst`、`sw_undercut_check` |
| `select` | `sw_array_read`、`sw_reference_create`、`sw_reference_resolve`、`sw_select` |
| `sim` | `sw_costing`、`sw_flow`、`sw_flow_feature`、`sw_flow_project`、`sw_flow_results`、`sw_flow_run`、`sw_flow_setup`、`sw_plastics`、`sw_simulation`、`sw_simulation_advanced`、`sw_simulation_results`、`sw_simulation_run`、`sw_simulation_setup` |
| `sketch` | `sw_dimension_add`、`sw_dimension_set`、`sw_sketch_relation`、`sw_sketch_spline` |
| `view` | `sw_curve_check`、`sw_validate`、`sw_view_capture` |

Bridge 的撤销请求只能确认指令已提交。Utilities、Sustainability 和 Flow 请单独核对实际引擎与返回结果。算法估算、缺许可诊断和注册检查都不能代替原厂求解。

### 仅部分动作或场景待复验

`pendingActions` 与 `pendingScenarios` 只标记下列范围。同一工具的其他操作不随之改变。

| 工具 | 实验性范围 |
|---|---|
| `sw_addins` | `cam`、`simulation`、`pause_cam` |
| `sw_drawing` | `auto_probe`、`auto_generate` |
| `sw_inspection_project` | `add` |
| `sw_motion_setup` | `create`、`configure`、`activate`、`delete`、`delete_feature`。本轮调用过 `create_or_configure`。 |
| `sw_routing` | `extend` |
| `sw_featureworks` | `reconstruct`，2.2.0 独立重建拉伸、回转件及复合孔 |
| `sw_scanto3d` | `surface`，2.2.0 拟合单片或多片连续双三次曲面 |
| `sw_tolanalyst_study` | `map` 装配投影与引用映射，`solve` 原厂串联平面尺寸链求解 |
| `sw_dfmxpress` | `drill` 独立孔段检查 |
| `sw_plastics_study` | `batch` 生成批处理任务，`preflight` 预检算例，`results` 读取已完成的原厂算例文件。原基线仅覆盖结果文件缺失场景，2.2.0 另有离线读取专项。 |

`notImplementedActions` 列出下一节的 9 个实验性未实现动作。它们保持禁用。

## 原生专项验收

`sw_capabilities` 和 `sw_coverage` 返回的 `data.actionSupport` 列出下表中 5 个工具的支持范围。2.2.0 的 9 个未实现动作均在进入 COM 队列前返回 `errorCode=FEATURE_NOT_IMPLEMENTED` 和 `sideEffects=false`。原有参数用于兼容旧客户端。直接成功调用按工具名去重，不能据此推断每种动作均已实现。

| 工具 | 可用动作 | 未实现的动作 |
|---|---|---|
| `sw_plastics_study` | `load`、`read`、`results`、`preflight`、`batch`，读取已有算例和生成隔离任务 | `prepare`、`mesh`、`run`、`finish` |
| `sw_tolanalyst_study` | `load`、`read`、`map`、`solve`，映射特征并求解平面尺寸链 | 不支持原厂研究枚举和保存 |
| `sw_dfmxpress` | `status`、`load`、`drill` | `start`、`run`、`results`、`close` |
| `sw_featureworks` | `read` 读取现有特征，`reconstruct` 独立重建拉伸件、回转件和复合孔 | `recognize` 原厂自动识别 |
| `sw_scanto3d` | `load`、`file`、`import`、`read`、`export`、`mesh`、`fit`、`surface` | 不支持原厂交互向导 |

以下为 2.2.0 新增的实验性功能。先用 `sw doc capabilities` 核对 `actionSupport`。

- `sw_scanto3d` 的 `surface` 从活动零件读取三角网格。选区需为单片、无孔、法向一致的开口网格，投影边界为矩形，至少 16 个顶点且两个方向的采样足够，最多 100000 个三角面。可传投影法向 `axis` 和从 0 开始的 `facetIndices`，不使用向导参数 `detail`。默认 `output=report` 只返回拟合数据。无公差时拟合单片。传入 `toleranceMm` 且单片超差时，规则行列网格可沿单元边界自动细分，最多 256 片。相邻片在公共节点处共享位置和一阶导数。查看 `fit.patchCount`、`fit.uCount`、`fit.vCount` 与 `fit.meshErrorBoundMm`。写入时传 `output=surface`、`confirm=true` 和正数 `toleranceMm`。拟合误差上界 `fit.meshErrorBoundMm` 按三角面内部插值偏差和顶点误差计算。原生面最近点距离 `maxNativeDistanceMm` 是抽样值。两者均须满足公差。新曲面位于当前零件中，请核对后保存。
- `sw_featureworks` 的 `reconstruct` 要求 `confirm=true` 和活动零件 `document` 或本地 `.x_t` / `.x_b` 文件 `path`，二选一。要求单实体，轴线平行于 X、Y 或 Z。直拉伸件的截面由直线、圆弧、整圆组成。按垂直于轴的平面分层，至多 16 层、累计 1000 条截面边。每层需有单个连续外轮廓。内轮廓可重建为贯穿或定深切除。单层矩形可还原平行于拉伸方向的等距 45° 倒角和圆角。`layers` 和 `finishes` 给出重建记录。直拉伸返回 `engine=brep_extrusion`。完整同轴的阶梯轴、锥轴和套筒可重建为单个回转特征，返回 `engine=brep_revolution`，`revolution.profileMm` 为轴向坐标与半径组成的闭合截面。多边形等截面直板可组合锥形沉头、台阶沉孔、通孔或盲孔，至少有一个多段或锥形孔，最多 16 个独立同向孔轴。每轴对应一次旋转切除，查看 `revolvedCuts`。这两条路径限 256 个面，暂不支持相交孔和部分回转。所有路径均返回 `nativeFeatureWorks=false`，不恢复原设计尺寸、约束或历史。校验包括体积交集、表面积、包围盒和特征错误。成功后返回新零件的 `document`，源文件不变。拔模、分叉截面和交叉孔超出支持范围。
- `sw_tolanalyst_study` 的 `map` 输入 `sequence`（2–64 个顶层零件）及 `constraints`（1–192 个特征对）。特征写作 `特征名@组件名`，每对从后装组件指向先装组件。基准以外每个组件都要有约束，活动配置需与引用一致。用 `fromFeature`、`toFeature` 和 `axis=x/y/z` 指定测量，`fromBound`、`toBound` 可选 `min/max`，默认 `max`。逐面回读装配持久引用，最多 512 个面。`signedDistanceMm` 是终点减起点的投影差，不包含公差传播。映射只检查引用与次序，不验证配合自由度。
- `sw_tolanalyst_study` 的 `solve` 用 `load` 已加载的 TolAnalyst 和本机 `toleranceanalysisminmax.dll`。从 `read` 的 `planeDimensions` 取得候选面，按 `map` 格式传入测量、装配顺序和约束，另传 `confirm=true`。仅支持 2–32 个顶层零件组成的一条尺寸链。每个新组件与先装组件有一对反向重合的平面。每件要有一条直接连接两面的 DimXpert 线性公差尺寸，其上下限覆盖名义值。所有平面须垂直于同一测量轴，最坏状态下测量端点不能交叉。基准件可以位于链中间。结果包含 `dimensions`、原厂 `engineVersion`，以及 `result` 中的名义值、最小值、最大值、RSS 上下限（mm）和各面的百分比贡献。只计算尺寸公差，不包含形位公差、自由状态、浮动紧固件或孔阵列。调用原厂引擎在内存中计算，不枚举或保存装配体中的研究。核对 `nativeSolved=true` 与 `result.status=Successful`。详见[原厂对分析结果的说明](https://help.solidworks.com/2026/english/SolidWorks/tolanalyst/HIDD_DVE_TA_RESULT.htm?id=32.1.3.0)。
- `sw_dfmxpress` 的 `drill` 要求零件 `document`，只读简体中文或英文 DFMXpress 配置。使用本机深径比阈值和 [3 mm 孔径建议值](https://help.solidworks.com/2024/English/SolidWorks/dfmxpress/c_rules_drill_depth-to-diameter_ratio.htm?id=3caad374449b40e0926ff1ebdf20f9e3)，独立检查内圆柱孔段。每段列出直径、中心深度 `depthMm`、最短及最长孔深、中心深径比、持久引用和 `issues`。阶梯孔分段报告。区分[平底盲孔](https://help.solidworks.com/2025/english/SolidWorks/dfmxpress/c_rules_drill_holes_with_flat_bottoms.htm)与台肩，按[斜孔口](https://help.solidworks.com/2026/English/SolidWorks/DFMXpress/c_rules_drill_hole_entry_exit_surfaces.htm)所在平面的法向计算偏角。对[单直边部分贯通孔](https://help.solidworks.com/2026/English/SolidWorks/DFMXpress/c_rules_drill_partial_holes.htm)计算截面保留面积，检查轴线是否压边。用本机启用的[标准孔径](https://help.solidworks.com/2026/english/SolidWorks/dfmxpress/r_standard_hole_sizes_db.htm)与公差查找邻近规格。查看 `skippedCylinders`、`thresholds.standardSizes.available` 和 `thresholds.partialAreaAvailable`，缺失可选数据时跳过对应规则。没有有效深径比配置时拒绝检查。`nativeExecuted=false`。
- `sw_plastics_study` 的 `preflight` 接受已保存且无待保存修改的活动零件 `document`，或离线 `path` 加 `configuration`。校验 `.sync` 路径、PG3 与 BC3 计数、单元节点、四面体分解的有向体积、材料名称、PRC 工艺字段与浇口记录。`cfpw` 还要求冷却通道和入口。限已验证布局的 200301 版 PG3，四项比例均为 1，文件至多 128 MiB，节点、单元各至多 100 万。`geometry` 用文件坐标单位的三次方报告体积。`inputSha256` 标识当前算例输入文件，可在下次预检传入复核，不包含零件几何，不证明算例与最新几何同步。该检查不涵盖全网格自交、全部工艺合法性或求解许可。
- `sw_plastics_study` 的 `batch` 传 `jobs` 数组，每项含本地零件绝对路径 `path`、配置 `configuration`，可选 `stages` 和单项 `inputSha256`。限 1–32 个工况，源文件合计至多 2 GiB，同一算例可用不同阶段。要求普通 PG3 体网格、无 PG3H / PG23 伴生网格、每段 PRC 的 31007 保压开关已开启。先预检，检查每项 `preflight`。批次摘要包含顺序、阶段、安装目录、零件与求解输入。用 `replay` 中的参数加 `confirm=true` 和新目录 `outputDirectory` 生成 `batch.json`、每项独立的 `SimpoeBatchSW.Job` 与 11 个输入文件。生成后不可直接移动任务目录，任务中含绝对路径。`cfpw` 的文件布局经真实任务比对，`fp`、`fpw` 来自静态映射。`staged=true` 仅表示文件就绪。该动作不提交[原厂批处理管理器](https://help.solidworks.com/2026/english/swplastics/r_batch_manager.htm?id=b466c960cb1642fc93171bfe3decb40d)，不写共享队列，`nativeSubmitted` 和 `verifiedThisRun` 均为 `false`。

### 2.2.0 调用示例

在独立测试会话中打开官方 TolAnalyst 教程的齿轮箱装配体。先执行 `load` 和 `read`，按实际返回的组件名、平面名和文档句柄调整示例。这里以壳体为基准，测量两侧盖板的外表面距离。

```json
{
  "action": "solve", "document": "<装配体句柄>", "confirm": true, "axis": "z",
  "sequence": ["housing-1", "round cover plate-1", "round cover plate-2"],
  "constraints": [
    ["Plane1@round cover plate-1", "Plane4@housing-1"],
    ["Plane1@round cover plate-2", "Plane6@housing-1"]
  ],
  "fromFeature": "Plane2@round cover plate-1",
  "toFeature": "Plane2@round cover plate-2"
}
```

将请求保存为 `study.json`，用 `sw inspect tol-study --json-file study.json` 调用。保持文档与句柄所在会话打开。

Plastics 批处理采用两步确认。用实际路径与配置名替换占位符。检查第一步的 `jobs[].preflight` 和 `replay`，再决定是否写入新目录。批次摘要与单项摘要不能互换。

```powershell
$jobs = @(
    @{path=$modelPath; configuration=$configuration; stages='cfpw'}
    @{path=$modelPath; configuration=$configuration; stages='fp'}
)
$plan = sw sim plastics-study --action batch --jobs (ConvertTo-Json -InputObject $jobs -Compress) | ConvertFrom-Json
if (-not $plan.ok) { throw $plan.error }
$plan.data.jobs | Select-Object path,configuration,stages,preflight

# 核对完成后单独运行下段，$newDirectory 为新的本地绝对路径。
$request = $plan.data.replay
$request | Add-Member -NotePropertyName outputDirectory -NotePropertyValue $newDirectory
$request | Add-Member -NotePropertyName confirm -NotePropertyValue $true
$request | ConvertTo-Json -Depth 8 -Compress | sw sim plastics-study --stdin
```

验收汇总的 `actionCoverage` 分列成功动作和确认拒绝的动作。禁止借助操作界面补齐测试。独立估算使用 `sw_plastics`、`sw_tolanalyst`、`sw_dfm_check`，报告应说明计算依据。

[工程图、插件与事件指南](../skills/solidworks/references/native-workflows.md) 说明各动作的输入、输出、验证方式和边界。表中新增工具的第二列给出 CLI 入口。可以用 `sw schema <group> <action>` 核对当前构建参数。

直接执行测试脚本或使用 dotnet 启动服务时，请将环境变量 `SW_INSTALL_DIR` 设为 SOLIDWORKS 主程序所在的完整目录。SW 2026 SP5.2 的 Design Checker 在 DOS 短路径下曾无法取得回调。CLI 安装脚本和 `verify.ps1` 会自动展开目录。

在无其他 SW 进程的简中测试桌面运行以下命令。每个专项都使用独立实例和全新目录。模板要求 A3 横向。样例依赖本机 SW 2026 教程、Toolbox、Flow 模板及相应插件与许可。

```powershell
python -B tests/native_workflows.py --dll <DLL> --case <case> --output <新目录> --template <模板>
pwsh -NoProfile -File scripts/verify.ps1 -NativeDrawingTemplate <模板> -OutputDirectory <另一新目录> -PrecisionPython <含OCP的python.exe>
```

[专项列表](../scripts/native-suites.json)包含 `drawing`、`drafting`、`cam`、`dfm`、`plastics`、`motion`、`scanto3d`、`featureworks`、`toolbox`、`routing`、`tolerance`、`inspection`、`visual`、`flow`。带模板的完整回归会串行执行全部 14 个专项，再运行常规套件。不得设置 `SW_TEST_PROCESS_ID`。收集器发现任一专项目录时要求专项齐全，核对二进制、`BridgeAddin`、`InspectionBridge` 和 `NativeBridge` 桥接组件哈希。只执行常规回归仍会显示工具覆盖缺项。帮助、接口目录和回调发现均不能证明实际工作流通过。

可单独运行 `pwsh -NoProfile -File tests/toolbox_catalog.ps1 -OutputCsv <新CSV>`。测试只读已启用的目录，每个系列尝试一种尺寸和明确记录的候选选项。选型成功不证明模板可以重建、装配或用于生产。

## 工具索引

| 工具 | CLI 入口或核心参数 | 用途 |
|---|---|---|
| `sw_drawing` | `sw doc drawing` | 工程图视图、剖视、局部放大、自动排版、尺寸与 SW 2026 `auto_probe`/`auto_generate` 自动出图 |
| `sw_drawing_annotation` | `sw doc drawing-annotation` | 明细表、技术要求与模型尺寸公差 |
| `sw_events` | `sw doc events` | 订阅或读取应用、文档及可选活动视图事件 |
| `sw_docmgr` | `sw doc headless` | **缺少独立 API 许可时不可用**。查询状态、无头读写文档属性、查询配置与引用、导出缩略图 |
| `sw_bridge` | `sw doc bridge` | Tier 3 统一常驻桥接器状态、进程内 B-Rep/装配位姿批读、事务撤销与跨重建内存态拓扑追踪 |
| `sw_coverage` | `sw doc coverage` | 查询当前服务的工具调用成功与失败统计 |
| `sw_inspection_project` | `sw inspect inspection` | 创建 Inspection 项目、提取特征并生成气泡 |
| `sw_cam` | `sw sim cam` | 查 CAM 技术数据库、换刀、设置毛坯和工序、仿真过切与未切、离线后处理 |
| `sw_visualize` | `sw view visualize` | 编辑 Visualize 外观/场景/灯光/相机，导出工程、图像和动画 |
| `sw_dfmxpress` | `sw inspect dfmxpress` | 按 DFMXpress 配置独立检查孔径、孔口、孔底和部分孔，start/run/results/close 未实现 |
| `sw_flow_feature` | `sw sim flow-feature` | 按面句柄添加 Flow 边界、局部网格和面目标 |
| `sw_flow_results` | `sw sim flow-results` | 读取 FLD 场量与目标历史、核对判据，提取测点和规则网格 |
| `sw_flow_project` | `sw sim flow-project` | 用模板创建或克隆 Flow 工程，调整网格、边界和计算域 |
| `sw_routing` | `sw asm routing` | 管路、线束、连接点、导线自动布设和 PCF 导出 |
| `sw_toolbox` | `sw asm toolbox` | Toolbox 标准与规格查询、独立配置、识别安装孔及自动配合 |
| `sw_featureworks` | `sw feature recognize` | 读取实体，独立重建拉伸、回转件与复合孔，原厂 recognize 未实现 |
| `sw_scanto3d` | `sw feature scan` | ScanTo3D 网格导入导出、规则拟合与自适应双三次曲面重建 |
| `sw_motion_legacy` | `sw sim motion-legacy` | 读取旧版 Motion 运行对象、活动装配体和机构状态 |
| `sw_tolanalyst_study` | `sw inspect tol-study` | 读取 DimXpert、映射装配投影，调用 TolAnalyst 原厂引擎求解串联平面尺寸链 |
| `sw_plastics_study` | `sw sim plastics-study` | 预检和读取已有 Plastics 算例，生成隔离任务，prepare/mesh/run/finish 未实现 |
| `sw_capabilities` | 无 | 统计、单位及调用规范 |
| `sw_addins` | action=list, license?, plugin? | 查询和绑定已加载插件、probe 检查回调、load 加载 Inspection 或 Visualize、请求 Simulation 许可、管理 CAM |
| `sw_api_search` | query, offset, limit, library? | 检索接口、属性、方法、枚举 |
| `sw_api_describe` | type, member? | 获取完整真实签名或枚举值 |
| `sw_api_invoke` | handle, interfaceName, member, arguments, operation=call, expectedDocument? | 调用受限 COM 方法或读写属性（SI 单位）。call/set 必须提供 expectedDocument |
| `sw_array_read` | handle, offset, limit | 读取被分页的返回数组 |
| `sw_connect` | launch=false, visible=true, processId?, targetDocument?, closeEmptyInstances=false | 多实例 ROT/Z-order 智能寻址，自动跳过空实例直连用户活动实例 |
| `sw_session_status` | 无 | 绕过 COM 队列的进程（含 `allProcesses` 全实例列表）与对话框只读状态 |
| `sw_documents` | 无 | 打开文档、状态、`activeSketch`、`selectionCount` |
| `sw_document_new` | kind, template?, keepCam=false | 新建 part/assembly/drawing |
| `sw_document_open` | path, readOnly=true | 打开原生文件（若在另一实例已打开，空实例自动切换复用或报错防只读冲突） |
| `sw_document_activate` | document | 激活明确文档 |
| `sw_document_close` | document, discardChanges=false, releaseProcess=false | 关闭文档并释放文件锁；releaseProcess=true 且无其他打开文档时退出并释放空闲 SW 进程 |
| `sw_document_save` | document, path="", overwrite=false, precise=true | 保存/导出；已保存原生文件传 `path=""`+`overwrite=true` 走 `Save3` 原地保存 |
| `sw_features` | document | 特征、子特征、尺寸、错误 |
| `sw_select` | document, entities[]?, mark=0, append=false, readOnly=false | `readOnly=true` 读取用户鼠标选中的实体与点击坐标；否则设置/清空选择 |
| `sw_reference_create` | document, handle | 创建持久引用 |
| `sw_reference_resolve` | document, base64 | 恢复持久引用 |
| `sw_sketch_begin` | document, support?, planeIndex=0, threeD=false | 开始二维或三维草图 |
| `sw_sketch_entities` | document, entities[], inferRelations=true | 创建基本草图元素 |
| `sw_sketch_spline` | document, controlPointsMm, knots?, fixedShape=false | 二维三次 B-spline，校验节点并读回形状 |
| `sw_sketch_relation` | document, entities[], relation | 添加几何关系 |
| `sw_dimension_add` | document, entities[], positionMm[], value, unit, dimensionType | 创建驱动尺寸并读回 |
| `sw_dimension_set` | document, name, value, unit | 修改命名尺寸并重建 |
| `sw_sketch_fully_define` | document, datum?, relationMask=0 | 补尺寸及可选关系 |
| `sw_sketch_end` | document | 退出草图并返回特征 |
| `sw_extrude` | document, sketch, depthMm=0, cut=false, endCondition=blind, reverse=false, name? | 拉伸凸台/切除（`through_all` 切除允许 `depthMm<=0`） |
| `sw_revolve` | document, sketch, axis, angleDeg=360, cut=false, name? | 旋转实体/切除 |
| `sw_fillet` | document, edges[], radiusMm, name? | 统一半径圆角 |
| `sw_chamfer` | document, edges[], widthMm, angleDeg=45, name? | 距离角度倒角 |
| `sw_reference_plane` | document, reference, offsetMm, reverse=false, name? | 相对基准面/平面面创建偏置基准 |
| `sw_linear_pattern` | document, features[], direction, count, spacingMm, reverse=false, direction2?, count2=1, spacing2Mm=0, reverse2=false, geometryPattern=false, name? | 一维/二维特征阵列 |
| `sw_circular_pattern` | document, features[], axis, count, angleDeg=360, equalSpacing=true, reverse=false, geometryPattern=false, name? | 圆周特征阵列 |
| `sw_sweep` | document, path, profile? / diameterMm?, cut=false, merge=true, guides[]?, name?, mode=native, twistAngleDeg=0 | 原生扫描或显式解析/多项式扭转构造 |
| `sw_loft` | document, profiles[], guides[]?, cut=false, merge=true, closed=false, mode=smooth, guideInfluence=0, name? | 整体、逐段或显式解析构造；返回 features |
| `sw_geometry` | document, kind=bodies, offset, limit | 零件实体/面/边 |
| `sw_curve_check` | document, sketches[], target=edges, samplesPerSegment=33, toleranceMm=1e-6 | 裁剪草图曲线到实体边/面的采样偏差 |
| `sw_validate` | document, precise=true, expectations? | 当前配置、文档单位、重建、草图角色、整体包络、体积与尺寸/孔位目标 |
| `sw_component_add` | document, path, translationMm[], fixedComponent=false, rotation? | 组件插入、定位 |
| `sw_components` | document | 组件信息和原生变换 |
| `sw_component_transform` | document, component, translationMm[], rotation? | 设置组件矩阵并读回 |
| `sw_component_entity` | document, component, sourceEntity | 零件面/边/特征映射到装配上下文 |
| `sw_mate_add` | document, entities[2], mateType, alignment=0, distanceMm=0, angleDeg=0, lockRotation=false, flip=false | 基础配合；支持锁定、同心锁转、距离/角度反向 |
| `sw_interference` | document, coincidence=false, expectations? | 当前配置、装配干涉和选择恢复，可验收活动/抑制实例清单及零件对最小间隙 |
| `sw_view_capture` | document, path, view=7, width=1280, height=960 | BMP 文件与 MCP PNG 图像 |
| `sw_simulation` | document, studyName? | 读取 Simulation 算例、网格、材料、载荷/约束、高级选项摘要、云图及句柄 |
| `sw_simulation_setup` | document, studyName, action=create, analysisType=static, meshType=solid, material?, restraints?, loads?, itemName?, modeCount?, steadyState=true | 创建/配置/激活/删除算例并设置材料、约束与载荷 |
| `sw_simulation_run` | document, studyName?, elementSizeMm?, toleranceMm?, quality=high, remesh=false, solve=true | 生成网格并求解算例，返回网格质量与云图列表 |
| `sw_simulation_results` | document, studyName?, step=1, stressComponent=von_mises, displacementComponent=ures, fosCriterion=von_mises, reactionEntities?, activatePlot? | 读取应力/位移/应变/安全系数/支反力/模态/屈曲/热及高级算例结果与激活云图 |
| `sw_simulation_advanced` | document, mode, studyName, action=setup, meshType=solid, material?, restraints?, loads?, options?, elementSizeMm?, toleranceMm?, quality=high, remesh=false, solve=true, step=1, stressComponent=von_mises, displacementComponent=ures, fosCriterion=von_mises, activatePlot? | 专项配置、求解与提取跌落/非线性/动力学/疲劳/压力容器/拓扑优化/设计优化 7 类高级算例 |
| `sw_motion` | document, studyName? | 列出装配体所有运动算例、类型、时长、帧率、运动特征与句柄 |
| `sw_motion_setup` | document, studyName?, action=create, studyType?, durationSec?, fps?, usePreciseContact?, contactAccuracy?, options?, motors?, gravity?, springs?, dampers?, contacts?, forces?, itemName? | 创建/配置运动算例及马达、引力、弹簧、阻尼器、3D 接触、外力/扭矩 |
| `sw_motion_run` | document, studyName?, solve=true, sampleCount=21, startTimeSec?, endTimeSec?, components?, motors?, mates?, includeMateReactions=true, atTimeSec? | 求解运动算例并提取位移、质心、速度、加速度、转角、力矩、功率与配合支反力时间序列 |
| `sw_geometry_analysis` | document, shortEdgeMm=0.5, smallFaceMm2=1.0, sliverFaceMm=0.5, knifeAngleDeg=5.0, reportPath?, requireAddIn=false | 检测零件短边、小面、狭长银面、刀刃边/尖角顶点与拓扑故障 |
| `sw_thickness_analysis` | document, targetThicknessMm=2.0, mode=thin, thickLimitMm?, resolution=medium, bodyHandle?, reportPath?, requireAddIn=false | 零件薄壁/厚壁厚度分布与临界风险面分析 |
| `sw_compare_documents` | document1, document2, reportDir?, toleranceMm3=1e-3, requireAddIn=false | 对比两个打开零件文档的特征差异与公共/新增/切除体积差异 |
| `sw_draft_analysis` | document, directionEntity?, draftAngleDeg=1.0, flipDirection=false, pullDirection? | 按脱模方向分类正拔模、负拔模、需拔模竖直壁与正负跨立面（底切） |
| `sw_hole_alignment` | document, maxDeviationMm=0.1, maxAngleDeg=0.5, searchRadiusMm?, maxAxialGapMm=100.0 | 装配体跨组件孔轴线同轴度与偏心偏差检查 |
| `sw_curvature_check` | document, minAllowedRadiusMm=1.0, faceHandles?, samplesPerFace=32, concaveOnly=false | 曲面主曲率极值与最小加工圆角半径检查 |
| `sw_costing` | document?, action=analyze, method=auto, templatePath?, materialClass?, materialName?, lotSize?, totalQuantity?, stockType?, ..., requireAddIn=false | 探测成本模板或核算机加工/钣金/注塑/铸造/3D打印/结构件单件总成本（支持原生与 `brep_costing` 双引擎） |
| `sw_sustainability` | document=session, action=analyze, materialName?, materialClass?, ..., reportPath?, requireAddIn=false | **实验性**。探测环境、读取状态或评估零件和装配体的碳足迹、总能耗、酸化与富营养化 |
| `sw_design_checker` | document=session, action=check, standardFile?, reportDir?, autoCorrect=false, reportFormat=xml, addToDesignBinder=false, overwriteReport=true, requireAddIn=false | 探测 `.swstd` / 内置标准并对活动文档执行合规检查（支持原生与 `native_standards` 双引擎） |
| `sw_dimxpert` | document=active, action=inspect, configuration?, createSchema?, entities?, datumEntities?, partType?, toleranceType?, patternType?, gtolType?, toleranceMm?, datums?, ... | DimXpert 智能公差方案检视、`auto_scheme` 自动方案、基准/尺寸/形位公差插入、着色与导入导出 |
| `sw_tolanalyst` | document=session, action=analyze, mode=1d, chain?, analysisDirection?, targetNominal?, targetTolerance?, specMin?, specMax?, sigmaLevel=3.0, benderFactor=1.5, unit=mm, configuration?, includeModelDimensions=true, includeMates=true, requireAddIn=false | 1D/3D 公差叠加分析（Worst-Case/RSS/MRSS/Cp/Cpk/DPMO）与模型 DimXpert/配合公差链提取 |
| `sw_flow` | action=status, projectName?, analysisType=internal, fluid=Air, flowType=both, heatConduction=false, ..., referencePressurePa=101325, requireAddIn=false | Flow Simulation 流体/固体库查询与算例创建、物性/初始条件配置（仅会话估算） |
| `sw_flow_setup` | action=add_bc, projectName?, itemType?, name?, faceIds?, value?, temperatureK?, heatTransferCoeffWPerM2K?, externalTemperatureK?, goalParameter?, goalCalcType=average, meshLevel=3, minGapSizeM?, minWallThicknessM?, fluidRefinement=0, solidRefinement=0, document?, requireAddIn=false | 配置 Flow Simulation 边界条件（质量/体积流量、速度、压力、壁面热流/对流）、工程目标与网格（全 SI） |
| `sw_flow_run` | projectName?, rebuildMesh=true, recalculate=true, includeGoalHistory=false, characteristicLengthM?, hydraulicDiameterM?, document?, requireAddIn=false, nativeExistingProject=false | 默认执行水热估算。已有原生工程要求 `nativeExistingProject=true` 和 `requireAddIn=true` |
| `sw_plastics` | document?, action=analyze, stages?, materialQuery?, materialCategory=all, malPath?, materialName?, meltTempC?, moldTempC?, ejectTempC?, coolantTempC?, fillTimeSec?, packTimeSec?, packPressureMPa?, maxInjectionPressureMPa=180, gateLocationMm?, moldOpeningDirection?, wallThicknessMm?, runnerLengthMm=0, runnerDiameterMm=6, bodyHandle?, limit=20, requireAddIn=false, nativeParameters? | SOLIDWORKS Plastics 探针、`File.MAL` CGS->SI 物性查询及 Fill/Pack/Cool/Warp 注塑估算 |
| `sw_dfm_check` | document, mode=all, pullDirection?, directionEntity?, minWallThicknessMm?, maxWallThicknessMm?, minDraftAngleDeg?, minInternalRadiusMm?, maxPocketDepthRatio?, maxHoleDepthDiameterRatio?, minHoleDiameterMm?, minBendRadiusRatio?, minHoleEdgeDistanceRatio?, resolution=medium, fdmProfile? | CNC、注塑、钣金及 FDM 分工艺筛查 |
| `sw_undercut_check` | document, pullDirection?, directionEntity?, flipDirection=false, minDraftAngleDeg=0.5, resolution=medium, evaluateCandidateDirections=false | 基于双向 `RayIntersections` 射线的脱模倒扣与跨模面定量检查（面积、滑块方向与 6 向候选开模评估） |
| `sw_symmetry_check` | document, plane?, planeOriginMm?, planeNormal?, planeEntity?, checkRotational=false, rotationalOrders?, rotationAxisOriginMm?, rotationAxis?, toleranceMm=0.05, volumeSymmetryThreshold=0.999 | 隔离内存副本镜像求交体积对比与旋转对称检查（`finally` 释放全部临时 COM 对象，特征树与保存标记零污染） |

带 `?` 的参数可省略。文件路径必须绝对。输出目录须已存在。STEP AP 版本、STL 精度等沿用 SW 设置；如需指定，先检索对应首选项 API 并在操作后恢复设置。`precise=true` 对含复杂曲线边界的纯实体零件 STEP 额外应用临时副本细分，详见下文。

## 按目标核验模型

`sw_validate.expectations` 可指定 `configuration`、`solidBodies`、`boxMm/boxToleranceMm`、`volumeMm3/volumeToleranceMm3`、`dimensions`、`holeCount`、`holes`。`sw_interference.expectations` 可指定 `configuration`、`active`、`suppressed`、`pairs`。两者使用 `acceptance.status` 和 `acceptance.checks`，不传目标时 `acceptance=null`。无活动驱动草图时 `sketchStatus=notApplicable`，不能用布尔字段推断导入体质量。

CLI 的 `require` 属于 `sw batch` 单个步骤，放在 `args` 外。它能在约束状态、特征错误或读回值不符时停止执行。字段定义、容差和完整示例见[建模与工程验收](engineering.md)。

## 通用 API 调用示例

先搜索，不猜接口名或参数名：

```json
{"query":"IFeatureManager LinearPattern"}
```

查看一个成员：

```json
{"type":"IModelDoc2","member":"Extension"}
```

读取对象属性：

```json
{
  "handle":"sw:2",
  "interfaceName":"IModelDoc2",
  "member":"Extension",
  "operation":"get",
  "arguments":{}
}
```

得到 Extension 句柄后调用质量属性：

```json
{
  "handle":"sw:45",
  "interfaceName":"IModelDocExtension",
  "member":"GetMassProperties2",
  "operation":"call",
  "expectedDocument":"sw:2",
  "arguments":{"Accuracy":1,"UseSelected":false}
}
```

返回 `value` 和 `outParameters`。`Status` 为 out 参数，可省略输入；in/out 参数必须传初值。属性写入的赋值参数统一使用 `value`，索引属性同时传索引参数。`sw_api_describe` 的 `getParameters` / `setParameters` 列出可用参数，其中 `comName` 保留原始名称。

### 参数编组

| JSON | COM 含义 |
|---|---|
| `{"$ref":"sw:45"}` | 会话内 COM 对象 |
| `{"$enum":"swEndConditions_e.swEndCondBlind"}` | 本机枚举值 |
| `{"$array":"Double","items":[1,2,3]}` | double SAFEARRAY |
| `{"$array":"Object","items":[{"$ref":"sw:45"}]}` | 对象 SAFEARRAY |
| `{"$bytes":"BASE64..."}` | byte[] |
| `null` | 可空 COM 对象/VARIANT；值类型不接受 null |

`$array` 支持 Double、Int32、String、Object、Byte。普通 JSON 数组在 object 参数处转为 object[]；数值敏感 API 应显式声明 Double/Int32 类型。并非所有接受 object 的 SW API 都接受 object[]，复杂接口需核对官方签名与实际返回。

`expectedDocument` 对 call/set 必填。文档及其派生对象使用实际文档句柄；无文档的应用/数学工具等使用 `session`。这不是只读判别器，方法即使名为 Get 也按高级调用处理。

超过 200 项的返回数组变成 `{array,count,items,truncated}`，剩余项用 `sw_array_read`。几何和 API 搜索也支持分页。

## 0.2.0 质量反馈字段

`sw_dimension_add` 和 `sw_features.dimensions` 同时返回 `name`（含模型名的完整名称）与 `localName`（如 `D1@草图1`）。在明确的文档内调用 `sw_dimension_set` 时优先使用 `localName`，避免首次保存或文件改名使旧全名失效。特征/尺寸自身改名后仍需重新读取。

`sw_validate` 的 `volumeMm3` 为本次选择的数值估计；`nativeVolumeMm3` 保留原始 `GetMassProperties2(Accuracy=2)` 读数，`volumeAccuracyLevel=2` 指该原始读数。`precise=true` 对复杂曲线边界的实体尝试周期面细分积分，`volumeRefinement` 给出每级面数、体积、变化量及 `converged`。无须细分或 `precise=false` 时该字段为 null。不可只依据体积一项断定几何合格或错误。

## 0.4.0 复杂特征与同轴体积

新特征只接受目标零件的句柄，要求草图编辑已结束。阵列 count 包含种子，二维阵列必须同时提供 direction2、count2>1 和正间距。圆周等距完整圈使用 angleDeg=360；逐项角度模式不得绕回种子。

扫描的 profile 与 diameterMm 必须二选一。整体放样按 profiles 顺序插值；`mode=sectionwise` 按相邻截面逐段建模，要求合并、非闭合、无导引曲线。返回 `features` 是所有放样段，`feature` 是最后一段；后续需要整体阵列时必须选中所有相关段。详细示例和精度选择见 [复杂建模指南](advanced-modeling.md)。

`sw_validate(precise=true)` 对所有实体均能识别、且含圆锥面的完整同轴形体优先使用 `volumeIntegration.method=analytic_axisymmetric_boundary`，返回每段半径、高度、内外朝向和有向体积。不匹配时保留既有数值流程；不会将近似曲面强行当作圆锥。该通道只读取几何，不改变导出行为。

## 0.3.0 精细 STEP 导出

`sw_document_save` 的 `precise` 默认为 true。纯实体零件包含非直线/圆/椭圆边界时，在临时零件内导出细分副本；完成后关闭临时文档并恢复源文档。源特征树、驱动尺寸及实体拓扑保持。此导出通道仅承诺实体几何，不承诺 PMI、配置、材料或外观元数据；需要原始导出行为时传 `precise=false`。

返回 `precision.applied`、`method`、每实体收敛步骤和 `sourceSaveFlagUnchanged`；后者只比较修改标志，不是整个模型等价性的证明。未收敛则返回工具错误，不输出未经收敛验收的新 STEP。装配、混合曲面或无需细分的文件走原始导出，`applied=false`，应检查实际返回值。

细分至少三级，收敛目标为相邻级体积变化总预算 `1e-6 mm³`；它不是最终 STEP 误差上界。独立验收固定 `1e-4 mm³`，算法不读取测试预期。精细模式会增加计算时间和 STEP 面数；详见 [精度说明](precision.md)。

对装配返回 `assembly.components`、`activeComponents`、`allActiveComponentsConstrained`、`underConstrainedComponents`、`unknownConstraintComponents`。`sw_components` 每个实例新增 `constrainedStatus`、`constrainedStatusName`、`constraintQueryError`；固定件用 `fixedComponent` 判断。抑制件不计入有效组件约束汇总。

`sw_interference.complete` 表示未发现未解析的有效组件，必须同时检查 `unresolvedComponents` 和 `suppressedComponents`。抑制件不参与检测；`count=0` 且 `complete=false` 不能作为全装配无干涉结论。

`sw_sketch_relation` 支持点间 `sgHORIZONTALPOINTS2D`、`sgVERTICALPOINTS2D`。0.4.0 将旧参数 `sgVERTPOINTS2D` 映射到正确名称；旧字符串直接传入 SW 会被静默忽略。它们与用于线段的水平/垂直关系不同；零坐标定位宜用点关系，避免创建零长度驱动尺寸。

`sw_mate_add.flip` 用于距离或角度配合，切换另一侧解；`alignment` 控制实体方向，不能代替距离/角度侧别。成功返回后仍应核对变换矩阵。本次相同前端面的 60 mm 距离配合需要 `flip=true` 才得到目标 z=+60 mm。参数语义参见 [AddMate5 官方文档](https://help.solidworks.com/2025/English/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.IAssemblyDoc~AddMate5.html)。

## 关键枚举

草图状态 `swConstrainedStatus_e`：2 欠约束，3 完全约束，4 过约束，5 无解，6 无效解，7 自动求解关闭。

基础配合 `swMateType_e`：0 重合，1 同心，2 垂直，3 平行，4 相切，5 距离，6 角度，以及 `swMateLOCK` 锁定。复杂机械配合使用 `CreateMate` 等主 API。`swAddMateError_e` 的成功值是 **1**。

视图：1 前、2 后、3 左、4 右、5 上、6 下、7 等轴测。

接口与枚举可能随 SW 版本变化，调用时以本机 `sw_api_describe` 为准。

## 0.5.0 导引定义与偏差检查

`sw_sketch_relation` 增加 `sgATPIERCE`。变截面扫描先创建路径/导引，用截面圆周点与导引建立穿透关系，再用点圆重合关系驱动半径；不要另加锁死变形的驱动直径。关系状态不能替代实际关系类型读回。

在默认原生模式中，`sw_sweep` 返回实际读回的导引数量；`sw_loft` 创建后核对实际截面、导引数量和闭合标志。`parameters.definitionVerified` 不表示精度达标。放样 `guideInfluence=0/1/2/3` 分别为下一导引/下一尖角/下一边/全局；非默认值只支持带导引的凸台。

`sw_curve_check` 是只读采样工具，返回 `maximumDistanceMm`、`sampledDeviationWithinTolerance` 以及各段最差点和最近边界点。`target=edges` 用于应生成实体边的导引；`target=faces` 用于侧面上的导引。使用真实裁剪参数范围和草图到模型变换；构造线不参与。完整用法和限制见 [guided-modeling.md](guided-modeling.md)。

## 0.6.0 显式解析导引模式

`sw_sweep(mode="analytic")` 与 `sw_loft(mode="analytic")` 使用解析构造，不调用原生 Sweep/Blend 插值。返回 `parameters.algorithm`、`nativeInterpolation=false`、`inputGeometryVerified=true`、全部输入数量和实际原生特征类型。支持范围、源依赖和示例见 [导引建模指南](guided-modeling.md)。

`sw_validate` 新增 `analyticGuided`：每项包含 `name/kind/valid/error`。输入、持久引用或辅助几何失效会令 `rebuild=false`，并加入 `featureIssues`；`sw_document_save` 在写文件前拒绝这种状态。不要只读取体积而忽略错误。

## 1.0.0 新增参数

`sw_sweep.twistAngleDeg` 为带符号角度。`mode=polynomial` 用于首个矩形截面、垂直直线路径的受控扭转，实际类型为 BaseBody，源输入变化后必须重新生成；`mode=native` 仍返回原生 Sweep，严格转角精度有失败对照。`sw_validate.volumeIntegration.method=polynomial_brep_boundary` 表示从实际边界积分。

通用 API 的 `$array:"Dispatch"` 显式传递 COM Dispatch 数组，适用于要求此类型的 Modeler 曲面缝合接口；不能用普通 Object 数组的调用成功状态代替业务返回值检查。完整语义见 [样条及扭转](freeform-modeling.md)。

## Simulation 工具参数与 COM 规则

- **专用工具单位约定**：长度/网格尺寸/位移用 `mm`，应力/模量/压强用 `MPa`，力用 `N`，扭矩用 `N·m`，密度用 `kg/m³`，温度用 `°C`，热通量用 `W/m²`，对流换热系数用 `W/(m²·K)`，频率用 `Hz`。底层 `cosworks` 原始 COM 接口按 API 签名声明的单位传入（多数为 SI）。
- **算例与网格参数**：`sw_simulation_setup.analysisType` 支持 `static`、`frequency`、`buckling`、`thermal`、`nonlinear`、`droptest`、`fatigue`、`dynamic`、`pressure_vessel`、`optimization`、`topology`；`meshType` 支持 `solid`、`shell_mid`、`shell_surface`、`mixed`、`beam`。
- **材料定义（`material`）**：
  - 库材料：`{"name": "AISI 304", "library": "可选 .sldmat 绝对路径", "body": "可选实体/组件筛选"}`。未传 `library` 时自动按当前 SW 语言目录优先搜索 `solidworks materials.sldmat`。
  - 自定义各向同性材料：`{"custom": true, "name": "...", "youngsModulusMpa": 200000, "poissonsRatio": 0.3, "densityKgM3": 7850}`，可选 `yieldStrengthMpa`、`tensileStrengthMpa`、`thermalConductivityWMK`、`specificHeatJGK`、`thermalExpansionPerK`。
- **约束定义（`restraints` 数组）**：每项含 `kind`（`fixed`、`immovable`、`symmetric`、`roller`、`hinge`、`reference`）与 `entities`（面/边/顶点句柄数组）。`kind="reference"` 另须传 `reference` 句柄及可选 `constrainTranslations`、`translationsMm`、`constrainRotations`、`rotationsRad`。
- **载荷定义（`loads` 数组）**：
  - `force`：法向模式传 `valueN` 与可选 `reverse=false`（`reverse=true` 为沿外法线拉伸）；定向模式传 `direction`（参考基准面/平面/边句柄）与 `componentsN[3]`。
  - `torque`：传 `entities`、`axis`（基准轴/圆柱面/直边句柄）、`valueNm`、可选 `reverse=false`。
  - `pressure`：传 `entities`、`valueMpa`（>0）、可选 `reverse=false`。
  - `gravity`：传 `reference`、`accelerationMS2[3]`（默认 `[0, 0, 9.81]`）、可选 `reverse=false`。
  - `temperature`：传 `entities`、`celsius`；`convection`：传 `entities`、`coefficientWM2K`、`ambientTemperatureCelsius`。
- **运行前提与原始 `cosworks` 调用规范**：Simulation 插件只绑定当前可见的活动零件或装配体文档（不支持工程图）；如当前窗口不可见，工具会自动设为可见并激活目标文档。若通过 `sw_api_invoke` 直接调用 `ICosmosWorks` / `ICW*` 原生接口，实体集合 `DispArray` 参数须传 `{"$array": "Dispatch", "items": [...]}`，而标量参考几何 `RefGeom` / `RefEntity` 须传原生 COM 对象句柄 `{"$ref": "sw:..."}`（如平面、边或基准面特征 `IFeature`，切勿对基准面传入 `GetSpecificFeature2()` 返回的 `IRefPlane`）。

### Simulation 高级算例（`sw_simulation_advanced`）

- **统一调度参数**：`mode` 必填（7 类之一），`action` 支持 `setup`（创建或更新）、`create`、`configure`、`run`、`results`、`setup_and_run`（一键创建+配置+网格+求解+提取结果）。常规 `sw_simulation` 与 `sw_simulation_results` 亦同步返回 `advancedOptions` 与 `advanced` 专项结果字段。
- **7 类高级算例 `mode` 与 `options` 关键字段**：
  1. `droptest`（跌落测试）：`dropType`（`height` | `velocity`）、`dropHeightMm`、`impactVelocityMS`、`gravityReference`、`gravityMS2`、`targetOrientation`（`parallel_to_gravity` 或平面句柄）、`targetStiffness`（`rigid` | `flexible`）、`frictionCoefficient`、`solutionTimeAfterImpactMicrosec`、`saveStepsCount`。返回 `stepEnvelope`（峰值应力/位移时间步包络）及当前步接触压力、速度、加速度。
  2. `nonlinear`（非线性分析）：`subType`（`static` | `dynamic`）、`endTime`、`steppingMode`（`automatic` | `fixed`）、`fixedTimeIncrement`、`initialStep`/`minStep`/`maxStep`、`largeDisplacement`、`largeStrain`、`controlMethod`（`force` | `displacement` | `arc_length`）、`iterativeMethod`、`solver`、`timeCurve`。返回伪时间步序列及峰值包络。
  3. `dynamic`（线性动力学）：`subType`（`modal_time_history` | `harmonic` | `random_vibration`）、`modeCount`、`startTimeSec`/`endTimeSec`/`timeIncrementSec` 或 `lowerFrequencyHz`/`upperFrequencyHz`/`frequencyPoints`、`dampingType`（`modal` | `rayleigh`）、`dampingRatio`、`baseExcitation`。返回固有频率、质量参与率、峰值包络或随机振动 RMS/PSD 响应。
  4. `fatigue`（疲劳分析）：`events`（`[{sourceStudy, cycles, loadRatio, scaleFactor, loadingType}]`）、`meanStressCorrection`（`none` | `goodman` | `gerber` | `soderberg`）、`snCurve`（`source: elastic_modulus | asme_carbon | asme_austenitic | custom` 及可选 `points`）。返回 `minLifeCycles`、`maxDamagePercent`、`minLoadFactorOfSafety`。
  5. `pressure_vessel`（压力容器设计）：`combinationType`（`linear` | `srss`）、`combinations`（至少 2 个静力算例 `{studyName, factor}`，未求解或网格不一致时自动同步网格并求解）、可选 `sclLine`（应力分类线顶点对）。返回组合 Von Mises、应力强度 INT、主应力、安全系数及线性化 SCL 结果。
  6. `topology`（拓扑优化）：`goal`（`best_stiffness_to_weight` | `minimize_max_displacement` | `minimize_mass`）、`reduceMassPercentage`、`preservedRegions`、`demoldControl`、`symmetryControl`、`thicknessControl`。返回收敛迭代次数、平滑网格质量阈值及位移/应力摘要。
  7. `optimization`（设计参数优化）：`baseStudyName`、`variables`（`[{name, minMm, maxMm, samples/stepMm/values}]`）、`constraints`（`[{metric, comparator, limit}]`）、`objective`（`{metric, goal}`）。自动驱动 CAD 尺寸重建与 FEA 迭代求解并返回最优可行解。

## Motion 机构运动学与多体动力学工具

- **插件与单位约定**：`sw_motion`、`sw_motion_setup`、`sw_motion_run` 面向装配体文档；当选择 `studyType="motion_analysis"` 或配置动力学载荷时自动加载 `cmotionsw.dll` 插件并激活装配体。输入输出长度统一为 `mm`、线速度 `mm/s`、线加速度 `mm/s²`、角度 `deg`、角速度 `deg/s` 与 `RPM`、力 `N`、力矩 `N·m`、功率 `W`、时间 `s`。
- **`sw_motion_setup` 载荷与机构特征**：
  - `motors`：`kind`（`rotary` | `linear`）、`entity`（驱动圆柱面/圆边/直边/平面句柄；单实例零件句柄自动映射至装配上下文）、`profile`（`constant` | `oscillating` | `distance` | `expression`）、`speedRpm` / `speedMmPerSec` / `amplitudeDeg` / `frequencyHz` / `displacementDeg` 等。
  - `gravity`：`axis`（`X` | `Y` | `Z` | `-Y`）或 `reference`、`reverse`、`strengthMS2`。
  - `springs` / `dampers`：`kind`（`linear` | `torsional`）、`endpoints` 双端点句柄、刚度 `stiffnessNPerMm` / `stiffnessNmPerDeg`、自由长度/角度及阻尼系数。
  - `contacts`：`components`（省略则默认全部顶层活动组件）、接触材料（`steel_dry` 等）、摩擦与恢复系数。
  - `forces`：`kind`（`force` | `torque`）、`entity`、`direction`、`reactionEntity`、`valueN` / `valueNm`。
- **`sw_motion_run` 求解与采样**：调用 `IMotionStudy.Calculate()` 后按 `sampleCount` 提取组件质心轨迹、位移、线速度/加速度、累计转角、角速度/角加速度、马达力矩/推力/功率及配合支反力的时间序列与 `{initial, final, delta, min, max, peakAbs}` 极值摘要。

## 工艺检查与几何对比工具（Utilities & 内置检查）

`sw_thickness_analysis` 的顶层统计来自射线分析，Utilities 的结果单独存放在 `utilitiesReport`。组合模式会分别运行薄壁和厚壁分析，返回 `thin` 和 `thick` 两个子结果。两项都通过才算原生完成。指定 `reportPath` 时，`savedReport` 为本次报告路径，`reportEntry` 为可打开的文件入口。

检查 `nativeStatus`。首次通过为 `verified`，重试通过为 `recovered`。若 Utilities 返回 `12015`、原生读数失败、数据无效或本次报告缺失，在会话正常关闭后重新检查。薄壁和厚壁各最多调用 8 次（首次加 7 次重试），通过即停止。初始化、选体、文件访问或关闭失败时不重试。每次使用独立结果和报告路径，`attempts` 保留返回码、`readErrors`、`dataError` 和报告入口。

达到上限仍未通过时，默认模式和严格模式均返回“原生壁厚检查失败”，CLI 退出码为 `1`。错误中的 `utilitiesReport.retryExhausted` 为 `true`。在 `both` 模式下，分别检查 `thin` 和 `thick`，已通过的模式不会重复运行。对其他未核验结果（`unverified`）或插件不可用（`unavailable`），默认模式保留 `brep_native` 结果，严格模式报错。

`sw_compare_documents` 原生对比需要两个已保存的零件。`utilitiesReport.featureReportPath` 和 `geometryReportPath` 指向实际报告文件。对于厚度和对比报告，目标已存在时改用新路径，以免混入历史报告。

- **双引擎透明策略**：`sw_geometry_analysis`、`sw_thickness_analysis`、`sw_compare_documents` 集成 `SolidWorks.Interop.gtswutilities`；若目标机器未勾选安装 `SolidWorksUtilities` 运行时组件，默认自动回退至基于 `sldworks` 原生 B-rep 拓扑扫描、面内向射线投射（`RayIntersections`）及 Parasolid 实体布尔交差引擎，并在返回顶层用 `engine: "utilities_addin" | "brep_native"` 与 `utilitiesAddInLoaded` 明确标注（传 `requireAddIn=true` 则在插件缺失时直接报错）。
- **内置工艺与曲面检查**：
  - `sw_draft_analysis`：按 `directionEntity` 或显式 `pullDirection=[x,y,z]` 与 `draftAngleDeg`（deg），结合解析曲面参数与表面法向采样将全部面严格归类为 `positive`（正拔模）、`negative`（负拔模）、`requiresDraft`（竖直壁或拔模角不足）与 `straddle`（正负跨立面/潜在底切），返回各类面数量、面积（`mm²`）与句柄。
  - `sw_hole_alignment`：提取装配体各零件的圆柱孔/圆锥孔内腔轴线并变换至装配坐标系，按 `maxDeviationMm` 与 `maxAngleDeg` 检查跨组件同轴孔对，返回对齐与偏心孔对列表及中心偏差 `deviationMm`。
  - `sw_curvature_check`：采样计算零件全部面或指定 `faceHandles` 的主曲率 `k1, k2`（`1/mm`）、高斯曲率（`1/mm²`）、平均曲率（`1/mm`）与最小曲率半径 `minRadiusMm`（`mm`），筛查小于 `minAllowedRadiusMm` 的过急弯曲或过小加工圆角面。

## Costing、Sustainability 与 Design Checker 工具（双模引擎）

- **Costing 制造加工成本核算（`sw_costing`）**：
  - `action="templates"` 可在不启动 SW 的情况下探测 `SolidWorks.Interop.sldcostingapi` 加载状态、本机 `SolidWorksCosting` 运行时安装状态与 `.sldctm`/`.sldcts`/`.sldctc` 模板列表。
  - `action="analyze"` / `"status"` 对单实体/多实体零件及装配体执行机加工（`machining`/`machined_plate`）、钣金（`sheet_metal`）、注塑（`plastic`）、铸造（`casting`）、3D 打印（`printing_3d`/`3d_print`）或结构件（`structural`/`weldment`）成本核算：优先调用原生 `ICostManager`；当本机未安装 `SolidWorksCosting` 运行时且 `requireAddIn=false`（默认）时自动启用内置 B-rep 几何与 `.sldmat` 成本库计算引擎（`engine="brep_costing"`），返回单件总成本 `totalCostPerPart`、材料/加工/装夹与模具分摊及工序明细；传 `requireAddIn=true` 则严格要求原生插件并在缺失时立即抛出明确诊断异常。
- **Sustainability 生命周期环保评估（`sw_sustainability`，实验性）**
  - `action="probe"`（`document="session"`）可在不启动 SW 的情况下探测 `SldGreen`、`swGreenU.dll`/`swGreenTPU.dll` 与 GaBi LCA 引擎安装状态及 `materials process.dat`；`action="status"` 读取当前文档材料、质量/表面积与就绪诊断（仅含 SustainabilityXpress 时保持 `ready=false` 并暴露 `nativeEngineReady=true`）。
  - `action="analyze"` 优先调用完整 `swGreenU.dll` 插件（`engine="sustainability_addin"`）；不可用且 `requireAddIn=false`（默认）时平滑启用基于实测 B-rep 质量/表面积、`.sldmat` `matid` 中英文映射与 `materials process.dat` 的内置 LCA 引擎（`engine="lca_native"`），计算碳足迹（`carbonFootprintKgCo2e`）、总能耗（`totalEnergyMj`）、空气酸化（`airAcidificationKgSo2e`）与水体富营养化（`waterEutrophicationKgPo4e`）分阶段拆解、替代材料减排对比及报告导出；传 `requireAddIn=true` 时强制要求完整原生插件许可。
- **Design Checker 标准合规检查（`sw_design_checker`）**：
  - `action="standards"`（`document="session"`）返回 4 套内置标准（`iso`/`gb`/`ansi`/`manufacturing_readiness`）及本机 `dsgnchk\Data\*.swstd` 标准文件；`action="check"` 在原生 `dsgnchku.dll` 可用时调用 `RunDesignCheck5`（`engine="design_checker_addin"`），否则当 `requireAddIn=false`（默认）时自动运行内置规范与 B-rep `Check3` 引擎（`engine="native_standards"`）并支持 `.xml`/`.json`/`.doc` 报告及安全 `autoCorrect`，返回 `failedCheckCount`、`failedItemCount` 与各严重等级明细；传 `requireAddIn=true` 时严格拦截缺失原生插件。

## DimXpert 与 TolAnalyst 公差分析工具

- **DimXpert 智能公差方案（`sw_dimxpert`）**：封装 `SolidWorks.Interop.swdimxpert`，支持 `inspect`、`auto_scheme`（`prismatic`/`turned`、`geometric`/`plus_minus`、`linear`/`polar`）、`insert_datum`、`insert_size`、`insert_location`、`insert_basic`、`insert_angle`、`insert_pattern`、`insert_gtol`、`delete_all`、`show_tolerance_status`、`configure_schema` 与 `import_scheme`。统一使用 `mm` 与 `deg` 传参并自动读取文档单位与清理选择集。
- **TolAnalyst 公差叠加分析（`sw_tolanalyst`）**：支持 `probe`、`extract`（从打开零件/装配体提取 DimXpert 公差、驱动尺寸及配合关联）与 `analyze`（`mode="1d"` / `"3d"` / `"both"`）。在缺失 `SwAddinTolAnalyst.dll` 时：`requireAddIn=true` 明确报错拦截；`requireAddIn=false`（默认）采用 `engine="tolerance_chain_native"` 计算 Worst-Case、RSS、Modified RSS（Bender 因子）、`Cp`/`Cpk`/`Yield`/`DPMO`、灵敏度向量与方差贡献度占比（同步输出当前 `unit` 与 SI 米值）。

`vector3D.worstCaseResultantMethod` 为 `exact_vertices` 或 `upper_bound_only`。后者不返回精确值，使用 `worstCaseResultantUpperBound`。`capability.yieldMethod` 给出分布求值方式，`measuredProcess=false` 标记设计估算。相关项和过程漂移需另评估。

## Flow Simulation CFD 与 Plastics 注塑仿真工具

- **Flow** 用 `sw_flow_project` 从模板创建或从现有工程克隆，用 `sw_flow_feature` 指定面、边界、网格和目标。`sw_flow_results` 从 FLD 获取测点、历史及规则采样。会话项目只用于内置估算。原生求解须选择已有工程，详见 [运行限制](compatibility.md)。
- **Plastics** 支持安装探测、材料查询和工程估算。温度、压力、几何、时间分别使用 °C、MPa、mm、s。`sw_plastics` 的严格模式拒绝将估算当作原厂结果。`sw_plastics_study` 可加载插件并读取已有算例。2.2.0 的 `read` / `results` / `preflight` 也可仅传本地零件绝对路径 `path` 和 `configuration` 离线读取，不能同时传 `document`。读取前后核对 `.sync` 绑定，按 `fp`、`fpw` 或 `cfpw` 隔离各阶段的报告、错误与指标。历史结果的 `verifiedThisRun` 始终为 `false`。

## DFM 可制造性、脱模倒扣与对称性检查工具

- **DFM 全维度可制造性检查（`sw_dfm_check`）**：纯原生 B-rep 与内向法线射线检查，支持 `mode="all"|"cnc"|"injection_mold"|"sheet_metal"|"fdm"`，核查壁厚分布、CNC 内圆角、深窄型腔深径比、小孔径与孔长径比（`L/D`）、薄筋高厚比、拔模角、倒扣与钣金折弯/孔边距，返回 `pass`/`warning`/`fail`/`unknown`/`notApplicable` 分项及涉事几何。`all` 仅为概览，`manufacturable=null`。单工艺仅明确通过或失败时返回布尔值。
- `mode=fdm` 单独评估成形方向与候选摆放、壁厚、悬垂、配合试片和拓扑。`fdmProfile.buildVolumeMm` 只接受用户提供的打印尺寸。缺失时包络为 `unknown`，不自动拆件。参见[打印参数说明](../skills/solidworks/references/3d-print.md)。
- **精确脱模倒扣与分型检查（`sw_undercut_check`）**：沿指定开模方向 `pullDirection` / `directionEntity` 双向发射 `RayIntersections` 射线并结合面法向点积与 `minDraftAngleDeg`，区分正/负拔模、零拔模直壁、侧抽芯倒扣与跨模面（Straddle），输出倒扣面数、面积/投影面积（mm²）及滑块建议；`evaluateCandidateDirections=true` 可同步评估 6 个正交候选脱模方向。
- **高精度几何与拓扑对称性检查（`sw_symmetry_check`）**：支持 `XY`/`YZ`/`XZ`/`auto`、`planeEntity` 或自定义平面与旋转对称阶数（`checkRotational`），在隔离内存临时副本上执行 `IBody2.Copy` + `ApplyTransform` 镜像求交体积对比与面拓扑配对，并在 `finally` 释放全部临时 COM 对象（确保特征树、实体数、体积及保存脏标记零污染）。

## 新增插件 API 目录与帮助空间

除主 API 与 `SolidWorks.Interop.cosworks` 外，`ApiCatalog` 还索引下列 6 个官方插件 Interop 程序集。通过 `sw_capabilities` 返回的 `data.api` 核对各库的 `*InteropLoaded` 状态。用 `sw_api_search` 和 `sw_api_describe` 只读检索已加载的 Interop 元数据。

- `SolidWorks.Interop.swmotionstudy`（`motionInteropLoaded`，帮助空间 `swmotionapi`）
- `SolidWorks.Interop.gtswutilities`（`utilitiesInteropLoaded`，帮助空间 `swutilitiesapi`）
- `SolidWorks.Interop.sldcostingapi`（`costingInteropLoaded`，帮助空间 `swcostingapi`）
- `SolidWorks.Interop.sustainability`（`sustainabilityInteropLoaded`，帮助空间 `swsustainabilityapi`）
- `SolidWorks.Interop.dsgnchk`（`designCheckerInteropLoaded`，帮助空间 `swdesigncheckerapi`）
- `SolidWorks.Interop.swdimxpert`（`dimXpertInteropLoaded`，帮助空间 `swdimxpertapi`）

## 拓扑优化结果

`sw_simulation_advanced` 的拓扑结果在 `advanced.plotSummaries` 中保留全部可读取图表。SW 2026 SP5.2 对应的 `ICWResults.GetPlotDefinition` 实测返回 53（网格品质）和 70（材料质量）。`materialMassPlotsFiltered=true` 时只把类型 70 归入 `materialMassPlots`。无法识别的图表仍列在完整清单中。其他版本沿用原列表，不能依据该字段名推定图表类型。

兼容字段 `converged` 按 `convergenceBasis` 给出结果可用性判断。`solverConvergenceVerified=false` 时，结果步数不能证明求解器的真实迭代次数。请另查求解器日志核实收敛及最终质量。

## 插件和版本保护

`sw_api_invoke` 仅支持受限的 COM 方法和属性。禁止模拟鼠标或键盘、操纵界面控件、使用 `JournalManager` 或运行宏。调用这类成员会返回 `API_MEMBER_BLOCKED`。仍可只读检索元数据，检索到签名不代表允许调用。

- `sw doc addins` 在未连接时读取机器级通用及目标年度 Addins 注册表，去重后返回 CLSID、标题、ProgID 和用户启动偏好。它不会发现所有内置模块。连接后可查询 Simulation 的可用命令、回调及 CAM 状态。
- `sw doc addins --action bind --plugin <CLSID>` 或传入清单中的 ProgID。只向当前 SW 请求已加载对象，不加载指定路径。返回的 `handle.ref` 可供 `sw select api-invoke` 使用。`handle.interfaces` 只列常见接口，可能为空。卸载插件后须重新绑定。
- `sw doc addins --action cam` 读取 2026 版 CAM 的 `GetCWApp().GetVersion()`，不创建加工操作。
- 2026 SP5.2 在空实例新建或打开首个文档前，CLI 临时停用已加载的 CAM。`camPausedForOpen` 表示本会话有待恢复的 CAM。已有文档时不卸载插件，若 CAM 仍加载则拦截另开文件和默认新建装配体。复用已打开文件不受影响。`sw doc new --kind part --keep-cam true` 保留当前加载状态。创建装配体时强制保留 CAM 有原生退出风险。
- 使用同一会话的 `sw doc close` 关闭最后一个文档后，检查 `camRestoreWarning`。手工关窗、守护进程重启或跨客户端操作可能打断自动恢复。确认所有文档已关闭后可执行 `sw doc addins --action restore_cam`。需要手动暂停时，在空实例中执行 `sw doc addins --action pause_cam`。这些操作不改写 CAM 启动偏好。
- SW 2026 初次加载 Simulation 时，若 SW 只启用一个非 Designer 级别命令，则请求该级别。已有回调时保留当前许可。多个选项或缺少命令枚举时沿用系统默认顺序。`sw doc addins --action simulation --license premium` 可显式请求指定级别，支持 `standard`、`professional`、`premium`、`designer`，可能占用网络许可。`requestedEdition` 是会话请求记录。若返回 22 或拓扑结果为空，请先复查原算例和许可，避免重复求解。
- `api.libraries` 列出已加载的 Interop。`swpublished`、`swdocumentmgr` 及 `api.nativeTypeLibraries` 中的原生类型库仅支持检索。用 `sw select api-search --library camworks --query "ICWApp5 GetVersion"` 查看原生签名。原生参数显示外层 VARIANT 类型及方向标记，不展开指针和自定义类型。`api-describe` 与 `api-invoke` 仅解析 Interop 目录。
