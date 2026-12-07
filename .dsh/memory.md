# HerMemory 项目记忆

面向下一个在本仓库干活的 agent。只写**已验证的事实**与**必须知道的坑**；业务背景看 README / docs / CHANGELOG。
过时的内容直接删——这份文件只描述**现在**。

## 一句话

Hermes Agent（上游内核，MIT）的**中文发行版**：Windows 单个 `Setup.exe` 图形安装，国内有网、**不需要代理**就能装完；
界面是 WPF 窗口（六宫格主界面 + 应用内对话），主通道是微信。核心卖点：**记忆是明文文件，可见、可改、可带走**。

## 现状（版本 0.3.0）

| 项 | 值 |
|---|---|
| 程序版本 | `0.3.0`（`shell/HerMemory.csproj` 的 `<Version>`） |
| 内核 | Hermes **v0.23.0** = commit `2bd378ed1b8d6bf2192cb26e0a55ff3091e6bd19`（仓库根 `hermes-agent.upstream-commit`） |
| 安装包 | `HerMemorySetup.exe` **461,235,210 B**，sha256 `a040bb5315e127263d5ff0beed0fc7592fb907be631459f712466d61542f268a` |
| 程序本体 | `HerMemory.exe` **73,019,432 B**（自包含单文件） |
| 沙盒验收 | 全新 Windows Sandbox 从零装通：**安装段 5 分 14 秒**，连点完成 → 起程序 → 自检合计 **6 分 17 秒**；`--selftest` = `SUMMARY pass=16 fail=0`；`dist-webapp` 落位 **1077** 个文件 |
| 产物位置 | NAS `/home/hcn/build-app/release/HerMemorySetup.exe`；PC `C:\Users\HCN\Downloads\Setup.exe`（同一个 sha256） |
| 沙盒证据 | PC `D:\hm-sb\run4\`：`drive.log`（点击+心跳）、`install.log`、`hm-selftest.log`、`shot-*.png` |
| 代码 | GitHub `Prom1seCN/HerMemory` `main`；安装包对应的代码提交是 `fcde5d4`（之后的提交只改文档） |

**下一版要先看的待办**：代码签名（现在 SmartScreen 必拦一次）；体积 461 MB（ffmpeg 162 MB 无国内镜像，只能随包）；
GitHub Release 上传（NAS 无 `gh` CLI 也无 token，只能由有 token 的一侧做）；真机「陌生人试跑」尚未做过（沙盒 ≠ 陌生人）。

## 三层结构

1. 上游内核 `NousResearch/hermes-agent`，pin `v0.23.0`（见上）。
2. 发行层 `install.ps1` / `install.sh`：铺 vault、五个记忆文件、软链注入、皮肤、配置键、国内镜像补丁。
3. 外壳 `shell/`：WPF 单文件 exe（`SetupMode=false` → 程序本体；`SetupMode=true` → 安装器，内嵌本体 + payload）。

数据主权：vault 里的 md 经符号链接/junction 挂到注入槽位
（`SOUL.md` → `$HERMES_HOME/SOUL.md`，`AGENTS.md` → `~/.hermes.md`，`memories/` → vault 的 memory 目录）。

## 接缝清单（上游契约，升级内核时逐条核对）

| 位置 | 契约 |
|---|---|
| `$HERMES_HOME/bin/hermes.exe` | 上游 `Publish-UserCommand` 发布到这里；`HermesCtl.HermsExe` 依赖它 |
| `scripts/upstream-install.{ps1,sh}` | vendored 上游安装器（v0.23.0 原文），升级 pin 时整份替换 |
| `plugins/platforms/weixin/adapter.py` | 微信平台（**0.23 从 `gateway/platforms/weixin.py` 搬过来**）；`scripts/weixin_qr_login.py` 双路径兜底 |
| `qr_login(hermes_home, *, bot_type, timeout_seconds)` | `scripts/weixin_qr_login.py` 直调 |
| `get_hermes_home()/"memories"` | `agent/learning_mutations.py` 硬编码，vault 注入靠它 |
| `hermes config set/get/unset` | 记忆档位、`display.*`、`gateway.message_timestamps.enabled` |
| `hermes backup --output/-o` | `export.sh` 与 GUI 一键导出 |
| `hermes gateway install/status/start/stop` + `HERMES_GATEWAY_INSTALL_*` | 网关服务与自启 |
| `hermes pm install --extra messaging` | 微信通道依赖 |
| `hermes plugins enable hermemory` | 面板扩展插件（`dashboard-ext/`）必须显式启用才挂载后端 |
| 皮肤 YAML | **顶层必须有 `name:`**，否则整份皮肤被静默丢弃 |

## 出包（顺序错了会出一个"看起来成功"的坏包）

安装器**内嵌的是磁盘上的 `build/app/HerMemory.exe`**（csproj 的 `SetupApp`），不是当场编译的产物：

```bash
export PATH=/home/hcn/.dotnet-linux:$PATH DOTNET_CLI_HOME=/home/hcn/.dotnet-cli
cd /home/hcn/Projects/HerMemory
dotnet restore shell/HerMemory.csproj -r win-x64 -p:EnableWindowsTargeting=true
dotnet publish shell/HerMemory.csproj -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true -p:Version=0.3.0 \
  -p:IncludeSourceRevisionInInformationalVersion=false -p:EnableWindowsTargeting=true \
  --no-restore -p:SetupMode=false -o build/app          # ① 程序本体（≈45 秒）
