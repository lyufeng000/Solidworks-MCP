# 导引特征与闭合放样

0.6.0 以显式解析构造解决本文三个解析设计的插值偏差；默认原生模式保留。0.5.0 已增加 `sgATPIERCE` 穿透关系、放样 `guideInfluence`、实际特征定义读回，以及 `sw_curve_check` 边界采样检查。实测区分创建成功、完全约束、设计形状匹配和独立 STEP 精度，不能互相替代。

## 用 Pierce 驱动变截面扫描

先创建路径与导引草图，再创建截面。圆形截面需要中心定位，以及一个同时位于圆周和导引曲线上的点：

1. 路径和导引用尺寸及几何关系完全约束。
2. 在截面上创建圆和圆周点，对该点与导引段调用 `sw_sketch_relation(..., relation="sgATPIERCE")`。
3. 对点和圆添加 `sgCOINCIDENT`，由导引决定半径。独立驱动直径可能锁死需要随路径变化的自由度。
4. 读回点的关系，确认 `swConstraintType_ATPIERCE=40`，并在自动补尺寸前确认截面状态为 3。
5. 结束草图，调用 `sw_sweep(profile=..., path=..., guides=[...])`，需要切除时加 `cut=true`。

本轮直线导引圆锥凸台和切除都采用该方式。半径 5→9 mm、路径长 12 mm 的凸台体积为 `π×12/3×(5²+5×9+9²)`。内腔半径 2→3 mm，采用同一路径的另一条导引扫描切除。

