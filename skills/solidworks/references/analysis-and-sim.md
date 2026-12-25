# 工艺检查、公差链与工程仿真命令速查

本项目将 26 项工艺审查、公差标注与仿真核算能力分为 `inspect`（工艺与质量分析）和 `sim`（仿真与工程核算）两大命令组。详细参数、默认值与枚举一律通过 `sw <group> <action> --help` 或 `sw schema <group> <action>` 实时查验。

> **双引擎说明**：凡带 `requireAddIn` 参数的命令，默认（`false`）在官方插件可用时优先走官方原生 Interop，缺失插件或未授权时自动回退到内置原生工程计算引擎并在返回字段中标明实际引擎；若任务要求必须使用官方插件，显式传 `--require-add-in true`。

## 1. 工艺与质量分析（`sw inspect`）

| 命令 | 核心能力 | 引擎与单位 |
|---|---|---|
| `sw inspect dfm` | CNC / 注塑 / 钣金 / 全维度 DFM 检查（壁厚、深孔长径比、内圆角、拔模、拓扑缺陷） | 原生 B-rep + 射线（`mm` / `deg`） |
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

### 典型用法示例

```powershell
# 3D 打印 / 注塑 / CNC 综合可制造性检查
sw inspect dfm --document <doc> --mode all --min-wall-thickness-mm 1.6

# 检查薄壁区域（目标壁厚 1.6 mm）
sw inspect thickness --document <doc> --target-thickness-mm 1.6 --mode thin

# 评估 6 个候选开模方向的倒扣面积
sw inspect undercut --document <doc> --evaluate-candidate-directions true
```

## 2. 仿真与工程核算（`sw sim`）

### 2.1 Simulation 有限元分析（原生 `cosworks`）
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

### 2.3 Flow Simulation CFD（全 SI 单位！）

> **单位与路径隔离注意**：`flow` / `flow-setup` / `flow-run` 全程采用 **SI 单位**（`m`、`Pa`、`K`、`kg/s`、`m/s`、`W/(m²·K)`），并严格隔离**内置会话估算**与**原生工程操作**；会话配置不会同步到原生工程。
> **原生 Flow 运行前提**：原生路径（`native_read` / `native_sync` / `--native-existing-project true`）在常规启动的 `SLDWORKS.exe` 下会自动加载 `FW03.dll`；若连接到 COM 嵌入模式（`-Embedding` / `/Automation`）启动的实例且未加载插件，服务会主动拦截动态加载以防 `FW03.dll` 崩溃，请改连常规启动的 SW。`native_read` 中不可读的初始条件会披露在 `unavailableParameters`，`native_sync` 显式写入不可用字段时会原子报错拒绝。

| 命令 | 作用 | 引擎与边界 |
|---|---|---|
| `sw sim flow` | 流体/固体库查询与会话估算项目管理；原生路径支持 `native_read` 读取活动工程、`native_sync` 配合 `--native-parameters` 与 `--require-add-in true` 核对原值后修改并回读（不自动保存或求解） | 会话估算 / `FloWorks` 原生受控读写 |
| `sw sim flow-setup` | 配置会话估算的边界条件、目标与网格偏好（仅用于会话估算，不生成实际 CFD 网格；`--require-add-in true` 会拒绝未验证原生同步） | `hydraulic_thermal_native` |
| `sw sim flow-run` | 默认运行内置水热估算（每次重测几何，核查 `converged` / `stopReason` / `bulkTempResidualK`）；仅传 `--native-existing-project true` + `--require-add-in true` + `--project-name` 时求解已保存文档中的原生活动工程 | 估算与原生互斥 |

### 2.4 Plastics 注塑、Costing 成本与 Sustainability 环保

| 命令 | 作用 | 引擎与单位 |
|---|---|---|
| `sw sim plastics` | 检索 `File.MAL` 材料库（CGS→SI）、执行 Fill / Pack / Cool / Warp 内置注塑估算；另支持 `prc_read` / `prc_sync` 配合 `--native-parameters` 按段与字段编号读取并生成修改后的 `.PRC` 副本（不改原文件、不自动求解） | `cross_wlf_heleshaw_native` / `.PRC` 副本读写（SI / `°C` / `s`） |
| `sw sim costing` | 探测模板或核算机加工/钣金/注塑/铸造/3D打印/结构件单件与批量成本分解 | `sldcostingapi` / `brep_costing` |
| `sw sim sustainability` | 探测 `SldGreen`/GaBi 并评估碳足迹、总能耗、酸化与富营养化四指标及材料对比 | `sustainability` / `lca_native` |

## 3. 结果报告要求

- 报告仿真与分析结果时，**必须同时注明实际执行的引擎与 `resultKind`**（原生官方插件 vs 内置工程估算引擎），不可把回退估算引擎的结果或 `.PRC` 文件读写冒充为官方商业求解器验收结论。
- 涉及应力、安全系数、云图或壁厚分布时，配合 `sw view capture` 截取云图并用 `read_file` 肉眼确认。
