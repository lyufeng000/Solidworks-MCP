# 移植性与分发

> 本文记录第一阶段 2025 基线。新分支的适用范围、构建和验证方式见 [2025 / 2026 兼容说明](compatibility.md)。

第一阶段建模服务保持 **1.0.0**；新增部署层为 **1.0.0-deploy.1**。目标是把完整目录复制到另一台装有 SW 的 Windows x64 电脑，再由接收方 Agent 根据本机环境生成 stdio 配置。

## 部署方式

| 方式 | 接收电脑要求 | 适用情形 |
|---|---|---|
| `private-runtime`，默认 | SW、有效模板及许可证；部署时 PowerShell 7 x64 | 自带 .NET Desktop Runtime，避免目标电脑缺少或选错 .NET |
| `framework-dependent` | 上述要求，加 .NET 10 Desktop Runtime x64 | 已有统一运行时环境，目录较小 |
| 源码构建 | 上述要求，加匹配 `global.json` 的 SDK、SW Interop、NuGet 恢复条件 | 改代码、变更依赖或适配其他 SW 版本 |

私有运行时通过同目录的 `dotnet.exe` 加载，MCP 客户端直接启动进程，不依赖项目工作目录、系统 PATH 中的 dotnet 或 Shell 启动脚本。这是保留原 DLL 的框架依赖部署加私有运行时，不是重新发布的单文件 EXE。微软说明支持从私有安装的相应 dotnet 主机运行应用，见 [.NET 启动诊断](https://learn.microsoft.com/en-us/dotnet/core/runtime-discovery/troubleshoot-app-launch) 和 [Windows 手工部署](https://learn.microsoft.com/en-us/dotnet/core/install/windows)。

## 仍由目标电脑提供的部分

SW 主程序及许可证、COM 注册、`api/redist` 内的主 Interop、可用的默认模板、插件与图形环境。MCP 不复制或注册这些内容。默认模板和工程资源不能沿用原电脑的绝对路径；`sw_document_new.template` 可以显式指定目标机模板。

`SW_INSTALL_DIR` 只指定 Interop 加载目录，SW 应用由 `SldWorks.Application` 注册和已有会话决定。多个版本并存时，部署检查拒绝明显的注册/目录不一致，但实际连接后仍须核对版本；不以更改环境变量代替版本适配。

只支持本机交互式 Windows x64。Linux、macOS、WSL、ARM64、Session 0 服务、其他 Windows 用户会话及无图形桌面运行不在已验证范围内。当前不提供 HTTP 服务或远程 COM 代理；远程 Agent 必须通过其客户端支持的机制在 SW 所在 Windows 会话启动该 stdio 进程。

## 第一阶段如何保持

`deployment/stage1-manifest.json` 锁定原服务、41 个源码/脚本文件以及实测产物；共 266 个文件。原有 DLL SHA-256、1081 项断言、44 个工具与十四份新增 STEP 复核仍属于 SW 2025 SP5 的第一阶段证据。部署导出不重新编译、改写旧审计或修改几何容差；新增迁移测试单独记录。

部署入口见根目录 [Agent 部署说明](../AGENT_DEPLOYMENT.md)，分发操作见 [分发方说明](../deployment/README.md)。同机更换路径不等于另一台电脑已实测。

## 本轮实测结果（2026-11-15）

**20/20 项部署检查、19/19 项原实机冒烟检查通过。** 原服务 DLL 与第一阶段相同；没有重新执行或追加计数到旧的 1081 项完整回归。迁移冒烟额外按绝对体积 `1e-4 mm³`、包围盒坐标 `1e-7 mm` 和干涉体积 `1e-5 mm³` 复核，全部通过。

| 场景 | 实测状态 |
|---|---|
| F 盘项目导出到 C 盘独立目录 | 通过 |
| 中文、空格、`&` 路径，从 Windows 目录启动 | 通过 |
| PATH 不含系统 dotnet，DOTNET_ROOT 故意指向不存在位置 | 私有 dotnet 运行成功 |
| 搬到另一个目录后重新生成配置 | 通过；旧配置绝对路径确实失效 |
| 精简目录与显式指定的系统 x64 Desktop Runtime | 通过 |
| COM 注册自动定位、显式路径覆盖错误环境变量 | 通过 |
| 错误 SW 路径、只有 NETCore 而缺 WindowsDesktop | 返回明确失败 |
| DLL 内容损坏、运行目录多出文件、覆盖已有配置 | 在相应操作前拒绝 |
| 初始化、44 工具发现、元数据、只读连接已有 SW | 通过 |
| 迁移服务创建零件、驱动尺寸、持久引用、组件、配合、干涉、STEP 和截图 | 19 项通过，40 次记录调用 |
| 第一阶段 266 文件哈希 | 测试前后全部匹配 |
| 另一台实体电脑、不同 Windows 用户或客户端产品 | 尚未实测；接收方按部署清单确认 |
| SW 实际安装于非默认盘符/多个 SW 版本切换 | 参数与注册核对逻辑已测；尚未在这种实际安装布局上实测 |
| 其他 SW 版本/Service Pack、模板、插件组合 | 尚未实测，需目标环境复验 |

原始记录：部署检查（历史归档 `../artifacts/portability/v1.0.0-deploy.1/result.json`）、迁移后的实机冒烟（历史归档 `../artifacts/portability/v1.0.0-deploy.1/model-smoke/result.json`）。测试结束时 SW 正常、打开文档为零、无可见阻塞窗口。首次连接探测在 SW 未启动时按设计返回错误；后续实机测试明确启动后连接成功，没有把该错误误认为移植失败。

这证明已消除已测路径和全局 .NET 定位依赖，并不等于在干净电脑上逐项安装过全部前置条件。发给另一台电脑后，接收方 Agent 必须回传 `doctor`、`probe` 和其本机建模检查结果，才能增加该环境的兼容记录。

## 可重复验证

分发机可以使用 `deployment/test_portability.py --bundle <专用测试分发目录> --work <尚不存在的独立结果目录> --pwsh <pwsh.exe绝对路径>`。该脚本会在测试分发目录内注入损坏、恢复原内容、移动目录，并运行本次生成模型的实机冒烟；不要把正在正式使用的分发目录作为测试输入。它需要 Python 3 和完整源码项目，接收方普通部署不需要 Python。
