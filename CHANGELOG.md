# 变更记录

## 2.2.7

- 多文档可见会话保护由整实例暂停升级为文档级安全边界：同实例出现任务外文档时保留用户文档和进程（解除自动退进程权），继续放行 `sw doc list` 诊断与对已授权文档（含装配引用子模型）的无副作用只读查询（含组件树、特征树、几何与安全只读 `sw select api-invoke` 质量/重心读取）。
- 变更、重建、激活与截图仅在当前活动窗口位于任务外文档时返回 `SW_SESSION_PAUSED` 以避免抢占焦点，用户切回已授权文档后自动恢复，无需重复重连；禁止操作、保存或关闭未授权文档，装配体原生保存前拦截与任务外文档共享的未保存修改零件。
- `sw doc status` 新增 `documentOwnershipChecked: false` 与最近一次会话核验摘要；`sw doc connect --target-document` 改为仅授权匹配文档；修复外部关闭文档后旧句柄在核验路径提前触发 `RPC_E_DISCONNECTED` 的问题。
- 更新 [Skill](skills/solidworks/SKILL.md)、[会话说明](docs/session-monitoring.md)、[工具契约](docs/tool-schema.json)，并新增[多文档协同实机回归](tests/collab_multidoc.py)与离线策略矩阵单测。

## 2.2.6

- 按任务登记 SOLIDWORKS 和发起服务的 PID、启动时间及来源。新增只读命令 `sw daemon orphans`，服务启动时检查历史记录。
- 显式释放、切换实例和服务正常结束时统一核对归属、其他客户端及文档状态。退出超时后保留记录，继续观察原进程，不强制结束。
- 守护进程拒绝在其他请求进行时停止。更新 [Skill](skills/solidworks/SKILL.md)、[会话说明](docs/session-monitoring.md) 和[进程生命周期专项](tests/process_lifecycle.ps1)。

## 2.2.5

- SOLIDWORKS 只允许在当前用户交互式默认桌面上正常启动和连接。拒绝 `visible=false`、隐藏或透明主窗口、不可见工作文档以及独立桌面。保留正常最小化和干涉检查进度静默。
- 首次连接有多个可用实例时要求指定进程或目标文档。打开文件不再跨实例自动切换。发现任务外文档后暂停后续操作，不再自动退出该进程。
- CLI、批处理及 MCP 共用会话保护。限制通过 `sw_api_invoke` 写入窗口属性及直接新建、打开和激活文档。更新 [Skill](skills/solidworks/SKILL.md) 和[恢复说明](docs/session-monitoring.md)。

## 2.2.4

- `sw_interference` 和 `sw asm interference` 默认临时关闭 SOLIDWORKS 干涉检查进度窗口，计算完成或抛出异常后恢复原设置。原本关闭时不写入。保留原厂干涉算法和多线程设置。
- 新增[干涉检查专项](tests/interference_quiet.py)，覆盖进度窗口、重叠体积、分离、选择集和偏好恢复。

## 2.2.3

- 根据 SOLIDWORKS 2026 SP5.2 的[专项复验记录](docs/verification.md)，移除 47 个工具在 MCP、CLI 和 README 中的整项实验性标记。保留 `data.experimental.pendingTools` 字段，当前值为 `[]`。
- 更新 Skill 的调用指引。Document Manager 缺许可时仍不可用，Sustainability 仍为实验性功能。其余 10 个工具的局部限制和 9 个未实现动作保持不变。

## 2.2.2

- Document Manager 缺少独立 API 许可时标记为不可用。`sw_capabilities` 和 `sw_coverage` 新增 `data.availability.sw_docmgr`，保留原有状态查询和文件保护。
- Sustainability 单独标为实验性。调用后根据 `engine` 区分内置估算和原厂结果。其他工具的标记与调用方式保持不变。

## 2.2.1

- 修复 SOLIDWORKS 2026 偶发把矩形调整为正方形的问题。`sw_sketch_entities` 创建矩形后核对边长，仅在空草图中修正新矩形内部冲突的等长关系。成功修正后返回 `correctedEqualLength=true`，无法确认时保留现场并报错。
- 原生专项用驱动尺寸定义测试板的边长、孔径和孔心。建模快验失败时保留具体的命令或断言错误，修复异常类型缺失造成的信息丢失。

## 2.2.0

保留 91 项工具。以下五项扩展均为实验性功能，尚未完成全量实机验收。

