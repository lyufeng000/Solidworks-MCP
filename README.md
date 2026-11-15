# Solidworks MCP

让安装了 SOLIDWORKS 的 Windows 电脑上的 Agent，通过 MCP 精确创建、检查和修改模型。当前发布版为 **1.0.0**，已通过本机 SW 2025 SP5 下的十一套完整回归。新增样条导引工具、实际 B-rep 体积积分和显式受控扭转模式；在 [使用准入](docs/production-readiness.md) 限定的场景内可正式使用。

本项目提供 **48 个 MCP 工具**：常见建模及 Simulation 有限元分析动作采用专用工具；其他能力通过本机 API 元数据检索与 COM 调用入口访问。主 API 与 `SolidWorks.Interop.cosworks` 在本机 SW 2025 SP5 下共包含 **596 个接口、10,355 个方法、4,195 个属性、1,335 组枚举**。这些是元数据数量，包含旧版成员和原生成员，不能等同于实测能力数量。

运行仍使用本机已安装的 SOLIDWORKS、模板及许可证。本项目不修改 SW 安装文件，不复制建模内核，不预加载或常驻 SW；MCP 客户端按需启动服务，`sw_connect(launch=true)` 才允许启动 SW。

**分发与接收方 Agent**：先读 [AGENT_DEPLOYMENT.md](AGENT_DEPLOYMENT.md)。新增 `1.0.0-deploy.1` 部署层，可导出自带 .NET 的独立目录、检查完整性并按目标电脑生成配置。第一阶段建模 DLL、源码和验收证据保持原样；详见 [移植性](docs/portability.md) 和 [分发方操作](deployment/README.md)。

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

## 功能范围

| 类别 | 当前提供 |
|---|---|
| 文档 | 连接、新建、打开、激活、保存、导出、受控关闭 |
| 草图 | 直线、中心线、矩形、圆、圆弧、三次 B-spline、关系、驱动尺寸、完全定义辅助 |
| 特征 | 凸台/切除拉伸、旋转、圆角、倒角、二维线性/圆周特征阵列、扫描、显式受控扭转、整体/逐段放样、偏置基准面 |
| 几何 | 面/边/实体查询、面积、法向量、精确实体包围盒、体积 |
| 定位 | 会话对象句柄、持久引用、装配上下文实体转换 |
| 装配 | 插入组件、矩阵定位、基础配合、同心锁转、距离方向、全装配干涉 |
| 质量反馈 | 曲线到实体边/面的采样偏差、实际导引/截面数量与闭合标志、特征错误、草图/组件实际约束状态、尺寸读回、检测范围完整性、重建、模型图像 |
| 仿真分析 | 静应力、模态频率、屈曲、稳态/瞬态热算例创建、材料/载荷/约束配置、网格划分求解、极值/安全系数/支反力/模态结果读取及云图截图 |
| 扩展 | 主 API 与 Simulation（`SolidWorks.Interop.cosworks`）方法/属性、枚举、对象参数、SAFEARRAY、`DispatchWrapper[]`、out/ref 参数 |

曲面、钣金、方程、配置、工程图等可从 `sw_api_search` 查找主 API，并通过 `sw_api_describe` 与 `sw_api_invoke` 使用。当前尚未对这些领域做完整实机验收。`SolidWorks.Interop.cosworks` 已并入接口检索与 `sw_api_invoke` 支持，但其他第三方插件独立类型库、原生指针接口、COM 事件回调仍不在当前通用入口范围内。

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

脚本顺序执行十二套 MCP 验收，包括解析导引保存重开、源尺寸修改、失效输入拒绝及九组参数变体。加 `-PrecisionPython '绝对路径\python.exe'` 可用已安装精度验证依赖的独立 Python 环境复核 STEP。退出码 `0` 表示本次配置的验收通过，`1` 表示执行/功能失败，`2` 表示完整精度复核已经执行，但精度、工具覆盖或意外弹窗等发布条件未全部满足。未提供独立精度环境时，退出码 `0` 不代表完整发布准入；发布必须检查 `fullAcceptancePassed=true` 并通过审计。完整结果及复现方式见 [验证记录](docs/verification.md)。

**精度策略**：同轴圆锥体从实际 BRep 圆边界作有向积分；复杂交叉孔仍采用临时周期面细分。平滑多圆截面放样可能生成近似 B-spline，精确分段圆锥应显式选择 `mode=sectionwise`，两种模式的设计意图不同。

**交叉孔精度修复**：默认 `precise=true` 在临时实体副本上分割周期面，改善 SW 积分与 STEP 曲线拟合；原生参数模型保持。验收仍采用 `1e-4 mm³` 绝对体积容差。`precise=false` 可读取原始估计或原始导出；收敛诊断不代表任意形状的误差保证。48 个工具的直接调用覆盖不能代表所有参数组合或所有主 API 都已经验证。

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
