# 排障

| 现象 | 检查与处理 |
|---|---|
| 找不到 `SolidWorks.Interop.*` | `SW_INSTALL_DIR` 应指向 SW 根目录，下面必须存在 `api\redist`；构建和运行用同一版本 |
| `SldWorks.Application` 未注册 | 确认 SW 安装完整且本机可正常启动；服务不自行改注册表 |
| `SW_INTERACTIVE_SESSION_REQUIRED` | 检查当前桌面、主窗口可见性、是否完全移出屏幕、窗口透明度和文档显示设置。多实例时指定 PID。禁止强制显示或用独立桌面绕过 |
| `SW_SESSION_PAUSED` | 检测到任务外文档。保留进程并暂停后续操作，与用户确认后按[会话恢复说明](session-monitoring.md)指定原 PID 和目标文档 |
| 未运行且连接失败 | `sw_connect` 默认不启动，明确传 `launch=true` |
| 新建找不到模板 | 在 SW 设置有效默认模板，或给 `sw_document_new.template` 指定绝对路径 |
| MCP 握手失败 | 直接运行 `dotnet.exe` 加 DLL 参数，确认 stdout 未混入脚本输出；日志读取 stderr |
| 目标文档未激活 | 用 `sw_documents` 核实后 `sw_document_activate`；不要捕获错误后改成操作任意 ActiveDoc |
| 句柄失效 | 文档关闭/服务重启后重新取句柄，或对相应文档恢复持久引用 |
| 对象不支持某接口 | 根据上一个 API 返回类型核对；IFeature 通常先 `GetSpecificFeature2` 才能取得草图等专用对象 |
| 未知/缺失参数 | 必须先 `sw_api_describe`，按原始参数名调用；例如 CreateVector 使用 `ArrayDataIn` |
| COM 类型不匹配 | 数值数组显式用 `{"$array":"Double","items":[...]}`；COM 对象用 `$ref` |
| 拉伸/切除返回 null | 检查闭合轮廓、选中的草图、切除方向、实体相交和选择 mark |
| 完全定义仍欠约束 | 读取实际 constrainedStatus；孔阵列可能缺少相对原点的定位尺寸，需显式添加 |
| 配合 error=1 | 这是 `swAddMateError_NoError`，表示成功；不同接口的成功枚举不同 |
| 干涉结果与预期不符 | 本工具扫描整装配；核对轻化/抑制状态、实际矩阵、接触选项和多实体设置 |
| 组件矩阵写入后不一致 | 检查固定状态和已有配合，求解器可能覆盖直接定位 |
| 同心配合后仍欠约束 | 锁转只消除旋转自由度，轴向还需端面或距离约束；查看 constrainedStatus |
| 零坐标点仍可滑动 | 对原点与该点添加 sgHORIZONTALPOINTS2D 或 sgVERTPOINTS2D，再检查实际草图状态 |
| 复杂交叉孔体积有小偏差 | 使用默认 precise=true，核对 volumeRefinement.converged 与原始 nativeVolumeMm3；STEP 检查 precision.applied，再做独立内核复核，详见 precision.md |
| 精细 STEP 未收敛或面数过多 | 查看 sw_validate 的逐级诊断；不要把 precise=false 的原始导出当作精度通过，保持原验收容差并单独核查 |
| 零干涉但 complete=false | 存在未解析的有效组件，应解析模型后重测；同时核对抑制范围 |
| 视图为空或输出失败 | SW 图形窗口应可用，检查图形驱动/远程会话；数值建模成功并不保证图形截图可用 |
| 操作超时/应用忙 | 检查是否有对话框、长重建或许可证等待；操作结果未知时先查询，不重复写入 |
| Flow 原生路径提示 COM `-Embedding` / `/Automation` 拦截 | COM 激活拉起的 SW 实例（含打开文档后原地改写的 `  Embedding`）不支持 `FW03.dll` 注册原生 ROT 且动态加载可能触发 `0xC0000005` 崩溃；以常规方式启动 `SLDWORKS.exe` 后重新连接即可 |
| `sw_flow` 的 `native_read` / `native_sync` 出现 `unavailableParameters` | 个别全局初始条件（如 `solidTemperatureK`，`type=94` / `status=4`）在当前工程下不可读，会自动披露于 `unavailableParameters`；其余可读字段正常同步，显式写入不可用字段会被原子拒绝 |