- `sw_tolanalyst_study` 通过 `read` 列出平面尺寸，`map` 校验装配顺序与 DimXpert 特征引用，`solve` 调用本机 TolAnalyst 极值引擎。支持 2–32 个零件的串联平面尺寸链，返回名义值、极限、RSS 和贡献项，不保存研究。
- `sw_plastics_study` 支持离线读取已有算例和结果。按配置与 `.sync` 核对算例归属，`preflight` 校验体网格、材料、工艺和边界记录。`batch` 按输入摘要核对 1–32 个工况，经确认在新目录生成每个工况的原厂格式任务、输入和可重放清单。不会写入共享队列或提交求解。
- `sw_featureworks.reconstruct` 从单实体或 Parasolid 文件独立重建直拉伸、贯穿切除、平底盲孔、台阶、部分倒角和圆角、完整同轴回转件以及直板上的复合沉孔。在新零件中核对布尔交集、体积、面积和包围盒，源零件保持不变。原厂 `recognize` 仍未实现。
- `sw_dfmxpress.drill` 读取本机孔深径比上限和已启用的标准孔径，按实际几何独立检查孔径、深径比、平底盲孔、斜孔口和边缘部分孔。
- `sw_scanto3d.surface` 从矩形投影的三角网格拟合双三次 B 样条曲面。给定公差时支持规则网格自动分区、连续拼接和原生曲面回读。几何验收要求生成曲面并验证误差，不能用预览代替。

Plastics 的准备、网格、运行与收尾，DFMXpress 的启动、运行、取结果与关闭，以及 FeatureWorks 的原厂自动识别共 9 个动作仍禁用。

## 2.1.0

- 新增 `sw update` 和独立的 `update.ps1`。支持按 SW 2026、发布渠道和 .NET 运行时选择发行包，校验 SHA-256、包内清单和目标版本。支持离线 ZIP。
- 在独立目录安装新版，先验证 CLI、内置 Skill、MCP 握手和 91 项工具清单。目标安装忙时延后切换。切换后自检失败会恢复旧入口和本次同步的受管 Skill。
- 支持旧版显式迁移、回滚、同版本修复、历史记录和清理。保留原安装、外部 Skill、用户修改与宿主配置。回退后更新策略改为手动。
- Skill 在会话首次使用时按策略检查。默认仅提示，检查结果缓存 24 小时。更新器要求 PowerShell 7 x64。
- 91 项工具的契约与实验性标记保持不变。本次更新未完成整套 SOLIDWORKS 实机回归。

## 2.0.0

