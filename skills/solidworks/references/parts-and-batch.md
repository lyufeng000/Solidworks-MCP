# 机械零件建模、复杂特征与 `sw batch` 批处理

本文覆盖标准机械零件（草图、拉伸、旋转、阵列、圆角/倒角）、复杂导引/样条/扭转构造、声明式 `sw batch` 实战与精密验收阈值。执行任何命令前，若对参数不确定，先运行 `sw <group> <action> --help` 或 `sw schema <group> <action>`。

## 1. 特征规划与引用原则

- **先主体、后孔槽、最后圆角/倒角**：板件/支架通常从拉伸开始，轴/套筒通常从旋转开始；按依赖先建功能过渡，通常最后施加装饰性 `sw feature fillet` / `sw feature chamfer`。
- **修改现有模型先查后改**：先执行 `sw feature list --document <doc>` 识别驱动尺寸（优先使用 `localName`，因为保存/另存可能改变全名）。另查配置、方程、设计表及外部引用，能用 `sw sketch dim-set` 修改尺寸的不要叠加冗余特征。
- **语义选面不猜索引**：用 `sw view geometry` 分页读完候选面/边，同时核对几何类型、法向/轴向、位置与尺寸（同半径多个圆柱面不可盲取第一项）。近似面包围盒仅作筛选，最终以 `sw view validate` 的 `exactBoxesMm` 和解析曲面参数为准。

## 2. 草图闭环纪律

1. 用 `sw sketch begin` 指定明确 `support` 或已核实的 `planeIndex`（不把模板前三个基准面的顺序当作固定约定，先查 `sw feature list` 核实）。
2. 按草图局部坐标创建图元（`sw sketch entities` / `sw sketch spline`），精确批量绘制可传 `--infer-relations false` 关闭自动捕捉推理；随后先施加几何关系（`sw sketch relation`），再加驱动尺寸（`sw sketch dim-add`）。
3. 常用几何关系：线用 `sgHORIZONTAL2D` / `sgVERTICAL2D`；点用 `sgHORIZONTALPOINTS2D` / `sgVERTICALPOINTS2D`；变截面导引点与曲线用 `sgATPIERCE`（`swConstraintType_ATPIERCE=40`）。
4. 常用 `dimensionType`：11 水平、12 垂直、5 半径、6 直径（读回原生 `systemValue` 按 m/rad 解释；`positionMm` 仅是标注文字位置）。
5. 设计要求完全定义时核对 `constrainedStatus=3`。`sw sketch fully-define` 只辅助补齐尺寸，仍需回读原点定位、实际边长和实体包围盒。严禁用全体 `sgFIXED` 掩盖欠约束。
6. 用 `sw sketch end` 返回的**草图特征**句柄做拉伸/旋转，不把草图线段句柄当作轮廓特征。

精确绘制矩形时可传 `--infer-relations false`。2.2.1 开始回读四边长度。若 `correctedEqualLength=true`，表示已修正空草图首个矩形上误加的等长关系。已有几何时若边长不符，先核对新建实体与关联关系，不要盲目重试。用 `ISketchLine.GetStartPoint2` 找到首角，核对坐标。显式添加该点与文档原点的 `sgCOINCIDENT` 关系。用 `sw sketch dim-add` 分别标注水平边长、垂直边长、有孔时的孔径和孔心坐标，再核对尺寸读数与实体几何。仅约束原点后自动补齐尺寸仍可能改变边长。

## 3. `sw batch` 声明式批处理实战

单步连续建模（如「新建零件 → 开草图 → 画矩形 → 约束 → 退出草图 → 拉伸 → 核验」）强烈建议使用 `sw batch`，在 Daemon 单次请求内顺序执行，避免多次 CLI 启动开销。

- **输入形式**：支持纯步骤数组 `[ ... ]` 或 `{ "stopOnError": true, "steps": [ ... ] }`；支持 `sw batch --file <path>`、`sw batch --stdin`、`sw batch --json '<json>'`。
- **命令与参数**：`cmd` 支持 `"<group> <action>"` 或旧名 `"sw_*"`；`args` 同时兼容 camelCase 与 kebab-case。
- **动态插值**：整值引用如 `"$doc.document"`、`"$prev.feature.ref"`、`"$s2.entities[0].objects[0].ref"` 会保留原始 JSON 类型（数字/对象/数组/布尔/字符串）；字符串内嵌支持 `"${doc.title}.sldprt"`；引用根默认指向该步骤返回的 `data` 对象（亦兼容 `$doc.data.xxx`）。
- **输出结构**：`{ "ok": true/false, "completed": N, "total": M, "failedStep": null | "id", "results": [ { "id": "...", "cmd": "...", "ok": true/false, "data": ..., "error": ... } ] }`。

