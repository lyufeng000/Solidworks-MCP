# Solidworks MCP

让安装了 SOLIDWORKS 的 Windows 电脑上的 Agent，通过 MCP 精确创建、检查和修改模型。当前发布版为 **1.0.0**，已在原生解析导引与高阶回归基础上扩展全分析插件与原生工程计算引擎；在 [使用准入](docs/production-readiness.md) 限定的场景内可正式使用。

本项目提供 **70 个 MCP 工具**：常见建模、Simulation 有限元与高级算例、Motion 机构动力学、DimXpert 与 TolAnalyst 公差链、Flow Simulation CFD 流动传热、Plastics 注塑成型、DFM/倒扣/对称/几何/壁厚/对比/拔模/孔对齐/曲率检查、Costing 成本核算、Sustainability 环保评估及 Design Checker 标准检查采用专用工具；其他能力通过本机 API 元数据检索与 COM 调用入口访问。主 API 与七大官方分析插件 Interop（`cosworks`、`swmotionstudy`、`gtswutilities`、`sldcostingapi`、`sustainability`、`dsgnchk`、`swdimxpert`）在本机 SW 2025 SP5 下共包含 **694 个接口、10,835 个方法、4,481 个属性、1,409 组枚举**。这些是元数据数量，包含旧版成员和原生成员，不能等同于实测能力数量。

运行仍使用本机已安装的 SOLIDWORKS、模板及许可证。本项目不修改 SW 安装文件，不复制建模内核，不预加载或常驻 SW；MCP 客户端按需启动服务，`sw_connect(launch=true)` 才允许启动 SW。

**分发与接收方 Agent**：先读 [AGENT_DEPLOYMENT.md](AGENT_DEPLOYMENT.md)。当前提供 **`1.0.0-deploy.2`** 部署层，可导出包含全量 **70 个 MCP 工具**与自带 .NET 的独立目录、检查完整性并按目标电脑生成配置；详见 [移植性](docs/portability.md) 和 [分发方操作](deployment/README.md)。

**配套建模 Skill**：[solidworks-modeling](skills/solidworks-modeling/SKILL.md) 覆盖机械零件、复杂导引/扭转、装配约束、精度与干涉验收。复制完整 Skill 目录即可供支持的 Agent 加载；安装、分发与 `$solidworks-modeling` 调用示例见 [使用说明](docs/modeling-skill.md)。

已准备好的分发目录只需 PowerShell 7 x64 完成 `deployment/doctor.ps1`、`deployment/probe.ps1` 和 `deployment/configure.ps1`，不需要接收方重新构建。分发目录的 `runtime/` 自带运行时；SW 及模板由目标电脑提供。

此前对 SW 主程序的启动优化另整理于 [startup-optimization/README.md](startup-optimization/README.md)，包含两项保留方案、撤回实验、原始测量与复现方法。该资料独立于 MCP 分发，2 秒完全启动目标尚未达到。

## 从源码构建

需要 Windows x64、PowerShell 7、可正常启动的 SOLIDWORKS、.NET 10 SDK（构建）及 .NET 10 Desktop Runtime（运行）。Python 3 仅用于测试；MCP/COM 测试使用标准库，独立 STEP 检验另外使用 `tests/requirements-precision.txt` 中固定版本的 Open CASCADE 绑定。

在 PowerShell 中：

```powershell
Set-Location 'F:\Code\Project\Solidworks MCP'
.\scripts\build.ps1
.\scripts\client-config.ps1
```

安装路径不同时：

```powershell
.\scripts\build.ps1 -SwInstallDir 'D:\Applications\SOLIDWORKS'
.\scripts\client-config.ps1 -SwInstallDir 'D:\Applications\SOLIDWORKS'
```

