using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;

namespace HerMemory
{
    public partial class MainWindow : Window
    {
        // —— 路径与环境 ——
        private string? _repoRoot;                    // 含 install.ps1 的发行版根目录
        // 与 HermesCtl.HermesHome 保持**同一处实现**。此前这里自己又读了一遍进程环境变量，
        // 等于两个判据并行——一旦只给其中一处加修正（如"进程环境块看不见刚写入的 User 变量"），
        // 同一进程里就会出现"位置页按 A 判、启动子进程按 B 传"的分裂。这里只做转发。
        private string HermesHome => HermesCtl.HermesHome;
        private string VaultDocs => AppPaths.VaultDocsDir;
        private string? _answersPath;                 // 本次静默安装的答案文件（成功后删除）
        private string? _provBase, _provModel;
        // 参数页确认后暂存、等「安装位置」页确认再启动安装（两页之间要保持已填内容）
        private string _pendTier = "1", _pendUrl = "", _pendKey = "", _pendModel = "";
        private int _pendMem, _pendUser;
        private string? _pendAppDir;                  // 程序本体的落地目录（只有安装器形态会给）
        private string? _pendVaultDir;                // 记忆库位置（首次安装可选；已装则沿用现值）
        private bool _pendAutoStart = true;           // 安装时选择的「开机自动启动」
        private bool _pendHeavyTools = true;          // 安装时选择的「浏览器与电脑操作」（v0.22 双形态）
        private bool _autoStartChosen;                // 本会话里用户是否真的在向导中做过这项选择
        private bool _gwWasRunning;                    // 升级前网关是否在跑（装完要给人恢复回去）
        private bool _shellOk = true;                 // 安装收尾是否真的落地了程序文件（供完成页如实报错）
        private bool _shellExtrasOk = true;           // 快捷方式 / 自启 / 卸载项是否也都写成功（完成页据此区分“装上了”和“装全了”）
        private int _installStage = 1;                // 当前/最近一次跑的阶段：1=安装 2=配置（重试按钮据此回对页）
        private CancellationTokenSource? _qrCts;
        private System.Windows.Threading.DispatcherTimer? _tipTimer;

        /// <summary>托盘模式：默认开主界面（日常页），X 询问最小化/退出。</summary>
        public bool HomeMode { get; set; }
        /// <summary>托盘菜单"退出"置位：跳过最小化询问，真退出。</summary>
        public static bool ReallyExit;

        /// <summary>本程序 exe 路径。单文件发布下 Assembly.Location 恒为空字符串（IL3000），只能用 ProcessPath。</summary>
        private static string SelfPath => Environment.ProcessPath ?? "";

        /// <summary>版本号（显示在首页）。构建时由 `-p:Version=` 写入程序集，这里是唯一读取口——
        /// 安装包文件名因此固定为 Setup.exe（用户裁决：不带版本后缀），版本靠界面体现。</summary>
        private static string AppVersionText
        {
            get
            {
                try
                {
                    var v = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
                    return v != null ? "版本 v" + v.ToString(3) : "";
                }
                catch { return ""; }
            }
        }