`require` 是每步执行后对返回 `data` 的验收条件，多个条件全部满足才继续。支持嵌套字段和数组下标，如 `sketches[0].role`。数字可用 `{"value":120000,"absTol":0.001}`，布尔值、字符串和数组直接比较。缺字段不等于值为 null。`RequirementFailed` 表示本步已执行、读数保存在 `results`，后续步骤即使 `stopOnError=false` 也不执行。先恢复草图或选择状态，禁止整批重放。

### 示例：100 × 60 × 20 mm 基板一键建模与核验

本例已确认模板索引 0 为 XY，基点位于原点，沿 +Z 拉伸。更换模板后重新核实。

```json
{
  "stopOnError": true,
  "steps": [
    {
      "id": "doc",
      "cmd": "doc new",
      "args": { "kind": "part" }
    },
    {
      "id": "sk",
      "cmd": "sketch begin",
      "args": { "document": "$doc.document", "planeIndex": 0 }
    },
    {
      "id": "rect",
      "cmd": "sketch entities",
      "args": {
        "document": "$doc.document",
        "entities": [{ "kind": "rectangle", "start": [0, 0], "end": [100, 60] }]
      }
    },
    {
      "id": "fd",
      "cmd": "sketch fully-define",
      "args": { "document": "$doc.document" },
      "require": { "constrainedStatus": 3 }
    },
    {
      "id": "sk_end",
      "cmd": "sketch end",
      "args": { "document": "$doc.document" },
      "require": { "constrainedStatus": 3 }
    },
    {
      "id": "boss",
      "cmd": "feature extrude",
      "args": {
        "document": "$doc.document",
        "sketch": "$prev.feature.ref",
        "depthMm": 20,
        "name": "基板"
      }
    },
    {
      "id": "check",
      "cmd": "view validate",
      "args": {
        "document": "$doc.document",
        "precise": true,
        "expectations": {
          "solidBodies": 1, "boxMm": [0,0,0,100,60,20], "boxToleranceMm": 0.001,
          "volumeMm3": 120000, "volumeToleranceMm3": 0.001
        }
      },
      "require": { "rebuild": true, "featureIssues": [], "sketchStatus": "pass", "acceptance.status": "pass" }
    }
  ]
}
```

执行方式：

```powershell
# 从文件执行
sw batch --file .\plan.json

# 通过 stdin 管道执行
Get-Content -Raw .\plan.json | sw batch --stdin

# 短任务直接内联 JSON
sw batch --json '[{"id":"c","cmd":"doc capabilities"}]'
```

> **注意**：`sketch end` 返回的 `feature` 是对象 `{ "ref": "sw:...", "interfaces": [...] }`，因此后续 `feature extrude` 的 `sketch` 参数必须插值 `"$sk_end.feature.ref"`（或 `"$prev.feature.ref"`）。
> 多步建模不是数据库事务。若 `stopOnError: true` 中途报错，根据返回中的 `completed`、`failedStep` 和 `results` 先读状态再修复，切勿盲目重发已成功建好的步骤。
> 切除方向由实体所在侧决定，仅在核实草图平面法向与实体方向后按需加 `reverse: true`，不要固定写死。

## 4. 阵列与修饰特征核对要点

| 命令 | 关键语义 | 创建后核对 |
|---|---|---|
| `sw feature linear-pattern` | `count` 含种子，`spacingMm` 为相邻间距；二维另给 `direction2`/`count2`/`spacing2Mm` | 实际实例位置、方向、数量与体积 |
| `sw feature circular-pattern` | `count` 含种子；`equalSpacing=true` 时 `angleDeg` 为总分布角 | 角度、轴线、孔位；防整圈首尾重叠 |
| `sw feature revolve` | `sketch` 为轮廓特征，`axis` 为轴实体；角度 `deg` | 轴向、闭合截面、内外半径与实体数 |
| `sw feature plane` | 正偏置距离 + `reverse` 控制方向 | 实际平面位置与草图坐标系 |
| `sw feature fillet` / `chamfer` | 传当前有效边句柄；圆角含切线传播 | 实际受影响边、半径/倒角宽度与体积变化 |

## 5. 复杂特征构造选择（扫描、样条、放样与受控扭转）

原生插值、分段构造和显式解析构造语义不同。用户要求原生可编辑特征时，不可偷偷换成 BaseBody；精度与可编辑性冲突时先说明差异再执行。

| 设计需求 | 命令与模式 | 前提与边界 |
|---|---|---|
| 普通定截面路径扫描 | `sw feature sweep` (`mode="native"`) | `profile` 与 `diameterMm` 二选一；核对路径方向 |
| 平滑多截面放样 | `sw feature loft` (`mode="smooth"`) | 原生 Blend；闭合与导引数对不等于边界精确 |
| 明确逐段圆锥/截面连接 | `sw feature loft` (`mode="sectionwise"`) | 无 `guides`、`closed=false`、`merge=true` |
| 圆弧/四圆解析几何族 | 显式 `mode="analytic"` | 见下表；输入全部完全定义、首实体、保留全部截面/导引 |
| 四条平移对称三次样条导引 | `loft` (`mode="smooth"`, `guideInfluence=3`) | 仅限该已验证族，不外推任意样条 |
| 严格矩形直轴扭转 | `sw feature sweep` (`mode="polynomial"`) | 非零且 `|twistAngleDeg| <= 360°`；生成 BaseBody，改源尺寸后须重生成 |