将输出的 JSON 合并到 Agent 的 MCP 配置中。`config/mcp.json` 是保留的第一阶段本机示例，包含本机绝对路径，不要原样分发。不同客户端的配置入口可能不同，应保留已有服务。脚本只输出配置，不修改任何客户端的全局设置。为保持当前第一阶段服务原样，分发应使用 `deployment/export.ps1`，不要先运行会覆盖 `artifacts/server` 的构建脚本。

客户端应把 `dotnet.exe` 作为进程、DLL 路径作为一个独立参数，通过 **stdio** 通信，不要用终端日志代替 MCP 连接。所有运行日志写 stderr，stdout 留给协议。

连接后建议依次调用：

1. `sw_capabilities`：读取单位、协同能力与交付策略。
2. `sw_connect`：`{"launch":false}`（自动跳过空窗口直连用户活动实例，或按需传 `launch:true` 启动；支持 `processId` / `targetDocument` / `closeEmptyInstances`）。
3. `sw_documents`：确认当前打开的文档、活动草图与选择状态（协同配合时可用 `sw_select(readOnly=true)` 读回用户选中的面/边）。
4. `sw_document_new`：`{"kind":"part"}`（新零件时）。
5. 按 [Agent 建模指南](docs/agent-guide.md) 建模和验收。
6. 交付：离线文件交付前调用 `sw_document_close(releaseProcess=true)` 释放文件锁与空闲进程；人机实时协同模式保持用户窗口打开。

## 已实现功能总览（70 个 MCP 工具）

按工程领域划分，服务端共封装 **14 大模块、70 个 MCP 工具**；完整入参、返回值及 JSON Schema 定义见 [docs/tools.md](docs/tools.md) 与 [docs/tool-schema.json](docs/tool-schema.json)。

### 功能模块汇总

| 模块分类 | 工具数 | 核心能力 | 引擎与插件策略 |
|---|---:|---|---|
| 会话、文档与人机协同 | 9 | 多实例连接、进程状态监控、新建/打开/激活/保存/导出/受控关闭 | 原生 `sldworks` COM；支持关闭并释放空闲 SW 进程 |
| 选择、持久引用与通用 API | 8 | 只读读取选中实体、持久引用、特征树查询、全量 API 检索与 COM 调用 | `ApiCatalog` 元数据 + 反射 COM 调用；支持大数组分页 |
| 二维草图、样条与尺寸约束 | 8 | 草图开关、图元、三次 B-spline、几何关系、驱动尺寸与全约束辅助 | 原生 `sldworks`；工具入参默认 `mm` / `deg` |
| 三维特征、阵列与导引建模 | 9 | 拉伸、旋转、圆角、倒角、基准面、一/二维阵列、扫描与放样 | 原生特征与显式解析导引 / 多项式受控扭转引擎 |
| 装配体定位、配合与干涉 | 6 | 插入组件、变换矩阵、上下文实体映射、基础配合与全装配干涉检查 | 原生装配体 COM；支持同心锁转与距离反向标志 |
| 几何查询、精度核验与截图 | 4 | 实体/面/边查询、曲线偏差采样、精确体积包围盒核验与视图抓图 | 原生 B-rep + 周期面细分与同轴圆锥有向积分 |
| Simulation 有限元与高级算例 | 5 | 静力/模态/屈曲/热，及跌落/非线性/动力学/疲劳/压力容器/拓扑/优化 | 原生 `cosworks`（共 11 类算例） |
| Motion 机构与多体动力学 | 3 | Animation / Basic Motion / Motion Analysis、马达/引力/弹簧/阻尼/接触/外力与时序提取 | 原生 `swmotionstudy` + `cmotionsw.dll` |
| Utilities 与内置工艺几何检查 | 6 | 短边小面银面诊断、壁厚分布、双零件对比、拔模分类、孔同轴与曲率半径 | `gtswutilities` 原生 / `brep_native` 回退（支持 `requireAddIn`）+ 原生 B-rep |
| DFM、倒扣与对称性检查 | 3 | CNC/注塑/钣金 DFM 全检、双向射线脱模倒扣与 6 向评估、镜像/旋转对称检查 | 纯原生 B-rep + 双向 `RayIntersections`；临时副本 `finally` 释放 |
| DimXpert 与 TolAnalyst 公差链 | 2 | 自动尺寸方案、基准/尺寸/形位公差标注、1D/3D 公差叠加（WC/RSS/Cp/Cpk） | 原生 `swdimxpert` + `tolanalyst_addin` / `tolerance_chain_native` 回退 |
| Flow Simulation CFD | 3 | 流体/固体库管理、边界条件/目标/网格配置、压降/流速/Re/Pr/Nu/温度场求解 | 晚绑定 COM `FloWorks`/`EFDApi` + `hydraulic_thermal_native` 回退（全 SI） |
| SOLIDWORKS Plastics 注塑 | 1 | `File.MAL` 物性查询与 Fill / Pack / Cool / Warp 全流程求解 | 晚绑定 `SimpoePlastics`/`SimpoeWrapper` + `cross_wlf_heleshaw_native` 回退（全 SI） |
| Costing / Sustainability / Design Checker | 3 | 机加工/钣金/注塑/铸造/3D打印/结构件报价、LCA 环保四指标与设计合规核查 | 各自官方 Interop + `brep_costing` / `lca_native` / `native_standards` 回退 |
| **合计** | **70** | **覆盖建模、装配、仿真、公差、CFD、注塑、DFM、成本与合规全流程** | **官方插件原生接入 + 缺失插件内置工程计算双引擎** |

