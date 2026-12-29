# 配套建模 Skill

[solidworks Skill](../skills/solidworks/SKILL.md) 指导 Agent 调用本机 `sw` 完成建模、装配和工程分析。

## 内容与适用范围

| 文件 | 用途 |
|---|---|
| `SKILL.md` | 任务识别、三层 CLI 探索、Daemon 与 `sw batch`、双模式协同交付与参考路由 |
| [scripts/setup.ps1](../skills/solidworks/scripts/setup.ps1) | 本机只读检查、下载校验与 CLI 部署 |
| [scripts/update.ps1](../skills/solidworks/scripts/update.ps1) | 按策略检查、迁移、验证、切换、回滚与恢复 |
| [references/installation.md](../skills/solidworks/references/installation.md) | 首次部署与修复决策 |
| `agents/openai.yaml` | 显示名称、说明和带 `$solidworks` 的调用提示 |
| `references/3d-print.md` | FDM 成形方向、用户提供的打印尺寸、试片校准及交付 |
| `references/parts-and-batch.md` | 参数草图、机械零件、阵列、导引/扭转、`sw batch` 条件、设计意图与数值回归 |
| `references/assemblies.md` | 组件上下文、配合、预期自由度、变换矩阵和完整干涉检测 |
| `references/analysis-and-sim.md` | 35 项 `inspect` / `sim` 命令速查、原生求解和独立估算的适用范围 |
| [references/native-workflows.md](../skills/solidworks/references/native-workflows.md) | 工程图、原生插件和事件的可用动作、未实现项与结果核验 |
| `references/api-escape-hatch.md` | 选择集、持久引用、只读接口检索、受限 COM 调用和弹窗诊断 |

当前主线面向 SOLIDWORKS 2026，提供 91 个 MCP 工具。按任务选择参考文件，用运行时 Schema 核对参数。调用原生插件前，先看 `sw doc capabilities` 返回的 `data.actionSupport`。遇到 `FEATURE_NOT_IMPLEMENTED` 时停止该动作，不用界面操作代替。

按[工程验收说明](engineering.md)检查配置、约束、功能尺寸和间隙。工程图、钣金和 Simulation 的实测范围以[验收记录](verification.md)为准。其他版本与未验收参数组合需要重新验证。

## 分发与安装

### 用 Antigravity 插件安装

Antigravity 用户直接通过内置插件命令行安装，无需 Node.js：

```powershell
agy plugin install https://github.com/lyufeng000/Solidworks-MCP
```

安装后在对话中直接输入 `/solidworks` 或用自然语言触发即可。直接用 Antigravity 打开克隆后的仓库时，根目录的 `.agents/skills.json` 也会自动加载本 Skill。

### 用 Skills CLI 安装

Codex 用户运行下面这条命令。只在当前项目使用时，去掉 `-g`。

```powershell
npx skills add lyufeng000/Solidworks-MCP --skill solidworks -g -a codex -y
```

