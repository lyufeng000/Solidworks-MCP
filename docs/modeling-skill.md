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

运行 `.\scripts\install-cli.ps1` 会自动镜像同步 `skills/solidworks/` 到本机全局 Skill 目录；手动分发时复制整个 `skills/solidworks/` 并保留内部相对路径。它不依赖开发者的用户名、盘符、Python 环境或外部项目文档；示例中的模型路径、句柄需要按目标电脑实际返回替换。

| 接收方情况 | 操作 |
|---|---|
| Agent 支持 `SKILL.md` 目录发现 | 将整个 `solidworks` 文件夹放入该客户端配置的 Skill 搜索目录，按客户端规则刷新或新开会话 |
| Agent 支持读取文件，但没有 Skill 自动发现 | 明确要求先读取 `solidworks/SKILL.md`，再按入口读取相对引用 |
| 尚未安装 CLI 或部署 MCP | 先按 [README.md](../README.md) 运行 `scripts/install-cli.ps1`，或按 [部署说明](../AGENT_DEPLOYMENT.md) 部署 MCP 兼容模式 |

支持 `$skill-name` 的客户端可用 `$solidworks` 显式调用；同时保留默认自动选择，不限制为只能显式调用。`agents/openai.yaml` 是可选的宿主元数据，其他客户端可忽略它并直接读取 `SKILL.md`。

安装后确认客户端实际发现的是此 Skill，并能读取五个参考文件。MCP 工具名可能带宿主前缀，以实时发现的工具名及 Schema 为准。Skill 不包含 SW、模板、许可证或 .NET 运行时；MCP 和 SW 的目标电脑要求仍按部署说明执行。

**现有分发目录**：已保存的两个 `dist/SolidworksMcp-1.0.0-deploy.1-*` 保持原样，其中不包含本 Skill。现有 `deployment/export.ps1` 也没有自动收集 `skills/`。分发时将完整 Skill 文件夹与 MCP 目录一起提供，作为独立配套内容；不要直接改动已生成目录及其清单。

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
