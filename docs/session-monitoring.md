# 弹窗与等待状态

`sw_session_status` 可在另一个建模请求尚未返回时调用。它绕过 COM STA 队列，只读取已连接 SW 进程和 Windows 窗口信息，不启动 SW、不点击按钮、不修改模型。

| 字段 | 含义 |
|---|---|
| `automationPaused` | 最近一次 COM 核验时，当前活动窗口是否位于任务外文档（仅暂停变更与激活，用户切回已授权文档后自动清除） |
| `documentOwnershipChecked` | 固定为 `false`，明确提示 `sw_session_status` 不扫描 COM 文档；实时文档归属请调用 `sw_documents` |
| `externalDocumentObserved` / `unexpectedDocuments` / `authorizedDocuments` | 本会话是否观测过任务外文档（为 `true` 时永不自动退出进程），以及最近一次核验记录的任务外与已授权文档摘要 |
| `pauseReason` / `lastSessionCheckUtc` | 最近一次暂停原因与 COM 会话核验时间（ISO-8601 UTC） |
| `processAlive` | 已连接的进程当前是否存在 |
| `comOperationRunning` / `operationElapsedMs` | 本服务是否正在执行 COM 操作，以及已用时间 |
| `potentiallyBlocked` | 检测到真正阻塞主窗口或所属窗口的模态弹窗（`blockedOwner=true`、无主对话窗伴随主窗口被禁用、或顶层带标题主窗口被禁用）；非模态信息/介绍窗不会触发此标记，不等同于进程崩溃 |
| `dialogCount` / `blockingDialogCount` / `nonBlockingDialogCount` | 可见对话窗总数，以及拆分的阻塞模态弹窗数与非阻塞非模态窗数（`dialogCount == blockingDialogCount + nonBlockingDialogCount`） |
| `isHung` | 窗口是否暂未响应消息循环（长时间重型计算或 FEA 求解期间可能短暂为 `true`，不等同于弹窗阻塞） |
| `windows` | 窗口句柄、标题、类别、启用状态、`dialog`、`blockedOwner`、`blocking` 标记和可读取的标准提示文字/按钮 |
| `allProcesses` | 本机所有运行中 SW 实例列表，含主窗口标题、前台标记、Z-order 及各实例弹窗计数 |
| `textTruncated` | 达到文字数量或读取时间预算 |

不读取编辑框或密码框。自定义绘制的提示可能无法提取。没有发现窗口也不能证明操作正常，例如进程挂起而未显示对话框。

验收客户端 `tests/mcp_client.py` 在调用等待三秒后开始独立查询，每三秒轮询一次，检测到阻塞弹窗（`potentiallyBlocked=true`）时输出 `modalDetected`，并把每次采样记录写入当前套件的 `session-monitor.json`。查询不延长原请求的绝对超时，也不发起第二次写操作。其他 MCP 客户端需自行采用同样的查询策略；服务本身不会未经请求持续监控桌面。

汇总脚本 `scripts/collect-verification.py` 按窗口阻塞证据对 `session-monitor.json` 分类：仅将真正阻塞主窗口或所属窗口的模态弹窗计入 `sessionObservation.unexpectedDialogObservations` 与 `dialogs` 并阻断 `fullAcceptancePassed`；非模态提示/介绍窗（例如首次调用 `sw_sustainability` 时短暂出现的 `blockedOwner=false` 且主窗口仍启用的介绍窗）透明记录于 `sessionObservation.nonBlockingDialogObservations` 与 `nonBlockingDialogs`，不触发发布审计误报。对缺少窗口清单或无法证明非阻塞的旧版 `potentiallyBlocked=true` 样本，脚本按 fail-closed 原则继续判为阻塞，避免漏报真实模态弹窗。

## 可见会话保护和恢复

自 2.2.5 起，所有 Agent 和子代理禁止使用隐藏实例和独立桌面。CLI、MCP、COM、脚本、宏和实机测试遵守同一规则。只允许当前用户交互式默认桌面 `WinSta0\Default` 上可见、不透明的主窗口。正常最小化本任务窗口不影响连接。不得通过隐藏工作文档、透明化、移出屏幕或切换桌面规避检查。

1. 先查 `sw doc status`。`allProcesses` 只表示进程存在，`documentOwnershipChecked=false` 表示尚未扫描 COM 文档。检测到进程但无法确认可用主窗口时不重复启动。没有进程时可用 `sw doc connect --launch true` 正常启动，服务仅等待本次启动的 PID。
2. 多个可用实例首次连接时，指定 `--process-id` 或 `--target-document`。指定 `--target-document` 时仅授权匹配的可见文档，不吞并同实例其他文档。已连接时默认保留当前进程；文件在其他实例打开时，核实归属后才可显式切换。
3. 收到 `SW_INTERACTIVE_SESSION_REQUIRED`，停止操作并核对桌面、窗口和文档。服务不会强制显示用户的窗口。`visible=false` 会在连接前被拒绝。
4. 同实例出现任务外文档后，服务立即解除自动退进程权限并按文档级边界处理：`sw doc list` 与对已授权文档（及其引用子模型）的无副作用只读查询继续放行；若当前活动窗口位于任务外文档，变更、重建、激活或截图操作返回 `SW_SESSION_PAUSED` 以避免抢占焦点，用户切回已授权文档后自动恢复，无需重复重连。禁止操作、保存或关闭未授权文档，装配体保存前亦会拦截与任务外文档共享的未保存修改零件；如需授权新目标文档，与用户确认后执行 `sw doc connect --process-id <原PID> --target-document <确认的文档路径或标题>`。