### 显式 `analytic` 解析模式支持的几何族

| 命令 | 支持输入 |
|---|---|
| `sw feature loft` (`mode="analytic"`) | 两个平行矩形 + 四条连接对应顶点且成对精确平移的圆弧 |
| `sw feature sweep` (`mode="analytic"`) | 圆截面 + 从圆心出发的法向直线 + 一条符合内侧圆环母线条件的圆弧 |
| `sw feature loft` (`mode="analytic"`, `closed=true`) | 至少三个不同方位径向矩形 + 上下两平面内外四整圆，四顶点逐一连四圆 |

三者均要求 `cut=false`、`merge=true`、首实体、全部输入完全定义（解析放样 `guideInfluence=0`）。`sw view validate` 与 `sw doc save` 会校验 `analyticGuided` / `polynomialTwist` 持久输入契约，**严禁删除自定义属性绕过检查**。

### 样条与导引边界采样核验
- `sw sketch spline`：二维三次非有理开放夹持 B-spline（4..100 个局部 `[x,y]` 控制点）；仅当设计以控制多边形锁定形状时用 `fixedShape=true`。
- 变截面扫描先建路径与导引，再在截面中建圆周点并施加 `sgATPIERCE`（对导引）+ `sgCOINCIDENT`（对圆），由导引驱动半径，不额外标死直径。
- 边界偏差用 `sw view curve-check` 实测（导引应成拓扑边用 `target="edges"`，落侧面用 `target="faces"`，检查 `sampledDeviationWithinTolerance` 与最大偏差）。

## 6. 设计意图和数值验收

- `sw view validate` 的 `sketches` 按 `driving`、`systemDerived`、`suppressed`、`unknown` 分类，保留原始状态和父特征。活动驱动草图应为 `3`。无适用草图时 `sketchStatus=notApplicable`。有意保留的可调自由度记录位置、用途、允许范围和验收方式。解析导引、受控扭转仍遵守专用输入契约。
- `expectations` 可指定 `configuration`、`solidBodies`、整体六极值 `boxMm` 和体积。`dimensions` 每项有 `name/value/unit/tolerance`，`unit` 为 mm、m、deg 或 rad。`holeCount` 和 `holes` 分别核对孔数和指定孔。直圆孔按轴向中点 `centerMm`、`diameterMm`、可选 `depthMm` 与 `toleranceMm` 确认，轴线可附 `axis` 和 `angularToleranceDeg`。多段、锥孔、螺纹及孔口处理另验截面。
- 尺寸来自任务图纸或独立计算，避免把本次读数当期望。核对功能尺寸、孔组位置与基准方向，体积和外包络相同仍可能错孔。必要时仅在获准的隔离模型上改变主尺寸到设计范围内的另一值，复核关联位置、对称、壁厚和接口，恢复原值并重建、重开核对。不得越过配置或方程直接覆盖从属尺寸。
- 工程尺寸及公差按图纸和工艺给定，数值计算误差、制造偏差及过程能力分别报告。

### 本项目固定回归夹具的数值门槛

以下仅用于仓库有独立真值的精密回归。不得作为任意零件的制造公差，也不得为通过回归放宽阈值。

| 检查项 | 绝对阈值 |
|---|---:|
| SW / 独立 STEP 体积误差 | `1e-4 mm³` |
| 精确包围盒每个极值坐标误差 | `1e-7 mm` |
| 导引 / 曲面采样偏差 | `1e-6 mm` |
| 装配平移与定位误差 | `1e-6 mm` |
| 旋转矩阵每个系数误差 | `1e-10` |
| 干涉总体积误差 | `1e-5 mm³` |

- 比较使用绝对误差 `abs(actual - expected) <= tolerance`（`rel_tol=0`），先排除缺失值与 `NaN/Infinity`。
- 排查顺序：先看驱动尺寸与边界（建模偏差不可靠改导出掩盖）→ 再比对 `volumeMm3` / `nativeVolumeMm3` 与 `volumeIntegration` / `volumeRefinement`（`precise=true`）→ 复杂曲线实体导出 STEP 默认 `precise=true`，但未经独立内核（如 OCCT）验证的 STEP 不得宣称「已通过独立精度验收」。
- 若 `needsRebuild=true`，先执行 `sw view validate` 触发重建后再信任几何数据（本项目没有单独的 `rebuild` 命令）。
