using Avalonia;
using System.Runtime.InteropServices;

namespace Island.Avalonia;

internal static class Program
{
    private static FileStream? _instanceLock;

    [STAThread]
    public static void Main(string[] args)
    {
        // 只读本地 MCP 与无头自动化自检模式：不抢用户实例锁、不污染真实配置目录、不启动图形窗口
        foreach (string a in args)
        {
            if (a.Equals("--mcp", StringComparison.OrdinalIgnoreCase))
            {
                Environment.ExitCode = Island.Core.Monitoring.McpReadOnlyServer.RunStdioLoop(
                    isEnabled: () => { try { using var s = Island.App.Services.Settings.Load(); return s.McpEnabled; } catch { return false; } },
                    loadState: () => Island.Core.Monitoring.McpStateStore.Load());
                return;
            }
            if (a.Equals("--self-test", StringComparison.OrdinalIgnoreCase))
            {
                Environment.ExitCode = RunSelfTest();
                return;
            }
        }

        // 先获取单实例锁再轮转日志：已被占用则静默退出(0)，建锁异常则 Fail-Closed 非零退出(1)，绝不放行多实例
        if (!SingleInstanceGuard.TryAcquire(null, out _instanceLock, out bool isContention, out string? lockErr))
        {
            if (isContention)
            {
                Console.Error.WriteLine("[startup] 已有 BrimPod 实例在运行，本次启动退出。");
                return;
            }
            Console.Error.WriteLine($"[startup] 单实例锁创建失败，安全退出以防多实例状态竞争: {lockErr}");
            Environment.ExitCode = 1;
            return;
        }
        // 日志落盘：代码里有 31 处 Console.Error 诊断点（DDC 失败原因 / 热键注册 / 布局告警），
        // 但 .app 双击启动时 stderr 无人接收 → 用户报障时无现场。重定向到固定文件，滚动保留 3 份。
        RedirectLogs();
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Console.Error.WriteLine($"[fatal] UnhandledException: {e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Console.Error.WriteLine($"[task] UnobservedTaskException: {e.Exception}");
            e.SetObserved();
        };
        WakeDisplays();               // 必须在 Avalonia 初始化之前
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            try { _instanceLock?.Dispose(); } catch { }
        }
    }

    private static int RunSelfTest()
    {
        string root = Path.Combine(Path.GetTempPath(), $"brimpod-av-selftest-{Environment.ProcessId}-{Guid.NewGuid():N}");
        string? prevTrafficDir = Island.Core.Monitoring.NetworkTrafficLedger.DirectoryOverride;
        string? prevPetDir = Island.Core.Monitoring.PetCompanionStore.DirectoryOverride;
        var savedLang = Island.Core.Monitoring.I18n.Current;
        var results = new List<(string Name, bool Ok)>();
        void Assert(string name, bool ok) => results.Add((name, ok));

        try
        {
            Directory.CreateDirectory(root);

            // 1) Avalonia AppBuilder 装配校验（验证运行时程序集与 Skia 配置在当前架构可正常解析，不触发 GUI 窗口）
            var appBuilder = BuildAvaloniaApp();
            Assert("avalonia-builder", appBuilder is not null);

            // 2) 单实例锁守卫：正常独占、二次竞争拦截、坏路径 Fail-Closed、释放后重获
            string lockDir = Path.Combine(root, "lock");
            bool firstOk = SingleInstanceGuard.TryAcquire(lockDir, out var h1, out bool c1, out _);
            bool secondOk = SingleInstanceGuard.TryAcquire(lockDir, out var h2, out bool c2, out _);
            h2?.Dispose();
            h1?.Dispose();
            bool reacquireOk = SingleInstanceGuard.TryAcquire(lockDir, out var h3, out _, out _);
            h3?.Dispose();
            string fileAsDir = Path.Combine(root, "not-a-dir.bin");
            File.WriteAllText(fileAsDir, "x");
            bool badPathOk = SingleInstanceGuard.TryAcquire(fileAsDir, out var hBad, out bool cBad, out _);
            hBad?.Dispose();
            Assert("single-instance-guard", firstOk && !c1 && !secondOk && c2 && reacquireOk && !badPathOk && !cBad);

            // 3) 凭据存储：命令转义与无系统钥匙串回退零明文文件校验
            string secDir = Path.Combine(root, "secrets-mem");
            var memSecrets = new MacSecretStore(secDir, forceSessionOnly: true);
            memSecrets.Set("token-k", "sk-secret-self-test");
            bool memRoundTrip = memSecrets.Get("token-k") == "sk-secret-self-test" && memSecrets.Has("token-k");
            bool noPlainFiles = !Directory.Exists(secDir) || !Directory.EnumerateFileSystemEntries(secDir).Any();
            memSecrets.Delete("token-k");
            string batchCmd = MacSecretStore.FormatSecurityBatchAddCommand("svc", "acc\"1", "sk-secret");
            Assert("secret-store-no-plaintext", memRoundTrip && noPlainFiles && !memSecrets.Has("token-k")
                && !batchCmd.Contains("sk-secret", StringComparison.Ordinal));

            // 4) 剪贴板持久化（共享 SharedClipHistoryStore）：并发串行保存 + 分类器 + 常驻 + session 清空
            string clipDir = Path.Combine(root, "clips");
            using (var store = new Island.Core.Monitoring.SharedClipHistoryStore(clipDir))
            {
                store.SetRetention("7d");
                for (int i = 0; i < 6; i++)
                    store.InsertCapturedText($"clip-{i}", DateTime.Now.AddSeconds(i));
                var tasks = Enumerable.Range(0, 12).Select(idx => Task.Run(() =>
                {
                    store.InsertCapturedText($"concurrent-{idx}", DateTime.Now.AddSeconds(10 + idx));
                    store.Save("7d");
                })).ToArray();
                Task.WaitAll(tasks);
                bool flushed = store.FlushAndSave("7d", 3000);
                bool noTmp = !Directory.EnumerateFiles(clipDir, "*.tmp.*", SearchOption.AllDirectories).Any();
                using var reader = new Island.Core.Monitoring.SharedClipHistoryStore(clipDir);
                reader.Load("7d");
                Assert("clip-store-concurrent-save", flushed && noTmp && reader.Items.Count > 0);

                bool classifyOk =
                    Island.Core.Monitoring.SharedClipClassifier.Classify("https://example.com/docs") == Island.Core.Monitoring.SharedClipKind.Link
                    && Island.Core.Monitoring.SharedClipClassifier.Classify("#0A84FF") == Island.Core.Monitoring.SharedClipKind.Color
                    && Island.Core.Monitoring.SharedClipClassifier.Classify("public static void Main() { }") == Island.Core.Monitoring.SharedClipKind.Code
                    && Island.Core.Monitoring.SharedClipClassifier.Classify("hello island") == Island.Core.Monitoring.SharedClipKind.Text;
                var firstItem = reader.Items[0];
                reader.TogglePin(firstItem.Text, firstItem.At);
                bool pinOk = reader.Items[0].Pinned;
                Assert("shared-clip-store", classifyOk && pinOk && reader.Items.Count <= Island.Core.Monitoring.SharedClipRetention.DefaultMaxCount);

                store.FlushAndSave("session", 3000);
                Assert("clip-store-session-wipe", !Directory.Exists(clipDir));
            }

            // 5) 跨平台核心策略（自由拖动磁吸、窗口策略、流量账本、四语言 I18n）
            var snap = Island.Core.Monitoring.DockDragPolicy.ResolveDropPlacement(500, 10, 200, 36, 0, 0, 1920, 1080);
            Assert("dock-edge-snap", snap.Edge == "top");
            Assert("window-whitelist", Island.Core.Monitoring.WindowPolicy.MatchesProcessWhitelist("Safari", "code, safari"));

            string trafficDir = Path.Combine(root, "traffic");
            Island.Core.Monitoring.NetworkTrafficLedger.DirectoryOverride = trafficDir;
            var ledger = new Island.Core.Monitoring.NetworkTrafficLedger();
            ledger.Record(1024, 512, 100, 50, new[] { new Island.Core.Monitoring.AdapterTrafficDelta("en0", "Wi-Fi", "wifi", true, 1024, 512) });
            var ts = ledger.BuildSnapshot(Array.Empty<Island.Core.Monitoring.AppTrafficStat>(), true);
            Assert("traffic-ledger", ts.TodayDown == 1024 && ts.TodayUp == 512);

            Island.Core.Monitoring.I18n.SetLanguage("en");
            string en = Island.Core.Monitoring.SharedClipRetention.RetentionLabel("7d");
            Island.Core.Monitoring.I18n.SetLanguage("ja");
            string ja = Island.Core.Monitoring.SharedClipRetention.RetentionLabel("7d");
            Assert("i18n-live", en == "Keep 7 Days" && ja == "7日間保持");

            // 6) AirPods BLE 解析与多部件格式化
            byte[] airPodsPayload = new byte[27];
            airPodsPayload[0] = 0x07; // Proximity Pairing
            airPodsPayload[1] = 0x19; // Min length
            airPodsPayload[3] = 0x0E; // AirPods Pro (0x0E20)
            airPodsPayload[4] = 0x20;
            airPodsPayload[5] = 0x20; // bit5=1 -> not flipped
            airPodsPayload[6] = 0x89; // secondary(R)=8(80%), primary(L)=9(90%)
            airPodsPayload[7] = 0x47; // chargeFlags=0x4(case charging), case=7(70%)
            bool apParsed = Island.Core.Monitoring.AirPodsBleParser.TryParse(
                Island.Core.Monitoring.AirPodsBleParser.AppleCompanyId, airPodsPayload, out var apReading);
            string apSub = Island.Core.Monitoring.AirPodsBleParser.FormatPartsSubtitle(apReading, "L", "R", "Case");
            byte[] airPodsPartial = (byte[])airPodsPayload.Clone();
            airPodsPartial[6] = 0xF9; // R unavailable (0x0F), L=90%
            bool apPartialOk = Island.Core.Monitoring.AirPodsBleParser.TryParse(0x004C, airPodsPartial, out var apPartial);
            Assert("airpods-ble-parser", apParsed && apReading is not null
                && apReading.ModelName == "AirPods Pro"
                && apReading.LeftPercent == 90 && apReading.RightPercent == 80 && apReading.CasePercent == 70
                && apReading.CaseCharging && !apReading.LeftCharging
                && apSub == "L 90% · R 80% · Case 70%⚡"
                && apPartialOk && apPartial is not null && apPartial.LeftPercent == 90 && apPartial.RightPercent is null);

            // 7) 倒计时/番茄钟确定性状态机（注入时钟，零睡眠）
            long fakeNowMs = 10_000;
            var timer = new Island.Core.Monitoring.CountdownTimerEngine(() => fakeNowMs);
            bool started = timer.StartMinutes(5);
            fakeNowMs += 60_000;
            bool paused = timer.Pause();
            fakeNowMs += 120_000; // 暂停期间不流失时间
            bool resumed = timer.Resume();
            fakeNowMs += 240_000; // 剩余 4 分钟全部走完
            var fin1 = timer.PollTick();
            var fin2 = timer.PollTick();
            var restarted = timer.RestartLast();
            var acked = timer.Acknowledge();
            Assert("countdown-timer-engine", started && paused && resumed
                && fin1.IsFinished && fin1.JustFinished
                && fin2.IsFinished && !fin2.JustFinished
                && restarted.IsRunning && restarted.TotalDuration == TimeSpan.FromMinutes(5)
                && acked.State == Island.Core.Monitoring.CountdownState.Idle);

            // 8) 农历月历与法定节假日倒计时引擎
            var grid = Island.Core.Monitoring.LunarCalendarEngine.BuildMonthGrid(2026, 2, new DateTime(2026, 2, 17));
            var cny = Island.Core.Monitoring.LunarCalendarEngine.GetDayInfo(new DateTime(2026, 2, 17), true, new DateTime(2026, 2, 17));
            var qingming = Island.Core.Monitoring.LunarCalendarEngine.GetNextHolidayCountdown(new DateTime(2026, 4, 1));
            string gz2026 = Island.Core.Monitoring.LunarCalendarEngine.FormatGanZhiYear(2026);
            Assert("lunar-calendar-engine", grid.Days.Count == 42
                && gz2026 == "丙午马年"
                && cny.IsToday && cny.IsHoliday && cny.BadgeText == "休" && cny.FestivalName == "春节"
                && qingming is not null && qingming.Name == "清明节" && qingming.DaysRemaining == 3);

            // 9) 顶部胶囊避让浏览器/WPS 标签栏策略
            bool isChrome = Island.Core.Monitoring.WindowPolicy.IsBrowserOrWpsProcess("Google Chrome.app");
            var avoidHit = Island.Core.Monitoring.WindowPolicy.ComputeTopBarAvoidOffset(
                "Google Chrome", capsuleLeft: 200, capsuleWidth: 220, capsuleTop: 4, capsuleHeight: 36,
                workLeft: 0, workRight: 1920, windowLeft: 0, windowRight: 1920, windowTop: 0,
                windowNearTop: true, tabStripRight: 900);
            var avoidMiss = Island.Core.Monitoring.WindowPolicy.ComputeTopBarAvoidOffset(
                "Finder", capsuleLeft: 200, capsuleWidth: 220, capsuleTop: 4, capsuleHeight: 36,
                workLeft: 0, workRight: 1920, windowLeft: 0, windowRight: 1920, windowTop: 0,
                windowNearTop: true);
            Assert("top-bar-tab-avoid", isChrome && avoidHit.Shifted && avoidHit.Kind == Island.Core.Monitoring.BrowserTabAvoidKind.ChromiumBrowser
                && !avoidMiss.Shifted);

            // 10) macOS IME/CapsLock 轻提示格式化与非 macOS 安全 no-op
            Island.Core.Monitoring.I18n.SetLanguage("zh-CN");
            var imeZh = MacImeWatcher.FormatImeToast("com.apple.inputmethod.SCIM.ITABC", "简体拼音");
            var imeEn = MacImeWatcher.FormatImeToast("com.apple.keylayout.ABC", "ABC");
            var capsOn = MacImeWatcher.FormatCapsToast(true);
            using (var watcher = new MacImeWatcher())
            {
                watcher.SetEnabled(false);
            }
            Assert("mac-ime-watcher", imeZh.Badge == "中" && imeZh.Highlight
                && imeEn.Badge == "英" && !imeEn.Highlight
                && capsOn.Badge == "CAPS ON" && capsOn.Highlight);

            // 11) 虚拟宠物伙伴核心：心情优先级、配饰解锁、悬停轻抚、隔离持久化与 PetFaceAv 状态联动
            string petDir = Path.Combine(root, "pet");
            Island.Core.Monitoring.PetCompanionStore.DirectoryOverride = petDir;
            double petNow = 100.0;
            var petDate = new DateOnly(2026, 12, 29);
            var petEngine = new Island.Core.Monitoring.PetCompanionEngine(() => petNow, () => petDate);
            var snapMusic = petEngine.UpdateContext(
                new Island.Core.Monitoring.PetContextInput(50, 0, true, false, false, 80, false, 14),
                contextReactEnabled: true, bubbleEnabled: true, configuredAccessory: "auto");
            var snapFocus = petEngine.UpdateContext(
                new Island.Core.Monitoring.PetContextInput(50, 0, true, true, false, 80, false, 14),
                contextReactEnabled: true, bubbleEnabled: true, configuredAccessory: "crown");
            var snapHot = petEngine.UpdateContext(
                new Island.Core.Monitoring.PetContextInput(92, 0, true, true, false, 15, false, 14),
                contextReactEnabled: true, bubbleEnabled: true, configuredAccessory: "sprout");
            var strokeRes = petEngine.TriggerAction(Island.Core.Monitoring.PetActionKind.PetStroke);
            var snapPurr = petEngine.GetSnapshot(bubbleEnabled: true, configuredAccessory: "bow");

            var hoverDet = new Island.Core.Monitoring.HoverPettingDetector();
            bool petTrig = hoverDet.RecordMove(10, 16, 1.0)
                || hoverDet.RecordMove(28, 16, 1.1)
                || hoverDet.RecordMove(12, 16, 1.2)
                || hoverDet.RecordMove(30, 16, 1.3);
            bool petCooldownBlocked = hoverDet.RecordMove(10, 16, 1.4)
                || hoverDet.RecordMove(30, 16, 1.5)
                || hoverDet.RecordMove(10, 16, 1.6);

            bool petStoreOk;
            using (var petStore = new Island.Core.Monitoring.PetCompanionStore())
            {
                bool saved = petStore.FlushAndSave(petEngine, 2000);
                var reloaded = new Island.Core.Monitoring.PetCompanionEngine(() => petNow, () => petDate);
                petStore.LoadInto(reloaded);
                var reSnap = reloaded.GetSnapshot(bubbleEnabled: true, configuredAccessory: "sprout");
                File.WriteAllText(petStore.FilePath, "{corrupt-json");
                var corruptFallback = petStore.Load();
                petStoreOk = saved && reSnap.Affinity == snapPurr.Affinity && reSnap.TotalPets == 1
                    && corruptFallback.Affinity == 0;
            }

            var petFace = new PetFaceAv
            {
                CompanionMood = snapPurr.EffectiveMood,
                EffectiveAccessory = snapPurr.EffectiveAccessory,
                PurrIntensity = snapPurr.PurrIntensity,
                CelebrateIntensity = 0,
                PeekIntensity = 0,
            };
            bool petFaceOk = petFace.CompanionMood == "purr"
                && petFace.EffectiveAccessory == "bow"
                && petFace.IsActiveAnimation(new Point(999, 999), near: false);
            petFace.CompanionMood = "default";
            petFace.PurrIntensity = 0;

            Assert("pet-companion-core",
                snapMusic.EffectiveMood == "music" && snapMusic.EffectiveAccessory == "headphones"
                && snapFocus.EffectiveMood == "focus" && snapFocus.EffectiveAccessory == "none"
                && snapHot.EffectiveMood == "hot" && snapHot.EffectiveAccessory == "sprout"
                && strokeRes.AffinityGained && snapPurr.EffectiveMood == "purr" && snapPurr.Bubble.Active
                && petTrig && !petCooldownBlocked
                && petStoreOk && petFaceOk);

            // 12) 桌面独立悬浮宠物策略、散步引擎与透明背景模式自检
            var work = new Island.Core.Monitoring.DockRect(0, 24, 1920, 1020);
            var sDims = Island.Core.Monitoring.DesktopPetPolicy.GetDimensions("small");
            var mDims = Island.Core.Monitoring.DesktopPetPolicy.GetDimensions("medium");
            var lDims = Island.Core.Monitoring.DesktopPetPolicy.GetDimensions("large");
            bool sizeApiOk = Island.Core.Monitoring.DesktopPetPolicy.NormalizeSize("INVALID") == "medium"
                && sDims.WindowW < mDims.WindowW && mDims.WindowW < lDims.WindowW
                && Island.Core.Monitoring.DesktopPetPolicy.GetSizeLabel("small") == "小号"
                && Island.Core.Monitoring.DesktopPetPolicy.GetSizeLabel("medium") == "中号"
                && Island.Core.Monitoring.DesktopPetPolicy.GetSizeLabel("large") == "大号";
            var placed = Island.Core.Monitoring.DesktopPetPolicy.ResolvePlacement(double.NaN, 1.5, work, mDims);
            bool placeOk = placed.Left >= work.Left && placed.Left + mDims.WindowW <= work.Right
                && placed.Top >= work.Top && placed.Top + mDims.WindowH <= work.Bottom;
            var bottomSnap = Island.Core.Monitoring.DesktopPetPolicy.SnapFromDrag(
                500, work.Bottom - mDims.WindowH - 12, work, mDims);
            bool snapOk = bottomSnap.PerchedBottom && Math.Abs(bottomSnap.NormY - 1.0) < 1e-6
                && Math.Abs(bottomSnap.Top - (work.Bottom - mDims.WindowH)) < 1e-6;
            var capRect = new Island.Core.Monitoring.DockRect(800, 0, 220, 36);
            bool dockZoneOk = Island.Core.Monitoring.DesktopPetPolicy.IsInDockBackZone(910, 50, capRect)
                && !Island.Core.Monitoring.DesktopPetPolicy.IsInDockBackZone(200, 500, capRect)
                && !Island.Core.Monitoring.DesktopPetPolicy.IsInDockBackZone(910, 20, default);
            bool detachGateOk = Island.Core.Monitoring.DesktopPetPolicy.ShouldDetachFromCollapsed(true, true, 20)
                && !Island.Core.Monitoring.DesktopPetPolicy.ShouldDetachFromCollapsed(false, true, 40)
                && Island.Core.Monitoring.DesktopPetPolicy.ShouldDetachFromSubView(26, false)
                && Island.Core.Monitoring.DesktopPetPolicy.ShouldDetachFromSubView(4, true)
                && Island.Core.Monitoring.DesktopPetPolicy.ResolveEffectiveCompactView("pet", "clock", true) == "clock"
                && Island.Core.Monitoring.DesktopPetPolicy.ResolveEffectiveCompactView("pet", "pet", true) == "combo"
                && Island.Core.Monitoring.DesktopPetPolicy.ResolveEffectiveCompactView("pet", "clock", false) == "pet";

            var stroll = new Island.Core.Monitoring.DesktopPetStrollEngine(() => 0.0);
            double strollX = 400;
            bool walked = false;
            for (int i = 0; i < 90; i++)
            {
                var stStep = stroll.Step(0.1, strollX, mDims.WindowW, work.Left, work.Right,
                    enabled: true, paused: false, isCalmMood: true);
                strollX += stStep.DeltaX;
                if (stStep.IsWalking && Math.Abs(stStep.DeltaX) > 0.01) walked = true;
            }
            var pausedStep = stroll.Step(0.1, strollX, mDims.WindowW, work.Left, work.Right,
                enabled: true, paused: true, isCalmMood: true);
            bool strollOk = walked && !pausedStep.IsWalking && Math.Abs(pausedStep.DeltaX) < 1e-9
                && strollX >= work.Left && strollX + mDims.WindowW <= work.Right;

            var transFace = new PetFaceAv { TransparentBackdrop = true };
            bool transFaceOk = transFace.TransparentBackdrop;

            Assert("desktop-pet-policy",
                sizeApiOk && placeOk && snapOk && dockZoneOk && detachGateOk && strollOk && transFaceOk);

            // 13) DDC VCP 20（色温预设）与 VCP 141（静音）走原始绝对值模式，VCP 16（亮度）走百分比模式
            var argsVcp20 = DisplayControl.FormatDdcSetArgs(7, "uuid-1", DisplayControl.VcpColorTempPreset, 12);
            var argsMute = DisplayControl.FormatDdcSetArgs(7, "uuid-1", DisplayControl.VcpMute, 1);
            var argsBri = DisplayControl.FormatDdcSetArgs(7, "uuid-1", DisplayControl.VcpBrightness, 75);
            Assert("ddc-vcp20-raw-mode",
                argsVcp20.SequenceEqual(new[] { "set", "7", "uuid-1", "20", "12" })
                && argsMute.SequenceEqual(new[] { "set", "7", "uuid-1", "141", "1" })
                && argsBri.SequenceEqual(new[] { "set", "7", "uuid-1", "16", "p", "75" }));

            // 14) macOS IOKit 外部供电状态判定（含满电/优化充电未充电但仍接 AC Power 的场景）
            Assert("battery-ac-power-state",
                MacSampler.IsExternalPowerState(charging: false, powerSourceState: "AC Power")
                && MacSampler.IsExternalPowerState(charging: true, powerSourceState: "Battery Power")
                && !MacSampler.IsExternalPowerState(charging: false, powerSourceState: "Battery Power")
                && !MacSampler.IsExternalPowerState(charging: false, powerSourceState: null));

            // 15) PetFaceCoreState：celebrate / peek / focus 视线阻尼与远距静置弹簧落定
            double coreNow = 10.0;
            var corePet = new Island.Core.Monitoring.PetFaceCoreState(() => coreNow, () => 14);
            corePet.React("celebrate");
            bool celOk = corePet.CurrentMood(coreNow, false) == "celebrate";
            corePet.React("peek");
            corePet.PeekIntensity = 0.8;
            corePet.Step(0, 0, false, dtOverride: 0.02);
            bool peekOk = corePet.CurrentMood(coreNow, false) == "peek" && corePet.Ey.Target < 0;
            corePet.PeekIntensity = 0;
            coreNow += 2.0;
            corePet.CompanionMood = "focus";
            corePet.Step(90, 60, false, dtOverride: 0.02);
            bool focusOk = Math.Abs(corePet.Ex.Target - 0.45) < 1e-6 && Math.Abs(corePet.Ey.Target - 0.45) < 1e-6;
            corePet.CompanionMood = "default";
            // 远距无交互推进步进，等待瞬态与眨眼/扫视结束后弹簧完全落定（AtRest）
            bool settled = false;
            for (int step = 0; step < 300; step++)
            {
                coreNow += 0.04;
                corePet.Step(999, 999, false, dtOverride: 0.04);
                if (corePet.Ex.AtRest && corePet.Ey.AtRest && corePet.Wide.AtRest && corePet.Squash.AtRest
                    && !corePet.IsActiveAnimation(999, 999, false))
                {
                    settled = true;
                    break;
                }
            }
            Assert("pet-face-core", celOk && peekOk && focusOk && settled);

            // 16) NettopTrafficTracker：已退出 PID 立即回收与 PID 复用防串账
            var tracker = new Island.Core.Monitoring.NettopTrafficTracker();
            tracker.Update(",bytes_in,bytes_out,\nSafari.101,1000,500,\nChrome.202,2000,1000,\n", 0);
            int activeR1 = tracker.ActivePidCountForTest;
            var r2 = tracker.Update(",bytes_in,bytes_out,\nSafari.101,3000,1500,\n", 2.0);
            int activeR2 = tracker.ActivePidCountForTest;
            var safariR2 = r2.FirstOrDefault(a => a.Name == "Safari");
            var r3 = tracker.Update(",bytes_in,bytes_out,\ncurl.101,500,100,\n", 2.0);
            int retiredR3 = tracker.RetiredNameCountForTest;
            var curlR3 = r3.FirstOrDefault(a => a.Name == "curl");
            var safariR3 = r3.FirstOrDefault(a => a.Name == "Safari");
            Assert("nettop-pid-retire",
                activeR1 == 2 && activeR2 == 1
                && safariR2 is not null && safariR2.SessionDown == 2000 && safariR2.SessionUp == 1000
                && retiredR3 >= 1
                && (curlR3 is null || (curlR3.SessionDown == 0 && curlR3.SessionUp == 0))
                && safariR3 is not null && safariR3.SessionDown == 2000);

            bool allOk = results.TrueForAll(r => r.Ok);
            string summary = string.Join(", ", results.Select(r => $"{r.Name}:{(r.Ok ? "PASS" : "FAIL")}"));
            if (allOk)
            {
                Console.WriteLine($"[self-test] PASS ({results.Count}/{results.Count}) — {summary}");
                return 0;
            }
            Console.Error.WriteLine($"[self-test] FAIL — {summary}");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[self-test] EXCEPTION: {ex}");
            return 1;
        }
        finally
        {
            Island.Core.Monitoring.NetworkTrafficLedger.DirectoryOverride = prevTrafficDir;
            Island.Core.Monitoring.PetCompanionStore.DirectoryOverride = prevPetDir;
            Island.Core.Monitoring.I18n.SetLanguage(savedLang.ToString());
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private const long MaxLogBytes = 2 * 1024 * 1024;

    /// <summary>stderr + stdout → macOS: ~/Library/Logs/MyIsland/app.log；其它平台: LocalAppData/MyIsland/avalonia.log。</summary>
    private static void RedirectLogs()
    {
        try
        {
            string dir = OperatingSystem.IsMacOS()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Logs", "MyIsland")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyIsland");
            Directory.CreateDirectory(dir);
            RestrictUnixOwner(dir, isDir: true);
            string log = Path.Combine(dir, OperatingSystem.IsMacOS() ? "app.log" : "avalonia.log");
            RotateLogFiles(log);
            var writer = TextWriter.Synchronized(new CappedLogWriter(log, MaxLogBytes));
            Console.SetError(writer);
            Console.SetOut(writer);
            Console.Error.WriteLine($"[log] === BrimPod 启动 {DateTime.Now:yyyy-MM-dd HH:mm:ss} pid={Environment.ProcessId} ===");
        }
        catch { /* 日志失败不阻塞启动 */ }
    }

    private static void RotateLogFiles(string log)
    {
        for (int i = 2; i >= 1; i--)
        {
            string src = log + $".{i}";
            if (File.Exists(src))
            {
                string dst = log + $".{i + 1}";
                File.Move(src, dst, true);
                RestrictUnixOwner(dst, isDir: false);
            }
        }
        if (File.Exists(log))
        {
            string dst1 = log + ".1";
            File.Move(log, dst1, true);
            RestrictUnixOwner(dst1, isDir: false);
        }
    }

    private static void RestrictUnixOwner(string path, bool isDir)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            var mode = isDir
                ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                : UnixFileMode.UserRead | UnixFileMode.UserWrite;
            File.SetUnixFileMode(path, mode);
        }
        catch { }
    }

    private sealed class CappedLogWriter : TextWriter
    {
        private readonly string _path;
        private readonly long _maxBytes;
        private StreamWriter _inner;

        public CappedLogWriter(string path, long maxBytes)
        {
            _path = path;
            _maxBytes = maxBytes;
            _inner = OpenStream(path);
        }

        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;

        public override void Write(char value)
        {
            _inner.Write(value);
            CheckCap();
        }

        public override void Write(string? value)
        {
            if (value is null) return;
            _inner.Write(value);
            CheckCap();
        }

        public override void WriteLine(string? value)
        {
            _inner.WriteLine(value);
            CheckCap();
        }

        private void CheckCap()
        {
            try
            {
                if (_inner.BaseStream.Length <= _maxBytes) return;
                _inner.Dispose();
                RotateLogFiles(_path);
                _inner = OpenStream(_path);
            }
            catch { }
        }

        private static StreamWriter OpenStream(string path)
        {
            var sw = new StreamWriter(path, append: true, System.Text.Encoding.UTF8) { AutoFlush = true };
            RestrictUnixOwner(path, isDir: false);
            return sw;
        }
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new SkiaOptions { MaxGpuResourceSizeBytes = 32 * 1024 * 1024 });
#if DEBUG
        builder = builder.LogToTrace();
