# 装配体定位、配合与干涉检查

装配任务先明确设计意图是**静态夹具/拼接件**还是**运动机构**，确定每个组件应固定、完全配合还是保留指定转动/滑动自由度，切忌为追求全部 `constrainedStatus=3` 而锁死机构应有的运动自由度。

## 1. 组件插入与装配上下文实体

1. 先确认引用路径和配置。新件可统一保存在用户指定目录或 `./outputs/<项目名>/`，再用 `sw asm add` 插入。已有装配保留引用目录、共享件及 PDM 关系。
2. **明确初始定位**：首个基准组件通常设 `fixedComponent=true`，其余组件给出明确初始 `translationMm`（`mm`），随后用 `sw asm list` 读回真实变换矩阵核实位姿。
3. **跨实例必须映射上下文**：
   - 先在源零件中为配合面/边创建持久引用（`sw select ref-create`）；
   - 对装配中的**每个组件实例**，先解析零件引用（`sw select ref-resolve`），再调用 `sw asm entity` 映射到该实例的装配上下文句柄；
   - 两个实例来自同一个 `.sldprt` 文件时，**必须分别映射**，不可复用同一个零件面句柄。

```powershell
# 插入固定基准件（数组支持逗号分隔或 JSON）
sw asm add --document <asmHandle> --path "<项目目录>\base.SLDPRT" --translation-mm 0,0,0 --fixed-component true

# 将零件面映射到具体组件实例上下文
sw asm entity --document <asmHandle> --component <compHandle> --source-entity <partFaceHandle>
```

> 添加配合触发重建后需再次确认实体引用；若零件拓扑变化导致持久引用失效，回到源零件按几何类型、位置、轴向和尺寸重新定位。

## 2. 配合与自由度验收

- `sw asm mate` 的 `mateType` 与 `alignment` 枚举值必须先通过 `sw select api-describe` 查 `swMateType_e` / `swMateAlign_e` 核实，不可凭印象套数字。
- **关键陷阱**：返回字段中的配合错误枚举 `error=1` 才是 `swAddMateError_NoError`；除检查错误码外，还必须检查配合特征、重建结果与真实变换矩阵。

| 配合场景 | 自由度核查重点 |
|---|---|
| 单面重合 | 仍有面内平移与面内旋转，不能判定为完全定位 |
| 同心 + `lockRotation=true` | 仍有轴向平移，静态件必须补端面重合或距离配合 |
| 转轴 / 滑块机构 | 保留设计要求的转动或平移自由度，验证轴向限位与行程 |
| 固定基板 | 核对 `fixedComponent` 标志，不只看普通约束枚举 |

### 组件约束状态与变换矩阵单位陷阱
- `sw asm list` 返回的 `constrainedStatus`：`2` 表示欠约束，`3` 表示完全约束；查询报错须如实保留，不可默认视作 `3`；固定状态与抑制状态分开报告。
- **单位区分**：
  - 读取原生 16 项变换数组时：索引 `0..8` 为旋转矩阵，`9..11` 为平移量（单位 **`m`**！），`12` 为缩放 `1`，`13..15` 保留；
  - `sw asm transform` 的 `translationMm` 入参单位是 **`mm`**。
- 核对旋转矩阵正交性、行列式、真实位置与朝向；已有配合在重建时会覆盖直接变换，不要反复写矩阵与求解器对抗。

## 3. 全装配干涉与接触检查

```powershell
sw asm interference --document <asmHandle> --coincidence false
```

从 2.2.4 起，CLI 和 MCP 默认隐藏 SOLIDWORKS 的干涉检查进度窗口。计算期间无法通过该窗口取消。无需修改全局设置或传入额外参数。

- 仅当原设置开启时临时关闭，并在检查完成或抛出异常后恢复。多线程设置保持不变。其他警告和错误对话框仍可出现。
- 如果无法确认进度窗口已关闭，本次检查会在计算前停止。如果恢复失败或进程被强制结束，请核对 SOLIDWORKS 的 `swEnableInterfDetProgressDlg` 偏好。避免在同一实例上并发修改这项设置。

### 验收当前配置和位姿

用 `sw asm list` 核对组件路径、实例名、变换和目标自由度。`sw asm interference` 可附 `expectations`。以下为 `sw asm interference --stdin` 输入示意，名称、间隙和配置须替换为项目实际目标。

```json
{
  "document": "<装配句柄>",
  "expectations": {
    "configuration": "Default",
    "active": ["Base-1", "Slide-1"],
    "suppressed": [],
    "pairs": [{"first":"Base-1","second":"Slide-1","minMm":0.5}]
  }
}
```

清单字段按完整集合对照，组件对接受当前实例名或句柄。只对同一装配中已解析的两个零件实例测最小几何距离。不存在、未解析、子装配或距离不可用时返回 `unknown`。有体积重叠的组件对不能按零间隙放行。干涉检测会先记录选择再清空，完成后恢复并核对对象与标记，核对 `complete`、`count`、`acceptance.status` 和逐对体积。未指定的组件对不作间隙承诺。

运动机构按行程端点、中间位置、临界角与最近接近点分站检查。仅在允许移动且能恢复的模型上操作，保存原配置、配合和位姿。浮动件可用 `sw asm transform` 改位姿并读回，配合控制的部件按驱动参数改变。每站重建并检查，结束后恢复、读回和复验。有限站点不能证明全行程安全，必要时做连续碰撞检测和公差极限分析。

### 如何解读结果

1. **先看完整性再看数量**：必须核对 `complete`、`unresolvedComponents` 与 `suppressedComponents`。`count=0` 但 `complete=false` 仅说明已解析子集未检出，**严禁宣布整装配零干涉**。
2. **区分接触、压配与碰撞**：默认 `coincidence=false` 不将恰好贴合算作正体积干涉；设计为过盈/压配的组件按对记录位置与体积，不可为凑“零干涉”擅自改小轴或改大孔。
3. **无干涉 ≠ 位置正确**：飞在空中的错误定位也零干涉，必须结合配合与变换矩阵联合验收。
4. 同轴圆柱过盈（接触长 `L`、孔半径 `R`、轴半径 `r`，`r > R` 且无倒角/槽切除影响）的解析干涉参考值：`π × (r² - R²) × L`。

## 4. 保存、重开复核与会话收尾

1. **全套依赖交付**：原生 `.sldasm` 强依赖全部 `.sldprt` / 子装配文件，绝不能只交付单个 `.sldasm`。先保存所有修改过的子零件，再保存装配体。
2. **保存重开复核**：复杂装配建议保存后以独立句柄重新打开，复核组件路径、数量、解析状态、配合、位姿变换与干涉结果。
3. **视觉核验**：调用 `sw view capture` 截取等轴测与关键配合角度 PNG，打开图片检查各部件拼接、方向与相对位置。
4. **交付收尾**：
   - 使用可见实例且确认无人接手时，交付前务必按顺序保存并调用 `sw doc close --document <doc> --release-process true` 关闭本任务文档并释放空闲 `SLDWORKS.exe` 进程；
   - 人机实时协同模式：在授权范围内保存，保持用户的窗口与文档打开。
