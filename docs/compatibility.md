# SOLIDWORKS 2025 / 2026 兼容说明

同一分支按实际安装的主版本构建。2025 为基线，2026 为实验支持。历史 2025 验收只适用于对应的旧二进制。当前分支已在 SOLIDWORKS Premium 2025 SP5.0（`33.5.0`）上完成 `compatibility.py`、257 条线分页、14 个实机套件（1231/1231）、独立 OCCT 7.9 STEP 精度复核与自包含分发包移植测试；Flow 原生路径及脚本兼容问题记录在 [Issue #2](https://github.com/lyufeng000/Solidworks-MCP/issues/2)。

| 主版本 | 目标年份 | 插件 ProgID 后缀 | 安装数据目录 |
| --- | --- | --- | --- |
| 33 | 2025 | .33 | SOLIDWORKS 2025 |
| 34 | 2026 | .34 | SOLIDWORKS 2026 |

## 构建与分发

在对应机器上执行以下命令。把年份、路径和输出目录换成该机实际值。每次先导出再构建另一个版本，避免复用 artifacts/server。

~~~powershell
$year = 2026
$env:SW_INSTALL_DIR = 'D:\Program Files\SOLIDWORKS Corp\SOLIDWORKS'
.\scripts\build.ps1 -TargetYear $year -SwInstallDir $env:SW_INSTALL_DIR
.\deployment\export.ps1 -OutputDirectory "$PWD\dist\SW$year"
& "$PWD\dist\SW$year\deployment\doctor.ps1"
& "$PWD\dist\SW$year\deployment\probe.ps1"
~~~

构建校验九个 Interop 的主版本，写入 sw-target.json。启动、连接与切换实例时再次校验实际版本，混用时拒绝运行。目标年份记录在 distribution-manifest.json 的 targetYear 中。多版本共存时显式传入对应的安装目录和进程 ID。sw_capabilities.compatibility 报告编译目标、连接版本及插件注册状态。注册不代表许可证可用。

## 可执行范围

- Flow 会话绑定文档句柄和配置，首次保存不丢失，关闭或切换实例时清除。每次估算重测几何，即使 recalculate=false 也不会直接返回历史估算。边界面变化后重新选择并设置。
- sw_flow_setup 只配置会话估算，网格字段仅记录偏好。不同流量约束不一致时拒绝计算。检查 resultKind、converged、bulkTempResidualK、stopReason 和 boundaryBalance。工程估算只适用于其模型假设，不能代替 CFD 验收。
- 已有原生 Flow 工程须事先在 SW 内完成配置、保存并激活。仅在明确指定 projectName、requireAddIn=true 和 nativeExistingProject=true 时调用 sw_flow_run 原生路径。校验 PID、文件路径、活动配置和工程名，禁止与同名会话项目混用。不根据全场极值推断压降、均值或收敛。SW 2025 SP5 实机验证已检出 `native_read`/`native_sync`、`LoadLastResults` 与插件未自动加载三处缺陷，修复前暂不可用，详见 [Issue #2](https://github.com/lyufeng000/Solidworks-MCP/issues/2)。
- sw_plastics 支持探测、材料查询与内置估算。原生批处理无法核实本次文档、材料、浇口和工艺参数，因此严格模式拒绝运行。未核验的结果不能用于生产放行。
- 服务不再按进程名终止求解器。closeEmptyInstances 仅保留兼容提示。releaseProcess 只会请求本会话启动且无文档的实例正常退出。须检查 processReleased 和 releaseWarning。

## 复验

~~~powershell
dotnet run --project tests/Offline
python tests/protocol.py --dll .\artifacts\server\SolidworksMcp.dll --output "$PWD\test-results\protocol"
$env:SW_TEST_PROCESS_ID = '请替换成专用空实例的进程号'
python tests/compatibility.py --dll .\artifacts\server\SolidworksMcp.dll --output "$PWD\test-results\compat"
.\scripts\verify.ps1 -OutputDirectory "$PWD\test-results\release" -PrecisionPython 'D:\OCP\python.exe'
python scripts/audit-release.py --results "$PWD\test-results\release"
~~~

使用未占用的输出目录。实机测试期间请勿切换测试实例的文档。协议检查比较 docs/tool-schema.json 中的全部定义。完整发布还需要 scripts/suites.json 中的全部实测记录和独立 STEP 验证。既往 evidence 与本轮结果分开记录。如需核验归档，在审计命令后加 --history-root 和含 v0.5.0、v0.6.0 的目录。