dotnet publish shell/HerMemory.csproj ... -p:SetupMode=true -p:AssemblyName=HerMemorySetup \
  -o /home/hcn/build-app/setupN                        # ② 安装器（≈70 秒，同一条命令换 -o）
```

- **漏掉 ①** 会把上一次的本体打进包里：Setup.exe 体积几乎不变，但装出来的程序是旧代码。
  **验收硬指标：装完 `--selftest` 必须 `SUMMARY pass=16`**；少于 16 就是打包顺序错了。
- 任何一次**不带 `-r win-x64`** 的 `dotnet build` 都会把 `shell/obj/project.assets.json` 覆盖掉，
  之后 `--no-restore` 的 publish 报 `NETSDK1047`。改完代码 build 检查可以，出包前必须重新 `restore -r win-x64`。
- NAS 就能出包（`/home/hcn/.dotnet-linux`，SDK 8.0.426）。**不要再用 PC 构建**——两边仓库不同步，
  容易拿旧代码打包。
- `build/minimal/`（随包素材，346 MB）要有：`hermes-agent.bundle`、`hermes-agent.commit`、`uv.exe`、`uv.version`、
  `python.json`、`runtime.json`、`artifacts/`（ffmpeg 162 MB + uv zip 15 MB + ripgrep 1.8 MB，文件名就是 sha256）、
  `pm-wheelhouse/`、**`dist-webapp/`（1077 个文件）**。这些由 `build-offline.ps1`（PC 上）产出，NAS 上是复用现成产物。
- `build-release.ps1` 会重新生成 `build/payload.zip`（≈301 MiB，把 minimal 整个压成一个资源）；
  csproj 的 `HmPayloadZip` 只要发现这个文件就只嵌它一个，逐文件内嵌的 BundledAsset/RuntimeArtifact/PmWheel 全部让路。
- 出包前跑 `scripts/check-privacy.ps1`：随包源码不得出现构建机用户名。

## 沙盒验收（唯一能跑真安装的地方）

PC `D:\hm-sb\`：

- `test.wsb`：`in\`（只读，放 `Setup.exe`）→ `C:\hm\in`；`out\`（可写）→ `C:\hm\out`；
  `<Networking>Enable</Networking>`、`<MemoryInMB>8192</MemoryInMB>`；`LogonCommand` 跑 `out\boot.ps1`。
- `boot.ps1`：`schtasks /Create /RL HIGHEST /IT` 起 `drive.ps1`——ssh 落在 **Session 0 没有桌面**，必须这样进 Session 1。
- `drive.ps1`（**必须带 UTF-8 BOM**，否则 PS5.1 按 GBK 读中文 → 解析失败 → 任务静默失败）：
  用 UIA 按 `Name` 点按钮，每 20 秒心跳、每 30 秒把 `%LOCALAPPDATA%\hermes\logs\install.log` 拷出来；
  完成后自动跑 `--selftest`、抓截图与 UIA 树。
- 按钮：欢迎页「开始安装」→ 位置页**也叫「开始安装」**（内存里是 `BtnLocStart`，已装过的机器上叫「继续安装」）
  → 安装页（标志是出现「中止安装」）→ 完成页「完成」。按文字点要连点两次同名按钮。
- 耗时：从零到完成页 **5 分 14 秒**，连点完成→起程序→自检合计 **6 分 17 秒**
  （chromium 172 MB 走 npmmirror，ffmpeg/ripgrep 走随包）。
- **宿主机开着 Clash/v2ray 时沙盒会断网**：代理设置被带进沙盒，但沙盒里没有代理进程 → `10061`。测前先关代理。
- **宿主机截图拍不到沙盒画面**（VM 表面是硬件加速层），要看界面只能靠驱动在 VM 内截图。
- `HERMES_HOME` 必须在 VM 本地盘（默认 `C:\Users\WDAGUtilityAccount\AppData\Local\hermes` 即可），
  **绝不能放 `C:\hm\out` 这类宿主映射目录**：映射走 RDP 通道，venv 几万个小文件慢一到两个数量级，看起来像卡死。
- 驱动脚本写日志要自己开文件句柄（`Add-Content`），别用 `Start-Transcript` 去抢同一个文件。

## 国内网络（无梯子安装）

| 下载物 | 来源 | 备注 |
|---|---|---|
| git / CPython / node | npmmirror 二进制 CDN `/-/binary/{git-for-windows,python-build-standalone,node}/<tag>/<file>` | 12.4 MB/s |
| Python 依赖 | 清华 PyPI（安装时改写 `uv.lock` 里的 pythonhosted 主机，备份 `uv.lock.hm-orig`） | 探针失败也照改，失败再恢复 |
| npm | `npm_config_registry=https://registry.npmmirror.com` | |
| chromium | npmmirror | 172 MB，约 4 MB/s |
| **ffmpeg(162 MB) / ripgrep / uv** | **随包**（`build/minimal/artifacts/`，按 `runtime.json` 原名落位） | ffmpeg 没有任何可用的国内镜像 |

