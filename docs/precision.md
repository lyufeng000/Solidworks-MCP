# 交叉孔体积与 STEP 精度

0.3.0 将交叉孔的两处误差分别处理：在临时实体副本上分割周期面，改善体积积分和 STEP 曲线拟合；源参数模型保持。严格体积验收仍为 **1e-4 mm³**，具体实测值见 [验证记录](verification.md)。

## 如何使用这些数字

上述绝对误差用于已知解析真值的固定夹具。一般工程件按图纸与用户要求选择功能基准和公差，体积数值误差、加工尺寸公差、装配间隙和实测能力各自核验。两个体积与包围盒相同的孔板可以有不同孔位。参见[独立孔位和尺寸核验](engineering.md)。

## 根因证据

| 环节 | 证据 | 判断 |
|---|---|---|
| 建模 | 驱动尺寸、解析圆柱参数、极值包围盒正确，草图完全约束；原生四条交线各采样 65 点，同时检验轴向及横向圆柱方程 | 样本没有显示孔径、位置或原生交线错误 |
| 原始体积 | `GetMassProperties2(Accuracy=2)` 在原复杂交叉孔轴上偏大约 0.030767834 mm³；保持同一几何、细分临时周期面后误差持续收敛 | 原始数值积分未满足绝对误差预算 |
| 原始 STEP | 独立内核积分偏差约 0.002669955 mm³，两个积分算法一致；导出交线的采样点偏离理想圆柱 | STEP 曲线拟合另有误差，不能仅更换体积读取方式 |
| 独立预期 | Simpson 积分与直接由理想圆柱/方体构造的 Open CASCADE 布尔模型相符 | 测试预期获得独立核对 |

采样残差与积分收敛是本测试的诊断证据，不构成任意曲面全域的解析证明。STEP 边通过相邻两组圆柱面识别，排除周期缝线，避免把缝线与交线混淆。

根因定位阶段还对照了 STEP 周期面开关、IGES 高精度裁剪选项和 `IModeler.SetToleranceValue`；这些设置没有消除本例偏差。最终实现不依赖更改全局首选项。

## 实际修复

