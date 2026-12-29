using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using Island.App.Controls;
using Island.App.Services;
using static Island.Native.NativeMethods;

namespace Island.App;

/// <summary>应用入口：单实例、Per-Monitor DPI、托盘图标、右键菜单、主窗口生命周期。</summary>
public partial class App : Application
{
    // 单实例互斥体与二次启动唤起事件。
    // 用 Local\ 前缀（按会话隔离）：不同用户登录在不同会话，各自的 Local 命名空间天然独立，
    // 不需要再拼用户名——拼了反而会让安装包的 AppMutex 匹配不上（升级时关不掉旧实例）。
    private static string MutexName => @"Local\MyIsland.Instance";
    private static string RelaunchEventName => @"Local\MyIsland.Relaunch";

    /// <summary>崩溃日志上限（约 1MB）：超过就删掉旧文件重开一份，免得日志无限膨胀。</summary>
    private const long CrashLogLimit = 1_048_576;

    private Mutex? _mutex;
    private bool _firstInstance;
    private IslandWindow? _island;
    private TrayIcon? _tray;
    private System.Windows.Controls.ContextMenu? _menu;
    private Settings _settings = null!;
    private Themes.Palette _palette = Themes.Palette.Dark;

    // 二次启动唤起通道：第一个实例建事件并等信号，第二个实例发信号后静默退出
    private EventWaitHandle? _relaunchEvent;
    private RegisteredWaitHandle? _relaunchListener;
    // 唤起信号早于岛体窗口建成时先记在这里，窗口一出现就补上（否则这次唤起会丢）
    private bool _relaunchPending;
    private string? _pendingUpdateScript;
    private string? _pendingUpdateScriptSha256;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 启动按步走，每步单独兜住异常（Step）。
        // 以前是一整段顺序执行：中途抛异常就把后面全跳过 —— 岛体窗口一失败，
        // 托盘图标、右键菜单、设置中心全都没有，用户既进不去设置也退不出进程。
        // 分步之后某一步失败只影响它自己，岛体挂了托盘照样出来，用户还能从托盘退出/打开设置。

