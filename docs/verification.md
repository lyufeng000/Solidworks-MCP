# 实机验证记录

## 当前基线状态（SOLIDWORKS 2026 / 91 工具）

当前仓库主线已切换至 **SOLIDWORKS 2026（目标主版本 `34`，已对齐审查基线 `34.5.2`）**，共提供 **91 个 MCP 工具**（对应 `scripts/suites.json` 的 14 套常规套件与 `scripts/native-suites.json` 的 14 个原生专项）。SW 2025 已弃用并归档于 `v1.1.1`。

### 2.2.3 移除实验性标记的 47 个工具

以下 47 个工具在 2.2.1 提交 `64b6c79` 上通过指定用例，共记录 1,276 次成功的直接调用。计数排除了协议发现、后台监测和故意提交的无效请求。2.2.3 据此移除整项标记，保留[单独列出的限制](tools.md#实验性功能)。结论只覆盖所测动作和样件，不能据此判定新构建通过全量验收。

| CLI 分组 | 已通过指定用例的工具 |
|---|---|
| `asm` | `sw_component_transform` |
| `doc` | `sw_bridge` |
| `feature` | `sw_chamfer`、`sw_circular_pattern`、`sw_features`、`sw_fillet`、`sw_linear_pattern`、`sw_loft`、`sw_reference_plane`、`sw_revolve`、`sw_sweep` |
| `inspect` | `sw_compare_documents`、`sw_curvature_check`、`sw_design_checker`、`sw_dfm_check`、`sw_dimxpert`、`sw_draft_analysis`、`sw_geometry_analysis`、`sw_hole_alignment`、`sw_symmetry_check`、`sw_thickness_analysis`、`sw_tolanalyst`、`sw_undercut_check` |
| `select` | `sw_array_read`、`sw_reference_create`、`sw_reference_resolve`、`sw_select` |
| `sim` | `sw_costing`、`sw_flow`、`sw_flow_feature`、`sw_flow_project`、`sw_flow_results`、`sw_flow_run`、`sw_flow_setup`、`sw_plastics`、`sw_simulation`、`sw_simulation_advanced`、`sw_simulation_results`、`sw_simulation_run`、`sw_simulation_setup` |
| `sketch` | `sw_dimension_add`、`sw_dimension_set`、`sw_sketch_relation`、`sw_sketch_spline` |
| `view` | `sw_curve_check`、`sw_validate`、`sw_view_capture` |

### 2.2.2 的工具标记

本版区分 Document Manager 缺少许可与 Sustainability 实验性状态。标记依据来自下述 2.2.1 专项，不能据此判定 2.2.2 通过完整实机验收。

### 2.2.1 的验证范围

提交 `64b6c79` 在 SOLIDWORKS 2026 SP5.2 上复验了历史清单中的 49 个工具。48 个工具通过所测业务用例。Document Manager 仅通过 8 项缺许可保护检查，未测试持证读写。Sustainability 通过内置生命周期分析和原厂接口不可用时的保护检查，未取得原厂评估结果。

该构建通过 14 套常规测试的 1,351 项检查、两套 CLI 测试的 36 项检查、原生 Flow 专项和 41 个独立 STEP 复核用例。原生 Flow 返回了两个算例的目标值，未报告收敛性。其他 13 个原生专项不在本轮范围内。

2.2.0 开发回归发现，SOLIDWORKS 2026 SP5.2 创建矩形时偶发添加等长关系，100 × 60 mm 的草图会变成 60 × 60 mm，完全约束状态仍可为真。2.2.1 加入创建后的边长检查。建模快验保留默认推断和自动标注路径，原生专项的测试板分别指定两条边长、孔径及孔心位置。两条路径均需回读实体体积、包围盒和草图状态。专项验证不能替代全量发布验收。

### 2.2.0 的验证范围

本版扩展了五个工具。开发期按动作验证，不合并不同构建的结果。历史的 42 个工具直接成功记录仍对应 `ace106e`。本版尚未完成 14 套常规测试、14 个原生专项和同一构建的完整发布审计。

- TolAnalyst 对照装配体中各零件的平面尺寸，核对名义值、极限、RSS 和贡献项。结果仅适用于支持的尺寸链，不保存研究。
- Plastics 验证算例绑定、预检、隔离的任务文件和历史结果读取。批处理任务生成不证明原厂求解器已接收任务。
- 实体重建检查布尔交集、体积、面积及包围盒。DFMXpress 孔段检查核对实测几何和当前规则。两者独立计算。
- ScanTo3D 曲面拟合核对误差上界和原生曲面读数。预览结果不计入写入成功。

见[各动作的范围与限制](tools.md#原生专项验收)。

### 2.1.0 的验证范围

本版改动集中在更新和安装流程，沿用 2.0.0 的实验性标记。`tests/update_install.py` 使用前后两版真实安装包，隔离验证升级、回滚、中断恢复、旧版迁移和活动 MCP 保护。GitHub 下载使用本地响应模拟。MCP 握手与工具发现不调用建模工具。安装和协议验证不能代替全量实机回归，本版尚无完整的实机准入记录。

### 2.0.0 的验证范围

本次实验性清单以 `ace106e` 的 SW 2026 SP5.2 实机记录为依据。该次验收在 Visualize 后主动暂停，已完成协议检查和 13/14 个原生专项。Plastics、TolAnalyst、CAM 的限定用例各在独立进程连续通过两次。未实现动作仅通过拒绝测试。

Flow、其余 13 套常规测试、两项 CLI、两项独立 OCCT 复核和带结果的最终审计未在该轮完成。其他提交的测试不合并计数。91 项中有 42 项工具在该轮至少直接成功一次，49 项待复验。可查阅[实验性功能](tools.md#实验性功能)。未标记的参数组合也不承诺全部验证。

2.0.0 增加了状态标记并同步版本。完整验收仍需在同一发布构建上重新执行以下步骤。

| 阶段 | 2.0.0 验收凭据 | 范围与说明 |
|---|---|---|
| 离线构建与静态检查 | `build-manifest.json` 与构建日志 | 重新构建服务端、三份桥接 DLL 和启动器，执行离线、协议、合成发布验收与静态审计。 |
| SW 2026 完整实机回归 | `summary.json` 和 `release-audit.json` | 用独立 SOLIDWORKS 实例和新结果目录。按动作记录成功与未实现状态，拒绝未实现动作只证明保护生效。两项 CLI 检查使用候选启动器与独立管道。完整入口和判定方式见[准入说明](production-readiness.md)。 |

---

## v1.1.0 历史发布验收（SW 2025 SP5 / 70 工具）

以下均为历史归档版本的实机记录，仅对应当时的 2025 构建与工具数，不代表当前 91 工具 SW 2026 主线的实机验收结论。

[正式版 v1.1.0](https://github.com/lyufeng000/Solidworks-MCP/releases/tag/v1.1.0) 在 Windows x64、SOLIDWORKS Premium 2025 SP5.0 上验证，见[兼容说明](compatibility.md)。

| 项目 | 结果 |
|---|---|
| 完整回归 | 14 套，1,323/1,323 项断言通过，70/70 个工具调用成功。共调用 11,326 次，含 61 次预期错误。 |
| STEP 复核 | OCCT 7.9 与 8.0 复核 52 份文件，体积读数最大差为 0 mm³。 |
| CLI 与安装 | 端到端检查 26/26。8 个发布文件下载后 SHA-256 全部匹配，`lite` 和 `standalone` 均通过隔离安装。 |
| Skill 更新 | 从 GitHub 安装后显示 `tracked`。检查和更新均返回 `up_to_date`，未重复安装。 |
| 发布审计 | 134 个源码文件和 229 份验收产物哈希匹配。未复核旧版本归档。 |

第 13 套执行跌落仿真时，SOLIDWORKS 退出，MCP 调用返回 `0x800706BA`，根因未确定。保留失败记录后，用同一 DLL 在空白实例中重跑 `analysis-plugins`，57/57 项通过，随后完成第 14 套。前 12 套沿用原结果。

发布提交为 `f8bbcf4`，服务端 DLL 的 SHA-256 为 `0b69aa5938757dd72a3edab885f8b5d9089ec7fdddcc16f2f187eee6c8db49ac`。

## 工程验收改进后的复验（SW 2025 SP5）

以下为早期工程构建的历史记录。

在 Windows x64、SOLIDWORKS Premium 2025 SP5.0（`33.5.0`，Interop `33.5.0.53`）、.NET 10、Python 3.13.17 实测。14 套在同一 SOLIDWORKS 进程中连续执行，使用同一份发布 DLL，SHA-256 为 `b2a824f8e8710402ad2c7d8a4caed3a401fd4debaece1289d0cfc8406d45838e`。结果仅适用于本次 2025 构建。

| 项目 | 实测结果 |
|---|---|
| 离线及发布校验 | 87 项离线检查通过。模拟发布门禁拒绝重复项、产物篡改、Skill 遗漏与内容漂移。 |
| 14 套完整回归 | **1323/1323**，**70/70** 个工具直接成功调用。11387 次调用，含 61 次预期错误。`fullAcceptancePassed=true`，185 次状态采样中出现 1 次非阻塞的 SOLIDWORKS Sustainability 窗口，意外阻塞弹窗为 0。 |
| 协议与基础建模 | `protocol` 17 项、`smoke` 19 项、`features` 10 项、`remaining` 18 项。 |
| 机械与几何精度 | `mechanical` 124 项、`precision` 52 项、`advanced` 176 项、`guided` 218 项、`analytic` 250 项、`freeform` 207 项。 |
| 运行环境与插件 | `quiet-events` 18 项、`simulation` 28 项、`analysis-plugins` 57 项、`phase2-plugins` 129 项。 |
| 独立 STEP 复核 | OCCT 7.9.3.1.1 与 8.0.1.1.0 均通过套件判据。按文件名与 SHA-256 匹配 38 份精度对照和 14 份自由曲面对照，两版 Gauss–Kronrod 体积最大差为 0 mm³，包围盒坐标最大差约 2.84 × 10⁻¹⁴ mm。包含原生对照，跨内核读数一致不代表所有原始导出都满足设计公差。 |
| 兼容性与文件适配 | 兼容性 11 项、默认无提示激活路径 3 项通过。Plastics `File.PRC` 适配器 15 次调用，3 段、4 个改动字段，原文件哈希不变。 |
| CLI 防护 | 独立 PID 下通过 8 项防护检查，涵盖预检零写入、返回条件失败停止、失效句柄、截图、选择恢复和 Utilities 报告隔离。构建产物和全局 CLI 均通过。 |
| 安装后核验 | 全局 `sw` 的 DLL 与实测 SHA-256 一致，`sw doctor`、Skill `setup.ps1 -Check` 通过。内置及 3 个宿主入口的 9 个文件与仓库一致。`tests/cli_e2e.py` 在项目外调用 CLI，通过 27/27 项，检查了 288 处 README 和 Skill 命令引用。 |
| 全局 CLI 建模 | `tests/modeling_quick_accept.py --occt on` 通过 95/95 项，实际调用 276 次，含装配、导出与 OCCT 回读。另用全局 CLI 分别执行 README、SKILL.md 和 `parts-and-batch.md` 的 7、6、7 步示例。三个示例的打印包络在未给设备尺寸时均为 `unknown`，只在传入足够的测试尺寸后通过。 |

Flow 原生专项 `tests/flow_native.py` 在同一 DLL 上通过 25/25 项，含 COM 冷启动提示检查、7 项嵌入模式守卫与 17 项常规冷启动检查。`native_read`、`native_sync`、`sw_flow_run` 独立启动，求解读回 8 项 Goals 及场量极值。仅操作临时示例副本。该专项单独记录，打开旧示例时遇到 Flow 格式转换倒计时提示，窗口自动关闭后测试继续。

旧测试在 `Save3` 成功后曾观察到 `dirty` 从 false 回到 true。现在仅在隔离副本上等待插件加载后的延迟更新，确认路径、重建和特征状态，原地保存一次并连续检查 6 个修改标志，随后独立冷启动确认重开无修改并可求解。保留失败判定，未更改生产保存逻辑。

### 新增反例与适用边界

- [工程实机回归](../tests/engineering.py)并入 `phase2-plugins`。在相同体积、相同包络下将通孔中心从 X=20 改为 21 mm，尺寸与孔位目标均失败，恢复后通过。普通板不误判为高筋，H/T=10 的真实筋检出。钣金平展草图保留原始欠约束状态，不影响合格的驱动草图。
- 2 mm 板上 Ø6 孔的 1 mm 净距在两个横向位置一致。4 mm 达到本例 2T 门槛，0.04 mm 会被识别。两个相邻圆孔的净距为 2 mm。验收规则及不支持的几何见[工程验收说明](engineering.md)。
- 验证 FDM 未给打印尺寸、旋转后放入、边距不足、多实体原位组合、悬垂与试片区间。没有执行实体打印或试片制造。装配对比 2 mm 间隙、0.5 mm 间隙与正体积重叠，在最低要求为 1 mm 时正确区分。公差链验证共享符号、上界、单项均匀与三角分布、非正态近似。
- `tests/cli_safety.py` 以真实欠约束草图触发 `RequirementFailed`，核实后续拉伸没有执行。CLI 保护和独立专项结果单列，不重复计入 1323 项。

### 执行中断与重跑说明

早期构建在装配抑制切换后的视图调用前遇到 SW 访问冲突。选择处理改用显式记录、恢复和核对对象及标记。复用原零件的装配诊断 44 项和最终构建的机械套件均通过。日志不足以单独确定根因。

前两次长会话中，SW 都在 7 项高级求解后的清理阶段异常退出。Windows 记录 `ucrtbase.dll / 0xc0000409`，失败出现在关闭 Motion 装配或转子附近。失败记录单独保留，未计为通过。第一次在新实例中单跑 `analysis-plugins` 成功，连续执行仍能复现。

[分析插件套件](../tests/analysis_plugins.py)现于进入高级 Simulation 前按逆序关闭前几组的测试文档，验证原文档句柄、标题、路径与修改标志。最终复验从第一套开始，在同一 SW 实例内通过该套 57 项检查，含 7 项高级求解、前后两次文档清单核对。记录中的 11 次测试文档关闭均成功，未复现退出。尚未定位 SW 内部根因，清理失败仍会阻断验收。发布审计未指定旧版历史产物目录，`historyChecked=false`。

## 历史复验摘要（SW 2025 SP5，Issue #2 修复后）

在 Windows x64、SOLIDWORKS Premium 2025 SP5.0（`33.5.0.53`）、.NET 10、Python 3.13 环境下，使用同一发布二进制 `artifacts/server/SolidworksMcp.dll`（SHA-256：`2e4baf8f72174e6e7d070ec4f85f53c6f3245f3320a4af8b8bdb905e34a4a418`）完成全量实机复验，原有几何与体积容差均未放宽：

| 验证项 | 结果 | 关键指标 |
|---|---|---|
| 离线单测（`tests/Offline`） | 通过 | 42/42（含版本 Profile、内置 Flow 估算、不可读参数拒绝、`VT_VOID` 结果加载与 COM `-Embedding` 守卫） |
| 发布门禁模拟（`tests/release_pipeline.py`） | 通过 | 70 工具 / 14 套件与重复/篡改拦截 |
| 兼容与隔离套件（`tests/compatibility.py`） | 通过 | 11/11 |
| Flow 原生专项实机（`tests/flow_native.py`） | 通过 | COM `-Embedding` 防崩溃守卫 7/7 + 常规 SW 三项冷启动（`native_read` / `native_sync` / `sw_flow_run` 返回 8 项 Goals 与全场极值）16/16 |
| 完整 14 套件回归（`scripts/verify.ps1`） | 通过 | **1231/1231 项断言**、**70/70 工具直接成功覆盖**、11,070 次调用（56 次预期错误）、`fullAcceptancePassed=true`、`unexpectedDialogObservations=0` |
| 独立 STEP 双版本复核（`occt_precision.py` / `occt_freeform.py`） | 通过 | `cadquery-ocp 8.0.1.1.0` 与 `cadquery-ocp-novtk 7.9.3.1.1` 双版本全绿（含 14 项自由曲面/扭转），30 项可比 STEP 体积最大差 `0.000e+00 mm³` |
| 发布审计（`scripts/audit-release.py`） | 通过 | `passed=true`（392/392 检查，绑定源码、实测产物、文档链接与发布 DLL 哈希） |
| CLI / Daemon 端到端（`tests/cli_e2e.py`） | 通过 | 24/24 |

---

## 第一阶段 1.0.0 基线记录（44 工具）

原始汇总见 [verification.json](verification.json)。

**1.0.0 已通过全部发布准入条件：1081/1081 项断言，44/44 个工具直接成功调用，十一套完整回归；`fullAcceptancePassed=true`。** 样条导引、受控扭转、复杂零件和装配的原有容差没有放宽。

平台：Windows x64、SOLIDWORKS 2025 SP5（33.5.0.53）、.NET 10、Python 3.13、Open CASCADE 7.9.3.1.1。所有套件使用同一发布 DLL；MCP/COM 串行执行。生成时间：`2026-11-15T05:03:02.603579+08:00`。

发布 DLL SHA-256：`a060cbf374b7148a5459345207cda6e5f3b0381056a352269424eba8abb05017`。

## 本轮实际修复

| 原因 | 改动与结果 |
|---|---|
| 默认影响范围对部分样条导引重新拟合 | 实测几何族用全局导引 `guideInfluence=3`，保持原生 Blend；增加 `sw_sketch_spline` 与独立形状读回 |
| SW 原始质量属性对这些自由曲面存在积分偏差 | 对系数及裁剪域符合条件的实际 B-rep 作有向积分，返回 `polynomial_brep_boundary`；保留原始读数 |
| 原生恒定扭转存在局部转角偏差 | 显式 `sw_sweep(mode="polynomial")` 用有误差预算的曲面构造并缝合实体；不冒充原生 Sweep |
| 生成实体不会自动随源尺寸变形 | 持久化源输入并检查一致性；源参数变更时验证失败且保存被拒绝，恢复源参数后重新验证 |
| COM 对象数组的类型不适配部分 Modeler API | 增加 `$array:"Dispatch"`；实测曲面缝合调用成功 |

原生扭转失败对照实测最大边界偏差为 **0.00109226564 mm**，仍超过 `1e-6 mm`。此文件明确标记 `expectedAcceptance=false`，用于检验测量能识别错误，不计入达标零件。算法与约束边界见 [样条及扭转指南](freeform-modeling.md)。

## 新增零件的数值结果

STEP 列取原始与默认导出中较大的误差；两种导出分别验算，没有只保留较好的一份。七个零件/变体、十四份 STEP 均通过实体有效性、独立积分、包围盒和适用的曲面边界检查。

| 零件/变体 | SW 体积绝对误差 mm³ | STEP 体积绝对误差 mm³ | STEP 曲面最大偏差 mm |
|---|---:|---:|---:|
| 样条导引冷却分流块 | 1.36424205e-12 | 0 | 8.8817842e-16 |
| 样条扭转润滑转子 | 8.13110432e-08 | 8.12956671e-08 | 1.05736531e-09 |
| 扭转转子冷却夹具 | 0 | 7.27595761e-12 | — |
| 夹具定位螺栓 | 0 | 7.38964445e-13 | — |
| 样条导引尺寸变体 | 3.18323146e-12 | 1.36424205e-12 | 8.8817842e-16 |
| 扭转-120度尺寸检验件 | 9.27128951e-08 | 9.27090014e-08 | 1.08649023e-09 |
| 扭转360度尺寸检验件 | 9.38284188e-08 | 9.49874561e-08 | 8.79692319e-10 |

SW 体积和 STEP 体积容差均为 `1e-4 mm³`；每个极值坐标为 `1e-7 mm`；曲面/导引采样为 `1e-6 mm`。多项式曲面采用真实边界求极值，原始保守包围盒也保存在 JSON 中。采样检查不是任意形状的连续误差证明。

样条扭转转子冷却总成（历史归档 `../artifacts/validation/v1.0.0-r3/freeform/样条扭转转子冷却总成.png`）

## 九组件十六配合装配

夹具包含两个带法兰及润滑孔的扭转转子、两个三孔样条冷却块、四个螺栓和基板。固定基板，其余组件以同心锁转和端面配合完全约束；中间状态确认轴向自由度存在，最终状态确认全部消除。平移误差阈值 `1e-6 mm`，旋转矩阵系数阈值 `1e-10`。

定位沉孔半径 4.01 mm；接触不计入正体积干涉。干涉总体积容差始终为 `1e-5 mm³`。

| 法兰半径 mm | 干涉对数 | 实测总体积 mm³ | 对解析值的绝对误差 mm³ |
|---|---:|---:|---:|
| 4 | 0 | 0 | 0 |
| 4.01 | 0 | 0 | 0 |
| 4.015 | 2 | 0.504225621 | 3.01980663e-14 |
| 4.06 | 2 | 5.07053054 | 1.687539e-14 |

恢复 4 mm 半径后保存、关闭本轮测试文档并重新打开装配，确认九组件完整约束、零干涉。各套测试的原文档集合及修改标志保护也通过。

## 完整回归

| 套件 | 通过/总断言 | MCP 调用 | 预期错误调用 |
|---|---:|---:|---:|
| protocol | 5/5 | 6 | 2 |
| smoke | 19/19 | 39 | 3 |
| features | 10/10 | 51 | 1 |
| remaining | 18/18 | 68 | 5 |
| mechanical | 113/113 | 656 | 0 |
| precision | 52/52 | 454 | 0 |
| advanced | 176/176 | 1255 | 8 |
| guided | 218/218 | 1614 | 3 |
| analytic | 250/250 | 430 | 3 |
| freeform | 202/202 | 6089 | 14 |
| quiet-events | 18/18 | 35 | 1 |

合计 **10697 次调用、40 次预期错误调用**。覆盖上一版交叉孔的严格体积与 STEP 修复、线性/圆周阵列、弯管、逐段放样、三类解析导引及九组参数变体、既有复杂装配。没有扩大旧阈值。

44/44 表示每个工具至少一次直接成功调用，不代表所有参数组合或 513 个底层接口均已验证。正式使用范围、失败处理与交付要求见 [使用准入](production-readiness.md)。

## 弹窗响应与可靠性记录

修复 `ActivateDoc3(..., Option=0)` 触发用户重建询问的问题：文档切换明确使用 `swDontRebuildActiveDoc`，返回 `needsRebuild`，由后续重建/验证完成实际更新，且不修改用户的全局设置。精细 STEP 导出恢复原文档也采用该策略。

新增 `sw_session_status`，从 COM 队列之外只读查询已连接的 SW 进程、可见对话框和标准提示/按钮。验收客户端等待超过三秒后每三秒查询一次；不自动确认未知弹窗、不重复写操作。真实旧提示对照在 3.031 秒被识别；同一装配的新切换策略实测 0.533 秒返回且无询问，随后的重建及完整约束检查通过。见 真实弹窗对照（历史归档 `../artifacts/validation/dialog-activation-01/result.json`）。窗口自定义绘制的正文可能读不到，仍需 UI 截图确认。

首轮候选回归在旧 SW 进程执行交叉孔 STEP 导出时出现 `0x800706BA`，该轮未通过且未计入本次结果，证据保留于 失败记录（历史归档 `../artifacts/validation/v1.0.0/mechanical/result.json`）。新 SW 进程的完整机械复验通过，本次完整回归再次覆盖同一位置；未找到确定的崩溃根因，不能据此承诺长期运行永不崩溃。发生 RPC 断开应先核对进程，显式重新连接；禁止直接重复上一次写操作。

## 原始证据与复验

| 内容 | 文件 |
|---|---|
| 全量汇总、二进制和源码哈希 | summary.json（历史归档 `../artifacts/validation/v1.0.0-r3/summary.json`） |
| 发布审计、源码及产物完整性 | release-audit.json（历史归档 `../artifacts/validation/v1.0.0-r3/release-audit.json`） |
| 新场景全部请求和断言 | freeform/result.json（历史归档 `../artifacts/validation/v1.0.0-r3/freeform/result.json`） |
| 新场景设计值及模型列表 | freeform/cases.json（历史归档 `../artifacts/validation/v1.0.0-r3/freeform/cases.json`） |
| 新场景独立 STEP 复核 | occt-freeform.json（历史归档 `../artifacts/validation/v1.0.0-r3/occt-freeform.json`） |
| 原生扭转失败对照 | native-control.json（历史归档 `../artifacts/validation/v1.0.0-r3/freeform/native-control.json`） |
| 装配定位及干涉 | assembly-cases.json（历史归档 `../artifacts/validation/v1.0.0-r3/freeform/assembly-cases.json`） |
| 既有场景独立 STEP 复核 | occt-precision.json（历史归档 `../artifacts/validation/v1.0.0-r3/occt-precision.json`） |
| 0.6.0 历史结果 | 历史 summary.json（历史归档 `../artifacts/validation/v0.6.0/summary.json`） |

当前版本需要同时传入 `-NativeDrawingTemplate` 和 `-PrecisionPython` 才能进行完整验收。按[正式使用准入](production-readiness.md)执行。

## 事件音效

新增操作级事件音效作用域。独立运行时对照观察到基线 30 秒内 9 次 SW 事件音效调用，新版 45 秒观察为 0；18 项成功/失败分支、模型几何及偏好恢复检查通过，本次完整回归再次运行该套件。真实错误仍正常返回，详情及证据范围见 [事件音效](event-sounds.md)。
