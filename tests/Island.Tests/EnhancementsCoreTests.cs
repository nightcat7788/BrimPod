using Island.Core.Monitoring;

namespace Island.Tests;

public static class EnhancementsCoreTests
{
    public static void Run(Action<string, bool> check)
    {
        RunAirPodsBleTests(check);
        RunCountdownTimerTests(check);
        RunLunarCalendarTests(check);
        RunTopBarAvoidTests(check);
    }

    private static void RunAirPodsBleTests(Action<string, bool> check)
    {
        // 1. 标准未翻转 AirPods Pro 2 广播（status 0x75 -> 高半字节 0x7, bit1=1 -> 未翻转：低半字节=左耳 90%，高半字节=右耳 80%，盒 70%，左/盒充电）
        byte[] pro2Payload = BuildAirPodsPayload(
            modelHi: 0x14, modelLo: 0x20,
            statusByte: 0x75,
            podsByte: 0x89,          // secondary(R)=8 (80%), primary(L)=9 (90%)
            caseAndChargeByte: 0x57  // charge: primary(0x1)|case(0x4) = 0x5; case=7 (70%)
        );
        bool okPro2 = AirPodsBleParser.TryParse(AirPodsBleParser.AppleCompanyId, pro2Payload, out var pro2);
        check("AirPodsBleParser: 解析未翻转 AirPods Pro 2 三电量、充电标志与汇总最低电量",
            okPro2 && pro2 is not null
            && pro2.ModelId == 0x1420
            && pro2.ModelName == "AirPods Pro 2"
            && !pro2.IsSingleUnit
            && !pro2.IsFlipped
            && pro2.LeftPercent == 90 && pro2.LeftCharging
            && pro2.RightPercent == 80 && !pro2.RightCharging
            && pro2.CasePercent == 70 && pro2.CaseCharging
            && pro2.MinAvailablePercent == 70
            && pro2.MinEarbudPercent == 80
            && pro2.SummaryPercent == 70
            && AirPodsBleParser.GetMinAvailablePercent(pro2) == 70
            && AirPodsBleParser.FormatPartsSubtitle(pro2) == "L 90%⚡ · R 80% · 盒 70%⚡");

        // 2. 翻转位测试（status 0x55 -> 高半字节 0x5, bit1=0 -> flipped=true：主耳为右耳，副耳为左耳）
        byte[] flippedPayload = BuildAirPodsPayload(
            modelHi: 0x0E, modelLo: 0x20,
            statusByte: 0x55,
            podsByte: 0x96,          // secondary(L)=9 (90%), primary(R)=6 (60%)
            caseAndChargeByte: 0x2A  // charge: secondary(L, 0x2); case=0xA (100%)
        );
        bool okFlip = AirPodsBleParser.TryParse(AirPodsBleParser.AppleCompanyId, flippedPayload, out var flipped);
        check("AirPodsBleParser: 支持 flipped bit 0x02 左右耳电量与充电标志同步互换",
            okFlip && flipped is not null
            && flipped.ModelName == "AirPods Pro"
            && flipped.IsFlipped
            && flipped.LeftPercent == 90 && flipped.LeftCharging
            && flipped.RightPercent == 60 && !flipped.RightCharging
            && flipped.CasePercent == 100 && !flipped.CaseCharging
            && flipped.SummaryPercent == 60);

        // 3. 过滤 0x0F 不可用槽位（例如仅右耳戴出、左耳与充电盒为 0x0F）
        byte[] singleBudPayload = BuildAirPodsPayload(
            modelHi: 0x19, modelLo: 0x20,
            statusByte: 0x75,
            podsByte: 0xAF,          // secondary(R)=10 (100%), primary(L)=0xF (unavailable)
            caseAndChargeByte: 0x1F  // primary charging bit set, but L unavailable -> LeftCharging must be false; case=0xF
        );
        bool okSingleBud = AirPodsBleParser.TryParse(AirPodsBleParser.AppleCompanyId, singleBudPayload, out var singleBud);
        check("AirPodsBleParser: 过滤 0x0F 不可用槽位且副标题仅输出有效部件",
            okSingleBud && singleBud is not null
            && singleBud.ModelName == "AirPods 4"
            && singleBud.LeftPercent is null && !singleBud.LeftCharging
            && singleBud.RightPercent == 100 && !singleBud.RightCharging
            && singleBud.CasePercent is null && !singleBud.CaseCharging
            && singleBud.SummaryPercent == 100
            && AirPodsBleParser.FormatPartsSubtitle(singleBud) == "R 100%");

        // 4. 单机身耳机（AirPods Max）与原始带 0x4C,0x00 前缀帧解析
        byte[] maxPayload = BuildAirPodsPayload(
            modelHi: 0x0A, modelLo: 0x20,
            statusByte: 0x75,
            podsByte: 0xF8,          // primary=80%, secondary=0xF
            caseAndChargeByte: 0x0F  // no charge, case=0xF
        );
        byte[] maxFrame = new byte[2 + maxPayload.Length];
        maxFrame[0] = 0x4C;
        maxFrame[1] = 0x00;
        Array.Copy(maxPayload, 0, maxFrame, 2, maxPayload.Length);
        bool okMax = AirPodsBleParser.TryParseManufacturerFrame(maxFrame, out var maxReading);
        check("AirPodsBleParser: 支持 AirPods Max 单机身格式及带 0x004C 前缀帧解析",
            okMax && maxReading is not null
            && maxReading.ModelName == "AirPods Max"
            && maxReading.IsSingleUnit
            && maxReading.SummaryPercent == 80
            && AirPodsBleParser.FormatPartsSubtitle(maxReading) == "80%");

        // 5. Beats 型号识别与无充电干净副标题（L 90% · R 80% · 盒 70%）
        byte[] beatsPayload = BuildAirPodsPayload(0x12, 0x20, 0x75, 0x89, 0x07);
        bool okBeats = AirPodsBleParser.TryParse(AirPodsBleParser.AppleCompanyId, beatsPayload, out var beats);
        check("AirPodsBleParser: 正确识别 Beats Fit Pro 与无充电三段副标题格式",
            okBeats && beats is not null
            && beats.ModelName == "Beats Fit Pro"
            && AirPodsBleParser.FormatPartsSubtitle(beats) == "L 90% · R 80% · 盒 70%");

        // 6. 非法输入拒绝（错误 Company ID / 非 0x07 / 过短载荷 / 全 0x0F 槽位）
        byte[] wrongType = (byte[])pro2Payload.Clone();
        wrongType[0] = 0x10;
        byte[] shortLen = (byte[])pro2Payload.Clone();
        shortLen[1] = 0x10;
        byte[] allMissing = BuildAirPodsPayload(0x02, 0x20, 0x75, 0xFF, 0x0F);

        check("AirPodsBleParser: 拒绝非 Apple 厂商/非 0x07/短包/全 0x0F 无效包",
            !AirPodsBleParser.TryParse(0x0006, pro2Payload, out _)
            && !AirPodsBleParser.TryParse(AirPodsBleParser.AppleCompanyId, wrongType, out _)
            && !AirPodsBleParser.TryParse(AirPodsBleParser.AppleCompanyId, shortLen, out _)
            && !AirPodsBleParser.TryParse(AirPodsBleParser.AppleCompanyId, pro2Payload.AsSpan(0, 12), out _)
            && !AirPodsBleParser.TryParse(AirPodsBleParser.AppleCompanyId, allMissing, out _)
            && AirPodsBleParser.FormatPartsSubtitle(null) == "");
    }

