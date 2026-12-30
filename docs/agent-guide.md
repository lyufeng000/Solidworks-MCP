# Agent 精确建模指南

目标是保留可编辑的参数、合理约束和可复核的几何结果。工具数量与使用次数都不是建模质量指标，应为每一步选择有明确语义、能验证结果的工具。

按[建模与工程验收](engineering.md)分开记录强制验收项、设计建议和工艺条件。先列独立目标和容差，再调用工具。计算精度、图纸公差、工艺能力分别核实。

## 开始之前

先调用 `sw_session_status` 只读检查进程。所有 Agent 和子代理禁止使用隐藏实例和独立桌面，包括测试和自编脚本。只连接当前交互式默认桌面上可见、不透明的实例。多实例时用 `sw_connect` 的 `processId` 或 `targetDocument` 定位。发现任务外文档就停止操作，按[会话保护和恢复](session-monitoring.md)处理。随后读 `sw_documents`，确认目标文档、修改状态、`activeSketch` 和 `selectionCount`。只有任务授权编辑的文档才能修改；测试在新文档中进行。使用 `sw_document_activate` 显式激活，随后始终传同一 `document` 句柄。

## 人机实时协同

与用户在同一个 SOLIDWORKS 界面交替操作（人选几何或画一半、AI 接着建模/核验）时：
1. **感知人类上下文**：连接后查看 `runningCommand`、`documents[].activeSketch` 与 `documents[].selectionCount`。若用户正在编辑草图且任务需紧接着画实体/特征，确认是继续在该草图绘制还是先 `sw_sketch_end` 结束并完全约束；若用户未退出当前属性页命令，先提示或等待确认再改。
2. **读取用户鼠标选中对象**：调用 `sw_select(document, readOnly=true)` 获取用户在画面中点选的面、边、顶点、特征、草图段或尺寸，直接提取返回中的 `entity.ref` 句柄和 `clickPointMm` / 几何摘要用于打孔、圆角、拉伸或配合，**不要**先清空选择或猜测面索引。
3. **协同保存与不关用户窗口**：需要保存且已获原文件覆盖授权时调用 `sw_document_save(document, path="", overwrite=true)` 原地调用 `Save3` 保存；阶段完成向用户交付结果后，**保持用户正打开的文档与 SW 窗口处于开启状态**，让用户可立即继续查看或操作。

从需求提取：零件单位、坐标基准、关键尺寸、孔径/孔距、配合面、材料、加工公差、是否需要工程图。缺失的非关键尺寸可以采用明确标注的假设；影响配合、制造或功能的尺寸需要用户给定，不能把示意图比例当成精确尺寸。

按设计依赖安排特征。先确定功能基准、定位、承载路径和必要过渡，装饰性圆角通常后置。模型需要重复修改时，优先尺寸、方程、配置和阵列，减少依赖易变化的边序号。

## 建模闭环

1. 读取当前配置、文档单位、特征树、尺寸、方程、设计表、外部引用和相关几何。记录修改前的告警。
2. **定位**：使用句柄，必要时持久引用；几何筛选允许多个候选时先继续测量，不猜测第一项。
3. **操作**：使用专用工具；扩展操作必须先读接口签名和对应文档。
4. **读回**：检查尺寸实际数值、特征错误、约束状态、实体数量和关键几何。
5. 用 `sw_validate(expectations=...)` 核对配置、实体、六极值、体积、驱动尺寸与指定孔。草图另查 `sketchStatus` 和具体角色。隐蔽面补截面或几何证据。获准的参数试改应在隔离模型中复验、恢复并读回。装配另查清单、姿态、干涉和间隙。
6. 指定工艺后用 `sw_dfm_check`。`all` 不给全工艺合格结论。打印尺寸由用户提供，未给出时 `mode=fdm` 仅报告所需空间，不自动拆件。按实际材料、层向和试片核对强度与配合。

API 返回 `false`、`null` 或错误枚举时，不把 MCP `ok=true` 当成建模成功。通用入口只表示 COM 调用被完成；方法返回值的业务含义仍要解释。

## 单位和坐标

专用工具参数中 `Mm` 表示 mm，`Deg` 表示度。通用 API 均沿用 SW 原生单位，长度 m、角度 rad。质量属性数组的字段顺序要查对应 API，不凭名称猜测。

草图坐标是局部坐标。默认前三个基准面在本机模板中按前/上/右排序，但用户模板可能不同，应查看特征树。实体面草图通过 `ModelToSketchTransform` 变换坐标；装配组件的面/边必须用 `sw_component_entity` 转换到装配上下文。

## 草图与尺寸

