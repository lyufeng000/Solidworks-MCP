# 工艺检查、公差链与工程仿真命令速查

本项目将 35 项工艺审查、公差标注与仿真核算能力分为 `inspect`（工艺与质量分析）和 `sim`（仿真与工程核算）两大命令组。详细参数、默认值与枚举一律通过 `sw <group> <action> --help` 或 `sw schema <group> <action>` 实时查验。

> **核对执行引擎。** 按命令实际返回的 `engine`、原生工程标识、结果和诊断判断。支持 `requireAddIn` 的命令可用 `--require-add-in true` 要求原厂路径。部分内置估算命令在严格模式下会拒绝执行。专用工作流与限制见[工程图、原生插件与事件](native-workflows.md)。

## 1. 工艺与质量分析（`sw inspect`）

| 命令 | 核心能力 | 引擎与单位 |
|---|---|---|
| `sw inspect dfmxpress` | 探测和加载插件，按配置独立检查孔段 | `start/run/results/close` 未实现 |
| `sw inspect inspection` | 检验工程、特征提取和检验气泡 | Inspection 进程内操作 |
| `sw inspect tol-study` | 装配投影、串联平面尺寸链求解 | `solve` 使用原厂极值引擎，单位 mm，不读写研究 |
| `sw inspect dfm` | CNC / 注塑 / 钣金 / FDM 分工艺 检查（壁厚、深孔长径比、内圆角、拔模、拓扑缺陷） | 原生 B-rep + 射线（`mm` / `deg`） |
| `sw inspect undercut` | 双向 `RayIntersections` 射线定量检测倒扣面、面积、滑块方向与 6 向候选开模评估 | 原生 B-rep（`mm²` / `deg`） |
| `sw inspect symmetry` | 平面镜像重合体积对比与旋转对称检查（临时 `IBody2` 在 `finally` 释放，零污染） | 原生 B-rep（`mm³` / `mm`） |
| `sw inspect geometry-analysis` | 检测短边、小面、狭长银面、刀刃边/尖角顶点与拓扑故障 | `utilities_addin` / `brep_native`（`mm` / `mm²` / `deg`） |
| `sw inspect thickness` | 薄壁 / 厚壁分布计算与临界风险面识别（`mode=thin|thick`） | `utilities_addin` / `brep_native`（`mm`） |
| `sw inspect compare` | 对比两个已打开零件文档的特征差异与公共/新增/切除体积差异 | `utilities_addin` / `brep_native`（`mm³`） |
| `sw inspect draft` | 按脱模方向分类正拔模、负拔模、需拔模竖直壁与跨立面（底切） | 原生 B-rep（`deg` / `mm²`） |
| `sw inspect hole-alignment` | 装配体跨组件孔轴线同轴度、偏心偏差与轴向间距检查 | 原生 B-rep（`mm` / `deg`） |
| `sw inspect curvature` | 曲面主曲率极值、高斯/平均曲率与最小可加工圆角半径检查 | 原生 B-rep（`mm` / `1/mm`） |
| `sw inspect dimxpert` | DimXpert `inspect` / `auto_scheme` 自动尺寸方案、基准/尺寸/形位公差标注与着色 | 原生 `swdimxpert`（`mm` / `deg`） |
| `sw inspect tolanalyst` | 1D/3D 公差叠加（WC / RSS / MRSS / `Cp` / `Cpk` / Yield）与 DimXpert/配合链提取 | `tolanalyst_addin` / `tolerance_chain_native` |
| `sw inspect design-checker` | 探测 `.swstd`/内置标准，核查单位/草图/特征/属性/工程图并导出 XML/JSON/Word | `dsgnchk` / `native_standards` |

### 核对 Utilities 结果

- `sw inspect thickness` 的顶层数值来自射线分析。原生读数在 `utilitiesReport` 中。指定 `--mode both` 时分别读取 `utilitiesReport.thin` 和 `utilitiesReport.thick`。
- 先看 `nativeStatus`。`verified` 表示首次调用通过，`recovered` 表示重试通过，需同时报告 `attempts` 中的原始状态。`unverified` 表示结果待核验，`unavailable` 表示无法使用插件。后两种状态不得宣称原生完成。
- 原生检查遇到 `12015`、读取失败、数据无效或应生成的报告缺失时，只有会话正常关闭才会重试。薄壁和厚壁各最多调用 8 次（首次加 7 次重试），通过即停。初始化、路径或关闭失败时不重试。
- 若 `utilitiesReport.retryExhausted=true`，即使未指定 `--require-add-in true`，命令也会报错。明确告诉用户哪项壁厚检查失败、已达到 8 次上限，并说明最后一次异常。不要自动重发整条命令或用射线结果代替原生通过。
- 使用 `--report-path` 请求厚度报告，打开对应的 `reportEntry`。用 `sw inspect compare` 原生对比时先保存两个零件，从 `utilitiesReport` 读取 `featureReportPath` 和 `geometryReportPath`。若路径已存在，以本次返回的新路径为准。
- 需要官方结果时传 `--require-add-in true`。若请求失败，检查错误中的 `utilitiesReport`，不要把旧文件或部分结果视为整体成功。