    private static void RunCountdownTimerTests(Action<string, bool> check)
    {
        long nowMs = 10_000;
        var engine = new CountdownTimerEngine(() => nowMs);

        var idleSnap = engine.PollTick();
        check("CountdownTimerEngine: 初始为空闲态（零占位）、默认预设 25 分钟",
            idleSnap.State == CountdownState.Idle
            && !idleSnap.IsActive
            && !idleSnap.JustFinished
            && idleSnap.LastPresetDuration == TimeSpan.FromMinutes(25)
            && idleSnap.FormattedRemaining == "00:00");

        check("CountdownTimerEngine: 拒绝非正时长启动",
            !engine.Start(TimeSpan.Zero)
            && !engine.Start(TimeSpan.FromSeconds(-5))
            && !engine.StartMinutes(0)
            && engine.State == CountdownState.Idle);

        // 启动 10 秒倒计时并推进
        bool started = engine.Start(TimeSpan.FromSeconds(10));
        nowMs += 2_500;
        var runSnap = engine.PollTick();
        check("CountdownTimerEngine: 运行态精确扣减剩余时间与进度并向上取整整秒显示",
            started
            && runSnap.State == CountdownState.Running
            && runSnap.IsActive
            && !runSnap.JustFinished
            && runSnap.Remaining == TimeSpan.FromMilliseconds(7_500)
            && Math.Abs(runSnap.Progress - 0.25) < 1e-6
            && runSnap.FormattedRemaining == "00:08");

        // 暂停期间时间流逝不扣减
        bool paused = engine.Pause();
        nowMs += 30_000;
        var pausedSnap = engine.PollTick();
        check("CountdownTimerEngine: 暂停态冻结剩余时间且不误触发到期",
            paused
            && pausedSnap.State == CountdownState.Paused
            && pausedSnap.IsActive
            && !pausedSnap.JustFinished
            && pausedSnap.Remaining == TimeSpan.FromMilliseconds(7_500));

        // 继续运行直至归零：仅首次 PollTick 返回 JustFinished = true
        bool resumed = engine.Resume();
        nowMs += 7_500;
        var peekBeforePoll = engine.GetSnapshot();
        var finFirst = engine.PollTick();
        nowMs += 5_000;
        var finSecond = engine.PollTick();
        check("CountdownTimerEngine: 首次归零触发一次 JustFinished，GetSnapshot 不吞事件，重复 PollTick 不再触发",
            resumed
            && peekBeforePoll.State == CountdownState.Finished && !peekBeforePoll.JustFinished
            && finFirst.State == CountdownState.Finished && finFirst.JustFinished && finFirst.Remaining == TimeSpan.Zero && finFirst.Progress == 1.0
            && finSecond.State == CountdownState.Finished && !finSecond.JustFinished);

        // 「知道了」复位后保留 LastPresetDuration，再「再来一次」按原预设重开
        var ackSnap = engine.Acknowledge();
        var restartSnap = engine.RestartLast();
        nowMs += 10_000;
        var finAgain = engine.PollTick();
        check("CountdownTimerEngine: Acknowledge 复位后保留预设，RestartLast 一键重开且可再次触发到期",
            ackSnap.State == CountdownState.Idle && ackSnap.LastPresetDuration == TimeSpan.FromSeconds(10)
            && restartSnap.State == CountdownState.Running && restartSnap.TotalDuration == TimeSpan.FromSeconds(10)
            && finAgain.State == CountdownState.Finished && finAgain.JustFinished);

        // 分钟预设上限钳制与小时格式化
        bool bigStart = engine.StartMinutes(300); // 钳制为 180m = 3:00:00
        var bigSnap = engine.GetSnapshot();
        check("CountdownTimerEngine: 超上限分钟安全钳制到 180 分钟并格式化为 h:mm:ss",
            bigStart
            && bigSnap.TotalDuration == TimeSpan.FromMinutes(180)
            && bigSnap.FormattedRemaining == "3:00:00");
    }