## 版本与部署

接收方先执行分发目录的 `deployment/doctor.ps1`；协议问题再执行 `deployment/probe.ps1`。配置必须在最终路径生成，移动目录后重新运行 `configure.ps1`。私有运行时和精简目录的差别、COM 版本选择及实际移植范围见 [移植性说明](portability.md)。不要沿用源码 `config/mcp.json` 中的第一阶段本机路径。

当前实机版本是 SW 2025 SP5（33.5.0.53），服务使用 .NET 10 x64 和 MCP C# SDK 2.3.1。其他 SW 版本需要在对应电脑上重新构建并执行验收。元数据搜索随本机库变化，专用工具用到的特定 API 成员仍需存在。

服务只绑定当前用户会话的 COM 应用。不要作为 Windows Session 0 系统服务运行，也不要让 Agent 和 SW 分属不同 Windows 用户或不同提权级别。

SW 设置、模板和插件可能影响建模行为。服务暂时关闭“创建尺寸时输入数值”选项时会在 finally 中恢复；干涉检测的相关设置同样恢复。通用 API 对首选项的写入由调用方负责恢复。

## 诊断资料

`scripts/verify.ps1` 的输出中包含 `result.json`（断言、所有工具参数及结构化响应）、`server.log`（stderr）和本次生成的模型。先看失败断言和相邻调用，避免将完整日志作为 Agent 的常驻上下文。


## 扫描和放样的微小体积偏差

扫描若开启高级平滑、切向保持或光滑面合并，可能把圆柱/圆环段变成近似样条；专用工具默认保留解析段。多圆截面整体放样也可能生成 B-spline，即便截面半径线性变化。精确分段锥形设计应使用 `sw_loft(mode=sectionwise)`，整体平滑设计则必须独立验证形状和 STEP。不要通过放宽容差、跳过中间截面或扣除固定偏差通过测试。

放样端面 `GetBox` 可明显膨胀；定位面应读取 `PlaneParams` 的平面原点和法向量。完整同轴圆锥体可查看 `volumeIntegration` 的各段证据，原始质量属性仍保留在 `nativeVolumeMm3`。

点间竖直关系正确名称为 `sgVERTICALPOINTS2D`；旧工具参数 `sgVERTPOINTS2D` 已兼容转换。通用 API 直接传旧字符串时 SW 可能静默忽略，必须检查实际约束状态。

## 导引扫描创建失败与闭合放样偏差

导引与截面相交但扫描返回 null 时，检查截面是否由独立尺寸锁死。先创建路径和导引，通过 `sgATPIERCE` 与点圆重合关系驱动截面半径，并读回关系类型 40 和完全约束状态。不要靠删除约束或固定全部实体规避求解问题。

闭合标志和导引数量正确也不能证明边界匹配。检查 `sw_curve_check` 最差点；若原生边界已经超差，重新导出或体积补偿都不是几何修复。0.6.0 对已支持的圆弧平移体、圆弧旋转体和四圆闭合环提供显式 `mode=analytic`，保留原容差；默认原生插值的失败证据仍可追溯。若 `AnalyticGuidedContract` 报错，先恢复源输入的一致性或修复持久引用，再重建；不能删除契约以绕过检查。

## 样条放样或扭转体积不符

先检查真实边界。受验证的四样条放样使用全局导引，SW 原始质量属性的剩余偏差由实际 B-rep 积分处理；非周期曲面无法靠周期面细分获得收敛。原生恒定扭转的局部转角偏差需要改变构造方式，严格矩形直轴场景可用 `mode=polynomial`。若 `PolynomialTwistContract` 失效，恢复原源输入，或按新设计参数重新生成新零件；不要删除属性或放宽阈值。

## 切换装配时等待重建提示

1.0.0 已移除激活时的 `swUserDecision`，改为明确延后重建。其他调用等待时可用独立 `sw_session_status` 检查对话框，发现阻塞时停止后续操作并保留诊断信息。`sw_session_status` 会区分真正阻塞主窗口/所属窗口的模态弹窗（`blockingDialogCount`、`potentiallyBlocked=true`）与非模态信息/介绍窗（`nonBlockingDialogCount`，如 Sustainability 首次加载时的 `blockedOwner=false` 介绍窗）。详见 [弹窗实测与查询策略](session-monitoring.md)。