### 工艺与公差解释

- 先明确材料、制造路线、装夹/刀轴或开模方向及供应商限值。`mode=all` 汇总机械加工、注塑和钣金提示，`manufacturable=null`。FDM 单独指定。`pass` 仅指所检项目满足阈值，`fail` 有违例，`warning` 需审查，`unknown` 证据不足，`notApplicable` 不参与当前工艺。缺少测量时不能宣称合格。
- CNC 查看刀具半径、有效刃长、深腔、再装夹及刀柄干涉。薄筋按同实体侧壁、自由端和根部辨识，复杂过渡另查截面。注塑要确认分型、拔模、倒扣、壁厚、收缩和浇口。钣金核实材料、板厚、内半径、K 因子和展开；`minHoleEdgeDistanceRatio` 比较孔边净距与板厚的比，查看 `holeEdgeMeasurements` 的 `outer/bend/cutout`、`unmeasuredHoles`，单独核对孔至折弯、开槽和工装要求。
- 公差链按基准、符号、方向、灵敏度、分布和独立性建模。`vector3D.worstCaseResultantPlusMinus` 为围绕中心的最大合成偏差，最多 16 个非零贡献项枚举共同符号，超限仅给 `worstCaseResultantUpperBound`。`capability.yieldMethod` 区分单项有界分布精确值、完整支持区间、正态模型和混合近似。Cp/Cpk 是假设下的设计估算，须另用实测稳定过程验证。相关变动、偏置与非线性须专项分析。

### 典型用法示例

```powershell
# 跨工艺筛查和独立 FDM 初筛
sw inspect dfm --document <doc> --mode all
sw inspect dfm --document <doc> --mode fdm

# 检查薄壁区域（目标壁厚 1.6 mm）
sw inspect thickness --document <doc> --target-thickness-mm 1.6 --mode thin

# 评估 6 个候选开模方向的倒扣面积
sw inspect undercut --document <doc> --evaluate-candidate-directions true
```

## 2. 仿真与工程核算（`sw sim`）

### 2.1 Simulation 有限元分析（原生 `cosworks`）

在 SW 2026 中先查 `sw doc addins`。首次加载 Simulation 时若仅一个非 Designer 级别可选，CLI 请求该级别，其他情况沿用默认加载顺序。已有回调时不自动切换。若遇到授权码 22 或拓扑结果为空，先查原算例状态和实际许可。可按已有许可执行 `sw doc addins --action simulation --license premium`，此操作可能占用网络许可，不会发起求解。核对返回结果、步数和物理量后再判断求解是否成功。

拓扑优化时检查 `results.advanced.plotSummaries`。在 SW 2026 SP5.2 上，`materialMassPlots` 只保留原生类型 70 的材料质量图，排除类型 53 的网格品质图。其他版本须检查 `materialMassPlotsFiltered`。`converged` 为兼容字段，其判断依据见 `convergenceBasis`。`solverConvergenceVerified=false` 表示尚无独立的求解器收敛证明。不要把结果步数或设定的减重目标写成实际迭代次数或最终减重比例。
标准三步工作流：**建算例配边界 → 划网格求解 → 读结果开云图**。

| 命令 | 作用 | 常用单位 |
|---|---|---|
| `sw sim fea` | 读取算例列表、网格统计、材料、载荷/约束摘要、云图与句柄 | — |
| `sw sim fea-setup` | 创建/激活/删除静力/模态/屈曲/热算例，配置材料、约束与载荷 | `mm` / `MPa` / `N` / `°C` |
| `sw sim fea-run` | 划分网格（`solid`/`shell`/`beam`/`mixed`）并执行求解 | `mm` |
| `sw sim fea-results` | 提取应力（`von_mises` 等）、位移、应变、安全系数、支反力、模态频率、屈曲因子、温度并激活云图 | `MPa` / `mm` / `Hz` / `N` |
| `sw sim fea-advanced` | 专项配置、求解与提取 7 类高级算例（跌落/非线性/动力学/疲劳/压力容器/拓扑优化/设计优化） | `cosworks` 约定 |

### 2.2 Motion 机构与多体动力学（原生 `swmotionstudy`）

