# 机械零件建模、复杂特征与 `sw batch` 批处理

本文覆盖标准机械零件（草图、拉伸、旋转、阵列、圆角/倒角）、复杂导引/样条/扭转构造、声明式 `sw batch` 实战与精密验收阈值。执行任何命令前，若对参数不确定，先运行 `sw <group> <action> --help` 或 `sw schema <group> <action>`。

## 1. 特征规划与引用原则

- **先主体、后孔槽、最后圆角/倒角**：板件/支架通常从拉伸开始，轴/套筒通常从旋转开始；最后施加影响选边的 `sw feature fillet` / `sw feature chamfer`。
- **修改现有模型先查后改**：先执行 `sw feature list --document <doc>` 识别驱动尺寸（优先使用 `localName`，因为保存/另存可能改变全名）和方程，能用 `sw sketch dim-set` 修改尺寸的不要叠加冗余特征。
- **语义选面不猜索引**：用 `sw view geometry` 分页读完候选面/边，同时核对几何类型、法向/轴向、位置与尺寸（同半径多个圆柱面不可盲取第一项）。近似面包围盒仅作筛选，最终以 `sw view validate` 的 `exactBoxesMm` 和解析曲面参数为准。

## 2. 草图闭环纪律

1. 用 `sw sketch begin` 指定明确 `support` 或已核实的 `planeIndex`（不把模板前三个基准面的顺序当作固定约定，先查 `sw feature list` 核实）。
2. 按草图局部坐标创建图元（`sw sketch entities` / `sw sketch spline`），精确批量绘制可传 `--infer-relations false` 关闭自动捕捉推理；随后先施加几何关系（`sw sketch relation`），再加驱动尺寸（`sw sketch dim-add`）。
3. 常用几何关系：线用 `sgHORIZONTAL2D` / `sgVERTICAL2D`；点用 `sgHORIZONTALPOINTS2D` / `sgVERTICALPOINTS2D`；变截面导引点与曲线用 `sgATPIERCE`（`swConstraintType_ATPIERCE=40`）。
4. 常用 `dimensionType`：11 水平、12 垂直、5 半径、6 直径（读回原生 `systemValue` 按 m/rad 解释；`positionMm` 仅是标注文字位置）。
5. 设计要求完全定义时核对 `constrainedStatus=3`；`sw sketch fully-define` 仅为辅助，必须读回核查原点定位，严禁用全体 `sgFIXED` 掩盖欠约束。
6. 用 `sw sketch end` 返回的**草图特征**句柄做拉伸/旋转，不把草图线段句柄当作轮廓特征。

## 3. `sw batch` 声明式批处理实战

单步连续建模（如「新建零件 → 开草图 → 画矩形 → 约束 → 退出草图 → 拉伸 → 核验」）强烈建议使用 `sw batch`，在 Daemon 单次请求内顺序执行，避免多次 CLI 启动开销。

- **输入形式**：支持纯步骤数组 `[ ... ]` 或 `{ "stopOnError": true, "steps": [ ... ] }`；支持 `sw batch --file <path>`、`sw batch --stdin`、`sw batch --json '<json>'`。
- **命令与参数**：`cmd` 支持 `"<group> <action>"` 或旧名 `"sw_*"`；`args` 同时兼容 camelCase 与 kebab-case。
- **动态插值**：整值引用如 `"$doc.document"`、`"$prev.feature.ref"`、`"$s2.entities[0].objects[0].ref"` 会保留原始 JSON 类型（数字/对象/数组/布尔/字符串）；字符串内嵌支持 `"${doc.title}.sldprt"`；引用根默认指向该步骤返回的 `data` 对象（亦兼容 `$doc.data.xxx`）。
- **输出结构**：`{ "ok": true/false, "completed": N, "total": M, "failedStep": null | "id", "results": [ { "id": "...", "cmd": "...", "ok": true/false, "data": ..., "error": ... } ] }`。

### 示例：100 × 60 × 20 mm 基板一键建模与核验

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
      "args": { "document": "$doc.document" }
    },
    {
      "id": "sk_end",
      "cmd": "sketch end",
      "args": { "document": "$doc.document" }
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
      "args": { "document": "$doc.document", "precise": true }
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

## 6. 精密数值验收阈值与误差排查

沿用本项目精密验收标准时（用户任务另有指定则以用户为准），失败不得放宽阈值：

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
