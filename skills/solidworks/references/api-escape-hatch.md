# 选择集、持久引用、底层 API 逃生舱与故障恢复

先用 `sw doc capabilities` 查看实际加载的 Interop 和只读类型库，再用 `sw doc addins` 查本机注册项。命令数量、接口数量和实测功能数量分别统计。

- 用 `sw select api-search --library SWRoutingLib --query IRouteManager` 限定库名。`sw select api-search --library camworks --query "ICWApp5 GetVersion"` 可查原生签名。`metadataOnly=true` 的类型库不支持直接调用。
- 若 `complete=false`，保留并检查 `errors`。在部分 MSFT 类型库中，缺失的基接口会使系统无法读取整个接口。对支持的记录，`localDeclarations` 列出通过成员编号和名称校验的本地声明。检索结果中的 `declaredOnly=true` 不含继承成员，`signatureKind=vtable` 保留 HRESULT 和输出参数，外部类型引用显示为 `库名#IID`。例如用 Visualize 的 CATCloudEditorIDLItfTypeLib 库名检索 `CldImportOperator SetAxisSystem`。勿据此推断插件已安装完整或可调用。
- 连接 SW 后，用 `sw doc addins --action bind --plugin <CLSID>` 绑定清单中的已加载插件。读取 `handle.ref`，核对接口和签名。此操作不会加载插件。`sw doc addins --action cam` 可读取已加载的 CAM 2026 版本。
- 操作自定义属性时，从 `IModelDoc2.Extension` 获取 `IModelDocExtension.CustomPropertyManager`，文档级 `ConfigName` 传空串。用 `ICustomPropertyManager.Add3` 写入并用 `Get6` 的 `outParameters.ResolvedValOut` 读回。

禁止通过底层 API 隐藏窗口、设置文档不可见、移动主窗口或直接打开、新建和激活文档。此类调用会返回 `API_MEMBER_BLOCKED`。使用 `sw doc open`、`sw doc new`、`sw doc activate`，不要调用外部脚本绕过保护。

## 1. 选择集与持久引用

| 命令 | 典型用途 |
|---|---|
| `sw select select`（快捷：`sw select`） | `--read-only true` 只读获取用户在 SW 中鼠标选中的面/边/特征/尺寸句柄及点击坐标（人机协同绝不清空选择）；或设置/追加选择集与 `--mark` |
| `sw select ref-create` | 将会话内对象句柄编码为跨会话持久引用 Base64（SOLIDWORKS Persistent ID） |
| `sw select ref-resolve` | 将持久引用 Base64 还原为当前文档内的 COM 对象句柄 |
| `sw select array-read` | 分页读取底层 API 返回超过 200 项的数组句柄（`offset` / `limit`） |

> **句柄生命周期**：普通句柄（如 `sw:2`）仅在当前 Daemon 进程和目标对象存活期间有效。文档关闭或 Daemon 重启后必须重新获取；跨会话定位请结合**绝对文件路径 + 持久引用 Base64**，并始终检查解析结果。

## 2. 底层 COM API 三步调用法（严禁盲猜）

先用 `api-search` 和 `api-describe` 只读查阅 Interop 签名及枚举。`sw select api-invoke`（`sw_api_invoke`）仅支持受限的 COM 方法和属性。检索到成员不代表允许调用。

禁止模拟鼠标或键盘、操纵界面控件、使用 `JournalManager` 或运行宏。收到 `API_MEMBER_BLOCKED` 时停止调用该成员。专用工具返回 `FEATURE_NOT_IMPLEMENTED` 时，查看 `sw doc capabilities` 的 `data.actionSupport`，报告未实现的动作。不得通过底层调用或人工代操作补齐。

```powershell
# 第 1 步：检索接口或成员
sw select api-search --query "IModelDocExtension GetMassProperties2"

# 第 2 步：读取准确签名、参数类型、out/ref 标记与官方文档链接
sw select api-describe --type IModelDoc2 --member Extension
sw select api-describe --type IModelDocExtension --member GetMassProperties2

# 第 3 步：执行属性读取（operation=get）或方法调用（operation=call）
sw select api-invoke --json '{
  "handle": "<partHandle>",
  "interfaceName": "IModelDoc2",
  "member": "Extension",
  "operation": "get",
  "arguments": {}
}'

sw select api-invoke --json '{
  "handle": "<extensionHandle>",
  "interfaceName": "IModelDocExtension",
  "member": "GetMassProperties2",
  "operation": "call",
  "expectedDocument": "<partHandle>",
  "arguments": { "Accuracy": 1, "UseSelected": false }
}'
```

