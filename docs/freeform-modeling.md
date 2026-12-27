# 样条导引与受控扭转

本章描述受支持的构造方式、精度检查和修改限制。正式准入结果以 [verification.md](verification.md) 和对应发布目录中的实机记录为准。

## 样条导引

`sw_sketch_spline` 在活动二维草图中创建三次、非有理、开放的 B-spline。输入是草图局部坐标的 `controlPointsMm`，可显式给出夹持节点 `knots`；省略时使用夹持均匀节点。端点节点重复四次，内部重复次数最多三次，控制点数量 4..100。

工具先检查全部输入，再创建曲线，用独立 de Boor 算法在均匀参数点、每个节点及节点区间内部读回比较。返回 `maximumReadbackDeviationMm` 和采样数；这不是任意曲线的连续误差证明。发生读回失败时，应检查草图中已经创建的曲线。

`fixedShape=true` 表示设计者明确以控制多边形定义并锁定这条曲线，默认是 `false`。它不替代其他轮廓、长度、定位尺寸及装配配合。实测件的矩形截面、路径、孔和法兰仍用驱动尺寸及几何关系定义。

四条平移对称的三次样条导引，使用 `sw_loft(mode="smooth", guideInfluence=3)`。默认导引影响范围在此例会重新近似部分边界；全局导引可以保留真实多项式边界。不能据此推断任意导引组合都满足相同精度。

## 扭转扫描

| 模式 | 实际结果 | 修改方式 |
|---|---|---|
| `mode="native", twistAngleDeg=90` | 原生 Sweep，读回恒定扭转类型、角度及方向 | 原生特征参数；本机测得的局部转角偏差未达到本项目严格边界阈值 |
| `mode="polynomial", twistAngleDeg=90` | 六面封闭的受控多项式实体，特征类型 `BaseBody` | 保留完全约束的源矩形及直线路径，源输入变化后在新零件中重新生成 |

`polynomial` 当前要求：首个实体、中心穿过直线路径的矩形截面、路径垂直截面、非零扭转角且绝对值不超过 360°、`cut=false`、`merge=true`、没有外部导引。支持正负角度；源草图必须完全约束。后续可以增加法兰、润滑孔等加工特征。

这是显式替代构造，不是修补 SOLIDWORKS 原生 Sweep 内核。工具返回 `nativeInterpolation=false`、分段数量和 `interpolationBoundMm`。模型没有被缩放，也没有对返回体积加补偿。

构造使用三次 Hermite 插值描述每个顶点的螺旋轨迹，相邻轨迹之间线性插值形成侧面。分段数由实际尺寸、扭转角和固定误差预算确定；向量插值余项保守采用 `sqrt(2) × R × Δθ⁴ / 384`。端面使用真实平面。通过 SOLIDWORKS Modeler 缝合后检查实体，并从实际 B-rep 重新计算体积。插值余项不包含缝合或 STEP 转换误差，因此仍执行原生边界、极值包围盒和独立 STEP 检查。

源引用、原始几何、角度和构造信息保存在 `SolidworksMcp.PolynomialTwist.v1` 自定义属性中。`sw_validate` 和 `sw_document_save` 检查持久引用和源输入一致性。修改源路径或矩形后，旧实体不会自动变形，MCP 会报告失效并拒绝保存；原生 SOLIDWORKS UI 不执行 MCP 的此项检查。Agent 应保留设计参数，重新生成新零件并重新验证，不能删除记录绕过检查。

## 体积与 STEP

`polynomial_brep_boundary` 通道积分真实实体边界：

- 平面由有向边界求面积，完整圆环直接积分圆曲线；按拓扑中的 coedge 方向处理直边。
- 多项式曲面必须非有理、非周期且每个方向次数不超过三次。读取 SP-curve 的全部系数，确认裁剪域完整对应参数矩形，按实际节点区间积分。
- 完整圆柱孔或法兰侧面核对真实圆边、轴向直边和方向后积分。
- 比较 8 阶与 16 阶 Gauss 积分，变化量必须不超过 `1e-6 mm³`。不符合识别条件或不收敛时退出该通道，保留原有诊断。

此通道不读取测试的预期体积。原生 `nativeVolumeMm3` 继续保留，以便区分内核积分误差和实际建模误差。支持通道的 STEP 直接导出原始几何；源模型没有分割或修改。交叉孔仍使用原有周期面细分流程。

独立验证使用 Open CASCADE 读取原始与默认 STEP，检查实体有效性、体积及整个曲面采样。对平面、完整或分段圆柱以及经控制系数核对的直纹多项式曲面，通过真实边界曲线求极值；保留 `BRepBndLib.AddOptimal` 的原始保守包围盒，避免把其默认外扩量当成模型尺寸偏差。

## 固定验收条件

| 项目 | 原阈值 |
|---|---:|
| SW / STEP 绝对体积误差 | `1e-4 mm³` |
| 每个极值坐标误差 | `1e-7 mm` |
| 导引或扭转曲面采样偏差 | `1e-6 mm` |
| 装配平移误差 | `1e-6 mm` |
| 装配旋转矩阵系数误差 | `1e-10` |
| 干涉总体积误差 | `1e-5 mm³` |

测试入口为 [freeform.py](../tests/freeform.py)、[freeform_assembly.py](../tests/freeform_assembly.py) 和 [occt_freeform.py](../tests/occt_freeform.py)。包括样条冷却块、带法兰及润滑孔的扭转转子、反向及整圈扭转、九组件十六配合夹具，以及原生扭转失败对照。失败对照不计入达标模型；它检验测量能够识别真实超差。

## 官方 API 依据

- [ISplineParamData.SetControlPoints](https://help.solidworks.com/2024/English/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.ISplineParamData~SetControlPoints.html)
- [ISketchManager.CreateSplinesByEqnParams2](https://help.solidworks.com/2021/english/api/sldworksapi/SOLIDWORKS.Interop.sldworks~SOLIDWORKS.Interop.sldworks.ISketchManager~CreateSplinesByEqnParams2.html)
- [ISweepFeatureData.SetTwistAngle](https://help.solidworks.com/2020/English/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.ISweepFeatureData~SetTwistAngle.html)
- [IFace2.GetTrimCurves2](https://help.solidworks.com/2024/english/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.IFace2~GetTrimCurves2.html)
- [IModeler.CreateBsplineSurface](https://help.solidworks.com/2024/English/api/sldworksapi/SOLIDWORKS.Interop.sldworks~SOLIDWORKS.Interop.sldworks.IModeler~CreateBsplineSurface.html)
- [IModeler.CreateBodiesFromSheets2](https://help.solidworks.com/2020/English/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.IModeler~CreateBodiesFromSheets2.html)