服务在连接及每个排队的 SOLIDWORKS 操作前检查主窗口和工作文档，在关闭与退出前再次核对。工作文档按[模型窗口](https://help.solidworks.com/2025/English/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.IFrame~ModelWindows.html)区分，不把装配体隐式加载的零件视为用户另开的文档。新建和打开前检查[文档可见性设置](https://help.solidworks.com/2013/English/Api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.ISldWorks~GetDocumentVisible.html)。保护按操作边界生效，无法强行中断已进入 SOLIDWORKS 的调用，亦不能识别同一窗口内所有人工操作。外部脚本须自行遵守规则。

## 装配体重建询问的修复

旧代码使用 `ActivateDoc3(name, false, 0, ...)`，其中 `0=swUserDecision`，会询问用户是否重建。现在显式采用 `swDontRebuildActiveDoc`，激活后返回 `needsRebuild`；实际更新由后续 `sw_validate` 完成。临时 STEP 导出恢复源文档也使用同一策略。不更改用户的全局偏好，也不隐藏重建失败。

真实对照复现了“装配体中的模型已经改变”的旧提示：COM 被阻塞时，独立查询在 3.031 秒检测到对话框，主窗口处于禁用状态；修复后的相同切换在 0.533 秒返回，没有询问，重建后仍完全约束。SW 在该次旧提示中显示自动解除倒计时，测试没有执行自动点击。

早期版本的装配切换曾触发重建询问。现在 [dialog_probe.py](../tests/dialog_probe.py) 只检验无提示激活和延后重建，不提供需要人工代操作的测试路径。

## Plastics 记录

`native-plastics` 检查插件加载、历史结果读取及未实现动作的拒绝行为。汇总器对 Plastics 使用常规阻塞判定，没有材料对话框或超时豁免。

## 处理规则

遇到阻塞时保留请求和进程记录，停止自动操作。RPC 断开时核对 `processAlive`，必要时用 `sw_connect` 重新连接。核对模型和文件后再决定下一步，避免重复写入。

API 依据：[ActivateDoc3](https://help.solidworks.com/2018/english/api/sldworksapi/solidworks.interop.sldworks~solidworks.interop.sldworks.isldworks~activatedoc3.html)、[重建枚举](https://help.solidworks.com/2024/English/api/swconst/SOLIDWORKS.Interop.swconst~SOLIDWORKS.Interop.swconst.swRebuildOnActivation_e.html)、[跨进程窗口文字](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-getwindowtexta)。

## 进程巡检和退出确认

从 2.2.6 起，`sw daemon orphans --pretty` 直接读取本用户的进程登记和操作系统进程信息。即使服务未运行或 COM 阻塞也能检查，无需启动 SOLIDWORKS。结果不授予进程控制权。

| 字段或状态 | 含义和处理 |
|---|---|
| `data.records[].record` | 记录 `taskId`、SOLIDWORKS 及其发起服务的 PID 和 UTC 启动时间、`source`（`daemon` 或 `mcp`）、`phase` 和最近更新时间。`sw_connect` 返回的 `launchTaskId` 可用于关联本次启动。 |
| `active` | 发起服务和目标进程身份均匹配，处于启动或连接阶段。进程存活不能证明 COM 可响应。 |
| `unconfirmed` | 启动、断连或退出尚未确认。`exitRequested` 可能仍停在原生调用，`exitPending` 表示退出未确认。先查看当前窗口和任务记录，不重复请求。 |
| `possibleOrphan` | 目标进程还在，发起服务已经退出或其 PID 已复用。用户或其他任务可能已接手，保留现场。 |
| `preserved` | 已主动保留进程，包括用户接手、仍有文档或无法确认独占。 |
| `exited`、`pidReused` | 原目标已经消失或 PID 已指向别的进程。服务下次启动清理对应的旧登记。 |
| `unknown`、`warnings` | 无法确认进程身份或读取记录。保留现场，检查权限和日志。 |
| `untrackedProcessIds` | 未匹配到登记的 SOLIDWORKS，包括旧版本、外部脚本及用户实例。一律不自动操作。 |

登记位于 `%LOCALAPPDATA%\SolidworksMcp\processes-v1`。CLI 守护进程和 MCP 服务启动时检查登记。`sw daemon status` 的 `startupProcessReviewCount`、`startupProcessWarningCount` 是启动时的快照。实时核对用 `sw daemon orphans`。旧登记不会恢复退出权限。若进程在启动后、完成登记前异常中断，存活的实例只能列为未登记。

独立任务务必在原会话显式释放最后一个文档。程序在卸载插件前后检查进程身份、可见窗口、文档、活动命令和其他 2.2.6 客户端的连接。守护进程或 MCP 正常退出时还要求自启动以来桌面没有新的输入，且没有其他 SOLIDWORKS 主进程。即使输入发生在别的应用中也可能取消自动退出。独立脚本和旧版客户端不能通过此机制完整识别，仍须串行工作。

发送 `ExitApp()` 前记录请求。原生调用返回后最多等待 25 秒确认原进程退出。此时限无法中断已阻塞的 COM 调用。超时后原服务存活期间继续观察原进程，退出后移除登记。若原服务中断，后续启动只做巡检。禁止按名称、父进程消失、无窗口或空文档单独判断并强杀进程。