### 底层调用硬规则与单位换算陷阱
1. **按成员核实单位**。常规几何 API 通常用 m、rad、kg、m³，逐成员对照签名和接口说明。枚举、无量纲比例、文档显示单位及插件专用字段分别处理。不要把高层参数或文档单位直接套入底层接口。
2. **特殊值语法**：
   - 对象句柄参数：`{"$ref": "<handle>"}`
   - 强类型 COM 数组：`{"$array": "Double", "items": [0.0, 0.0, 0.05]}`（数组元素类型须与接口匹配，如 `Dispatch`、`Double`、`Int32`）
   - 枚举值：`{"$enum": "swEndConditions_e.swEndCondBlind"}`（先用 `api-describe` 核实枚举全名）
3. **核对目标文档**。`operation=call` 和 `operation=set` 均须传 `expectedDocument`，即使方法只读取数据。文档对象使用所属文档句柄，无文档的应用级对象使用 `"session"`。
4. **返回值判读**：`ok: true` 只表示 COM 调用成功返回，必须进一步检查 `value`、布尔返回值以及 `outParameters`（如 `outParameters.Status`）。
5. **首选项写入后必须还原**：通过原生 API 修改 SW 全局首选项（如 STEP AP 版本、STL 分辨率等）前先读取原值，操作结束后**必须恢复原值**，避免污染用户长期环境。

### 已覆盖的 Interop 元数据域
`sldworks` / `swconst`（主建模与工程图）、`cosworks`（Simulation）、`swmotionstudy`（Motion）、`gtswutilities`（Utilities）、`sldcostingapi`（Costing）、`sustainability`（Sustainability）、`dsgnchk`（Design Checker）、`swdimxpert`（DimXpert）。其余第三方插件独立类型库、原生指针接口与 COM 事件回调不在通用入口范围内。

## 3. 弹窗监控、进程状态与故障恢复

- **无阻塞状态探针**：当操作耗时偏长怀疑出现 SOLIDWORKS 模态弹窗时，可独立执行 `sw doc status`（绕过 COM 队列，只读检查 `processAlive`、`comOperationRunning`、`operationElapsedMs`、`potentiallyBlocked`、`blockingDialogCount` / `nonBlockingDialogCount`、窗口正文、`documentOwnershipChecked=false`、最近一次会话核验摘要与 `allProcesses` 全实例列表；非模态信息/介绍窗计入 `nonBlockingDialogCount` 且不误报 `potentiallyBlocked`）。实时文档归属与焦点状态直接通过 `sw doc list` 核对。
- **多实例处理**：多 SW 进程共存时通过 `allProcesses` 识别活动实例，用 `sw doc connect` 按 `--process-id` / `--target-document` 切换或增量授权目标文档；旧参数 `--close-empty-instances true` 仅返回保留提示，不再关闭其他空白实例。检测到未知弹窗切勿自动点“是”。
- **事件声音**：建模操作会自动临时静音 SW 事件提示音并恢复原值，不能靠有无提示音判断成败。

### 常见故障恢复决策表

| 现象 | 第一步先做什么 | 下一步判断与处理 |
|---|---|---|
| 退出码 `2`（参数错误） | 跑 `sw <group> <action> --help` / `sw schema` | 按真实 kebab-case flag 名与类型修正，不臆造参数 |
| 退出码 `3`（Daemon/连接错误） | 跑 `sw daemon status` 与 `sw doc status` | 必要时 `sw daemon restart` 并重新 `sw doc connect` |
| `SW_SESSION_PAUSED` | 跑 `sw doc list` 核对活动窗口与 `authorized`/`external` | 只读查询已授权文档可直接执行；若焦点在任务外文档，切回已授权文档即可继续变更，或显式 `connect --target-document` 授权新目标，不盲目重放写操作 |
| 尺寸/特征/批处理中途报错 | 查 `sw feature list`、`sw doc list` 与 `results` | 区分已部分建成与未执行步骤，**禁止原样盲目重发** |
| 文档未激活或 `needsRebuild=true` | `sw doc activate` → `sw view validate` | 重建后再测几何或读尺寸，不直接信过期数据 |
| 面/边句柄失效 | `sw select ref-resolve` 或重新 `sw view geometry` | 多候选有歧义时核对法向/坐标/尺寸，不猜索引 |
| COM 忙或超时 | 查 `sw doc status` 确认是否被弹窗阻塞 | 原操作可能仍在执行，严禁并发重发同一写操作 |
| 保存拒绝输入契约 | 查 `analyticGuided` / `polynomialTwist` 诊断 | 恢复源输入一致性或重新生成，**禁删自定义属性绕过** |
| `complete=false` 的零干涉 | 查 `unresolvedComponents` / `suppressedComponents` | 解析相关组件后重测，未完整解析不得宣布零干涉 |
| 旧版习惯迁移 | `sw search <keyword>` 或 `sw call <legacy_sw_name>` | 优先用新分组命令，`sw call` 仅作应急兼容直通 |

> 多步建模不是事务，同步 COM 调用一旦发出不可强制回滚。出错时保留已完成有效步骤与用户原有文档，绝不强杀用户正在使用的 `SLDWORKS.exe` 进程。