`Precision.cs` 检测实体是否含非直线、圆或椭圆边界。需要精细处理时，对原实体调用 [IBody2.GetProcessedBody2](https://help.solidworks.com/2023/english/api/sldworksapi/SOLIDWORKS.Interop.sldworks~SOLIDWORKS.Interop.sldworks.IBody2~GetProcessedBody2.html)，取得分割周期面的临时副本。该 API 返回副本；分割增加积分与拟合的局部区间，而非改变设计尺寸。

1. 依次取 `MaxUAngle = MaxVAngle = 2π / n`，`n=128,256,512,1024,2048`；每级均重新从源实体生成。
2. 用临时实体 `GetMassProperties(1)` 计算体积，至少三个级别后，检查相邻级体积变化与实际面数增长。总变化预算为 `1e-6 mm³`，多实体均分。
3. `sw_validate` 返回最终 `volumeMm3`、每级诊断和原始 `nativeVolumeMm3`。没有需要细分的边界时使用原始读数；0.4.0 对符合下述严格识别条件的同轴圆锥体另用圆边界积分。
4. 精细 STEP 将收敛后的全部实体副本插入临时零件，检查实体数，再交给 SW 导出器。随后关闭临时文档、恢复源文档、释放临时实体。

算法不接收测试解析体积、孔径公式、经验偏移或结果补偿。独立 Open CASCADE 仅用于验证输出，MCP 运行时没有外部 CAD 内核依赖。

## Agent 使用

```json
{"document":"sw:文档句柄","precise":true}
```

以上用于 `sw_validate`；`precise` 默认 true。检查 `volumeRefinement` 的 `converged`，结合尺寸、实体数、约束、包围盒及独立预期验收。需要对照原始读数时可传 false。

```json
{"document":"sw:文档句柄","path":"F:\\交付\\模型.step","precise":true}
```

以上用于 `sw_document_save`。检查 `precision.applied`；高精度交付再以独立内核检查 STEP 的有效性、实体数与体积。源 SLDPRT 仍保留特征与参数。导出路径必须绝对、目录已存在，默认不覆盖已有文件。

## 适用范围与成本

- 本轮覆盖原复杂阶梯轴，以及同一模型内 R2→R1.5→R2.5→R2 的交叉孔变化。未把该结果泛化成所有自由曲面或全部 STEP 参数的保证。
- 收敛阈值是连续两级计算变化量，不是几何或 STEP 误差上界。未收敛时精细 STEP 返回错误；`sw_validate` 保留失败诊断。最多处理 2048 分段角度等级，每个临时实体限制 20000 面。
- 精细 STEP 增加面数、文件体积及计算时间。它输出源零件全部实体，包括隐藏实体；仅承诺实体几何，不承诺 PMI、配置、材料或外观元数据。
- 装配、混合曲面或无需细分的零件沿用原始导出，`precision.applied=false`。需要原始输出行为可指定 `precise=false`，并按实际结果验收。
- 验证包含源特征名称/类型、驱动尺寸、面数、持久引用、文件 SHA-256、dirty 标志、活动文档和临时文档清理。精细导出没有把细分面写入源参数模型。

## 可复现实测

运行 [verify.ps1](../scripts/verify.ps1) 并传入 `-PrecisionPython`。`tests/precision.py` 生成参数变体、原始与精细 STEP、原生交线点和源模型保护断言。`tests/occt_precision.py` 通过两种积分方法及相邻圆柱面交线采样读取实际文件；不重建或修补 SW 导出文件。

原始失败证据保留于 v0.2.0-r2（历史归档 `../artifacts/validation/v0.2.0-r2/`），新证据于 v0.3.0（历史归档 `../artifacts/validation/v0.3.0/`）。文件、源码、测试脚本与发布 DLL 的哈希记录在 [verification.json](verification.json)。

相关语义：[最高精度质量属性](https://help.solidworks.com/2024/english/api/sldworksapi/solidworks.interop.sldworks~solidworks.interop.sldworks.imodeldocextension~getmassproperties2.html)、[Modeler 输出容差](https://help.solidworks.com/2023/English/api/sldworksapi/SOLIDWORKS.Interop.sldworks~SOLIDWORKS.Interop.sldworks.IModeler~SetToleranceValue.html)、[Open CASCADE 质量积分](https://www.occt3d.com/dev/doc/refman/html/class_b_rep_g_prop.html)。

## 0.4.0：放样和扫描的精度处理

### 区分几何与积分

双圆截面放样生成的圆锥，真实圆边界与侧面正确，但 SW 原始质量属性仍有数值偏差。诊断锥台 R20→R10、长度 40 mm 的解析体积为 29321.531433504733 mm³，原始读数为 29321.3933093888 mm³；原始 STEP 独立积分误差约 6.9e-11 mm³。此案例应修复体积计算，不能修改已经正确的几何。

周期面细分对该锥台可能收敛到偏差约 0.000536 mm³ 的结果，仍超过原定 1e-4 mm³；`GetArea` 也会带入裁剪区域积分误差。因此 0.4.0 新增严格识别后的解析边界通道，而非继续加密或补偿固定偏差。

`AxisymmetricVolume.cs` 逐面确认：侧面均为同轴完整圆柱/圆锥，圆边界均完整且同轴，端面与轴垂直，不能存在局部孔、斜切、非圆边或 B-spline。随后按真实边界计算 `πh(r₁²+r₁r₂+r₂²)/3`，通过面的外法向确定外轮廓累加或内孔扣除。算法不接收测试预期，也不使用 `GetArea`。

`volumeIntegration.method=analytic_axisymmetric_boundary` 同时返回各段半径、高度、朝向和有向体积；`precise=false` 仍返回原始读数。该路径只读取 BRep，不修改源实体或 STEP 导出。新三截面空心接头含四个不同锥面、定位肩、套筒和内流道，测试另外修改中间截面并恢复，防止沿用缓存或忽略中间轮廓。

### 几何近似不能用积分掩盖

三圆截面的整体放样可能生成 B-spline。诊断接头外半径 18→16→14 mm、内半径 10→8.75→7.5 mm，z=4、21、38 mm：解析分段锥体积为 25790.904889645408 mm³，整体放样原始 STEP 的独立体积为 25790.831375389596 mm³，误差 0.07351425581146032 mm³。该几何不能按理想圆锥直接计算体积；解析识别通道明确拒绝 B-spline。

需要精确机械锥段时，调用方显式选择 `sw_loft(mode=sectionwise)`；每对相邻截面使用原生双截面放样，全部截面仍参与特征依赖。需要整体光滑曲面时仍使用 smooth，并按目标形状独立验收，不能把 sectionwise 当作形状等价的自动修复。本版本没有宣称任意光滑多截面曲面达到统一绝对误差。

复合直线/圆弧扫描在合并光滑面后也可能生成近似样条。关闭高级平滑、切向保持与面合并，保留圆柱和圆环段后，实测弯管原生体积误差约 1.1e-11 mm³，独立 STEP 误差约 4.5e-11 mm³。此处修复的是特征构造设置，不是数值返回值。

当前固定容差仍为原生/STEP 体积 1e-4 mm³、包围盒 1e-7 mm、干涉体积 1e-5 mm³。完整新场景及最终证据见 [复杂建模指南](advanced-modeling.md) 与 [验证记录](verification.md)。

## 0.5.0：曲线边界与失败样本

四圆弧导引放样的两条原生边界在中段已偏离设计圆弧，最大采样偏差约 0.00172 mm。解析圆柱面存在不代表其裁剪边界正确；此问题不能只归因于体积积分或 STEP。全局圆导引闭合环也存在实际边界偏差。本版保留失败原生模型、原始 STEP、可用时的精细 STEP 和独立积分，完整数字见 [verification.md](verification.md)。

`sw_curve_check` 按草图实际裁剪范围和模型坐标计算最近距离，避免把未裁剪整圆、无限直线或错误参数方向作为检验对象。默认边界阈值 1e-6 mm；本轮每段采样 65 点。体积仍为 1e-4 mm³，干涉仍为 1e-5 mm³。精细积分不收敛时，STEP 通道继续拒绝导出，不退回原始 STEP 并标为精度通过。

独立 STEP 检查保留 `BRepBndLib.AddOptimal` 的保守包围盒。该通道可能对曲线增加约 1e-7 mm 的计算余量；对满足严格识别条件的平面/圆柱零件，另从边界解析曲线及 B-spline 控制凸包建立界限，并以真实曲线点夹逼到 1e-10 mm 以内。圆柱必须由圆弧端边和轴向直边裁剪。不能证明时继续使用保守通道。报告保留 `boxMethod` 与 `conservativeBoxMm`，不减去固定偏移、不修改 STEP，也不放宽 1e-7 mm 验收阈值。

## 0.6.0：修复解析设计的建模偏差

三个曲线/闭合检验件通过显式 `mode=analytic` 生成解析原生实体，原生体积直接达到原有阈值，不调用轴对称数值补偿或周期面细分。输入条件由实际草图识别，体积公式只存在于独立测试预期中。原始 STEP 也必须通过相同阈值；详细来源、算法与限制见 [导引建模指南](guided-modeling.md)。旧版原生 Blend/Sweep 的失败结果作为历史对照保留，不改写为通过。

## 1.0.0：多项式 B-rep 积分

对于非有理多项式曲面、完整参数矩形裁剪、平面和适用圆柱边界，`polynomial_brep_boundary` 从实际拓扑及曲面系数积分，保持原 `nativeVolumeMm3`。平面直边按 coedge 方向求有向面积；曲面按各节点区间积分并比较 8/16 阶结果。支持通道的 STEP 直接输出原几何。此分支不读取设计预期，也不替换交叉孔周期面分割。详见 [算法及验收](freeform-modeling.md)。
