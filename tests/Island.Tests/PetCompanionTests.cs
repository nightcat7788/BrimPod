using System.IO;
using System.Text;
using System.Threading.Tasks;
using Island.App.Services;
using Island.Core.Monitoring;

namespace Island.Tests;

/// <summary>
/// 虚拟宠物伙伴核心引擎、悬停轻抚检测、持久化容错、Settings 字段与四语言词条回归测试。
/// 所有落盘用例严格使用 DirectoryOverride 指向临时目录并在 finally 清理，绝不触碰用户真实配置。
/// </summary>
internal static class PetCompanionTests
{
    public static void Run(Action<string, bool> check)
    {
        TestLevelCurveAndNoDecay(check);
        TestAccessoryCatalogAndAutoResolution(check);
        TestMoodPriorityMatrix(check);
        TestHoverPettingDetector(check);
        TestPokeComboAndActionThrottles(check);
        TestBubbleCooldownAndSuppression(check);
        TestCompanionMinutesAndDateRollover(check);
        TestStorePersistenceAndFaultTolerance(check);
        TestSettingsFieldsAndClamp(check);
        TestI18nPetCoverage(check);
    }

    private static void TestLevelCurveAndNoDecay(Action<string, bool> check)
    {
        var l0 = PetCompanionCatalog.ComputeLevel(0);
        var l1Edge = PetCompanionCatalog.ComputeLevel(19);
        var l2 = PetCompanionCatalog.ComputeLevel(20);
        var l3 = PetCompanionCatalog.ComputeLevel(60);
        var l4 = PetCompanionCatalog.ComputeLevel(120);
        var l5 = PetCompanionCatalog.ComputeLevel(240);
        var l6 = PetCompanionCatalog.ComputeLevel(420);
        var l6Over = PetCompanionCatalog.ComputeLevel(999);
        var neg = PetCompanionCatalog.ComputeLevel(-50);

        check("Pet: 等级曲线阈值 Lv.1..Lv.6 精确匹配且满级无除零",
            l0 == (1, 0, 20, false)
            && l1Edge == (1, 19, 20, false)
            && l2 == (2, 0, 40, false)
            && l3 == (3, 0, 60, false)
            && l4 == (4, 0, 120, false)
            && l5 == (5, 0, 180, false)
            && l6 is { Level: 6, IsMax: true } && l6.CurrentInLevel == l6.NextLevelSpan && l6.NextLevelSpan > 0
            && l6Over is { Level: 6, IsMax: true }
            && neg == (1, 0, 20, false));
    }

    private static void TestAccessoryCatalogAndAutoResolution(Action<string, bool> check)
    {
        check("Pet: 配饰目录包含全部 8 项且解锁等级正确",
            PetCompanionCatalog.Accessories.Length == 8
            && PetCompanionCatalog.IsAccessoryUnlocked("none", 1)
            && PetCompanionCatalog.IsAccessoryUnlocked("auto", 1)
            && PetCompanionCatalog.IsAccessoryUnlocked("sprout", 1)
            && PetCompanionCatalog.IsAccessoryUnlocked("bow", 1)
            && !PetCompanionCatalog.IsAccessoryUnlocked("headphones", 1)
            && PetCompanionCatalog.IsAccessoryUnlocked("headphones", 2)
            && !PetCompanionCatalog.IsAccessoryUnlocked("sunglasses", 2)
            && PetCompanionCatalog.IsAccessoryUnlocked("sunglasses", 3)
            && !PetCompanionCatalog.IsAccessoryUnlocked("crown", 3)
            && PetCompanionCatalog.IsAccessoryUnlocked("crown", 4)
            && !PetCompanionCatalog.IsAccessoryUnlocked("halo", 4)
            && PetCompanionCatalog.IsAccessoryUnlocked("halo", 5));

        double now = 100.0;
        var engine = new PetCompanionEngine(() => now, () => new DateOnly(2026, 12, 29));

        // Lv.1 时指定未解锁配饰回退 none；已解锁配饰生效
        var lockedSnap = engine.GetSnapshot(true, "crown");
        var unlockedSnap = engine.GetSnapshot(true, "sprout");
        check("Pet: 未解锁配饰自动回退 none，已解锁配饰正常生效",
            lockedSnap.EffectiveAccessory == "none"
            && unlockedSnap.EffectiveAccessory == "sprout");

        // auto 模式：听歌 -> headphones；倒计时（Lv.1）-> sprout；空闲 -> none
        var musicCtx = new PetContextInput(50, 10, IsMediaPlaying: true, IsCountdownRunning: false, IsCountdownFinished: false, 80, false, 14);
        var musicSnap = engine.UpdateContext(musicCtx, true, true, "auto");
        var focusCtx = new PetContextInput(50, 10, IsMediaPlaying: false, IsCountdownRunning: true, IsCountdownFinished: false, 80, false, 14);
        var focusLv1Snap = engine.UpdateContext(focusCtx, true, true, "auto");
        var idleCtx = new PetContextInput(50, 10, false, false, false, 80, false, 14);
        var idleSnap = engine.UpdateContext(idleCtx, true, true, "auto");

        // 提升至 Lv.5（亲密度 240）验证 auto 模式戴光环与庆祝戴皇冠
        engine.ImportData(new PetPersistedData { Affinity = 240, TodayDate = "2026-12-29" });
        var focusLv5Snap = engine.UpdateContext(focusCtx, true, true, "auto");
        var celebCtx = new PetContextInput(50, 10, false, false, IsCountdownFinished: true, 80, false, 14);
        var celebLv5Snap = engine.UpdateContext(celebCtx, true, true, "auto");

        check("Pet: auto 配饰随听歌/专注/庆祝与解锁等级准确切换",
            musicSnap.EffectiveAccessory == "headphones"
            && focusLv1Snap.EffectiveAccessory == "sprout"
            && idleSnap.EffectiveAccessory == "none"
            && focusLv5Snap.EffectiveAccessory == "halo"
            && celebLv5Snap.EffectiveAccessory == "crown");
    }