#endif
        return builder;
    }

    // ---------- 显示器唤醒 ----------
    private const string IOPMAssertionName = "BrimPod wake display";
    private const int kIOPMUserActiveLocal = 0;

    // 原型：IOReturn IOPMAssertionDeclareUserActivity(CFStringRef AssertionName, IOPMUserActiveType userType, IOPMAssertionID *AssertionID)
    [DllImport("/System/Library/Frameworks/IOKit.framework/IOKit", EntryPoint = "IOPMAssertionDeclareUserActivity")]
    private static extern int IOPMAssertionDeclareUserActivity(
        IntPtr assertionName, int userType, out uint assertionIDOut);

    [DllImport("/System/Library/Frameworks/IOKit.framework/IOKit", EntryPoint = "IOPMAssertionRelease")]
    private static extern void IOPMAssertionRelease(uint assertionID);

    // CFString → 原生指针（CoreFoundation 的字符串是不可变引用计数对象）
    private static class CFString
    {
        private const uint kCFStringEncodingUTF8 = 0x08000100;

        [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation",
            EntryPoint = "CFStringCreateWithCString")]
        private static extern IntPtr CFStringCreateWithCString(
            IntPtr alloc, [MarshalAs(UnmanagedType.LPUTF8Str)] string cStr, uint encoding);

        [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFRelease")]
        private static extern void CFRelease(IntPtr cf);

        /// <summary>建一个 CFString（调用方负责 CFRelease）。</summary>
        public static IntPtr CreateNative(string s)
            => CFStringCreateWithCString(IntPtr.Zero, s, kCFStringEncodingUTF8);

        public static void Release(IntPtr p) { if (p != IntPtr.Zero) CFRelease(p); }
    }

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern uint CGMainDisplayID();

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern int CGDisplayIsAsleep(uint display);

    private static void WakeDisplays()
    {
        if (!OperatingSystem.IsMacOS()) return;
        IntPtr name = IntPtr.Zero;
        try
        {
            // 主屏已唤醒时无需触发系统唤醒断言与 350ms 同步阻塞（冷启动立省 350ms）
            if (CGDisplayIsAsleep(CGMainDisplayID()) == 0) return;
            uint id = 0;
            name = CFString.CreateNative(IOPMAssertionName);
            if (name == IntPtr.Zero) return;
            int kr = IOPMAssertionDeclareUserActivity(name, kIOPMUserActiveLocal, out id);
            if (kr != 0) { Console.Error.WriteLine($"[wake] IOPMAssertionDeclareUserActivity failed kr={kr}"); return; }
            IOPMAssertionRelease(id);
            Thread.Sleep(350);
        }
        catch (Exception ex) { Console.Error.WriteLine($"[wake] {ex.GetType().Name}: {ex.Message}"); }
        finally { CFString.Release(name); }
    }
}