- **IPv6 是隐藏的坑**：`hermes-assets.nousresearch.com` 有 AAAA，Windows 上先走 IPv6 → TLS 握手 25 秒超时。
  `Enable-Ipv4First` 给 `pm/downloader.py` 打 `IPV4_FIRST` 补丁；`Enable-MirrorFirst` 把 `pinned_source`
  改成国内优先、hermes-assets 兜底（`# DOMESTIC_FIRST`）。日志里出现少量 `network request failed (10061)`
  是兜底源被挡，正常。
- **PM 下载缓存契约**：`<HERMES_HOME>\tools\fetch-<sha256>\<原始文件名>`。PM 的 `extract()` **只看后缀**
  决定解包方式，改名成 `artifact.bin` 会让 node/python/ripgrep 全报 `unsupported archive`。
- **引导 Python 不联网**：`install.ps1` 把随包 CPython 解压成 uv 受管布局
  `<HERMES_HOME>\python\cpython-3.14.7-windows-x86_64-none`，再设 `UV_PYTHON_INSTALL_DIR` + `HERMEMORY_BOOTSTRAP_PYTHON`。
- **代理自愈**：安装器开跑前探 `HTTP(S)_PROXY`/`ALL_PROXY` 端口，连不上就摘掉（Clash 退出后残留变量会让每次连接 10061）。
- 体量已经压不动：ffmpeg 的 zip、git bundle、程序本体本来就压过，zip 内嵌只省 uv 那点零头。
  **不把 ffmpeg 移出包**（用户裁决：开源项目不替使用者出带宽）。

## 上游 v0.23 的坑

1. **长路径**：PM 把插件目录整棵拷进 workspace，路径超 260 字符 → `shutil.Error [WinError 3]`。
   安装器开头必须设 `HKLM\...\FileSystem\LongPathsEnabled=1`（已在 `install.ps1`）。
2. **`stage_repository` 对官方 repo 默认装最新 stable**：必须继续传 `--commit` + `HERMES_REPO_URL`，否则装成 main。
3. **git-for-windows 也要走 npmmirror**：`patch_pm_mirror.py` 的 `_domestic()` 必须同时覆盖 node / python / git-for-windows。
4. **dashboard 语言包是构建期打包的**：上游 zh 缺 114 键，`scripts/patch_dashboard_zh.py` + `dashboard-zh-extra.json`
   在构建前补齐并把默认语言改成 zh（补丁后 zh 772 键）。