    private static void RunLunarCalendarTests(Action<string, bool> check)
    {
        // 1. 6x7 网格结构与周一为首列校验（2026 年 12 月：12 月 1 日是周二）
        var dec2026 = LunarCalendarEngine.BuildMonthGrid(2026, 12, today: new DateTime(2026, 12, 28));
        var cellDec28 = dec2026.Days.FirstOrDefault(c => c.Date == new DateTime(2026, 12, 28));
        var cellDec22 = dec2026.Days.FirstOrDefault(c => c.Date == new DateTime(2026, 12, 22));
        check("LunarCalendarEngine: 输出恒定 6x7=42 格、首格为周一、准确标记今天与冬至节气",
            dec2026.Days.Count == 42
            && dec2026.Days[0].Date.DayOfWeek == DayOfWeek.Monday
            && dec2026.Days[0].Date == new DateTime(2026, 11, 30)
            && !dec2026.Days[0].IsCurrentMonth
            && dec2026.LunarYearHeader == "丙午马年"
            && cellDec28 is { IsToday: true, IsCurrentMonth: true }
            && cellDec22 is { SolarTerm: "冬至" });

        // 2. 2026 年春节（2026-02-17 正月初一）、除夕（2026-02-16 腊月廿九小月！）与调休班/休标记
        var eve2026 = LunarCalendarEngine.GetDayInfo(new DateTime(2026, 2, 16));
        var cny2026 = LunarCalendarEngine.GetDayInfo(new DateTime(2026, 2, 17));
        var workFeb14 = LunarCalendarEngine.GetDayInfo(new DateTime(2026, 2, 14));
        var qm2026 = LunarCalendarEngine.GetDayInfo(new DateTime(2026, 4, 5));
        check("LunarCalendarEngine: 精准识别 2026 除夕（腊月廿九小月）、春节、清明节气与法定休/班角标",
            eve2026.FestivalName == "除夕" && eve2026.IsHoliday && eve2026.BadgeText == "休"
            && cny2026.FestivalName == "春节" && cny2026.LunarMonth == 1 && cny2026.LunarDay == 1 && cny2026.IsHoliday
            && workFeb14.IsWorkdayAdjustment && workFeb14.BadgeText == "班"
            && qm2026.SolarTerm == "清明" && qm2026.IsHoliday);

        // 3. 闰月处理：2025 年有闰六月（2025-07-25 为闰六月初一）
        var leapDay = LunarCalendarEngine.GetDayInfo(new DateTime(2025, 7, 25));
        check("LunarCalendarEngine: 正确处理 ChineseLunisolarCalendar 闰月与初一月名显示",
            leapDay.IsLeapLunarMonth
            && leapDay.LunarMonth == 6
            && leapDay.LunarDay == 1
            && leapDay.LunarMonthName == "闰六月"
            && leapDay.DisplaySubLabel == "闰六月");

        // 4. 法定节假日倒计时（跨年、假期前、假期当日）
        var cdCrossYear = LunarCalendarEngine.GetNextHolidayCountdown(new DateTime(2026, 12, 28));
        var cdBeforeNational = LunarCalendarEngine.GetNextHolidayCountdown(new DateTime(2026, 9, 28));
        var cdInHoliday = LunarCalendarEngine.GetNextHolidayCountdown(new DateTime(2026, 10, 3));
        var cd2027Cny = LunarCalendarEngine.GetNextHolidayCountdown(new DateTime(2027, 1, 20));
        var cdAfter2027 = LunarCalendarEngine.GetNextHolidayCountdown(new DateTime(2027, 12, 20));
        check("LunarCalendarEngine: 2026-2027 及跨年节假日倒计时准确无误",
            cdCrossYear is { Name: "元旦", DaysRemaining: 4 } && cdCrossYear.StartDate == new DateTime(2027, 1, 1)
            && cdBeforeNational is { Name: "国庆节", DaysRemaining: 3 }
            && cdInHoliday is { Name: "国庆节", DaysRemaining: 0, IsToday: true }
            && cd2027Cny is { Name: "春节", DaysRemaining: 16 } && cd2027Cny.StartDate == new DateTime(2027, 2, 5)
            && cdAfter2027 is { Name: "元旦", DaysRemaining: 12 } && cdAfter2027.StartDate == new DateTime(2028, 1, 1));

        // 5. 超出 ChineseLunisolarCalendar 支持范围时安全降级不抛异常
        var outOfRange = LunarCalendarEngine.GetDayInfo(new DateTime(1899, 6, 1));
        check("LunarCalendarEngine: 超出农历支持边界安全降级不抛异常",
            outOfRange.Date == new DateTime(1899, 6, 1) && outOfRange.LunarYear == 0);

        // 6. 2026 年主要 24 节气校验（立春 / 春分 / 清明 / 夏至 / 秋分 / 冬至）
        check("LunarCalendarEngine: 2026 年主要 24 节气日期精确（北京时间）",
            LunarCalendarEngine.GetSolarTerm(new DateTime(2026, 2, 4)) == "立春"
            && LunarCalendarEngine.GetSolarTerm(new DateTime(2026, 3, 20)) == "春分"
            && LunarCalendarEngine.GetSolarTerm(new DateTime(2026, 4, 5)) == "清明"
            && LunarCalendarEngine.GetSolarTerm(new DateTime(2026, 6, 21)) == "夏至"
            && LunarCalendarEngine.GetSolarTerm(new DateTime(2026, 9, 23)) == "秋分"
            && LunarCalendarEngine.GetSolarTerm(new DateTime(2026, 12, 22)) == "冬至");
    }

