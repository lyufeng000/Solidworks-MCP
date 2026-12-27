# 建模与工程验收

先把功能要求写成可以独立验证的目标。每次验收记录文档、配置、基准、单位、目标值、允许偏差、实测值、证据来源和未覆盖项。图纸或用户给出的要求优先。未给出功能尺寸、工艺或设备能力时，保留待核实项。

## 哪些需要强制，哪些取决于设计

| 层级 | 适用范围 | 执行方式 |
|---|---|---|
| 必须核实 | 所有正式交付 | 目标文档与配置正确，重建、特征问题、实体类型及数量、关键尺寸、接口与保存结果已检查。已有问题与本次新增问题分列。 |
| 推荐做法 | 可编辑参数模型 | 用功能面、安装轴、对称面或原点作基准，保留设计意图。关系优先、尺寸驱动、阵列复用。功能圆角按依赖建立，装饰修边通常后置。 |
| 项目条件 | 按图纸、用途、材料和制造路线 | 测量和制造公差、工艺阈值、配合等级、载荷及寿命、允许自由度、打印方向和机台空间。 |
| 固定回归 | 仓库有独立真值的夹具 | 按[数值回归标准](precision.md)比较。计算偏差、制造公差和统计过程能力分别记录。 |

新建优先采用符合项目要求的 MMGS 模板，既有文档保留原单位和引用关系。高层建模参数按字段使用 mm、deg。`IDimension.SystemValue` 的常规线性和角度量用 m、rad。Flow 边界量通常用 SI。Plastics 的 `meltTempC`、`packPressureMPa`、`wallThicknessMm`、`fillTimeSec` 分别用 °C、MPa、mm、s。底层 COM 及研究文件逐字段查定义。

## 零件

`sw_validate` 强制重建并返回 `activeConfiguration`、`documentUnitSystem`、`featureIssues`、`sketches`、各实体 `exactBoxesMm`、整体 `combinedBoxMm` 及体积。整体六极值按模型坐标排列为 `[xmin,ymin,zmin,xmax,ymax,zmax]`，含隐藏实体。体积保留原始值和积分方法。体积和外形一致时仍可能有孔位、孔向、装配面或内部结构偏差。

- `sketches[].role` 区分活动驱动候选 `driving`、抑制 `suppressed`、平展型式的系统派生 `systemDerived` 与读取失败 `unknown`。保留 `status`、`ownerType` 和错误信息。只按明确的状态和父特征排除，不能按本地化名称或“已吸收”排除。
- `sketchStatus` 报告 `pass/fail/unknown/notApplicable`。没有适用草图时 `allSketchesFullyConstrained=false`，导入体另验边界。驱动草图应完全定义，仍需确认尺寸和关系符合意图。临时草图或有意保留的自由度要写明用途和范围，不能用全部固定掩盖欠约束。专用解析导引与扭转工具仍有独立硬性契约。
- 修改前核对配置、方程、设计表、外部引用与上下游依赖。在获准的隔离模型上，可把主尺寸改为设计范围内另一值，验证从属尺寸、对称、孔位与壁厚的响应，再恢复并重建核对。检查关键连接和内腔时增加剖面、局部尺寸或解析边界证据。

### 显式目标

以下为 `sw view validate --stdin` 的 JSON 示例。模型为 XY 基板，沿 +Z 拉伸并切出一个轴向通孔。请替换句柄、配置及尺寸名。每个容差都是该目标在相同单位下允许的绝对偏差。

```json
{
  "document": "<零件句柄>",
  "expectations": {
    "configuration": "Default",
    "solidBodies": 1,
    "boxMm": [0, 0, 0, 100, 60, 20],
    "boxToleranceMm": 0.001,
    "volumeMm3": 118994.69035085126,
    "volumeToleranceMm3": 0.001,
    "dimensions": [{"name":"D2@草图2","value":20,"unit":"mm","tolerance":0.001}],
    "holeCount": 1,
    "holes": [{
      "centerMm": [20, 24, 10], "diameterMm": 8, "depthMm": 20,
      "toleranceMm": 0.001, "axis": [0, 0, 1], "angularToleranceDeg": 0.01
    }]
  }
}
```

`expectations` 为可选对象。提供时至少给一个目标，使用 camelCase。`acceptance.checks` 逐项给出 `expected/actual/status`。只核对列出的目标和重建错误，另查特征警告与草图。未知字段、非法数值与缺少配套容差会报错。`dimensions` 采用活动配置中的真实尺寸名，单位可选 `mm/m/deg/rad`。

`holeCount` 核对识别到的孔组数量。`holes` 按完整单柱面直圆孔核验，中心为轴向中点，位置取三维距离，直径与可选深度用同一绝对容差。指定轴线时必须给角度容差，反向等效。每个目标必须唯一匹配且不能重复占用。复杂孔、相交孔、倒角、螺纹、开口轮廓或拔模面需补充截面和其他证据。该检查不能验证盲孔开口方向或代替形位公差评定。

### 批处理防止带错继续

`sw batch` 的步骤可附 `require`，例如下面的拉伸前检查。路径从当前步骤的 `data` 起算，支持点号和下标。

```json
{
  "cmd": "sketch fully-define",
  "args": {"document":"$doc.document"},
  "require": {"constrainedStatus":3}
}
```