        // Per-Monitor DPI Awareness V2（必须在创建任何窗口前调用；失败只影响清晰度，不影响后续）
        Step("DPI 感知", () =>
        {
            try { SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2); } catch { }
        });

        base.OnStartup(e);

        // 无界面命令行模式：供安装包与设置中心提权助手静默写入/清理开机自启计划任务，不抢实例锁、不建窗口
        if (TryHandleStartupModeCli(e.Args, out int cliExitCode))
        {
            Environment.ExitCode = cliExitCode;
            Shutdown(cliExitCode);
            return;
        }

        // 自动化自检模式（--self-test）：验证核心策略、任务栏检测与静止零帧状态，退出码 0=通过 / 1=失败
        if (HasFlag(e.Args, "--self-test"))
        {
            int stCode = RunSelfTest();
            Environment.ExitCode = stCode;
            Shutdown(stCode);
            return;
        }

        // 单实例互斥体：拿到锁的才是主实例
        // 以管理员重启：新实例先等旧实例真正退出，再去抢单实例互斥体。
        // 不等的话两个进程抢同一个互斥体，谁后启动谁就判定"已有实例"→ 发完唤起信号自己退出，
        // 而旧实例紧接着也退出 ⇒ 岛体和托盘一起消失（2026-11-23 审查 P1-17）。
        int oldPid = ParseRestartPid(e.Args);
        if (oldPid > 0) WaitForProcessExit(oldPid, 15000);

        // 先探测是否已有实例在跑（含管理员高完整性实例导致的 UnauthorizedAccessException）
        if (IsAnotherInstanceRunning())
        {
            WakeExistingOrExit();
            return;
        }

        // 用户已开启「管理员免弹窗自启」时，即使手动双击桌面/开始菜单图标（非管理员令牌），
        // 也直接借由已注册的高权限计划任务免 UAC 拉起管理员实例，彻底告别手动切换。
        bool elevatedNow = IsElevated();
        if (!elevatedNow && oldPid == 0 && !HasFlag(e.Args, NoTaskRelaunchFlag))
        {
            if (StartupService.TryLaunchCurrentExeViaAdminTask() && WaitForAnotherInstance(3000))
            {
                Shutdown();
                return;
            }
        }

        bool alreadyRunningRace = false;
        Step("单实例互斥", () =>
        {
            try
            {
                _mutex = new Mutex(true, MutexName, out _firstInstance);
                GC.KeepAlive(_mutex);
            }
            catch (UnauthorizedAccessException)
            {
                // 管理员实例刚刚抢先建好互斥体：按已有实例处理
                alreadyRunningRace = true;
                _firstInstance = false;
            }
        });
        if (_mutex is null && !alreadyRunningRace)
        {
            // 连互斥体都没拿到（非权限类的系统句柄异常），后面的一切都没有意义
            Shutdown();
            return;
        }
        if (!_firstInstance || alreadyRunningRace)
        {
            WakeExistingOrExit();
            return;
        }

        // 若由「以管理员重启并开启免弹窗自启」拉起，后台完成高权限计划任务注册
        if (elevatedNow && HasFlag(e.Args, EnableAdminAutoStartFlag))
        {
            _ = System.Threading.Tasks.Task.Run(() => StartupService.SetMode(StartupMode.AdminTask, elevated: true));
        }

        // 三路异常捕获（参考 BrimDeck）：UI 线程 / 后台线程 / 未观测 Task
        // 后台线程（监控采样、毛玻璃、媒体轮询）异常若不挂钩会直接杀死进程
        Step("异常捕获", () =>
        {
            System.AppDomain.CurrentDomain.UnhandledException += (_, args) =>
                LogException(args.ExceptionObject as Exception ?? new Exception("非 UI 线程异常"));
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, args) =>
            {
                LogException(args.Exception);
                args.SetObserved();
            };
            // UI 线程异常：常规异常记日志后继续跑；
            // 但 UCEERR_RENDERTHREADFAILURE (0x88980406) 表示 WPF 渲染线程已永久死亡，吞掉只会让托盘与右键菜单全面僵死，需自动重启自愈。
            DispatcherUnhandledException += (_, args) =>
            {
                LogException(args.Exception);
                args.Handled = true;
                if (IsRenderThreadFailure(args.Exception))
                    TryRecoverFromRenderThreadFailure();
            };
        });

        // 二次启动唤起通道：尽早建立，且放行当前登录会话的普通权限进程发信号（以便管理员实例在跑时双击图标也能唤起岛体）
        Step("二次启动唤起通道", () =>
        {
            _relaunchEvent = CreateCrossIntegrityRelaunchEvent();
            // AutoReset + 无限等待：第二个实例 Set() 一次，第一个实例的回调就被唤起一次
            _relaunchListener = ThreadPool.RegisterWaitForSingleObject(_relaunchEvent,
                (_, _) => { try { Dispatcher.BeginInvoke(new Action(ShowIslandFromRelaunch)); } catch { } },
                null, Timeout.Infinite, false);
        });

        // 加载设置并同步多语言环境
        Step("加载设置", () =>
        {
            try { _settings = Settings.Load(); }
            catch (Exception ex) { LogStepFailure("加载设置", ex); _settings = new Settings(); }
            Island.Core.Monitoring.I18n.SetLanguage(_settings.Language);
            Island.Core.Monitoring.BatteryHistoryService.SetEnabled(_settings.BatteryHistoryEnabled);
            Island.Core.Monitoring.I18n.LanguageChanged += OnAppLanguageChanged;
        });

        // 渲染模式：必须在创建任何窗口之前定下来，所以紧跟在加载设置之后
        _startedFromRenderRecovery = HasFlag(e.Args, RenderRecoveredFlag);
        Step("渲染模式", () => Services.RenderModeSetting.Apply(_settings, forceSoftware: _startedFromRenderRecovery));

        // 剪贴板：接上"要排除的来源进程"设置项。
        // 此前 SetExcludedProcesses 全仓没有调用方 ⇒ 排除列表恒为空 ⇒
        // 默认连密码管理器复制的内容一起记录（最长 24 小时）。
        Step("剪贴板排除列表", () =>
            Services.ClipboardService.SetExcludedProcesses(_settings.ClipboardExcludedProcesses));

        // 创建并显示岛体窗口（最容易失败的一步：毛玻璃、显示器枚举、监控服务）
        // 失败只记日志，托盘图标与右键菜单照样起来，用户仍能从托盘退出或打开设置
        Step("创建并显示岛体窗口", () =>
        {
            _island = new IslandWindow(_settings);
            _island.OpenSettingsRequested += () => ShowSettingsWindow();
            _island.OpenSettingsPageRequested += page => ShowSettingsWindow(page);
            // 非管理员运行时，监控页温度位显示"需管理员"提示（温度链路需管理员 + PawnIO）
            _island.MonitorTempNeedAdmin = !IsElevated();
            _island.Show();
            // 唤起信号比窗口先到时记过一次，这里补上
            if (_relaunchPending) { _relaunchPending = false; ShowIslandFromRelaunch(); }
        });

        // 设置中心：先解析主题色板（纯内存查表，0ms）
        Step("设置中心", () => _palette = ResolvePalette());

        // 托盘图标与右键菜单：岛体已起来时延后到首帧渲染与输入之后初始化（避免 Shell_NotifyIcon / 20+ MenuItem 卡住首次点击）；
        // 岛体窗口失败时同步兜底创建，确保用户始终有托盘入口可退出或打开设置。
        if (_island is null)
        {
            InitTrayAndMenu();
        }
        else
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(InitTrayAndMenu));
        }
    }

    private bool _exiting;

    private void InitTrayAndMenu()
    {
        if (_exiting) return;
        if (_tray is null)
        {
            Step("设置托盘图标", () =>
            {
                _tray = new TrayIcon($"{Island.Core.Monitoring.I18n.BrandName} v{Settings.AppVersion} · {Island.Core.Monitoring.I18n.T("桌面灵动岛")}");
                _tray.LeftClicked += () => _island?.ToggleExpand();
                _tray.RightClicked += OpenTrayMenu;
            });
        }
        if (_menu is null)
        {
            Step("右键菜单", () =>
            {
                _menu = BuildContextMenu();
                if (_island is { } island) island.ContextMenu = _menu;
            });
        }
    }

    /// <summary>
    /// 启动分步：每步单独兜住异常，某一步失败不影响后面的步骤（失败写进 crash.log）。
    /// 内存耗尽时不再往下走：堆已经不可信，继续跑只会把问题放大。
    /// </summary>
    private void Step(string name, Action step)
    {
        try { step(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { LogStepFailure(name, ex); }
    }

    /// <summary>第二个实例：给已在跑的实例发唤起信号。发成功就静默退出。</summary>
    private static bool TryWakeRunningInstance()
    {
        try
        {
            using var handle = EventWaitHandle.OpenExisting(RelaunchEventName);
            return handle.Set();
        }
        catch (WaitHandleCannotBeOpenedException) { return false; }  // 对方还没建好事件
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>第二个实例发来信号：把已有实例的岛体显示出来并展开。</summary>
    private void ShowIslandFromRelaunch()
    {
        if (_island is null)
        {
            // 岛体窗口还没建好（启动期被唤起）：先记下来，等窗口出来再补
            _relaunchPending = true;
            return;
        }
        // 唤起即"展开到"，不是"切换"：已经是展开态时不该被收起
        _island.ShowAndExpand();
    }

    /// <summary>托盘右键：打开右键菜单。岛体没起来时菜单只从这里用。</summary>
    private void OpenTrayMenu()
    {
        if (_menu is null) return;
        if (_island is { } island) _menu.PlacementTarget = island;
        _menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        _menu.IsOpen = true;
    }

    private const int UceErrRenderThreadFailure = unchecked((int)0x88980406);
    private const string RenderRecoveredFlag = "--render-recovered";
    private bool _startedFromRenderRecovery;
    private int _renderRecoveryTriggered;

    internal static bool IsRenderThreadFailure(Exception? ex)
    {
        for (var cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is System.Runtime.InteropServices.COMException com && com.HResult == UceErrRenderThreadFailure)
                return true;
        }
        return false;
    }

    private void TryRecoverFromRenderThreadFailure()
    {
        if (_exiting || Interlocked.Exchange(ref _renderRecoveryTriggered, 1) != 0) return;
        if (_startedFromRenderRecovery)
        {
            WriteLog($"[{DateTime.Now}] [自愈熔断] 已在软件渲染自愈实例中再次触发 0x88980406，停止继续重启以避免死循环。\n");
            return;
        }
        WriteLog($"[{DateTime.Now}] [自愈重启] 检测到 WPF 渲染线程故障 (0x88980406)，以软件渲染自动重启恢复。\n");
        try
        {
            string? exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe)
                {
                    Arguments = $"{RestartFlag} {Environment.ProcessId} {RenderRecoveredFlag}",
                    UseShellExecute = false,
                });
            }
        }
        catch (Exception ex)
        {
            LogException(ex);
        }
        _exiting = true;
        try { Shutdown(0); } catch { Environment.Exit(0); }
    }

    /// <summary>主题色板：设置中心按它上色；解析不出就用上次解析成功的那份。</summary>
    private Themes.Palette ResolvePalette()
    {
        string theme = _settings.Theme;
        _palette = Themes.Palette.ByName(theme)
            ?? (theme == "Light" ? Themes.Palette.Light : Themes.Palette.Dark);
        return _palette;
    }

    internal static void LogException(Exception? ex) => WriteLog($"[{DateTime.Now}] {ex}\n");

    /// <summary>启动某一步失败：连步骤名一起写进日志，便于定位是哪一步挂的。</summary>
    private static void LogStepFailure(string step, Exception ex)
        => WriteLog($"[{DateTime.Now}] [启动步骤:{step}] {ex}\n");

    /// <summary>
    /// 崩溃日志：写在 %LOCALAPPDATA%\MyIsland\crash.log。
    /// 以前是无脑追加，日志会一直涨到把磁盘塞满；现在超过约 1MB 就删掉旧文件重开一份。
    /// 写日志失败只吞掉：不能因为日志写不进去把应用带崩。
    /// </summary>
    private static void WriteLog(string text)
    {
        try
        {
            lock (Settings.CrashLogGate)
            {
                string dir = Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData), "MyIsland");
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, "crash.log");
                var info = new FileInfo(path);
                if (info.Exists && info.Length > CrashLogLimit) File.Delete(path);
                File.AppendAllText(path, text);
            }
        }
        catch { /* 日志写失败不影响运行 */ }
    }

    private System.Windows.Controls.ContextMenu BuildContextMenu()
    {
        var menu = new System.Windows.Controls.ContextMenu();

        menu.Items.Add(new System.Windows.Controls.MenuItem { Header = $"{Island.Core.Monitoring.I18n.BrandName} v{Settings.AppVersion}", IsEnabled = false });
        menu.Items.Add(new System.Windows.Controls.Separator());
        menu.Items.Add(MenuItem("展开 / 收起", (_, _) => _island?.ToggleExpand()));
        menu.Items.Add(MenuItem("设置中心…", (_, _) => ShowSettingsWindow()));
        menu.Items.Add(new System.Windows.Controls.Separator());

        // 收起样式（对齐 macOS 菜单栏快速切换：时间胶囊 / 信息胶囊 / 仪表盘 / 小形象 等）
        var styleMenu = new System.Windows.Controls.MenuItem { Header = "收起样式" };
        var viewEntries = new System.Collections.Generic.List<(string Id, System.Windows.Controls.MenuItem Item)>();
        foreach (var (id, label) in new[]
        {
            ("clock", "时间胶囊"), ("combo", "信息胶囊"), ("dash", "仪表盘"), ("ai", "AI 额度"), ("media", "媒体律动"), ("pet", "小形象"),
            ("monitor", "系统读数"), ("devices", "设备电量"), ("clipboard", "剪贴板"), ("window", "活动窗口"),
        })
        {
            string vid = id;
            var mi = new System.Windows.Controls.MenuItem { Header = label, IsCheckable = false };
            mi.Click += (_, _) => _island?.SetCompactView(vid);
            viewEntries.Add((vid, mi));
            styleMenu.Items.Add(mi);
        }
        styleMenu.Items.Add(new System.Windows.Controls.Separator());
        var cycleItem = new System.Windows.Controls.MenuItem { Header = "自动轮换（小形象 ⇄ 信息胶囊）" };
        cycleItem.Click += (_, _) =>
        {
            bool effective = _settings.AutoCycleViews && !_settings.PetHoverOnly;
            bool next = !effective;
            _settings.AutoCycleViews = next;
            if (next) _settings.PetHoverOnly = false;
            _settings.RequestSave();
            _island?.SetPetAutoCycle(next);
        };
        styleMenu.Items.Add(cycleItem);
        menu.Items.Add(styleMenu);

        // 收起态装饰与胶囊样式（对齐 macOS 版收起态装饰菜单）
        var decorMenu = new System.Windows.Controls.MenuItem { Header = "胶囊造型与装饰" };
        var notchItem = new System.Windows.Controls.MenuItem { Header = "贴顶刘海造型（关闭为悬浮胶囊）" };
        notchItem.Click += (_, _) => _island?.SetDecorNotch(!_settings.DecorNotch);
        var lettersItem = new System.Windows.Controls.MenuItem { Header = "字母标识环 C/M/G/D" };
        lettersItem.Click += (_, _) => _island?.SetDecorLetters(!_settings.DecorLetters);
        var heroItem = new System.Windows.Controls.MenuItem { Header = "信息胶囊：数字主角样式" };
        heroItem.Click += (_, _) => _island?.SetComboNumericHero(!_settings.ComboNumericHero);
        decorMenu.Items.Add(notchItem);
        decorMenu.Items.Add(lettersItem);
        decorMenu.Items.Add(new System.Windows.Controls.Separator());
        decorMenu.Items.Add(heroItem);
        menu.Items.Add(decorMenu);

        // 位置锁定与一键重置
        var lockPosItem = new System.Windows.Controls.MenuItem { Header = "锁定当前位置" };
        lockPosItem.Click += (_, _) =>
        {
            bool next = !_settings.PositionLocked;
            if (_island is not null) _island.SetPositionLocked(next);
            else { _settings.PositionLocked = next; _settings.RequestSave(); }
        };
        menu.Items.Add(lockPosItem);
        menu.Items.Add(MenuItem("重置位置（顶部居中）", (_, _) => _island?.ResetPositionToTopCenter()));

        // 工具：剪贴板/文件中转
        var tools = new System.Windows.Controls.MenuItem { Header = "工具" };
        tools.Items.Add(MenuItem("清空文件中转列表", (_, _) =>
        {
            Services.FileTrayService.Clear();
            _island?.RefreshShelfExternal();
        }));
        tools.Items.Add(MenuItem("清空剪贴板历史", (_, _) =>
        {
            Services.ClipboardService.Clear();
            _island?.RefreshShelfExternal();
        }));
        menu.Items.Add(tools);

        // 倒计时 / 番茄钟快捷子菜单（5/15/25/45 分钟 + 暂停/继续/重置 + 到期处理 + 月历入口）
        var timerMenu = new System.Windows.Controls.MenuItem { Header = "倒计时" };
        foreach (int mins in Island.Core.Monitoring.CountdownTimerEngine.DefaultPresetMinutes)
        {
            int presetMin = mins;
            timerMenu.Items.Add(MenuItem($"{presetMin} 分钟", (_, _) => _island?.StartCountdownMinutes(presetMin)));
        }
        timerMenu.Items.Add(new System.Windows.Controls.Separator());
        var timerPauseItem = MenuItem("暂停", (_, _) => _island?.ToggleCountdownPause());
        var timerResetItem = MenuItem("重置", (_, _) => _island?.ResetCountdown());
        var timerAckItem = MenuItem("知道了", (_, _) => _island?.AcknowledgeCountdown());
        var timerRestartItem = MenuItem("再来一次", (_, _) => _island?.RestartCountdownLast());
        timerMenu.Items.Add(timerPauseItem);
        timerMenu.Items.Add(timerResetItem);
        timerMenu.Items.Add(timerAckItem);
        timerMenu.Items.Add(timerRestartItem);
        timerMenu.Items.Add(new System.Windows.Controls.Separator());
        timerMenu.Items.Add(MenuItem("月历与倒计时", (_, _) => _island?.OpenCalendarAndTimerView()));
        menu.Items.Add(timerMenu);
        menu.Items.Add(MenuItem("宠物伙伴", (_, _) => _island?.OpenPetCompanionView()));
        var detachPetItem = new System.Windows.Controls.MenuItem { Header = "放到桌面" };
        detachPetItem.Click += (_, _) => _island?.SetPetDetached(!_settings.PetDetached, showWelcomeFeedback: _settings.PetDetached);
        menu.Items.Add(detachPetItem);

        // 界面语言快捷切换
        var langMenu = new System.Windows.Controls.MenuItem { Header = "界面语言" };
        var langEntries = new System.Collections.Generic.List<(string Code, System.Windows.Controls.MenuItem Item)>();
        foreach (var (code, label) in Island.Core.Monitoring.I18n.GetLanguageChoices())
        {
            string c = code;
            var li = new System.Windows.Controls.MenuItem { Header = label };
            li.Click += (_, _) => SetAppLanguage(c);
            langEntries.Add((c, li));
            langMenu.Items.Add(li);
        }
        menu.Items.Add(langMenu);

        menu.Items.Add(new System.Windows.Controls.Separator());
        if (!IsElevated())
        {
            menu.Items.Add(MenuItem("以管理员重启并开启免弹窗自启", (_, _) => _ = RestartAsAdmin(enableAdminAutoStart: true)));
            menu.Items.Add(MenuItem("以管理员重启（仅本次）", (_, _) => _ = RestartAsAdmin(enableAdminAutoStart: false)));
        }
        menu.Items.Add(MenuItem("退出", (_, _) => Shutdown()));

        menu.Opened += (_, _) =>
        {
            Island.App.Controls.FluentChrome.ApplyContextMenuTheme(menu, ResolvePalette());
            string cur = _island?.CurrentCompactView ?? _settings.CompactView;
            foreach (var (id, item) in viewEntries)
                item.IsChecked = cur == id;
            cycleItem.IsChecked = _settings.AutoCycleViews && !_settings.PetHoverOnly;
            notchItem.IsChecked = _settings.DecorNotch;
            lettersItem.IsChecked = _settings.DecorLetters;
            heroItem.IsChecked = _settings.ComboNumericHero;
            lockPosItem.IsChecked = _settings.PositionLocked;
            var cdSnap = _island?.CurrentCountdown ?? default;
            timerPauseItem.Header = Island.Core.Monitoring.I18n.T(cdSnap.IsPaused ? "继续" : "暂停");
            timerPauseItem.IsEnabled = cdSnap.IsActive;
            timerResetItem.IsEnabled = cdSnap.IsActive;
            timerAckItem.Visibility = cdSnap.IsFinished ? Visibility.Visible : Visibility.Collapsed;
            timerRestartItem.IsEnabled = cdSnap.State != Island.Core.Monitoring.CountdownState.Idle || _settings.LastTimerMinutes > 0;
            detachPetItem.Header = Island.Core.Monitoring.I18n.T(_settings.PetDetached ? "收回灵动岛" : "放到桌面");
            detachPetItem.IsChecked = _settings.PetDetached;
            string curLang = Island.Core.Monitoring.I18n.NormalizeSettingCode(_settings.Language);
            foreach (var (code, li) in langEntries)
            {
                if (code == "auto")
                    li.Header = Island.Core.Monitoring.I18n.GetLanguageChoices()[0].Label;
                li.IsChecked = curLang == code;
            }
        };
        return menu;
    }

    /// <summary>打开设置中心（全部设置项统一入口，可选直达指定分页如 "aiquota"）。</summary>
    private void ShowSettingsWindow(string initialPage = "appearance")
    {
        var palette = ResolvePalette();
        var win = new Island.App.Controls.SettingsWindow(_settings, palette, new Island.App.Controls.SettingsWindow.Host
        {
            SetTheme = SetTheme,
            SetLanguage = SetAppLanguage,
            SetEdge = SetEdge,
            SetPositionLocked = on => _island?.SetPositionLocked(on),
            ResetPosition = () => _island?.ResetPositionToTopCenter(),
            SetExpandMode = m => _island?.SetExpandMode(m),
            SetCompactView = v => _island?.SetCompactView(v),
            SetPetStyle = s => _island?.SetPetStyle(s),
            SetPetColor = c => _island?.SetPetColor(c),
            SetPetAccessory = a => _island?.SetPetAccessory(a),
            SetPetBubbleEnabled = on => _island?.SetPetBubbleEnabled(on),
            SetPetContextReactEnabled = on => _island?.SetPetContextReactEnabled(on),
            SetPetDetached = on => _island?.SetPetDetached(on, showWelcomeFeedback: !on),
            SetDesktopPetSize = sz => _island?.SetDesktopPetSize(sz),
            SetDesktopPetStroll = on => _island?.SetDesktopPetStroll(on),
            SetDesktopPetAlwaysOnTop = on => _island?.SetDesktopPetAlwaysOnTop(on),
            SetPetAutoCycle = on => _island?.SetPetAutoCycle(on),
            SetPetHoverOnly = on => _island?.SetPetHoverOnly(on),
            SetPetPhaseSeconds = sec => _island?.SetPetPhaseSeconds(sec),
            SetInfoPhaseSeconds = sec => _island?.SetInfoPhaseSeconds(sec),
            SetDecorNotch = on => _island?.SetDecorNotch(on),
            SetDecorLetters = on => _island?.SetDecorLetters(on),
            SetComboNumericHero = on => _island?.SetComboNumericHero(on),
            SetGlassReflection = m => _island?.SetGlassReflection(m),
            SetClipboardRetention = r => Services.ClipboardService.SetRetention(r),
            SetWeatherCity = c => _island?.SetWeatherCity(c),
            ShowDashSettings = () => _island?.ShowDashSettings(),
            ShowComboSettings = () => _island?.ShowComboSettings(),
            ShowMonitorSettings = () => _island?.ShowMonitorSettings(),
            ApplyItemFilters = () => _island?.ApplyItemFiltersExternal(),
            RestartAsAdmin = () => _ = RestartAsAdmin(enableAdminAutoStart: false),
            RestartAsAdminWithAutoStart = () => RestartAsAdmin(enableAdminAutoStart: true),
            SetClickThrough = on => _island?.SetClickThrough(on),
            SetMonitorInterval = ms => _island?.SetMonitorInterval(ms),
            SetPreferredNic = id => _island?.SetPreferredNic(id),
            GetHardwareSummary = () => _island?.GetHardwareSummary() ?? "",
            PromptCity = () => PromptCity(palette),
            AiQuota = _island?.AiQuota,
            AiSecrets = _island?.AiSecrets,
            ApplyAiQuotaConfig = () => _island?.ApplyAiQuotaConfig(),
            McpChanged = () => _island?.NotifyMcpChanged(),
            BehaviorOptionsChanged = () => _island?.NotifyBehaviorOptionsChanged(),
            NotificationError = () => _island?.NotificationError,
            ScheduleUpdate = (scriptPath, restartNow) =>
            {
                string? staged = Services.StartupService.StageUpdateScriptForAdmin(scriptPath, out string? stageErr);
                string? sha = staged is null ? null : Services.StartupService.ComputeFileSha256(staged);
                if (string.IsNullOrEmpty(staged) || string.IsNullOrEmpty(sha))
                {
                    WriteLog($"[{DateTime.Now}] [更新拒绝] 更新脚本校验或加固失败：{stageErr ?? "SHA-256 不可用"}\n");
                    return;
                }
                _pendingUpdateScript = staged;
                _pendingUpdateScriptSha256 = sha;
                if (restartNow)
                {
                    Shutdown();
                }
            },
            IsElevated = IsElevated(),
        }, initialPage);
        if (_island is { } island)
        {
            island.NotificationFailed += win.RefreshNotificationStatus;
            win.Closed += (_, _) => island.NotificationFailed -= win.RefreshNotificationStatus;
        }
        _island?.ResetTransientLockStates();
        win.ShowDialog();
    }

    private void WakeExistingOrExit()
    {
        if (!TryWakeRunningInstance())
        {
            System.Windows.MessageBox.Show(
                Island.Core.Monitoring.I18n.Pick("BrimPod 已在运行（可通过托盘图标管理）。", "BrimPod is already running (check system tray).", "BrimPod は既に実行中です（システムトレイを確認してください）。", "BrimPod 已在執行（可透過系統匣圖示管理）。"),
                Island.Core.Monitoring.I18n.BrandName,
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information,
                System.Windows.MessageBoxResult.OK, System.Windows.MessageBoxOptions.DefaultDesktopOnly);
        }
        Shutdown();
    }

    internal static bool IsElevated()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(id)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    /// <summary>以管理员重启时传给新实例的标记：--elevated-restart &lt;旧实例PID&gt;。</summary>
    private const string RestartFlag = "--elevated-restart";
    private const string EnableAdminAutoStartFlag = "--enable-admin-autostart";
    private const string NoTaskRelaunchFlag = "--no-task-relaunch";

    private static bool HasFlag(string[]? args, string flag)
    {
        if (args is null) return false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool TryHandleStartupModeCli(string[]? args, out int exitCode)
    {
        exitCode = 0;
        if (args is null || args.Length == 0) return false;

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--register-admin-autostart", StringComparison.OrdinalIgnoreCase))
            {
                string? err = StartupService.SetMode(StartupMode.AdminTask, elevated: IsElevated());
                exitCode = err is null ? 0 : 1;
                return true;
            }
            if (args[i].Equals("--mcp", StringComparison.OrdinalIgnoreCase))
            {
                exitCode = Island.Core.Monitoring.McpReadOnlyServer.RunStdioLoop(
                    isEnabled: () => { try { using var s = Settings.Load(); return s.McpEnabled; } catch { return false; } },
                    loadState: () => Island.Core.Monitoring.McpStateStore.Load());
                return true;
            }
            if (args[i].Equals("--init-language", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                string picked = Island.Core.Monitoring.I18n.NormalizeSettingCode(args[i + 1]);
                if (picked != "auto")
                {
                    try
                    {
                        using var s = Settings.Load();
                        if (Island.Core.Monitoring.I18n.NormalizeSettingCode(s.Language) == "auto"
                            && Island.Core.Monitoring.I18n.ResolveSetting(picked) != Island.Core.Monitoring.I18n.ResolveCulture(System.Globalization.CultureInfo.CurrentUICulture))
                        {
                            s.Language = picked;
                            s.Save();
                        }
                    }
                    catch { exitCode = 1; }
                }
                return true;
            }
            if (args[i].Equals("--set-startup-mode", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                string modeStr = args[i + 1].Trim().ToLowerInvariant();
                StartupMode? target = modeStr switch
                {
                    "admin" => StartupMode.AdminTask,
                    "standard" => StartupMode.StandardRunKey,
                    "disabled" or "off" or "none" => StartupMode.Disabled,
                    _ => null,
                };
                if (target is null) { exitCode = 2; return true; }
                string? err = StartupService.SetMode(target.Value, elevated: IsElevated());
                exitCode = err is null ? 0 : 1;
                return true;
            }
        }
        return false;
    }

    private static bool IsAnotherInstanceRunning()
    {
        try
        {
            using var existing = Mutex.OpenExisting(MutexName);
            return true;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            // 互斥体存在但属于高完整性（管理员）实例
            return true;
        }
    }

    private static bool WaitForAnotherInstance(int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (IsAnotherInstanceRunning()) return true;
            Thread.Sleep(60);
        }
        return false;
    }

    private static EventWaitHandle CreateCrossIntegrityRelaunchEvent()
    {
        try
        {
            var sec = new System.Security.AccessControl.EventWaitHandleSecurity();
            sec.AddAccessRule(new System.Security.AccessControl.EventWaitHandleAccessRule(
                new System.Security.Principal.SecurityIdentifier("S-1-5-18"),
                System.Security.AccessControl.EventWaitHandleRights.FullControl,
                System.Security.AccessControl.AccessControlType.Allow));
            sec.AddAccessRule(new System.Security.AccessControl.EventWaitHandleAccessRule(
                new System.Security.Principal.SecurityIdentifier("S-1-5-32-544"),
                System.Security.AccessControl.EventWaitHandleRights.FullControl,
                System.Security.AccessControl.AccessControlType.Allow));
            sec.AddAccessRule(new System.Security.AccessControl.EventWaitHandleAccessRule(
                new System.Security.Principal.SecurityIdentifier("S-1-5-11"),
                System.Security.AccessControl.EventWaitHandleRights.Modify | System.Security.AccessControl.EventWaitHandleRights.Synchronize,
                System.Security.AccessControl.AccessControlType.Allow));
            return System.Threading.EventWaitHandleAcl.Create(
                false, EventResetMode.AutoReset, RelaunchEventName, out _, sec);
        }
        catch
        {
            return new EventWaitHandle(false, EventResetMode.AutoReset, RelaunchEventName);
        }
    }

    /// <summary>
    /// 解析"我是被提权重启拉起来的"标记，返回旧实例的 PID（没有则 0）。
    /// 命令行参数在 exe 直跑模式下可用；内存加载模式用环境变量 ISLAND_ELEVATED_RESTART。
    /// </summary>
    private static int ParseRestartPid(string[]? args)
    {
        if (args is not null)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (!args[i].Equals(RestartFlag, StringComparison.OrdinalIgnoreCase)
                    && !args[i].Equals("--restart-pid", StringComparison.OrdinalIgnoreCase)) continue;
                if (i + 1 < args.Length && int.TryParse(args[i + 1], out int pid) && pid > 0) return pid;
                return 0;
            }
        }
        string? env = Environment.GetEnvironmentVariable("ISLAND_ELEVATED_RESTART");
        return int.TryParse(env, out int envPid) && envPid > 0 ? envPid : 0;
    }

    /// <summary>等某个进程真正退出（最多 timeoutMs 毫秒）。</summary>
    private static void WaitForProcessExit(int pid, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var p = System.Diagnostics.Process.GetProcessById(pid);
                if (p.HasExited) return;
            }
            catch (ArgumentException) { return; }   // 进程已不存在
            System.Threading.Thread.Sleep(100);
        }
    }

    /// <summary>以管理员重启：仅重启当前已验证的 BrimPod.exe，可选顺带注册免 UAC 管理员开机自启；返回是否成功拉起提权进程。</summary>
    private static bool RestartAsAdmin(bool enableAdminAutoStart = false)
    {
        try
        {
            int myPid = Environment.ProcessId;
            string extra = enableAdminAutoStart ? $" {EnableAdminAutoStartFlag}" : "";
            string? targetExe = StartupService.ExePath;
            if (!string.IsNullOrEmpty(targetExe) && File.Exists(targetExe))
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = targetExe,
                    UseShellExecute = true,
                    Verb = "runas",
                    Arguments = $"{RestartFlag} {myPid}{extra}",
                };
                System.Diagnostics.Process.Start(psi);
                Current?.Shutdown();
                return true;
            }
            System.Windows.MessageBox.Show("当前以脚本内存加载模式运行：请使用仓库根目录的 start-admin.ps1 以管理员身份启动。", Island.Core.Monitoring.I18n.BrandName);
            return false;
        }
        catch
        {
            // 用户取消 UAC：保持当前实例
            return false;
        }
    }

    private void SetAppLanguage(string code)
    {
        string norm = Island.Core.Monitoring.I18n.NormalizeSettingCode(code);
        _settings.Language = norm;
        _settings.RequestSave();
        Island.Core.Monitoring.I18n.SetLanguage(norm);
    }

    private void OnAppLanguageChanged()
    {
        Dispatcher.BeginInvoke(() =>
        {
            Services.DeviceService.RefreshLocalizedLabels();
            _tray?.UpdateToolTip($"{Island.Core.Monitoring.I18n.BrandName} v{Settings.AppVersion} · {Island.Core.Monitoring.I18n.T("桌面灵动岛")}");
            _island?.ApplyLanguage();
            if (_menu is not null) FluentChrome.LocalizeTree(_menu);
        });
    }

    private System.Windows.Controls.MenuItem MenuItem(string header, RoutedEventHandler click)
    {
        var item = new System.Windows.Controls.MenuItem { Header = header };
        item.Click += click;
        return item;
    }

    /// <summary>自定义城市输入对话框（无边框圆角 Bento 迷你对话框，支持中文/英文城市名）。</summary>
    private static string? PromptCity(Island.App.Themes.Palette p)
    {
        var win = new System.Windows.Window
        {
            Width = 348, Height = 192,
            WindowStartupLocation = System.Windows.WindowStartupLocation.CenterScreen,
            Topmost = true,
        };
        var hint = new System.Windows.Controls.TextBlock
        {
            Text = "输入中文或英文城市名（如：成都 / Hangzhou）",
            FontSize = 11.5,
            Foreground = Island.App.Controls.RenderKit.BrushOf(p.TextDim),
            Margin = new Thickness(16, 12, 16, 6),
        };
        var tb = new System.Windows.Controls.TextBox
        {
            Height = 32, FontSize = 13.5,
            Background = System.Windows.Media.Brushes.Transparent,
            Foreground = Island.App.Controls.RenderKit.BrushOf(p.Text),
            CaretBrush = Island.App.Controls.RenderKit.BrushOf(p.Accent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(8, 5, 8, 5),
        };
        var tbWrap = new System.Windows.Controls.Border
        {
            CornerRadius = new CornerRadius(8),
            Background = Island.App.Controls.RenderKit.Faint(p.SurfaceAlt, p.IsDark ? 0.85 : 0.95),
            BorderBrush = Island.App.Controls.RenderKit.Faint(p.Track, 0.75),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(16, 0, 16, 8),
            Child = tb,
        };
        string? result = null;
        var cancel = Island.App.Controls.FluentChrome.PillButton("取消", p);
        cancel.Width = 74;
        cancel.Margin = new Thickness(0, 0, 8, 0);
        cancel.IsCancel = true;
        cancel.Click += (_, _) => win.Close();

        var ok = Island.App.Controls.FluentChrome.PillButton("确定", p, primary: true);
        ok.Width = 78;
        ok.IsDefault = true;
        ok.Click += (_, _) =>
        {
            string t = tb.Text.Trim();
            if (t.Length > 0) { result = t; win.Close(); }
            else tb.Focus();
        };

        var footer = new System.Windows.Controls.StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
        };
        footer.Children.Add(cancel);
        footer.Children.Add(ok);

        var body = new System.Windows.Controls.StackPanel();
        body.Children.Add(hint);
        body.Children.Add(tbWrap);

        Island.App.Controls.FluentChrome.ApplyBentoWindow(win, "自定义天气城市", p, body, footer, resizable: false);
        win.Loaded += (_, _) => tb.Focus();
        win.ShowDialog();
        return result;
    }

    private void SetTheme(string theme)
    {
        _settings.Theme = theme;
        _settings.Save();
        _island?.ApplyThemeExternal();
    }

    private void SetEdge(string edge)
    {
        _settings.Edge = edge;
        _settings.TaskbarDocked = false;
        _settings.Save();
        _island?.RepositionExternal();
    }

    private static int RunSelfTest()
    {
        var checks = new List<(string Name, bool Ok)>();
        void Assert(string name, bool ok) => checks.Add((name, ok));
        try
        {
            Assert("whitelist-match", Island.Core.Monitoring.WindowPolicy.MatchesProcessWhitelist("Chrome", "code.exe, chrome.exe"));
            Assert("avoid-buttons-shift", Island.Core.Monitoring.WindowPolicy.ComputeButtonAvoidOffset(1700, 220, 6, 36, 0, 1920, 1920, 0, true).OffsetX < 0);
            var tb = Island.Core.Monitoring.WindowPolicy.ComputeTaskbarSlot("right", 200, 32, 1200, 1600, 1032, 48, 0, 1920, 1032);
            Assert("taskbar-slot-fit", tb.DockedInTaskbar && !tb.FallbackToWorkArea);
            var tbFb = Island.Core.Monitoring.WindowPolicy.ComputeTaskbarSlot("right", 200, 32, 1200, 1280, 1032, 48, 0, 1920, 1032);
            Assert("taskbar-slot-fallback", !tbFb.DockedInTaskbar && tbFb.FallbackToWorkArea);
            var gaps = Services.TaskbarDockService.DetectPrimaryGaps(1.0);
            Assert("taskbar-detect-safe", gaps.TaskbarRect.Width >= 0);
            var mm = Island.Core.Monitoring.Translator.ParseMyMemoryJson("{\"responseData\":{\"translatedText\":\"你好\"}}");
            Assert("translator-parse", mm.Success && mm.Text == "你好");
            bool ok = checks.TrueForAll(c => c.Ok);
            string summary = string.Join("; ", checks.ConvertAll(c => $"{c.Name}={(c.Ok ? "PASS" : "FAIL")}"));
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyIsland");
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "self-test.log"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {(ok ? "PASS" : "FAIL")}: {summary}\n");
            }
            catch { }
            return ok ? 0 : 1;
        }
        catch (Exception ex)
        {
            LogException(ex);
            return 1;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _exiting = true;
        _relaunchListener?.Unregister(null);
        _relaunchEvent?.Dispose();
        _tray?.Dispose();
        _settings?.Save();
        _settings?.Dispose();
        if (!string.IsNullOrEmpty(_pendingUpdateScript) && !string.IsNullOrEmpty(_pendingUpdateScriptSha256) && File.Exists(_pendingUpdateScript))
        {
            try
            {
                bool reparse = (File.GetAttributes(_pendingUpdateScript) & FileAttributes.ReparsePoint) != 0;
                string? dir = Path.GetDirectoryName(_pendingUpdateScript);
                bool aclOk = !IsElevated()
                    || (!string.IsNullOrEmpty(dir)
                        && Services.StartupService.HasAdminOnlyWriteAcl(dir)
                        && Services.StartupService.HasAdminOnlyWriteFileAcl(_pendingUpdateScript));
                string? actualSha = reparse ? null : Services.StartupService.ComputeFileSha256(_pendingUpdateScript);
                if (!reparse && aclOk && string.Equals(actualSha, _pendingUpdateScriptSha256, StringComparison.OrdinalIgnoreCase))
                {
                    string powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                    using var updater = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(powershell)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        ArgumentList = { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", _pendingUpdateScript },
                    });
                }
                else
                {
                    WriteLog($"[{DateTime.Now}] [更新中止] 退出前更新脚本安全复核未通过（reparse={reparse}, aclOk={aclOk}）。\n");
                }
            }
            catch (Exception ex) { LogException(ex); }
        }
        if (_mutex is not null)
        {
            if (_firstInstance)
            {
                try { _mutex.ReleaseMutex(); } catch { }
            }
            _mutex.Dispose();
            _mutex = null;
        }
        base.OnExit(e);
    }
}