        public MainWindow()
        {
            InitializeComponent();
            // 托盘菜单改主题时，窗口里的开关要跟着动（Theme.SetDark 是两边共用的入口）
            Theme.Changed += OnThemeChanged;
            // 任务栏图标：从嵌入资源流加载（不走 pack URI——单文件/安装器形态下曾静默失败退回过小图标）。
            try
            {
                using var iconStream = System.Reflection.Assembly.GetExecutingAssembly()
                    .GetManifestResourceStream("app-taskbar.ico");
                if (iconStream != null)
                    Icon = System.Windows.Media.Imaging.BitmapFrame.Create(
                        iconStream,
                        System.Windows.Media.Imaging.BitmapCreateOptions.None,
                        System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
            }
            catch { }
            // 标题栏保持纯名字（用户定：不显示构建时间戳）
            AppVersion.Text = AppVersionText;
            // 开关状态等 Loaded 再写：ControlTemplate 还没实例化时写 IsChecked，
            // Checked 事件里的 Storyboard 找不到模板内的名字（nightBg 等），会直接抛异常。
            // _themeUiReady 用来吃掉"启动时同步状态"这一次 Checked 事件。
            // 安装器形态必须一眼可辨：桌面上可能同时躺着安装包与已装好的程序，
            // 标题都叫 HerMemory 会让人分不清自己在跟哪一个打交道。
            if (AppPaths.IsSetup)
            {
                // 安装向导比主界面高：620 会把「安装位置」页的第二个勾选项裁在滚动区下边缘
                //（沙盒截图实测，2026-11-27）。这里必须设——安装器走的入口是 App.ShowWizard()
                // → new MainWindow()，不经过 GoWelcome()，所以只在 GoWelcome 里设是没用的。
                try { Height = 720; Width = 940; } catch { }
                Title = "HerMemory 安装程序";
                // 安装器不提供卸载入口——卸载是已安装程序的事，由它从「设置 → 应用」发起
                BtnWelcomeUninstall.Visibility = Visibility.Collapsed;
                // 同理：重置 AI 是已安装程序的管理职能，安装器里一并隐藏
                BtnResetAi.Visibility = Visibility.Collapsed;
            }
            Loaded += (_, _) =>
            {
                FitToWorkArea();
                PlayWindowIntro();
                ChkDark.IsChecked = Theme.IsDark;
                _themeUiReady = true;
                ApplyGirlIcon();
                Theme.ApplyTitleBar(this);   // 右上角女孩图标：随主题（Assets 为相对路径，用绝对资源文件流加载）
                if (SelfTest) { _ = RunSelfTestAsync(); return; }
                if (SelfTestChat) { _ = RunChatSelfTestAsync(); return; }
                if (HomeMode) GoHome();
                else RunPrecheck();
                // 更新检查只在程序本体里做：安装器不该在装系统时还去问"有没有新版"。
                if (!AppPaths.IsSetup) _ = CheckUpdatesAsync();
                // 网关服务任务：新装（安装器不再注册）与老装（任务被删）都在这里补一次。
                if (!AppPaths.IsSetup) _ = EnsureGatewayServiceAsync();
            };
        }

        // ================= 隐藏自检（--selftest） =================
        // 只有带参数才启动，正常路径零开销。用途：无人值守遍历所有页面，
        // 验证 XAML 能加载、入场动画不抛异常、切页不崩。结果写临时目录的文本文件。
        private static readonly bool SelfTest =
            Environment.GetCommandLineArgs().Any(a => string.Equals(a, "--selftest", StringComparison.OrdinalIgnoreCase));

        private static readonly bool SelfTestChat =
            Environment.GetCommandLineArgs().Any(a => string.Equals(a, "--selftest-chat", StringComparison.OrdinalIgnoreCase));

        /// <summary>对话窗口自检：WebView2 初始化是唯一无法靠编译发现、也无法靠 xaml 遍历覆盖的一环，
        /// 必须真起一个窗口加载一次才知道成不成。</summary>
        private async Task RunChatSelfTestAsync()
        {
            var log = new StringBuilder();
            try
            {
                var w = new ChatWindow();
                w.Show();
                await Task.Delay(14000);
                log.AppendLine("CHAT " + await w.DiagnosticsAsync());
                w.Close();
            }
            catch (Exception ex) { log.AppendLine("CHAT FAIL: " + ex.GetType().Name + " " + ex.Message); }
            log.AppendLine("SUMMARY done");
            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "hm-chat-selftest.log"), log.ToString(), new UTF8Encoding(false)); } catch { }
            App.RequestExit();
        }

        private async Task RunSelfTestAsync()
        {
            var log = new StringBuilder();
            var pages = new[]
            {
                "PageHome", "PageMemory", "PageSettings", "PageApi", "PageApiHelp",
                "PageHealth", "PageCommands", "PageWeixin", "PageSetup",
                "PageWelcome", "PageParams", "PageLocation", "PageUninstall", "PageDone",
            };
            var pass = 0;
            var fail = 0;
            foreach (var name in pages)
            {
                try
                {
                    ShowPage(name);
                    await Task.Delay(260);          // 等入场动画跑完，动画期内的异常才会落在这里
                    log.AppendLine($"PASS {name}");
                    pass++;
                }
                catch (Exception ex)
                {
                    log.AppendLine($"FAIL {name}: {ex.GetType().Name} {ex.Message}");
                    fail++;
                }
            }
            try { ShowToast("自检", ToastKind.Success); await Task.Delay(600); log.AppendLine("PASS toast"); pass++; }
            catch (Exception ex) { log.AppendLine("FAIL toast: " + ex.Message); fail++; }
            // 独立窗口的 XAML 不能被页面遍历覆盖：DocsWindow 就因为引用了 MainWindow 的窗口级
            // 资源（SectionLabel）在运行时才炸。这里真开一次，让它自己证明。
            try
            {
                var dw = new DocsWindow();
                dw.Show();
                await Task.Delay(1200);
                dw.Close();
                log.AppendLine("PASS docs-window");
                pass++;
            }
            catch (Exception ex) { log.AppendLine("FAIL docs-window: " + ex.GetType().Name + " " + ex.Message); fail++; }

            log.AppendLine($"SUMMARY pass={pass} fail={fail}");
            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "hm-selftest.log"), log.ToString(), new UTF8Encoding(false)); } catch { }
            App.RequestExit();
        }

        /// <summary>小屏兜底：窗口比系统工作区还高/宽时（1366×768 开 125% 缩放就是典型），
        /// 按工作区收一收。页面宿主带纵向滚动，收小之后内容仍然够得着，不会把底部按钮切掉。</summary>
        private void FitToWorkArea()
        {
            try
            {
                var wa = SystemParameters.WorkArea;
                var changed = false;
                if (wa.Height > 200 && Height > wa.Height - 12) { Height = Math.Max(520, wa.Height - 12); changed = true; }
                if (wa.Width > 200 && Width > wa.Width - 12) { Width = Math.Max(720, wa.Width - 12); changed = true; }
                if (changed)
                {
                    // 改完尺寸要重新居中，否则窗口会从原来的左上角往下长，底边跑到工作区外面。
                    WindowStartupLocation = WindowStartupLocation.Manual;
                    Left = wa.Left + Math.Max(0, (wa.Width - Width) / 2);
                    Top = wa.Top + Math.Max(0, (wa.Height - Height) / 2);
                }
            }
            catch { }
        }

        /// <summary>启动后静默问一次 GitHub 最新 release。失败（断网、仓库还没发版）一律当没有新版，
        /// 不弹窗、不重试、不影响任何功能。</summary>
        private async Task CheckUpdatesAsync()
        {
            try
            {
                var cur = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);
                var latest = await UpdateCheck.LatestAsync();
                if (latest is null || !UpdateCheck.IsNewer(latest.Value.Tag, cur)) return;
                await Dispatcher.InvokeAsync(() =>
                {
                    BtnUpdate.Content = "有新版本 " + latest.Value.Tag + " →";
                    BtnUpdate.Tag = latest.Value.Url;
                    BtnUpdate.Visibility = Visibility.Visible;
                });
            }
            catch { }
        }

        /// <summary>外部（托盘菜单）改了主题：同步开关位置与窗口图标，不重复写配置。</summary>
        private void OnThemeChanged(bool dark)
        {
            try
            {
                if (Dispatcher.HasShutdownStarted) return;
                Dispatcher.InvokeAsync(() =>
                {
                    if (ChkDark.IsChecked == dark) return;
                    var was = _themeUiReady;
                    _themeUiReady = false;                 // 防止 Checked 事件再调一次 SetDark
                    try { ChkDark.IsChecked = dark; } finally { _themeUiReady = was; }
                    ApplyGirlIcon();
                    Theme.ApplyTitleBar(this);
                    FlashForTheme();
                    if (PageHome.Visibility == Visibility.Visible) UpdateHomeStatus(_lastState);
                    RefreshHelpTheme();
                });
            }
            catch { }
        }

        private void BtnUpdate_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var url = BtnUpdate.Tag as string;
                if (!string.IsNullOrWhiteSpace(url))
                    Process.Start(new ProcessStartInfo(url!) { UseShellExecute = true });
            }
            catch { }
        }

        /// <summary>进入日常主界面：置 HomeMode、显示首页、刷新网关状态。
        /// 构造 Loaded 与完成页「完成」按钮共用（运行中切换不会自动触发 Loaded）。
        /// **安装器形态下不存在「日常界面」这一说**——它只是一个安装包，这里直接拒绝，
        /// 让任何调用路径都无法把它变成一份常驻程序（连带第二个托盘图标）。</summary>
        public void GoHome()
        {
            if (AppPaths.IsSetup) return;
            HomeMode = true;
            try { Height = 620; Width = 880; } catch { }
            // 没有 Key 一定先配置：卸载重装后 ui-state 可能还在，不能因为一个残留的"已完成"
            // 标记就跳过引导——那样用户会对着一个不会说话的 AI 发呆。
            if (!ApiConfigured() && !_setupSkipped) { ShowSetup(); return; }
            if (!UiState.SetupDone)
            {
                // 老用户升级上来时配置早就在了：直接标记完成，不打扰。
                var configured = false;
                try { configured = EnvHasWeixin(); } catch { }
                if (configured) UiState.SetupDone = true;
                else { ShowSetup(); return; }
            }
            ShowPage("PageHome");
            HomeFooter.Text = $"记忆库 {VaultDir} · 记忆文件 {Path.Combine(VaultDir, "HerMemory", "memory")}";
            _ = Task.Run(async () =>
            {
                var s = await Task.Run(() => HermesCtl.State());
                await Dispatcher.InvokeAsync(() => UpdateHomeStatus(s));
            });
        }

        /// <summary>安装成功：置为日常态（关窗走"最小化到托盘"），但停在完成页——点「完成」才进主界面。
        /// 安装器形态不置位：它装完即退出，日常态属于刚被释放到 Program Files 的那份本体。</summary>
        public void PrepareHome()
        {
            if (AppPaths.IsSetup) return;
            HomeMode = true;
        }

        // ================= 主界面（托盘模式日常页） =================

        /// <summary>回向导首页并重跑预检（本机已装时多步会自动跳过）。
        /// **唯一调用者是 App.OnStartup 的"运行时缺失/损坏"分支**——管理器窗口不再提供安装入口
        /// （2026-09-16 用户裁决：安装器与日常管理器分离，安装/修复是 Setup.exe 的事）。</summary>
        public void GoWelcome()
        {
            ShowFromTray();
            // 安装向导的默认高度：620 会把「安装位置」页的第二个勾选项裁在滚动区下边缘，
            // 不滚的人会以为没有「浏览器与电脑操作」这个选项（沙盒截图实测）。
            try { Height = 720; Width = 940; } catch { }
            ShowPage("PageWelcome");
            PrecheckStatus.Text = "正在检查环境……";
            PrecheckStatus.Foreground = Brush("#78909C");
            BtnStart.IsEnabled = false;
            RunPrecheck();
        }

        public void UpdateHomeStatus(string state)
        {
            // 过渡期：别把界面翻回旧状态（用户点了启动，几秒内轮询一定还会看到 stopped）。
            if (DateTime.UtcNow < _transitionUntil && state != _transitionTarget) return;
            if (state == _transitionTarget) _transitionUntil = DateTime.MinValue;
            _lastState = state;
            var statusText = state switch
            {
                "running" => "Gateway 运行中，AI 在线",
                _ => "Gateway 已停止，AI 离线",
            };
            if (HomeStatus.Text != statusText)
            {
                HomeStatus.Text = statusText;
                // 状态文案换字时淡入：直接替换会让一行字"啪"地跳变，淡入 200ms 就顺了。
                HomeStatus.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0.25, 1, new Duration(TimeSpan.FromMilliseconds(200))) { EasingFunction = EaseOut });
            }
            var running = state == "running";
            HomeStatus.Foreground = running ? Res("Ink") : Res("Muted");
            StatusDot.Fill = running ? Res("Success") : Res("Subtle");
            // 在线时该露脸的是「停止」，离线时才轮到「启动」：同屏永远只有一个主按钮。
            if (_uiRunning != running)
            {
                _uiRunning = running;
                HomeStart.Style = (Style)FindResource(running ? "GhostButton" : "AccentButton");
                HomeStop.Style = (Style)FindResource(running ? "AccentButton" : "GhostButton");
                // 状态点弹一下：颜色变化本身太细微，需要一次 1→1.5→1 的缩放把它"点亮"。
                var pop = new System.Windows.Media.ScaleTransform(1, 1);
                StatusDot.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
                StatusDot.RenderTransform = pop;
                var bounce = new DoubleAnimationUsingKeyFrames();
                bounce.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
                bounce.KeyFrames.Add(new EasingDoubleKeyFrame(1.55, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120))));
                bounce.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(340))));
                pop.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, bounce);
                pop.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, bounce);
            }
            if (running && !_pulseOn) { StartPulse(StatusHalo); _pulseOn = true; }
            else if (!running && _pulseOn) { StopPulse(StatusHalo); _pulseOn = false; }
            // 只刷新"当前正看着的那一页"。本方法会被托盘每 10 秒的轮询触发，而无差别刷新代价很大：
            // LoadMemoryLimits 要起两次 hermes CLI——更要命的是 hermes 调用全局串行，
            // 用户点的按钮会排在轮询发起的 config get 后面等锁，表现为"按下去几秒才反应"。
            if (PageMemory.Visibility == Visibility.Visible) LoadMemoryLimits();
            if (PageApi.Visibility == Visibility.Visible) UpdateCfgRegion(state);
        }

        /// <summary>启停/刷新期间的可见忙态：把按钮置灰 = 明确的"收到了、正在处理"。
        /// 旧实现只靠 _homeBusy 静默 return，用户看到的正是"按下去没反应"。</summary>
        private void SetHomeBusy(bool busy)
        {
            try
            {
                HomeStart.IsEnabled = !busy;
                HomeStop.IsEnabled = !busy;
                BtnRefresh.IsEnabled = !busy;
            }
            catch { }
        }

        private bool? _uiRunning;          // 上一次渲染时网关是否在线（决定哪个按钮是主按钮）
        private bool _pulseOn;             // 呼吸灯是否已在跑（托盘每 10 秒刷状态，重复 BeginAnimation 会让它每次重新起跳）
        private string _cfgState = "";
        private bool _cfgSaving;
        private string _lastState = "unknown";
        // 启停过渡：网关真正起来要几秒，这期间轮询会先看到"还没起来"。
        // 用目标态+截止时间挡住旧状态回填，界面只显示"正在启动/停止……"。
        private DateTime _transitionUntil = DateTime.MinValue;
        private string _transitionTarget = "";

        // —— API 设置页 · 模型状态机 ——
        // 修于 2026-09-10。原实现在"只改 url/key、未点获取列表"时 SelectedItem 为 null，
        // model.default 一个字都不写、提示里也没有模型后缀 → 换服务商后静默留下旧型号
        // （网关拿新地址请求旧型号必失败）；而安装期同一步是校验的（install.ps1：型号不在
        // 返回列表中即 Die），两条路径口径不一致。
        private bool _cfgLoading;                      // 回填中：抑制 CfgUrl.TextChanged 的失效判定
        private string _cfgDefaultModel = "";          // config 里的 model.default（进页回读）
        private List<string> _cfgModels = new();       // 已抓取的模型列表
        private string? _cfgListUrl;                   // 该列表对应的 API 地址（null = 无有效列表）

        /// <summary>模型接口配置区：字段恒可用（光标恒在）；保存时校验 Gateway 已停止。进页回显当前默认模型。</summary>
        private void UpdateCfgRegion(string state, bool load = false)
        {
            string baseHint = state == "stopped"
                ? "Gateway 已停止，可修改；保存后启动生效。"
                : "Gateway 运行中；修改可保存，保存后需停止再启动才生效。";
            CfgHint.Text = baseHint;
            if (load || (state == "stopped" && _cfgState != "stopped"))
            {
                _ = Task.Run(() =>
                {
                    var (url, _, key) = HermesCtl.GetModelCfg();
            if (key.Length == 0)
            {
                // 有些配置把明文 key 直接写在 model.api_key 里（不走 ${ENV} 引用）。
                // **必须读 config.yaml 原文**：`hermes config get` 对密钥做遮蔽，返回的是
                // "sk-a...a84f" 这种打码值，写进表单再保存就会把真 key 覆盖成打码串。
                try
                {
                    var cfgFile = Path.Combine(HermesHome, "config.yaml");
                    if (File.Exists(cfgFile))
                    {
                        var inModel = false;
                        foreach (var line in File.ReadAllLines(cfgFile))
                        {
                            var t = line.TrimEnd();
                            if (t.Length == 0 || t.TrimStart().StartsWith("#")) continue;
                            if (!line.StartsWith("  ", StringComparison.Ordinal)) { inModel = t.StartsWith("model:", StringComparison.Ordinal); continue; }
                            if (!inModel) continue;
                            var tl = t.TrimStart();
                            if (!tl.StartsWith("api_key:", StringComparison.Ordinal)) continue;
                            var v = tl.Substring("api_key:".Length).Trim().Trim('"').Trim('\'');
                            if (v.Length > 0 && !v.StartsWith("${", StringComparison.Ordinal)
                                && !v.Contains("...", StringComparison.Ordinal)) { key = v; }
                            break;
                        }
                    }
                }
                catch { }
            }
                    var def = "";
                    try { def = HermesCtl.Run("config get model.default", 20).Trim().Trim('"'); } catch { }
                    Dispatcher.Invoke(() =>
                    {
                        _cfgLoading = true;
                        try
                        {
                            CfgUrl.Text = url;
                            CfgKey.Text = key;
                        }
                        finally { _cfgLoading = false; }   // 回填期间不得触发"地址变更 → 列表失效"
                        var known = def.Length > 0 && def.Length < 80
                                    && !def.Contains("not set", StringComparison.OrdinalIgnoreCase);
                        _cfgDefaultModel = known ? def : "";
                        // 控件里先只放"当前默认模型"，让现值可见可保留；完整列表要点了「获取模型列表」才有
                        CfgSetModels(_cfgDefaultModel.Length > 0 ? new[] { _cfgDefaultModel } : Array.Empty<string>(), null);
                        CfgHint.Text = baseHint + (_cfgDefaultModel.Length > 0
                            ? $"当前默认模型：{_cfgDefaultModel}。"
                            : "当前未设置默认模型。");
                    });
                });
            }
            _cfgState = state;
        }

        /// <summary>装填模型下拉：优先保留原选择（须仍在新列表内），其次选中当前默认模型，都没有则不选。
        /// **绝不默认选中第一项**——旧实现 `SelectedIndex = 0` 会在"只想改 Key"时把默认模型静默换掉。</summary>
        private void CfgSetModels(IEnumerable<string> ids, string? forUrl)
        {
            _cfgModels = ids.Where(s => s.Length > 0).Distinct().ToList();
            _cfgListUrl = forUrl;
            var prev = CleanAscii(CfgModelCombo.SelectedItem as string ?? "");
            CfgModelCombo.ItemsSource = _cfgModels;
            string? want = null;
            if (prev.Length > 0 && _cfgModels.Contains(prev)) want = prev;
            else if (_cfgDefaultModel.Length > 0 && _cfgModels.Contains(_cfgDefaultModel)) want = _cfgDefaultModel;
            CfgModelCombo.SelectedItem = want;   // null = 不选中，交由用户显式选择
        }

        /// <summary>从 /models 响应体解析模型 id（与向导同一解析口径，避免两处各写一遍）。</summary>
        private static List<string> ParseModelIds(string body)
        {
            var ids = new List<string>();
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    foreach (var m in arr.EnumerateArray())
                        if (m.TryGetProperty("id", out var id)) ids.Add(id.GetString() ?? "");
            }
            catch { }
            return ids.Where(s => s.Length > 0).Distinct().ToList();
        }

        /// <summary>地址被改动 → 已抓取的列表立即失效：那份列表属于另一个服务商，型号不可跨用。</summary>
        private void CfgUrl_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_cfgLoading) return;
            var url = CleanAscii(CfgUrl.Text).TrimEnd('/');
            if (_cfgListUrl != null && !string.Equals(_cfgListUrl, url, StringComparison.Ordinal))
            {
                CfgSetModels(_cfgDefaultModel.Length > 0 ? new[] { _cfgDefaultModel } : Array.Empty<string>(), null);
                CfgHint.Foreground = Brush("#78909C");
                CfgHint.Text = "Base URL 已变更，请点「获取模型列表」核对并选择模型。";
            }
        }

        private bool _presetBusy;

        /// <summary>常用预设：选中即填 Base URL，然后把下拉恢复成占位项，
        /// 让它更像一个"动作"而不是一直显示某个已选中的状态。</summary>
        private void CfgPreset_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_presetBusy) return;
            if (CfgPreset.SelectedItem is not System.Windows.Controls.ComboBoxItem item) return;
            var url = item.Tag as string ?? "";
            if (url.Length == 0) return;
            _presetBusy = true;
            try
            {
                CfgUrl.Text = url;
                CfgHint.Foreground = Brush("#2E7D32");
                CfgHint.Text = "已填入 " + item.Content + "，点「获取模型列表」选模型。";
            }
            finally
            {
                CfgPreset.SelectedIndex = 0;
                _presetBusy = false;
            }
        }

        private async void CfgSave_Click(object sender, RoutedEventArgs e)
        {
            if (_cfgSaving) return;
            var url = new string(CfgUrl.Text.Where(c => c >= 0x21 && c <= 0x7E).ToArray()).TrimEnd('/');
            var key = new string(CfgKey.Text.Where(c => c >= 0x21 && c <= 0x7E).ToArray());
            if (url.Length == 0 || key.Length == 0) { CfgHint.Text = "请填写 Base URL 与 API Key。"; return; }
            _cfgSaving = true;
            try
            {
                CfgHint.Text = "正在保存……";
                // 运行中同样允许保存：hermes config set 写的是配置文件，不影响正在跑的进程；
                // 文案已承诺"可保存"（UpdateCfgRegion），此处不得拒绝——否则出现"能编辑但保存不了"的死结。
                var state = await Task.Run(() => HermesCtl.State());

                // —— 模型决策 ——
                // 只有"列表确实对应当前地址、且从中选定了型号"才算明确；否则必须核对当前默认模型
                // 在新地址上是否仍存在（与安装期同一口径），绝不静默保留一个可能已失效的型号。
                var picked = CleanAscii(CfgModelCombo.SelectedItem as string ?? CfgModelCombo.Text ?? "");
                var listValid = _cfgListUrl != null && string.Equals(_cfgListUrl, url, StringComparison.Ordinal);
                string modelToWrite = "";
                string note;
                if (listValid && picked.Length > 0)
                {
                    modelToWrite = picked;
                    note = $"默认模型：{picked}";
                }
                else if (listValid)
                {
                    // 列表对应当前地址却没选型号：不猜，让用户选
                    CfgHint.Foreground = Brush("#C62828");
                    CfgHint.Text = "请先在列表中选择要使用的模型。";
                    return;
                }
                else
                {
                    CfgHint.Text = "正在核对模型……";
                    var cur = "";
                    try { cur = CleanAscii(HermesCtl.Run("config get model.default", 20).Trim().Trim('"')); } catch { }
                    var (mcode, mbody) = await Task.Run(() => CurlModels(url, key));
                    var ids = ParseModelIds(mbody);
                    if (mcode == "200" && ids.Count > 0)
                    {
                        if (cur.Length > 0 && ids.Contains(cur))
                        {
                            note = $"默认模型未变更（仍为 {cur}），该地址可用";
                        }
                        else
                        {
                            // 拦下：绝不在未确认的情况下写入一个该地址不提供的型号。
                            // 此时尚未写入任何配置，保持原子性——选好型号再点一次保存即可。
                            CfgSetModels(ids, url);
                            CfgHint.Foreground = Brush("#C62828");
                            CfgHint.Text = cur.Length > 0
                                ? $"该地址不含当前默认模型 {cur}。请在列表中选择要使用的模型，再点「保存」。"
                                : "该地址可用模型如下，请选择要使用的模型，再点「保存」。";
                            return;
                        }
                    }
                    else if (mcode == "200")
                    {
                        note = cur.Length > 0
                            ? $"该地址未返回可用模型，默认模型未变更（仍为 {cur}）"
                            : "该地址未返回可用模型";
                    }
                    else
                    {
                        // 网络/鉴权不通时不拦截改配置（否则抖动一次就再也改不了），但如实声明未核对
                        note = cur.Length > 0
                            ? $"未能核对模型（HTTP {mcode}），默认模型未变更（仍为 {cur}）"
                            : $"未能核对模型（HTTP {mcode}）";
                    }
                }

                var saved = await Task.Run(() => HermesCtl.SetModelCfgDetailed(url, key, modelToWrite));
                var ok2 = saved.Success;
                CfgHint.Foreground = Brush(ok2 ? "#2E7D32" : "#C62828");
                if (!ok2) { CfgHint.Text = "保存失败：" + saved.Error; return; }
                if (modelToWrite.Length > 0) _cfgDefaultModel = modelToWrite;
                CfgHint.Text = state == "running"
                    ? $"已保存（{note}）；Gateway 正在运行，需停止后重新启动才生效。"
                    : $"已保存（{note}），启动 Gateway 后生效。";
                ShowToast(state == "running" ? "已保存，重启 Gateway 后生效" : "已保存", ToastKind.Success);
                _cfgState = state;
            }
            catch (Exception ex)
            {
                CfgHint.Foreground = Brush("#C62828");
                CfgHint.Text = "保存失败：" + ex.Message;
            }
            finally { _cfgSaving = false; }   // 必须 finally：异常时不清标记 = 保存按钮永久失效
        }

        /// <summary>API 设置页 · 地址检测：与向导同一实现（ProbeUrl，探 {url}/models；无 Key 时 401 也算地址可达）。</summary>
        private async void CfgCheck_Click(object sender, RoutedEventArgs e)
        {
            var url = CleanAscii(CfgUrl.Text).TrimEnd('/');
            if (url.Length == 0)
            {
                CfgHint.Text = "请先填写 Base URL。";
                CfgHint.Foreground = Brush("#C62828");
                return;
            }
            CfgCheck.IsEnabled = false;
            CfgHint.Text = "正在检测地址……";
            CfgHint.Foreground = Brush("#78909C");
            try
            {
                var (level, msg) = await Task.Run(() => ProbeUrl(url, ""));
                CfgHint.Text = msg;
                CfgHint.Foreground = Brush(level == 0 ? "#C62828" : level == 1 ? "#EF6C00" : "#2E7D32");
            }
            catch (Exception ex)
            {
                CfgHint.Text = "检测失败：" + ex.Message;
                CfgHint.Foreground = Brush("#C62828");
            }
            finally { CfgCheck.IsEnabled = true; }
        }

        /// <summary>API 设置页 · 拉模型列表：与向导同一实现（CurlModels），选中后随"保存"写入 model.default。</summary>
        private async void CfgFetchModels_Click(object sender, RoutedEventArgs e)
        {
            var url = CleanAscii(CfgUrl.Text).TrimEnd('/');
            var key = CleanAscii(CfgKey.Text);
            if (url.Length == 0 || key.Length == 0)
            {
                CfgHint.Text = "请先填写 Base URL 与 API Key。";
                CfgHint.Foreground = Brush("#C62828");
                return;
            }
            CfgFetchModels.IsEnabled = false;
            CfgHint.Text = "正在获取模型列表……";
            CfgHint.Foreground = Brush("#78909C");
            var (code, body) = await Task.Run(() => CurlModels(url, key));
            var ids = ParseModelIds(body);
            if (code == "200" && ids.Count > 0)
            {
                CfgSetModels(ids, url);
                var sel = CleanAscii(CfgModelCombo.SelectedItem as string ?? "");
                CfgHint.Foreground = Brush("#2E7D32");
                CfgHint.Text = sel.Length > 0
                    ? $"已获取 {ids.Count} 个可用模型，当前选中 {sel}；保存即写入默认模型。"
                    : $"已获取 {ids.Count} 个可用模型，列表不含当前默认模型，请选择要使用的模型。";
            }
            else
            {
                _cfgListUrl = null;   // 列表不可用 → 保存时走现场核对
                CfgHint.Text = code == "401" || code == "403" ? $"[{code}] 认证未通过，请检查 API Key。"
                    : code == "000" || code.Length == 0 ? "[连接超时] 无法连接该地址。"
                    : $"[{code}] 获取失败，请核对地址与 Key。";
                CfgHint.Foreground = Brush("#C62828");
            }
            CfgFetchModels.IsEnabled = true;
        }

        /// <summary>读回两个字符上限，填进输入框。读不到就留空，不覆盖用户正在输入的内容。</summary>
        private async void LoadMemoryLimits()
        {
            try
            {
                var mem = await Task.Run(() => ReadLimit("memory.memory_char_limit"));
                var usr = await Task.Run(() => ReadLimit("memory.user_char_limit"));
                await Dispatcher.InvokeAsync(() =>
                {
                    // 只填空框：异步读回可能晚于用户输入/预设点击，不能把人家刚填的值盖回去。
                    // 读不到（全新安装还没写过这两个键）就显示内核默认值，不能留空让人猜。
                    if (string.IsNullOrWhiteSpace(MemLimitBox.Text)) MemLimitBox.Text = mem.Length > 0 ? mem : "2200";
                    if (string.IsNullOrWhiteSpace(UserLimitBox.Text)) UserLimitBox.Text = usr.Length > 0 ? usr : "1375";
                });
            }
            catch { }
        }

        private static string ReadLimit(string key)
        {
            try
            {
                // 先读 config.yaml（毫秒级）；读不到再退回 CLI（CLI 每次要起 Python，两三个秒）。
                var v = HermesCtl.ReadConfigValue(key);
                var m = System.Text.RegularExpressions.Regex.Match(v, @"(\d{3,7})");
                if (m.Success) return m.Groups[1].Value;
                var outp = HermesCtl.Run($"config get {key}", 20);
                m = System.Text.RegularExpressions.Regex.Match(outp, @"(\d{3,7})");
                return m.Success ? m.Groups[1].Value : "";
            }
            catch { return ""; }
        }

        private void MemoryPreset_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not System.Windows.Controls.Button b || b.Tag is not string tag) return;
            var parts = tag.Split('|');
            if (parts.Length != 2) return;
            MemLimitBox.Text = parts[0];
            UserLimitBox.Text = parts[1];
            MemoryHint.Foreground = Brush("#78909C");
            MemoryHint.Text = "已填入档位数值，点「保存」生效。";
        }

        private async void BtnSaveMemory_Click(object sender, RoutedEventArgs e)
        {
            if (!int.TryParse((MemLimitBox.Text ?? "").Trim(), out var mem) || mem < 100 || mem > 1000000)
            {
                MemoryHint.Foreground = Brush("#C62828");
                MemoryHint.Text = "MEMORY 必须是 100–1000000 之间的整数。";
                return;
            }
            if (!int.TryParse((UserLimitBox.Text ?? "").Trim(), out var usr) || usr < 100 || usr > 1000000)
            {
                MemoryHint.Foreground = Brush("#C62828");
                MemoryHint.Text = "USER 必须是 100–1000000 之间的整数。";
                return;
            }
            BtnSaveMemory.IsEnabled = false;
            MemoryHint.Foreground = Brush("#78909C");
            MemoryHint.Text = "正在保存……";
            try
            {
                // 用进程判活（读 pid 文件，毫秒级）而不是 gateway status —— 后者要起 Python，
                // 会把「保存」拖到十秒以上（2026-10-23 实测）。
                var running = _lastState == "running" || HermesCtl.GatewayProcessAlive();
                var ok = await Task.Run(() =>
                {
                    // 快路径：直接改 config.yaml（毫秒级）；结构不认识时才退回 CLI
                    if (!HermesCtl.SetMemoryLimits(mem, usr))
                    {
                        HermesCtl.Run($"config set memory.memory_char_limit {mem}", 30);
                        HermesCtl.Run($"config set memory.user_char_limit {usr}", 30);
                    }
                    // 回读校验：config set 失败时 CLI 也可能退 0，只有读回对得上才算真的写进去了
                    return ReadLimit("memory.memory_char_limit") == mem.ToString()
                        && ReadLimit("memory.user_char_limit") == usr.ToString();
                });
                MemoryHint.Foreground = ok ? Brush("#2E7D32") : Brush("#C62828");
                MemoryHint.Text = ok
                    ? (running ? "重启 Gateway 后生效。" : "下次启动生效。")
                    : "保存失败，请查看 Gateway 日志。";
                ShowToast(ok ? "已保存" : "保存失败", ok ? ToastKind.Success : ToastKind.Error);
            }
            catch (Exception ex)
            {
                MemoryHint.Foreground = Brush("#C62828");
                MemoryHint.Text = "保存失败：" + ex.Message;
            }
            finally { BtnSaveMemory.IsEnabled = true; }
        }

        private bool _homeBusy;

        private async void HomeCtl_Click(object sender, RoutedEventArgs e)
        {
            if (_homeBusy) return;
            _homeBusy = true;
            var cmd = sender == HomeStart ? "start" : "stop";
            _transitionTarget = cmd == "start" ? "running" : "stopped";
            _transitionUntil = DateTime.UtcNow.AddSeconds(130);
            try { StatusProgress.Visibility = Visibility.Visible; } catch { }
            SetHomeBusy(true);                                    // 立即给可见反馈（按钮置灰）
            HomeStatus.Text = cmd == "stop" ? "正在停止 Gateway……" : "正在启动 Gateway……";
            HomeStatus.Foreground = Brush("#78909C");
            try
            {
                var result = await Task.Run(() => HermesCtl.GatewayCommand(cmd, 120));
                var st = await Task.Run(() => HermesCtl.State());
                _transitionUntil = DateTime.MinValue;
                _lastState = st;
                UpdateHomeStatus(st);
                if (!result.Success)
                {
                    HomeStatus.Text = (cmd == "start" ? "启动失败：" : "停止失败：") + Tail(result.Error, 220);
                    HomeStatus.Foreground = Brush("#C62828");
                    ShowToast(cmd == "start" ? "启动失败" : "停止失败", ToastKind.Error);
                }
                else
                {
                    ShowToast(cmd == "start" ? "Gateway 已启动" : "Gateway 已停止", ToastKind.Success);
                }
            }
            catch (Exception ex) { ReportUiError("启停 Gateway", ex); }
            finally
            {
                try { StatusProgress.Visibility = Visibility.Collapsed; } catch { }
                _homeBusy = false;
                SetHomeBusy(false);
            }   // 必须 finally：异常时不清标记 = 这两个按钮永久失效
        }

        /// <summary>刷新：立即重取 Gateway 状态（与 10s 托盘轮询同一入口）。</summary>
        private async void BtnRefresh_Click(object sender, RoutedEventArgs e)
        {
            if (_homeBusy) return;
            _homeBusy = true;
            SetHomeBusy(true);
            HomeStatus.Text = "正在刷新……";
            HomeStatus.Foreground = Brush("#78909C");
            try
            {
                var st = await Task.Run(() => HermesCtl.State());
                _lastState = st;
                UpdateHomeStatus(st);
            }
            catch (Exception ex) { ReportUiError("刷新状态", ex); }
            finally { _homeBusy = false; SetHomeBusy(false); }
        }

        /// <summary>async void 事件处理器里的异常无人接管 → 会直接掀掉进程。
        /// 统一收集到这里：状态栏如实回显 + 写崩溃日志（全局 handler 也兜一层，但这里能给出上下文）。</summary>
        private void ReportUiError(string what, Exception ex)
        {
            try
            {
                HomeStatus.Text = $"{what}失败：{ex.Message}";
                HomeStatus.Foreground = Brush("#C62828");
            }
            catch { }
            ShowToast($"{what}失败", ToastKind.Error);
            try
            {
                var dir = Path.Combine(HermesHome, "logs");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "hermemory-crash.log"),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [ui:{what}] {ex}{Environment.NewLine}{Environment.NewLine}",
                    new UTF8Encoding(false));
            }
            catch { }
        }

        // ================= 重置 AI（不重装软件，只清空记忆） =================
        // 用户裁决（2026-09-15）：不从头安装软件，但完全清空 AI 的记忆，实现"从头开始使用"。
        // 这是破坏性动作，所以三道闸：确认对话框（默认「否」）→ 先停 Gateway → 备份后才动手。

        private async void BtnResetAi_Click(object sender, RoutedEventArgs e)
        {
            // 安装器没有管理职能（按钮在 Setup 形态下已隐藏，这里是第二道防线）
            if (AppPaths.IsSetup || _homeBusy) return;

            if (!HermesCtl.Installed)
            {
                HomeStatus.Text = "未检测到已安装的 HerMemory，无法重置。";
                HomeStatus.Foreground = Brush("#C62828");
                return;
            }

            // 出厂模板：优先仓库 memory\，否则解压内嵌 payload。两处都缺时返回空串——
            // AiReset 会在缺模板时中止，而不是把 SOUL/AGENTS 清成空文件。
            var factory = EnsureFactoryMemoryDir();
            var memDir = Path.Combine(VaultDir, "HerMemory", "memory");

            // 模板取不到就别进确认框了：确认框会列出"SOUL/AGENTS 恢复出厂"，而实际会中止，
            // 让用户白确认一次。这里直接如实说明。
            if (string.IsNullOrEmpty(factory))
            {
                HomeStatus.Text = "找不到出厂模板（记忆无法恢复出厂），已取消。可重新运行安装包修复。";
                HomeStatus.Foreground = Brush("#C62828");
                return;
            }

            // 确认框的清单取自 AiReset 的执行计划本身，不手写——否则迟早出现"界面说清了、实际没清"。
            var plan = AiReset.Describe(memDir, factory);
            var confirm = new List<string>
            {
                "将清空 AI 的全部记忆，回到首次使用的状态。软件本体、API Key、微信绑定均保留。",
                "",
                "将清除：",
            };
            confirm.AddRange(plan.GroupBy(x => x.Group)
                .Select(g => "· " + g.Key + "：" + string.Join("、", g.Select(x => x.Label))));
            confirm.Add("");
            confirm.Add("保留：.env（API Key 与微信凭据）、config.yaml、内置技能、内核与运行时、记忆库中的文档。");
            confirm.Add("重置前会停止 Gateway，完成后按原状态恢复。");
            confirm.Add("备份只含记忆文件与会话库（不含日志与缓存），放在 %LOCALAPPDATA%\\HerMemory\\reset-backup-…");

            if (!AppDialog.Confirm(this, string.Join(Environment.NewLine, confirm), "重置 AI")) return;

            _homeBusy = true;
            SetHomeBusy(true);
            BtnResetAi.IsEnabled = false;
            HomeStatus.Text = "正在重置 AI……";
            HomeStatus.Foreground = Brush("#78909C");
            try
            {
                var rep = await Task.Run(() => AiReset.Run(memDir, factory, msg =>
                {
                    try { Dispatcher.Invoke(() => HomeStatus.Text = msg); } catch { }
                }));

                UpdateHomeStatus(await Task.Run(() => HermesCtl.State()));
                ShowResetResult(rep);
            }
            catch (Exception ex) { ReportUiError("重置 AI", ex); }
            finally { _homeBusy = false; SetHomeBusy(false); BtnResetAi.IsEnabled = true; }
        }

        /// <summary>出厂记忆模板目录：仓库 memory\（开发机）或解压后的 payload\memory\。
        /// 都取不到时返回空串——调用方据此中止，不写文件。</summary>
        private string EnsureFactoryMemoryDir()
        {
            try
            {
                var root = _repoRoot ?? FindRepoRoot();
                if (!string.IsNullOrEmpty(root))
                {
                    var inRepo = Path.Combine(root, "memory");
                    if (File.Exists(Path.Combine(inRepo, "SOUL.md"))) return inRepo;
                }
            }
            catch { }

            var pd = PayloadDir;
            if (ExtractPayload(pd))
            {
                var inPayload = Path.Combine(pd, "memory");
                if (File.Exists(Path.Combine(inPayload, "SOUL.md"))) return inPayload;
            }
            return "";
        }

        private void ShowResetResult(AiReset.Report rep)
        {
            var lines = new List<string> { rep.Ok ? "重置完成。" : "重置未完全成功。" };
            if (rep.Cleared.Count > 0)
            {
                // 按组汇总（共十几项，逐条列出会淹掉失败项）
                lines.Add("");
                lines.Add("已清除：" + string.Join("、", rep.Cleared
                    .GroupBy(x => x.Group)
                    .Select(g => $"{g.Key}（{g.Count()}）")));
            }
            if (rep.Failed.Count > 0)
            {
                lines.Add("");
                lines.Add("未完成：");
                lines.AddRange(rep.Failed.Select(x => $"· {x.Group} / {x.Label}：{x.Error}"));
            }
            if (rep.Notes.Count > 0)
            {
                lines.Add("");
                lines.AddRange(rep.Notes);
            }
            if (!string.IsNullOrEmpty(rep.BackupDir))
            {
                lines.Add("");
                lines.Add("备份：" + rep.BackupDir);
            }
            lines.Add("");
            lines.Add(rep.Restarted ? "Gateway 已重新启动。"
                : rep.GatewayWasRunning ? "Gateway 未能重新启动，请在主界面点「启动」。"
                : "Gateway 原本未运行，保持停止。");

            if (rep.Ok) AppDialog.Info(this, string.Join(Environment.NewLine, lines), "重置 AI");
            else AppDialog.Warn(this, string.Join(Environment.NewLine, lines), "重置 AI");
        }

        // ================= 一键导出（原生实现，包结构与 export.sh 一致） =================
        private bool _exporting;

        private void BtnExport_Click(object sender, RoutedEventArgs e) => ShowExportDialog();

        private void ShowExportDialog()
        {
            if (_exporting) return;
            _exporting = true;
            var appRes = System.Windows.Application.Current.Resources;
            var dlg = new Window
            {
                Title = "一键导出",
                Width = 540,
                SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                ResizeMode = ResizeMode.NoResize,
                Background = appRes["WindowBg"] as System.Windows.Media.Brush,
            };
            var status = new TextBlock
            {
                Text = "正在准备导出……",
                FontSize = 13.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = appRes["Ink"] as System.Windows.Media.Brush,
            };
            var bar = new System.Windows.Controls.ProgressBar
            {
                Height = 8,
                IsIndeterminate = true,
                Margin = new Thickness(0, 16, 0, 0),
            };
            var pathText = new TextBlock
            {
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = System.Windows.Media.Brushes.Gray,
                Margin = new Thickness(0, 10, 0, 0),
                Visibility = Visibility.Collapsed,
            };
            string? zipPath = null;
            var btnOpen = new System.Windows.Controls.Button
            {
                Content = "打开所在文件夹",
                Style = appRes["AccentButton"] as Style,
                FontSize = 13.5,
                Padding = new Thickness(18, 8, 18, 8),
                Visibility = Visibility.Collapsed,
            };
            btnOpen.Click += (_, _) =>
            {
                if (zipPath != null)
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{zipPath}\"") { UseShellExecute = true });
            };
            var btnClose = new System.Windows.Controls.Button
            {
                Content = "关闭",
                Style = appRes["GhostButton"] as Style,
                FontSize = 13.5,
                Margin = new Thickness(12, 0, 0, 0),
                Padding = new Thickness(18, 8, 18, 8),
            };
            btnClose.Click += (_, _) => dlg.Close();
            var row = new System.Windows.Controls.StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                Margin = new Thickness(0, 18, 0, 0),
            };
            row.Children.Add(btnOpen);
            row.Children.Add(btnClose);
            var stack = new System.Windows.Controls.StackPanel { Margin = new Thickness(28, 24, 28, 20) };
            stack.Children.Add(status);
            stack.Children.Add(bar);
            stack.Children.Add(pathText);
            stack.Children.Add(row);
            dlg.Content = stack;
            dlg.Closed += (_, _) => _exporting = false;

            void Report(string m) => Dispatcher.Invoke(() => status.Text = m);

            _ = Task.Run(() =>
            {
                var (ok, msg, zip) = DoExport(Report);
                Dispatcher.Invoke(() =>
                {
                    bar.IsIndeterminate = false;
                    bar.Value = ok ? 100 : 0;
                    status.Text = msg;
                    if (ok && zip != null)
                    {
                        zipPath = zip;
                        pathText.Text = zip;
                        pathText.Visibility = Visibility.Visible;
                        btnOpen.Visibility = Visibility.Visible;
                    }
                });
            });
            dlg.ShowDialog();
        }

        /// <summary>导出主流程：vault 拷贝 + hermes backup 热备 + README_REBORN → staging → zip 到桌面。
        /// 包结构与 export.sh 一致：zip 内单一顶层目录 hermemory-export-&lt;时间戳&gt;/{vault/, hermes-home.zip, README_REBORN.md}。</summary>
        private (bool ok, string msg, string? zip) DoExport(Action<string> report)
        {
            try
            {
                var vault = VaultDir;
                if (!Directory.Exists(vault))
                    return (false, $"导出中止：记忆库不存在（{vault}）。", null);

                var ts = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                var name = $"hermemory-export-{ts}";
                var stageParent = Path.Combine(Path.GetTempPath(), name + "-stage");
                var stage = Path.Combine(stageParent, name);
                Directory.CreateDirectory(stage);

                report("① 复制记忆库（vault）……");
                int skipped = 0;
                CopyDirTolerant(vault, Path.Combine(stage, "vault"), ref skipped);
                // 复制失败（被占用/权限）只会计数，不会抛 —— 校验五个记忆文件确实进了包，
                // 否则用户拿到一个"导出完成"但缺记忆的 zip，等于备份了个寂寞。
                var memOut = Path.Combine(stage, "vault", "HerMemory", "memory");
                var missingCore = new[] { "MEMORY.md", "USER.md", "SOUL.md", "AGENTS.md", "AUTOMATION.md" }
                    .Where(f => !File.Exists(Path.Combine(memOut, f))).ToList();
                if (missingCore.Count > 0)
                {
                    try { Directory.Delete(stageParent, true); } catch { }
                    return (false, "导出中止：记忆库里缺少 " + string.Join("、", missingCore)
                        + "（文件被占用或复制失败）。请关闭占用它的程序后重试。", null);
                }

                report("② 生成 AI 端全量备份（hermes backup，数据库热备不锁库）……");
                var backup = Path.Combine(stage, "hermes-home.zip");
                var bout = HermesCtl.Run($"backup -o \"{backup}\"", 900);
                if (!File.Exists(backup))
                {
                    // 中止时清掉已铺开的 staging，否则整份 vault 副本会烂在 temp 里
                    try { Directory.Delete(stageParent, true); } catch { }
                    return (false, "导出中止：hermes backup 未产出备份包。\n" + Tail(bout), null);
                }
                // 文件在 ≠ 包是好的：超时/磁盘满会留下半截 zip，直接打进导出包等于伪造成功。
                try
                {
                    using var z = System.IO.Compression.ZipFile.OpenRead(backup);
                    if (z.Entries.Count == 0) throw new InvalidDataException("备份包为空");
                }
                catch (Exception zex)
                {
                    try { Directory.Delete(stageParent, true); } catch { }
                    return (false, "导出中止：hermes backup 产出的包不完整（" + zex.Message + "）。", null);
                }

                // 记忆时光机的快照放本机、不在 vault；导出时单独收一份，换机后还能翻历史。
                var histDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "HerMemory", "history");
                if (Directory.Exists(histDir))
                {
                    report("②½ 打包记忆历史快照……");
                    CopyDirTolerant(histDir, Path.Combine(stage, "history"), ref skipped);
                }

                var reborn = Path.Combine(vault, "HerMemory", "docs", "README_REBORN.md");
                if (!File.Exists(reborn) && _repoRoot != null)
                {
                    var alt = Path.Combine(_repoRoot, "docs", "README_REBORN.md");
                    if (File.Exists(alt)) reborn = alt;
                }
                var hasReborn = File.Exists(reborn);
                if (hasReborn) File.Copy(reborn, Path.Combine(stage, "README_REBORN.md"), true);

                report("③ 打包 zip……");
                var dest = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    name + ".zip");
                if (File.Exists(dest)) File.Delete(dest);
                System.IO.Compression.ZipFile.CreateFromDirectory(stageParent, dest,
                    System.IO.Compression.CompressionLevel.Fastest, false);

                try { Directory.Delete(stageParent, true); } catch { }

                var mb = new FileInfo(dest).Length / 1024.0 / 1024.0;
                var msg = $"导出完成（{mb:F1} MB），已保存到桌面。";
                if (skipped > 0)
                    msg += $"\n注意：{skipped} 个文件被其他程序占用，未包含在内。关闭占用程序后可重新导出。";
                if (!hasReborn)
                    msg += "\n注意：未找到 README_REBORN.md，恢复指引未随包（不影响数据完整性）。";
                return (true, msg, dest);
            }
            catch (Exception ex)
            {
                return (false, "导出失败：" + ex.Message, null);
            }
        }

        /// <summary>递归复制；单文件失败（占用/权限）跳过并计数，不让整次导出报废。</summary>
        private static void CopyDirTolerant(string src, string dst, ref int skipped)
        {
            Directory.CreateDirectory(dst);
            foreach (var f in Directory.GetFiles(src))
            {
                try { File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true); }
                catch { skipped++; }
            }
            foreach (var d in Directory.GetDirectories(src))
                CopyDirTolerant(d, Path.Combine(dst, Path.GetFileName(d)), ref skipped);
        }

        private static string Tail(string s, int n = 200)
        {
            s = (s ?? "").Trim();
            return s.Length <= n ? s : s[^n..];
        }

        // ================= 关闭行为：注册表勾选（托盘菜单可改）= 直接最小化；否则每次询问 =================
        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            // 安装进行中退出：install.ps1 会变成孤儿在后台继续跑（UI 收不到任何输出、写入管道也会断），
            // 结果是一个用户完全看不见的半成品安装。明确告知并要求确认，确认后杀掉子进程。
            if (!ReallyExit && InstallInProgress)
            {
                if (!AppDialog.Confirm(this,
                    "安装正在进行。退出将中断安装（已完成步骤在下次安装时自动跳过）。确定退出？", "HerMemory"))
                { e.Cancel = true; return; }
                AbortInstallProcess();
                ReallyExit = true;
                base.OnClosing(e);
                return;
            }

            if (ReallyExit || !HomeMode) { base.OnClosing(e); return; }

            if (HermesCtl.CloseMinimizeEnabled()) { e.Cancel = true; HideToTray(); return; }

            // 未勾选（缺省）：每次都询问；勾"记住"并最小化 → 以后直接最小化（托盘菜单可改回）
            e.Cancel = true;
            var remember = false;
            var minimize = ShowCloseDialog(out remember);
            if (minimize)
            {
                if (remember) HermesCtl.SetCloseMinimize(true);
                HideToTray();
            }
            else { ReallyExit = true; Close(); }
        }

        /// <summary>安装子进程是否仍在跑（退出保护用）。</summary>
        public bool InstallInProgress
        {
            get { try { return _installProc != null && !_installProc.HasExited; } catch { return false; } }
        }

        /// <summary>窗口真正关闭时的收尾：停掉提示轮播定时器、释放二维码 CTS。
        /// 只"最小化到托盘"不触发（窗口并未关闭），故不影响仍在跑的流程。</summary>
        protected override void OnClosed(EventArgs e)
        {
            try { Theme.Changed -= OnThemeChanged; } catch { }
            try { _tipTimer?.Stop(); } catch { }
            try { _qrCts?.Cancel(); } catch { }
            try { _qrCts?.Dispose(); } catch { }
            _qrCts = null;
            base.OnClosed(e);
        }

        /// <summary>中止安装：取消超时令牌 + 杀掉子进程（不杀的话它会孤儿式跑完，用户看不见）。</summary>
        private void AbortInstallProcess()
        {
            _installAborted = true;
            try { _installCts?.Cancel(); } catch { }
            try { if (_installProc != null && !_installProc.HasExited) _installProc.Kill(true); } catch { }
        }

        // ================= 子页导航（主界面入口按钮） =================
        private void LinkMemory_Click(object sender, RoutedEventArgs e)
        {
            ShowPage("PageMemory");
            LoadMemoryLimits();
        }

        private void LinkApi_Click(object sender, RoutedEventArgs e)
        {
            ShowPage("PageApi");                       // 先切页面，数据异步跟随
            FocusCfg();
            _ = Task.Run(async () =>
            {
                var s = await Task.Run(() => HermesCtl.State());
                _lastState = s;
                await Dispatcher.InvokeAsync(() => UpdateCfgRegion(s, load: true));
            });
        }

        // ================= 首次启动：三步配置 =================
        // 安装器只负责装；API、微信、第一句话都在这里完成。状态存 UiState（与内核配置分开）。
        private bool _inSetup;
        private bool _setupSkipped;   // 本次会话里用户点了「稍后再说」：允许先看主界面，不再弹引导

        /// <summary>进入三步骤配置页。设置页的「重新运行」也走这里。</summary>
        public void ShowSetup()
        {
            _inSetup = true;
            _setupSkipped = false;
            // 向导比主界面高：安装位置页要塞三个路径框 + 两个勾选项，620 会把
            //「浏览器与电脑操作」裁在滚动区下边缘——不滚的人会以为没有这个选项。
            // 主界面回到 620/880，向导用 720/940（窗口本身不可缩放，只能由代码给）。
            try { Height = 720; Width = 940; } catch { }
            ShowPage("PageSetup");
            RefreshSetup();
        }

        private void RefreshSetup()
        {
            // 直接读 config.yaml：比 `hermes config get`（起一个 python）快一个量级，
            // 首屏不该停在"检查中"。
            var key = "";
            var model = "";
            try { key = HermesCtl.GetModelCfg().keyValue; } catch { }
            try { model = HermesCtl.ReadConfigValue("model.default") ?? ""; } catch { }
            var hasKey = ApiConfigured();
            SetupApiStatus.Text = hasKey
                ? (model.Length > 0 ? "已配置：" + model : "已配置。")
                : key.Length > 0
                    ? "API Key 已配置，但还没有默认模型，请补选模型。"
                    : "还没有可用的 API Key（含引用但缺失的 .env 变量），请先设置。";
            BtnSetupApi.Content = hasKey ? "修改" : "去设置";
            BtnSetupDone.IsEnabled = hasKey;

            var bound = EnvHasWeixin();
            SetupWxStatus.Text = bound ? "已绑定。" : "还没有绑定，绑定后 AI 才会收到你的微信消息。";
            BtnSetupWx.Content = bound ? "重新绑定" : "去绑定";
        }

        private static bool ApiConfigured()
        {
            try
            {
                var (url, _, key) = HermesCtl.GetModelCfg();
                var model = HermesCtl.ReadConfigValue("model.default");
                return url.Trim().Length > 0 && model.Trim().Length > 0 && key.Trim().Length > 0;
            }
            catch { return false; }
        }

        private void BtnSetupApi_Click(object sender, RoutedEventArgs e) => LinkApi_Click(sender, e);

        private void BtnSetupWx_Click(object sender, RoutedEventArgs e) => ShowWeixin();

        private void BtnSetupAgain_Click(object sender, RoutedEventArgs e) => ShowSetup();

        private void BtnSetupDone_Click(object sender, RoutedEventArgs e)
        {
            UiState.SetupDone = true;
            _inSetup = false;
            _setupSkipped = false;
            _ = EnsureGatewayServiceAsync();
            GoHome();
        }

        /// <summary>确保网关服务（Windows 计划任务）已注册且可用。安装器从 0.2.0 起只装程序，
        /// 服务注册改由程序侧补齐；内核升级会在 HERMES_HOME 留一个 .hm-kernel-upgrade 标记，
        /// 见到就强制重建（旧任务指向已删除的旧 venv）。幂等，失败静默（体检页会如实报）。</summary>
        private static async Task EnsureGatewayServiceAsync()
        {
            try
            {
                if (!ApiConfigured()) return;

                var marker = Path.Combine(HermesCtl.HermesHome, ".hm-kernel-upgrade");
                var upgraded = false;
                try { upgraded = File.Exists(marker); } catch { }

                if (!upgraded && HermesCtl.GatewayTaskUsable()) return;

                var stale = upgraded || HermesCtl.GatewayLauncherStale();
                if (stale) HermesCtl.ResetGatewayTask();

                // 与微信流程同一口径：登录自启按用户此刻的选择，别把用户关掉的又装回来。
                // NONINTERACTIVE 必须给：上游安装器只认这个变量，缺了会走 input()，在无控制台的
                // 进程里要么抛异常要么卡住，而 hermes 调用是全局串行的——一卡就拖死整个界面。
                Environment.SetEnvironmentVariable("HERMES_GATEWAY_INSTALL_START_ON_LOGIN",
                    AutoStart.IsOn ? "1" : "0");
                Environment.SetEnvironmentVariable("HERMES_NONINTERACTIVE", "1");
                try { await Task.Run(() => HermesCtl.Run("gateway install", 600)); }
                finally { Environment.SetEnvironmentVariable("HERMES_NONINTERACTIVE", null); }

                if (HermesCtl.GatewayTaskUsable())
                {
                    try { if (File.Exists(marker)) File.Delete(marker); } catch { }
                    // 升级前网关本来是跑着的，重建后顺手拉起来，别让用户开机发现 AI 离线
                    if (stale) await Task.Run(() => HermesCtl.GatewayCommand("start", 120));
                }
            }
            catch { }
        }

        private void BtnSetupSkip_Click(object sender, RoutedEventArgs e)
        {
            // 跳过后不再纠缠：状态记为已完成，之后想配可从「设置 → 配置向导」重进。
            UiState.SetupDone = true;
            _inSetup = false;
            _setupSkipped = true;
            GoHome();
        }

        // ================= 常用命令（微信里直接发） =================
        // 取自内核的斜杠命令表，只挑微信侧可用、日常真会用到的；命令原文不动，
        // 释义用一句话说清"什么时候用"。
        private sealed class CmdEntry
        {
            public string Group = "", Cmd = "", Desc = "";
            public CmdEntry(string group, string cmd, string desc) { Group = group; Cmd = cmd; Desc = desc; }
        }

        private static readonly CmdEntry[] CommonCommands =
        {
            new CmdEntry("日常", "/new", "开新对话：清空上下文，历史仍可查"),
            new CmdEntry("日常", "/status", "看当前模型、token 与上下文占用"),
            new CmdEntry("日常", "/usage", "看 token 用量与限流时间"),
            new CmdEntry("日常", "/model", "本次对话临时换模型"),
            new CmdEntry("日常", "/undo", "撤回上一轮，重新提问"),

            new CmdEntry("出问题时", "/stop", "停掉正在跑的后台任务"),
            new CmdEntry("出问题时", "/compress", "压缩上下文（对话变长、回复变慢时用）"),
            new CmdEntry("出问题时", "/restart", "重启网关（不回消息、卡住时用）"),

            new CmdEntry("记忆与人设", "/memory", "查看待写入的记忆、记忆写入确认开关"),
            new CmdEntry("记忆与人设", "/personality", "换一套说话的人格"),
            new CmdEntry("记忆与人设", "/reasoning", "调推理强度：更快，或更聪明"),

            new CmdEntry("其它", "/help", "列出全部可用命令"),
            new CmdEntry("其它", "/version", "查看内核版本"),
        };

        private void BtnCommands_Click(object sender, RoutedEventArgs e)
        {
            ShowPage("PageCommands");
            RenderCommands();
        }

        private void RenderCommands()
        {
            CmdList.Children.Clear();
            CmdHint.Text = "";
            var group = "";
            StackPanel? rows = null;
            foreach (var c in CommonCommands)
            {
                if (c.Group != group)
                {
                    group = c.Group;
                    CmdList.Children.Add(new TextBlock
                    {
                        Text = group,
                        FontSize = 11,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = Res("Subtle"),
                        Margin = new Thickness(2, CmdList.Children.Count == 0 ? 0 : 18, 0, 8),
                    });
                    rows = new StackPanel();
                    CmdList.Children.Add(new Border
                    {
                        Style = (Style)FindResource("Card"),
                        Padding = new Thickness(16, 4, 16, 4),
                        Child = rows,
                    });
                }
                rows!.Children.Add(BuildCmdRow(c));
            }
        }

        private FrameworkElement BuildCmdRow(CmdEntry c)
        {
            var grid = new Grid { Margin = new Thickness(0, 9, 0, 9) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(118) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            grid.Children.Add(new TextBlock
            {
                Text = c.Cmd,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = Res("Ink"),
                FontFamily = new System.Windows.Media.FontFamily("Consolas, Microsoft YaHei UI"),
                VerticalAlignment = VerticalAlignment.Center,
            });

            var desc = new TextBlock
            {
                Text = c.Desc,
                FontSize = 12,
                Foreground = Res("Muted"),
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0),
            };
            Grid.SetColumn(desc, 1);
            grid.Children.Add(desc);

            var copy = new System.Windows.Controls.Button
            {
                Content = "复制",
                Style = (Style)FindResource("LinkButton"),
                FontSize = 11.5,
                Foreground = Res("Accent"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            copy.Click += (_, _) =>
            {
                try
                {
                    System.Windows.Clipboard.SetText(c.Cmd);
                    CmdHint.Text = "已复制 " + c.Cmd + "，去微信聊天框粘贴发送。";
                }
                catch { CmdHint.Text = "复制失败，请手动选中命令。"; }
            };
            Grid.SetColumn(copy, 2);
            grid.Children.Add(copy);
            return grid;
        }

        // ================= 什么是 API Key（读 docs\GET-API-KEY.md） =================
        private void BtnApiHelp_Click(object sender, RoutedEventArgs e)
        {
            ShowPage("PageApiHelp");
            RenderApiHelp();
        }

        private void RenderApiHelp()
        {
            ApiHelpBody.Children.Clear();
            var path = "";
            foreach (var c in new[]
                     {
                         Path.Combine(VaultDocs, "GET-API-KEY.md"),
                         _repoRoot == null ? "" : Path.Combine(_repoRoot, "docs", "GET-API-KEY.md"),
                         Path.Combine(AppPaths.ExeDir, "docs", "GET-API-KEY.md"),
                     })
            {
                if (c.Length == 0 || !File.Exists(c)) continue;
                path = c; break;
            }

            var text = "";
            try { if (path.Length > 0) text = File.ReadAllText(path); } catch { }
            if (text.Trim().Length == 0)
            {
                AddHelpLine("文档还没有就位。", 14, "Ink", true, 0, 0);
                AddHelpLine("把它放在 " + Path.Combine(VaultDocs, "GET-API-KEY.md") + " 后重新打开本页。",
                    12, "Subtle", false, 0, 8);
                return;
            }

            var firstContent = true;
            foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
            {
                // 极简渲染：**…** 变粗体，反引号去掉
                var line = raw.TrimEnd().Replace("`", "");
                if (line.Trim().Length == 0) { AddHelpLine("", 6, "Ink", false, 0, 0); continue; }
                // 文档自己的 H1 与页头重复，跳过第一行标题
                if (firstContent && line.StartsWith("# ")) { firstContent = false; continue; }
                firstContent = false;
                if (line.StartsWith("# ")) { AddHelpLine(line[2..], 20, "Ink", true, 0, 14); continue; }
                if (line.StartsWith("## ")) { AddHelpLine(line[3..], 15, "Ink", true, 0, 16); continue; }
                if (line.StartsWith("### ")) { AddHelpLine(line[4..], 13.5, "Ink", true, 0, 12); continue; }
                if (line.StartsWith("> ")) { AddHelpLine(line[2..], 11.5, "Subtle", false, 0, 6); continue; }
                if (line.StartsWith("- ")) { AddHelpLine("· " + line[2..], 12.5, "Muted", false, 14, 4); continue; }
                AddHelpLine(line, 12.5, "Muted", false, 0, 6);
            }
        }

        private void AddHelpLine(string text, double size, string colorKey, bool bold, double indent, double topMargin)
        {
            if (text.Length == 0)
            {
                ApiHelpBody.Children.Add(new Border { Height = 8 });
                return;
            }
            var tb = new TextBlock
            {
                FontSize = size,
                // 显式给 emoji 留一个回退字体，否则 💡 会被系统符号字体画成看不懂的小图标
                FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI, Segoe UI Emoji, Segoe UI"),
                Foreground = Res(colorKey),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = size + 8,
                Margin = new Thickness(indent, topMargin, 0, 0),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
                MaxWidth = 620,
            };
            // 强调不靠"行内混排字重"——WPF 对同一 TextBlock 里混字重的汉字会合成假粗体
            // （重影）。改成奇数段用深色 Ink，正文仍是 Muted，视觉层次在、字仍是干净的。
            tb.FontWeight = bold ? FontWeights.Bold : FontWeights.Normal;
            var parts = text.Split("**");
            for (var i = 0; i < parts.Length; i++)
            {
                if (parts[i].Length == 0) continue;
                var run = new System.Windows.Documents.Run(parts[i]);
                if (!bold && i % 2 == 1) run.Foreground = Res("Ink");
                tb.Inlines.Add(run);
            }
            ApiHelpBody.Children.Add(tb);
        }

        // ================= 微信绑定（绑定 / 换绑夺回 / 解绑）=================
        // 微信官方限制：一个微信同一时刻只活一个绑定。上游无 logout/unbind 命令——绑定态=两处文件：
        //   {HermesHome}\weixin\accounts\*.json（token，含 context_token 缓存）+ .env 的 WEIXIN_* 键（源码实证）。
        // 本层编排：停 gateway → 文件清理 → （重绑走安装同款 WeChatFlowAsync 二维码流）→ 起 gateway。绝不触碰 vault。

        private bool _wxRebind;   // QR 流来源：true=主界面重绑（成功/跳过回 PageWeixin 并重启 gateway），false=安装向导（走 PageDone）
        private bool _wxPrevRunning;  // 进入微信流程前 Gateway 是否在运行：用于恢复原状，避免把用户主动停掉的 Gateway 强行拉起

        public void ShowWeixin()
        {
            ShowPage("PageWeixin");
            UpdateWeixinStatus();
        }

        private void LinkWeixin_Click(object sender, RoutedEventArgs e) => ShowWeixin();

        /// <summary>绑定状态回显：未绑定 / 已绑定（user_id + saved_at + 被顶提示）。</summary>
        private void UpdateWeixinStatus()
        {
            var bound = EnvHasWeixin();
            BtnWxUnbind.IsEnabled = bound;
            if (!bound)
            {
                BtnWxBind.Content = "绑定微信";
                BtnWxBind.IsEnabled = true;
                WxBindStatus.Text = "未绑定";
                WxBindStatus.Foreground = Brush("#546E7A");
                return;
            }
            BtnWxBind.Content = "重新绑定";
            BtnWxBind.IsEnabled = true;
            BtnWxUnbind.IsEnabled = true;
            WxBindStatus.Foreground = Brush("#546E7A");
            string uid = "", saved = "";
            try
            {
                var acctDir = Path.Combine(HermesHome, "weixin", "accounts");
                var latest = Directory.Exists(acctDir)
                    ? new DirectoryInfo(acctDir).GetFiles("*.json").OrderBy(f => f.LastWriteTime).LastOrDefault()
                    : null;
                if (latest != null)
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(latest.FullName));
                    if (doc.RootElement.TryGetProperty("user_id", out var u)) uid = u.GetString() ?? "";
                    if (doc.RootElement.TryGetProperty("saved_at", out var s)) saved = s.GetString() ?? "";
                }
            }
            catch { }
            WxBindStatus.Text = "已绑定"
                + (uid.Length > 0 ? $"：微信 ID {uid}" : "")
                + (saved.Length > 0 ? $"（{saved}）" : "") + "。";
        }

        /// <summary>清理微信凭据（解绑/换绑共用）：accounts 全目录文件 + .env 的 WEIXIN_* 键。绝不触碰其他配置与 vault。</summary>
        private static void CleanWeixinCredentials(string hermesHome)
        {
            var acctDir = Path.Combine(hermesHome, "weixin", "accounts");
            if (Directory.Exists(acctDir))
                foreach (var f in Directory.GetFiles(acctDir)) File.Delete(f);
            var envFile = Path.Combine(hermesHome, ".env");
            if (File.Exists(envFile))
            {
                var keep = File.ReadAllLines(envFile).Where(l =>
                    !l.StartsWith("WEIXIN_", StringComparison.Ordinal)
                    && !l.StartsWith("export WEIXIN_", StringComparison.Ordinal)).ToArray();
                HermesCtl.WriteTextAtomic(envFile, keep);
            }
            // 磁盘复核：失败必须向上抛，不能把「仍在绑定」显示成「解绑成功」。
            if (HermesCtl.EnvHasWeixin()) throw new IOException("微信绑定变量仍然存在，请检查文件权限后重试。");
            if (Directory.Exists(acctDir) && Directory.EnumerateFiles(acctDir).Any())
                throw new IOException("部分微信凭据文件未能删除，请关闭占用程序后重试。");
        }

        private async void BtnWxBind_Click(object sender, RoutedEventArgs e)
        {
            if (EnvHasWeixin())
            {
                if (!AppDialog.Confirm(this, "扫码后本机夺回绑定，原绑定设备将失效。继续？", "重新绑定微信")) return;
            }
            BtnWxBind.IsEnabled = false;
            BtnWxUnbind.IsEnabled = false;
            WxBindStatus.Text = "正在准备二维码……";
            try
            {
                _wxPrevRunning = await Task.Run(() => HermesCtl.State()) == "running";
                await Task.Run(() =>
                {
                    var stop = HermesCtl.GatewayCommand("stop", 120);
                    if (!stop.Success) throw new IOException("停止 Gateway 失败：" + stop.Error);
                    CleanWeixinCredentials(HermesHome);
                });
                _wxRebind = true;
                ShowPage("PageQr");
                StartQrFlow();
            }
            catch (Exception ex)
            {
                WxBindStatus.Text = "重绑准备失败，旧凭据可能仍在：" + ex.Message;
                if (_wxPrevRunning)
                    await Task.Run(() => HermesCtl.GatewayCommand("start", 120));
            }
            finally { UpdateWeixinStatus(); }
        }

        private async void BtnWxUnbind_Click(object sender, RoutedEventArgs e)
        {
            if (!AppDialog.Confirm(this, "解绑仅断开微信通道，记忆与文档不受影响。继续？", "解绑微信")) return;
            BtnWxBind.IsEnabled = false;
            BtnWxUnbind.IsEnabled = false;
            WxBindStatus.Text = "正在解绑……";
            try
            {
                var wasRunning = await Task.Run(() => HermesCtl.State()) == "running";
                _wxPrevRunning = wasRunning;
                await Task.Run(() =>
                {
                    var stop = HermesCtl.GatewayCommand("stop", 120);
                    if (!stop.Success) throw new IOException("停止 Gateway 失败：" + stop.Error);
                    CleanWeixinCredentials(HermesHome);
                    // 只在原本运行时才恢复：解绑不该把用户主动停掉的 Gateway 拉起来
                    if (wasRunning)
                    {
                        var start = HermesCtl.GatewayCommand("start", 120);
                        if (!start.Success) throw new IOException("恢复 Gateway 失败：" + start.Error);
                    }
                });
                ShowToast("微信已解绑", ToastKind.Success);
            }
            catch (Exception ex)
            {
                WxBindStatus.Text = "解绑未完成：" + ex.Message;
                ShowToast("解绑失败", ToastKind.Error);
                if (_wxPrevRunning)
                    await Task.Run(() => HermesCtl.GatewayCommand("start", 120));
            }
            finally { UpdateWeixinStatus(); }
        }

        private void FocusCfg()
        {
            Dispatcher.InvokeAsync(() =>
            {
                CfgUrl.Focus();
                CfgUrl.CaretIndex = CfgUrl.Text.Length;
            }, System.Windows.Threading.DispatcherPriority.Background);
        }

        private void BtnBack_Click(object sender, RoutedEventArgs e)
        {
            if (_inSetup)
            {
                ShowPage("PageSetup");
                RefreshSetup();
                return;
            }
            ShowPage("PageHome");
            HomeStatus.Text = _lastState switch
            {
                "running" => "Gateway 运行中，AI 在线",
                _ => "Gateway 已停止，AI 离线",
            };
        }

        private void BtnVault_Click(object sender, RoutedEventArgs e)
        {
            if (Directory.Exists(VaultDir))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{VaultDir}\"") { UseShellExecute = true });
        }

        // ================= 编辑记忆（应用内嵌 Markdown 编辑器） =================

        /// <summary>打开应用内对话窗口（嵌 Hermes 自己的 webapp）。安装器形态没有对话可谈——先装完。</summary>
        private void BtnChat_Click(object sender, RoutedEventArgs e)
        {
            if (AppPaths.IsSetup) return;
            ChatWindow.Open(this);
        }

        private void BtnEditor_Click(object sender, RoutedEventArgs e)
        {
            // 安装器形态没有「记忆编辑器」这一职责（那是已装好之后的事），安装阶段也不该打开它
            if (AppPaths.IsSetup) return;
            try
            {
                new MemoryEditorWindow { Owner = this }.ShowDialog();
            }
            catch (Exception ex) { ReportUiError("打开记忆编辑器", ex); }
        }

        // ================= 体检 / 自愈 =================

        // 体检结果缓存：进页只展示上次结果，只有点「重新检查」才真的跑一遍（用户裁决 2026-10-23）
        private List<HealthItem>? _healthItems;
        private DateTime _healthAt;

        private void LinkHealth_Click(object sender, RoutedEventArgs e)
        {
            ShowPage("PageHealth");
            if (_healthItems != null)
            {
                RenderHealth(_healthItems);
                UpdateHealthStatus(_healthItems);
                return;
            }
            _ = RunHealthAsync();
        }

        private void BtnHealthRefresh_Click(object sender, RoutedEventArgs e) => _ = RunHealthAsync();

        private void UpdateHealthStatus(List<HealthItem> items)
        {
            var fails = items.Count(i => i.Status == "fail");
            var warns = items.Count(i => i.Status == "warn");
            var summary = fails == 0 && warns == 0
                ? $"全部正常（{items.Count} 项）"
                : $"{items.Count} 项：{fails} 项需要处理，{warns} 项提醒";
            HealthStatus.Text = _healthAt == default
                ? summary
                : $"{summary} · 上次检查 {_healthAt:HH:mm:ss}";
        }

        private void BtnHealthLogs_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var dir = HermesCtl.LogsDir;
                Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
            }
            catch (Exception ex) { ReportUiError("打开日志", ex); }
        }

        private async Task RunHealthAsync()
        {
            BtnHealthRefresh.IsEnabled = false;
            HealthStatus.Text = "正在检查……";
            RenderHealthSkeleton();
            try
            {
                var items = await Task.Run(() => HealthCheck.Run());
                RenderHealth(items);
                // 刚 Add 完子项时布局还没跑，同步 ScrollToTop 有时落在旧 Extent 上（表现为一进页就在底部）。
                // 交给 Background 优先级再滚一次，此时 Extent 已按新内容算好。
                HealthScroll.ScrollToTop();
                _ = Dispatcher.BeginInvoke(new Action(() => HealthScroll.ScrollToTop()),
                    System.Windows.Threading.DispatcherPriority.Background);
                _healthItems = items;
                _healthAt = DateTime.Now;
                UpdateHealthStatus(items);
            }
            catch (Exception ex) { ReportUiError("体检", ex); }
            finally { BtnHealthRefresh.IsEnabled = true; }
        }

        /// <summary>检查期间的占位骨架：体检要跑十来次 CLI，慢的时候 5~10 秒。
        /// 空白页会让用户以为坏了——四条呼吸的灰条足以表达"在干活"。</summary>
        private void RenderHealthSkeleton()
        {
            HealthList.Children.Clear();
            var cardStyle = System.Windows.Application.Current.Resources["Card"] as Style;
            for (var i = 0; i < 4; i++)
            {
                var bar = new Border
                {
                    Height = 9,
                    Width = 280 - i * 42,
                    CornerRadius = new CornerRadius(4),
                    Background = Res("CardBorder"),
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
                };
                var card = new Border
                {
                    Style = cardStyle,
                    Height = 58,
                    Margin = new Thickness(0, 0, 0, 8),
                    Child = new Grid { Margin = new Thickness(18, 0, 16, 0), Children = { bar } },
                };
                card.Opacity = 0.35;
                card.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0.25, 0.7, new Duration(TimeSpan.FromMilliseconds(900)))
                    {
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever,
                        EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
                    });
                HealthList.Children.Add(card);
            }
        }

        private void RenderHealth(List<HealthItem> items)
        {
            HealthList.Children.Clear();
            var cardStyle = System.Windows.Application.Current.Resources["Card"] as Style;
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                var color = item.Status == "fail" ? Res("Danger")
                          : item.Status == "warn" ? Res("Warn")
                          : Res("Success");

                // 左侧 3px 色条：扫一眼就知道哪几行要处理，比给整张卡染色安静得多。
                var stripe = new Border
                {
                    Width = 3, Background = color, CornerRadius = new CornerRadius(2),
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 10),
                };

                var titleRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
                titleRow.Children.Add(new System.Windows.Shapes.Ellipse
                {
                    Width = 7, Height = 7, Fill = color, VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0),
                });
                titleRow.Children.Add(new TextBlock
                {
                    Text = item.Title, FontSize = 13, FontWeight = FontWeights.SemiBold,
                    Foreground = Res("Ink"), VerticalAlignment = VerticalAlignment.Center,
                });

                var text = new StackPanel();
                text.Children.Add(titleRow);
                text.Children.Add(new TextBlock
                {
                    Text = item.Detail, FontSize = 11.5, TextWrapping = TextWrapping.Wrap,
                    Foreground = Res("Muted"), Margin = new Thickness(15, 4, 0, 0), LineHeight = 18,
                });

                var content = new Grid { Margin = new Thickness(16, 10, 12, 10) };
                content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                content.Children.Add(text);

                // 检查通过的项目不该再摆一个"修复安装"按钮——那会让用户以为哪里坏了。
                if (item.Fix != HealthFix.None && item.Status != "ok")
                {
                    var btn = new System.Windows.Controls.Button
                    {
                        Content = FixLabel(item.Fix),
                        Style = System.Windows.Application.Current.Resources["GhostButton"] as Style,
                        Padding = new Thickness(14, 5, 14, 5),
                        FontSize = 12,
                        VerticalAlignment = VerticalAlignment.Center,
                        Tag = item,
                    };
                    btn.Click += BtnHealthFix_Click;
                    Grid.SetColumn(btn, 1);
                    content.Children.Add(btn);
                }

                var border = new Border
                {
                    Style = cardStyle,
                    Margin = new Thickness(0, 0, 0, 8),
                    Child = new Grid
                    {
                        Children = { stripe, content },
                    },
                };
                HealthList.Children.Add(border);

                // 逐条错峰入场（每行 28ms，封顶 12 行）：视线自然从上往下走，
                // 也让"重新检查"有一个可感知的结束点，而不是所有行同时啪地出现。
                border.Opacity = 0;
                var tt = new System.Windows.Media.TranslateTransform(0, 8);
                border.RenderTransform = tt;
                var delay = TimeSpan.FromMilliseconds(Math.Min(i, 12) * 28);
                border.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(220)))
                {
                    BeginTime = delay, EasingFunction = EaseOut,
                });
                tt.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty,
                    new DoubleAnimation(8, 0, new Duration(TimeSpan.FromMilliseconds(280)))
                    {
                        BeginTime = delay, EasingFunction = EaseOut,
                    });
            }
        }

        private static string FixLabel(HealthFix fix) => fix switch
        {
            HealthFix.StartGateway => "启动 Gateway",
            HealthFix.InstallGateway => "重装任务",
            HealthFix.Reinstall => "修复安装",
            HealthFix.OpenLogs => "看日志",
            _ => "处理",
        };

        private async void BtnHealthFix_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not System.Windows.Controls.Button btn || btn.Tag is not HealthItem item) return;
            btn.IsEnabled = false;
            try
            {
                switch (item.Fix)
                {
                    case HealthFix.StartGateway:
                        HealthStatus.Text = "正在启动 Gateway……";
                        await Task.Run(() => HermesCtl.GatewayCommand("start", 120));
                        break;
                    case HealthFix.InstallGateway:
                        HealthStatus.Text = "正在重建 Gateway 服务……";
                        if (HermesCtl.GatewayLauncherStale()) HermesCtl.ResetGatewayTask();
                        Environment.SetEnvironmentVariable("HERMES_GATEWAY_INSTALL_START_ON_LOGIN",
                            AutoStart.IsOn ? "1" : "0");
                        Environment.SetEnvironmentVariable("HERMES_NONINTERACTIVE", "1");
                        try { await Task.Run(() => HermesCtl.Run("gateway install", 600)); }
                        finally { Environment.SetEnvironmentVariable("HERMES_NONINTERACTIVE", null); }
                        break;
                    case HealthFix.OpenLogs:
                        BtnHealthLogs_Click(sender, e);
                        break;
                    case HealthFix.Reinstall:
                        AppDialog.Info(this,
                            "这一项需要重新运行安装包 Setup.exe 修复（已完成的步骤会自动跳过，记忆与配置不受影响）。", "体检");
                        break;
                }
            }
            catch (Exception ex) { ReportUiError("修复", ex); }
            finally
            {
                btn.IsEnabled = true;
                await RunHealthAsync();
            }
        }

        // ================= 设置页（每日新对话） =================

        private bool _settingsLoading;

        private void LinkSettings_Click(object sender, RoutedEventArgs e)
        {
            ShowPage("PageSettings");
            LoadSettingsPage();
        }

        private void LoadSettingsPage()
        {
            _settingsLoading = true;
            try
            {
                var (enabled, time) = HermesCtl.GetDailyNewSession();
                ChkDailyNew.IsChecked = enabled;
                DailyTimeBox.Text = time;
                DailyTimeBox.IsEnabled = enabled;

                // 注册表说开着、cron 里却没有（或被暂停）：如实说明，不假装在工作
                var job = HermesCtl.DailyJobInfo();
                if (enabled && (!job.exists || !job.enabled))
                {
                    SettingsHint.Foreground = Brush("#EF6C00");
                    SettingsHint.Text = job.exists
                        ? "定时任务处于暂停状态，点「保存」重新启用。"
                        : "定时任务不存在（可能被手动删除），点「保存」重建。";
                }
                else
                {
                    SettingsHint.Foreground = Brush("#90A4AE");
                    SettingsHint.Text = enabled ? "已开启" : "当前关闭";
                }
            }
            finally { _settingsLoading = false; }
        }

        private void ChkDailyNew_Changed(object sender, RoutedEventArgs e)
        {
            if (_settingsLoading) return;
            DailyTimeBox.IsEnabled = ChkDailyNew.IsChecked == true;
        }

        private async void BtnSaveSettings_Click(object sender, RoutedEventArgs e)
        {
            var enabled = ChkDailyNew.IsChecked == true;
            var time = (DailyTimeBox.Text ?? "").Trim();
            if (HermesCtl.CronOf(time) == null)
            {
                SettingsHint.Foreground = Brush("#C62828");
                SettingsHint.Text = "时间格式应为 HH:mm，例如 04:00";
                return;
            }

            BtnSaveSettings.IsEnabled = false;
            SettingsHint.Foreground = Brush("#78909C");
            SettingsHint.Text = "正在保存……";
            try
            {
                var sourceDir = ResolvePayloadRoot();
                var (ok, msg) = await Task.Run(() => HermesCtl.SetDailyNewSession(enabled, time, sourceDir));
                SettingsHint.Foreground = Brush(ok ? "#2E7D32" : "#C62828");
                SettingsHint.Text = msg;
                ShowToast(ok ? "已保存" : "保存失败", ok ? ToastKind.Success : ToastKind.Error);
            }
            catch (Exception ex) { ReportUiError("保存设置", ex); }
            finally { BtnSaveSettings.IsEnabled = true; }
        }

        /// <summary>随包资源根目录（含 scripts/ 与 memory/）：优先仓库目录，其次解压出来的 payload。
        /// 安装器与程序本体两种形态都能取到，不用猜。</summary>
        private string ResolvePayloadRoot()
        {
            try
            {
                var root = _repoRoot ?? FindRepoRoot();
                if (!string.IsNullOrEmpty(root) && Directory.Exists(Path.Combine(root, "scripts"))) return root;
            }
            catch { }
            var pd = PayloadDir;
            if (ExtractPayload(pd)) return pd;
            return _repoRoot ?? "";
        }

        /// <summary>主界面 → 安装向导：直接切到向导首页并重跑预检。
        /// 已安装状态下重跑，install.ps1 会自动跳过已完成步骤；若此前落在"安装不完整"状态，
        /// 这也是唯一的自愈入口（启动判定把不完整安装导向向导，本按钮则让日常态也能回去）。</summary>
        // 原「安装向导」按钮已移除（2026-09-16 用户裁决）：安装器与日常管理器分离，
        // 管理器窗口不提供安装入口。GoWelcome() 仍保留——它服务于 App.OnStartup 里
        // "运行时缺失/损坏 → 自动落到向导页自助修复" 那条路径（不是用户主动点进来的）。

        /// <summary>明暗开关：Checked=深色。用户点一下，整个界面在 280ms 内换色。</summary>
        private void ChkDark_Changed(object sender, RoutedEventArgs e)
        {
            if (!_themeUiReady) return;
            var dark = ChkDark.IsChecked == true;
            if (dark == Theme.IsDark) return;
            Theme.SetDark(dark);
            ApplyGirlIcon();
            Theme.ApplyTitleBar(this);
            FlashForTheme();
            // 首页状态文字/圆点是代码写进去的本地颜色，不随 DynamicResource 走，这里补刷一次。
            if (PageHome.Visibility == Visibility.Visible) UpdateHomeStatus(_lastState);
            RefreshHelpTheme();
        }

        /// <summary>帮助页的每一行颜色是渲染时取样的（不是 DynamicResource），换主题必须重画，
        /// 否则深色下会拿浅色的墨色画在深底上。</summary>
        private void RefreshHelpTheme()
        {
            try
            {
                if (PageApiHelp.Visibility == Visibility.Visible) RenderApiHelp();
                if (PageCommands.Visibility == Visibility.Visible) RenderCommands();
            }
            catch { }
        }

        private bool _themeUiReady;
        private bool _locLocked;     // 位置页处于"已有安装、只读"状态：校验必须跳过，否则修复安装会被"目录非空"挡住
        private bool _prepLoc;       // 预填位置时抑制 TextChanged，避免留下红色校验残留

        // —— 品牌水印（右下角）：全透明底，深=白线稿/浅=黑线稿；主界面与安装向导共用一张 ——
        // 从嵌入资源加载（单文件分发）；Theme.SetDark 只换资源字典，图标需手动重载。
        private void ApplyGirlIcon()
        {
            try
            {
                var asm = System.Reflection.Assembly.GetExecutingAssembly();
                var name = Theme.IsDark ? "girl-dark.png" : "girl-light.png";
                using var s = asm.GetManifestResourceStream(name);
                if (s == null) return;
                var bmp = new System.Windows.Media.Imaging.BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bmp.StreamSource = s;
                bmp.EndInit();
                bmp.Freeze();
                if (GirlWatermark != null) GirlWatermark.Source = bmp;
                if (GirlIcon != null) GirlIcon.Source = bmp;
            }
            catch { }
        }

        private void HideToTray()
        {
            Hide();
            WindowState = WindowState.Minimized;
        }

        public void ShowFromTray()
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
        }

        /// <summary>关闭询问：最小化到托盘 / 退出；勾"记住"以后不再弹（托盘菜单可改回）。</summary>
        private bool ShowCloseDialog(out bool remember)
        {
            remember = false;
            var dlg = new Window
            {
                Title = "HerMemory",
                Width = 460,
                SizeToContent = SizeToContent.Height,
                MinHeight = 170,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                ResizeMode = ResizeMode.NoResize,
                Background = System.Windows.Application.Current.Resources["WindowBg"] as System.Windows.Media.Brush
                    ?? new System.Windows.Media.SolidColorBrush(
                        (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#FAFBFC")),
            };
            var rememberBox = new System.Windows.Controls.CheckBox
            {
                Content = "记住此选择，以后不再询问",
                FontSize = 12.5,
                Foreground = System.Windows.Application.Current.Resources["Ink"] as System.Windows.Media.Brush
                    ?? System.Windows.Media.Brushes.DimGray,
                Margin = new Thickness(0, 16, 0, 0),
            };
            string? result = null;
            var stack = new System.Windows.Controls.StackPanel { Margin = new Thickness(28, 24, 28, 20) };
            stack.Children.Add(new TextBlock
            {
                Text = "要退出 HerMemory，还是最小化到系统托盘？",
                FontSize = 14.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = System.Windows.Application.Current.Resources["Ink"] as System.Windows.Media.Brush
                    ?? System.Windows.Media.Brushes.Black,
            });
            stack.Children.Add(new TextBlock
            {
                Text = "最小化后 AI 仍在后台运行。",
                FontSize = 12,
                Foreground = System.Windows.Media.Brushes.Gray,
                Margin = new Thickness(0, 6, 0, 0),
            });
            stack.Children.Add(rememberBox);
            var row = new System.Windows.Controls.StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                Margin = new Thickness(0, 20, 0, 0),
            };
            var appRes = System.Windows.Application.Current.Resources;
            var bTray = new System.Windows.Controls.Button { Content = "最小化到托盘", Style = appRes["AccentButton"] as Style, FontSize = 13.5, Padding = new Thickness(18, 8, 18, 8) };
            var bExit = new System.Windows.Controls.Button { Content = "退出", Style = appRes["GhostButton"] as Style, FontSize = 13.5, Margin = new Thickness(12, 0, 0, 0), Padding = new Thickness(18, 8, 18, 8) };
            bTray.Click += (_, _) => { result = "tray"; dlg.Close(); };
            bExit.Click += (_, _) => { result = "exit"; dlg.Close(); };
            row.Children.Add(bTray);
            row.Children.Add(bExit);
            stack.Children.Add(row);
            dlg.Content = stack;
            dlg.ShowDialog();
            remember = rememberBox.IsChecked == true;
            return result == "tray";
        }

        // ================= 页 1：预检 =================

        /// <summary>本轮启动是否已经尝试过自提权（由命令行标记传入）。
        /// 防止用户拒绝 UAC 后无限重启：提权实例带该标记启动，不再重复尝试。</summary>
        private static bool ElevationAttempted =>
            Environment.GetCommandLineArgs().Any(a =>
                string.Equals(a, "--elevated-attempted", StringComparison.OrdinalIgnoreCase));

        /// <summary>当前进程是否持有管理员令牌。</summary>
        private static bool IsElevated()
        {
            try
            {
                using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
                return new System.Security.Principal.WindowsPrincipal(id)
                    .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        /// <summary>开发者模式是否开启（开启后非管理员也能创建符号链接）。</summary>
        private static bool IsDeveloperModeOn()
        {
            try
            {
                using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock");
                return Convert.ToInt32(k?.GetValue("AllowDevelopmentWithoutDevLicense") ?? 0) == 1;
            }
            catch { return false; }
        }

        /// <summary>两个注入槽位（符号链接）是否已就位。
        /// 已就位时 install.ps1 的 LinkOne 幂等直接返回，不再需要提权——避免重跑向导也弹 UAC。</summary>
        private static bool InjectionLinksReady()
        {
            return IsSymbolicLink(Path.Combine(HermesCtl.HermesHome, "SOUL.md"))
                && IsSymbolicLink(Path.Combine(
                       Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".hermes.md"));
        }

        private static bool IsSymbolicLink(string path)
        {
            try { var fi = new FileInfo(path); return fi.Exists && fi.LinkTarget != null; }
            catch { return false; }
        }

        /// <summary>以管理员身份重启自身（触发一次 UAC）。返回 true 表示已成功派发，本实例应退出。
        /// 失败（用户拒绝 UAC / runas 不可用）返回 false，流程继续走非提权安装——
        /// install.ps1 第 5 段会给出明确提示，不会静默。</summary>
        private static bool TryRelaunchElevated(params string[] extraArgs)
        {
            try
            {
                var self = SelfPath;
                if (string.IsNullOrEmpty(self) || !File.Exists(self)) return false;
                // 必须先释放单实例锁：提权实例启动后会抢同一把锁
                App.ReleaseSingleInstance();
                // 附加参数必须带上：卸载是从「设置 → 应用」以普通权限启动的，
                // 提权重启后若丢掉 --uninstall，用户会被丢到安装向导页而不是卸载页。
                var args = new List<string> { "--elevated-attempted" };
                if (extraArgs != null) args.AddRange(extraArgs.Where(a => !string.IsNullOrWhiteSpace(a)));
                var psi = new ProcessStartInfo(self, string.Join(" ", args))
                {
                    UseShellExecute = true,     // runas 动词要求 ShellExecute
                    Verb = "runas",             // 弹 UAC
                    WorkingDirectory = Path.GetDirectoryName(self) ?? "",
                };
                Process.Start(psi);
                App.RequestExit();
                return true;
            }
            catch { return false; }
        }

        private void RunPrecheck()
        {
            var notes = new List<string>();
            PrecheckDot.Fill = Res("Accent");
            StartPulse(PrecheckHalo);

            // 权限前置。两个理由，安装器形态命中第一个、程序本体形态命中第二个：
            //   ① 拆包后程序本体要落进 Program Files，卸载项要写 HKLM —— 都必须管理员令牌。
            //      所以安装器**总是**提权（一次 UAC），不再看开发者模式脸色。
            //   ② install.ps1 第 5 段用**文件符号链接**把 vault 里的 SOUL.md / AGENTS.md 注入到
            //      HERMES_HOME 与 $HOME。文件符号链接需要 SeCreateSymbolicLinkPrivilege，
            //      只有「管理员令牌」或「开发者模式」二者之一满足才可免提权；都不满足时该段直接 Die
            //      → 安装在符号链接处硬停（且用户此前已白填 API 参数）。
            // 槽位已就位 / 已尝试过 / 用户拒绝 → 不打扰，继续原流程。
            bool needElevation = AppPaths.IsSetup || (!IsDeveloperModeOn() && !InjectionLinksReady());
            if (!ElevationAttempted && !IsElevated() && needElevation)
            {
                if (TryRelaunchElevated()) return;   // 本实例已请求退出，提权实例接管
            }

            // payload 新鲜度由 .hm-payload-stamp 机制保证
            // 仓库定位：从 exe 所在目录逐级向上找 install.ps1；找不到则解压内嵌发行包（裸 exe 分发，无需仓库文件随行）
            _repoRoot = FindRepoRoot();
            if (_repoRoot == null)
            {
                var pd = PayloadDir;
                if (ExtractPayload(pd)) _repoRoot = pd;
            }
            notes.Add(_repoRoot != null
                ? "安装源已就位"
                : "安装源缺失（请检查磁盘空间与权限）");

            // git 不再预检：上游官方安装器自带 Stage-Git，自动便携化安装 PortableGit（pin 版上游源码实证），
            // 装后 export.sh / memory-size.sh 等 bash 脚本所需的 Git Bash 亦由其提供。

            // 离线资源包自检已移除（2026-09-16 瘦身，用户定案）。
            // 理由：assets-offline.zip 不再随包（随包只剩内核源码快照 / uv / rg 三件），
            // 这条判据对两种形态都恒为假 —— 于是预检一上来就是橙黄色「未发现离线资源包」，
            // 而「从国内镜像安装」本来就是现在的正常路径，不是异常。留着只会让新用户以为装不上。

            // 权限状态如实回显（不提权也能装，但符号链接那一步会失败——用户要能提前看到）
            bool linksReady = InjectionLinksReady();
            notes.Add(linksReady ? "注入槽位已就位"
                : IsElevated() ? "管理员权限：已具备"
                : IsDeveloperModeOn() ? "开发者模式：已开启"
                : "管理员权限：未具备（注入槽位可能创建失败）");

            // 安装不完整（2026-09-11）：bin\hermes.exe 在场但解释器链断了 —— 启动判定会把这种情况
            // 导向向导（见 HermesCtl.Installed）。用户必须知道"重跑一次即可修复"，
            // 而不是误以为要从零重装、或以为程序坏了。
            bool brokenInstall = File.Exists(Path.Combine(HermesCtl.HermesHome, "bin", "hermes.exe"))
                                 && !HermesCtl.InterpreterHealthy();
            if (brokenInstall) notes.Add("检测到安装不完整（解释器缺失），重新安装即可修复");

            bool allOk = _repoRoot != null;
            StopPulse(PrecheckHalo);
            PrecheckDot.Fill = brokenInstall ? Res("Warn") : allOk ? Res("Success") : Res("Danger");
            PrecheckStatus.Text = string.Join(Environment.NewLine, notes);
            PrecheckStatus.Foreground = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(
                    brokenInstall ? "#EF6C00"
                    : allOk ? "#2E7D32" : "#C62828"));
            BtnStart.IsEnabled = allOk;
        }

        private static string? FindRepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (int hop = 0; dir != null && hop < 6; hop++, dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "install.ps1"))) return dir.FullName;
            }
            return null;
        }

        /// <summary>定位微信登录脚本：优先发行仓库目录文件；缺失（从旧的发行目录拷贝/残缺仓库启动）
        /// 时回落本 exe 内嵌 payload（构建戳保证新鲜）——QR 流对启动位置免疫。</summary>
        private string? ResolveQrScript()
        {
            try
            {
                var inRepo = _repoRoot == null ? null : Path.Combine(_repoRoot, "scripts", "weixin_qr_login.py");
                if (inRepo != null && File.Exists(inRepo)) return inRepo;
            }
            catch { }
            var pd = PayloadDir;
            if (ExtractPayload(pd))
            {
                var s = Path.Combine(pd, "scripts", "weixin_qr_login.py");
                if (File.Exists(s)) return s;
            }
            return null;
        }

        /// <summary>内嵌发行包解压目录（按版本隔离，exe 升级后旧解压不残留使用）。</summary>
        private static string PayloadDir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HerMemory", "payload",
            (System.Reflection.Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 1)).ToString(3));

        /// <summary>把构建期嵌入的仓库 payload（payload/… 资源，对应 memory/docs/skins/scripts + 根部脚本）
        /// 逐字节解压到 dir——BOM/编码与仓库文件一致（install.ps1 的 UTF-8 BOM 得以保留）。
        /// 新鲜度以 exe 构建时间戳为准（.hm-payload-stamp）：同版本号目录换新版 exe 也整包重刷，杜绝陈旧快照复用。</summary>
        private static bool ExtractPayload(string dir)
        {
            try
            {
                long stamp = 0;
                try { var self = SelfPath; stamp = self.Length > 0 ? File.GetLastWriteTimeUtc(self).Ticks : 0; } catch { }
                var stampFile = Path.Combine(dir, ".hm-payload-stamp");
                try
                {
                    // stamp=0 表示取不到自身路径：不认缓存，整包重解，避免误判为"已是最新"。
                    // 2026-09-16 瘦身：原先这里还要求「assets-offline.zip 在场」（zipReady）。
                    // 该 zip 已不再随包，AppPaths.HasOfflineAssets 恒为 false，条件恒真 —— 属死代码，已移除。
                    // payload 的新鲜度改由 .hm-payload-stamp 单独保证（构建戳一致即视为与 exe 同步）。
                    if (stamp != 0 && File.Exists(Path.Combine(dir, "install.ps1")) && File.Exists(stampFile)
                        && long.TryParse(File.ReadAllText(stampFile), out var s) && s == stamp)
                        return true; // 构建戳一致 = 目录内容与本 exe 完全同步
                }
                catch { }
                var asm = System.Reflection.Assembly.GetExecutingAssembly();
                // 整包压缩（payload/payload.zip）：bundle / uv.exe / artifacts 打成一个 zip 内嵌，
                // 体积按实际压缩比省下来（逐文件内嵌时这些大件一个字节都压不动）。
                // 解开后目录结构与逐文件内嵌完全一致，安装流程无感。
                using (var zs = asm.GetManifestResourceStream("payload/payload.zip"))
                {
                    if (zs != null)
                    {
                        using var za = new System.IO.Compression.ZipArchive(zs, System.IO.Compression.ZipArchiveMode.Read);
                        foreach (var entry in za.Entries)
                        {
                            if (string.IsNullOrEmpty(entry.Name)) continue; // 目录项
                            var zdst = Path.Combine(dir, entry.FullName.Replace('/', Path.DirectorySeparatorChar));
                            Directory.CreateDirectory(Path.GetDirectoryName(zdst)!);
                            using var es = entry.Open();
                            using var zfs = File.Create(zdst);
                            es.CopyTo(zfs);
                        }
                    }
                }
                foreach (var name in asm.GetManifestResourceNames())
                {
                    if (!name.StartsWith("payload/", StringComparison.Ordinal)) continue;
                    if (name == "payload/payload.zip") continue; // 上面已按条目解开
                    var dst = Path.Combine(dir, name["payload/".Length..].Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                    using var rs = asm.GetManifestResourceStream(name);
                    if (rs == null) continue;
                    using var fs = File.Create(dst);
                    rs.CopyTo(fs);
                }
                try { File.WriteAllText(stampFile, stamp.ToString()); } catch { }
                return File.Exists(Path.Combine(dir, "install.ps1"));
            }
            catch { return false; }
        }

        /// <summary>安装器专属：把内嵌的**程序本体**（app/HerMemory.exe，由 build-release.ps1 预先发布并嵌入）
        /// 释放到目标程序目录。程序本体形态没有这个资源，调用方需先判 AppPaths.IsSetup。
        /// 返回是否真的产出了可运行的 HerMemory.exe —— 只报"写成功"不够，缺了主文件等于没装成。</summary>
        private static bool ExtractAppFiles(string appDir)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(appDir)) return false;
                var asm = System.Reflection.Assembly.GetExecutingAssembly();
                Directory.CreateDirectory(appDir);
                foreach (var name in asm.GetManifestResourceNames())
                {
                    if (!name.StartsWith("app/", StringComparison.Ordinal)) continue;
                    var dst = Path.Combine(appDir, name["app/".Length..].Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                    using var rs = asm.GetManifestResourceStream(name);
                    if (rs == null) continue;
                    using var fs = File.Create(dst);
                    rs.CopyTo(fs);
                }
                return File.Exists(Path.Combine(appDir, "HerMemory.exe"));
            }
            catch { return false; }
        }

        /// <summary>切换页面：只认有名字的直接子 Grid（页面），未命名的容器不参与。
        /// 页面名写错时不能静默留一片空白——记日志便于以后定位。
        /// **进入动画只对"从隐藏变可见"的那一页播放**：同一页重复 Show（如托盘每次唤起首页）
        /// 不会再抖一下，否则用户会以为界面在闪。</summary>
        private void ShowPage(string name)
        {
            var matched = false;
            foreach (var child in PageHost.Children)
            {
                if (child is not Grid g || g.Name.Length == 0) continue;
                var on = g.Name == name;
                if (on)
                {
                    matched = true;
                    if (g.Visibility != Visibility.Visible)
                    {
                        g.Visibility = Visibility.Visible;
                        AnimatePageIn(g);
                    }
                }
                else if (g.Visibility == Visibility.Visible)
                {
                    g.Visibility = Visibility.Collapsed;
                }
            }

            if (!matched) ReportUiError("切换页面", new InvalidOperationException("未找到页面：" + name));
        }

        // ================= 动效 =================
        // 统一口径：只碰 Opacity 与 RenderTransform，绝不触发布局（Measure/Arrange 一次都不重跑）。
        // 曲线用 QuarticEase-Out：起步快、收尾轻，观感比 Cubic 更"跟手"，是 iOS/macOS 那类
        // 系统动效的手感来源。时长全部压在 200ms 上下——超过 260ms 就开始显得拖。

        private static readonly Duration FadeIn = new(TimeSpan.FromMilliseconds(170));
        private static readonly Duration SlideIn = new(TimeSpan.FromMilliseconds(240));

        private static QuarticEase EaseOut => new() { EasingMode = EasingMode.EaseOut };
        private static QuarticEase EaseInOutQuart => new() { EasingMode = EasingMode.EaseInOut };

        private void PlayWindowIntro()
        {
            RootGrid.Opacity = 0;
            var tt = new System.Windows.Media.TranslateTransform(0, 10);
            RootGrid.RenderTransform = tt;
            RootGrid.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(220))) { EasingFunction = EaseOut });
            tt.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty,
                new DoubleAnimation(10, 0, new Duration(TimeSpan.FromMilliseconds(320))) { EasingFunction = EaseOut });
        }

        private static void AnimatePageIn(FrameworkElement page)
        {
            page.Opacity = 0;
            var tt = new System.Windows.Media.TranslateTransform(0, 10);
            page.RenderTransform = tt;
            page.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
            page.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, FadeIn) { EasingFunction = EaseOut });
            tt.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty,
                new DoubleAnimation(10, 0, SlideIn) { EasingFunction = EaseOut });

            // 直接子级错峰：卡片按顺序各晚 34ms 起跑，读起来像"一页正在展开"而不是"整块糊上来"。
            // 只对直接子元素做，不递归——递归会命中几百个 TextBlock，动画开销反而盖过观感。
            AnimateChildrenStagger(page);
        }

        /// <summary>对容器的直接子元素做错峰淡入。只处理 Panel，且最多 8 个——第 9 个之后同时入场，
        /// 否则一页二十项会把总时长拖到半秒以上。</summary>
        private static void AnimateChildrenStagger(FrameworkElement page)
        {
            System.Windows.Controls.Panel? host = page as System.Windows.Controls.Panel;
            if (host == null)
            {
                // 大多数页是 Grid 包一层 ScrollViewer/StackPanel：取第一个可见的 Panel 当宿主。
                foreach (var child in LogicalTreeHelper.GetChildren(page))
                {
                    if (child is System.Windows.Controls.ScrollViewer sv) { host = sv.Content as System.Windows.Controls.Panel; break; }
                    if (child is System.Windows.Controls.Panel p) { host = p; break; }
                }
            }
            if (host == null) return;
            // 常见结构是 Grid → 单个 ScrollViewer → StackPanel：穿透两层才拿得到真正的卡片列表，
            // 否则整页只有"一个孩子"，错峰就退化成整体淡入。
            if (host.Children.Count == 1 && host.Children[0] is System.Windows.Controls.ScrollViewer only
                && only.Content is System.Windows.Controls.Panel inner) host = inner;
            int i = 0;
            foreach (var child in host.Children)
            {
                if (i >= 8) break;
                if (child is not FrameworkElement fe || fe.Visibility != Visibility.Visible) continue;
                // 页头/返回键不参与错峰：它们本来就该第一个出现。
                if (fe is System.Windows.Controls.Button) continue;
                // 设计上就是隐藏的元素（Opacity=0，靠别处动画点亮）不碰，否则会被我们错峰"点亮"。
                if (fe.Opacity <= 0.01) continue;
                var delay = TimeSpan.FromMilliseconds(30 + i * 34);
                var targetOpacity = fe.Opacity;   // 水印类元素本来就是 0.14，要回到它自己的值
                if (fe.Opacity >= 0.99) fe.Opacity = 0;   // 本来不透明的才压到 0 起跑
                var ct = new System.Windows.Media.TranslateTransform(0, 7);
                fe.RenderTransform = ct;
                fe.BeginAnimation(OpacityProperty, new DoubleAnimation(fe.Opacity, targetOpacity, new Duration(TimeSpan.FromMilliseconds(200)))
                {
                    BeginTime = delay, EasingFunction = EaseOut,
                });
                ct.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty,
                    new DoubleAnimation(7, 0, new Duration(TimeSpan.FromMilliseconds(280)))
                    {
                        BeginTime = delay, EasingFunction = EaseOut,
                    });
                i++;
            }
        }

        /// <summary>状态灯呼吸：只动透明度。18px 的光晕在 9px 圆点外一涨一落，就是"活着"的感觉。</summary>
        private static void StartPulse(System.Windows.Shapes.Ellipse halo)
        {
            var anim = new DoubleAnimation(0.5, 0.0, new Duration(TimeSpan.FromMilliseconds(1500)))
            {
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseOut },
            };
            halo.BeginAnimation(OpacityProperty, anim);
        }

        private static void StopPulse(System.Windows.Shapes.Ellipse halo)
        {
            halo.BeginAnimation(OpacityProperty, null);
            halo.Opacity = 0;
        }

        /// <summary>换主题时的交叉淡入：整页压暗一瞬再回来，比"颜色啪地跳变"柔和得多。</summary>
        private void FlashForTheme()
        {
            var fade = new DoubleAnimationUsingKeyFrames();
            fade.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            fade.KeyFrames.Add(new EasingDoubleKeyFrame(0.35, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(90))));
            fade.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(280))));
            RootGrid.BeginAnimation(OpacityProperty, fade);
        }

        /// <summary>取主题令牌。主题切换后 DynamicResource 会自动刷新 XAML，但代码里 set 过的
        /// Foreground/Fill 是本地值，必须重新取一次——所以状态刷新路径统一走这里。</summary>
        private static System.Windows.Media.Brush Res(string key) =>
            System.Windows.Application.Current?.Resources[key] as System.Windows.Media.Brush
            ?? System.Windows.Media.Brushes.Gray;

        // ================= 页 2：参数 =================
        private void BtnStart_Click(object sender, RoutedEventArgs e)
        {
            // 安装顺序（2026-09-15 用户定）：先选目录 → 安装 → 再填记忆与 API。
            // 参数页因此移到安装之后，它不再承担"开始安装"的职责。
            // 注意必须在这里初始化位置页——原先这一步是在参数页的「确定」里做的。
            PrepareLocationPage();
            ShowPage("PageLocation");
        }

        private void BtnDocs_Click(object sender, RoutedEventArgs e)
        {
            var docs = Path.Combine(VaultDocs);
            if (!Directory.Exists(docs) && _repoRoot != null) docs = Path.Combine(_repoRoot, "docs");
            if (Directory.Exists(docs)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{docs}\"") { UseShellExecute = true });
        }

        private async void BtnModels_Click(object sender, RoutedEventArgs e)
        {
            var url = CleanAscii(UrlBox.Text).TrimEnd('/');
            var key = CleanAscii(KeyBox.Text);
            if (url.Length == 0 || key.Length == 0)
            {
                ParamStatus.Text = "请填写 Base URL 与 API Key。";
                ParamStatus.Foreground = Brush("#C62828");
                return;
            }
            BtnModels.IsEnabled = false;
            ParamStatus.Text = "正在获取模型列表……";
            ParamStatus.Foreground = Brush("#78909C");
            var (code, body) = await Task.Run(() => CurlModels(url, key));
            List<string> ids = new();
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    foreach (var m in arr.EnumerateArray())
                        if (m.TryGetProperty("id", out var id)) ids.Add(id.GetString() ?? "");
            }
            catch { }
            ids = ids.Where(s => s.Length > 0).Distinct().ToList();
            if (code == "200" && ids.Count > 0)
            {
                ModelCombo.ItemsSource = ids;
                ModelCombo.SelectedIndex = 0;
                ParamStatus.Text = $"已获取 {ids.Count} 个可用模型，请选择默认模型。";
                ParamStatus.Foreground = Brush("#2E7D32");
            }
            else if (code == "401" || code == "403")
            {
                ParamStatus.Text = $"[{code}] 认证未通过，请检查 API Key。";
                ParamStatus.Foreground = Brush("#C62828");
            }
            else if (code == "000" || code.Length == 0)
            {
                ParamStatus.Text = "[连接超时] 无法连接该地址，请检查网络或代理设置。";
                ParamStatus.Foreground = Brush("#C62828");
            }
            else
            {
                ParamStatus.Text = $"[{code}] 获取失败，请核对地址与 Key。";
                ParamStatus.Foreground = Brush("#C62828");
            }
            BtnModels.IsEnabled = true;
        }

        private void BtnNext_Click(object sender, RoutedEventArgs e)
        {
            var url = CleanAscii(UrlBox.Text).TrimEnd('/');
            var key = CleanAscii(KeyBox.Text);
            // 有的服务商不提供 /models（或返回空列表）：允许直接键入型号，不把人卡死在下拉框上。
            var model = (ModelCombo.SelectedItem as string ?? ModelCombo.Text ?? "").Trim();
            if (url.Length == 0 || key.Length == 0 || model.Length == 0)
            {
                ParamStatus.Text = "请完整填写地址与 Key，并选择模型。";
                ParamStatus.Foreground = Brush("#C62828");
                return;
            }
            // 档位：三选一，或自定义（确定时校验两个 100-9999999 整数）
            string tier; int customMem = 0, customUser = 0;
            if (Tier4.IsChecked == true)
            {
                if (!int.TryParse(CustomMem.Text.Trim(), out customMem) || !int.TryParse(CustomUser.Text.Trim(), out customUser)
                    || customMem < 100 || customMem > 9999999 || customUser < 100 || customUser > 9999999)
                {
                    ParamStatus.Text = "自定义档位：MEMORY 与 USER 需分别填 100-9999999 的整数。";
                    ParamStatus.Foreground = Brush("#C62828");
                    return;
                }
                tier = "custom";
            }
            else tier = Tier1.IsChecked == true ? "1" : Tier2.IsChecked == true ? "2" : "3";
            _provBase = url;
            _provModel = model;
            _pendTier = tier; _pendUrl = url; _pendKey = key; _pendModel = model;
            _pendMem = customMem; _pendUser = customUser;
            // 阶段 2（配置）：环境此前已装好，这里只做记忆档位 + AI 配置 + 微信 + gateway，
            // 靠 install.ps1 的断点续装自动跳过已完成的步骤。
            StartInstall(2);
        }

        // ================= 页 3：安装位置 =================
        // 已有安装 → 该页只读（用户裁决：位置仅首次安装可选）。
        // 理由：计划任务脚本里写的是绝对路径，venv 的 pyvenv.cfg、uv 蹦床也都是绝对路径，
        // 事后改位置等价于卸载重装，而"半移动"的状态无法自愈。

        private readonly record struct ParamPrefill(string Url, string Key, string Model, string Mem, string Usr);

        /// <summary>读现有模型与档位配置（后台线程调用，内部串行跑几次 CLI）。</summary>
        private static ParamPrefill ReadExistingModelConfig()
        {
            var (url, _, key) = HermesCtl.GetModelCfg();
            var def = CleanAscii(HermesCtl.Run("config get model.default", 20).Trim().Trim('"'));
            if (def.Length > 120 || def.Contains("not set", StringComparison.OrdinalIgnoreCase)) def = "";
            string Limit(string name)
            {
                var m = System.Text.RegularExpressions.Regex.Match(HermesCtl.Run($"config get {name}", 20), @"(\d{3,7})");
                return m.Success ? m.Groups[1].Value : "";
            }
            return new ParamPrefill(url, key, def,
                Limit("memory.memory_char_limit"), Limit("memory.user_char_limit"));
        }

        private void ApplyPrefill(ParamPrefill? cfg)
        {
            if (cfg is not { } v) return;
            if (v.Url.Length > 0) UrlBox.Text = v.Url;
            if (v.Key.Length > 0) KeyBox.Text = v.Key;
            if (v.Model.Length > 0)
            {
                ModelCombo.ItemsSource = new[] { v.Model };
                ModelCombo.SelectedIndex = 0;
            }
            switch ((v.Mem, v.Usr))
            {
                case ("2200", "1375"): Tier1.IsChecked = true; break;
                case ("5000", "3000"): Tier2.IsChecked = true; break;
                case ("10000", "5000"): Tier3.IsChecked = true; break;
                default:
                    if (v.Mem.Length > 0 && v.Usr.Length > 0)
                    {
                        Tier4.IsChecked = true;
                        CustomMem.Text = v.Mem;
                        CustomUser.Text = v.Usr;
                    }
                    break;
            }
            ParamStatus.Text = "已读取当前配置；直接点「完成配置」即可保留原 Key 与模型。";
            ParamStatus.Foreground = Brush("#2E7D32");
        }

        private void PrepareLocationPage()
        {
            _prepLoc = true;
            try
            {
            var existing = File.Exists(Path.Combine(HermesCtl.HermesHome, "bin", "hermes.exe"));
            // 程序目录：安装器默认 Program Files\HerMemory；程序本体跑修复安装时就是自己所在的目录
            if (string.IsNullOrWhiteSpace(LocBox.Text))
                LocBox.Text = AppPaths.IsSetup ? AppPaths.DefaultAppDir : AppPaths.ExeDir;
            if (string.IsNullOrWhiteSpace(DataBox.Text)) DataBox.Text = HermesCtl.HermesHome;
            if (string.IsNullOrWhiteSpace(VaultBox.Text)) VaultBox.Text = AppPaths.VaultDir;
            // 开机自启按用户裁决**默认勾选**（2026-10-22）：不勾就是不要，勾上则安装时写入登录启动项。
            // 旧实现"已有安装就回显现状"，结果是升级用户看到的是空的（0.1.0 没写过 Run 项），
            // 一路下一步之后托盘不再随登录启动。
            ChkAutoStart.IsChecked = true;
            // 同理：「浏览器与电脑操作」反映上游记下的 declined 记录。
            // 全新安装默认勾上；已有安装则按用户当初的选择回显。
            ChkHeavyTools.IsChecked = !HermesCtl.HeavyToolsDeclined;

            _locLocked = existing;
            if (existing)
            {
                LocBox.IsEnabled = DataBox.IsEnabled = VaultBox.IsEnabled = false;
                BtnLocBrowse.IsEnabled = BtnDataBrowse.IsEnabled = BtnVaultBrowse.IsEnabled = false;
                BtnLocStart.Content = "继续安装";
                LocStatus.Text = "检测到已有安装，位置不可更改。如需更换位置，请先卸载再重新安装。";
                LocStatus.Foreground = Brush("#EF6C00");
                BtnLocStart.IsEnabled = true;
            }
            else
            {
                LocBox.IsEnabled = DataBox.IsEnabled = VaultBox.IsEnabled = true;
                BtnLocBrowse.IsEnabled = BtnDataBrowse.IsEnabled = BtnVaultBrowse.IsEnabled = true;
                BtnLocStart.Content = "开始安装";
                UpdateLocStatus();
            }
            }
            finally { _prepLoc = false; }
        }

        private void LocBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            if (_prepLoc) return;
            UpdateLocStatus();
        }

        private void UpdateLocStatus()
        {
            // 两个目录的可能同时不合法——按「谁先挡住安装」的顺序报，避免用户改好一个又撞上另一个
            var (okA, msgA) = ValidateAppDir(LocBox.Text);
            if (!okA)
            {
                LocStatus.Text = "程序位置：" + msgA;
                LocStatus.Foreground = Brush("#C62828");
                BtnLocStart.IsEnabled = false;
                return;
            }
            var (okD, msgD) = ValidateInstallDir(DataBox.Text);
            if (!okD)
            {
                LocStatus.Text = "数据位置：" + msgD;
                LocStatus.Foreground = Brush("#C62828");
                BtnLocStart.IsEnabled = false;
                return;
            }
            var (okV, msgV) = ValidateVaultDir(VaultBox.Text, LocBox.Text, DataBox.Text);
            if (!okV)
            {
                LocStatus.Text = "AI记忆位置：" + msgV;
                LocStatus.Foreground = Brush("#C62828");
                BtnLocStart.IsEnabled = false;
                return;
            }
            LocStatus.Text = "位置可用。安装约需 3.5-4.5 GB（不勾选浏览器能力约 2-2.5 GB）。";
            LocStatus.Foreground = Brush("#2E7D32");
            BtnLocStart.IsEnabled = true;
        }

        // 位置页的前一页现在是欢迎页（参数页已移到安装之后）
        private void BtnLocBack_Click(object sender, RoutedEventArgs e) => ShowPage("PageWelcome");

        private void BtnLocBrowse_Click(object sender, RoutedEventArgs e) => BrowseInto(LocBox, "选择程序安装位置");

        private void BtnDataBrowse_Click(object sender, RoutedEventArgs e) => BrowseInto(DataBox, "选择数据存储位置");

        /// <summary>记忆库目录选择：不追加 HerMemory 子目录 —— 记忆库本身就是容器，
        /// 用户完全可以把已有文档文件夹指过来（我们只在它下面建 HerMemory\）。</summary>
        private void BtnVaultBrowse_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                using var dlg = new System.Windows.Forms.FolderBrowserDialog
                {
                    Description = "选择记忆库位置",
                    UseDescriptionForTitle = true,
                    ShowNewFolderButton = true,
                };
                var cur = (VaultBox.Text ?? "").Trim();
                if (cur.Length > 0 && Directory.Exists(cur)) dlg.SelectedPath = cur;
                if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                    VaultBox.Text = dlg.SelectedPath.TrimEnd('\\');
            }
            catch { }
        }

        /// <summary>记忆库位置的校验。与程序目录的差别：**允许非空目录**（复用已有文档夹是合理用法），
        /// 但不允许与程序目录、运行时目录互相嵌套——那会把记忆混进内核目录，卸载时一起没了。</summary>
        private static (bool ok, string msg) ValidateVaultDir(string? raw, string? appDir, string? dataDir)
        {
            var p = (raw ?? "").Trim().Trim('"');
            if (p.Length == 0) return (false, "请填写 AI记忆位置。");
            try
            {
                if (!Path.IsPathRooted(p)) return (false, "请使用绝对路径，例如 D:\\HerMemory记忆库。");
                p = Path.GetFullPath(p);
            }
            catch { return (false, "路径格式无效。"); }

            if (p.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return (false, "路径含非法字符。");
            if (p.StartsWith(@"\\", StringComparison.Ordinal)) return (false, "不支持网络路径。");

            var root = Path.GetPathRoot(p) ?? "";
            if (root.Length == 0) return (false, "路径格式无效。");
            if (string.Equals(p.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                return (false, "请不要直接使用磁盘根目录，改用其下的子目录。");
            if (p.Length > 60) return (false, $"路径过长（{p.Length} 字符），请缩短到 60 字符以内。");

            try
            {
                var di = new DriveInfo(root);
                if (di.DriveType != DriveType.Fixed)
                    return (false, "仅支持本地固定磁盘（记忆库要长期存在，移动盘与网络盘在盘符变动后全部失效）。");
                if (di.AvailableFreeSpace < 512L * 1024 * 1024)
                    return (false, "该磁盘剩余空间不足 512 MB。");
            }
            catch { return (false, "无法访问该位置所在磁盘。"); }

            static bool Overlaps(string a, string b) =>
                a.Length > 0 && b.Length > 0 &&
                (a.Equals(b, StringComparison.OrdinalIgnoreCase)
                 || a.StartsWith(b + "\\", StringComparison.OrdinalIgnoreCase)
                 || b.StartsWith(a + "\\", StringComparison.OrdinalIgnoreCase));

            var app = (appDir ?? "").Trim().TrimEnd('\\');
            var data = (dataDir ?? "").Trim().TrimEnd('\\');
            try { if (app.Length > 0) app = Path.GetFullPath(app).TrimEnd('\\'); } catch { }
            try { if (data.Length > 0) data = Path.GetFullPath(data).TrimEnd('\\'); } catch { }
            var here = p.TrimEnd('\\');
            if (Overlaps(here, app)) return (false, "不能与程序安装位置重叠。");
            if (Overlaps(here, data)) return (false, "不能与数据存储位置重叠。");
            return (true, "位置可用。");
        }

        /// <summary>目录选择器：选中后自动在其下建 HerMemory 子目录（末级已叫 HerMemory 就不套层），
        /// 避免用户直接把整个 D:\ 或 D:\我的资料 选成安装目录。</summary>
        private void BrowseInto(System.Windows.Controls.TextBox box, string title)
        {
            try
            {
                using var dlg = new System.Windows.Forms.FolderBrowserDialog
                {
                    Description = title,
                    UseDescriptionForTitle = true,
                    ShowNewFolderButton = true,
                };
                var cur = (box.Text ?? "").Trim();
                if (cur.Length > 0 && Directory.Exists(cur)) dlg.SelectedPath = cur;
                if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                {
                    var picked = dlg.SelectedPath.TrimEnd('\\');
                    var leaf = Path.GetFileName(picked);
                    box.Text = string.Equals(leaf, "HerMemory", StringComparison.OrdinalIgnoreCase)
                        ? picked
                        : Path.Combine(picked, "HerMemory");
                }
            }
            catch (Exception ex) { ReportUiError("选择目录", ex); }
        }

        private void BtnLocStart_Click(object sender, RoutedEventArgs e)
        {
            // 写程序目录（默认 Program Files）与 HKLM 卸载项都需要管理员令牌。
            // 正常路径在预检页已提权；这里是「用户当时拒绝了 UAC」的补救——不拦就会装出一个
            // 没有程序文件、没有快捷方式、没有卸载项的半成品（完成页现在会如实报错，但事前拦住更好）。
            if (AppPaths.IsSetup && !IsElevated())
            {
                if (TryRelaunchElevated()) return;
                LocStatus.Text = "安装需要管理员权限：程序文件要写入 " + (LocBox.Text ?? "").Trim()
                    + "，卸载项要写入注册表。请右键以管理员身份运行安装包。";
                LocStatus.Foreground = Brush("#C62828");
                return;
            }

            // 已有安装（位置只读）：不重跑校验。修复安装时程序目录里可能没有 HerMemory.exe
            // （被杀毒/误删/升级中断），而 ValidateAppDir 的"非空目录"规则会把它判成非法，
            // 导致"继续安装"永远点不动——2026-10-23 实测。
            if (!_locLocked)
            {
                var (okA, msgA) = ValidateAppDir(LocBox.Text);
                if (!okA)
                {
                    LocStatus.Text = "程序位置：" + msgA;
                    LocStatus.Foreground = Brush("#C62828");
                    return;
                }
                var (okD, msgD) = ValidateInstallDir(DataBox.Text);
                if (!okD)
                {
                    LocStatus.Text = "数据位置：" + msgD;
                    LocStatus.Foreground = Brush("#C62828");
                    return;
                }
                var (okV, msgV) = ValidateVaultDir(VaultBox.Text, LocBox.Text, DataBox.Text);
                if (!okV)
                {
                    LocStatus.Text = "AI记忆位置：" + msgV;
                    LocStatus.Foreground = Brush("#C62828");
                    return;
                }
            }

            _pendAppDir = Path.GetFullPath(LocBox.Text.Trim().Trim('"')).TrimEnd('\\');
            _pendVaultDir = Path.GetFullPath(VaultBox.Text.Trim().Trim('"')).TrimEnd('\\');
            _pendAutoStart = ChkAutoStart.IsChecked == true;
            _pendHeavyTools = ChkHeavyTools.IsChecked == true;
            _autoStartChosen = true;   // 用户确实做过这项选择（微信绑定页的补装据此决定是否沿用）

            var dataDir = Path.GetFullPath(DataBox.Text.Trim().Trim('"')).TrimEnd('\\');
            if (!string.Equals(dataDir, HermesCtl.HermesHome.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                // 只设**进程级**环境变量：本会话后续的启动/配置/二维码调用与所有子进程随之一致。
                // 持久化（写 User 环境变量）由上游安装器完成，此处不重复、也不提前写——
                // 安装失败时不该把一个未真正生效的路径留在用户环境里。
                Environment.SetEnvironmentVariable("HERMES_HOME", dataDir);
            }
            // 阶段 1（安装）：只装内核与文件。记忆档位与 AI 配置等用户在下一页填完再补。
            StartInstall(1);
        }

        /// <summary>程序安装位置的校验。与数据目录的差别只有一条：**允许**（也默认）Program Files——
        /// 那里只放几十 MB 的 exe，日常不写入，受 UAC 保护正是我们想要的；
        /// 但等于 Windows / Program Files / ProgramData 本身则拒绝，否则会污染整个系统目录树。</summary>
        private static (bool ok, string msg) ValidateAppDir(string? raw)
        {
            var p = (raw ?? "").Trim().Trim('"');
            if (p.Length == 0) return (false, "请填写程序安装位置。");
            try
            {
                if (!Path.IsPathRooted(p)) return (false, "请使用绝对路径，例如 C:\\Program Files\\HerMemory。");
                p = Path.GetFullPath(p);
            }
            catch { return (false, "路径格式无效。"); }

            if (p.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return (false, "路径含非法字符。");
            if (p.StartsWith(@"\\", StringComparison.Ordinal)) return (false, "不支持网络路径。");

            var root = Path.GetPathRoot(p) ?? "";
            if (root.Length == 0) return (false, "路径格式无效。");
            if (string.Equals(p.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                return (false, "请不要直接使用磁盘根目录，改用其下的子目录。");

            try
            {
                var di = new DriveInfo(root);
                if (di.DriveType != DriveType.Fixed)
                    return (false, "仅支持本地固定磁盘（可移动磁盘、网络盘、光驱在盘符变动后全部失效）。");
                if (di.AvailableFreeSpace < 1L * 1024 * 1024 * 1024)
                    return (false, "该磁盘剩余空间不足 1 GB。");
            }
            catch { return (false, "无法访问该位置所在磁盘。"); }

            if (p.Length > 60)
                return (false, $"路径过长（{p.Length} 字符）。请缩短到 60 字符以内。");

            // 只拒绝「等于」这些目录；其下的子目录（如 Program Files\HerMemory）是允许的
            foreach (var bad in new[]
                     {
                         Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                         Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                     })
            {
                if (string.IsNullOrEmpty(bad)) continue;
                if (p.TrimEnd('\\').Equals(bad.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    return (false, "请选择其下的子目录，不要直接使用该目录本身。");
            }

            try
            {
                if (File.Exists(p)) return (false, "该位置已存在同名文件。");
            }
            catch { }

            // 非空目录：除非它本来就是一处 HerMemory 安装，否则拒绝——避免把 exe 写进用户的资料目录
            try
            {
                if (Directory.Exists(p)
                    && !File.Exists(Path.Combine(p, "HerMemory.exe"))
                    && Directory.EnumerateFileSystemEntries(p).Any())
                    return (false, "该目录非空。请选择空目录，或在其下新建一个目录。");
            }
            catch { return (false, "无法读取该目录。"); }

            return (true, "位置可用。");
        }

        /// <summary>安装位置校验。每一项都给出可读原因——用户需要知道"为什么不行"，而不只是"不行"。
        /// 拒绝清单的取舍依据：日常态**不提权**运行，而 state.db / sessions / logs / config 都要写进该目录，
        /// 所以系统目录不是"权限不够"，而是"装了也跑不起来"。</summary>
        private static (bool ok, string msg) ValidateInstallDir(string? raw)
        {
            var p = (raw ?? "").Trim().Trim('"');
            if (p.Length == 0) return (false, "请填写安装位置。");
            try
            {
                if (!Path.IsPathRooted(p)) return (false, "请使用绝对路径，例如 D:\\HerMemory。");
                p = Path.GetFullPath(p);
            }
            catch { return (false, "路径格式无效。"); }

            if (p.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return (false, "路径含非法字符。");
            if (p.StartsWith(@"\\", StringComparison.Ordinal)) return (false, "不支持网络路径。");

            var root = Path.GetPathRoot(p) ?? "";
            if (root.Length == 0) return (false, "路径格式无效。");
            if (string.Equals(p.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                return (false, "请不要直接使用磁盘根目录，改用其下的子目录。");

            try
            {
                var di = new DriveInfo(root);
                if (di.DriveType != DriveType.Fixed)
                    return (false, "仅支持本地固定磁盘（可移动磁盘、网络盘、光驱在盘符变动后全部失效）。");
                const long need = 3L * 1024 * 1024 * 1024;
                if (di.AvailableFreeSpace < need)
                    return (false, $"该磁盘剩余空间不足：需 3 GB，当前 {di.AvailableFreeSpace / 1024.0 / 1024 / 1024:F1} GB。");
            }
            catch { return (false, "无法访问该位置所在磁盘。"); }

            // 长度：hermes-agent\node_modules 本身层级很深，根路径过长会撞 260 字符上限
            if (p.Length > 60)
                return (false, $"路径过长（{p.Length} 字符）。请缩短到 60 字符以内，例如 D:\\HerMemory。");

            foreach (var bad in new[]
                     {
                         Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                         Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                     })
            {
                if (string.IsNullOrEmpty(bad)) continue;
                if (p.Equals(bad, StringComparison.OrdinalIgnoreCase)
                    || p.StartsWith(bad.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                    return (false, "不要安装在系统目录下（Windows / Program Files / ProgramData）。");
            }

            // OneDrive：会把数 GB 的 venv 与依赖交给同步客户端
            foreach (var key in new[] { "OneDrive", "OneDriveCommercial", "OneDriveConsumer" })
            {
                var od = Environment.GetEnvironmentVariable(key);
                if (string.IsNullOrEmpty(od)) continue;
                if (p.StartsWith(od.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                    return (false, "不要安装在 OneDrive 同步目录下。");
            }

            // 非空目录：除非它本来就是一处 hermes 安装，否则拒绝——避免写进用户自己的资料目录
            try
            {
                if (Directory.Exists(p))
                {
                    bool looksLikeInstall =
                        File.Exists(Path.Combine(p, "bin", "hermes.exe")) ||
                        File.Exists(Path.Combine(p, ".hermemory-install-state")) ||
                        File.Exists(Path.Combine(p, "hermemory-install.state")) ||
                        Directory.Exists(Path.Combine(p, "hermes-agent"));
                    if (!looksLikeInstall && Directory.EnumerateFileSystemEntries(p).Any())
                        return (false, "该目录非空。请选择空目录，或在其下新建一个目录。");
                }
            }
            catch { return (false, "无法读取该目录。"); }

            return (true, "位置可用。");
        }

        /// <summary>档位单选切换：仅「自定义」时启用两个自由输入框。解析期 Tier1 默认选中会先于输入框创建触发，需判空。</summary>
        private void Tier_Checked(object sender, RoutedEventArgs e)
        {
            if (CustomMem == null || CustomUser == null) return;
            var on = Tier4 != null && Tier4.IsChecked == true;
            CustomMem.IsEnabled = on;
            CustomUser.IsEnabled = on;
            if (on) CustomMem.Focus();
        }

        /// <summary>URL 检测：与「获取模型列表」完全同通道（curl GET {url}/models，先直连、失败走代理兜底，填了 Key 则带认证）。</summary>
        private async void BtnCheckUrl_Click(object sender, RoutedEventArgs e)
        {
            var url = CleanAscii(UrlBox.Text).TrimEnd('/');
            if (url.Length == 0)
            {
                ParamStatus.Text = "请先填写 Base URL。";
                ParamStatus.Foreground = Brush("#C62828");
                return;
            }
            var key = CleanAscii(KeyBox.Text);
            BtnCheckUrl.IsEnabled = false;
            ParamStatus.Text = "正在检测地址……";
            ParamStatus.Foreground = Brush("#78909C");
            try
            {
                var (level, msg) = await Task.Run(() => ProbeUrl(url, key));
                ParamStatus.Text = msg;
                ParamStatus.Foreground = Brush(level == 2 ? "#2E7D32" : level == 1 ? "#EF6C00" : "#C62828");
            }
            catch (Exception ex)
            {
                ParamStatus.Text = "检测失败：" + ex.Message;
                ParamStatus.Foreground = Brush("#C62828");
            }
            finally { BtnCheckUrl.IsEnabled = true; }
        }

        /// <summary>探活 {url}/models：任何 HTTP 应答即可达（level 2 绿 / 1 橙 / 0 红）；curl 000 时按退出码给出失败原因。</summary>
        /// <summary>统一的 curl 调用（探活与拉模型共用）。返回 (http_code, 退出码)，应答体落在 outFile。
        /// **超时必须杀进程**：否则留下孤儿 curl 并让它一直占着 outFile——紧接着读该文件会抛
        /// 「文件被占用」，而调用方是 async void 事件处理器，异常无人接管 = 整个程序崩掉。</summary>
        private static (string code, int exit) CurlToFile(string url, string extra, string outFile, string key, int maxTimeSec, int waitMs)
        {
            try
            {
                var auth = key.Length > 0 ? $" -H \"Authorization: Bearer {key}\"" : "";
                var psi = new ProcessStartInfo
                {
                    FileName = "curl.exe",
                    Arguments = $"-sL {extra} --max-time {maxTimeSec} -o \"{outFile}\" -w \"%{{http_code}}\" \"{url}/models\"{auth}",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = true,
                    CreateNoWindow = true,
                };
                using var p = Process.Start(psi)!;
                try { p.StandardInput.Close(); } catch { }
                var so = p.StandardOutput.ReadToEndAsync();
                var se = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(waitMs))
                {
                    try { p.Kill(true); } catch { }
                    try { Task.WaitAll(new Task[] { so, se }, 2000); } catch { }
                    return ("000", 28);   // 28 = curl 的连接超时码，走同一条"超时"文案
                }
                try { Task.WaitAll(new Task[] { so, se }, 3000); } catch { }
                var code = so.IsCompletedSuccessfully ? (so.Result ?? "").Trim() : "";
                return (code, p.ExitCode);
            }
            catch { return ("", -1); }
        }

        /// <summary>探活 {url}/models：任何 HTTP 应答即可达（level 2 绿 / 1 橙 / 0 红）；curl 000 时按退出码给出失败原因。</summary>
        private static (int level, string msg) ProbeUrl(string url, string key)
        {
            var tmp = Path.Combine(Path.GetTempPath(), $"hm-probe-{Guid.NewGuid():N}.json");
            try
            {
                // 直连优先（绕过代理环境变量）；不通再回退系统代理
                var (code, exit) = CurlToFile(url, "--noproxy \"*\"", tmp, key, 10, 20000);
                if (code == "000" || code.Length == 0) (code, exit) = CurlToFile(url, "", tmp, key, 10, 20000);
                if (code.Length > 0 && code != "000")
                {
                    if (code == "200") return (2, "地址有效（HTTP 200）。");
                    if (code == "401" || code == "403") return (1, $"地址可达（HTTP {code}），认证未通过，请检查 Key。");
                    return (2, $"地址可达（HTTP {code}）。");
                }
                return (0, exit switch
                {
                    6 => "无法连接：域名解析失败。",
                    7 => "无法连接：服务器拒绝连接。",
                    28 => "无法连接：连接超时。",
                    35 => "无法连接：TLS 握手失败。",
                    _ => $"无法连接：网络错误（代码 {exit}）。",
                });
            }
            finally { try { File.Delete(tmp); } catch { } }
        }

        // ================= 页 3：安装 =================
        private static readonly Dictionary<string, int> ProgressMap = new()
        {
            ["precheck"] = 5, ["upstream"] = 45, ["files"] = 55, ["memory-tier"] = 62,
            ["config-ai"] = 78, ["wechat"] = 82, ["gateway"] = 92, ["done"] = 100
        };

        private readonly List<string> _installTail = new();   // 安装输出环形尾部（≤400 行，失败红字取材）
        private string? _mirrorInfo;                          // ##HM-MIRROR## 标记：本次安装链路模式（失败红字头部展示，远程定位用）
        private CancellationTokenSource? _installCts;         // 安装整体超时 + 「中止安装」共用
        private bool _installAborted;                          // 用户主动中止（超时与中止要分开报）
        private Process? _installProc;                         // 安装子进程（退出保护 / 中止时杀）

        /// <summary>安装超时分成两条线：**停滞**与**硬上限**。
        /// 起因：整条链固定 30 分钟是错的——家里网速装 chromium（172 MB）+ Python 依赖，
        /// 30 分钟只够走到 96%，进度条明明还在动却被判超时（同学装机实测）。
        /// 现在只认"多久没有输出"：install.ps1 的进度行每秒都在刷，只要还在下载就一直等下去；
        /// 真正挂死（交互点、DNS 卡住）会在 10 分钟内没有任何输出，那时才判死。
        /// 硬上限 120 分钟只是防止进程半死不活地占着界面。</summary>
        private static readonly TimeSpan InstallHardLimit = TimeSpan.FromMinutes(120);
        private static readonly TimeSpan InstallIdleLimit = TimeSpan.FromMinutes(10);
        private DateTime _lastInstallOutput = DateTime.UtcNow;
        private string? _installTimeoutReason;

        /// <summary>清理 %TEMP% 里遗留的安装答案文件。答案文件含**明文 API Key**，失败时被刻意保留
        /// 以支持续装，于是反复重试会在临时目录里累积多份明文密钥；只保留当前这一份。</summary>
        public static void PurgeStaleAnswerFiles(string? keep = null)
        {
            try
            {
                foreach (var f in Directory.GetFiles(Path.GetTempPath(), "hermemory-answers-*.json"))
                {
                    if (keep != null && string.Equals(f, keep, StringComparison.OrdinalIgnoreCase)) continue;
                    try { File.Delete(f); } catch { }
                }
            }
            catch { }
        }

        /// <summary>清理上次「一键导出」被强杀时留下的 staging（%TEMP%\hermemory-export-*-stage）。
        /// 只删超过 1 天的目录：正常导出结束会自己删；留一天是为了不误伤另一个仍在跑的导出实例。</summary>
        public static void PurgeStaleExportStaging()
        {
            try
            {
                foreach (var d in Directory.GetDirectories(Path.GetTempPath(), "hermemory-export-*-stage"))
                {
                    try
                    {
                        if (Directory.GetLastWriteTimeUtc(d) < DateTime.UtcNow.AddDays(-1))
                            Directory.Delete(d, true);
                    }
                    catch { }
                }
            }
            catch { }
        }

        /// <summary>中止安装：取消整体超时令牌，等 WaitForExitAsync 那侧杀子进程并走统一失败路径。</summary>
        private void BtnInstallAbort_Click(object sender, RoutedEventArgs e)
        {
            _installAborted = true;
            BtnInstallAbort.IsEnabled = false;
            BtnInstallAbort.Content = "正在中止……";
            try { _installCts?.Cancel(); } catch { }
            // CancellationToken 注册回调是主杀进程路径；这里再补一次，覆盖极端时序。
            try { if (_installProc != null && !_installProc.HasExited) _installProc.Kill(true); } catch { }
        }

        /// <summary>跑一次 install.ps1。分两个阶段（2026-09-15 用户定的安装顺序）：
        ///   stage 1 = 安装：内核与文件。答案文件里**不带** AI 参数，脚本据此跳过配置段。
        ///   stage 2 = 配置：记忆档位 / AI / 微信 / gateway。答案文件带齐 AI 参数，
        ///             脚本靠 hermemory-install.state 断点续装，只做这几段。
        /// 参数从 _pend* 字段取（阶段 1 时它们还没填，所以不能作为入参传）。</summary>
        private void StartInstall(int stage)
        {
            ShowPage("PageInstall");
            InstallBar.Value = 2;
            InstallTitle.Text = stage == 1 ? "正在安装 HerMemory……" : "正在完成配置……";
            InstallDetail.Text = "";
            InstallFail.Text = "";
            InstallFail.Visibility = Visibility.Collapsed;
            lock (_installTail) _installTail.Clear();
            _mirrorInfo = null;
            _installAborted = false;
            BtnInstallAbort.Content = stage == 1 ? "中止安装" : "中止配置";
            BtnInstallAbort.IsEnabled = true;
            BtnInstallAbort.Visibility = Visibility.Visible;
            _installStage = stage;
            try { _installCts?.Dispose(); } catch { }
            _installCts = new CancellationTokenSource();
            var installCt = _installCts.Token;
            _lastInstallOutput = DateTime.UtcNow;
            _installTimeoutReason = null;
            // 看门狗：不再按总时长杀，只按"有没有新输出"杀。
            _ = Task.Run(async () =>
            {
                var started = DateTime.UtcNow;
                while (!installCt.IsCancellationRequested)
                {
                    try { await Task.Delay(5000, installCt); } catch { return; }
                    var idle = DateTime.UtcNow - _lastInstallOutput;
                    if (idle > InstallIdleLimit)
                    {
                        _installTimeoutReason = $"安装停滞（超过 {InstallIdleLimit.TotalMinutes:0} 分钟没有任何输出）已终止。"
                            + Environment.NewLine + "多半是网络断了或某个源连不上；换个网络环境后点「重新安装」会接着装。";
                        try { _installCts!.Cancel(); } catch { }
                        return;
                    }
                    if (DateTime.UtcNow - started > InstallHardLimit)
                    {
                        _installTimeoutReason = $"安装超时（超过 {InstallHardLimit.TotalMinutes:0} 分钟）已终止。";
                        try { _installCts!.Cancel(); } catch { }
                        return;
                    }
                }
            });
            StartTips();

            void Record(string? l)
            {
                if (string.IsNullOrWhiteSpace(l)) return;
                lock (_installTail) { _installTail.Add(l); if (_installTail.Count > 400) _installTail.RemoveAt(0); }
                Dispatcher.Invoke(() => InstallDetail.Text = l);
            }

            Task.Run(async () =>
            {
                try
                {
                    // 1. 答案文件（key 明文短暂落盘，成功后即删）
                    // 先清掉上一次失败留下的残留（含明文 key），避免反复重试在 %TEMP% 里堆积
                    PurgeStaleAnswerFiles();
                    _answersPath = Path.Combine(Path.GetTempPath(), $"hermemory-answers-{Guid.NewGuid():N}.json");
                    // 分阶段契约（见 install.ps1 开头）：AI 四项要么全给（配置阶段）、要么全不给（安装阶段）
                    var answers = new Dictionary<string, string>
                    {
                        // install.ps1 第 11 段据此决定要不要注册 gateway 开机自启。
                        // **必须在这里传**：不传的话 install.ps1 读不到 autoStart 就按默认"开"处理，
                        // 用户在位置页取消勾选会毫无作用。
                        ["autoStart"] = _pendAutoStart ? "1" : "0",
                        // v0.22 双形态：浏览器与电脑操作要不要装。**只在安装阶段有意义**
                        // （内核安装时才决定装不装 agent-browser/chromium 与 cua-driver），
                        // 但是两阶段都传：配置阶段据此核对 declined 记录，修复安装改勾选也能生效。
                        ["heavyTools"] = _pendHeavyTools ? "1" : "0",
                    };
                    if (stage == 2)
                    {
                        answers["memoryTier"] = _pendTier;
                        answers["baseUrl"] = _pendUrl;
                        answers["apiKey"] = _pendKey;
                        answers["model"] = _pendModel;
                        if (_pendTier == "custom")
                        {
                            answers["customMem"] = _pendMem.ToString();
                            answers["customUser"] = _pendUser.ToString();
                        }
                    }
                    var payload = JsonSerializer.Serialize(answers);
                    await File.WriteAllTextAsync(_answersPath, payload, new UTF8Encoding(false));

                    // 升级前先停旧网关：schtasks 删任务**不会杀进程**，旧进程会继续用旧 venv 跑，
                    // 与新网关抢同一份数据库/微信通道。停完记下原状态，装完再拉起来。
                    if (stage == 1 && HermesCtl.Installed)
                    {
                        Dispatcher.Invoke(() => InstallDetail.Text = "正在停止旧网关……");
                        try
                        {
                            _gwWasRunning = await Task.Run(() => HermesCtl.State() == "running");
                            if (_gwWasRunning) await Task.Run(() => HermesCtl.GatewayCommand("stop", 120));
                        }
                        catch { }
                    }

                    // 安装源自检：install.ps1 与随包素材（scripts/memory/docs）必须齐。
                    // 缺了就别启动安装——半路 Die 会把界面停在"发行包不完整"，用户不知道该做什么。
                    if (!SourceLooksComplete())
                    {
                        var pd = PayloadDir;
                        if (ExtractPayload(pd) && Directory.Exists(pd)) _repoRoot = pd;
                    }
                    if (!SourceLooksComplete())
                    {
                        Dispatcher.Invoke(() =>
                        {
                            StopTips();
                            InstallTitle.Text = stage == 1 ? "安装未成功" : "配置未成功";
                            InstallFail.Text = "安装源不完整：找不到 " + (_repoRoot ?? "(未知)") +
                                "\\install.ps1 或 scripts\\upstream-install.ps1。" + Environment.NewLine +
                                "请重新下载 Setup.exe 后重试。";
                            InstallFail.Visibility = Visibility.Visible;
                            AddRetryButton();
                        });
                        return;
                    }

                    // 2. 静默安装
                    // RedirectStandardInput：CreateNoWindow 下子进程会拿到一个"无窗口但真实存在"的控制台，
                    // 其 stdin 是有效输入缓冲区——上游任何 input() 都会永久阻塞等待敲不进来的按键
                    //（2026-09-10 实录：gateway install 死锁，进程树里可见 powershell 的 conhost）。
                    // 重定向后在下面立即关闭写端 → 子进程读到 EOF → prompt 走其默认值，不再挂死。
                    var psi = new ProcessStartInfo
                    {
                        FileName = "powershell.exe",
                        Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{Path.Combine(_repoRoot!, "install.ps1")}\" -AnswersFile \"{_answersPath}\" -VaultDir \"{(_pendVaultDir ?? AppPaths.VaultDir)}\" -SrcDir \"{_repoRoot}\"",
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        RedirectStandardInput = true,
                        CreateNoWindow = true,
                        // 不设 StandardOutputEncoding：手工字节级读取 + 逐行自适应解码（见下）
                    };
                    // 显式把安装位置传给子进程（而不是只依赖进程环境继承）：
                    // install.ps1 读 $env:HERMES_HOME 得到 $HermesHome，再显式传给上游安装器，
                    // 上游据此落位**并持久化** User 环境变量。三处必须同一个值。
                    psi.EnvironmentVariables["HERMES_HOME"] = HermesHome;

                    // 自适应解码：install.ps1 默认 GBK（chcp 936 自愈），上游脚本中途把会话切成 UTF-8（其 L101），
                    // 归位调用在重定向下不可靠（实测）——流内编码会中途切换，任何单一编码解码必乱一段（VM 两轮实测踩中）。
                    // 按行字节解码：严格 UTF-8 优先，解码失败退 GBK——GBK 中文序列几乎必然非法 UTF-8，UTF-8 中文必然合法，ASCII 两者共通。
                    var utf8Strict = new UTF8Encoding(false, true);
                    var gbk = Encoding.GetEncoding(936);
                    string Decode(byte[] arr)
                    {
                        try { return utf8Strict.GetString(arr); }
                        catch { return gbk.GetString(arr); }
                    }

                    int exit;
                    using (var p = Process.Start(psi)!)
                    {
                        _installProc = p;
                        // 立即关闭 stdin 写端：子进程侧立刻 EOF，任何 prompt 都不会阻塞（配合上面的重定向）
                        try { p.StandardInput.Close(); } catch { }
                        void HandleLine(string raw)
                        {
                            _lastInstallOutput = DateTime.UtcNow;   // 任何一行（含进度行）都算"还活着"
                            var line = raw.EndsWith("\r") ? raw[..^1] : raw;
                            if (line.StartsWith("##HM-MIRROR## "))
                            {
                                _mirrorInfo = line["##HM-MIRROR## ".Length..].Trim();
                                lock (_installTail) { _installTail.Add(line); if (_installTail.Count > 400) _installTail.RemoveAt(0); }
                                return;
                            }
                            if (line.StartsWith("##HM-PROGRESS## "))
                            {
                                var step = line["##HM-PROGRESS## ".Length..].Trim();
                                if (ProgressMap.TryGetValue(step, out var pct))
                                    Dispatcher.Invoke(() => InstallBar.Value = pct);
                                lock (_installTail) { _installTail.Add(line); if (_installTail.Count > 400) _installTail.RemoveAt(0); }
                            }
                            else Record(line);
                        }
                        void Pump(Stream stream)
                        {
                            using var bs = new BufferedStream(stream, 4096);
                            var buf = new List<byte>(512);
                            var one = new byte[1];
                            int n;
                            while ((n = bs.Read(one, 0, 1)) > 0)
                            {
                                if (one[0] == (byte)'\n') { HandleLine(Decode(buf.ToArray())); buf.Clear(); }
                                else buf.Add(one[0]);
                            }
                            if (buf.Count > 0) HandleLine(Decode(buf.ToArray()));
                        }
                        var outTask = Task.Run(() => Pump(p.StandardOutput.BaseStream));
                        var errTask = Task.Run(() => Pump(p.StandardError.BaseStream));
                        // 取消必须先杀进程，再等待管道结束。旧顺序先 await stdout EOF，
                        // 子进程卡住时永远到不了 WaitForExitAsync，30 分钟超时与「中止」全部失效。
                        using var killOnCancel = installCt.Register(() =>
                        {
                            try { if (!p.HasExited) p.Kill(true); } catch { }
                        });
                        try
                        {
                            await p.WaitForExitAsync(installCt);
                            exit = p.ExitCode;
                        }
                        catch (OperationCanceledException)
                        {
                            try { if (!p.HasExited) p.Kill(true); } catch { }
                            exit = _installAborted ? -3 : -2;
                        }
                        // 即使子进程树异常地保留了管道句柄，也不许回收任务反过来永久卡死。
                        try { await Task.WhenAll(outTask, errTask).WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
                    }

                    Dispatcher.Invoke(() => BtnInstallAbort.Visibility = Visibility.Collapsed);

                    if (exit != 0)
                    {
                        // 答案文件里有明文 API Key：失败/中止也要删掉，不能留在 %TEMP%。
                        // 「重新安装」用的是内存里的 _pendKey，不依赖这个文件。
                        try { if (_answersPath != null) File.Delete(_answersPath); } catch { }
                        _answersPath = null;
                        string tailText;
                        string diagText;
                        lock (_installTail)
                        {
                            var tailLines = _installTail.Where(l => !string.IsNullOrWhiteSpace(l)
                                                && !l.StartsWith("##HM-PROGRESS##") && !l.StartsWith("##HM-MIRROR##")
                                                // 下载进度行（chromium: 96.4% 166.6 MiB / 172.8 MiB）刷屏且没有诊断价值，
                                                // 失败时它们会把真正的错误挤出后 16 行。
                                                && !l.TrimStart().StartsWith("chromium:", StringComparison.Ordinal))
                                            .Select(l => l.Trim()).TakeLast(16).ToList();
                            tailText = string.Join(Environment.NewLine, tailLines);
                            diagText = DiagnoseInstallFailure(string.Join("\n", tailLines));
                        }
                        // 分阶段的文案必须整体跟着阶段走：标题/退出码说明/页脚引导三处都要一致，
                        // 否则会出现「按钮写重新配置、页脚写重新安装」这种自相矛盾（用户实拍命中过）。
                        var why = exit == -3 ? (stage == 1 ? "安装已中止。" : "配置已中止。")
                            : exit == -2 ? (_installTimeoutReason ?? (stage == 1 ? "安装超时已终止。" : "配置超时已终止。"))
                            : $"失败原因（退出码 {exit}，输出末尾 16 行）：";
                        Dispatcher.Invoke(() =>
                        {
                            InstallTitle.Text = stage == 1 ? "安装未成功" : "配置未成功";
                            InstallFail.Text = (exit != -3 && exit != -2 && diagText.Length > 0
                                    ? diagText + Environment.NewLine + Environment.NewLine : "")
                                + why
                                + (_mirrorInfo != null && exit != -3 && exit != -2 ? Environment.NewLine + "[链路] " + _mirrorInfo : "")
                                + Environment.NewLine + tailText
                                + Environment.NewLine + Environment.NewLine
                                + (stage == 1
                                    ? "已完成步骤将自动跳过；排除问题后点击「重新安装」继续。"
                                    : "已完成步骤将自动跳过；排除问题后点击「重新配置」继续。");
                            InstallFail.Visibility = Visibility.Visible;
                            AddRetryButton();
                        });
                        return;
                    }

                    // 成功：用完即删
                    try { File.Delete(_answersPath); } catch { }
                    _answersPath = null;

                    // 3. 落地程序文件与 shell 集成（快捷方式 / 卸载项 / 开机启动）。
                    //    放在安装成功**之后**：失败重试不会在 Program Files 里留下半份程序。
                    //    返回值决定完成页怎么说——写不进 Program Files 时必须如实报告，不能报成功。
                    if (stage == 1)
                    {
                        // 安装阶段收尾：落地程序文件与 shell 集成（快捷方式 / 卸载项 / 开机启动）。
                        // 放在这里而不是阶段 2——"安装"完成时程序就该在 Program Files 里了，
                        // 用户在下一页填参数时它已到位。返回值供完成页如实报错。
                        (_shellOk, _shellExtrasOk) = FinalizeShellIntegration();
                        StopTips();
                        // 已经是配置过的老用户：把现有 URL/Key/模型/档位读回来预填。
                        // 不预填的话升级会被卡在「请完整填写地址与 Key」——用户多半早就不记得 Key 了。
                        ParamPrefill? prefill = null;
                        try { if (File.Exists(Path.Combine(HermesHome, ".env"))) prefill = ReadExistingModelConfig(); } catch { }
                        if (_gwWasRunning)
                        {
                            try { await Task.Run(() => HermesCtl.GatewayCommand("start", 120)); } catch { }
                            _gwWasRunning = false;
                        }
                        Dispatcher.Invoke(() =>
                        {
                            // 安装器只负责装：API 与微信都交给程序本体里的三步骤配置向导，
                            // 装完点「完成」启动程序即可，不再在安装过程中要求扫码/填 Key。
                            var already = ApiConfigured();
                            DoneText.Text = InstallResultText()
                                + Environment.NewLine
                                + (!_shellOk
                                    ? "请先以管理员身份重新运行安装包，完成程序文件写入。"
                                    : already
                                        ? "检测到已有配置：API Key、记忆与微信绑定原样保留。点「完成」启动 HerMemory。"
                                        : "点「完成」启动 HerMemory，在那里完成三步配置：连接 AI、绑定微信、发第一句话。");
                            ShowPage("PageDone");
                            if (!AppPaths.IsSetup) App.Inst?.EnterHomeMode(this);
                        });
                        return;
                    }

                    // 4. 微信扫码
                    StopTips();
                    Dispatcher.Invoke(() => { ShowPage("PageQr"); StartQrFlow(); });
                }
                catch (Exception ex)
                {
                    Dispatcher.Invoke(() =>
                    {
                        StopTips();
                        BtnInstallAbort.Visibility = Visibility.Collapsed;
                        InstallTitle.Text = stage == 1 ? "安装出错" : "配置出错";
                        InstallFail.Text = "失败原因：" + ex;
                        InstallFail.Visibility = Visibility.Visible;
                        AddRetryButton();
                    });
                }
                finally
                {
                    _installProc = null;
                    try { _installCts?.Dispose(); } catch { }
                    _installCts = null;
                }
            });
        }

        /// <summary>安装源是否带齐随包素材。安装器依赖 scripts\upstream-install.ps1（内核）、
        /// memory\（出厂五文件）、docs\（使用文档）。</summary>
        private bool SourceLooksComplete()
        {
            var root = _repoRoot;
            if (string.IsNullOrEmpty(root)) return false;
            try
            {
                if (!File.Exists(Path.Combine(root, "install.ps1"))
                    || !File.Exists(Path.Combine(root, "scripts", "upstream-install.ps1"))
                    || !Directory.Exists(Path.Combine(root, "memory"))
                    || !Directory.Exists(Path.Combine(root, "docs"))) return false;
                // 内核包：内嵌 payload 是扁平的，开发仓库在 build\minimal\ 下（与 install.ps1 的 Get-ShippedAsset 同口径）
                return File.Exists(Path.Combine(root, "hermes-agent.bundle"))
                       || File.Exists(Path.Combine(root, "build", "minimal", "hermes-agent.bundle"));
            }
            catch { return false; }
        }

        /// <summary>安装成功后的落地动作：释放程序本体 → 建快捷方式 → 登记卸载项与开机启动。
        /// 返回 (程序本体是否落地, 外围集成是否全部成功)。二者必须分开：
        /// 程序没写进 Program Files 是“安装失败”；程序在而快捷方式/卸载项缺失只是“部分集成失败”，
        /// 完成页要用不同的话，不能一律报“程序未能写入”。</summary>
        private (bool appOk, bool extrasOk) FinalizeShellIntegration()
        {
            try
            {
                var appDir = _pendAppDir ?? AppPaths.ExeDir;
                // 旧版（0.1.x）把自定义端点写成 OPENAI_*，v0.22 会据此把请求劫持到 OpenRouter。
                // 放在安装收尾做：此时网关还没被拉起，清理后第一次启动就是干净路由。
                try { HermesCtl.MigrateLegacyOpenAiEnv(); } catch { }
                // 释放程序本体（约 70 MB）留在这个后台线程上；安装器独有，程序本体形态没这资源
                if (AppPaths.IsSetup && !ExtractAppFiles(appDir)) return (false, false);

                var appExe = Path.Combine(appDir, "HerMemory.exe");
                if (!File.Exists(appExe)) return (false, false);

                var desktopOk = false;
                var startMenuOk = false;
                // 快捷方式走 COM（IShellLinkW）。创建它的线程必须是 **STA**：Task.Run 起的是 MTA 线程，
                // 调 Apartment 模型的 shell 组件要靠隐式 STA 宿主兜底，行为不受保证。WPF 的 UI 线程正是 STA。
                Dispatcher.Invoke(() =>
                {
                    desktopOk = Shortcut.Create(AppPaths.DesktopLnk, appExe, appDir, "HerMemory");
                    startMenuOk = Shortcut.Create(AppPaths.StartMenuLnk, appExe, appDir, "HerMemory");
                });

                // 取消勾选时这一步是"删除既有项"——用户从勾选改成不勾选也要真正生效
                AutoStart.Set(_pendAutoStart, appExe);
                var autoStartOk = AutoStart.IsOn == _pendAutoStart;
                UninstallEntry.Register(appDir);
                var uninstallOk = string.Equals(
                    UninstallEntry.GetInstallLocation()?.TrimEnd('\\'),
                    appDir.TrimEnd('\\'),
                    StringComparison.OrdinalIgnoreCase);

                // 记忆库位置落注册表：程序本体、编辑器、体检、导出、卸载都从 AppPaths.VaultDir 读。
                try { if (!string.IsNullOrEmpty(_pendVaultDir)) AppPaths.SetVaultDir(_pendVaultDir); } catch { }
                return (true, desktopOk && startMenuOk && autoStartOk && uninstallOk);
            }
            catch { return (false, false); }
        }

        /// <summary>完成页的安装结果文案。程序本体、外围集成分别判定，避免把“快捷方式没写上”
        /// 说成“程序没装上”（两者要用户做的事完全不同）。</summary>
        private string InstallResultText()
        {
            var dir = _pendAppDir ?? AppPaths.DefaultAppDir;
            if (!_shellOk)
                return "程序文件未能写入 " + dir + "（缺少管理员权限）。请右键以管理员身份重新运行安装包。";
            if (!_shellExtrasOk)
                return "程序已安装到 " + dir + "，但快捷方式 / 开机启动 / 卸载项未完全写入（可能缺少管理员权限）。";
            return "程序已安装到 " + dir + "。";
        }

        private void StartTips()
        {
            var lines = new List<string>();
            try
            {
                if (_repoRoot != null)
                    lines.AddRange(File.ReadAllLines(Path.Combine(_repoRoot, "docs", "INSTALL_TIPS.md"))
                        .Select(l => l.Trim())
                        .Where(l => l.Length > 0 && !l.StartsWith("#")));
            }
            catch { }
            if (lines.Count == 0) lines.Add("安装进行中，请稍候。");
            var i = 0;
            InstallTip.Text = lines[0];
            _tipTimer?.Stop();   // 连续两次 StartTips（重试安装）时，旧 timer 必须先停，否则会叠加跳动
            _tipTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
            _tipTimer.Tick += (_, _) => { i = (i + 1) % lines.Count; InstallTip.Text = lines[i]; };
            _tipTimer.Start();
            StartDownloadMeter();
        }

        private void StopTips() { _tipTimer?.Stop(); StopDownloadMeter(); }

        // —— 下载进度（PM 的进度条只对 TTY 渲染，GUI 里看不到）——
        // 轮询 PM 的缓存目录：partials（下载中的分片）与 tools\fetch-*（已下好的归档）。
        private System.Windows.Threading.DispatcherTimer? _dlTimer;
        private long _dlBytes;
        private DateTime _dlAt;

        private int _dlIdle;

        private void StartDownloadMeter()
        {
            if (_dlTimer != null) return;
            _dlBytes = 0; _dlAt = DateTime.UtcNow; _dlIdle = 0;
            _dlTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(2),
            };
            _dlTimer.Tick += (_, _) =>
            {
                try
                {
                    var root = HermesHome;
                    long total = DirSize(Path.Combine(root, "cache", "partials"));
                    var tools = Path.Combine(root, "tools");
                    if (Directory.Exists(tools))
                        foreach (var d in Directory.GetDirectories(tools, "fetch-*"))
                            total += DirSize(d);
                    var now = DateTime.UtcNow;
                    var secs = Math.Max(0.5, (now - _dlAt).TotalSeconds);
                    var speed = Math.Max(0, (total - _dlBytes) / secs);
                    _dlBytes = total; _dlAt = now;
                    if (total <= 0) return;
                    // 下载收尾后速度会掉到 0，此时留着" · 0 KB/s"只会让人以为卡住了。
                    // 连续 5 拍（约 10 秒）没有增长就当作下完了，把这一行收起来——后面的进度
                    // 由安装日志自己说明。
                    _dlIdle = speed < 1024 ? _dlIdle + 1 : 0;
                    if (_dlIdle >= 5) { InstallDl.Visibility = Visibility.Collapsed; return; }
                    InstallDl.Visibility = Visibility.Visible;
                    InstallDl.Text = "已下载 " + (total / 1048576.0).ToString("F1") + " MB" +
                        (speed > 1048576 ? " · " + (speed / 1048576.0).ToString("F1") + " MB/s"
                         : speed >= 1024 ? " · " + (speed / 1024).ToString("F0") + " KB/s"
                                         : "");
                }
                catch { }
            };
            _dlTimer.Start();
        }

        private static long DirSize(string path)
        {
            try
            {
                if (!Directory.Exists(path)) return 0;
                long n = 0;
                foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                    try { n += new FileInfo(f).Length; } catch { }
                return n;
            }
            catch { return 0; }
        }

        private void StopDownloadMeter()
        {
            try { _dlTimer?.Stop(); } catch { }
            _dlTimer = null;
            try { InstallDl.Visibility = Visibility.Collapsed; } catch { }
        }

        private void AddRetryButton()
        {
            StopTips();

            var t = InstallTitle.Text;
            if (t != "安装未成功" && t != "安装出错" && t != "配置未成功" && t != "配置出错") return;
            // 重试按钮：回到参数页重配（样式从 App.Resources 取——Window.Resources 里是 null）
            var btn = new System.Windows.Controls.Button
            {
                Content = _installStage == 1 ? "重新安装" : "重新配置",
                Style = System.Windows.Application.Current.Resources["AccentButton"] as Style,
                Margin = new Thickness(0, 18, 0, 0),
            };
            btn.Click += (_, _) =>
            {
                ((StackPanel)InstallTitle.Parent).Children.Remove(btn);
                // 哪一阶段失败就回哪一页：安装阶段回位置页（还能改目录），配置阶段回参数页
                ShowPage(_installStage == 1 ? "PageLocation" : "PageParams");
            };
            ((StackPanel)InstallTitle.Parent).Children.Add(btn);
        }

        // ================= 页 4：微信扫码 =================
        // 不要 .Wait()：那会白白占住一个线程池线程长达 9 分钟；Task.Run 直接跑异步流即可
        //
        // CTS 必须在**派发之前**于 UI 线程同步建立并登记：否则快速连点「重新扫码」时，
        // 上一轮任务可能还没执行到 _qrCts 赋值，Cancel() 打空 → 两轮并存（两个 python 进程、
        // 两个浏览器标签）。登记在前则第二次点击必定取消第一轮的 token。
        private void StartQrFlow()
        {
            // 旧 CTS 取消后**必须 Dispose**：它内部带 9 分钟定时器，反复点「重新扫码」
            // 会让未释放的定时器累积（每个都攥着一份 WaitHandle 直到到期）。
            var prev = _qrCts;
            _qrCts = null;
            if (prev != null)
            {
                try { prev.Cancel(); } catch { }
                try { prev.Dispose(); } catch { }
            }
            var cts = new CancellationTokenSource(TimeSpan.FromMinutes(9));   // 9 分钟上限 = 上游 qr_login 内部 8 分钟 + 收尾余量
            _qrCts = cts;
            var ct = cts.Token;
            _ = Task.Run(() => WeChatFlowAsync(ct));
        }

        private async Task WeChatFlowAsync(CancellationToken ct)
        {
            // 连点竞态下本轮的 token 可能已被取消：立即退出，绝不触碰页面、也不起 python 进程
            if (ct.IsCancellationRequested) return;

            SetQr("正在检查微信接入状态……");
            if (EnvHasWeixin()) { await AfterWechatAsync(); return; }

            // Headless 二维码登录：venv python 直调发行脚本 scripts\weixin_qr_login.py（内部走上游 qr_login 并落 .env）。
            // 不再用 gateway setup——其 curses 菜单在非 TTY stdin 下直接返回取消值、完全不读管道输入
            //（上游 curses_ui._run_curses_menu isatty 守卫实证），旧答题卡自动化在结构上无法通过；install.ps1 交互路径不受影响（真 TTY 由人应答）。
            SetQr("正在启动微信接入，浏览器将打开二维码页面。");
            // 重新扫码：旧链接立刻失效，先收起，等新链接到达再显示。
            HideQrLink();
            try
            {
                // 解释器取自 PM 记录（v0.22 起环境由 pm 托管，hermes-agent\venv 已不存在），
                // 回落 v0.21 的旧布局——HermesCtl.PythonExe 一处收口，别在这里再拼路径。
                var pyExe = HermesCtl.PythonExe;
                var script = ResolveQrScript();
                if (string.IsNullOrEmpty(pyExe) || script == null)
                {
                    SetQr(string.IsNullOrEmpty(pyExe)
                        ? "微信组件未就绪。点「启动」同步环境，或重新运行安装包。"
                        : $"微信接入组件缺失（登录脚本，安装源={_repoRoot ?? "未定位"}，内嵌包解压也失败，请检查磁盘空间与权限）");
                    return;
                }
                bool urlOpened = false;
                var psi = new ProcessStartInfo
                {
                    FileName = pyExe,
                    Arguments = $"\"{script}\" \"{Path.Combine(HermesHome, "hermes-agent")}\" \"{HermesHome}\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                };
                psi.EnvironmentVariables["NO_COLOR"] = "1";
                psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
                psi.EnvironmentVariables["PYTHONUTF8"] = "1";
                // 关键：管道（非 TTY）下 Python stdout 是 4KB 块缓冲，上游打出的二维码链接
                // 会一直躺在缓冲区里直到进程退出——我们全程读不到，扫码页就永远没有链接。
                // 本机实证：加此变量后链接立即输出，不加则 30 秒内 stdout 为空。
                psi.EnvironmentVariables["PYTHONUNBUFFERED"] = "1";
                // 微信接口全在国内（weixin.qq.com），直连永远正确。装过代理软件的机器/沙盒会把
                // HTTP_PROXY 等死代理带进本进程环境（安装器的体检管不到 exe 后来新起的进程树），
                // 而上游 qr_login 的 aiohttp 是 trust_env=True——揣着死代理连微信接口必被拒，
                // 且失败路径只写 logger 就静默 return None（stdout 只剩 fail 一行，2026-09-17 实录）。
                foreach (var px in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy" })
                    psi.EnvironmentVariables[px] = null;   // 置 null = 从子进程环境移除
                psi.EnvironmentVariables["NO_PROXY"] = "*";
                using var p = Process.Start(psi)!;
                // 全量收集 stdout：一条链接都没有时，把尾部直接摆到界面上——
                // 上游/微信随时可能换 URL 形态或换失败方式，与其猜，不如让输出自己说话。
                var outLines = new List<string>();
                var readerTask = Task.Run(() =>
                {
                    try
                    {
                        while (!p.StandardOutput.EndOfStream)
                        {
                            var line = p.StandardOutput.ReadLine();
                            if (line == null) break;
                            outLines.Add(line);
                            // 脚本诊断行（##HM-QR## fail ...）：ok 行不打扰。
                            var diag = line.IndexOf("##HM-QR##", StringComparison.Ordinal);
                            if (diag >= 0)
                            {
                                var dmsg = line[(diag + 9)..].Trim();
                                if (dmsg.Length > 0 && !dmsg.StartsWith("ok", StringComparison.OrdinalIgnoreCase))
                                {
                                    _qrDiag = dmsg;
                                    SetQr("微信接入失败：" + dmsg);
                                }
                                continue;
                            }
                            // 链接行。不锚定具体域名：上游/微信随时可能换 URL 形态，
                            // 锚定 liteapp 会让"链接明明打了却匹配不上"无法自证（2026-09-17 实录）。
                            var idx = line.IndexOf("https://", StringComparison.OrdinalIgnoreCase);
                            if (idx >= 0)
                            {
                                var url = line[idx..].Trim();
                                var end = url.IndexOfAny(new[] { ' ', '\t', ')', '\x1b' });
                                if (end > 0) url = url[..end];
                                if (url.Length < 24) continue;   // 过短多为日志片段，防误报
                                ShowQrLink(url);
                                if (!urlOpened)
                                {
                                    try
                                    {
                                        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                                        urlOpened = true;
                                        SetQr("二维码已生成，请扫码确认。");
                                    }
                                    catch
                                    {
                                        SetQr("二维码已生成，浏览器未打开时可复制下方链接。");
                                    }
                                }
                            }
                        }
                    }
                    catch { }
                });
                // stderr 也收进来：上游 qr_login 的失败路径只写 logger（stderr），stdout 什么都不打——
                // 不收 stderr，"取码失败"这类真实死因就永远看不到（2026-09-17 沙盒实录）。
                var errLines = new List<string>();
                var errTask = Task.Run(() =>
                {
                    try
                    {
                        while (!p.StandardError.EndOfStream)
                        {
                            var el = p.StandardError.ReadLine();
                            if (el == null) break;
                            lock (errLines) { errLines.Add(el); }
                        }
                    }
                    catch { }
                });

                // 轮询 .env 等凭据落盘（登录脚本成功后最后一步写 WEIXIN_ACCOUNT_ID）；脚本自行退出（超时/失败）即停止等待。
                // Delay 必须吃 ct：否则点了「跳过」后旧流程仍会在下一次扫码成功时切走页面。
                while (!ct.IsCancellationRequested)
                {
                    if (EnvHasWeixin()) break;
                    if (p.HasExited) break;
                    try { await Task.Delay(2000, ct); }
                    catch (OperationCanceledException) { break; }
                }
                try { if (!p.HasExited) p.Kill(true); } catch { }
                try { await readerTask; } catch { }
                try { await errTask; } catch { }

                // 已取消（用户点跳过 / 离开本页）：到此为止，绝不触碰页面
                if (ct.IsCancellationRequested) return;

                // 一条链接都没出现：把脚本输出尾部放进灰色提示行。
                // 上游/微信换什么 URL 形态、脚本死在哪一步，截图即见，不再靠猜。
                if (_qrLink == null && (outLines.Count > 0 || errLines.Count > 0))
                {
                    lock (errLines) { outLines.AddRange(errLines); }
                    var tail = string.Join(" / ", outLines
                        .Skip(Math.Max(0, outLines.Count - 3))
                        .Select(l => l.Trim())
                        .Where(l => l.Length > 0));
                    if (tail.Length > 0)
                        SetQrHint("脚本输出：" + (tail.Length > 120 ? tail[..120] + "…" : tail));
                }

                if (!EnvHasWeixin())
                {
                    SetQr(string.IsNullOrEmpty(_qrDiag)
                        ? "二维码已超时，可重试。"
                        : "微信接入失败：" + _qrDiag);
                    return;
                }

                ApplyAllowlist();
                await AfterWechatAsync();
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) return;
                SetQr("微信接入异常：" + ex.Message);
            }
        }

        private void SetQr(string text) => Dispatcher.Invoke(() => QrStatus.Text = text);
        private void SetQrHint(string text) => Dispatcher.Invoke(() => QrHint.Text = text);

        /// <summary>当前二维码链接。脚本每次刷新二维码都会重打一条，这里始终保存最新的一条。</summary>
        private string? _qrLink;

        /// <summary>脚本最后一条 ##HM-QR## fail/warn 的原文。没有它，失败原因会被
        /// 流程末尾的"二维码已超时"兜底文案覆盖，用户永远只看到表面症状。</summary>
        private string? _qrDiag;

        /// <summary>把二维码链接显示到应用内并允许复制。
        /// 存在的理由：Windows 沙盒等环境拉不起浏览器（http 链接无处可去），
        /// 用户拿不到链接就完全无法完成扫码。可从后台线程调用（内部走 Dispatcher）。</summary>
        private void ShowQrLink(string url)
        {
            _qrLink = url;
            Dispatcher.Invoke(() =>
            {
                QrLinkText.Text = url;
                QrLinkBox.Visibility = Visibility.Visible;
                BtnCopyQrLink.Content = "复制";
            });
        }

        /// <summary>收起链接框（重新扫码时旧链接即刻失效，必须先收起）。</summary>
        private void HideQrLink()
        {
            _qrLink = null;
            _qrDiag = null;
            Dispatcher.Invoke(() =>
            {
                QrLinkBox.Visibility = Visibility.Collapsed;
                QrLinkText.Text = "";
                BtnCopyQrLink.Content = "复制";
            });
        }

        private void BtnCopyQrLink_Click(object sender, RoutedEventArgs e) => CopyQrLink();
        private void QrLinkText_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => CopyQrLink();

        private void CopyQrLink()
        {
            if (string.IsNullOrEmpty(_qrLink)) return;
            try
            {
                // 项目同时引用 WPF 与 WinForms，两个 Clipboard 撞名（CS0104），必须完全限定。
                System.Windows.Clipboard.SetText(_qrLink);
                Dispatcher.Invoke(() => BtnCopyQrLink.Content = "已复制");
            }
            catch
            {
                // 剪贴板被占用等：退化为让用户手动选中
                Dispatcher.Invoke(() => BtnCopyQrLink.Content = "复制失败");
            }
        }

        private bool EnvHasWeixin() => HermesCtl.EnvHasWeixin();

        // 与 install.ps1 相同的 allowlist 兜底：防止向导默认 pairing 拦截首条消息
        private void ApplyAllowlist()
        {
            try
            {
                var envFile = Path.Combine(HermesHome, ".env");
                var acctDir = Path.Combine(HermesHome, "weixin", "accounts");
                string wxUserId = "";
                var latest = new DirectoryInfo(acctDir).Exists
                    ? new DirectoryInfo(acctDir).GetFiles("*.json").OrderBy(f => f.LastWriteTime).LastOrDefault()
                    : null;
                if (latest != null)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(latest.FullName));
                        if (doc.RootElement.TryGetProperty("user_id", out var uid)) wxUserId = uid.GetString() ?? "";
                    }
                    catch { }
                }
                if (wxUserId.Length == 0) return;
                var lines = new List<string>(File.Exists(envFile) ? File.ReadAllLines(envFile) : Array.Empty<string>());
                void Upsert(string key, string val)
                {
                    int i = lines.FindIndex(l => l.StartsWith(key + "=", StringComparison.Ordinal));
                    if (i >= 0) lines[i] = $"{key}={val}"; else lines.Add($"{key}={val}");
                }
                Upsert("WEIXIN_DM_POLICY", "allowlist");
                Upsert("WEIXIN_ALLOWED_USERS", wxUserId);
                HermesCtl.WriteTextAtomic(envFile, lines);
                SetQr("微信已连接，消息授权仅限当前微信 ID。");
            }
            catch { }
        }

        private async Task AfterWechatAsync()
        {
            // 取消闸门：用户已跳过或已离开二维码页时，不得再改页面（旧流程可能晚于取消完成）
            if (_qrCts?.IsCancellationRequested == true) return;

            if (_wxRebind)
            {
                // 换绑/重绑成功：重启 gateway 加载新凭据（allowlist 已由 ApplyAllowlist 跟随新微信 ID），回绑定页
                SetQr("绑定成功，正在重启 Gateway……");
                var start = await Task.Run(() => HermesCtl.GatewayCommand("start", 120));
                _wxRebind = false;
                Dispatcher.Invoke(() =>
                {
                    ShowPage("PageWeixin");
                    UpdateWeixinStatus();
                    if (!start.Success)
                    {
                        WxBindStatus.Text = "绑定成功，但 Gateway 启动失败：" + Tail(start.Error, 180);
                        WxBindStatus.Foreground = Brush("#C62828");
                    }
                });
                return;
            }
            // gateway 服务（计划任务）缺则补装；失败不阻塞完成。
            // 判重与 install.ps1 第 11 段同一口径：**精确任务名 + 启动脚本存在**。
            // 旧实现是 `schtasks /Query /FO LIST` + `Contains("hermes")`——子串匹配会命中无关任务，
            // 且断链任务（启动脚本已被删）会被误判为"已装"而跳过错失重装。
            SetQr("检查 gateway 服务……");
            bool taskExists = await Task.Run(HermesCtl.GatewayTaskUsable);
            if (!taskExists)
            {
                SetQr("正在安装 gateway 服务……");
                // 补装也必须沿用"用户的选择"，否则会走上游默认值把「开机自动启动」又装回来。
                // 但选择有两个来源，不能一律取 _pendAutoStart：
                //   · 向导路径 —— 用户在安装位置页选过，用那次的选择；
                //   · 重绑路径（主界面「微信绑定」，本会话没走过向导）—— 此时 _pendAutoStart 还是
                //     字段默认值 true，用它会把用户此前**关掉**的开机启动静默打开。这时该看现状。
                var wantAutoStart = _autoStartChosen ? _pendAutoStart : AutoStart.IsOn;
                Environment.SetEnvironmentVariable("HERMES_GATEWAY_INSTALL_START_ON_LOGIN",
                    wantAutoStart ? "1" : "0");
                await Task.Run(() => HermesCtl.Run("gateway install", 600));
                // 补装之后必须**重新判定**：否则补装成功也会在完成页报"计划任务未注册"，
                // 界面在说谎，用户白折腾一次。（原来用的是补装前的 taskExists。）
                taskExists = await Task.Run(HermesCtl.GatewayTaskUsable);
            }
            // 凭据已落 .env——重启 gateway 加载 weixin 通道（install.ps1 第 10 段起的服务不含微信凭据）
            SetQr("正在重启 Gateway 加载微信通道……");
            var restart = await Task.Run(() => HermesCtl.GatewayCommand("restart", 120));

            var warn = (taskExists ? "" : "gateway 计划任务未注册，不影响微信使用，可稍后补装。")
                     + (restart.Success ? "" : "Gateway 重启未确认成功，请在主界面查看状态。");
            Dispatcher.Invoke(() =>
            {
                DoneText.Text = "HerMemory 已就绪。" + warn + Environment.NewLine +
                    "在微信发送首条消息，AI 将完成剩余部署。" + Environment.NewLine +
                    "记忆为纯文本，位于 vault\\HerMemory\\memory\\，修改后开启新对话生效。" + Environment.NewLine +
                    (AppPaths.IsSetup
                        ? InstallResultText() + (_shellOk ? "点「完成」启动。" : "")
                        : "系统托盘已常驻，可随时启停 Gateway。");
                ShowPage("PageDone");
                // 安装器只是过客：不建托盘（否则会在临时解压目录里留下一个幽灵托盘进程）。
                // 只有程序本体形态（修复安装）才在当次会话即常驻。
                if (!AppPaths.IsSetup) App.Inst?.EnterHomeMode(this);
            });
        }

        private void BtnQrRetry_Click(object sender, RoutedEventArgs e)
        {
            // 按钮常驻（不再只在失败后才出现）：任何时刻都可重新生成二维码并在浏览器打开。
            // 取消与新建 CTS 都在 StartQrFlow 内于 UI 线程同步完成——见该处关于连点竞态的注释。
            StartQrFlow();
        }

        private void BtnQrSkip_Click(object sender, RoutedEventArgs e)
        {
            _qrCts?.Cancel();
            if (_wxRebind)
            {
                // 重绑中途取消：恢复解绑前的运行态（原来是停的就保持停），回绑定页如实回显状态
                _wxRebind = false;
                var prev = _wxPrevRunning;
                _ = Task.Run(() => { if (prev) HermesCtl.GatewayCommand("start", 120); });
                Dispatcher.Invoke(() => { ShowPage("PageWeixin"); UpdateWeixinStatus(); });
                return;
            }
            Dispatcher.Invoke(() =>
            {
                DoneText.Text = "安装完成，微信暂未接入。" + Environment.NewLine +
                    "可随时重新接入：主界面「微信绑定」，或重新运行安装包。" + Environment.NewLine +
                    (AppPaths.IsSetup
                        ? InstallResultText() + (_shellOk ? "点「完成」启动。" : "")
                        : "系统托盘已常驻，可随时启停 Gateway。");
                ShowPage("PageDone");
                if (!AppPaths.IsSetup) App.Inst?.EnterHomeMode(this);
            });
        }

        // ================= 页 5：完成 =================
        /// <summary>打开内嵌的使用说明阅读器（只读 Markdown）。</summary>
        private void BtnGuide_Click(object sender, RoutedEventArgs e) => DocsWindow.Open(this);

        // ================= 全局操作反馈（Toast） =================
        private enum ToastKind { Info, Success, Error }
        private System.Windows.Threading.DispatcherTimer? _toastTimer;

        /// <summary>底部浮出一条反馈。成功/失败用颜色区分，不做弹窗——弹窗要人点，浮条不用。
        /// 文案只写结果（"已保存"），过程与原因留给 inline 提示。</summary>
        private void ShowToast(string message, ToastKind kind = ToastKind.Info)
        {
            if (string.IsNullOrWhiteSpace(message) || ToastHost == null) return;
            ToastText.Text = message;
            ToastHost.Background = Brush(kind switch
            {
                ToastKind.Success => "#2E7D32",
                ToastKind.Error => "#C62828",
                _ => "#37474F",
            });
            ToastHost.Visibility = Visibility.Visible;
            // 从下方 10px 滑入 + 淡入：底部浮条从"页面里冒出来"比单纯变色更有交代。
            var slide = new System.Windows.Media.TranslateTransform(0, 10);
            ToastHost.RenderTransform = slide;
            ToastHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(140))) { EasingFunction = EaseOut });
            slide.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty,
                new DoubleAnimation(10, 0, new Duration(TimeSpan.FromMilliseconds(200))) { EasingFunction = EaseOut });
            _toastTimer?.Stop();
            _toastTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(kind == ToastKind.Error ? 6 : 3),
            };
            _toastTimer.Tick += (_, _) =>
            {
                _toastTimer?.Stop();
                var fade = new DoubleAnimation(1, 0, new Duration(TimeSpan.FromMilliseconds(180))) { EasingFunction = EaseOut };
                fade.Completed += (_, _) => ToastHost.Visibility = Visibility.Collapsed;
                ToastHost.BeginAnimation(OpacityProperty, fade);
                slide.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty,
                    new DoubleAnimation(0, 6, new Duration(TimeSpan.FromMilliseconds(180))) { EasingFunction = EaseOut });
            };
            _toastTimer.Start();
        }

        private void BtnFinish_Click(object sender, RoutedEventArgs e)
        {
            // 安装器形态：启动刚装好的程序本体，然后自己退出——用户从此只跟 Program Files 里的
            // 那一份打交道，不必保留（也不该继续用）安装包。
            if (AppPaths.IsSetup && !HomeMode)
            {
                LaunchInstalledApp();
                App.RequestExit();
                return;
            }
            // 全新安装完成时已置为日常态（托盘已建）：进主界面而不是关窗口
            if (HomeMode) GoHome();
            else Close();
        }

        /// <summary>启动已安装的程序本体。
        /// **经 explorer 转发**而不是直接 Process.Start：安装器是提权进程，直接启动会让程序本体
        /// 也带上管理员令牌——而日常运行不该提权（运行时要写用户目录、且没有任何需要提权的操作）。
        /// explorer 常驻在普通权限下，由它拉起的进程自然回到普通权限。</summary>
        private void LaunchInstalledApp()
        {
            try
            {
                var appExe = Path.Combine(_pendAppDir ?? AppPaths.DefaultAppDir, "HerMemory.exe");
                if (!File.Exists(appExe)) return;
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{appExe}\"") { UseShellExecute = true });
            }
            catch { }
        }

        // ================= 卸载 =================
        private static string VaultDir => AppPaths.VaultDir;

        private void BtnUninstall_Click(object sender, RoutedEventArgs e)
        {
            // 安装器没有卸载职能（按钮在 Setup 形态下已隐藏，这里是第二道防线）
            if (AppPaths.IsSetup) return;
            ShowPage("PageUninstall");
        }

        private void BtnUninsCancel_Click(object sender, RoutedEventArgs e)
        {
            UninsBar.Visibility = Visibility.Collapsed;
            ShowPage(HomeMode ? "PageHome" : "PageWelcome");
            if (HomeMode) _ = Task.Run(async () =>
            {
                var s = await Task.Run(() => HermesCtl.State());
                await Dispatcher.InvokeAsync(() => UpdateHomeStatus(s));
            });
        }

        private void BtnUninsRun_Click(object sender, RoutedEventArgs e)
        {
            // 移除程序文件（Program Files）与 HKLM 卸载项都需要管理员令牌。
            // 「设置 → 应用」是以用户权限启动本程序的，所以这里先补齐权限——
            // 就地提权重启并带着 --uninstall 回到本页，而不是让卸载做到一半、还留一个删不掉的条目。
            if (!IsElevated() && !AppPaths.IsSetup)
            {
                if (TryRelaunchElevated("--uninstall")) return;
                UninsStatus.Text = "需要管理员权限才能移除程序文件与注册表项。"
                    + Environment.NewLine + "请右键以管理员身份运行本程序后重试。";
                UninsStatus.Foreground = Brush("#C62828");
                return;
            }

            var delVault = UninsVault.IsChecked == true;
            if (delVault)
            {
                if (!AppDialog.Confirm(this, "删除整个 vault？其中为全部文档与 AI 记忆，删除后不可恢复。", "删除 vault"))
                { UninsVault.IsChecked = false; return; }
            }
            BtnUninsRun.IsEnabled = false;
            BtnUninsBack.IsEnabled = false;
            UninsVault.IsEnabled = false;
            UninsBar.Visibility = Visibility.Visible;
            UninsBar.Value = 2;
            _ = Task.Run(() => DoUninstall(delVault));
        }

        private void SetUnins(string text, int? pct = null) => Dispatcher.Invoke(() =>
        {
            UninsStatus.Text = text;
            if (pct.HasValue) UninsBar.Value = pct.Value;
        });

        /// <summary>卸载：清软件本体与配置。vault 默认保留。
        /// 不删 exe 自身（用户自行删除本程序文件）——卸载功能只负责把 HerMemory 装进去的东西清干净。</summary>
        private void DoUninstall(bool delVault)
        {
            SetUnins("停止 Gateway……", 5);
            HermesCtl.GatewayCommand("stop", 120);

            SetUnins("移除登录项与计划任务……", 12);
            try
            {
                // Startup 兜底项：默认 profile 名即 Hermes_Gateway.vbs
                var startupDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "Microsoft", "Windows", "Start Menu", "Programs", "Startup");
                foreach (var nm in new[] { HermesCtl.GatewayTaskName + ".vbs", "Hermes_Gateway.vbs", "hermes-gateway.vbs" })
                {
                    var vbs = Path.Combine(startupDir, nm);
                    try { if (File.Exists(vbs)) File.Delete(vbs); } catch { }
                }
            }
            catch { }
            try
            {
                // **按精确任务名删除，不解析 `schtasks /Query` 的输出。**
                // 旧实现用正则 `TaskName:\s*(\S*hermes\S*)` 匹配 `schtasks /Query /FO LIST` 的字段名，
                // 而 schtasks 的输出随系统语言本地化——中文 Windows 打印的是「任务名:」而不是
                // 「TaskName:」，正则永不匹配 → **计划任务永远删不掉**（用户机器上那个残留的
                // Hermes_Gateway 任务极可能就是这么留下的）。另外子串匹配 "hermes" 还可能误删无关任务。
                HermesCtl.DeleteGatewayTask();
                // 命名 profile 的历史任务（Hermes_Gateway_<X>）也一并清掉：只按前缀枚举，不解析字段名
                var q = HermesCtl.RunCaptureRaw("schtasks", "/Query /FO CSV /NH", 30) ?? "";
                foreach (System.Text.RegularExpressions.Match m in
                    System.Text.RegularExpressions.Regex.Matches(q, "\"(Hermes_Gateway_[^\"]+)\"",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                {
                    HermesCtl.RunExit("schtasks", $"/Delete /TN \"{m.Groups[1].Value}\" /F", 30);
                }
            }
            catch { }

            SetUnins("移除自启项与偏好设置……", 20);
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                    k?.DeleteValue("HerMemory", false);
                Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\HerMemory", false);
            }
            catch { }

            SetUnins("移除桌面与开始菜单快捷方式……", 24);
            Shortcut.Delete(AppPaths.DesktopLnk);
            Shortcut.Delete(AppPaths.StartMenuLnk);

            // 只删内嵌发行包缓存，不删 HerMemory 目录本身——用户可能把本程序放在该目录下
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var payloadCache = Path.Combine(localAppData, "HerMemory", "payload");
            SetUnins("移除内嵌发行包缓存……", 26);
            DeleteTreeSafe(payloadCache);
            // 记忆时光机的本地 git 仓库（用户已选"卸载即清干净"）
            DeleteTreeSafe(Path.Combine(localAppData, "HerMemory", "history"));
            // 首启引导标记：留着会让重装被当成老用户、直接进首页
            try { File.Delete(Path.Combine(localAppData, "HerMemory", "ui-state.json")); } catch { }

            SetUnins("移除注入槽位……", 32);
            try
            {
                var slot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".hermes.md");
                if (File.Exists(slot) && ((new FileInfo(slot).Attributes & FileAttributes.ReparsePoint) != 0
                    || new FileInfo(slot).Length == 0)) File.Delete(slot);
            }
            catch { }

            var hh = HermesCtl.HermesHome;
            if (Directory.Exists(hh))
            {
                var tops = new string[0];
                try { tops = Directory.GetFileSystemEntries(hh); } catch { }
                for (int i = 0; i < tops.Length; i++)
                {
                    SetUnins("正在移除内核与配置……", 35 + (int)(45.0 * (i + 1) / Math.Max(1, tops.Length)));
                    DeleteTreeSafe(tops[i]);
                }
                try { Directory.Delete(hh, false); } catch { }   // 非递归：还有残留就留着，交给下面的核对如实报出
            }

            if (delVault)
            {
                SetUnins("删除 vault……", 80);
                DeleteTreeSafe(VaultDir);
            }

            // 残留核对：删除可能因文件占用失败（残留 venv/python 进程、资源管理器句柄等）。
            // 旧实现一律报"已移除全部软件痕迹"——静默失败比失败本身更糟，此处如实列出。
            var left = new List<string>();
            if (Directory.Exists(hh)) left.Add(hh);
            if (Directory.Exists(payloadCache)) left.Add(payloadCache);
            if (delVault && Directory.Exists(VaultDir)) left.Add(VaultDir);

            bool appDirScheduled = false;

            // 软件本体已移除 → 撤掉「控制面板 / 设置 → 应用」里的条目。
            // 仍有残留（多为文件被占用）则**保留**条目，用户可从系统界面再卸载一次，不必先找 exe。
            if (!Directory.Exists(hh) && !Directory.Exists(payloadCache))
            {
                // 先读登记位置（Unregister 之后就没了）：只有它与本进程所在目录一致，才说明
                // 程序确实装在那里——否则用户把 exe 拷到别处单独跑一次卸载，会连带删掉那个目录。
                var installLoc = UninstallEntry.GetInstallLocation();
                UninstallEntry.Unregister();

                // 清掉安装期写下的 User 环境变量——**只清正好指向本次删除目录的那个值**：
                // 用户若自己把 HERMES_HOME 指到别处（另一份 home），不碰。
                try
                {
                    var userHome = Environment.GetEnvironmentVariable("HERMES_HOME", EnvironmentVariableTarget.User);
                    if (!string.IsNullOrEmpty(userHome)
                        && string.Equals(userHome.Trim().Trim('"').TrimEnd('\\'), hh.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                        Environment.SetEnvironmentVariable("HERMES_HOME", null, EnvironmentVariableTarget.User);
                }
                catch { }

                // 程序文件：本进程映像正被占用，删不掉自己 → 交给临时脚本，等本进程退出后再删。
                if (!AppPaths.IsSetup
                    && !string.IsNullOrEmpty(installLoc) && !string.IsNullOrEmpty(AppPaths.ExeDir)
                    && string.Equals(installLoc.TrimEnd('\\'), AppPaths.ExeDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    ScheduleSelfDelete(AppPaths.ExePath);
                    appDirScheduled = true;
                }
            }

            SetUnins(left.Count == 0 ? "卸载完成。" : "卸载已完成，存在残留。", 100);
            Dispatcher.Invoke(() =>
            {
                // 内核已删：撤掉托盘并退回向导态，否则托盘会继续指向一个不存在的安装，关窗只留幽灵进程
                App.Inst?.LeaveHomeMode(this);
                var appNote = Environment.NewLine + (appDirScheduled
                    ? "程序文件将在本程序退出后自动删除。"
                    : "程序文件请手动删除。");
                UninsStatus.Text = left.Count == 0
                    ? "卸载完成，已移除全部软件痕迹" + (delVault ? "（含 vault）。" : "；vault 已保留。")
                      + appNote
                    : "卸载已完成，以下目录未能完全删除（多为文件被占用）：" + Environment.NewLine
                      + string.Join(Environment.NewLine, left) + Environment.NewLine
                      + "关闭占用程序后可手动删除。" + (delVault ? "" : " vault 已保留。");
                BtnUninsClose.Visibility = Visibility.Visible;
            });
        }

        /// <summary>把一屏红色英文压成一句人话：先告诉他“是什么错、怎么办”，原始输出仍原样附在下面。
        /// 这些分类都来自真机踩过的坑（2026-10-26 同学机器连着三种）。</summary>
        private static string DiagnoseInstallFailure(string tail)
        {
            string host = "";
            try
            {
                var m = System.Text.RegularExpressions.Regex.Match(tail, @"https?://([A-Za-z0-9._-]+)");
                if (m.Success) host = m.Groups[1].Value;
            }
            catch { }
            if (System.Text.RegularExpressions.Regex.IsMatch(tail, @"dns error|11001|11002|Name or service not known|不知道这样的主机"))
                return "【DNS 解析失败】" + (host.Length > 0 ? host : "PyPI 域名") + "\n"
                    + "  → 这台机器查不到这个域名，跟安装包无关。把网卡 DNS 改成 223.5.5.5 / 119.29.29.29，" + "\n"
                    + "    或改用手机热点，然后点「重新安装」（已完成步骤会自动跳过）。";
            if (System.Text.RegularExpressions.Regex.IsMatch(tail, @"10061|tunnel error|proxy connect|ProxyError"))
                return "【代理连不上】系统里留着代理设置，但代理软件没在运行\n"
                    + "  → 退出 Clash / v2ray / sing-box，或让它们保持开启，然后点「重新安装」。";
            if (System.Text.RegularExpressions.Regex.IsMatch(tail, @"10060|timed out|timeout|Request failed after"))
                return "【下载超时】" + (host.Length > 0 ? host : "依赖源") + " 连不上或太慢\n"
                    + "  → 换个网络（手机热点最快），或点「重新安装」重试；已下载的部分不会重下。";
            if (System.Text.RegularExpressions.Regex.IsMatch(tail, @"lockfile needs to be updated|No solution found|failed to resolve"))
                return "【依赖解析失败】锁文件与镜像源不匹配\n"
                    + "  → 这是安装包的镜像配置问题，请把这一屏发给作者。";
            if (System.Text.RegularExpressions.Regex.IsMatch(tail, @"No space left|ENOSPC|磁盘空间|There is not enough space"))
                return "【磁盘空间不足】装完约需 3 GB 空闲\n"
                    + "  → 清理磁盘或把「数据存储位置」换到空间更大的盘后重试。";
            if (System.Text.RegularExpressions.Regex.IsMatch(tail, @"Access is denied|拒绝访问|Permission denied|UnauthorizedAccess"))
                return "【权限不足】写文件被系统拒绝\n"
                    + "  → 关闭杀毒软件拦截后重试，或确认安装器是以管理员身份运行的。";
            if (System.Text.RegularExpressions.Regex.IsMatch(tail, @"发行包不完整|缺 vendored|缺内核包|not found"))
                return "【安装包不完整】随包素材缺失\n"
                    + "  → 重新下载 Setup.exe（下载可能被截断过）。";
            if (System.Text.RegularExpressions.Regex.IsMatch(tail, @"dependency install failed"))
                return "【依赖安装失败】具体原因见下面的原始输出";
            return "";
        }

        /// <summary>删除程序自身所在目录。exe 正在运行、映像被占用，无法当场删除，
        /// 于是交给一个临时 cmd：**轮询到 exe 真能删掉**再删目录，最后自删脚本。
        ///
        /// 旧实现固定 `ping -n 5`（约 4 秒）后直接 rd。但卸载器会停在「卸载完成」页等用户点
        /// 「退出」，4 秒一到 exe 还在跑，rd 必然失败，脚本紧接着 del %~f0 把自己也删了——
        /// 现场无痕、程序目录残留（2026-10-26 真机实测：TEMP 里一个 hm-gc-*.cmd 都没有，
        /// C:\Program Files\HerMemory 还在）。改成轮询，最多等 2 分钟再强删。
        /// 用 ping 而不是 timeout 做延迟——timeout 需要控制台，CreateNoWindow 下会直接失败。</summary>
        private static void ScheduleSelfDelete(string exePath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(exePath)) return;
                var appDir = Path.GetDirectoryName(exePath);
                var exeName = Path.GetFileName(exePath);
                if (string.IsNullOrWhiteSpace(appDir) || string.IsNullOrWhiteSpace(exeName)) return;
                var bat = Path.Combine(Path.GetTempPath(), $"hm-gc-{Guid.NewGuid():N}.cmd");
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("@echo off");
                sb.AppendLine("setlocal");
                sb.AppendLine($"set \"HM_EXE={exePath}\"");
                sb.AppendLine($"set \"HM_DIR={appDir}\"");
                sb.AppendLine("set /a HM_N=0");
                sb.AppendLine(":hm_wait");
                sb.AppendLine("ping 127.0.0.1 -n 2 >nul");
                sb.AppendLine("del /f /q \"%HM_EXE%\" 2>nul");
                sb.AppendLine("if not exist \"%HM_EXE%\" goto hm_gone");
                sb.AppendLine("set /a HM_N+=1");
                sb.AppendLine("if %HM_N% lss 60 goto hm_wait");
                sb.AppendLine(":hm_gone");
                sb.AppendLine("rd /s /q \"%HM_DIR%\"");
                sb.AppendLine("del \"%~f0\"");
                // **必须按 ANSI（简中 = GBK/936）落盘**：cmd.exe 解析 .cmd 用的是当前 ANSI 代码页，
                // 不是 UTF-8。用 UTF-8 写会把中文路径读成乱码 → rd 什么也删不到，且静默正常退出。
                // CodePagesEncodingProvider 已在 App.OnStartup 注册，故此处 936 可用。
                File.WriteAllText(bat, sb.ToString(), Encoding.GetEncoding(936));
                Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{bat}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                });
            }
            catch { }
        }

        private void BtnUninsDone_Click(object sender, RoutedEventArgs e) => App.RequestExit();

        /// <summary>递归删除，但**绝不跟随重解析点**（junction / 符号链接只摘链接本身）。
        /// 卸载路径上 `memories` 是指向 vault 记忆目录的 junction——一旦被跟随递归进去，
        /// 就等于把用户的记忆整个删掉，与「vault 默认保留」的承诺直接冲突。
        /// 符号链接指向别处同理（SOUL.md → vault）。</summary>
        private static void DeleteTreeSafe(string path)
        {
            FileAttributes attrs;
            try { attrs = File.GetAttributes(path); } catch { return; }
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                try
                {
                    if ((attrs & FileAttributes.Directory) != 0) Directory.Delete(path, false);  // 只摘链接
                    else File.Delete(path);                                                      // 文件符号链接：只摘链接
                }
                catch { }
                return;
            }
            if ((attrs & FileAttributes.Directory) == 0) { try { File.Delete(path); } catch { } return; }
            string[] entries = new string[0];
            try { entries = Directory.GetFileSystemEntries(path); } catch { }
            foreach (var e in entries) DeleteTreeSafe(e);
            try { Directory.Delete(path, false); } catch { }
        }

        public void ShowUninstall()
        {
            if (AppPaths.IsSetup) return;   // 安装器不承担卸载职能
            ShowPage("PageUninstall");
        }

        // ================= 工具 =================
        private static string CleanAscii(string s) =>
            new string(s.Where(c => c >= 0x21 && c <= 0x7E).ToArray());

        /// <summary>语义色 → 主题令牌。深色主题下 #C62828 这类深红/深灰几乎看不见，
        /// 所以凡是"红/橙/绿/灰"的写法统一折到 Danger/Warn/Success/Muted/Subtle，
        /// 由 Theme.Apply 按当前主题给出实际色值；其余颜色照常按字面解析。</summary>
        private static System.Windows.Media.Brush Brush(string hex) => hex switch
        {
            "#C62828" => Res("Danger"),
            "#2E7D32" => Res("Success"),
            "#EF6C00" => Res("Warn"),
            "#90A4AE" or "#78909C" or "#B0BEC5" => Res("Subtle"),
            "#546E7A" or "#455A64" or "#37474F" => Res("Muted"),
            _ => new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex)),
        };

        private static string? RunCapture(string exe, string args, int timeoutSec = 30)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = args,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = true,
                    CreateNoWindow = true,
                };
                using var p = Process.Start(psi)!;
                try { p.StandardInput.Close(); } catch { }
                // **必须并发读两路**：顺序 ReadToEnd(stdout) → ReadToEnd(stderr) 是经典管道死锁——
                // 子进程若先把 stderr 写满管道缓冲（~4KB）就会阻塞在写，而我们在等 stdout 结束，互等到死。
                // （schtasks 输出可超 4KB，且/Query 在受限账户下会往 stderr 吐东西）
                var so = p.StandardOutput.ReadToEndAsync();
                var se = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(timeoutSec * 1000))
                {
                    try { p.Kill(true); } catch { }     // 超时必须杀，否则留下孤儿进程并继续占着管道
                }
                try { Task.WaitAll(new Task[] { so, se }, 5000); } catch { }
                var sb = new StringBuilder();
                if (so.IsCompletedSuccessfully) sb.Append(so.Result);
                if (se.IsCompletedSuccessfully) sb.Append(se.Result);
                return sb.ToString();
            }
            catch { return null; }
        }

        private static (string code, string body) CurlModels(string url, string key)
        {
            var tmp = Path.Combine(Path.GetTempPath(), $"hm-models-{Guid.NewGuid():N}.json");
            try
            {
                // 直连优先，不通再回退系统代理（与 ProbeUrl 同通道）
                var (code, _) = CurlToFile(url, "--noproxy \"*\"", tmp, key, 20, 30000);
                if (code == "000") (code, _) = CurlToFile(url, "", tmp, key, 20, 30000);
                var body = "";
                // 文件可能仍被残留进程（或杀软扫描）占用——这里绝不能抛：
                // 调用方是 async void 事件处理器，异常无人接管 = 整个程序崩掉
                try { if (File.Exists(tmp)) body = File.ReadAllText(tmp); } catch { }
                return (code, body);
            }
            finally { try { File.Delete(tmp); } catch { } }
        }
    }
}