    private static void TestMoodPriorityMatrix(Action<string, bool> check)
    {
        double now = 100.0;
        var engine = new PetCompanionEngine(() => now, () => new DateOnly(2026, 12, 29));

        // 10. 默认待机
        var sDefault = engine.UpdateContext(new PetContextInput(45, 5, false, false, false, 80, false, 14), true, true, "none");

        // 9. 深夜困倦（23点且空闲 >30s）
        var sSleepy = engine.UpdateContext(new PetContextInput(45, 5, false, false, false, 80, false, 23), true, true, "none");

        // 8. 媒体律动 > 深夜困倦
        var sMusic = engine.UpdateContext(new PetContextInput(45, 5, IsMediaPlaying: true, false, false, 80, false, 23), true, true, "none");

        // 7. 倒计时专注 > 媒体律动
        var sFocus = engine.UpdateContext(new PetContextInput(45, 5, IsMediaPlaying: true, IsCountdownRunning: true, false, 80, false, 23), true, true, "none");

        // 6. 复制探头 > 倒计时专注
        engine.TriggerAction(PetActionKind.ClipboardCopy);
        var sPeek = engine.GetSnapshot(true, "none");

        // 5. 插电充电瞬态 > 探头 / 专注
        var sCharging = engine.UpdateContext(new PetContextInput(45, 5, true, true, false, 50, IsBatteryCharging: true, 23), true, true, "none");

        // 4. 低电虚弱 <=20 未插电 > 充电瞬态（取消插电且低电）
        now += 0.2;
        var sLowBatt = engine.UpdateContext(new PetContextInput(45, 5, true, true, false, 18, IsBatteryCharging: false, 23), true, true, "none");

        // 3b. 磁盘满载 >=95 > 低电虚弱
        var sDizzy = engine.UpdateContext(new PetContextInput(60, 96, true, true, false, 18, false, 23), true, true, "none");

        // 3a. 高温 >=85 > 磁盘满载
        var sHot = engine.UpdateContext(new PetContextInput(88, 96, true, true, false, 18, false, 23), true, true, "none");

        // 2. 倒计时完成庆祝 > 高温
        var sCelebrate = engine.UpdateContext(new PetContextInput(88, 96, true, false, IsCountdownFinished: true, 18, false, 23), true, true, "none");

        // 1. 手动互动 > 庆祝
        engine.TriggerAction(PetActionKind.PetStroke);
        var sPurr = engine.GetSnapshot(true, "none");

        check("Pet: 心情优先级矩阵（手动 > 庆祝 > 高温 > 满载 > 低电 > 充电 > 探头 > 专注 > 音乐 > 困倦 > 默认）",
            sDefault.EffectiveMood == "default"
            && sSleepy.EffectiveMood == "sleepy"
            && sMusic.EffectiveMood == "music"
            && sFocus.EffectiveMood == "focus"
            && sPeek.EffectiveMood == "peek" && sPeek.PeekIntensity > 0.5
            && sCharging.EffectiveMood == "charging"
            && sLowBatt.EffectiveMood == "low_battery"
            && sDizzy.EffectiveMood == "dizzy"
            && sHot.EffectiveMood == "hot"
            && sCelebrate.EffectiveMood == "celebrate" && sCelebrate.CelebrateIntensity > 0.5
            && sPurr.EffectiveMood == "purr" && sPurr.PurrIntensity > 0.5);

        // 深夜互动后 30s 内清醒，超过 30s 恢复困倦
        now += 10.0; // 手动 burst 已过，但距上次互动仅 10s <= 30s
        var sAwakeNight = engine.UpdateContext(new PetContextInput(45, 5, false, false, false, 80, false, 2), true, true, "none");
        now += 25.0; // 距上次互动 35s > 30s
        var sSleepyAgain = engine.GetSnapshot(true, "none");

        // 关闭情境联动后系统高负载回落 default，系统事件（剪贴板/插电/输入法/倒计时完工）不弹情境气泡也不切情境表情（倒计时完成仍累 +8 亲密度），但手动投喂仍生效
        var sReactOff = engine.UpdateContext(new PetContextInput(92, 99, true, true, false, 10, false, 2), contextReactEnabled: false, true, "none");
        now += 40.0; // 清理旧气泡与倒计时冷却
        int affinityBeforeDone = engine.GetSnapshot(true, "none").Affinity;
        var clipOff = engine.TriggerAction(PetActionKind.ClipboardCopy);
        var snapClipOff = engine.GetSnapshot(true, "none");
        var imeOff = engine.TriggerAction(PetActionKind.ImeSwitch, "中");
        var snapImeOff = engine.GetSnapshot(true, "none");
        var chgOff = engine.TriggerAction(PetActionKind.BatteryPlugged);
        var snapChgOff = engine.GetSnapshot(true, "none");
        var doneOff = engine.TriggerAction(PetActionKind.CountdownDone);
        var snapDoneOff = engine.GetSnapshot(true, "none");

        engine.TriggerAction(PetActionKind.Feed);
        var sManualStillWorks = engine.GetSnapshot(true, "none");

        check("Pet: 深夜空闲阈值(30s)与关闭情境联动(contextReactEnabled=false)行为正确",
            sAwakeNight.EffectiveMood == "default"
            && sSleepyAgain.EffectiveMood == "sleepy"
            && sReactOff.EffectiveMood == "default"
            && clipOff.BubbleText is null && snapClipOff.EffectiveMood == "default" && !snapClipOff.Bubble.Active && snapClipOff.PeekIntensity == 0.0
            && imeOff.BubbleText is null && snapImeOff.EffectiveMood == "default" && !snapImeOff.Bubble.Active
            && chgOff.BubbleText is null && snapChgOff.EffectiveMood == "default" && !snapChgOff.Bubble.Active
            && doneOff is { AffinityGained: true, Delta: 8, BubbleText: null }
            && snapDoneOff.Affinity == affinityBeforeDone + 8
            && snapDoneOff.EffectiveMood == "default" && !snapDoneOff.Bubble.Active && snapDoneOff.CelebrateIntensity == 0.0
            && sManualStillWorks.EffectiveMood == "happy");
    }