### 工具全量明细（70 个）

#### 1. 核心建模、装配、几何核验与通用 API（44 个）

| 类别 | MCP 工具 | 已实现功能 | 引擎 / 单位约定 |
|---|---|---|---|
| 会话与文档 | `sw_capabilities` | 查询工具规模、单位规范、协同策略与 Interop 加载统计 | 服务端元数据 |
| 会话与文档 | `sw_connect` | 按 ROT/Z-order 连接已有 SW（跳过空窗口）或按需启动新实例 | `launch=false` 默认不弹窗 |
| 会话与文档 | `sw_session_status` | 绕过 COM 队列只读查看 SW 进程列表（`allProcesses`）与弹窗状态 | 无阻塞进程探针 |
| 会话与文档 | `sw_documents` | 列出当前打开文档、活动状态、`activeSketch` 与 `selectionCount` | 原生 `sldworks` |
| 会话与文档 | `sw_document_new` | 新建零件、装配体或工程图文档 | 支持显式模板路径 |
| 会话与文档 | `sw_document_open` | 打开原生 SOLIDWORKS 文档，支持只读控制与防多实例锁冲突 | `readOnly=true` 默认保护 |
| 会话与文档 | `sw_document_activate` | 显式激活指定文档为当前工作文档 | 原生 `sldworks` |
| 会话与文档 | `sw_document_save` | 原地保存或导出 STEP 等格式（实体零件默认 `precise=true` 曲线细分） | `1e-6 mm³` 细分收敛预算 |
| 会话与文档 | `sw_document_close` | 关闭文档并释放文件锁；`releaseProcess=true` 时退出空闲 SW 进程 | 协同/离线双策略 |
| 选择与 API | `sw_select` | 设置/追加选择集，或 `readOnly=true` 读回用户鼠标选中实体与点击坐标 | 原生选择管理器 |
| 选择与 API | `sw_reference_create` | 从会话对象句柄生成跨会话持久引用 Base64 | SOLIDWORKS Persistent ID |
| 选择与 API | `sw_reference_resolve` | 将持久引用 Base64 还原为当前文档内 COM 对象句柄 | SOLIDWORKS Persistent ID |
| 选择与 API | `sw_features` | 读回文档特征树、子特征、驱动尺寸（含 `localName`）与重建错误 | 原生特征管理器 |
| 选择与 API | `sw_api_search` | 分页检索主 API 与七大官方分析插件接口、方法、属性与枚举 | `ApiCatalog` |
| 选择与 API | `sw_api_describe` | 获取接口/枚举完整成员签名、参数类型、out/ref 标记与官方文档链接 | `ApiCatalog` |
| 选择与 API | `sw_api_invoke` | 对 COM 句柄执行属性读写或方法调用（支持对象句柄、枚举与 SAFEARRAY） | `IDispatch` / 反射调用 |
| 选择与 API | `sw_array_read` | 分页读取超过 200 项的数组返回句柄 | 分页缓存读取 |
| 二维草图 | `sw_sketch_begin` | 在指定基准面或平面上开启二维草图编辑 | 原生草图器 |
| 二维草图 | `sw_sketch_entities` | 创建直线、中心线、矩形、圆与圆弧等基本草图图元 | `mm` |
| 二维草图 | `sw_sketch_spline` | 创建二维三次 B-spline，写入并校验节点矢量后读回真实形状 | `mm` |
| 二维草图 | `sw_sketch_relation` | 添加水平/竖直/重合/相切/穿透（`sgATPIERCE`）与点间约束关系 | 原生几何约束 |
| 二维草图 | `sw_dimension_add` | 创建驱动尺寸并返回全名与 `localName` | `mm` / `deg` |
| 二维草图 | `sw_dimension_set` | 修改已有驱动尺寸数值并触发重建 | `mm` / `deg` |
| 二维草图 | `sw_sketch_fully_define` | 自动补齐欠约束草图尺寸与可选几何关系 | 原生完全定义引擎 |
| 二维草图 | `sw_sketch_end` | 退出草图编辑并返回生成或更新的草图特征句柄 | 原生草图器 |
| 三维特征 | `sw_extrude` | 创建拉伸凸台或拉伸切除，支持终端条件与反向 | `mm` |
| 三维特征 | `sw_revolve` | 绕指定轴线创建旋转实体或旋转切除特征 | `deg` |
| 三维特征 | `sw_fillet` | 对选中边线创建统一半径圆角特征 | `mm` |
| 三维特征 | `sw_chamfer` | 对选中边线创建距离-角度倒角特征 | `mm` / `deg` |
| 三维特征 | `sw_reference_plane` | 相对基准面或平面面创建带偏置距离的新参考基准面 | `mm` |
| 三维特征 | `sw_linear_pattern` | 创建一维或二维线性特征阵列（支持几何体阵列与反向） | `mm` |
| 三维特征 | `sw_circular_pattern` | 绕基准轴创建等距或指定步距角圆周特征阵列 | `deg` |
| 三维特征 | `sw_sweep` | 创建扫描特征，支持原生模式、导引扫描与 `analytic` / `polynomial` 扭转构造 | `mm` / `deg` |
| 三维特征 | `sw_loft` | 创建整体放样、逐段放样（`sectionwise`）或 `analytic` 解析构造（支持导引与闭合） | `mm` |
| 装配体 | `sw_component_add` | 向装配体插入零件/子装配并按平移与固定选项定位 | `mm` |
| 装配体 | `sw_components` | 读取装配体组件列表、固定状态、真实约束状态与变换矩阵 | 原生装配体 |
| 装配体 | `sw_component_transform` | 设置组件平移与旋转变换矩阵并读回验证实际位姿 | `mm` |
| 装配体 | `sw_component_entity` | 将源零件内的几何实体映射至装配体对应组件实例上下文句柄 | 原生上下文映射 |
| 装配体 | `sw_mate_add` | 添加重合/同心（含锁转）/垂直/平行/相切/距离（含反转）/角度基础配合 | `mm` / `deg` |
| 装配体 | `sw_interference` | 执行全装配干涉检查并返回干涉体积与组件参与完整性状态 | 原生干涉检查（`mm³`） |
| 查询与核验 | `sw_geometry` | 分页枚举零件实体、面或边线，读取面积、法向量及基本拓扑信息 | `mm²` |
| 查询与核验 | `sw_curve_check` | 只读采样计算裁剪草图曲线到实体边或面的最大偏差距离 | `mm` |
| 查询与核验 | `sw_validate` | 重建并校验草图约束、特征错误、解析导引状态、精确体积与极值包围盒 | `precise=true`（`mm` / `mm³`） |
| 查询与核验 | `sw_view_capture` | 捕获指定标准视角或等轴测视图并同时返回 BMP 路径与 MCP `image/png` 图像 | 标准视图 1..7 |