5. **dashboard 扩展是运行期 drop-in**：主题 YAML 放 `~/.hermes/dashboard-themes/`；UI 插件 `manifest.json` + JS bundle；
   后端 `plugin_api.py` 挂 `/api/plugins/<name>/`。**但用户插件的后端只对 `plugins.enabled` 里的插件挂载**
   → 安装器执行 `hermes plugins enable hermemory`。
6. **上游安装器正常结束不 `exit 0`**：`& $up` 后读 `$LASTEXITCODE` 拿到的是最后一条原生命令的残值，
   必须用独立子进程（`powershell.exe -File ...`）的退出码判成败。
7. **bundle 缺 `refs/heads/main` 就装不上**：浅克隆是分离 HEAD，必须 `git branch -f main HEAD` 再
   `git bundle create ... main --tags`。完整历史 1.1 GB 不能随包。
8. **`hermes pm install --extra messaging` 会换一代 venv**：facts.json 指向新 generation，取解释器必须读 facts.json。
9. **中文乱码**：上游把 uv 的 stderr（UTF-8）按 GBK 解码 → 「整菱跫議鍙ｆ湇鍔…」。修法：`install.ps1` 与
   `scripts/upstream-install.ps1` 在 `[Console]::IsOutputRedirected` 时把 `[Console]::OutputEncoding`/`$OutputEncoding`
   设 UTF-8；`Invoke-Logged` 的 `Invoke-Native` 加 `-Utf8Output`。**编码头必须写在 `param()` 之后**。
10. **任何给 PC 写的 PowerShell 脚本都必须带 UTF-8 BOM**（含检查脚本）：无 BOM → PS5.1 按 ANSI 解码，
    中文正则永远匹配不到。

## WPF 外壳（`shell/`）

- **发出去的程序本体必须是 `shell/`（WPF），不是 `shell-lite/`（托盘壳）**。`shell-lite` 没有
  `ShowSetup`/`PageSetup`，装完只有托盘图标，用户无处填 API、无处扫码，微信永远不通。
- 窗口：主界面 **880×620**；安装向导（`AppPaths.IsSetup`）**940×720**。
  **向导尺寸只能在 `MainWindow` 构造的 `if (AppPaths.IsSetup)` 里设**——安装器走
  `App.OnStartup → ShowWizard() → new MainWindow()`，**不经过** `GoWelcome()`；设置在 GoWelcome/ShowSetup 里没用。
  620 高时「安装位置」页第二个勾选项会被裁在滚动区下边缘，不滚的人以为没这个选项。
- **窗口级资源不能跨窗口引用**：`SectionLabel`/`PageTitle`/`Body`/`Hint`/`PageHeadRule` 定义在
  `MainWindow.xaml` 的 `<Window.Resources>`。新窗口引用它们编译能过、运行时 `InitializeComponent()` 抛
  `XamlParseException`。独立窗口只用 `App.xaml` 的令牌与按钮样式，或内联属性。
- **不要用系统 `MessageBox`**：统一 `AppDialog`（`Info/Warn/Error/Confirm/Ask3`，顶部 3px 语义色条，
  owner 传 null 自动找当前可见窗口）。当前代码里 `MessageBox` 已清零。
- 项目同时 `UseWPF` + `UseWindowsForms`：`Color`/`FontFamily`/`Brushes`/`KeyEventArgs`/`Button`/`Application`
  都有两份，新文件加别名（`using Application = System.Windows.Application;` 等）。
- `Timeline.DesiredFrameRate` **不是附加属性**，写在 `Grid` 上会 `XamlParseException`。
- 动画只用 `Opacity` + `RenderTransform`（不触发重新布局）；`FitToWorkArea()` 在 `Loaded` 里按工作区收缩并重新居中。
- `--selftest`（隐藏参数）：遍历 14 个页面 + Toast + **真开一次 `DocsWindow`**，写 `%TEMP%\hm-selftest.log`，
  共 16 项，结束自动退出。**发布前必跑，且必须 `pass=16 fail=0`**（页面遍历覆盖不到独立窗口的 XAML）。
- `--selftest-chat`：真起 `ChatWindow`，14 秒后读 `document.title` / 节点数 / `body.innerText` 长度。
- 深浅色：语义令牌在 `shell/App.xaml`（默认浅色）与 `shell/Theme.cs`（整体替换同名键）。新增键必须两处同时加。
  深色下强调色是亮青 `#22D3EE`，按钮文字要用 `OnAccent`。
