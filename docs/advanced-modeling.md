# 阵列、扫描与放样

0.4.0 增加五个专用工具，使用 SW 原生参数特征。截面、路径、基准和种子必须属于目标零件；编辑中的草图须先结束。所有坐标、距离使用 mm，角度使用 deg。

## 阵列与基准

`sw_reference_plane` 接受基准面特征或平面面，`offsetMm>0`，反方向通过 `reverse=true` 指定。通过 `ISketch.ModelToSketchTransform` 将世界坐标映射到截面局部坐标，核对路径起点或截面中心确实位于该平面。

二维安装孔阵列示例（句柄使用本次实际返回值）：

```json
{
  "document":"零件句柄",
  "features":["种子切除特征句柄"],
  "direction":"X 方向直线句柄",
  "count":4,
  "spacingMm":30,
  "direction2":"Y 方向直线句柄",
  "count2":2,
  "spacing2Mm":60,
  "name":"四乘二安装孔阵列"
}
```

`count` 包含种子。一维省略 direction2，count2 保持 1；二维为两个方向的笛卡尔积。允许 1..100 个不重复种子特征，第一方向 2..1000 项，第二方向 1..1000 项，总数最多 10000。`reverse`、`reverse2` 分别控制两个方向。实例数量限制是输入保护，不是性能承诺。

`sw_circular_pattern` 接受圆柱面、基准轴或可作旋转轴的直线。`equalSpacing=true, angleDeg=360, count=8` 表示含种子的完整八孔均布；`equalSpacing=false` 时 angleDeg 是相邻实例角度，累计不得绕回种子。

阵列验收应从实际圆柱面读回孔中心及半径，与独立计算的位置逐项配对，并检查无额外孔。仅用特征返回成功或总体积不能证明孔位正确。

## 扫描

`sw_sweep` 的 path 为已结束的路径草图特征，截面二选一：

| 方式 | 参数 | 适用情况 |
|---|---|---|
| 明确截面草图 | profile | 非圆截面，或需要驱动独立截面尺寸 |
| 内置圆截面 | diameterMm | 沿路径建立圆杆/圆管切除 |

凸台默认 `cut=false, merge=true`，切除用 `cut=true`。基本路径单向；1.0.0 可显式指定 `twistAngleDeg`，严格矩形直轴扭转使用 `mode=polynomial`（实际 BaseBody），详见 [样条及扭转指南](freeform-modeling.md)；草图截面模式可传 guides，圆截面模式不接受 guides。导引曲线必须与截面相交，最终几何仍由 SW 求解。

本版关闭 AdvancedSmoothing、MaintainTangency 和 MergeSmoothFaces，保留直线/圆弧路径对应的解析圆柱与圆环面。实测弯管为 10 mm 直段、R30 的 90° 圆弧、10 mm 直段；外半径 9.99、内半径 5 mm。轮廓草图扫描凸台后，同一路径通过圆截面扫描切除得到内流道。

独立体积：`π × (9.99² − 5²) × (20 + 30π/2)`。截面必须经过路径起点；路径和轮廓均用尺寸、几何关系完全约束，不能全部固定来替代设计意图。

## 放样模式与精度

`sw_loft` 的 profiles 至少两个，顺序即建模方向；cut=true 为切除。

| mode | 几何含义 | 返回及限制 |
|---|---|---|
| smooth（默认） | 所有截面参与整体平滑插值 | 单特征；可使用 guides、closed、merge |
| sectionwise | 每对相邻截面独立放样，允许截面处斜率变化 | N 个截面得到 N−1 个特征；merge=true、closed=false、无 guides |

```json
{
  "document":"零件句柄",
  "profiles":["入口截面","中间截面","出口截面"],
  "mode":"sectionwise",
  "cut":false,
  "name":"分段外锥"
}
```

返回 `features` 为所有段，兼容字段 `feature` 为最后一段。对整组段做阵列时须提供相关的所有特征。每个中间截面仍参与两侧特征的参数依赖；测试会修改中间直径，检查两段总体积随之变化并恢复。

两种模式表达不同设计意图。不得为通过数值验收偷偷将整体光滑形状改成分段锥面。SW 多圆截面整体放样可能生成近似 B-spline，即便半径线性变化也不能假定为精确圆锥。精确机械锥段明确选 sectionwise；自由曲面需另做截面、曲率及 STEP 检验。

本轮三截面空心接头的外半径为 18→16.5→14 mm、内半径为 10→8.5→7.5 mm，各段轴向长度 17 mm，另外有定位肩和插接套筒。体积按每段真实圆台及圆柱独立累加/扣除。实际 BRep 的完整同轴边界由 `volumeIntegration` 报告，原始 SW 质量读数仍保留。

逐段放样不是事务。后续段失败时，之前创建的段可能保留；先读取特征树再修复，不能盲目重复整个请求。

## 机械总成验收

`tests/advanced.py` 创建安装底板、八孔压紧法兰、三截面空心过渡接头、复合弯管及简化螺栓，并装成 12 组件、22 配合的歧管总成。螺栓不含螺纹。

| 检查 | 固定验收条件 |
|---|---|
| 原生零件及 STEP 体积 | 绝对误差 ≤1e-4 mm³ |
| 原生及 STEP 极值包围盒 | 每个分量 ≤1e-7 mm |
| 阵列孔中心、组件位置 | 每个分量/孔中心距离 ≤1e-6 mm |
| 锥面中间截面半径 | ≤1e-7 mm |
| 组件旋转矩阵 | 每项 ≤1e-10 |
| 草图 | 实际状态 3，重建无错误 |
| 静态装配 | 一个固定基准件，其余完全约束；欠约束中间状态单独验证 |
| 干涉 | 完整范围；10 µm 径向间隙、零间隙为零体积；5/50 µm 过盈误差 ≤1e-5 mm³ |
| 保存重开 | 组件及配合保持、零干涉，无未知约束状态 |

全部新零件 STEP 使用 Open CASCADE 独立检查 BRep 有效性、单实体、体积和包围盒。参数修改前后的几何分别重建，干涉检查前故意选中无关螺栓，验证检测没有继承局部选择范围。

当前实测覆盖：二维线性孔阵列、完整圆周孔阵列、正反偏置基准、草图/圆形截面扫描凸台与切除、三截面逐段放样凸台与切除、内外锥面体积、参数驱动和静态装配。0.5.0 补充直线导引和原生曲线插值的偏差实测；0.6.0 为三个受支持的解析几何族增加显式解析构造及参数回归，见 [导引建模指南](guided-modeling.md)。1.0.0 补充矩形直轴受控扭转和样条导引。仍未完整验收：任意截面或曲线路径的扭转、部分圆周/双向阵列、所有 geometryPattern 组合，以及已列明几何族以外的自由曲面组合。具体结果及原始数据见 [验证记录](verification.md)。

## API 依据

参数签名来自本机 Interop。选择标记与行为参考 [ILinearPatternFeatureData](https://help.solidworks.com/2024/english/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.ILinearPatternFeatureData.html)、[ICircularPatternFeatureData](https://help.solidworks.com/2024/english/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.ICircularPatternFeatureData.html)、[扫描定义工作流](https://help.solidworks.com/2025/english/api/sldworksapiprogguide/Overview/Sweep_Features_and_SweepFeatureData_Objects.htm)、[InsertProtrusionBlend2](https://help.solidworks.com/2018/english/api/sldworksapi/SOLIDWORKS.Interop.sldworks~SOLIDWORKS.Interop.sldworks.IFeatureManager~InsertProtrusionBlend2.html)。数值结论以实机和独立导出记录为准。
