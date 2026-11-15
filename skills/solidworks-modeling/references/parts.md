# 零件建模

## 特征与引用规划

先确定设计基准和主要实体：板/支架通常从拉伸开始，轴/套筒通常从旋转开始；然后孔槽、阵列、加强结构，最后处理影响选边的圆角/倒角。特征顺序以设计依赖为准，不强制统一模板。

修改现有模型时先 `sw_features` 识别驱动尺寸及已有方程，不重复创建能用尺寸修改完成的几何。保存可能改变尺寸全名；优先使用创建时返回的 `localName`，或保存后重新读取尺寸名称。

选面同时核对几何类型、法向/轴向、位置与尺寸；同半径的多个圆柱面不能只按半径选第一项。`sw_geometry` 可能分页，继续读取直到候选范围完整。近似面包围盒只用于筛选，不用于精密尺寸验收；实体 `exactBoxesMm` 和解析曲面参数更适合最终检查。

## 草图闭环

1. 用 `sw_sketch_begin` 的明确 `support`，或已核实的 `planeIndex` 建立二维草图。
2. 按草图局部坐标创建实体，先施加必要几何关系，再加驱动尺寸。
3. 对圆核对半径/直径的实际 `displayType`；读回尺寸原生 `systemValue` 时按 m/rad 解释。
4. 设计要求完全定义时检查 `constrainedStatus=3`。补尺寸工具返回成功仍可能留有整体平移；核对中心到原点/基准的定位。
5. 用 `sw_sketch_end` 返回的**草图特征**句柄做拉伸/旋转，不把某条草图线的句柄当成截面特征。

常见关系：线用 `sgHORIZONTAL2D` / `sgVERTICAL2D`；两点用 `sgHORIZONTALPOINTS2D` / `sgVERTICALPOINTS2D`。同心、相切、等长等关系按几何语义选择。不要把草图“看起来不动”当作求解器完全定义。

`sw_dimension_add` 的常用 `dimensionType` 为 11 水平、12 垂直、5 半径、6 直径；仍核对实时 Schema 和返回类型。画面显示尺寸文字的位置 `positionMm` 不等于实体几何位置。

## 板件示例

以下是独立调用片段；尖括号文本必须替换成真实返回句柄。不是可直接执行的一组批量调用。

```json
{"tool":"sw_document_new","arguments":{"kind":"part"}}
```

在已核实的 XY 草图坐标系中创建 100×60 mm 矩形：

```json
{"tool":"sw_sketch_begin","arguments":{"document":"<document>","planeIndex":0}}
```

```json
{"tool":"sw_sketch_entities","arguments":{"document":"<document>","entities":[{"kind":"rectangle","start":[0,0],"end":[100,60]}]}}
```

添加表达长宽与原点位置的关系/尺寸，或在此固定尺寸示例用 `sw_sketch_fully_define` 辅助，读回状态 3，然后结束草图并拉伸：

```json
{"tool":"sw_extrude","arguments":{"document":"<document>","sketch":"<sketchFeature>","depthMm":20,"name":"基板"}}
```

预期一个实体、体积 120000 mm³。在上述坐标及 +z 方向确实成立时，精确包围盒为 `[0,0,0,100,60,20]`；若模板坐标不同，变换预期坐标后比较，不改变模型来迎合固定包围盒。

四个直径 8 mm 通孔中心为 `(20,15)`、`(80,15)`、`(20,45)`、`(80,45)` 时，预期体积为 `100*60*20 - 4*pi*4^2*20 = 115978.761403405 mm³`。公式假设孔完全贯通且互不重叠，尚未添加圆角/倒角。后续特征改变几何后必须更新预期模型。

切除方向由实体所在侧决定。只有草图在 z=0、实体位于 +z 且当前 API 方向定义已核实时才使用该场景的 `reverse=true`；不要把它变成所有切除的固定选项。

## 阵列与修饰

| 工具 | 关键语义 | 创建后核对 |
|---|---|---|
| `sw_linear_pattern` | `count` 含种子，`spacingMm` 为相邻间距；二维阵列另给方向和间距 | 实际孔中心/实例位置，种子方向、数量和体积 |
| `sw_circular_pattern` | `count` 含种子；`equalSpacing=true` 时 `angleDeg` 为分布总角度 | 角度、轴线、孔位；不要重复一整圈的首尾实例 |
| `sw_revolve` | `sketch` 是轮廓特征，`axis` 是轴实体；角度 deg | 轴向、闭合截面、内外半径与实体数 |
| `sw_reference_plane` | 正距离加 `reverse` 决定偏置方向 | 实际平面位置和草图变换 |
| `sw_fillet` / `sw_chamfer` | 使用当前有效边句柄；圆角含切线传播 | 实际受影响边、半径/距离与体积变化 |

阵列返回正确实例数仍可能方向错误。`geometryPattern`、部分圆周或复杂双向组合按实际版本验证，不能把“参数存在”当作已验证。