#### 2. 仿真、多体动力学、公差、CFD、注塑、DFM 与合规分析（26 个）

| 类别 | MCP 工具 | 已实现功能 | 支持引擎 / 单位约定 |
|---|---|---|---|
| Simulation FEA | `sw_simulation` | 读取算例列表、网格统计、材料、约束/载荷、高级选项、云图与句柄 | 原生 `cosworks` |
| Simulation FEA | `sw_simulation_setup` | 创建/激活/删除静力、模态、屈曲、热及高级算例，并配置材料与边界 | `cosworks`（`mm` / `MPa` / `N` / `°C`） |
| Simulation FEA | `sw_simulation_run` | 划分网格（`solid`/`shell`/`beam`/`mixed`）并执行 FEA 求解 | `cosworks`（`mm`） |
| Simulation FEA | `sw_simulation_results` | 读取应力/位移/应变/安全系数/支反力/模态频率/屈曲因子/温度并激活云图 | `cosworks`（`MPa` / `mm` / `Hz` / `N`） |
| Simulation FEA | `sw_simulation_advanced` | 专项配置、求解并提取跌落、非线性、动力学、疲劳、压力容器、拓扑与优化 | `cosworks`（7 类高级算例） |
| Motion 动力学 | `sw_motion` | 读取装配体运动算例类型、时长、帧率、特征元素与句柄 | 原生 `swmotionstudy` |
| Motion 动力学 | `sw_motion_setup` | 配置 Animation / Basic / Analysis 及马达、引力、弹簧、阻尼、3D 接触与载荷 | `swmotionstudy` + `cmotionsw.dll` |
| Motion 动力学 | `sw_motion_run` | 求解运动学/动力学并提取质心、位移、速度、加速度、力矩、功率与支反力时序 | `mm` / `deg` / `RPM` / `N` / `N·m` / `W` |
| 工艺与几何检查 | `sw_geometry_analysis` | 检测短边、小面、狭长银面、刀刃边/尖角顶点与拓扑故障 | `utilities_addin` / `brep_native`（`requireAddIn`） |
| 工艺与几何检查 | `sw_thickness_analysis` | 计算零件薄壁/厚壁分布与临界风险面识别 | `utilities_addin` / `brep_native`（`requireAddIn`） |
| 工艺与几何检查 | `sw_compare_documents` | 对比双打开零件文档的特征差异与公共/新增/切除体积差异 | `utilities_addin` / `brep_native`（`requireAddIn`） |
| 工艺与几何检查 | `sw_draft_analysis` | 按脱模方向统计正拔模、负拔模、需拔模竖直壁与跨立面数量及面积 | 原生 B-rep（`deg` / `mm²`） |
| 工艺与几何检查 | `sw_hole_alignment` | 检查装配体跨组件孔轴线同轴度、偏心偏差与轴向间距 | 原生 B-rep（`mm` / `deg`） |
| 工艺与几何检查 | `sw_curvature_check` | 采样计算曲面主曲率、高斯/平均曲率与最小可加工圆角半径 | 原生 B-rep（`mm` / `1/mm`） |
| DFM 与模具分析 | `sw_dfm_check` | 全维度 DFM 检查（支持 `all` / `cnc` / `injection_mold` / `sheet_metal`） | 原生 B-rep + 射线（`mm` / `deg`） |
| DFM 与模具分析 | `sw_undercut_check` | 双向 `RayIntersections` 射线定量检测倒扣面、面积与 6 向候选开模方向评估 | 原生 B-rep（`mm²` / `deg`） |
| DFM 与模具分析 | `sw_symmetry_check` | 平面镜像重合体积对比与旋转对称检查；临时 `IBody2` 在 `finally` 零污染释放 | 原生 B-rep（`mm³` / `mm`） |
| 公差标注与公差链 | `sw_dimxpert` | DimXpert `inspect`、`auto_scheme`、基准/尺寸/形位公差标注、着色与导入配置 | `SolidWorks.Interop.swdimxpert`（`mm` / `deg`） |
| 公差标注与公差链 | `sw_tolanalyst` | 1D/3D 公差叠加（WC/RSS/MRSS/Cp/Cpk/Yield）与 DimXpert/配合公差链提取 | `tolanalyst_addin` / `tolerance_chain_native` |
| Flow Simulation | `sw_flow` | 流体（16 种）/固体（9 种）库查询及内/外流 CFD 项目创建与物理参数配置 | `FloWorks`/`EFDApi` / `hydraulic_thermal_native`（SI） |
| Flow Simulation | `sw_flow_setup` | 配置流量/速度/压力/壁面热边界、全局/面/体目标与 1..7 级网格参数 | 原生 COM / `hydraulic_thermal_native`（SI） |
| Flow Simulation | `sw_flow_run` | 执行 CFD 网格与求解并提取压降、流速、`Re`/`Pr`/`Nu`/`h`、温度与质量能量平衡 | 原生 COM / `hydraulic_thermal_native`（SI） |
| Plastics 注塑 | `sw_plastics` | 解析 `File.MAL` 聚合物库（CGS→SI）并执行 Fill/Pack/Cool/Warp 注塑仿真 | `SimpoePlastics` / `cross_wlf_heleshaw_native`（SI） |
| 成本核算 | `sw_costing` | 探测模板或按机加工/钣金/注塑/铸造/3D打印/结构件计算单件与批量成本分解 | `sldcostingapi` / `brep_costing`（`requireAddIn`） |
| 环保评估 | `sw_sustainability` | 探测本地 `SldGreen`/GaBi 环境并计算碳足迹、能耗、酸化与富营养化四指标及材料对比 | `sustainability` / `lca_native`（`requireAddIn`） |
| 标准合规检查 | `sw_design_checker` | 查询 `.swstd`/内置标准，核查单位/草图/特征/属性/工程图并导出 XML/JSON/Word 报告 | `dsgnchk` / `native_standards`（`requireAddIn`） |