    private static void RunTopBarAvoidTests(Action<string, bool> check)
    {
        // 1. 进程识别（含路径/.exe/.app/大小写）
        check("WindowPolicy: 精准识别 Chrome/Edge/Brave/Firefox/360/WPS 并排除非目标应用",
            WindowPolicy.IsBrowserOrWpsProcess("chrome")
            && WindowPolicy.IsBrowserOrWpsProcess(@"C:\Program Files\Microsoft\Edge\msedge.exe")
            && WindowPolicy.IsBrowserOrWpsProcess("Brave.exe")
            && WindowPolicy.IsBrowserOrWpsProcess("firefox")
            && WindowPolicy.IsBrowserOrWpsProcess("360chrome")
            && WindowPolicy.IsBrowserOrWpsProcess("wps.exe")
            && WindowPolicy.IsBrowserOrWpsProcess("et.exe")
            && WindowPolicy.IsBrowserOrWpsProcess("Google Chrome.app")
            && WindowPolicy.ClassifyTopBarProcess("firefox") == BrowserTabAvoidKind.FirefoxBrowser
            && WindowPolicy.ClassifyTopBarProcess("wps") == BrowserTabAvoidKind.WpsOffice
            && WindowPolicy.ClassifyTopBarProcess("msedge") == BrowserTabAvoidKind.ChromiumBrowser
            && !WindowPolicy.IsBrowserOrWpsProcess("notepad.exe")
            && !WindowPolicy.IsBrowserOrWpsProcess("explorer")
            && !WindowPolicy.IsBrowserOrWpsProcess(null));

        // 2. 非命中应用或未贴顶窗口返回 (0, 0)
        var nonBrowser = WindowPolicy.ComputeTopBarAvoidOffset(
            "notepad.exe", capsuleLeft: 400, capsuleWidth: 260, capsuleTop: 6, capsuleHeight: 36,
            workLeft: 0, workRight: 1920, windowLeft: 0, windowRight: 1920, windowTop: 0, windowNearTop: true);
        var notNearTop = WindowPolicy.ComputeTopBarAvoidOffset(
            "chrome.exe", capsuleLeft: 400, capsuleWidth: 260, capsuleTop: 6, capsuleHeight: 36,
            workLeft: 0, workRight: 1920, windowLeft: 0, windowRight: 1920, windowTop: 120, windowNearTop: false);
        check("WindowPolicy: 非浏览器/WPS 或窗口未贴顶时返回 (0, 0)",
            !nonBrowser.Shifted && nonBrowser.OffsetX == 0 && nonBrowser.OffsetY == 0 && nonBrowser.Kind == BrowserTabAvoidKind.None
            && !notNearTop.Shifted && notNearTop.OffsetX == 0 && notNearTop.OffsetY == 0);

        // 3. 贴顶 Chrome 标签区与居中胶囊重叠，且右侧留白充足 -> 优先水平挪到空白区（OffsetY == 0）
        var shiftSide = WindowPolicy.ComputeTopBarAvoidOffset(
            "chrome.exe", capsuleLeft: 830, capsuleWidth: 260, capsuleTop: 6, capsuleHeight: 36,
            workLeft: 0, workRight: 1920, windowLeft: 0, windowRight: 1920, windowTop: 0, windowNearTop: true,
            tabStripRight: 1120);
        double newLeft = 830 + shiftSide.OffsetX;
        check("WindowPolicy: 与标签栏重叠且右侧有安全留白时优先横向挪动",
            shiftSide.Shifted
            && shiftSide.Kind == BrowserTabAvoidKind.ChromiumBrowser
            && shiftSide.OffsetX > 0 && shiftSide.OffsetY == 0
            && newLeft >= 1120 + 6 - 1e-9
            && newLeft + 260 <= 1920 - WindowPolicy.DefaultWindowButtonsWidth - 6 + 1e-9);

        // 4. 胶囊已位于标签尾与右上角按钮之间的安全空白区 -> 原地不动
        var alreadySafe = WindowPolicy.ComputeTopBarAvoidOffset(
            "msedge", capsuleLeft: 830, capsuleWidth: 260, capsuleTop: 6, capsuleHeight: 36,
            workLeft: 0, workRight: 1920, windowLeft: 0, windowRight: 1920, windowTop: 0, windowNearTop: true,
            tabStripRight: 520);
        check("WindowPolicy: 胶囊位于标签与按钮之间安全留白区时不发生偏移",
            !alreadySafe.Shifted && alreadySafe.OffsetX == 0 && alreadySafe.OffsetY == 0);

        // 5. 标签栏占满整个顶栏、无水平空白空间 -> 下移避开标签栏高度
        var shiftDown = WindowPolicy.ComputeTopBarAvoidOffset(
            "wps.exe", capsuleLeft: 830, capsuleWidth: 260, capsuleTop: 6, capsuleHeight: 36,
            workLeft: 0, workRight: 1920, windowLeft: 0, windowRight: 1920, windowTop: 0, windowNearTop: true,
            tabStripRight: 1740);
        check("WindowPolicy: 水平空间不足时下移到标签栏下方",
            shiftDown.Shifted
            && shiftDown.Kind == BrowserTabAvoidKind.WpsOffice
            && shiftDown.OffsetX == 0
            && shiftDown.OffsetY > 0
            && 6 + shiftDown.OffsetY >= WindowPolicy.DefaultTabBarHeight);

        // 6. 仅与浏览器右上角控制按钮重叠时向左挪入空白区且标记 WindowButtons
        var hitButtons = WindowPolicy.ComputeTopBarAvoidOffset(
            "firefox", capsuleLeft: 1620, capsuleWidth: 260, capsuleTop: 6, capsuleHeight: 36,
            workLeft: 0, workRight: 1920, windowLeft: 0, windowRight: 1920, windowTop: 0, windowNearTop: true,
            tabStripRight: 700);
        check("WindowPolicy: 仅重叠浏览器右上角控制按钮时向左挪入安全区",
            hitButtons.Shifted
            && hitButtons.Kind == BrowserTabAvoidKind.WindowButtons
            && hitButtons.OffsetX < 0 && hitButtons.OffsetY == 0
            && 1620 + hitButtons.OffsetX + 260 <= 1920 - WindowPolicy.DefaultWindowButtonsWidth - 6 + 1e-9);

        // 7. 未提供 tabStripRight 时自动按默认比例估算，且半屏浏览器可挪至窗外安全空白侧，NaN 输入安全返回 None
        var defaultEst = WindowPolicy.ComputeTopBarAvoidOffset(
            "chrome", capsuleLeft: 830, capsuleWidth: 260, capsuleTop: 6, capsuleHeight: 36,
            workLeft: 0, workRight: 1920, windowLeft: 0, windowRight: 1920, windowTop: 0, windowNearTop: true);
        var halfScreen = WindowPolicy.ComputeTopBarAvoidOffset(
            "brave", capsuleLeft: 700, capsuleWidth: 260, capsuleTop: 6, capsuleHeight: 36,
            workLeft: 0, workRight: 1920, windowLeft: 0, windowRight: 960, windowTop: 0, windowNearTop: true,
            tabStripRight: 800);
        var nanInput = WindowPolicy.ComputeTopBarAvoidOffset(
            "chrome", double.NaN, 260, 6, 36, 0, 1920, 0, 1920, 0, true);
        check("WindowPolicy: 默认标签宽度估算、半屏窗外避让与 NaN 防御均正确",
            defaultEst.Shifted && defaultEst.OffsetX > 0 && defaultEst.OffsetY == 0
            && halfScreen.Shifted && halfScreen.OffsetY == 0 && 700 + halfScreen.OffsetX >= 960 + 6 - 1e-9
            && !nanInput.Shifted && nanInput.OffsetX == 0 && nanInput.OffsetY == 0);
    }

    private static byte[] BuildAirPodsPayload(byte modelHi, byte modelLo, byte statusByte, byte podsByte, byte caseAndChargeByte)
    {
        var buf = new byte[AirPodsBleParser.MinPayloadBytes];
        buf[0] = AirPodsBleParser.ProximityPairingType;
        buf[1] = AirPodsBleParser.MinProximityPairingLength;
        buf[2] = 0x01;
        buf[3] = modelHi;
        buf[4] = modelLo;
        buf[5] = statusByte;
        buf[6] = podsByte;
        buf[7] = caseAndChargeByte;
        return buf;
    }
}