验证步骤可写 `"require":{"rebuild":true,"featureIssues":[],"sketchStatus":"pass","acceptance.status":"pass","volumeMm3":{"value":120000,"absTol":0.001}}`。本例体积针对无孔基板。数值范围使用非负绝对容差，其余值按 JSON 比较。条件格式在执行前检查，字段存在性和实际值在该步返回后检查。缺字段与值为 null 区分。条件失败时 `type=RequirementFailed`、`executed=true`，当前步数据留在 `results`，`completed` 不计入失败步。即使 `stopOnError=false` 也停止后续步骤。检查活动草图、选择和已执行的写入后处理，批处理不回滚。

[完整零件示例](../skills/solidworks/references/parts-and-batch.md)包含退出草图前后的约束检查和按目标验收。

## 装配

`sw_interference` 先记录选择再清空，结束后恢复并核对对象和标记。先检查 `activeConfiguration`、`activeComponents`、`suppressedComponents`、`unresolvedComponents`。`complete=true` 只说明当前范围内活动组件已解析。还要确认装配实例、版本和配置、变换、配合、固定件以及预期自由度。

- `expectations.configuration` 核对当前配置。`active` 与 `suppressed` 分别是预期的完整实例名集合，省略不检查，空数组表示预期为空。
- `pairs` 每项为 `{"first":"Base-1","second":"Slide-1","minMm":0.5}`。可传当前实例名或组件句柄。仅对两个已解析的零件实例测距离。正体积干涉或可能干涉不能按零间隙放行。无测量证据时返回 `unknown`。最小距离不一定落在目标功能面，必要时另测指定接触区。原生距离接口见 [IModelDoc2.ClosestDistance](https://help.solidworks.com/2022/english/api/sldworksapi/solidworks.interop.sldworks~solidworks.interop.sldworks.imodeldoc2~closestdistance.html)。
- 独立检查 `count`、干涉组件对、体积和 `possible`，按任务区分接触、预定过盈与碰撞。运动机构要检查端点、临界位置和中间站点，恢复原姿态。离散检查不能证明全行程无碰撞。参见[装配与间隙示例](../skills/solidworks/references/assemblies.md)。

## 工艺筛查

`sw_dfm_check` 按 `mode` 选择。`all` 保留跨工艺风险明细，仅汇总 CNC、注塑与适用的钣金项目，`manufacturable=null`。FDM 独立调用。分项状态按 `fail`、`unknown`、`warning`、`pass` 优先级合并，`notApplicable` 跳过。单工艺的 `manufacturable` 在通过时为 true，失败为 false，其余为 null。即使通过也只覆盖当前输入和几何筛查范围。

| 工艺 | 自动检查的关键输入与限制 | 需要补充的证据 |
|---|---|---|
| `cnc` | 刀轴、内角、深径比、深腔。平面薄筋要求同实体对置侧壁、自由端和较低的根部，避免把普通板跨度当筋高。 | 夹具、刀柄、刃长、换向装夹及有圆角或斜面的筋。 |
| `injection_mold` | 开模方向、拔模阈值、倒扣、壁厚和厚薄变化。 | 分型、侧抽芯、浇口冷却、材料收缩、顶出和模具厂试模。 |
| `sheet_metal` | 识别板厚和折弯。单体完整圆孔沿相邻板面的有限线段或[裁剪曲边](https://help.solidworks.com/2025/English/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.IEdge~GetClosestPointOn.html)测净距，按净距除以板厚与 `minHoleEdgeDistanceRatio` 比较。 | 查看 `holeEdgeMeasurements` 的最近边、净距和类别 `outer/bend/cutout`。多体、复杂孔及 `unmeasuredHoles` 需另验。复核毛坯、材料、内 R、K 因子、展开和工装限制。 |
| `fdm` | `pullDirection` 为成形方向，`fdmProfile` 指定用户输入、姿态、试片和工艺。报告整体极值包络、采样壁厚、悬垂及拓扑。 | 同向切片、桥接支撑、机台禁入区、试片实测、层间强度和使用寿命。 |

**打印尺寸由用户提供。** 未指定 `fdmProfile.buildVolumeMm` 时，`build_envelope` 为 `unknown`，候选 `fits=null`，不自动拆件。`rotationsDeg` 仅枚举候选角度，`marginMm` 为每轴两侧合计占用。对照 `requiredMm` 和可用 XYZ。候选全失败也不能断言所有摆放都失败。

`maxOverhangDeg` 从竖直壁向下量。`lineWidthMm × minPerimeters` 仅作参考值，显式壁厚优先。`fit` 比较试片的总间隙范围，负值为过盈。配合和孔型按功能选择，详见[FDM 试片及字段说明](../skills/solidworks/references/3d-print.md)。

## 公差链

`sw_tolanalyst` 的一维规格针对分析轴。`vector3D.worstCaseResultantPlusMinus` 表示围绕中心的最大合成偏差。同一环在三个轴上共用一个符号。非零贡献环不超过 16 个时枚举顶点，超限时该值为 null，`worstCaseResultantMethod=upper_bound_only`，读取 `worstCaseResultantUpperBound`。各轴的极值未必同时可达。

`capability.yieldMethod` 区分确定值、单项均匀或三角分布精确结果、完整有界区间、正态模型和正态近似。独立性、分布和中心位置取决于输入假设。`measuredProcess=false` 表明 Cp/Cpk 与良率为设计估计。生产能力评价需要稳定过程和测量数据。

## 复验入口

工程正反例见 [engineering.py](../tests/engineering.py)，由 [phase2_plugins.py](../tests/phase2_plugins.py) 纳入完整回归。CLI 写入保护见 [cli_safety.py](../tests/cli_safety.py)。发布审计核对同一二进制、运行时工具契约、源码、测试、脚本与全套 Skill 文件。详见[实机验证记录](verification.md)。