### 已接入 SOLIDWORKS Interop 元数据覆盖

本机 SW 2025 SP5 下，`ApiCatalog` 共扫描并开放 **694 个接口、10,835 个方法、4,481 个属性、1,409 组枚举**给 `sw_api_search` / `sw_api_describe` / `sw_api_invoke`：

| Interop 程序集 | 对应分析/核心域 | `sw_capabilities` 状态字段 | 官方帮助文档命名空间 |
|---|---|---|---|
| `SolidWorks.Interop.sldworks` / `swconst` | 主建模、装配体、草图、特征与通用几何 API | `assemblyVersion` | `sldworksapi` |
| `SolidWorks.Interop.cosworks` | SOLIDWORKS Simulation 有限元分析 | `simulationInteropLoaded` | `swsimulationapi` |
| `SolidWorks.Interop.swmotionstudy` | SOLIDWORKS Motion 机构运动与动力学 | `motionInteropLoaded` | `swmotionapi` |
| `SolidWorks.Interop.gtswutilities` | SOLIDWORKS Utilities 几何对比、特征与壁厚分析 | `utilitiesInteropLoaded` | `swutilitiesapi` |
| `SolidWorks.Interop.sldcostingapi` | SOLIDWORKS Costing 制造成本估算 | `costingInteropLoaded` | `swcostingapi` |
| `SolidWorks.Interop.sustainability` | SOLIDWORKS Sustainability 生命周期评估 | `sustainabilityInteropLoaded` | `swsustainabilityapi` |
| `SolidWorks.Interop.dsgnchk` | SOLIDWORKS Design Checker 标准规范检查 | `designCheckerInteropLoaded` | `swdesigncheckerapi` |
| `SolidWorks.Interop.swdimxpert` | DimXpert 智能尺寸与几何公差方案 | `dimXpertInteropLoaded` | `swdimxpertapi` |