- 先建立重合、水平、垂直、相切、同心等合理几何关系，再加驱动尺寸。
- `sgFIXED` 只适用于明确需要固定的参考几何，不能用于掩盖欠约束。
- 直径/半径由 `sw_dimension_add` 的返回 `displayType` 核实，修改后核对实际 `systemValue`。
- `sw_sketch_fully_define` 是辅助工具。它可能只确定孔间距，孔阵列仍会整体浮动。先明确中心到原点/基准的尺寸，再补其他约束。
- `constrainedStatus=3` 才是完全约束。活动驱动草图按交付要求验收，抑制和系统派生的草图保留原始状态。明确记录有意保留的自由度，解决过约束和无解。批处理可加 `"require":{"constrainedStatus":3}` 防止欠约束后继续拉伸。

### 例：100×60×20 mm 基板

以下句柄是占位示例，执行时使用真实返回值。

```text
sw_document_new(kind="part") → document
sw_sketch_begin(document, planeIndex=0)
sw_sketch_entities(document, entities=[
  {kind:"rectangle", start:[0,0], end:[100,60]}
])
sw_sketch_fully_define(document) → 检查 constrainedStatus=3
sw_sketch_end(document) → feature.ref
sw_extrude(document, sketch=feature.ref, depthMm=20)
sw_validate(document)
```

验收：一个实体、体积 120000 mm³、精确包围盒 `[0,0,0,100,60,20]`、无特征错误、草图完全约束。检查 `sw_features` 中尺寸后，可用 `sw_dimension_set` 改为 25 mm，预期体积 150000 mm³。

### 例：四孔安装板

基板上四孔中心分别为 `(20,15)`、`(80,15)`、`(20,45)`、`(80,45)`，孔径 8 mm。

先对第一孔加直径 8 mm；通过 `ISketchArc.GetCenterPoint2` 取中心。模型原点通过 OriginProfileFeature→`IFeature.GetSpecificFeature2`→`ISketch.GetSketchPoints2` 获取。再添加中心到原点的水平 20 mm、垂直 15 mm 两个尺寸。

对该矩形孔阵列可采用等半径、水平、垂直关系（FullyDefine 的关系掩码 7），再检查完全约束。若草图建在 z=0、实体向 +z 拉伸，切除方向需指向实体，当前测试采用 `reverse=true`。

四通孔切除后预期体积：

```text
100 × 60 × 20 − 4 × π × 4² × 20 = 115978.761403405 mm³
```

完整可执行调用顺序见 `tests/features.py`，包含孔径和定位尺寸、R2 圆角、1×45° 倒角、持久引用和旋转轴验收。

## 装配

第一件通常固定，其余组件先设置大致但明确的位置，再添加配合。`sw_component_add` 使用变换矩阵读回，避免 AddComponent5 的初始放置被误认为精确定位。

选取零件面后调用 `sw_component_entity`，获得特定实例的装配面。两个实例引用同一个零件文件时，尤其不能直接选择零件文档中的同一面。

先对配合基准面创建 `sw_reference_create` 持久引用。添加配合触发重建后，旧面句柄可能失效；每次配合前重新 `sw_reference_resolve`，再映射到组件上下文。若持久引用因拓扑变化也失效，应重新按几何语义查找，不能猜面序号。

基础配合完成后检查错误枚举、重建、组件实际变换及剩余自由度。单个面重合只限制部分自由度，不能宣称装配“完全约束”。需要锁定的位置还应补充轴线、平面或其他设计基准配合。

`sw_components.constrainedStatus=2` 表示欠约束，3 表示完全约束。固定件单独检查 `fixedComponent`，抑制件不参与有效自由度统计。同心配合即使 `lockRotation=true` 仍保留轴向自由度，需要距离或端面配合。对于运动机构，按设计保留自由度，不能机械地给每个组件锁转。

干涉工具主动清空选择后扫描整个装配。验收时区分穿透和接触：默认 `coincidence=false`，相接触面不计作干涉。正体积干涉应列出组件对和体积；压配等设计允许的干涉需要单独说明。

检查 `complete`、`unresolvedComponents`、`suppressedComponents` 后再下结论。微小间隙与过盈建议在设计边界两侧测量，例如半径 10 mm 的孔对 9.995、10、10.005 mm 芯轴，并与解析相交体积比较。完整可执行轴系场景见 `tests/mechanical.py`。

交叉曲面零件默认使用 `precise=true` 临时实体细分积分。检查 `volumeRefinement.converged` 和最终 `volumeMm3`，同时保留 `nativeVolumeMm3` 作为原始读数；`volumeAccuracyLevel=2` 与收敛变化量均不是误差上界。要同时读取驱动尺寸、曲面参数、包围盒，并用独立内核验收高精度 STEP。不得为获得“通过”而放宽原定容差。精细 STEP 导出还需核对 `precision.applied`；该路径保留源参数模型，但仅交付实体几何，需要 PMI/配置/材料信息时使用原始导出并单独验收。

## 扩展能力查找