    private static void TestHoverPettingDetector(Action<string, bool> check)
    {
        var det = new HoverPettingDetector();

        // 1) 直线拖拽（无折返）：绝不误触发
        bool straightHit = false;
        for (int i = 0; i < 10; i++)
            straightHit |= det.RecordMove(i * 8.0, 10.0, 1.0 + i * 0.05);

        // 2) 带 1px 微抖的直线拖拽：绝不误触发
        det.Reset();
        bool jitterHit = det.RecordMove(0, 10, 2.0)
            | det.RecordMove(10, 10, 2.1)
            | det.RecordMove(9, 10, 2.2)
            | det.RecordMove(20, 10, 2.3)
            | det.RecordMove(19, 10, 2.4)
            | det.RecordMove(35, 10, 2.5);

        // 3) 垂直漂移过大（>32 DIP）：拒绝
        det.Reset();
        bool verticalDriftHit = det.RecordMove(10, 10, 3.0)
            | det.RecordMove(22, 10, 3.1)
            | det.RecordMove(10, 50, 3.2)
            | det.RecordMove(24, 10, 3.3);

        // 4) 超出 1.4s 窗口的慢速往返：拒绝
        det.Reset();
        bool tooSlowHit = det.RecordMove(10, 10, 5.0)
            | det.RecordMove(22, 10, 5.5)
            | det.RecordMove(10, 10, 6.0)
            | det.RecordMove(24, 10, 6.55);

        // 5) 正常往复轻抚（2 次折返，位移 36 DIP >= 28，时间 0.45s <= 1.4s）：触发！
        det.Reset();
        bool stroked = det.RecordMove(10, 12, 10.0)
            | det.RecordMove(22, 12, 10.15)
            | det.RecordMove(10, 13, 10.30)
            | det.RecordMove(22, 12, 10.45);

        // 6) 冷却期内（<1.6s）不重复触发；超过 1.6s 后可再次触发
        bool duringCooldown = det.RecordMove(10, 12, 11.0)
            | det.RecordMove(22, 12, 11.15)
            | det.RecordMove(10, 12, 11.30)
            | det.RecordMove(22, 12, 11.45);

        bool afterCooldown = det.RecordMove(10, 12, 12.2)
            | det.RecordMove(22, 12, 12.35)
            | det.RecordMove(10, 12, 12.50)
            | det.RecordMove(22, 12, 12.65);

        // 7) NaN/Infinity 防护
        bool nanSafe = !det.RecordMove(double.NaN, 10, 15.0)
            && !det.RecordMove(10, double.PositiveInfinity, 15.1);

        check("Pet: HoverPettingDetector 准确识别轻抚并拒绝直线拖拽/抖动/垂直漂移/超时与尊重冷却",
            !straightHit
            && !jitterHit
            && !verticalDriftHit
            && !tooSlowHit
            && stroked
            && !duringCooldown
            && afterCooldown
            && nanSafe);
    }