曲面、钣金、方程、配置、工程图等尚无专用高层封装的领域可从 `sw_api_search` 查找主 API，并通过 `sw_api_describe` 与 `sw_api_invoke` 调用（尚未做逐项实机回归）。上述七大官方插件已并入接口检索与 COM 调用入口；其余第三方插件独立类型库、原生指针接口及 COM 事件回调不在当前通用入口范围内。

## 文档与目录

| 路径 | 内容 |
|---|---|
| `src/SolidworksMcp/` | C# 服务端、COM 调度、建模和 API 元数据代码 |
| [AGENT_DEPLOYMENT.md](AGENT_DEPLOYMENT.md) | 接收方 Agent 的部署、验证、迁移与调用约定 |
| [deployment/README.md](deployment/README.md) | 导出可分发目录、私有运行时、基线和第三方声明 |
| [docs/portability.md](docs/portability.md) | 移植性矩阵、实测边界与目标电脑要求 |
| `scripts/build.ps1` | 按锁定依赖构建本机服务 |
| `scripts/client-config.ps1` | 生成适合当前项目路径的配置 |
| `scripts/verify.ps1` | 顺序执行真实 MCP/COM 实机测试 |
| `config/mcp.json` | 本机 stdio 配置示例 |
| [docs/tools.md](docs/tools.md) | 工具索引、输入输出及 API 扩展方法 |
| [docs/agent-guide.md](docs/agent-guide.md) | 精确建模规范和调用示例 |
| [docs/modeling-skill.md](docs/modeling-skill.md) | 配套建模 Skill 的安装、分发、调用及验证边界 |
| [docs/architecture.md](docs/architecture.md) | 线程、对象、单位、错误与扩展设计 |
| [docs/verification.md](docs/verification.md) | 已验证场景、数值证据与未验证范围 |
| [docs/precision.md](docs/precision.md) | 交叉孔与放样体积算法、精度边界 |
| [docs/advanced-modeling.md](docs/advanced-modeling.md) | 阵列、扫描、放样调用方式和精确建模选择 |
| [docs/guided-modeling.md](docs/guided-modeling.md) | Pierce、导引与闭合放样、偏差检查及边界 |
| [docs/freeform-modeling.md](docs/freeform-modeling.md) | 样条导引、受控扭转、源输入一致性及精度算法 |
| [docs/production-readiness.md](docs/production-readiness.md) | 正式使用范围、准入门槛与复验 |
| [docs/session-monitoring.md](docs/session-monitoring.md) | COM 等待期间的弹窗检测与重建询问修复 |
| [docs/event-sounds.md](docs/event-sounds.md) | MCP 事件音效作用域与运行时证据 |
| [docs/troubleshooting.md](docs/troubleshooting.md) | 环境与建模故障处理 |
| `tests/` | 协议、工具覆盖、复杂轴系实机测试及可选独立 STEP 检验 |
| `artifacts/server/` | 构建后的可运行服务，不提交版本库 |