| 需求 | 可搜索的 API 关键词 |
|---|---|
| 线性/圆周阵列 | `IFeatureManager LinearPattern`、`CircularPattern` |
| 扫描/放样 | `Sweep`、`Loft`、`CreateDefinition` |
| 壳/拔模 | `Shell`、`Draft` |
| 方程/配置 | `IEquationMgr`、`IConfigurationManager` |
| 材料 | `IPartDoc Material` |
| 工程图视图 | `IDrawingDoc CreateDrawView` |
| 钣金 | `SheetMetal`、`BaseFlange`、`EdgeFlange` |

这些是发现入口，不是已经验证的配方。先查签名、单位、选择 mark 和特征定义的访问方式。需要 `AccessSelections` 的特征定义必须按官方要求释放访问，不能省略。

## 保存与交付

尺寸全名包含模型名，首次保存可能使先前的全名失效。需要保存后继续驱动参数时，保留 `sw_dimension_add.localName` 或重新读 `sw_features.dimensions`，再配合明确的 document 调用 `sw_dimension_set`。不要自动把失效全名套到另一个文档。

先保存原生模型，随后导出所需中性格式，并确认目标路径和错误/警告码。原生装配依赖零件路径；移交多文件装配应规划共同目录或使用经过验证的 Pack and Go API，不只复制一个 SLDASM。

最终说明应包含实际建成的特征、关键尺寸、约束/干涉状态、文件路径和未解决问题。不要把可搜索到的 API 当成已完成建模成果。

修改或新建文件向用户交付前，区分工作模式：
- **离线文件交付模式**（MCP 自行启动 SW 或从磁盘打开文件改完交付）：确认没有用户接手且完成 `sw_document_save`（及必要的视图截图）后调用 `sw_document_close(document, releaseProcess=true)` 关闭目标文档并释放空闲 `SLDWORKS.exe` 进程，解除文件独占锁，避免用户无法打开或触发多实例冲突。
- **人机实时协同模式**（附着在用户自己已打开画图的 SW 窗口上协同操作）：保留用户的文档与 SW 窗口打开（按需用 `sw_document_save(document, overwrite=true)` 原地保存），不擅自关闭用户窗口。


## 阵列、扫描和放样

复杂特征使用 0.4.0 专用工具，完整示例见 [复杂建模指南](advanced-modeling.md)。阵列后读回每个孔的解析圆柱中心，不能只看实例数量；扫描验证路径、截面均完全约束及实际局部坐标；圆形锥段按设计选择逐段放样，不能假定整体平滑放样会得到精确圆锥。

面定位先用解析 `ISurface.PlaneParams` 或 `CylinderParams`，近似面包围盒不用于微小间隙验收。总成必须分别检查位置、自由度、配合错误、检测范围完整性，以及保存后重新打开的结果。

## 导引与闭合特征

先定义路径和导引，再用明确的 Pierce 关系驱动截面。创建后读回特征定义，并调用 `sw_curve_check`；不要将导引数组长度、重建成功或完全约束当作形状精度。默认原生插值对圆弧导引和四圆闭合环有超差记录；已支持的解析几何族可显式选择 `mode=analytic`，并检查 `analyticGuided` 的全部 `valid`、实际算法和独立 STEP。用法见 [导引建模指南](guided-modeling.md)。

配合面必须同时匹配几何类型、半径、轴向和中心位置。多条同径通道不能仅按半径取第一个面；完全约束仍可能得到错误位置，必须读回每个实例的变换矩阵。

## 样条与受控扭转的交付流程

二维三次样条使用 `sw_sketch_spline`，控制点采用草图局部 mm。只有明确以控制多边形定义形状时才请求 `fixedShape=true`；截面、路径、孔和定位仍需驱动尺寸。受验证的四样条放样采用 `guideInfluence=3`，随后检查实际导引边界。

严格矩形直轴扭转使用 `sw_sweep(mode="polynomial", twistAngleDeg=...)`，保留设计参数与源草图。结果是显式生成的 BaseBody；源输入改变后须在新零件重新生成，不能宣称原实体已自动更新，也不能删除一致性属性绕过拒绝保存。原生恒定扭转存在局部几何超差，不能凭体积接近正确验收。

交付前检查 `polynomialTwist`、体积、极值、完整约束、装配干涉和保存重开；对 STEP 运行独立内核复核。可复用 [实机完整场景](../tests/freeform.py)，具体范围见 [使用准入](production-readiness.md)。

## 操作等待与弹窗

建模请求长时间未返回时，并行调用 `sw_session_status`；发现阻塞时记录请求并停止后续操作，禁止操作控件。不能把超时当作已撤销，也不能盲目重试写操作。激活文档返回 `needsRebuild` 时执行重建/验证后再使用几何结果。详见 [弹窗与等待状态](session-monitoring.md)。
