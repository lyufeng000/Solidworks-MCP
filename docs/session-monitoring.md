# 弹窗与等待状态

`sw_session_status` 可在另一个建模请求尚未返回时调用。它绕过 COM STA 队列，只读取已连接 SW 进程和 Windows 窗口信息，不启动 SW、不点击按钮、不修改模型。

| 字段 | 含义 |
|---|---|
| `processAlive` | 已连接的进程当前是否存在 |
| `comOperationRunning` / `operationElapsedMs` | 本服务是否正在执行 COM 操作，以及已用时间 |
| `potentiallyBlocked` | 检测到真正阻塞主窗口或所属窗口的模态弹窗（`blockedOwner=true`、无主对话窗伴随主窗口被禁用、或顶层带标题主窗口被禁用）；非模态信息/介绍窗不会触发此标记，不等同于进程崩溃 |
| `dialogCount` / `blockingDialogCount` / `nonBlockingDialogCount` | 可见对话窗总数，以及拆分的阻塞模态弹窗数与非阻塞非模态窗数（`dialogCount == blockingDialogCount + nonBlockingDialogCount`） |
| `isHung` | 窗口是否暂未响应消息循环（长时间重型计算或 FEA 求解期间可能短暂为 `true`，不等同于弹窗阻塞） |
| `windows` | 窗口句柄、标题、类别、启用状态、`dialog`、`blockedOwner`、`blocking` 标记和可读取的标准提示文字/按钮 |
| `allProcesses` | 本机所有运行中 SW 实例列表，含主窗口标题、前台标记、Z-order 及各实例弹窗计数 |
| `textTruncated` | 达到文字数量或读取时间预算 |

不读取编辑框或密码框。自定义绘制的提示正文可能无法提取；Agent 应用 UI 工具确认实际内容。没有发现窗口也不能证明操作一定正常，例如进程挂起而未显示对话框。

验收客户端 `tests/mcp_client.py` 在调用等待三秒后开始独立查询，每三秒轮询一次，检测到阻塞弹窗（`potentiallyBlocked=true`）时输出 `modalDetected`，并把每次采样记录写入当前套件的 `session-monitor.json`。查询不延长原请求的绝对超时，也不发起第二次写操作。其他 MCP 客户端需自行采用同样的查询策略；服务本身不会未经请求持续监控桌面。

汇总脚本 `scripts/collect-verification.py` 按窗口阻塞证据对 `session-monitor.json` 分类：仅将真正阻塞主窗口或所属窗口的模态弹窗计入 `sessionObservation.unexpectedDialogObservations` 与 `dialogs` 并阻断 `fullAcceptancePassed`；非模态提示/介绍窗（例如首次调用 `sw_sustainability` 时短暂出现的 `blockedOwner=false` 且主窗口仍启用的介绍窗）透明记录于 `sessionObservation.nonBlockingDialogObservations` 与 `nonBlockingDialogs`，不触发发布审计误报。对缺少窗口清单或无法证明非阻塞的旧版 `potentiallyBlocked=true` 样本，脚本按 fail-closed 原则继续判为阻塞，避免漏报真实模态弹窗。

## 装配体重建询问的修复

旧代码使用 `ActivateDoc3(name, false, 0, ...)`，其中 `0=swUserDecision`，会询问用户是否重建。现在显式采用 `swDontRebuildActiveDoc`，激活后返回 `needsRebuild`；实际更新由后续 `sw_validate` 完成。临时 STEP 导出恢复源文档也使用同一策略。不更改用户的全局偏好，也不隐藏重建失败。

真实对照复现了“装配体中的模型已经改变”的旧提示：COM 被阻塞时，独立查询在 3.031 秒检测到对话框，主窗口处于禁用状态；修复后的相同切换在 0.533 秒返回，没有询问，重建后仍完全约束。SW 在该次旧提示中显示自动解除倒计时，测试没有执行自动点击。

证据：原始请求与断言（历史归档 `../artifacts/validation/dialog-activation-01/result.json`）、等待期间的查询记录（历史归档 `../artifacts/validation/dialog-activation-01/session-monitor.json`）。可选复现脚本为 [dialog_probe.py](../tests/dialog_probe.py)，默认只验证无提示策略，只有明确提供 `--probe-legacy-prompt` 才触发旧提示。不要在无人值守的常规验收中启用该选项。

## Plastics 材料库等待

`native-plastics` 会保留 `isHung`、窗口清单和请求编号。加载聚合物数据库时，Windows 可能短暂报告主窗口无响应。只有同一进程、同一请求在实测的 `waitStartMs` 与 `readyMs` 之间出现该标记，且主窗口禁用、没有可操作的对话框、材料库在 20 秒内就绪，才会进一步核对恢复状态。程序须先识别材料窗口、完成材料选择、记录主窗口恢复时间，再由独立状态查询确认没有阻塞。对应样本计入 `sessionObservation.plasticsPolymerBusySamples`。

窗口计数只排除已确认无标题、无内容、启用且没有阻塞标记的 `swBalloonTip` 和 `Internet Explorer_Hidden` 辅助窗口。未知窗口、材料库等待期间出现的未确认弹窗、超时或缺少恢复记录都会阻止验收通过。

## 处理规则

看到弹窗时，先用 UI 读取提示，再处理已获授权且含义明确的操作。未知弹窗保持现场，不自动选择“是”。RPC 断开时核对 `processAlive`，必要时调用 `sw_connect` 重新连接；原请求可能已有部分副作用，应核对模型和文件后再决定下一步。

API 依据：[ActivateDoc3](https://help.solidworks.com/2018/english/api/sldworksapi/solidworks.interop.sldworks~solidworks.interop.sldworks.isldworks~activatedoc3.html)、[重建枚举](https://help.solidworks.com/2024/English/api/swconst/SOLIDWORKS.Interop.swconst~SOLIDWORKS.Interop.swconst.swRebuildOnActivation_e.html)、[跨进程窗口文字](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-getwindowtexta)。
