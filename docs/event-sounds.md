# MCP 调用期间的事件声音

本机实测确认：正常重建和文件打开也会进入 SW 的事件音效路径，不能仅凭听到声音判断建模失败。重建询问弹窗是另一项已修复的问题，见 [弹窗检测](session-monitoring.md)。

## 运行时证据

使用 REA 6.9.0 的 Frida 附加观测，在既有 `SLDWORKS.exe`（PID 29184）中记录 `PlaySoundW/A`、`sndPlaySoundW/A`、`MessageBeep` 和 `MessageBoxW/A`。脚本只记录调用、参数和调用栈，不修改参数或返回值；每次有界观察结束后撤除。

| 观察 | 实际记录 |
|---|---|
| 原事件声音设置开启，30 秒 | 8 次 `SLDWORKS_RebuildComplete`、1 次 `SLDWORKS_FileOpen` 的 `PlaySoundW` 调用；无 `MessageBeep` |
| 临时关闭 SW 事件声音，30 秒 | 上述被观察接口调用 0 次 |
| 新版操作级声音作用域，45 秒 | 上述接口调用 0 次；18 项建模、错误分支和设置恢复检查全部通过 |

原调用栈分别经过 `sldprtu.dll` / `slduiu.dll` 的重建路径及 `sldappu.dll` 的文件打开路径。发声 API 被调用不等于已证明扬声器实际输出了音频；某个声音别名也可能没有绑定声音文件。结果只覆盖这些接口和观察窗口，不能排除其他插件的音频通道。

证据文件：

- 基线运行时记录（历史归档 `../artifacts/validation/event-audio/baseline-runtime.json`）：`ev_d7d58c2409353a609b9555ceee88a62e4672492de3304af89c60ef400c5b4e77`。
- 关闭事件声音的对照（历史归档 `../artifacts/validation/event-audio/disabled-runtime.json`）：`ev_ed3ff2b905137e0e49fe6ca85628c13a77977338c4f3ae2538a6609ce53e379a`。
- 新版作用域运行时记录（历史归档 `../artifacts/validation/event-audio/scoped-runtime.json`）：`ev_3f48da37014206ed994a59f75e046ef985a367f48b55223491affc259bab2d72`。
- 新版实测请求和断言（历史归档 `../artifacts/validation/event-audio/scoped-test/result.json`）、观测脚本（历史归档 `../artifacts/validation/event-audio/observer.js`）。

三份记录均未截断，未报告观测错误或清理错误。REA 未提供该次运行的二进制摘要与 OS/架构身份，应保留此工具限制；测试结果另保存实际 MCP DLL SHA-256。

## 实现与边界

`QuietEvents.cs` 在串行 COM 操作内部读取 `swEnableSoundsForSolidWorksEvents`。原值开启时临时关闭、读回确认，再执行操作；操作成功或抛出异常后都恢复原值并读回。原值关闭时保持关闭。不改变 Windows 总音量或系统声音方案。

专用建模、验证、干涉和文档操作，以及通用 API 的 `call/set` 使用此作用域。显式 `GetUserPreferenceToggle` / `SetUserPreferenceToggle` 除外，避免覆盖用户对偏好的直接读写。连接/启动 SW 本身和外部插件不在此作用域内。`sw_session_status.eventSoundScopeActive` 可以读到当前服务是否正处于临时关闭的作用域。

声音控制不改变建模返回值，也不跳过特征错误、约束、体积或干涉检查。恢复偏好失败会返回明确错误，不把已完成的操作当成可以安全重试；SW 或 MCP 进程被强行终止时，需核对该偏好是否恢复。

本轮旧版长回归为避免持续打扰，曾临时关闭事件声音；切换到新版前已恢复原值 `true`。新版验证是在原值开启的情况下执行，证明每次操作自身的作用域生效。

复验入口：[quiet_events.py](../tests/quiet_events.py)，已纳入 `scripts/verify.ps1`。它覆盖成功、保存重开、故意返回错误、原值关闭，以及通用 API 重建后的偏好恢复。

官方说明：[SW 事件声音及其 API 设置](https://help.solidworks.com/2024/english/api/swconst/SO_General.htm)、[事件音效的含义](https://help.solidworks.com/2023/English/SolidWorks/sldworks/HIDD_OPTIONS_SYSTEM_GENERAL.htm?id=8ecc1f4a83e14f38846ab03e98129c57)。