## 复验

测试会连接或启动 SW，仅操作本次创建的测试文档；结束后关闭这些文档并恢复原活动文档。不会关闭 SW 主程序。它会生成模型、截图、日志和 JSON 验收结果。

```powershell
.\scripts\verify.ps1 -OutputDirectory 'F:\Code\Project\Solidworks MCP\test-results\run-001'
```

输出目录必须不存在。测试期间请避免在 SW 中切换或修改模型，否则活动文档保护会中止对应操作。

脚本按顺序执行十四套 MCP 验收（包含原有十三套及新增 `phase2_plugins.py`；本阶段聚焦四套实测验证 `protocol.py`、`simulation.py`、`analysis_plugins.py` 与 `phase2_plugins.py`），并强制校验所有 `result.json` 共享一致的 `binarySha256`。加 `-PrecisionPython '绝对路径\python.exe'` 可用已安装精度验证依赖的独立 Python 环境复核 STEP。退出码 `0` 表示本次配置的验收通过，`1` 表示执行/功能失败，`2` 表示完整精度复核已经执行，但精度、工具覆盖或意外弹窗等发布条件未全部满足。未提供独立精度环境时，退出码 `0` 不代表完整发布准入；发布必须检查 `fullAcceptancePassed=true` 并通过审计。完整结果及复现方式见 [验证记录](docs/verification.md)。

