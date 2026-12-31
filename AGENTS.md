# HerMemory 开发接手说明

本文件给任何在本仓库工作的 AI。先读完这里；如果本机有 `.dsh/memory.md`（不入库的本机接手笔记），**接着读它**。

## 项目是什么

基于 Hermes Agent（上游内核 MIT，pin v0.23.0）的中文发行版（**本发行版采用 MITNC-1.0**，见 `LICENSE`）：Windows 单个 `Setup.exe` 图形安装，国内有网、**不需要代理**就能装完；
界面是 WPF 窗口（六宫格主界面 + 应用内对话），主通道是微信。核心卖点：**记忆是明文文件，可见、可改、可带走**。

## 当前状态（2026-12-31）

| 项 | 值 |
|---|---|
| 程序版本 | `0.3.0`（`shell/HerMemory.csproj` 的 `<Version>`）；**没有用户明确命令不要改版本号** |
| 内核 | Hermes **v0.23.0** = commit `2bd378ed1b8d6bf2192cb26e0a55ff3091e6bd19`（`hermes-agent.upstream-commit`） |
| 已发布 | GitHub Release `v0.3.0`（2026-12-17）：`Setup.exe` 461,235,210 B，sha256 `a040bb5315e127263d5ff0beed0fc7592fb907be631459f712466d61542f268a`；对应代码提交 `fcde5d4` |
| 工作区 HEAD | 以 `git log --oneline -5` 为准；包含 `10e0ee3`（开源协议 MIT → MITNC-1.0）、`c29580b`（`.dsh` 不入库）和 `7540fd3`（安装超时改成停滞判定：10 分钟无输出终止 / 硬上限 120 分钟，**尚未发版、尚未完成端到端验证**） |
| 已验证验收 | Windows Sandbox 全新安装：5 分 14 秒到完成页；`--selftest` = `SUMMARY pass=16 fail=0`；`dist-webapp` 落位 1077 个文件（在已发布的 `a040bb…` 上验证） |
| 当前主线 | `docs/验收清单-陌生人试跑.md`：陌生人真机试跑通；发版前把超时修复重新出包并验证 |

## 先读哪些

1. `.dsh/memory.md` —— 本机路径、验证机、VM、坑、产物位置（**最详细的接手笔记**；不入库）
2. `README.md`、`CHANGELOG.md`、`docs/`
3. `docs/验收清单-陌生人试跑.md` —— 当前验收主线

## 仓库结构

| 路径 | 作用 |
|---|---|
| `shell/` | WPF 外壳：`SetupMode=false` → 程序本体 `HerMemory.exe`；`SetupMode=true` → 安装器 `HerMemorySetup.exe`（内嵌本体 + payload） |
| `install.ps1` / `install.sh` | 发行层安装器：内核、vault、五个记忆文件、软链注入、皮肤、配置键、国内镜像补丁 |
| `build-offline.ps1` | 收集随包素材到 `build/minimal/`（Windows 打包机跑，GB 级不进库） |
| `build-release.ps1` | 出包（Windows 打包机跑；本机手动 `dotnet publish` 命令见 `.dsh/memory.md`） |
| `build/minimal/` | 随包素材：`hermes-agent.bundle`、`uv.exe`、`artifacts/`（ffmpeg/ripgrep/uv）、`dist-webapp/` 等 |
| `scripts/` | vendored 上游安装器、镜像/中文/微信补丁、隐私检查 |
| `dashboard-ext/` | Hermes dashboard 插件（`hermemory`） |
| `memory/` | vault 出厂五文件模板（`USER/MEMORY/SOUL/AGENTS/AUTOMATION.md`） |
| `docs/` | 用户/运维文档 |
| `icons/` | 图标资产（`logo.png`、`hermemory-icon.svg`） |

## 出包（顺序错了会出“看起来成功”的坏包）

安装器**内嵌磁盘上的 `build/app/HerMemory.exe`**，不是当场编译的产物：

1. 先 `dotnet publish ... -p:SetupMode=false -o build/app` 出程序本体；
2. 再 `dotnet publish ... -p:SetupMode=true -p:AssemblyName=HerMemorySetup -o <输出目录>` 出安装器。

- 漏掉第 1 步会把旧本体打进包：`Setup.exe` 体积几乎不变，但装出来是旧代码。
- **验收硬指标：装完 `--selftest` 必须 `SUMMARY pass=16 fail=0`**；少于 16 就是打包顺序错了。
- 任何不带 `-r win-x64` 的 `dotnet build` 都会覆盖 `shell/obj/project.assets.json`；之后 `--no-restore` publish 报 `NETSDK1047`。出包前必须 `dotnet restore -r win-x64 -p:EnableWindowsTargeting=true`。
- 详细命令与当前产物（已发布版 vs 工作树构建）见 `.dsh/memory.md`；不要用不同步的旧仓库副本构建。

## 验证

- **Windows Sandbox**：已验证的基线；夹具与自动驱动脚本见 `.dsh/memory.md`。
- **NAS KVM Windows 11 VM**：在建，见 `.dsh/memory.md`；尚未跑通安装。
- `--selftest`（隐藏参数）遍历 14 个页面 + Toast + 真开 `DocsWindow`，共 16 项，写 `%TEMP%\hm-selftest.log`，必须 `pass=16 fail=0`。
- `--selftest-chat` 可选：真起 `ChatWindow` 检查 webapp 加载。

## 产品边界（用户裁决，别再动）

- **「陌生人试跑通」之前不加新功能**。
- **不擅自推进版本号**；当前保持 `0.3.0`。
- **微信是主通道**，应用内对话是备胎/验收/驾驶舱入口。
- **不做同步引导**；vault 统一叫「记忆库」。
- **ffmpeg 必须随包**（不替使用者出带宽）。
- 许可证：本发行版 **MITNC-1.0**（MIT + NO CLAUDE，见 `LICENSE`）；上游 Hermes 内核仍是 MIT（见 `THIRD_PARTY_NOTICES.md`）。不要改回 MIT 或删掉 NO CLAUDE 条款。
- 发出去的程序本体必须是 `shell/`（WPF），**不是 `shell-lite/`**（托盘壳没有配置界面）。
- 任何给 Windows PowerShell 5.1 的脚本必须带 **UTF-8 BOM**（含中文正则的检查脚本）；无 BOM 会按 ANSI 读，中文永远匹配不到。

## 常见大坑（完整版见 `.dsh/memory.md`）

- 上游 v0.23 的接缝/坑：长路径、`stage_repository`、镜像补丁、dashboard 中文、插件启用、上游安装器退出码、bundle 缺 `main`、`pm install` 换 venv、GBK 乱码。
- WPF：窗口级资源不能跨窗口引用；不用系统 `MessageBox`（统一 `AppDialog`）；向导尺寸只能在 `MainWindow` 构造里设。
- 安装超时只能按「停滞」判定，不能按总时长。
- 提交：`.dsh/`、`build/`、密钥不进库；提交署名 `Prom1seCN <208032284+Prom1seCN@users.noreply.github.com>`。
