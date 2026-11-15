# 工具发现、底层 API 与恢复

本文针对 Solidworks MCP 1.0.0。实际可用工具与输入由当前连接的 `tools/list` / 宿主工具发现返回；示例 JSON 的 `tool` 是工具标识，不是可直接发送的完整 JSON-RPC 请求。执行时使用宿主实际工具名和返回句柄。

## 发现与选择

| 动作 | 优先工具 |
|---|---|
| 环境和文档 | `sw_capabilities`、`sw_connect`（多实例自动跳过空图 / `processId` / `targetDocument` / `closeEmptyInstances`）、`sw_documents`（含 `activeSketch` / `selectionCount`）、`sw_document_open` / `new` / `activate` |
| 当前模型与拓扑 | `sw_features`、`sw_geometry`、`sw_select(readOnly=true)`（读取用户鼠标选中实体）、`sw_reference_create` / `resolve` |
| 草图与特征 | 对应 `sw_sketch_*`、尺寸、拉伸/旋转、阵列、扫描/放样工具 |
| 装配 | `sw_components`、`sw_component_entity`、配合、变换和干涉工具 |
| 验证与交付 | `sw_validate`、`sw_curve_check`、`sw_document_save`、`sw_view_capture` |
| 工具未封装的主 API | `sw_api_search` → `sw_api_describe` → `sw_api_invoke` |
| 大数组、选择与等待状态 | `sw_array_read`、`sw_select`、`sw_session_status` |

工具成功返回 `{"ok":true,"data":...}`；失败的 MCP 结果含 `isError=true`，结构化正文含错误、类型、HRESULT 和恢复提示。通用 API 的 `ok=true` 只证明调用完成，其 `value`、布尔返回和 `outParameters` 仍需按原生语义判断。

## 底层调用

先查本机签名和枚举，不臆造参数名、API 单位或选择 mark。只引用本机主 API 支持的能力；Simulation 等插件的独立类型库、原生指针和事件接口不由当前通用入口完整覆盖。

```json
{"tool":"sw_api_describe","arguments":{"type":"IModelDoc2","member":"Extension"}}
```

```json
{"tool":"sw_api_invoke","arguments":{"handle":"<part>","interfaceName":"IModelDoc2","member":"Extension","operation":"get","arguments":{}}}
```

返回 Extension 句柄后，先查 `IModelDocExtension.GetMassProperties2` 签名，再调用：

```json
{"tool":"sw_api_invoke","arguments":{"handle":"<extension>","interfaceName":"IModelDocExtension","member":"GetMassProperties2","operation":"call","expectedDocument":"<part>","arguments":{"Accuracy":1,"UseSelected":false}}}
```

读回 `outParameters.Status` 并按该 API 解释原生 SI 数组；这个例子不代替精度验收。对象参数用 `{"$ref":"真实对象句柄"}`，类型数组可用 `{"$array":"Double","items":[...]}`；COM 数组需要与实际接口匹配的类型，例如已支持的 `Dispatch`，不能无差别强制转换。

`operation=call/set` 必须带明确 `expectedDocument`；无文档应用对象使用 `"session"`，不伪造文档。枚举参数可用 `{"$enum":"swEndConditions_e.swEndCondBlind"}`，枚举名称先查本机元数据。API 对首选项的显式写入应记录原值并在结束时恢复，不能为建模改掉用户长期设置。

普通句柄只在当前服务和对应对象存活期间有效。关闭文档或服务重启后重新获取；跨会话用文件路径加持久引用，仍检查解析错误。首次保存或另存可能改变尺寸全名，不能把旧名称套到另一文档。

## 等待、弹窗与声音

建模请求等待超过约三秒，若宿主支持并发协议请求，可独立查询 `sw_session_status`，之后每三秒再查。它绕过 COM 队列，只读进程和窗口，不执行建模；这不是对并发写操作的授权。宿主不支持并行查询时，使用可用的只读 UI/进程观察，或在可查询时读取状态。

核对 `processAlive`、`comOperationRunning`、`operationElapsedMs`、`potentiallyBlocked` 和窗口内容；多 SW 进程共存时通过 `allProcesses` 核对哪个实例为主窗口或前台窗口，必要时用 `sw_connect` 按 `processId`/`targetDocument` 切换，或传 `closeEmptyInstances=true` 退出阻塞/多余的无文档空进程。检测到窗口后按实际提示与已有授权处理；未知窗口不自动点“是”。自绘正文可能读不到，没有检测到弹窗也不能证明进程正常。

普通 MCP 建模操作临时关闭 SW 事件声音并恢复原值；不能用“没有声音”判断成功。连接启动、外部插件和显式偏好写入有各自行为，错误仍以结构化返回与模型状态为准。

## 恢复决策

| 现象 | 先做什么 | 接下来的判断 |
|---|---|---|
| 尺寸或特征调用失败 | 读特征树、尺寸、活动草图和错误 | 区分已部分创建与完全未执行，针对实际状态修正 |
| 文档未激活 | `sw_documents` 确认目标后显式激活 | 若 `needsRebuild=true`，执行 `sw_validate` 后再测几何 |
| 面/边句柄失效 | 恢复持久引用或重新查询几何 | 有歧义时进一步测量，不猜索引 |
| COM 忙或超时 | 查询会话/窗口和当前文档 | 原操作可能继续，禁止直接重复同一个写请求 |
| RPC 断开/进程消失 | 核对进程是否仍存在 | 必要时重新连接；重新发现文档与输出文件，不重用旧句柄 |
| 保存拒绝输入契约 | 看 `analyticGuided` / `polynomialTwist` 及源输入 | 修复一致性或重新生成，不删除自定义属性绕过 |
| `complete=false` 的零干涉 | 查未解析/抑制组件 | 按任务解析后重测，暂不作完整无干涉结论 |

服务对尚未开始的请求可以取消；同步 COM 调用开始后无法安全强制撤销。多步建模也不是事务。保留已完成步骤与用户文档，不自动 kill SW、批量关闭文档或重建整个模型来掩盖局部错误。