- 标记实验性功能。49 项工具本轮待复验，另外 10 项工具仅部分动作或场景属于实验性范围。MCP 工具说明、CLI 帮助和 `data.experimental` 均可查询。详见[范围清单](docs/tools.md#实验性功能)和[验证记录](docs/verification.md)。
- 升级前请核对 11 个未实现的原生动作。通用 COM 调用拒绝界面控制和宏。CLI 批处理在启动守护进程前检查明确指定的受限动作。

- 业务操作和验收不再使用鼠标、键盘、屏幕识别、控件操作或自动确认弹窗。新增 `actionSupport` 和 `FEATURE_NOT_IMPLEMENTED`，按[具体动作](docs/tools.md#原生专项验收)区分插件加载、可用功能和未实现项。
- 通过进程内桥接读取 ScanTo3D 网格，导出 STL、OBJ、XYZ、WRL 或 3DS。Routing 直接使用步路 API。原生类型库目录加入只读的 SimpoeWrapper 元数据。

- Windows x64 主线面向 SOLIDWORKS 2026，提供 91 项工具。2025 用户继续使用历史版本 `v1.1.1`。两代安装包不能混用。
- 新增与完善统一进程内桥接、自动出图、特征跟踪、撤销事件、Document Manager 和原生分析工作流。插件功能受本机安装与许可限制，详见[兼容说明](docs/compatibility.md)。
- 打开文档时严格检查读写模式。环保报告使用新文件，强制原生评估先检查接口。疲劳事件先验证再替换，已有多个事件时拒绝整体替换。
- 修正 Flow 的压差、重力方向与分速度，支持多封闭壳体体积和内腔识别。体积细分未收敛时相关验收结果为 `unknown`。
- 大型 COM 数组在 STA 线程内分页。切换会话时保留其他实例的资源与启动项。升级和卸载仅处理已确认归属的文件。
- 完整验收覆盖常规及原生套件、CLI 和独立 STEP 复核。按构建清单核对输入、二进制和原始记录，见[验收要求](docs/production-readiness.md)。

## 1.1.1

- 将项目许可证切换为 [MITNC-1.0](LICENSE)（`LicenseRef-MITNC-1.0`，MIT + NO CLAUDE 源码可用协议），并在发行包根目录附带项目 `LICENSE`。
- 新增 Antigravity 原生插件清单（`.antigravity-plugin/plugin.json`、`assets/logo.svg`）与工作区发现配置（`.agents/skills.json`），支持 `agy plugin install` 一键安装和打开仓库自动发现 Skill。
- 修复 `sw skill` 与 `sw doctor` 对 Antigravity 插件与 `~/.gemini/config/skills` 的识别和去重逻辑，避免在普通 Antigravity 环境产生双副本遮蔽更新。
- 让 `setup.ps1` 与 `install-remote.ps1` 同时兼容 Windows PowerShell 5.1 与 PowerShell 7，并精简 `README.md` 安装入口。
- 范围说明：核心 70 工具建模、装配与仿真实现未变更，沿用 `1.1.0` 全量实机验收基线；本版完成离线单测、打包与安装卸载链路实机复验。

## 1.1.0

- CLI、MCP 服务、Skill 和发行包统一为 1.1.0。打包前核对 DLL 和 Skill 版本。本次仅提供 SOLIDWORKS 2025 的 Windows x64 发行包，2026 仍待独立验收。

- 在分析插件实机回归中，进入高级 Simulation 前先关闭本套创建的 Motion 装配和其他夹具，核对原文档集合与修改标志。清理异常仍使套件失败。
- 增强原生 Flow 冷启动回归。对隔离示例副本先重建、确认活动路径并保存一次，检查延迟修改标志及下次重开，保持生产保存行为不变。

- 新增标准 Agent Skill 安装入口与 PowerShell 7 首次部署。安装前核对平台、年份、发行版本及 ZIP 校验值，已就绪时跳过重装。
- `sw skill` 区分外部、受管和已修改副本，默认复用单份 Codex 安装。加入显式 `--adopt`、`dedupe`、重复安装保护和受管卸载。发布审计覆盖 Skill 脚本和部署文件。

- 增加[按目标验收](docs/engineering.md)。`sw_validate` 报告配置、单位、驱动草图角色和整体包络，支持尺寸与孔位目标。没有适用草图时 `sketchStatus=notApplicable` 且 `allSketchesFullyConstrained=false`。`sw_interference` 保留选择并核对配置、组件清单与指定间隙。`sw batch` 增加 `require`，条件失败停止后续写入。
- 调整工艺筛查返回值。`mode=all` 的 `manufacturable` 固定为 null，单工艺警告或证据不足也返回 null。调用方需处理 `unknown` 和 `notApplicable`。修正普通板误判薄筋、钣金孔边距采样漏检和拔模角单位说明。
- 增加独立 `mode=fdm`。打印尺寸只取用户输入，缺省时保留未核实状态，不自动拆件。按成形方向、摆放角度、线宽、悬垂和试片检查，取消统一孔型与固定配合间隙。
- 公差链分别报告合成偏差、保守上界与良率算法。大型三维链的精确值可为 null。新增离线、实机和 CLI 正反例，发布审计覆盖完整 Skill。

- **CLI + Skill 一体化分发体系与内置运维命令**：
  - **新增 `sw doctor` 与 `sw skill` 内置命令（`CliDoctor.cs`、`CliSkillManager.cs`）**：`sw doctor` 纯本地只读检查 CLI 目标年份、.NET 运行时、本机 SOLIDWORKS 安装与 9 个 Interop 主版本、Daemon 状态及全部 Agent 宿主 Skill 同步状态（绝不启动 Daemon 或 SOLIDWORKS）；`sw skill status|install|sync|uninstall` 支持自动探测并镜像同步 Antigravity / Claude Code / Codex / Cursor / `.agents` 及自定义目录，自动识别软链/目录联接并去重。
  - **配置驱动原生 Win32 启动器（`src/SwLauncher/sw_launcher.c`、`scripts/build-launcher.ps1`）**：预编译 ~27 KB 零外部依赖 `sw.exe`，支持已安装模式（UTF-8 `sw.cfg`）与解压即用的便携相对路径模式，消除接收方电脑对 `gcc` / `csc.exe` 编译器的依赖；同步修复 `IpcProtocol.cs` 在私有 `runtime\dotnet.exe` 下自动拉起后台 Daemon 的运行时继承逻辑。
  - **双受众分发打包与一键安装器（`deployment/export.ps1`、`scripts/pack-release.ps1`、`scripts/install-remote.ps1`、`deployment/bundle-install.*`）**：导出包现完整内置 `bin/sw.exe`、`skills/solidworks/` 与兼容 Windows PowerShell 5.1 / PowerShell 7 的 `install.cmd` / `install.ps1` / `uninstall.cmd` / `uninstall.ps1`；`pack-release.ps1` 按 SW 主版本（2025/2026）输出 `standalone`、`lite`、纯 Skill 包与 `SHA256SUMS.txt`；`install-remote.ps1` 支持在线一行安装与离线 `-FromZip` 安装并强制校验 SHA-256。
  - **清理个人硬编码路径**：移除 `SwDaemonServer.cs`、`DesignChecker.cs`、`UtilitiesAnalysis.cs`、`ToolRegistry.cs`、`skills/solidworks/`、`tests/cli_e2e.py` 与 `README.md` 中的开发者私有盘符/用户名路径，统一改用 `%TEMP%`（支持 `SW_CAPTURE_DIR` / `SW_TEMP_DIR` 覆盖）与工作区/用户文档默认目录；并在 `SKILL.md` 新增第 0 节环境前置自检与安装引导。
- **Issue #2 全量修复与 SW 2025 SP5 实机验收通过**：
  - **Flow 原生参数读取/同步隔离不可读字段（`FlowNativeParameters.cs`）**：枚举 `GlobalInitialConditions` 前先试读 `GetValue`，跳过不可读/无效状态参数（如 `solidTemperatureK`，`type=94` / `status=4` `nikParameterManageValueErrors_InvalidValue`）并披露在 `unavailableParameters`；`native_sync` 显式写入不可用字段时原子报错拒绝、零部分写入。
  - **Flow 原生求解 `VT_VOID` 结果加载与 COM/RCW 加固（`FlowSimulation.cs`）**：修复 `RunExisting` 误将 `IFDAResultHandler.LoadLastResults()` 的 `VT_VOID` 返回值判空导致失败的问题，保留真实 COM 异常并直接从 `reader` 读取全部 Goals 与压力/速度/温度极值；同步加固 `ReadNativeGoals`、`TryGetParameterMinMax` 及逆序去重 RCW 释放。
  - **Flow 原生入口自动加载插件与 COM `-Embedding` 防崩溃守卫（`FlowSimulation.cs`、`FlowNativeParameters.cs`）**：`native_read`、`native_sync` 与 `nativeExistingProject=true` 统一自动加载 `FW03.dll` 并对 `Attach2RunningObject2` 做有界短重试；新增基于 `NtQueryInformationProcess` 的进程命令行守卫，精准识别 COM 嵌入/自动化模式（`-Embedding`/`/Embedding`/`-Automation`/`/Automation` 及 SW 打开文档后原地改写的无前缀 `  Embedding`/`  Automation` 词元），在未加载 `FW03.dll` 时安全拦截动态 `LoadAddIn` 避免 `0xC0000005` 崩溃并给出常规启动指引。
  - **弹窗阻塞分级与发布审计去误报（`SessionStatus.cs`、`scripts/collect-verification.py`、`tests/dialog_probe.py`）**：新增 `blockingDialogCount`、`nonBlockingDialogCount` 与 `windows[].blocking`，仅在存在阻塞模态弹窗或主窗口被禁用时置 `potentiallyBlocked=true`；`collect-verification.py` 兼容新旧监控样本并采用 fail-closed 原则，将非模态信息/介绍窗透明记录于 `nonBlockingDialogObservations` / `nonBlockingDialogs`，仅由阻塞模态弹窗阻断 `fullAcceptancePassed`。
  - **独立 STEP 复核脚本兼容 `cadquery-ocp` 8.x（`tests/occt_precision.py`、`tests/occt_freeform.py`）**：增加跨版本适配层，兼容 `TopoDS.Face`/`Edge` 去 `_s`、拓扑映射迁至 `OCP.collections`、`Bnd_Box.Get()` 未注册 `Bnd_Box::Limits` 回退 `CornerMin()`/`CornerMax()` 与 OCP 发行包版本自动识别，容差零放宽；在 `cadquery-ocp 8.0.1.1.0` 与 `cadquery-ocp-novtk 7.9.3.1.1` 上双版本全量通过（30 项可比 STEP 最大体积差 `0.000e+00 mm³`）。
  - **新增回归与实机验收**：补充离线单测（`tests/Offline` 42/42 PASS）与 Flow 原生专项实机脚本 `tests/flow_native.py`（COM `-Embedding` 防崩溃守卫 7/7 + 常规 SW 三项冷启动 16/16 PASS）；SW 2025 SP5（`33.5.0.53`）全量 14 套件（1231/1231，70/70 工具，11,070 次调用，`fullAcceptancePassed=true`）、`scripts/audit-release.py`（392/392，`passed=true`）、`tests/compatibility.py`（11/11）与 `tests/cli_e2e.py`（24/24）全部通过。
- **CLI + Skill 架构升级（`sw`）**：
  - 新增极速薄 CLI + 热命名管道守护进程（`src/SolidworksMcp/Cli/*`），提供 10 个一级命令组、三层渐进式 `--help` / `sw schema` / `sw search`、`sw batch` 声明式批处理（支持 `$stepId.field` / `$prev.field` 插值）、落盘 PNG 截图（零 Base64 污染），同时 100% 保留 70 项底层能力及 `sw mcp` / `sw call <sw_*>` 兼容入口。
  - 新增一键安装脚本 `scripts/install-cli.ps1`（编译部署独立运行体、生成原生 `sw.exe` 转发器并镜像同步全局 Skill），升级配套 Skill 至 `skills/solidworks/`，新增端到端验收套件 `tests/cli_e2e.py`。
  - 同步更新 `tests/mcp_client.py`、`deployment/probe.ps1`、`deployment/configure.ps1` 与 `scripts/client-config.ps1` 使用显式 `mcp` 启动参数，保持 MCP 协议回归与分发脚本兼容。
- **SOLIDWORKS 2025 / 2026 分版本支持与分析同步增强（PR #1）**：
  - 新增 `Compatibility/SwCompatibility.cs` 与 `SwProfile.cs`，按实际安装主版本分版本构建（33 -> 2025 基线，34 -> 2026 实验支持），校验 9 个 Interop 主版本、输出 `sw-target.json` 并在启动与连接时强制拦截跨版本混用；详见 [docs/compatibility.md](docs/compatibility.md)。
  - 明确区分 Flow / Plastics 内置工程估算与原生路径：`sw_flow` 新增 `native_read` / `native_sync` 受控参数读写与回读恢复，`sw_flow_run` 新增 `nativeExistingProject` 原生活动工程求解隔离；`sw_plastics` 新增 `prc_read` / `prc_sync` 工艺文件副本读写；`sw_sketch_entities` 新增 `inferRelations=false` 自动推理开关；收紧进程释放边界（仅尝试退出本会话启动的空闲 SW 实例）。
  - 新增 `tests/Offline`、`tests/compatibility.py`、`tests/native_prc.py`、`tests/release_pipeline.py` 与 `scripts/suites.json`。
- 工具规模由 44 个扩展至 **70 个**：
  - Simulation 有限元（4 -> 5）：在 `sw_simulation`、`sw_simulation_setup`、`sw_simulation_run`、`sw_simulation_results` 基础上新增 `sw_simulation_advanced`，支持跌落测试（`droptest`）、非线性（`nonlinear`）、线性动力学（`dynamic`）、疲劳（`fatigue`）、压力容器组合（`pressure_vessel`）、拓扑优化（`topology`）与设计参数优化（`optimization`）共 11 类算例。
  - Motion 机构与多体动力学（3）：新增 `sw_motion`、`sw_motion_setup`、`sw_motion_run`，接入 `SolidWorks.Interop.swmotionstudy` 与 `cmotionsw.dll`。
  - Utilities 与内置工艺几何检查（6）：新增 `sw_geometry_analysis`、`sw_thickness_analysis`、`sw_compare_documents`（接入 `SolidWorks.Interop.gtswutilities` 与 `brep_native` 回退）、`sw_draft_analysis`、`sw_hole_alignment`、`sw_curvature_check`。
  - DFM、脱模倒扣与对称性检查（3）：新增纯原生 B-rep + 双向 `RayIntersections` 工具 `sw_dfm_check`、`sw_undercut_check` 与 `sw_symmetry_check`（临时 `IBody2` 在 `finally` 释放且零污染）。
  - DimXpert 与 TolAnalyst 公差链（2）：新增 `sw_dimxpert` 与 `sw_tolanalyst`（接入 `SolidWorks.Interop.swdimxpert` 及 `tolanalyst_addin` / `tolerance_chain_native` 回退）。
  - Flow Simulation 流体传热 CFD（3）：新增 `sw_flow`、`sw_flow_setup`、`sw_flow_run`（晚绑定 COM `FloWorks`/`EFDApi` 隔离于 `[MethodImpl(MethodImplOptions.NoInlining)]` 及 `hydraulic_thermal_native` 回退，全 SI 输出）。
  - SOLIDWORKS Plastics 注塑仿真（1）：新增 `sw_plastics`，解析 `File.MAL` 聚合物库（精确 CGS→SI 换算），接入 `SimpoePlastics`/`SimpoeWrapper` 与 `cross_wlf_heleshaw_native` 回退。
  - Costing、Sustainability 与 Design Checker 双模升级（3）：`sw_costing`、`sw_sustainability`、`sw_design_checker` 新增末尾可选参数 `bool requireAddIn = false`，在原生插件/许可缺失时自动启用内置 `brep_costing`、`lca_native` 与 `native_standards` 计算引擎；传 `requireAddIn=true` 时仍严格报错拦截。
- 将 `cosworks`、`swmotionstudy`、`gtswutilities`、`sldcostingapi`、`sustainability`、`dsgnchk`、`swdimxpert` 七大官方分析插件纳入 `ApiCatalog` 与 `sw_api_search`/`sw_api_describe`/`sw_api_invoke`，SW 2025 SP5 下共覆盖 **694 接口 / 10,835 方法 / 4,481 属性 / 1,409 枚举**；所有可选 Interop 与晚绑定调用均通过 `NoInlining` 隔离验证。
- 新增 `tests/simulation.py`、`tests/analysis_plugins.py`、`tests/phase2_plugins.py` 实机测试套件（与 `tests/protocol.py` 在 SW 2025 SP5 上串行通过 154/154 检查），同步更新 `scripts/verify.ps1`、`scripts/collect-verification.py`、`docs/tools.md`、`docs/tool-schema.json` 与 `README.md`。
- 升级部署套件至 **`1.0.0-deploy.2`**：`deployment/export.ps1` 默认按当前 `artifacts/server/SolidworksMcp.dll` 哈希与 `expectedToolCount=70` 生成分发清单，保留 `-VerifyStage1Baseline` 用于第一阶段 266 文件基线复核；`deployment/probe.ps1` 动态读取清单 `expectedToolCount`。
- 新增根目录 MIT `LICENSE`。

## 1.0.0-deploy.1（部署层）

- 保留 1.0.0 服务 DLL、原源码、原脚本和验收产物，通过 266 文件哈希清单核对。
- 新增面向接收方 Agent 的独立部署文档，以及私有 .NET / 依赖目标机 .NET 两种目录分发方式。
- 新增环境与完整性检查、按目标电脑生成 stdio 配置、44 工具协议探测和只读 SW 会话连接。
- 部署层单独进行路径迁移、错误输入及模型冒烟验证，不把同机迁移等同于跨电脑或跨 SW 版本验收。

## 1.0.0

- 新增 `sw_session_status`，修复装配激活重建询问，等待期间可独立读取对话框。
- MCP 操作内临时关闭 SW 事件音效并恢复原偏好；成功与失败分支均实测，错误及精度检查保留。

- 新增 `sw_sketch_spline`，工具总数 44；校验三次非有理二维 B-spline 并独立读回形状。
- 全局样条导引实测；新增实际多项式 B-rep 体积积分，保留原容差和原始读数。
- `sw_sweep` 开放原生恒定扭转参数，并增加显式 `mode=polynomial` 受控矩形直轴扭转及源输入失效保护。
- 补齐九组件夹具的约束、微小干涉与重开验证，七个新零件/变体的十四份 STEP 独立复核。
- 十一套回归 1081/1081 项断言、10697 次调用全部通过；正式范围见使用准入文档。


## 0.6.0

- `sw_loft(mode=analytic)` 支持成对平移圆弧控制的矩形流道，以及四圆控制的闭合圆环；`sw_sweep(mode=analytic)` 支持圆截面、直轴与内侧圆弧母线。
- 显式使用关联草图、至面拉伸和完整旋转，返回真实算法和原生特征类型；默认 Blend/Sweep 不变。
- 从全部输入几何识别适用条件，持久化源引用；重建检查冗余导引、全部截面、辅助轮廓和终止引用，失效时拒绝保存。
- 修复同一原生基准面的不同 COM 包装导致引用比较误报：使用文档持久引用比较。
- 增加重开、输入不一致拒绝、两组整体尺寸及一组独立形状变体，并逐项独立 STEP 检验。体积、边界和包围盒容差不变。

## 0.5.0

- 工具增至 42 个：新增 `sw_curve_check`，在真实裁剪参数范围检查草图曲线到实体边/面的偏差。
- 增加 `sgATPIERCE` 穿透关系和放样 `guideInfluence`；扫描/放样创建后核对实际定义，不用请求数量代替读回。
- 新增双导引空心喷口、四导引冷却分流块、九组件定位夹具，以及微米级配合与实际干涉检查。
- 对圆弧导引放样、圆弧导引扫描和四圆导引闭合环补齐实测；超差按失败记录，保持原容差，未宣称所有新场景通过。
- 独立 STEP 校验保留保守包围盒，并在可证明的平面/圆柱边界条件下求更紧的界限；结果记录所用方法。
- 八套实机验收区分功能、体积和边界质量；任一精度失败时完整验收为 false，退出码为 2。

## 0.4.0

- 新增偏置基准面、二维线性阵列、圆周阵列、扫描和放样，专用 MCP 工具增至 41 个。
- 扫描保留分段解析面；放样新增显式 sectionwise 模式，全部截面参与参数关联，支持凸台及切除。
- 新增同轴圆锥/圆柱边界体积积分，依据实际 BRep 及朝向扣除内腔；原始读数仍可追踪。
- 修复点间竖直约束旧拼写被 SW 静默忽略，保留参数兼容。
- 增加 5 类零件、12 组件/22 配合歧管总成、10 µm 间隙及 5/50 µm 过盈、参数变化和关闭重开验收；独立复核全部新 STEP。
- 既有交叉孔原定容差与回归保留，覆盖结果见实机验证记录。

## 0.3.0

- 定位交叉孔偏差：原生交线采样符合圆柱方程，原始体积积分与 STEP 曲线拟合分别引入误差。
- 增加临时实体周期面逐级细分积分及精细 STEP 导出，保持源参数模型；无解析补偿或容差放宽。
- `sw_validate` 与 `sw_document_save` 增加默认开启的 `precise`，保留原始体积、收敛诊断和导出是否应用精度处理的字段。
- 增加三种孔径、参数恢复、源文件/特征/引用/活动文档保护回归，以及独立 STEP 体积与交线采样检查。
- 复验复杂阶梯轴、双支承装配、微米级干涉与全部 36 个工具；当前数值及原始证据见验证记录。

## 0.2.0

- 尺寸返回新增 `localName`，修复示例中首次保存导致旧尺寸全名失效、无法继续驱动参数的问题。

- 补齐原先未直接验证的 6 个工具，加入选择 mark、追加/清空选择、几何关系实效、257 项数组分页及文档生命周期实机测试。
- 装配增加实际约束状态、同心锁转、距离配合 `flip` 和干涉范围完整性反馈。
- 草图增加点间水平/垂直关系；复杂轴系示例在重建后通过持久引用重新获取配合面。
- 体积改用最高精度质量属性并标明数值估计性质。交叉孔严格体积验收仍失败，保留原定容差和实际偏差。
- 增加法兰轴承座、精密衬套、带键槽/交叉孔的阶梯轴、紧固件、双支承轴系及原生装配重开验证。
- 增加 Open CASCADE 独立 STEP 校验、独立理想几何对照、结果汇总和源码/二进制哈希。
- 验收退出码区分执行/功能失败与严格体积失败；机器可读报告不把精度未通过项计为成功。

具体数字和适用边界见 [实机验证记录](docs/verification.md)。

## 0.1.0

初始独立项目：36 个 MCP 工具、主 API 元数据发现、STA COM 调度、参数单位转换、基础零件/装配及特征验证。
