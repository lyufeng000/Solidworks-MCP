# 配套建模 Skill

项目提供可单独复制的 **`solidworks`** Skill（已由早期 `solidworks-modeling` 升级整合），入口为 [SKILL.md](../skills/solidworks/SKILL.md)。它将本项目已验证的 CLI 工作流、机械建模、FDM 3D 打印、装配、工艺分析与仿真能力编排成渐进式披露 Agent 工作流程；运行依赖全局安装的 `sw` CLI（见 [README.md](../README.md)）。

## 内容与适用范围

| 文件 | 用途 |
|---|---|
| `SKILL.md` | 任务识别、三层 CLI 探索、Daemon 与 `sw batch`、双模式协同交付与参考路由 |
| `agents/openai.yaml` | 显示名称、说明和带 `$solidworks` 的调用提示 |
| `references/3d-print.md` | FDM 3D 打印 DFM、拆件、公差规范与保存目录 |
| `references/parts-and-batch.md` | 参数草图、机械零件、阵列、导引/扭转、`sw batch` 实战与精密验收阈值 |
| `references/assemblies.md` | 组件上下文、配合、预期自由度、变换矩阵和完整干涉检测 |
| `references/analysis-and-sim.md` | 26 项 `inspect` / `sim` 分析与仿真命令速查及双引擎/估算边界 |
| `references/api-escape-hatch.md` | 只读选集、持久引用、底层 COM `api-search/describe/invoke` 与弹窗恢复 |

普通建模只读取相关参考；复杂特征按需加载。基于服务 1.0.0 的 44 个工具和 SW 2025 SP5 已有实测整理，其他版本与未验收参数组合需要重新验证。工程图、钣金和 Simulation 不是本 Skill 已验收的完整流程。

## 分发与安装

发行包与源码安装均已内置 `skills/solidworks/` 并提供统一管理入口：

- **发行包安装（推荐）**：解压 GitHub Release 发行包后双击 `install.cmd`（或运行 `.\install.ps1`），或使用一行脚本 `irm https://raw.githubusercontent.com/lyufeng000/Solidworks-MCP/main/scripts/install-remote.ps1 | iex`，自动完成 `sw` CLI 安装与多宿主 Skill 同步；
- **源码安装**：运行 `.\scripts\install-cli.ps1`，内置调用 `sw skill sync --target auto` 将 Skill 同步到本机已检测的 Agent 宿主目录（支持 Antigravity / Claude Code / Codex / Cursor / `.agents`，自动识别软链并去重）；
- **日常同步与状态核查**：任何时候可执行 `sw skill status`、`sw skill sync --target auto` 或 `sw doctor` 核对版本一致性；
- **纯 Skill 分发**：也可单独分发 `solidworks-skill-<version>.zip` 或复制整个 `skills/solidworks/` 文件夹（保留内部相对路径），`SKILL.md` 开头会在检测到未安装 `sw` 时自动引导用户安装配套 CLI。

| 接收方情况 | 操作 |
|---|---|
| 希望开箱即用（含 CLI + Skill） | 下载对应 SW 年份的 `standalone` 发行包解压双击 `install.cmd`，或运行 `install-remote.ps1` |
| 已有 `sw` CLI，需装到新 Agent 客户端 | 运行 `sw skill install --target claude`（或 `auto` / `all` / 自定义目录） |
| 仅拿到纯 `solidworks` Skill 目录 | 放入客户端 Skill 搜索目录；首次对话按 `SKILL.md` 第 0 节运行 `sw doctor` 按需补装 CLI |
| 需部署传统 stdio MCP 兼容模式 | 按 [部署说明](../AGENT_DEPLOYMENT.md) 运行 `deployment/configure.ps1` |

支持 `$skill-name` 的客户端可用 `$solidworks` 显式调用；同时保留默认自动选择，不限制为只能显式调用。`agents/openai.yaml` 是可选的宿主元数据，其他客户端可忽略它并直接读取 `SKILL.md`。Skill 不包含任何开发者私有盘符、用户名或达索 `SolidWorks.Interop.*` 二进制。

## 调用示例

```text
使用 $solidworks，通过 sw CLI 创建一块机械基板：
XY 平面为底面，原点是左下角，长 100 mm、宽 60 mm、厚 20 mm，向 +Z 拉伸。
四个 Ø8 mm 通孔的中心分别为 (20,15)、(80,15)、(20,45)、(80,45)。
草图完全定义，保留可编辑驱动尺寸。保存到我指定的交付目录，
检查尺寸、实体数、体积和精确包围盒，按项目原阈值验收。
```

```text
使用 $solidworks，基于我提供的零件和配合尺寸建立转轴装配。
基座固定，轴向定位，轴保留绕轴线转动的自由度。
检查实际配合、组件变换和整个装配的干涉；按设计区分接触、压配和意外碰撞。
交付原生装配及全部组件文件，并说明实际完成的精度检查。
```

```text
使用 $solidworks，按我提供的截面、路径和导引创建复杂零件。
先核对所需编辑方式和各构造模式的适用范围；不减少导引或截面。
核对边界偏差与体积，不放宽容差。若严格扭转需要 BaseBody，说明修改源参数后
需要重新生成的行为。STEP 只有经过独立内核复核才报告独立验证通过。
```

## 验证与维护

本次交付检查 Skill 格式、相对引用、JSON 示例的工具名/必填字段/已声明类型，以及与实际服务实现和既有实测边界的一致性。离线记录见 validation.json（历史归档 `../artifacts/skills/solidworks-modeling/validation.json`）。这些检查不等同于另一个 Agent 的实际执行或新增 SW 实机验收。

目标电脑首次使用应在独立测试文档中运行一个已知尺寸零件；装配任务再验证预期自由度和干涉范围。复用项目既有精度阈值，未完成的验证明确保留。复杂模型不能仅凭 API 返回成功、体积接近或截图看起来正确判为合格。

更新 MCP 工具或建模行为时同步核对 Skill；以运行时 Schema、实际返回和实测证据为准。优先修正具体错误及适用条件，避免把单个模型的经验扩展成任意几何保证。
