# 装配定位、约束与干涉

先区分静态夹具与运动机构，明确各组件应固定、完全配合还是保留指定自由度。不要为了得到全部状态 3 而锁死设计需要的转动或滑动。

## 插入与上下文

零件先保存到规划好的共同交付目录，再用 `sw_component_add` 插入装配。第一件可作为固定基准，其余组件明确给初始 `translationMm`，随后读回真实变换。默认插入位置、肉眼位置都不能代替矩阵检查。

已知要配合的零件面/边先创建持久引用。对每个组件实例，重新解析零件引用后调用 `sw_component_entity` 转成**该实例**的装配上下文实体，再添加配合。两个组件来自同一零件文件时仍必须分别转换，不能复用同一个零件面句柄充当两个实例。

```json
{"tool":"sw_component_add","arguments":{"document":"<assembly>","path":"D:\\CAD交付\\基板.SLDPRT","translationMm":[0,0,0],"fixedComponent":true}}
```

```json
{"tool":"sw_component_entity","arguments":{"document":"<assembly>","component":"<component>","sourceEntity":"<partFace>"}}
```

示例路径仅用于展示格式，执行前换成实际已保存文件。添加配合触发重建后再次确认引用；若拓扑变化使持久引用也失效，按类型、位置、轴向和尺寸重新定位。

## 配合与位置验收

`sw_mate_add` 的 `mateType` / `alignment` 从 `sw_api_describe` 查 `swMateType_e` / `swMateAlign_e`，不要凭其他 API 的枚举记忆套数字。此工具返回的配合错误枚举 `error=1` 才是 `swAddMateError_NoError`；同时检查配合特征、重建和实际矩阵。

| 场景 | 应检查的自由度 |
|---|---|
| 单个面重合 | 通常仍有平面内移动/旋转，不能宣称完全定位 |
| 同心且 `lockRotation=true` | 仍有轴向移动，静态件还需端面或距离配合 |
| 转轴或滑块机构 | 按设计保留转动/平移，检查轴向定位及运动范围 |
| 固定基板 | 核对 `fixedComponent`，不只看普通组件约束枚举 |

`sw_components.constrainedStatus=2` 为欠约束，3 为完全约束；查询错误要保留，不能默认为 3。抑制状态与固定状态分别报告。

读取原生 16 项变换时，前 9 项为旋转矩阵，9..11 为平移（**m**），12 为比例 1，后 3 项保留。专用 `sw_component_transform.translationMm` 输入则是 **mm**。矩阵正交、行列式、位置与朝向都要符合设计；已有配合会覆盖直接移动，不能不断写矩阵与求解器争夺位置。

## 干涉与接触

```json
{"tool":"sw_interference","arguments":{"document":"<assembly>","coincidence":false}}
```

该工具清空选择并扫描整个装配；解读结果时仍核对 `complete`、`unresolvedComponents`、`suppressedComponents`。`count=0` 且 `complete=false` 只能说明当前解析范围未检出，不能宣布整装配无干涉。

默认不把恰好接触计作正体积干涉。压配按设计逐对记录组件、位置及干涉体积，不为了“零干涉”扩大孔或缩小轴。定位错误也可能完全无干涉，因此必须同时做配合与矩阵验收。

对同轴圆柱压配，在确认接触段长 L、孔半径 R、轴半径 r 且无其他切除/倒角影响时，`r>R` 的解析干涉为 `pi*(r*r-R*R)*L`。存在多个配合对时逐对求和；复杂曲面不得套用这个简式。

## 保存重开

原生装配引用零件/子装配文件，不能只交一个 SLDASM。保存实际改动过的组件，再保存装配，按任务需要输出中性格式和视图。用独立文件句柄重开后核对组件路径、数量、解析状态、配合、变换与干涉。

只关闭本任务创建且已确认保存或允许丢弃的文档，恢复用户原活动文档。跨目录移交须规划全部依赖路径；未经验证的 Pack and Go 扩展不能直接称已经完成。
