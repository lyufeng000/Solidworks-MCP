# 正式使用准入

版本 `2.2.7` 面向 **SOLIDWORKS 2026 / 91 项工具**。验收结论只适用于记录的构建和环境。请对照本版本的构建清单、实机汇总与发布审计记录。

当前分支可按[工程目标](engineering.md)检查局部尺寸、活动配置、孔边距、装配间隙和打印摆放。见[实机记录](verification.md)。通过固定夹具不等于完成整套制造验证。设备包络由用户给定，材料强度、工装、切片和实测配合另验。

2.2.7 将多文档可见会话保护升级为文档级安全边界并新增多文档协同专项回归。请单独核对该构建的检查记录，[2.2.4 验收记录](https://github.com/lyufeng000/Solidworks-MCP/releases/tag/v2.2.4)仅适用于旧版。当前[实验性清单](tools.md#实验性功能)仅用于提示范围。发布审计仍要求同一构建的完整证据，实验性标记不豁免任何检查。

## 历史归档 · 第一阶段

**1.0.0 在本文限定范围内通过正式使用准入。** 判定来自同一发布二进制的十一套实机回归、独立 STEP 复核和发布审计，不以接口数量推断功能已验证。

| 范围 | 准入状态 |
|---|---|
| 本机 Windows x64 / SW 2025 SP5 | 已验证 |
| 文档、精确草图、基础实体加工、已列明阵列及扫描/放样组合 | 已验证，详情见测试清单 |
| 零件、复杂静态装配、持久引用、约束读回、完整干涉检测 | 已验证 |
| 三次二维样条及本文四导引几何族 | 已验证；不是任意 NURBS 组合保证 |
| 矩形截面、垂直直线路径的 ±360° 受控扭转 | 使用显式 `polynomial` 模式；实际 BaseBody |
| 原生恒定扭转的严格局部转角精度 | 未达标，有失败对照；不得作为同等精度替代 |
| 任意曲线路径/任意截面扭转、有理或周期样条、Simulation、钣金与完整工程图流程 | 尚未完整验收 |
| 其他 SW 版本、模板和插件组合 | 需要在目标电脑复验 |

每次交付仍须核对设计尺寸、草图及装配自由度、实体数量、体积、边界、干涉和保存重开。数值阈值保持 [验证记录](verification.md) 中的原值。默认原生模式不是任意几何的精度承诺。

受控扭转保留源输入但不是自动重建的原生 Sweep；源参数变更后必须重新生成新零件。MCP 的一致性检查会拒绝保存失效结果；独立 SW UI 不执行这项自定义检查。只接受原生特征自动编辑的工作流应排除此模式。

## 在安装 SW 的电脑上接入

接收分发目录后按 [Agent 部署说明](../AGENT_DEPLOYMENT.md) 执行自检、协议探测和配置生成；私有运行时目录不需要另装 .NET，也不需要 Python 或 SDK。源码开发仍可使用 `scripts/build.ps1` 和 `scripts/client-config.ps1`；构建会替换 `artifacts/server`，不用于保持第一阶段基线的分发流程。连接后先调用 `sw_capabilities`、`sw_connect`、`sw_documents`。Python 和 OCP 仅供验收。

核对构建清单后指定尚不存在的绝对目录。`verify.ps1` 会依次执行静态审计、门禁反例、离线与协议测试。全部实机检查通过后会自动调用带结果的发布审计。完整验收要求当前用户默认桌面上可见、不透明且测试独占的 SOLIDWORKS 实例、有效的横向 A3 工程图模板、具备 OCP 的 Python 环境和相关插件许可。

```powershell
.\scripts\verify.ps1 -OutputDirectory $newDirectory -NativeDrawingTemplate $drawingTemplate -PrecisionPython $occtPython
if ($LASTEXITCODE -ne 0) { throw "验收未通过，请保留 $newDirectory" }
```

- 基础模式报告 `basicPassed`。缺少模板或 OCP 环境时只执行已配置部分，`fullAcceptancePassed` 固定为 `false`。
- `actionCoverage` 记录受限工具的成功动作与已验证拒绝的未实现动作。缺少拒绝记录、返回成功或出现副作用声明时，验收失败。完整模式要求 14 套常规测试、14 个原生专项、91 项工具直接成功调用、会话采样、两套 OCCT 结果和两项 CLI 检查。`summary.json` 列出失败与跳过项。审计从原始记录复算，并将源码、构建输入、产物和结果绑定。
- 无 Document Manager 许可时只能验证缺许可诊断。`pluginCoverage.documentManager=not_tested_missing_license` 表示离线读写未测。
- 完整模式要求 `fullAcceptancePassed=true` 和带结果审计 `passed=true`。发布还要确认版本、干净提交、分发文件与实际验收产物匹配。修改输入或重新生成二进制后，重新构建和验收。

MCP 操作期间临时关闭事件音效，正常退出后恢复原偏好。明确的激活参数可避免已知的重建询问。其他弹窗仅由状态工具观测，不会自动确认。参见 [声音](event-sounds.md) 和 [弹窗](session-monitoring.md)。

验收按程序接口、文件和独立计算结果判定，不等待鼠标、键盘或人工代操作。验收期间如需在套件间安全停止，可在本次结果目录创建 `stop-requested` 文件。当前套件完成清理后停止，此轮不能计为完整通过。