    private static void TestPokeComboAndActionThrottles(Action<string, bool> check)
    {
        double now = 0.0; // 验证 0s 启动时首次互动不被错误节流
        var engine = new PetCompanionEngine(() => now, () => new DateOnly(2026, 12, 29));

        var moods = new List<string>();
        var r1 = engine.TriggerAction(PetActionKind.Poke); moods.Add(engine.GetSnapshot(true, "none").EffectiveMood);
        now += 0.2;
        var r2 = engine.TriggerAction(PetActionKind.Poke); moods.Add(engine.GetSnapshot(true, "none").EffectiveMood);
        now += 0.2;
        var r3 = engine.TriggerAction(PetActionKind.Poke); moods.Add(engine.GetSnapshot(true, "none").EffectiveMood);
        now += 0.2;
        var r4 = engine.TriggerAction(PetActionKind.Poke); moods.Add(engine.GetSnapshot(true, "none").EffectiveMood);
        now += 0.2;
        var r5 = engine.TriggerAction(PetActionKind.Poke); moods.Add(engine.GetSnapshot(true, "none").EffectiveMood);
        int comboAt5 = engine.GetSnapshot(true, "none").PokeCombo;

        now += 3.0; // 超出 2.5s 连击窗口
        int comboExpired = engine.GetSnapshot(true, "none").PokeCombo;

        check("Pet: 戳戳 5 连击链 surprise→laugh→love→shy→dizzy 且 5s 亲密度防刷有效",
            moods.SequenceEqual(["surprise", "laugh", "love", "shy", "dizzy"])
            && comboAt5 == 5
            && comboExpired == 0
            && r1 is { AffinityGained: true, Delta: 1 }
            && r2 is { AffinityGained: false, Delta: 0 }
            && r5 is { AffinityGained: false, Delta: 0 });

        // 冷却后验证 Feed(+5/15s), Play(+4/10s), PetStroke(+2/3s), CountdownDone(+8/30s) 及升级事件
        now = 50.0;
        var f1 = engine.TriggerAction(PetActionKind.Feed);
        var f2 = engine.TriggerAction(PetActionKind.Feed); // 节流
        now += 15.0;
        var f3 = engine.TriggerAction(PetActionKind.Feed); // 通过
        var p1 = engine.TriggerAction(PetActionKind.Play);
        var c1 = engine.TriggerAction(PetActionKind.CountdownDone); // 1+5+5+4+8 = 23 -> 升至 Lv.2!
        var snap = engine.GetSnapshot(true, "none");

        check("Pet: 投喂/逗一逗/轻抚/倒计时完成亲密度节流与升级通知准确",
            f1 is { AffinityGained: true, Delta: 5 }
            && f2 is { AffinityGained: false, Delta: 0 }
            && f3 is { AffinityGained: true, Delta: 5 }
            && p1 is { AffinityGained: true, Delta: 4 }
            && c1 is { AffinityGained: true, Delta: 8, LeveledUp: true, NewLevel: 2 }
            && snap.Affinity == 23
            && snap.Level == 2
            && snap.TotalFeeds == 3
            && snap.TotalPlays == 1);
    }