| 命令 | 作用 | 常用单位 |
|---|---|---|
| `sw sim motion` | 读取装配体运动算例列表、类型、时长、帧率、特征元素与句柄 | — |
| `sw sim motion-setup` | 配置 Animation / Basic / Analysis 及马达、引力、弹簧、阻尼、3D 接触、外力/扭矩 | `mm` / `deg` / `RPM` / `N` / `N·m` |
| `sw sim motion-run` | 求解并提取位移、质心、速度、加速度、转角、力矩、功率与配合支反力时间序列 | `mm` / `deg` / `N` / `N·m` / `W` |

### 2.3 Flow Simulation CFD

- `sw sim flow-project` 可从原生模板创建项目、克隆、设置网格并导出参数。
- `sw sim flow-feature` 按面建立边界、局部网格及面目标。检查单位、选面与目标方向。
- `sw sim flow-results` 使用 FLD 文件。输入测点与规则网格边界采用 **mm**，输出场值采用 **SI**。

> **单位与路径隔离注意**：`flow` / `flow-setup` / `flow-run` 全程采用 **SI 单位**（`m`、`Pa`、`K`、`kg/s`、`m/s`、`W/(m²·K)`），并严格隔离**内置会话估算**与**原生工程操作**；会话配置不会同步到原生工程。
> **原生 Flow 运行前提**：原生路径（`native_read` / `native_sync` / `--native-existing-project true`）在常规启动的 `SLDWORKS.exe` 下会自动加载 `FW03.dll`；若连接到 COM 嵌入模式（`-Embedding` / `/Automation`）启动的实例且未加载插件，服务会主动拦截动态加载以防 `FW03.dll` 崩溃，请改连常规启动的 SW。`native_read` 中不可读的初始条件会披露在 `unavailableParameters`，`native_sync` 显式写入不可用字段时会原子报错拒绝。

| 命令 | 作用 | 引擎与边界 |
|---|---|---|
| `sw sim flow` | 流体/固体库查询与会话估算项目管理；原生路径支持 `native_read` 读取活动工程、`native_sync` 配合 `--native-parameters` 与 `--require-add-in true` 核对原值后修改并回读（不自动保存或求解） | 会话估算 / `FloWorks` 原生受控读写 |
| `sw sim flow-setup` | 配置会话估算的边界条件、目标与网格偏好（仅用于会话估算，不生成实际 CFD 网格；`--require-add-in true` 会拒绝未验证原生同步） | `hydraulic_thermal_native` |
| `sw sim flow-run` | 默认运行内置水热估算（每次重测几何，核查 `converged` / `stopReason` / `bulkTempResidualK`）；仅传 `--native-existing-project true` + `--require-add-in true` + `--project-name` 时求解已保存文档中的原生活动工程 | 估算与原生互斥 |

### 2.4 CAM 与旧版 Motion

`sw sim cam` 在保留 CAM 的单零件会话中处理技术数据库、毛坯、工序、刀路差异和离线后处理。NC 文件必须经过工程复核。`sw sim motion-legacy` 读取旧版机构与调用宿主，不将现代 Motion 算例结果写入旧版机构。

### 2.5 Plastics 注塑、Costing 成本与 Sustainability 环保

| 命令 | 作用 | 引擎与单位 |
|---|---|---|
| `sw sim plastics-study` | 加载插件，读取已有算例，批量预检和隔离生成任务 | `prepare/mesh/run/finish` 未实现 |
| `sw sim plastics` | 检索 `File.MAL` 材料库（CGS→SI）、执行 Fill / Pack / Cool / Warp 内置注塑估算；另支持 `prc_read` / `prc_sync` 配合 `--native-parameters` 按段与字段编号读取并生成修改后的 `.PRC` 副本（不改原文件、不自动求解） | `cross_wlf_heleshaw_native` / `.PRC` 副本读写（温度 `°C`、压力 `MPa`、几何 `mm`、时间 `s`，原生文件按字段定义） |
| `sw sim costing` | 探测模板或核算机加工/钣金/注塑/铸造/3D打印/结构件单件与批量成本分解 | `sldcostingapi` / `brep_costing` |
| `sw sim sustainability` | **实验性**。评估碳足迹、总能耗、酸化与富营养化。要求原厂结果时传 `--require-add-in true` | `sustainability_addin` 原厂结果 / `lca_native` 内置估算 |

## 3. 结果报告要求

- 报告仿真与分析结果时，**必须同时注明实际执行的引擎与 `resultKind`**（原生官方插件 vs 内置工程估算引擎），不可把回退估算引擎的结果或 `.PRC` 文件读写冒充为官方商业求解器验收结论。
- 涉及应力、安全系数、云图或壁厚分布时，配合 `sw view capture` 截取云图并用 `read_file` 肉眼确认。
