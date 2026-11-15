# 复杂特征的构造选择

默认原生插值、分段构造和显式解析构造表达的行为不同。用户要求原生可编辑特征时，不能悄悄换成 BaseBody；若精度与编辑方式在当前能力下冲突，先说明具体冲突并保留可验证的方案。

## 选择表

| 设计需求 | 工具/模式 | 前提与边界 |
|---|---|---|
| 普通定截面路径扫描 | `sw_sweep(mode="native")` | `profile` 与 `diameterMm` 二选一；检查路径、截面和真实方向 |
| 平滑多截面放样 | `sw_loft(mode="smooth")` | 原生 Blend；闭合和导引数量正确不等于边界精确 |
| 明确逐段锥形/截面连接 | `sw_loft(mode="sectionwise")` | 无 guides、`closed=false`、`merge=true`；不能冒充整体光滑曲面 |
| 已支持的圆弧/四圆解析几何族 | 显式 `mode="analytic"` | 见下表；输入全部完全定义，首实体，保留所有导引/截面 |
| 受验证的四条平移对称三次样条导引 | `smooth` 配合 `guideInfluence=3` | 在该族中全局影响可保留边界，不推广到任意样条 |
| 严格矩形直轴扭转 | `sw_sweep(mode="polynomial")` | 非零且绝对值不超过 360°；BaseBody，源参数变化须重新生成 |

`guideInfluence` 为 0 下一导引、1 下一尖角、2 下一边、3 全局；1/2 并未完整实测。原生恒定扭转的非零角度要求显式截面且无 guides，仍有严格局部边界超差记录，不能靠体积接近就验收。

## 导引与闭合

先创建路径和导引，再创建变截面扫描的圆截面。在截面中建立一个圆周点，对点和导引施加 `sgATPIERCE`，再给点与圆 `sgCOINCIDENT`，由导引决定半径。不要另加独立驱动直径锁死所需变化。读回实际 Pierce 关系（`swConstraintType_ATPIERCE=40`）和求解状态；几何相交不等于关系已经存在。

放样后核对实际截面数、导引数、闭合标志。所有输入都必须保留；减导引、删截面或把圆弧折线化会改变设计约束。

| 解析调用 | 支持的输入 |
|---|---|
| `sw_loft(mode="analytic")` | 两个平行矩形、四条连接对应顶点且成对精确平移的圆弧 |
| `sw_sweep(mode="analytic")` | 圆截面、从圆心出发的法向直线、一条符合内侧圆环母线条件的圆弧 |
| `sw_loft(mode="analytic",closed=true)` | 至少三个不同方位的径向矩形，上下两平面的内外四整圆，四顶点逐一连接四圆 |

三者要求 `cut=false`、`merge=true`、首实体、全部输入完全定义；解析放样 `guideInfluence=0`。工具拒绝的输入不能通过删约束或自动回退到其他模式规避。`analyticGuided` 的实际算法、持久源引用及 `valid` 状态需在重建与保存时核对。

## 样条与扭转

`sw_sketch_spline` 目前为二维、三次、非有理、开放夹持 B-spline；4..100 个局部 `[x,y]` 控制点。省略 knots 用夹持均匀节点；指定时端点重复四次，内部重复次数最多三次。形状读回失败后检查已生成曲线，不直接重复插入。

只有设计明确以控制多边形固定形状时使用 `fixedShape=true`。它不代替截面、路径、孔和装配定位的驱动约束。

`polynomial` 要求完全约束矩形、从其中心出发且垂直截面的单一直线路径、无 guides、首实体、`cut=false`、`merge=true`。可以随后增加法兰、孔或其他常规加工特征。

```json
{"tool":"sw_sweep","arguments":{"document":"<part>","path":"<pathSketchFeature>","profile":"<rectangleSketchFeature>","mode":"polynomial","twistAngleDeg":90,"cut":false,"merge":true}}
```

返回 `nativeInterpolation=false`、实际 BaseBody 和构造误差预算；不是原生 Sweep 内核已修复。源矩形或路径改动后旧实体不会自动变形，`polynomialTwist` 校验及保存会拒绝失效结果。按新设计在新零件重新生成并复验，或恢复原输入；不删除 `SolidworksMcp.PolynomialTwist.v1` 属性绕过检查。

## 检查真实边界

```json
{"tool":"sw_curve_check","arguments":{"document":"<part>","sketches":["<guideSketchFeature>"],"target":"faces","samplesPerSegment":65,"toleranceMm":0.000001}}
```

导引应成为拓扑边时用 `target="edges"`；导引落在侧面而不必成边时用 `faces`。实体内部中心路径不适合拿来要求表面距离为零。

检查 `sampledDeviationWithinTolerance`、最大偏差及最差点；采样通过不证明全区间精度。复杂扭转还需按设计方程检查侧面、转角和极值。若源几何已经超差，重新导出 STEP 或细分积分不会把错误曲面恢复成设计形状。