    private static void TestBubbleCooldownAndSuppression(Action<string, bool> check)
    {
        double now = 10.0;
        var engine = new PetCompanionEngine(() => now, () => new DateOnly(2026, 12, 29));

        var baseCtx = new PetContextInput(50, 10, false, false, false, 80, false, 14);
        var musicCtx = new PetContextInput(50, 10, IsMediaPlaying: true, false, false, 80, false, 14);

        // 首帧建立基线，切入播放触发 "♪" 气泡
        engine.UpdateContext(baseCtx, true, true, "auto");
        var snapOn = engine.UpdateContext(musicCtx, true, true, "auto");
        var snapSuppressed = engine.GetSnapshot(bubbleEnabled: false, "auto");

        // 1.5s 后气泡自然消失
        now += 1.6;
        var snapExpired = engine.GetSnapshot(bubbleEnabled: true, "auto");

        // 8s 冷却期内反复开关播放不会刷屏气泡
        engine.UpdateContext(baseCtx, true, true, "auto");
        now += 1.0;
        var snapCooldown = engine.UpdateContext(musicCtx, true, true, "auto");

        // 超过 8s 后再次切入可重新弹出
        engine.UpdateContext(baseCtx, true, true, "auto");
        now += 8.5;
        var snapAgain = engine.UpdateContext(musicCtx, true, true, "auto");

        // IME 切换不传 customHint 时仅探头不弹气泡（避让输入法轻提示）
        now += 2.0;
        var imeRes = engine.TriggerAction(PetActionKind.ImeSwitch);
        var imeSnap = engine.GetSnapshot(true, "auto");

        check("Pet: 气泡 1.5s 生命周期、bubbleEnabled 开关关闭、8s 情境冷却与 IME 气泡静默避让均正确",
            snapOn.Bubble is { Active: true, Text: "♪" }
            && snapSuppressed.Bubble is { Active: false, Text: "" }
            && !snapExpired.Bubble.Active
            && !snapCooldown.Bubble.Active
            && snapAgain.Bubble is { Active: true, Text: "♪" }
            && imeRes.BubbleText is null
            && imeSnap.EffectiveMood == "peek"
            && !imeSnap.Bubble.Active);
    }

    private static void TestCompanionMinutesAndDateRollover(Action<string, bool> check)
    {
        double now = 0.0;
        var day = new DateOnly(2026, 12, 29);
        var engine = new PetCompanionEngine(() => now, () => day);
        var idle = new PetContextInput(45, 5, false, false, false, 80, false, 14);

        engine.UpdateContext(idle, true, false, "none");
        // 连续 5 分钟（每秒 60s 推进 5 次） -> TodayCompanionMinutes=5, Affinity=+1
        for (int i = 0; i < 5; i++)
        {
            now += 60.0;
            engine.UpdateContext(idle, true, false, "none");
        }
        var after5m = engine.GetSnapshot(false, "none");

        // 模拟休眠唤醒一次跳 3600s：受 120s 单步上限保护，最多计 2 分钟
        now += 3600.0;
        var afterSleep = engine.UpdateContext(idle, true, false, "none");

        // 互动一次再跨日：Today* 归零，永久 Affinity 与 TotalPets 绝不衰减
        engine.TriggerAction(PetActionKind.PetStroke);
        int affinityBeforeRollover = engine.GetSnapshot(false, "none").Affinity;
        day = day.AddDays(1);
        now += 10.0;
        var nextDay = engine.UpdateContext(idle, true, false, "none");

        check("Pet: 陪伴时长按 5 分钟温和 +1 亲密度、休眠防虚增且跨日仅清今日统计永不衰减",
            after5m.TodayCompanionMinutes == 5 && after5m.Affinity == 1
            && afterSleep.TodayCompanionMinutes == 7
            && affinityBeforeRollover == 3
            && nextDay.Affinity == 3
            && nextDay.TotalPets == 1
            && nextDay.TodayCompanionMinutes == 0
            && nextDay.TodayInteractions == 0);
    }

