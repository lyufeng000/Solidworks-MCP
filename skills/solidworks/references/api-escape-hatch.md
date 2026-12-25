# 选择集、持久引用、底层 API 逃生舱与故障恢复

当 70 个高层封装命令未直接覆盖特定能力（如曲面、钣金、方程、配置、工程图、自定义属性或特定插件属性）时，通过 `sw select` 分组直达本机已加载的 **694 个 SOLIDWORKS Interop 接口、10,835 个方法、4,481 个属性与 1,409 组枚举**。

## 1. 选择集与持久引用

| 命令 | 典型用途 |
|---|---|
| `sw select select`（快捷：`sw select`） | `--read-only true` 只读获取用户在 SW 中鼠标选中的面/边/特征/尺寸句柄及点击坐标（人机协同绝不清空选择）；或设置/追加选择集与 `--mark` |
| `sw select ref-create` | 将会话内对象句柄编码为跨会话持久引用 Base64（SOLIDWORKS Persistent ID） |
| `sw select ref-resolve` | 将持久引用 Base64 还原为当前文档内的 COM 对象句柄 |
| `sw select array-read` | 分页读取底层 API 返回超过 200 项的数组句柄（`offset` / `limit`） |

> **句柄生命周期**：普通句柄（如 `sw:2`）仅在当前 Daemon 进程和目标对象存活期间有效。文档关闭或 Daemon 重启后必须重新获取；跨会话定位请结合**绝对文件路径 + 持久引用 Base64**，并始终检查解析结果。

## 2. 底层 COM API 三步调用法（严禁盲猜）

始终遵循 **`api-search` → `api-describe` → `api-invoke`** 顺序，先查本机真实签名与枚举，再发起调用。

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
1. **SI 单位铁律**：`sw select api-invoke` 底层直通 SOLIDWORKS COM API，长度一律为 **米（`m`）**、角度一律为 **弧度（`rad`）**、质量一律为 **千克（`kg`）**、体积为 **`m³`**。切勿把 `mm` / `deg` 直接传入原生 API！
2. **特殊值语法**：
   - 对象句柄参数：`{"$ref": "<handle>"}`
   - 强类型 COM 数组：`{"$array": "Double", "items": [0.0, 0.0, 0.05]}`（数组元素类型须与接口匹配，如 `Dispatch`、`Double`、`Int32`）
   - 枚举值：`{"$enum": "swEndConditions_e.swEndCondBlind"}`（先用 `api-describe` 核实枚举全名）
3. **`expectedDocument` 必填保护**：凡 `operation=call` 或 `set` 写操作必须传明确的 `expectedDocument`；无文档的应用级对象传 `"session"`，禁止伪造文档句柄。
4. **返回值判读**：`ok: true` 只表示 COM 调用成功返回，必须进一步检查 `value`、布尔返回值以及 `outParameters`（如 `outParameters.Status`）。
5. **首选项写入后必须还原**：通过原生 API 修改 SW 全局首选项（如 STEP AP 版本、STL 分辨率等）前先读取原值，操作结束后**必须恢复原值**，避免污染用户长期环境。

### 已覆盖的 Interop 元数据域
`sldworks` / `swconst`（主建模与工程图）、`cosworks`（Simulation）、`swmotionstudy`（Motion）、`gtswutilities`（Utilities）、`sldcostingapi`（Costing）、`sustainability`（Sustainability）、`dsgnchk`（Design Checker）、`swdimxpert`（DimXpert）。其余第三方插件独立类型库、原生指针接口与 COM 事件回调不在通用入口范围内。

## 3. 弹窗监控、进程状态与故障恢复

- **无阻塞状态探针**：当操作耗时偏长怀疑出现 SOLIDWORKS 模态弹窗时，可独立执行 `sw doc status`（绕过 COM 队列，只读检查 `processAlive`、`comOperationRunning`、`operationElapsedMs`、`potentiallyBlocked`、`blockingDialogCount` / `nonBlockingDialogCount`、窗口正文与 `allProcesses` 全实例列表；非模态信息/介绍窗计入 `nonBlockingDialogCount` 且不误报 `potentiallyBlocked`）。
- **多实例处理**：多 SW 进程共存时通过 `allProcesses` 识别活动实例，用 `sw doc connect` 按 `--process-id` / `--target-document` 切换，或传 `--close-empty-instances true` 清理多余空进程。检测到未知弹窗切勿自动点“是”。
- **事件声音**：建模操作会自动临时静音 SW 事件提示音并恢复原值，不能靠有无提示音判断成败。

### 常见故障恢复决策表

| 现象 | 第一步先做什么 | 下一步判断与处理 |
|---|---|---|
| 退出码 `2`（参数错误） | 跑 `sw <group> <action> --help` / `sw schema` | 按真实 kebab-case flag 名与类型修正，不臆造参数 |
| 退出码 `3`（Daemon/连接错误） | 跑 `sw daemon status` 与 `sw doc status` | 必要时 `sw daemon restart` 并重新 `sw doc connect` |
| 尺寸/特征/批处理中途报错 | 查 `sw feature list`、`sw doc list` 与 `results` | 区分已部分建成与未执行步骤，**禁止原样盲目重发** |
| 文档未激活或 `needsRebuild=true` | `sw doc activate` → `sw view validate` | 重建后再测几何或读尺寸，不直接信过期数据 |
| 面/边句柄失效 | `sw select ref-resolve` 或重新 `sw view geometry` | 多候选有歧义时核对法向/坐标/尺寸，不猜索引 |
| COM 忙或超时 | 查 `sw doc status` 确认是否被弹窗阻塞 | 原操作可能仍在执行，严禁并发重发同一写操作 |
| 保存拒绝输入契约 | 查 `analyticGuided` / `polynomialTwist` 诊断 | 恢复源输入一致性或重新生成，**禁删自定义属性绕过** |
| `complete=false` 的零干涉 | 查 `unresolvedComponents` / `suppressedComponents` | 解析相关组件后重测，未完整解析不得宣布零干涉 |
| 旧版习惯迁移 | `sw search <keyword>` 或 `sw call <legacy_sw_name>` | 优先用新分组命令，`sw call` 仅作应急兼容直通 |

> 多步建模不是事务，同步 COM 调用一旦发出不可强制回滚。出错时保留已完成有效步骤与用户原有文档，绝不强杀用户正在使用的 `SLDWORKS.exe` 进程。