- 品牌头像是**双菱叠影**矢量（两个 Polygon + `LogoBack`/`LogoFront`），不要拿别的图形替代。

## 应用内对话（WebView2 + Hermes webapp）

- **不自己写聊天 UI**：Hermes `apps/desktop` 的 `dist-webapp` 就是官方 Desktop 同一套界面
  （React + `@assistant-ui` + streamdown，会话/流式/工具卡片/审批全在）。重写只会是低配版。
- 落点 `%LOCALAPPDATA%\hermes\hermes-agent\apps\desktop\dist-webapp`；没有它，9120 在听但返回 **404**，
  `hermes webapp` 也不会自动修——`install.ps1` §2.56 负责铺（源是 `build/minimal/dist-webapp`）。
- **loopback 才免登录**：`webapp.host` 缺省 `127.0.0.1`；写 `0.0.0.0` 就会要 dashboard 凭据，表现为登录页。
- **裸地址打不开**：webapp 唯一入口是 `hermes webapp --no-open --skip-build` 打印的一次性签入链接（60 秒 TTL），
  兑换后种 cookie。`ChatWindow.MintLaunchUrlAsync()` 就是解析这行 URL。
- `ChatWindow` 的失败面都要有交代：Gateway 没起 → **自己拉起**并显示进度；端口在听但 404 → 说「对话界面组件缺失」；
  没有 WebView2 运行时 → 退回系统浏览器打开同一地址；页面里外链 → 交给系统浏览器。
- `dist-webapp` 只能用现成产物：重建 `node apps/desktop/scripts/build-webapp.mjs` 要求 **Node ≥ 26**，
  NAS 是 24.21 会报 `violates >=26`。

## 安装三种场景

| 场景 | 判定 | 行为 |
|---|---|---|
| 全新 | 无 `bin\hermes.exe` | 完整安装 |
| 旧版 HerMemory | `hermes --version` ≠ 0.23.0 | 升级内核；备份 `config.yaml`/`.env`；**重建网关任务**（旧任务指向旧 venv） |
| 已有 Hermes | 同上且无 `.hermemory-install-state` | 接管同一数据目录，加记忆库与皮肤，保留配置/会话/技能 |

- 已有版本**比 pin 新则中止**（不降级）。
- 重装/升级同版本内核时 `install.ps1` 直接跳过内核段，只补文件与配置；位置页三个路径框只读、按钮是「继续安装」。
- 并存安装靠位置页改「数据存储位置」（不同 HERMES_HOME）；同一微信号只能绑一台。
- **卸载要清五处**：`Program Files\HerMemory`、`%LOCALAPPDATA%\hermes`、`%USERPROFILE%\vault`、
  `%LOCALAPPDATA%\HerMemory`（`setup_done` 标记）、注册表卸载项 + `Hermes_Gateway` 计划任务。
  漏掉 `%LOCALAPPDATA%\HerMemory` 会让程序以为配置已完成、跳过引导。
- **位置三件**（首次安装可选，装完固定）：程序安装位置 / 数据存储位置 / **AI记忆位置**（= vault）。
  唯一来源 `AppPaths.VaultDir`（`HKCU\Software\HerMemory\VaultDir`）；非默认位置时 `install.ps1` §4.7 会把
  文档与 `AGENTS.md` 里的 `~/vault` 替换成真实路径。
- **安装与配置分家**：`Setup.exe` 只装（预检 → 位置 → 安装 → 完成）；API、微信、第一句话全在程序本体的
  `PageSetup` 三步骤向导里（「设置 → 配置向导」可重进），完成标记在 `%LOCALAPPDATA%\HerMemory\ui-state.json`。
- 程序本体由 Setup 释放到 `Program Files\HerMemory`；`install.ps1` 只装内核与运行时，不铺程序本体。

- **安装超时只能按「停滞」判定，不能按总时长**：整条链要下约 2.4 GB（git/CPython/Node/依赖/chromium 172 MB），
  家用宽带 1–2 MB/s 就是 20–40 分钟。曾经是"整条链 30 分钟"硬上限，结果进度条还在动就被杀
  （真实装机在 chromium 96% 处命中）。现在：连续 10 分钟没有任何输出才终止，硬上限 120 分钟。
- 超时/失败后点「重新安装」会跳过已完成步骤并续传，实测能装完（同学装机第二次成功）。

## Linux / NAS 安装