    private static void TestStorePersistenceAndFaultTolerance(Action<string, bool> check)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "brimpod-pet-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        string? prevOverride = PetCompanionStore.DirectoryOverride;
        try
        {
            PetCompanionStore.DirectoryOverride = tempRoot;

            // 1) 正常往返持久化
            var today = new DateOnly(2026, 12, 29);
            var engine = new PetCompanionEngine(() => 100.0, () => today);
            engine.ImportData(new PetPersistedData
            {
                Affinity = 65,
                TotalPets = 12,
                TotalFeeds = 4,
                TotalPlays = 6,
                TodayDate = "2026-12-29",
                TodayCompanionMinutes = 18,
                TodayInteractions = 9,
            });
            using (var store = new PetCompanionStore())
            {
                bool saved = store.Save(engine);
                var restored = new PetCompanionEngine(() => 100.0, () => today);
                store.LoadInto(restored);
                var snap = restored.GetSnapshot(true, "auto");
                check("PetStore: DirectoryOverride 隔离往返读写一致且不触碰真实配置目录",
                    saved
                    && store.FilePath.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase)
                    && snap.Affinity == 65 && snap.Level == 3
                    && snap.TotalPets == 12 && snap.TotalFeeds == 4 && snap.TotalPlays == 6
                    && snap.TodayCompanionMinutes == 18 && snap.TodayInteractions == 9);
            }

            // 2) 高并发 SaveAsync + FlushAndSave 不丢最新快照且无孤儿 .tmp 文件
            string concDir = Path.Combine(tempRoot, "concurrent");
            using (var concStore = new PetCompanionStore(concDir))
            {
                // 预置一个孤儿 tmp 文件检验清理
                Directory.CreateDirectory(concDir);
                File.WriteAllText(Path.Combine(concDir, "pet.json.tmp.99999.stale"), "stale");

                var tasks = new List<Task<bool>>();
                for (int i = 1; i <= 20; i++)
                {
                    int val = i * 10;
                    var e = new PetCompanionEngine(() => 100.0, () => today);
                    e.ImportData(new PetPersistedData { Affinity = val, TodayDate = "2026-12-29" });
                    tasks.Add(concStore.SaveAsync(e));
                }
                Task.WaitAll(tasks.ToArray());

                var finalEngine = new PetCompanionEngine(() => 100.0, () => today);
                finalEngine.ImportData(new PetPersistedData { Affinity = 420, TotalPets = 99, TodayDate = "2026-12-29" });
                bool flushed = concStore.FlushAndSave(finalEngine, 2000);
                var reloaded = concStore.Load();
                int leftoverTmps = Directory.GetFiles(concDir, "pet.json.tmp.*").Length;

                check("PetStore: 并发 SaveAsync + FlushAndSave 最终状态一致且零孤儿临时文件",
                    flushed
                    && reloaded.Affinity == 420
                    && reloaded.TotalPets == 99
                    && leftoverTmps == 0);
            }