**精度策略**：同轴圆锥体从实际 BRep 圆边界作有向积分；复杂交叉孔仍采用临时周期面细分。平滑多圆截面放样可能生成近似 B-spline，精确分段圆锥应显式选择 `mode=sectionwise`，两种模式的设计意图不同。

**交叉孔精度修复**：默认 `precise=true` 在临时实体副本上分割周期面，改善 SW 积分与 STEP 曲线拟合；原生参数模型保持。验收仍采用 `1e-4 mm³` 绝对体积容差。`precise=false` 可读取原始估计或原始导出；收敛诊断不代表任意形状的误差保证。70 个工具的直接调用覆盖不能代表所有参数组合或所有主 API 都已经验证。

解析模式仅识别已支持的几何族，要求首实体、全部输入完全约束。所有截面和导引保留，源曲线转换和至面引用负责原生重建；持久输入条件在 `sw_validate` 与 `sw_document_save` 检查。用法、失效行为及原生算法偏差来源见 [导引建模指南](docs/guided-modeling.md)。

## 使用边界

- 高频工具默认使用 mm/deg；底层 API 原生使用 m/rad/kg。不得混用。
- 只有 API 返回成功，不足以证明模型正确。必须验证约束、尺寸、实体数量、体积、干涉和视觉结果。
- 持久引用可能因拓扑修改失效；普通句柄在文档关闭或 MCP 重启后失效。
- 多步建模不是事务。错误可能保留已完成步骤；先读状态再决定修复。
- 文件默认不覆盖；关闭文档默认不丢弃修改。通用入口不执行任意宏、UI 命令、保存或退出应用。
- 修改或新建离线文件并向用户交付前，必须调用 `sw_document_close(releaseProcess=true)` 关闭目标文档并释放空闲 SW 进程，避免文件独占锁导致用户无法打开；正与用户实时协同同一窗口时则保持文档与窗口打开。
- 部分复杂 API 会弹出 SW 对话框；客户端超时不代表操作已撤销。不要并发重试相同写操作。

## 参考

协议实现使用 [官方 MCP C# SDK](https://github.com/modelcontextprotocol/csharp-sdk)，固定版本见 `.csproj` 和 `packages.lock.json`。对象定位采用 [SOLIDWORKS 持久引用 API](https://help.solidworks.com/2025/English/api/sldworksapiprogguide/overview/Persistent_Reference_IDs.htm)。方法参数以本机 Interop 元数据为准，行为语义以对应版本官方 API 文档及实机验证为准。

## 开源协议与声明

本项目基于 [MIT License](LICENSE) 开源。项目代码与相关文档仅供学习交流使用；运行所需的 SOLIDWORKS 主程序、Interop 组件及各类模板均需由用户自行在本机合法获取并授权使用。如有侵权，请通过 GitHub Issue 或联系 `1191058133@qq.com` 告知下架。
