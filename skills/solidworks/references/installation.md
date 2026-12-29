# 首次部署和版本管理

从本 Skill 根目录（或使用本 Skill 绝对路径）运行 64 位 Windows PowerShell 5.1 或 PowerShell 7。要求本机 Windows x64、授权的 SOLIDWORKS 2026（SOLIDWORKS 2025 请使用历史归档版本 v1.1.1）。不安装 SOLIDWORKS，不改 COM 注册，不下载或复制专有 Interop。

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\setup.ps1 -Check -Json
```

检查默认只读、离线。`ok=true` 表示检查已完成，只有 `ready=true` 才表示 CLI 通过自检且符合目标年份和版本。识别用户 PATH 中的安装和默认 `%USERPROFILE%\.local\bin\sw.exe`。项目级 Skill 不计入全局宿主数量。

| `nextAction` | 处理 |
|---|---|
| `ready` | 使用 `cli.path` 继续原任务，无需重复安装 |
| `install_cli` / `update_cli` | 用户要求部署或更新时运行下方安装命令 |
| `select_year` / `switch_year` | 核对 `solidworks.years`。多版本时优先复用已安装 CLI 的目标，切换前明确用户需要的年份 |
| `install_solidworks` | 先解决本机 SOLIDWORKS 安装或注册问题 |
| `repair_cli` | 检查 `cli.errors`、`cli.diagnostic` 和 `sw doctor`，不直接覆盖未知程序 |
| `update_skill` | CLI 配套版本更新，先用原安装工具更新 Skill，避免降级 |

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\setup.ps1 -Install -Json
# 需要固定年份或指定包时二选一
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\setup.ps1 -Install -TargetYear 2026 -Version v2.0.0 -Json
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\setup.ps1 -Install -FromZip <本地发行包.zip> -Json
```

默认按 `SKILL.md` 的 `metadata.version` 查找同版本 GitHub Release。已有系统 .NET 10 Desktop 时选 lite，否则选 standalone。ZIP 需要同名 `.zip.sha256` 或可信的 `-ExpectedSha256`，校验失败即停止。安装会部署用户级 CLI、更新用户 PATH 并复查，跳过全局 Skill 同步。已就绪时再次运行不会重装。当前终端未刷新时用 `& $result.cli.path doctor`，其中 `$result` 为上述 JSON 经 `ConvertFrom-Json` 解析的对象。

若 Release 尚未发布或缺少对应年份的包，报告具体原因。可用可信离线包，或在已取得的完整源码仓库根目录运行 `pwsh -NoProfile -File .\scripts\install-cli.ps1 -SkipSkillSync`（需要 .NET 10 SDK 和本机开发依赖）。安装后复查 `sw doctor`、`sw skill status`。不要用其他年份的包替代。

`sw skill status` 中 `codexDuplicate=true` 表示两个全局搜索路径都存在此 Skill。核对 `resolvedPath` 和 `ownership`，同一物理路径不要重复清理。外部安装由原工具更新，例如全局 Skills CLI 用 `npx skills update solidworks -g`。`modified` 表示有本地修改，请先保留。仅在用户要求清理且已确定要保留哪份时，才对独立的 `managed` 冗余副本使用 `sw skill uninstall --target codex`。