官方说明建议先创建路径和导引；当几何恰好相交时，SW 也可能自动推断穿透关系。本项目用显式关系及读回来消除这一隐含依赖，见 [扫描导引建议](https://help.solidworks.com/2017/english/SolidWorks/sldworks/c_recommendations_sweeps_guide_curves.htm)。

## 放样定义与影响范围

默认 `mode=smooth` 的 `sw_loft` 创建后读回 `GetProfileCount`、`GetGuideCurvesCount` 和 `Close`。任一数量或标志不符即返回错误，提示检查已经创建的特征；不自动重试或回滚。返回 `parameters.definitionVerified=true` 只表示定义一致。

| guideInfluence | 含义 |
|---:|---|
| 0 | 下一条导引，保持旧版默认 |
| 1 | 下一尖角 |
| 2 | 下一边 |
| 3 | 全局 |

本轮直接实测 0 和 3；1 和 2 按原生接口开放，尚未完整验收。

非默认值仅开放给带导引的凸台放样；切除 API 没有对应输入，不静默忽略。在 `mode=smooth` 下，`closed=true` 是真实原生闭合放样，测试会读回闭合标志和所有截面。相关参数见 [InsertProtrusionBlend2](https://help.solidworks.com/2018/english/api/sldworksapi/SOLIDWORKS.Interop.sldworks~SOLIDWORKS.Interop.sldworks.IFeatureManager~InsertProtrusionBlend2.html)。

## 边界采样检查

```json
{
  "document":"当前零件句柄",
  "sketches":["实际导引草图特征句柄"],
  "target":"edges",
  "samplesPerSegment":65,
  "toleranceMm":0.000001
}
```

| target | 检查对象 | 用法 |
|---|---|---|
| edges（默认） | 实际实体边 | 应成为放样边界的角点导引、轮廓 |
| faces | 实际裁剪面 | 扫描导引位于侧面，但不一定生成拓扑边 |

返回最大偏差、最差点、最近边界点和 `sampledDeviationWithinTolerance`。只检查非构造段，支持直线、圆、圆弧和样条；本轮直接实测直线、圆、圆弧。1.0.0 已补充三次样条导引的实机与 STEP 验收，见 [样条及扭转指南](freeform-modeling.md)。最多 20 个草图、100 条曲线、每段 3..257 点；目标边/面数量最多 10000。

`ISketchSegment.GetCurve` 返回底层未裁剪曲线：直线可无限延伸，圆弧可返回整圆。因此先按草图真实端点裁剪、校验长度，再转换到模型坐标，禁止直接对未裁剪域采样。反向圆弧根据真实长度选择正确区间。曲线到实体边或裁剪面的最近距离由原生 API 计算。

采样通过不证明整个参数区间满足容差。采样失败足以拒绝当前精度结论。中心路径位于实体内部，不能拿它作为表面导引来要求通过；测试使用这一场景作为负向对照。

## 固定验收标准

| 项目 | 绝对阈值 |
|---|---:|
| SW 与独立 STEP 体积 | 1e-4 mm³ |
| 原生及 STEP 包围盒分量 | 1e-7 mm |
| 孔位与装配位置 | 1e-6 mm |
| 导引到实体边界的采样偏差 | 1e-6 mm |
| 干涉体积 | 1e-5 mm³ |

测试入口为 `tests/guided_acceptance.py`。完整套件创建双导引喷口、四导引分流块、定位夹具、螺栓及九组件总成；另外生成圆弧导引放样、圆弧导引扫描和四圆导引闭合环三个精度检验件。

0.6.0 的三个解析检验件显式使用 `mode=analytic`；0.5.0 原生模式的失败模型和数值仍保留。`geometry-cases.json`、`result.json`、原始/精细 STEP 与独立内核报告共同记录质量，存在失败仍返回 2。最新实测数字见 [verification.md](verification.md)。

不能把这些结果扩展为任意自由曲面，也不能将解析模式的通过宣称为原生 Blend/Sweep 插值精度已经修复。解析模式的几何语义和原生实现见下表；它不减少输入，不将圆弧折线化。

## 显式解析构造及适用条件

| 调用 | 读取并检查的全部输入 | 实际构造 |
|---|---|---|
| `sw_loft(mode="analytic", profiles=[p0,p1], guides=[g0,g1,g2,g3])` | 两个平行矩形；四条连接对应顶点的圆弧；两侧圆弧必须为一一对应的精确平移 | 转换一侧两圆弧和两个截面的封口边，拉伸至另一侧导引所在平面 |
| `sw_sweep(mode="analytic", profile=p, path=t, guides=[g])` | 一个圆截面、从圆心出发的法向直线路径、一条位于轴向平面的圆弧；起点半径与截面一致，圆弧为无自交的内侧圆环母线，轴向跨度小于母圆半径 | 转换母圆弧和路径，端点重合约束封口，绕原路径完整旋转 |
| `sw_loft(mode="analytic", closed=true, profiles=[...], guides=[...])` | 至少三个不同方位的径向矩形；上下两个平面各含同心内外整圆；每个截面的四顶点必须连接四圆 | 转换一侧内外圆，拉伸至另一侧导引平面 |

共同要求：全部输入完全定义；仅创建首个实体；`cut=false`、`merge=true`；解析放样使用 `guideInfluence=0`，此模式不采用插值影响范围。不满足条件时在创建辅助草图前拒绝，不自动降级或猜测替代形状。随后可添加常规孔、阵列等加工特征。

辅助草图采用 `SketchUseEdge3` 的源引用；扫描封口线用端点重合关系完全定义；厚度用 `FeatureExtrusion3` 的至面终止条件，避免复制一个静态深度。没有独立补偿尺寸、预设实体体积或离散拟合曲线。

全部源草图保留。直接参与构造的曲线与终止平面通过原生依赖驱动；其余冗余导引和截面也必须与当前解析几何一致，由文档属性 `SolidworksMcp.AnalyticGuided.v1` 中的持久引用核查。`sw_validate` 重建后重新识别全部输入、比对辅助轮廓和原生终止定义；`sw_document_save` 在写入前执行同样的检查。此属性是模型依赖元数据，不应删除。

在 SW 独立界面修改时，原生关联特征会重建，但 MCP 的输入一致性检查要在再次调用 `sw_validate` 或保存工具时执行。成组修改多个驱动尺寸时，中间状态可暂时不一致；完成后必须重新检查。回归测试实际修改源草图/基准面尺寸，不使用实体缩放特征，然后保存重开及独立验算。

## 偏差来源与修复边界

0.5.0 的三个样本源草图尺寸和完全约束状态正确，实际特征定义也已读回；但原生实体已有偏差。圆弧放样虽包含解析圆柱面，部分裁剪边却偏离导引圆；圆弧扫描和闭合环包含近似曲面。原始 STEP 保留这些偏差，周期面细分只能改变积分/导出近似，不能恢复设计曲面。

本轮继续试验导引影响范围、切向保持和扫描扭转控制。圆弧放样全局影响能减小误差，但仍超过原边界阈值；闭合环的非全局设置未能成功应用。没有找到使这三个原生插值特征满足原容差的已验证设置。

解析模式读取同一组设计输入，构造其明确的解析包络：圆弧平移体、圆弧母线旋转体、等截面圆环。几何结果保持设计方程，改变的是生成算法。原生边界、原生质量属性、未细分的原始 STEP 和独立 Open CASCADE 均参与验收。

`IModeler.SetToleranceValue` 控制几何数据提取/输出，不是通用放样建模精度开关，本修复不更改它或任何全局公差。参考 [官方 SetToleranceValue 说明](https://help.solidworks.com/2023/english/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.IModeler~SetToleranceValue.html)；关联终止条件见 [FeatureExtrusion3](https://help.solidworks.com/2023/english/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.IFeatureManager~FeatureExtrusion3.html)。
