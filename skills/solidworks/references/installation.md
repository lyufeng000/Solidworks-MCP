# 首次部署和版本管理

从本 Skill 根目录（或使用本 Skill 绝对路径）运行 PowerShell 7 x64。要求本机 Windows x64、授权的 SOLIDWORKS 2026（SOLIDWORKS 2025 请使用历史归档版本 v1.1.1）。不安装 SOLIDWORKS，不改 COM 注册，不下载或复制专有 Interop。

```powershell
pwsh -NoProfile -File .\scripts\setup.ps1 -Check -Json
```

检查默认只读、离线。`ok=true` 表示检查已完成，只有 `ready=true` 才表示 CLI 通过自检且符合目标年份和版本。识别用户 PATH 中的安装和默认 `%USERPROFILE%\.local\bin\sw.exe`。项目级 Skill 不计入全局宿主数量。

| `nextAction` | 处理 |
|---|---|
| `ready` | 使用 `cli.path` 继续原任务，无需重复安装 |
| `install_cli` | 获得部署授权后运行下方安装命令 |
| `update_cli` | 使用[更新与恢复](#更新与恢复)中的命令，保留旧安装 |
| `select_year` / `switch_year` | 核对 `solidworks.years`。多版本时优先复用已安装 CLI 的目标，切换前明确用户需要的年份 |
| `install_solidworks` | 先解决本机 SOLIDWORKS 安装或注册问题 |
| `repair_cli` | 检查 `cli.errors`、`cli.diagnostic` 和 `sw doctor`，不直接覆盖未知程序 |
| `update_skill` | CLI 配套版本更新，先用原安装工具更新 Skill，避免降级 |

```powershell
pwsh -NoProfile -File .\scripts\setup.ps1 -Install -Json
# 需要固定年份或指定包时二选一
pwsh -NoProfile -File .\scripts\setup.ps1 -Install -TargetYear 2026 -Version v2.2.3 -Json
pwsh -NoProfile -File .\scripts\setup.ps1 -Install -FromZip <本地发行包.zip> -Json
```

默认按 `SKILL.md` 的 `metadata.version` 查找同版本 GitHub Release。已有系统 .NET 10 Desktop 时选 lite，否则选 standalone。ZIP 需要同名 `.zip.sha256` 或可信的 `-ExpectedSha256`，校验失败即停止。安装会部署用户级 CLI、更新用户 PATH 并复查，跳过全局 Skill 同步。已就绪时再次运行不会重装。当前终端未刷新时用 `& $result.cli.path doctor`，其中 `$result` 为上述 JSON 经 `ConvertFrom-Json` 解析的对象。

若 Release 尚未发布或缺少对应年份的包，报告具体原因。可用可信离线包，或在已取得的完整源码仓库根目录运行 `pwsh -NoProfile -File .\scripts\install-cli.ps1 -SkipSkillSync`（需要 .NET 10 SDK 和本机开发依赖）。安装后复查 `sw doctor`、`sw skill status`。不要用其他年份的包替代。

`sw skill status` 中 `codexDuplicate=true` 表示两个全局搜索路径都存在此 Skill。核对 `resolvedPath` 和 `ownership`，同一物理路径不要重复清理。外部安装由原工具更新，例如全局 Skills CLI 用 `npx skills update solidworks -g`。`modified` 表示有本地修改，请先保留。仅在用户要求清理且已确定要保留哪份时，才对独立的 `managed` 冗余副本使用 `sw skill uninstall --target codex`。

## 更新与恢复

在 PowerShell 7 x64 中运行。`sw update` 和 `scripts/update.ps1` 共用同一实现。独立脚本适合旧版和服务端无法启动的情形。自定义安装请传固定命令目录 `-BinDir`，CLI 对应 `--bin-dir`。始终检查进程退出码、JSON 的 `ok` 和 `nextAction`。

```powershell
sw update status
sw update check
sw update check --if-due
sw update plan
sw update history
```

| 操作或状态 | Agent 应做什么 |
|---|---|
| `manual` | 按明确请求检查或安装。`sw update agent` 跳过联网。 |
| `notify` | 默认策略。会话首次使用时运行 `sw update agent`。缓存 24 小时，网络失败后延后重试。提示一次即可。 |
| `auto` | 获得持续维护授权后用 `sw update policy --policy auto` 开启。`sw update agent` 空闲时下载并安装。可用 `sw update policy --policy notify` 恢复提示。 |
| `apply_update` | 对照 `installedTag`、`latestVersion`、`packageMode`。获授权后执行 `sw update apply`。 |
| `confirm_migration` | 仅允许经过核验的旧源码安装。核对固定入口并取得迁移授权。 |
| `no_compatible_release` | 保留原版本。不切换年份、不自动改渠道。 |
| `wait_until_idle` | 等待目标 CLI、Daemon 和 stdio MCP 退出后重试，不终止用户进程。 |
| `recover` | 更新意外中断。空闲时用同一入口重试 `apply` 或 `repair`。先恢复旧配置，收到 `retry` 后再执行原请求。 |
| `reconnect_mcp` | 核对 `sw update status` 与 `sw skill status`。宿主通过固定的 `sw.exe mcp` 重连。重启会话后再加载新版 Skill。 |

### 旧版本或损坏的安装

先从可信来源校验新版独立脚本。以下示例在新版 Skill 根目录运行。安装包尚未发布时，用本地 ZIP 加同名 `.sha256`。脚本参数用单横线，CLI 参数用双横线。

```powershell
pwsh -NoProfile -File .\scripts\update.ps1 status
pwsh -NoProfile -File .\scripts\update.ps1 plan -FromZip .\SolidworksCli-v2.2.3-sw2026-win-x64-lite.zip
# 仅对已获授权且来源可信的无清单安装加 -Migrate
pwsh -NoProfile -File .\scripts\update.ps1 apply -Migrate -FromZip .\SolidworksCli-v2.2.3-sw2026-win-x64-lite.zip
```

独立脚本不会替换原 `sw.exe`。旧版缺少清单时，必须核对 `sw.cfg`、启动器副本、程序集、目标年份和内置 Skill。入口来源不明确、链接路径、跨年或文件不匹配时换用新的空目录并行安装。禁止删除未知文件或根据相似文件名自动接管。`-Migrate` 只用于显式迁移。若回退后旧 CLI 没有更新命令，继续使用独立脚本。

### 管理版本

- 从 GitHub Releases 最近 100 条记录中选择兼容的最高版本。`stable` 只选正式版本。`--channel beta` 和 `--channel nightly` 分别识别预发布标签 `vX.Y.Z-beta.N`、`vX.Y.Z-nightly.N`。这些渠道须有对应包和摘要。用 `sw update policy --channel stable` 恢复稳定渠道。
- `sw update apply --version v2.2.3` 固定版本。默认优先使用本机 .NET 10 Desktop x64，缺失时用 `standalone`。可用 `--mode standalone` 指定。用户提供独立可信 SHA-256 时加 `--expected-sha256`。若摘要不一致，停止并报告。
- 每个固定命令目录旁边的 `<BinDir>.sw-update` 保存受管版本和更新记录。切换只原子替换 `sw.cfg`。安装根目录中的其他配置和模型留在原路径，额外文件不会自动迁入新版本。只同步与原内置 Skill 内容一致且有有效收据的宿主副本。自定义副本指定 `--skill-target <绝对目录>`。加 `--skip-skill` 跳过。`skippedSkills` 对应的外部、链接或已修改副本由原工具维护。
- `sw update rollback` 切回上一版并恢复本次同步的 Skill。回退后策略设为 `manual`。`sw update cleanup` 只清理更新器创建且未修改的闲置版本，保留当前、上一版、原始安装和用户文件。
- `sw update repair` 将同版本重新安装到新目录。CLI 无法启动时执行 `pwsh -NoProfile -File .\scripts\update.ps1 repair`。入口、安装清单或配置已损坏且无法验证归属时，改用全新目录安装。不要在原目录强制覆盖。
