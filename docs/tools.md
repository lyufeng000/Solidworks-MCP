# 工具接口

实际 JSON Schema 由 MCP `tools/list` 返回，参数名采用文中 camelCase。工具均返回文本 JSON 和相同的 `structuredContent`；图像工具另外返回 `image/png` 内容块。

当前发布版的 Schema 快照见 [tool-schema.json](tool-schema.json)。

成功：`{"ok":true,"data":...}`。失败：`{"ok":false,"error":"...","type":"...","hresult":"...","recovery":"..."}`，并设置 MCP `isError=true`。

## 工具索引

| 工具 | 核心参数 | 用途 |
|---|---|---|
| `sw_capabilities` | 无 | 统计、单位及调用规范 |
| `sw_api_search` | query, offset, limit | 检索接口、属性、方法、枚举 |
| `sw_api_describe` | type, member? | 获取完整真实签名或枚举值 |
| `sw_api_invoke` | handle, interfaceName, member, arguments, operation, expectedDocument | 调用主 API |
| `sw_array_read` | handle, offset, limit | 读取被分页的返回数组 |
| `sw_connect` | launch=false, visible=true, processId?, targetDocument?, closeEmptyInstances=false | 多实例 ROT/Z-order 智能寻址，自动跳过空实例直连用户活动实例 |
| `sw_session_status` | 无 | 绕过 COM 队列的进程（含 `allProcesses` 全实例列表）与对话框只读状态 |
| `sw_documents` | 无 | 打开文档、状态、`activeSketch`、`selectionCount` |
| `sw_document_new` | kind, template? | 新建 part/assembly/drawing |
| `sw_document_open` | path, readOnly=true | 打开原生文件（若在另一实例已打开，空实例自动切换复用或报错防只读冲突） |
| `sw_document_activate` | document | 激活明确文档 |
| `sw_document_close` | document, discardChanges=false, releaseProcess=false | 关闭文档并释放文件锁；releaseProcess=true 且无其他打开文档时退出并释放空闲 SW 进程 |
| `sw_document_save` | document, path="", overwrite=false, precise=true | 保存/导出；已保存原生文件传 `path=""`+`overwrite=true` 走 `Save3` 原地保存 |
| `sw_features` | document | 特征、子特征、尺寸、错误 |
| `sw_select` | document, entities[]?, mark=0, append=false, readOnly=false | `readOnly=true` 读取用户鼠标选中的实体与点击坐标；否则设置/清空选择 |
| `sw_reference_create` | document, handle | 创建持久引用 |
| `sw_reference_resolve` | document, base64 | 恢复持久引用 |
| `sw_sketch_begin` | document, support?, planeIndex=0 | 开始二维草图 |
| `sw_sketch_entities` | document, entities[] | 创建基本草图元素 |
| `sw_sketch_spline` | document, controlPointsMm, knots?, fixedShape=false | 二维三次 B-spline，校验节点并读回形状 |
| `sw_sketch_relation` | document, entities[], relation | 添加几何关系 |
| `sw_dimension_add` | document, entities[], positionMm[], value, unit, dimensionType | 创建驱动尺寸并读回 |
| `sw_dimension_set` | document, name, value, unit | 修改命名尺寸并重建 |
| `sw_sketch_fully_define` | document, datum?, relationMask=0 | 补尺寸及可选关系 |
| `sw_sketch_end` | document | 退出草图并返回特征 |
| `sw_extrude` | document, sketch, depthMm, cut, endCondition, reverse, name? | 拉伸凸台/切除 |
| `sw_revolve` | document, sketch, axis, angleDeg=360, cut=false, name? | 旋转实体/切除 |
| `sw_fillet` | document, edges[], radiusMm, name? | 统一半径圆角 |
| `sw_chamfer` | document, edges[], widthMm, angleDeg=45, name? | 距离角度倒角 |
| `sw_reference_plane` | document, reference, offsetMm, reverse=false, name? | 相对基准面/平面面创建偏置基准 |
| `sw_linear_pattern` | document, features[], direction, count, spacingMm, direction2?, count2=1, spacing2Mm=0, reverse/ reverse2, geometryPattern | 一维/二维特征阵列 |
| `sw_circular_pattern` | document, features[], axis, count, angleDeg=360, equalSpacing=true, reverse, geometryPattern | 圆周特征阵列 |
| `sw_sweep` | document, path, profile? / diameterMm?, mode=native, cut=false, merge=true, guides[]? | 原生扫描或显式解析构造 |
| `sw_loft` | document, profiles[], mode=smooth, guides[]?, cut=false, merge=true, closed=false, guideInfluence=0 | 整体、逐段或显式解析构造；返回 features |
| `sw_geometry` | document, kind=bodies, offset, limit | 零件实体/面/边 |
| `sw_curve_check` | document, sketches[], target=edges, samplesPerSegment=33, toleranceMm=1e-6 | 裁剪草图曲线到实体边/面的采样偏差 |
| `sw_validate` | document, precise=true | 重建、草图状态、体积、精确包围盒 |
| `sw_component_add` | document, path, translationMm[], fixedComponent=false | 组件插入、定位 |
| `sw_components` | document | 组件信息和原生变换 |
| `sw_component_transform` | document, component, translationMm[], rotation? | 设置组件矩阵并读回 |
| `sw_component_entity` | document, component, sourceEntity | 零件实体映射到装配 |
| `sw_mate_add` | document, entities[2], mateType, alignment, distanceMm, angleDeg, lockRotation=false, flip=false | 基础配合；同心锁转、距离反向 |
| `sw_interference` | document, coincidence=false | 全装配干涉 |
| `sw_view_capture` | document, path, view=7, width=1280, height=960 | BMP 文件与 MCP PNG 图像 |
| `sw_simulation` | document, studyName? | 读取 Simulation 算例、网格、材料、载荷/约束、云图及句柄 |
| `sw_simulation_setup` | document, studyName, action=create, analysisType=static, meshType=solid, material?, restraints?, loads?, itemName?, modeCount?, steadyState=true | 创建/配置/激活/删除算例并设置材料、约束与载荷 |
| `sw_simulation_run` | document, studyName?, elementSizeMm?, toleranceMm?, quality=high, remesh=false, solve=true | 生成网格并求解算例，返回网格质量与云图列表 |
| `sw_simulation_results` | document, studyName?, step=1, stressComponent=von_mises, displacementComponent=ures, fosCriterion=von_mises, reactionEntities?, activatePlot? | 读取应力/位移/应变/安全系数/支反力/模态/屈曲/热结果与激活云图 |

带 `?` 的参数可省略。文件路径必须绝对。输出目录须已存在。STEP AP 版本、STL 精度等沿用 SW 设置；如需指定，先检索对应首选项 API 并在操作后恢复设置。`precise=true` 对含复杂曲线边界的纯实体零件 STEP 额外应用临时副本细分，详见下文。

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

`sw_mate_add.flip` 只用于距离配合，切换另一侧的距离解；`alignment` 控制实体方向，不能代替距离侧别。成功返回后仍应核对变换矩阵。本次相同前端面的 60 mm 距离配合需要 `flip=true` 才得到目标 z=+60 mm。参数语义参见 [AddMate5 官方文档](https://help.solidworks.com/2025/English/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.IAssemblyDoc~AddMate5.html)。

## 关键枚举

草图状态 `swConstrainedStatus_e`：2 欠约束，3 完全约束，4 过约束，5 无解，6 无效解，7 自动求解关闭。

基础配合 `swMateType_e`：0 重合，1 同心，2 垂直，3 平行，4 相切，5 距离，6 角度。复杂机械配合使用 `CreateMate` 等主 API。`swAddMateError_e` 的成功值是 **1**。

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