            // 3) 损坏/空文件/超限(>256KB)/负数篡改 静默回退默认 Lv.1 不崩溃
            string faultDir = Path.Combine(tempRoot, "faults");
            Directory.CreateDirectory(faultDir);
            using (var faultStore = new PetCompanionStore(faultDir))
            {
                File.WriteAllText(faultStore.FilePath, "{ broken json !!!");
                var corrupt = faultStore.Load();

                File.WriteAllText(faultStore.FilePath, "");
                var empty = faultStore.Load();

                File.WriteAllText(faultStore.FilePath, new string(' ', 300 * 1024));
                var oversized = faultStore.Load();

                File.WriteAllText(faultStore.FilePath, """{"Affinity":-99,"TotalPets":-5,"TodayDate":"2026-12-29"}""");
                var negative = faultStore.Load();

                check("PetStore: 损坏/空文件/超 256KB 文件静默回退 Lv.1 且负值自动归零",
                    corrupt.Affinity == 0
                    && empty.Affinity == 0
                    && oversized.Affinity == 0
                    && negative.Affinity == 0 && negative.TotalPets == 0);
            }
        }
        finally
        {
            PetCompanionStore.DirectoryOverride = prevOverride;
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void TestSettingsFieldsAndClamp(Action<string, bool> check)
    {
        var def = new Settings();
        check("Settings: 虚拟宠物新字段默认值与 PetAccessoryValues 合法集正确",
            def.PetBubbleEnabled
            && def.PetAccessory == "auto"
            && def.PetContextReactEnabled
            && Settings.PetAccessoryValues.Length == 8
            && Settings.PetAccessoryValues.Contains("auto")
            && Settings.PetAccessoryValues.Contains("halo"));

        string tempDir = Path.Combine(Path.GetTempPath(), "brimpod-pet-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string? prev = Settings.DirectoryOverride;
        try
        {
            Settings.DirectoryOverride = tempDir;
            using (var s = new Settings
            {
                PetBubbleEnabled = false,
                PetAccessory = "sunglasses",
                PetContextReactEnabled = false,
            })
            {
                s.Save();
            }

            using var loaded = Settings.Load();
            using var bad = new Settings { PetAccessory = "laser_wings" };
            bad.ClampValues();

            check("Settings: 虚拟宠物字段 JSON 持久化往返一致且非法配饰自动回退 auto",
                !loaded.PetBubbleEnabled
                && loaded.PetAccessory == "sunglasses"
                && !loaded.PetContextReactEnabled
                && bad.PetAccessory == "auto");
        }
        finally
        {
            Settings.DirectoryOverride = prev;
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void TestI18nPetCoverage(Action<string, bool> check)
    {
        static bool HasHan(string s)
        {
            foreach (char c in s)
                if (c is >= '\u4E00' and <= '\u9FFF') return true;
            return false;
        }

        string[] keys =
        [
            "宠物伙伴", "好感度", "已满级", "今日陪伴", "今日互动",
            "摸摸头", "投喂零食", "逗一逗",
            "无配饰", "情境自动", "小芽", "蝴蝶结", "耳机", "墨镜", "皇冠", "光环", "未解锁",
            "小形象配饰", "小形象情绪气泡", "小形象情境联动",
            "呼噜开心", "庆祝时刻", "好奇探头", "专注陪伴", "听歌律动", "深夜困倦",
            "摸摸头 ♥", "真好吃", "好开心", "完成!", "复制啦", "充电中 ⚡", "专注中", "好烫!", "电量告急", "有点晕", "晚安 zZ",
            "Lv.3 解锁", "已陪伴 15 分钟", "6 次互动",
        ];

        try
        {
            I18n.SetLanguage("en");
            bool enClean = keys.All(k => !HasHan(I18n.T(k)));
            bool enDyn = I18n.T("Lv.3 解锁") == "Unlock at Lv.3"
                && I18n.T("已陪伴 15 分钟") == "15m together"
                && I18n.T("6 次互动") == "6 interactions";

            I18n.SetLanguage("ja");
            bool jaOk = I18n.T("宠物伙伴") == "ペット相棒"
                && I18n.T("摸摸头") == "なでなで"
                && I18n.T("Lv.4 解锁") == "Lv.4で解放"
                && I18n.T("摸摸头 ♥") == "なでなで ♥";

            I18n.SetLanguage("zh-TW");
            bool twOk = I18n.T("宠物伙伴") == "寵物夥伴"
                && I18n.T("无配饰") == "無配飾"
                && I18n.T("小形象情绪气泡") == "小形象情緒氣泡"
                && I18n.T("Lv.5 解锁") == "Lv.5 解鎖";

            check("I18n: 宠物伙伴全部 UI/配饰/心情/气泡与动态模板四语言完整覆盖且英文零残留中文",
                enClean && enDyn && jaOk && twOk);
        }
        finally
        {
            I18n.SetLanguage("auto");
        }
    }
}