没有桌面程序，也没有单文件安装包：`git clone` 仓库 → `bash install.sh`（交互）或
`HERMEMORY_HEADLESS=1 bash install.sh`（无交互，装完自己跑 `hermes model` / `hermes gateway setup`）。

- **内核钉法**：Linux 走 clone，必须用仓库根 `hermes-agent.upstream-commit`（真实上游 sha）。
  随包的 `hermes-agent.commit` 是**快照提交**，GitHub 上不存在，Linux 用它会装成 main 最新版。
- **国内镜像**：`scripts/patch_pm_mirror.py` 在 pm install 前改写 `pm/artifact_mirror.py`（`_domestic()` +
  `# DOMESTIC_FIRST`）与 `pm/downloader.py`（`IPV4_FIRST`），与 Windows 同一套逻辑；node/CPython 走 npmmirror，
  **uv 与 ffmpeg 仍从 GitHub 取**（Linux 不随包）。
- **图形库**：`cua-driver` 依赖 X11/GL：`libxi6 libxtst6 libxkbcommon0 libxkbcommon-x11-0 libgl1 libegl1
  libgbm1 libdrm2`；headless 服务器要么先装，要么 `HERMEMORY_SKIP_COMPUTER_USE=1`，事后
  `hermes pm install cua-driver` 补。
- **坑**：`set -euo pipefail` 下 `x="$(grep ... | head -1 | ...)"` 在 grep 无匹配时会让整个脚本**静默退出**，
  这类赋值要带 `|| true`。
- 运维文档 `docs/LINUX.md`，微信/终端命令 `docs/COMMANDS.md`。

## 其它模块

- **记忆编辑器** `shell/MemoryEditorWindow`：五个记忆文件 + 编辑 + 预览；保存走「临时文件 + File.Replace」，
  UTF-8 无 BOM；保存前比对 `(长度, mtime)` 发现外部改动。
- **Markdown 渲染** `shell/MarkdownPreview.cs`：手写 Markdown → FlowDocument，零 NuGet 依赖。
  `DocsWindow`（使用说明）复用同一套渲染，只读。行内强调只能用颜色不能用字重（汉字假粗体会重影）。
- **记忆时光机** `shell/MemoryHistory.cs` + `HistoryWindow`：仓库在 `%LOCALAPPDATA%\HerMemory\history`
  （不在 vault，避免被同步工具带走），`--git-dir/--work-tree` 指向 vault，只跟踪 `HerMemory/memory/`。
- **体检** `shell/HealthCheck.cs`：九项本地检查，每项带修复动作。内核是否可用看 `hermes --version` 退出码。
- **每日新对话** `scripts/hermemory_daily_new.py`：调内核 `SessionDB.promote_to_session_reset()`，
  由 `hermes cron create ... --script ... --no-agent` 定时；默认关闭，状态存 `HKCU\Software\HerMemory`。
- **导出** `export.sh` + GUI「一键导出」：走 `hermes backup`，含 history，剔除密钥。
- **托盘轮询纪律**：10 秒级轮询只许走 `HermesCtl.ProbeState()`（纯本地读 pid + `gateway_state.json`），
  **不许调 `hermes` CLI**——一次 `hermes gateway status` 要起 50+ 插件、存活 6 秒、还建一个 conhost。

## 产品边界（用户裁决，别再动）

- **不做同步引导**。vault 统一叫「记忆库」。WebDAV 相关内容已全部移除（文档、体检项、`HermesCtl.WebDavRunning`）。
- **微信是主通道**，app 内对话是备胎/验收/驾驶舱入口。
- **「陌生人试跑通」之前不加新功能**。
- 不替使用者出带宽：ffmpeg 必须随包。

## 本机环境速查

- NAS（Debian，用户 `hcn`）：代码 `/home/hcn/Projects/HerMemory`；dotnet `/home/hcn/.dotnet-linux`（SDK 8.0.426）；
  `~/.hermes`、`~/hermes-agent*`、`~/vault` 是另一个 agent 的领地，**只读**。
- PC（`ssh pc`，`HCN@100.64.0.4`）：安装验证机。`D:\hm-sb` 是沙盒夹具。
  `D:\Projects\HerMemory` 是与 NAS **不同步的旧副本**，不要在那里出包。
  SSH 落在 Session 0（无桌面），GUI 必须靠计划任务 `/IT` 进 Session 1。