全局安装默认放在 `~/.agents/skills/solidworks`。已有 `sw` 且想由它管理 Skill 时，改用 `sw skill install --target auto`。更多入口见[快速安装](../README.md#快速安装)。

### 首次部署

让 Agent 检查环境并安装缺少的 CLI，也可以在 Skill 根目录用 PowerShell 7 自行检查。

```powershell
.\scripts\setup.ps1 -Check -Json
```

- `ready=true` 表示部署检查通过。插件许可、具体动作和工程结果需分别核验。终端找不到 `sw` 时，先用返回的 `cli.path`。
- `nextAction` 为 `install_cli` 时，获得安装授权后运行 `.\scripts\setup.ps1 -Install -Json`。已有 CLI 需要升级时，改用[独立更新器](../skills/solidworks/references/installation.md#更新与恢复)。
- 没有匹配的 Release 时，可用已校验的离线 ZIP，或在源码根目录运行 `.\scripts\install-cli.ps1 -SkipSkillSync`。其他情况见[部署决策表](../skills/solidworks/references/installation.md)。

### 升级和迁移

更新器采用 PowerShell 7 x64。Skill 每次会话首次使用时运行 `sw update agent`。默认 `notify` 只提示。手动检查用 `sw update check`。更新前核对 `sw update plan`。仅对已授权的安装执行 `sw update apply`。用户要求离线时不运行远端检查。外部 Skill 仍由原工具维护。

如果用 Skills CLI 全局安装，可以分别查看来源、检查更新和安装更新。

```powershell
npx skills list -g --json
npx skills check solidworks -g
npx skills update solidworks -g -y
```

`tracked` 表示 Skills CLI 已记录来源。确认 `source` 是 `lyufeng000/Solidworks-MCP`。Skills CLI 跟踪仓库中的 Skill 目录。更新后按[首次部署](#首次部署)复查 CLI 版本。

如果显示 **`untracked`**，先核对路径并保留本地改动。确认可以覆盖现有的 `.agents` 副本后，重新运行[安装命令](#用-skills-cli-安装)。Skills CLI 会将来源写入 `~/.agents/.skill-lock.json`。再用 `list` 和 `check` 核对结果。

用 `sw skill status` 检查重复安装。如果 **`codexDuplicate=true`** 或 **`antigravityDuplicate=true`**，比较各宿主的 `resolvedPath`、`ownership` 和 `digest`。指向同一目录时不要删除目标。

| `ownership` | 怎么处理 |
|---|---|
| `plugin` | 由 `agy plugin` 管理，通过 `agy plugin install` / `uninstall` 更新或移除。 |
| `external` | 由原安装工具维护。Skills CLI 显示 `tracked` 时，`sw` 仍会显示 `external`，这是正常的。 |
| `managed` | 用 `sw skill sync --target auto` 同步。两份独立副本都受管、内容一致且旧目录未被共用时，可用 `sw skill dedupe` 保留 `.agents`。 |
| `modified` / `linked` | 先保留本地改动，或确认链接实际指向的目录。 |

`auto` 优先使用 `.agents`。如果只在 `.codex` 装过，就沿用旧目录。避免额外指定 `--target codex` 或 `--target all`。仅在明确要把旧副本交给 `sw` 管理、且内容与内置版本一致时，才用 `sw skill sync --target agents --adopt`。

## 调用示例

```text
使用 $solidworks，通过 sw CLI 创建一块机械基板：
XY 平面为底面，原点是左下角，长 100 mm、宽 60 mm、厚 20 mm，向 +Z 拉伸。
四个 Ø8 mm 通孔的中心分别为 (20,15)、(80,15)、(20,45)、(80,45)。
草图完全定义，保留可编辑驱动尺寸。保存到我指定的交付目录，
逐项检查功能尺寸、孔位、实体数、体积和整体包围盒，按图纸公差验收。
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

```text
使用 $solidworks 设计 FDM 滑块。按实际成形方向检查悬垂和配合。
打印尺寸由我提供，未提供时列出所需空间，不自动拆件。
按同工艺试片记录总间隙范围，单独说明承载和寿命的验证情况。
```

## 验证与维护

`scripts/collect-verification.py` 把入口、部署脚本、宿主配置和全部参考文件绑定到验证摘要。`scripts/audit-release.py` 检查清单及内容哈希。安装后用 `sw doctor` 和 `tests/cli_e2e.py` 核实宿主同步状态、CLI 参数和打印规则。实际 SW 验证范围见[实机记录](verification.md)。

目标电脑首次使用应在独立测试文档中运行一个已知尺寸零件；装配任务再验证预期自由度和干涉范围。按项目图纸与任务定义验收，未完成的验证明确保留。复杂模型不能仅凭 API 返回成功、体积接近或截图看起来正确判为合格。

更新 MCP 工具或建模行为时同步核对 Skill；以运行时 Schema、实际返回和实测证据为准。优先修正具体错误及适用条件，避免把单个模型的经验扩展成任意几何保证。
