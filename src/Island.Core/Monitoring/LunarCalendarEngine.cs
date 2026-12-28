using System.Collections.Concurrent;
using System.Globalization;

namespace Island.Core.Monitoring;

/// <summary>中国法定节假日与调休上班标记。</summary>
public enum CalendarHolidayKind
{
    None = 0,
    StatutoryHoliday = 1,
    WorkdayAdjustment = 2,
}

/// <summary>月历单日格子数据（含阳历、农历、24 节气、传统/公历节日及休/班角标）。</summary>
public sealed record CalendarDayCell(
    DateTime Date,
    bool IsCurrentMonth,
    bool IsToday,
    bool IsWeekend,
    int LunarYear,
    int LunarMonth,
    int LunarDay,
    bool IsLeapLunarMonth,
    string LunarMonthName,
    string LunarDayName,
    string DisplaySubLabel,
    string? FestivalName,
    string? SolarTerm,
    CalendarHolidayKind HolidayKind,
    string? StatutoryHolidayName)
{
    public bool IsHoliday => HolidayKind == CalendarHolidayKind.StatutoryHoliday;
    public bool IsWorkdayAdjustment => HolidayKind == CalendarHolidayKind.WorkdayAdjustment;

    /// <summary>角标文字："休" / "班" / ""。</summary>
    public string BadgeText => HolidayKind switch
    {
        CalendarHolidayKind.StatutoryHoliday => "休",
        CalendarHolidayKind.WorkdayAdjustment => "班",
        _ => "",
    };

    /// <summary>次行是否为节日或节气高亮文案。</summary>
    public bool HasHighlightSubLabel => !string.IsNullOrEmpty(FestivalName) || !string.IsNullOrEmpty(SolarTerm);
}

/// <summary>完整 6×7 月历网格（恒定 42 格）。</summary>
public sealed record CalendarMonthGrid(
    int Year,
    int Month,
    string LunarYearHeader,
    IReadOnlyList<CalendarDayCell> Days);

/// <summary>最近一个中国法定节假日倒计时信息。</summary>
public sealed record HolidayCountdown(
    string Name,
    DateTime StartDate,
    DateTime EndDate,
    int DaysRemaining,
    int DurationDays)
{
    /// <summary>今天是否已处于该法定节假日假期内。</summary>
    public bool IsToday => DaysRemaining == 0;
}

/// <summary>
/// 零外部依赖农历月历、24 节气、传统节日与 2026-2027 中国法定节假日/调休引擎。
/// 底层使用 .NET 内置 <see cref="ChineseLunisolarCalendar"/>，并在超出其支持区间（1901-02-19 .. 2101-01-28）时安全降级不抛异常。
/// </summary>
public static class LunarCalendarEngine
{
    private readonly record struct StatutoryPeriod(string Name, DateTime Start, DateTime End);

    private static readonly ChineseLunisolarCalendar LunarCal =
        (ChineseLunisolarCalendar)Calendar.ReadOnly(new ChineseLunisolarCalendar());

    private static readonly string[] HeavenlyStems = { "甲", "乙", "丙", "丁", "戊", "己", "庚", "辛", "壬", "癸" };
    private static readonly string[] EarthlyBranches = { "子", "丑", "寅", "卯", "辰", "巳", "午", "未", "申", "酉", "戌", "亥" };
    private static readonly string[] ZodiacAnimals = { "鼠", "牛", "虎", "兔", "龙", "蛇", "马", "羊", "猴", "鸡", "狗", "猪" };

    private static readonly string[] LunarMonthNames =
    {
        "", "正月", "二月", "三月", "四月", "五月", "六月",
        "七月", "八月", "九月", "十月", "冬月", "腊月"
    };

    private static readonly string[] LunarDayNames =
    {
        "",
        "初一", "初二", "初三", "初四", "初五", "初六", "初七", "初八", "初九", "初十",
        "十一", "十二", "十三", "十四", "十五", "十六", "十七", "十八", "十九", "二十",
        "廿一", "廿二", "廿三", "廿四", "廿五", "廿六", "廿七", "廿八", "廿九", "三十"
    };

    // 按公历年内顺序排列的 24 节气（名称 + 视太阳黄经度数）
    private static readonly (string Name, double LongitudeDeg)[] SolarTerms =
    {
        ("小寒", 285), ("大寒", 300), ("立春", 315), ("雨水", 330),
        ("惊蛰", 345), ("春分",   0), ("清明",  15), ("谷雨",  30),
        ("立夏",  45), ("小满",  60), ("芒种",  75), ("夏至",  90),
        ("小暑", 105), ("大暑", 120), ("立秋", 135), ("处暑", 150),
        ("白露", 165), ("秋分", 180), ("寒露", 195), ("霜降", 210),
        ("立冬", 225), ("小雪", 240), ("大雪", 255), ("冬至", 270),
    };

    // 2026-2027 中国法定节假日放假安排（国务院办公厅公布）
    private static readonly StatutoryPeriod[] OfficialStatutoryPeriods =
    {
        // 2026 年
        new("元旦",   new DateTime(2026, 1, 1),  new DateTime(2026, 1, 3)),
        new("春节",   new DateTime(2026, 2, 15), new DateTime(2026, 2, 23)),
        new("清明节", new DateTime(2026, 4, 4),  new DateTime(2026, 4, 6)),
        new("劳动节", new DateTime(2026, 5, 1),  new DateTime(2026, 5, 5)),
        new("端午节", new DateTime(2026, 6, 19), new DateTime(2026, 6, 21)),
        new("中秋节", new DateTime(2026, 9, 25), new DateTime(2026, 9, 27)),
        new("国庆节", new DateTime(2026, 10, 1), new DateTime(2026, 10, 7)),

        // 2027 年
        new("元旦",   new DateTime(2027, 1, 1),  new DateTime(2027, 1, 3)),
        new("春节",   new DateTime(2027, 2, 5),  new DateTime(2027, 2, 13)),
        new("清明节", new DateTime(2027, 4, 3),  new DateTime(2027, 4, 5)),
        new("劳动节", new DateTime(2027, 5, 1),  new DateTime(2027, 5, 5)),
        new("端午节", new DateTime(2027, 6, 9),  new DateTime(2027, 6, 9)),
        new("中秋节", new DateTime(2027, 9, 15), new DateTime(2027, 9, 15)),
        new("国庆节", new DateTime(2027, 10, 1), new DateTime(2027, 10, 7)),
    };

    private static readonly Dictionary<DateTime, string> OfficialHolidayByDate = BuildOfficialHolidayLookup();

    // 2026-2027 调休上班日
    private static readonly Dictionary<DateTime, string> OfficialWorkdayByDate = new()
    {
        // 2026 年
        [new DateTime(2026, 1, 4)]   = "元旦",
        [new DateTime(2026, 2, 14)]  = "春节",
        [new DateTime(2026, 2, 28)]  = "春节",
        [new DateTime(2026, 5, 9)]   = "劳动节",
        [new DateTime(2026, 9, 20)]  = "国庆节",
        [new DateTime(2026, 10, 10)] = "国庆节",

        // 2027 年
        [new DateTime(2027, 1, 31)]  = "春节",
        [new DateTime(2027, 2, 14)]  = "春节",
        [new DateTime(2027, 5, 8)]   = "劳动节",
        [new DateTime(2027, 9, 26)]  = "国庆节",
        [new DateTime(2027, 10, 9)]  = "国庆节",
    };

    private static readonly ConcurrentDictionary<int, Dictionary<(int Month, int Day), string>> SolarTermCache = new();

    /// <summary>构建指定年月的完整 6×7 日历网格（42 格；默认周一为每周第一列）。</summary>
    public static CalendarMonthGrid BuildMonthGrid(int year, int month, DateTime? today = null, bool mondayFirst = true)
    {
        int safeYear = Math.Clamp(year, 2, 9998);
        int safeMonth = Math.Clamp(month, 1, 12);
        DateTime todayDate = (today ?? DateTime.Today).Date;

        var firstOfMonth = new DateTime(safeYear, safeMonth, 1);
        int firstCol = mondayFirst
            ? (((int)firstOfMonth.DayOfWeek + 6) % 7)
            : (int)firstOfMonth.DayOfWeek;

        DateTime gridStart = firstOfMonth.AddDays(-firstCol);
        var cells = new List<CalendarDayCell>(42);
        for (int i = 0; i < 42; i++)
        {
            DateTime d = gridStart.AddDays(i);
            bool inMonth = d.Year == safeYear && d.Month == safeMonth;
            cells.Add(GetDayInfo(d, isCurrentMonth: inMonth, today: todayDate));
        }

        // 用当月 15 日确定本月的干支生肖年标题（避免 1 月初跨农历年造成歧义）
        var midMonth = new DateTime(safeYear, safeMonth, 15);
        string header = TryGetLunarParts(midMonth, out int lunarYear, out _, out _, out _)
            ? FormatGanZhiYear(lunarYear)
            : "";

        return new CalendarMonthGrid(safeYear, safeMonth, header, cells);
    }

    /// <summary>获取单日的完整阳历/农历/节气/节日与法定休班信息。</summary>
    public static CalendarDayCell GetDayInfo(DateTime date, bool isCurrentMonth = true, DateTime? today = null)
    {
        DateTime d = date.Date;
        DateTime todayDate = (today ?? DateTime.Today).Date;
        bool isWeekend = d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;

        string? solarTerm = GetSolarTerm(d);
        var (holidayKind, statutoryName) = GetHolidayStatus(d);

        int lunarYear = 0;
        int lunarMonth = 0;
        int lunarDay = 0;
        bool isLeap = false;
        string lunarMonthName = "";
        string lunarDayName = "";
        string? traditionalFestival = null;

        if (TryGetLunarParts(d, out lunarYear, out lunarMonth, out lunarDay, out isLeap))
        {
            lunarMonthName = FormatLunarMonthName(lunarMonth, isLeap);
            lunarDayName = FormatLunarDayName(lunarDay);
            traditionalFestival = ResolveTraditionalFestival(d, lunarMonth, lunarDay, isLeap);
        }

        string? solarFestival = ResolveSolarFestival(d.Month, d.Day);
        string? festivalName = PickDisplayFestival(traditionalFestival, solarFestival, solarTerm);

        string subLabel;
        if (!string.IsNullOrEmpty(traditionalFestival))
            subLabel = traditionalFestival;
        else if (IsMajorSolarFestival(solarFestival))
            subLabel = solarFestival!;
        else if (!string.IsNullOrEmpty(solarTerm))
            subLabel = solarTerm;
        else if (!string.IsNullOrEmpty(solarFestival))
            subLabel = solarFestival;
        else if (lunarDay == 1 && !string.IsNullOrEmpty(lunarMonthName))
            subLabel = lunarMonthName;
        else
            subLabel = lunarDayName;

        return new CalendarDayCell(
            Date: d,
            IsCurrentMonth: isCurrentMonth,
            IsToday: d == todayDate,
            IsWeekend: isWeekend,
            LunarYear: lunarYear,
            LunarMonth: lunarMonth,
            LunarDay: lunarDay,
            IsLeapLunarMonth: isLeap,
            LunarMonthName: lunarMonthName,
            LunarDayName: lunarDayName,
            DisplaySubLabel: subLabel,
            FestivalName: festivalName,
            SolarTerm: solarTerm,
            HolidayKind: holidayKind,
            StatutoryHolidayName: statutoryName);
    }

    /// <summary>
    /// 计算距离最近一个中国法定节假日的倒计时。
    /// 若 <paramref name="today"/> 正处于法定假期内，返回 <c>DaysRemaining = 0</c>（<c>IsToday = true</c>）。
    /// 2026-2027 年严格按国务院放假安排；其余年份自动按农历/公历推算 7 大法定节日。
    /// </summary>
    public static HolidayCountdown? GetNextHolidayCountdown(DateTime today)
    {
        DateTime d = today.Date;

        // 1. 先检查官方 2026-2027 法定假期表（若在假期内返回 0 天；若未来存在官方假期则直接命中）
        StatutoryPeriod? bestOfficial = null;
        foreach (var period in OfficialStatutoryPeriods)
        {
            if (d >= period.Start && d <= period.End)
            {
                return new HolidayCountdown(
                    Name: period.Name,
                    StartDate: period.Start,
                    EndDate: period.End,
                    DaysRemaining: 0,
                    DurationDays: (period.End - period.Start).Days + 1);
            }
            if (period.Start > d)
            {
                if (bestOfficial is null || period.Start < bestOfficial.Value.Start)
                    bestOfficial = period;
            }
        }

        // 若查询日期位于 2026-2027 年表覆盖区间内且已找到官方下一假期，直接返回
        if (bestOfficial.HasValue && d.Year is 2026 or 2027)
        {
            var p = bestOfficial.Value;
            return new HolidayCountdown(
                Name: p.Name,
                StartDate: p.Start,
                EndDate: p.End,
                DaysRemaining: (p.Start - d).Days,
                DurationDays: (p.End - p.Start).Days + 1);
        }

        // 2. 兜底动态推算当年与次年的 7 大法定节日（例如 2027-11 月查 2028 元旦，或任意年份）
        var dynamicCandidates = new List<StatutoryPeriod>(14);
        AddDynamicStatutoryHolidays(d.Year, dynamicCandidates);
        if (d.Year < 9999)
            AddDynamicStatutoryHolidays(d.Year + 1, dynamicCandidates);
        if (bestOfficial.HasValue)
            dynamicCandidates.Add(bestOfficial.Value);

        StatutoryPeriod? best = null;
        foreach (var period in dynamicCandidates)
        {
            if (d >= period.Start && d <= period.End)
            {
                return new HolidayCountdown(
                    Name: period.Name,
                    StartDate: period.Start,
                    EndDate: period.End,
                    DaysRemaining: 0,
                    DurationDays: (period.End - period.Start).Days + 1);
            }
            if (period.Start > d && (best is null || period.Start < best.Value.Start))
                best = period;
        }

        if (!best.HasValue)
            return null;

        var chosen = best.Value;
        return new HolidayCountdown(
            Name: chosen.Name,
            StartDate: chosen.Start,
            EndDate: chosen.End,
            DaysRemaining: (chosen.Start - d).Days,
            DurationDays: (chosen.End - chosen.Start).Days + 1);
    }

    /// <summary>获取指定日期的法定休/班标记（2026-2027 国务院安排）。</summary>
    public static (CalendarHolidayKind Kind, string? HolidayName) GetHolidayStatus(DateTime date)
    {
        DateTime d = date.Date;
        if (OfficialHolidayByDate.TryGetValue(d, out string? holidayName))
            return (CalendarHolidayKind.StatutoryHoliday, holidayName);
        if (OfficialWorkdayByDate.TryGetValue(d, out string? workdayName))
            return (CalendarHolidayKind.WorkdayAdjustment, workdayName);
        return (CalendarHolidayKind.None, null);
    }

    /// <summary>获取指定公历日期命中的 24 节气名（北京时间 UTC+8），未命中返回 null。</summary>
    public static string? GetSolarTerm(DateTime date)
    {
        if (date.Year is < 1900 or > 2100) return null;
        var map = SolarTermCache.GetOrAdd(date.Year, ComputeSolarTermsForYear);
        return map.TryGetValue((date.Month, date.Day), out string? name) ? name : null;
    }

    /// <summary>格式化干支与生肖年（如 2026 -&gt; "丙午马年"）。</summary>
    public static string FormatGanZhiYear(int lunarYear)
    {
        if (lunarYear <= 0) return "";
        int stem = ((lunarYear - 4) % 10 + 10) % 10;
        int branch = ((lunarYear - 4) % 12 + 12) % 12;
        return $"{HeavenlyStems[stem]}{EarthlyBranches[branch]}{ZodiacAnimals[branch]}年";
    }

    /// <summary>格式化完整农历日期（如 "丙午马年冬月十九"）；超支持范围返回空串。</summary>
    public static string FormatLunarDate(DateTime date)
    {
        if (!TryGetLunarParts(date.Date, out int year, out int month, out int day, out bool isLeap))
            return "";
        return $"{FormatGanZhiYear(year)}{FormatLunarMonthName(month, isLeap)}{FormatLunarDayName(day)}";
    }

    private static bool TryGetLunarParts(DateTime date, out int lunarYear, out int lunarMonth, out int lunarDay, out bool isLeapMonth)
    {
        DateTime d = date.Date;
        if (d < LunarCal.MinSupportedDateTime || d > LunarCal.MaxSupportedDateTime)
        {
            lunarYear = 0;
            lunarMonth = 0;
            lunarDay = 0;
            isLeapMonth = false;
            return false;
        }

        lunarYear = LunarCal.GetYear(d);
        int rawMonth = LunarCal.GetMonth(d);
        lunarDay = LunarCal.GetDayOfMonth(d);
        int leapMonth = LunarCal.GetLeapMonth(lunarYear);

        if (leapMonth > 0)
        {
            if (rawMonth == leapMonth)
            {
                isLeapMonth = true;
                lunarMonth = leapMonth - 1;
            }
            else if (rawMonth > leapMonth)
            {
                isLeapMonth = false;
                lunarMonth = rawMonth - 1;
            }
            else
            {
                isLeapMonth = false;
                lunarMonth = rawMonth;
            }
        }
        else
        {
            isLeapMonth = false;
            lunarMonth = rawMonth;
        }

        return true;
    }

    private static string FormatLunarMonthName(int lunarMonth, bool isLeap)
    {
        if (lunarMonth is < 1 or > 12) return "";
        return isLeap ? "闰" + LunarMonthNames[lunarMonth] : LunarMonthNames[lunarMonth];
    }

    private static string FormatLunarDayName(int lunarDay)
        => lunarDay is >= 1 and <= 30 ? LunarDayNames[lunarDay] : "";

    private static string? ResolveTraditionalFestival(DateTime date, int lunarMonth, int lunarDay, bool isLeap)
    {
        if (isLeap) return null;

        // 除夕：不依赖固定"腊月三十"，而是判断次日是否为正月初一（自动兼容腊月 29 天小月）
        if (lunarMonth == 12 && lunarDay >= 29 && date < LunarCal.MaxSupportedDateTime)
        {
            if (TryGetLunarParts(date.AddDays(1), out _, out int nextM, out int nextD, out bool nextLeap)
                && !nextLeap && nextM == 1 && nextD == 1)
            {
                return "除夕";
            }
        }

        return (lunarMonth, lunarDay) switch
        {
            (1, 1)   => "春节",
            (1, 15)  => "元宵节",
            (2, 2)   => "龙抬头",
            (5, 5)   => "端午节",
            (7, 7)   => "七夕",
            (7, 15)  => "中元节",
            (8, 15)  => "中秋节",
            (9, 9)   => "重阳节",
            (12, 8)  => "腊八节",
            (12, 23) => "小年",
            _ => null,
        };
    }

    private static string? ResolveSolarFestival(int month, int day) => (month, day) switch
    {
        (1, 1)   => "元旦",
        (2, 14)  => "情人节",
        (3, 8)   => "妇女节",
        (3, 12)  => "植树节",
        (5, 1)   => "劳动节",
        (5, 4)   => "青年节",
        (6, 1)   => "儿童节",
        (7, 1)   => "建党节",
        (8, 1)   => "建军节",
        (9, 10)  => "教师节",
        (10, 1)  => "国庆节",
        (12, 24) => "平安夜",
        (12, 25) => "圣诞节",
        _ => null,
    };

    private static bool IsMajorSolarFestival(string? festival)
        => festival is "元旦" or "劳动节" or "国庆节";

    private static string? PickDisplayFestival(string? traditional, string? solar, string? solarTerm)
    {
        if (!string.IsNullOrEmpty(traditional)) return traditional;
        if (IsMajorSolarFestival(solar)) return solar;
        if (solarTerm == "清明") return "清明节";
        return solar;
    }

    private static Dictionary<DateTime, string> BuildOfficialHolidayLookup()
    {
        var map = new Dictionary<DateTime, string>();
        foreach (var period in OfficialStatutoryPeriods)
        {
            for (DateTime d = period.Start; d <= period.End; d = d.AddDays(1))
                map[d] = period.Name;
        }
        return map;
    }

    private static void AddDynamicStatutoryHolidays(int year, List<StatutoryPeriod> output)
    {
        // 若官方表已包含该年份，优先使用官方精确起止日
        if (year is 2026 or 2027)
        {
            foreach (var p in OfficialStatutoryPeriods)
            {
                if (p.Start.Year == year)
                    output.Add(p);
            }
            return;
        }

        output.Add(new StatutoryPeriod("元旦", new DateTime(year, 1, 1), new DateTime(year, 1, 1)));
        output.Add(new StatutoryPeriod("劳动节", new DateTime(year, 5, 1), new DateTime(year, 5, 1)));
        output.Add(new StatutoryPeriod("国庆节", new DateTime(year, 10, 1), new DateTime(year, 10, 3)));

        // 清明节（由 24 节气精确计算）
        if (year is >= 1900 and <= 2100)
        {
            var terms = SolarTermCache.GetOrAdd(year, ComputeSolarTermsForYear);
            foreach (var kv in terms)
            {
                if (kv.Value == "清明")
                {
                    var qm = new DateTime(year, kv.Key.Month, kv.Key.Day);
                    output.Add(new StatutoryPeriod("清明节", qm, qm));
                    break;
                }
            }
        }

        // 春节 / 端午节 / 中秋节（基于 ChineseLunisolarCalendar 转换）
        TryAddLunarStatutory(year, 1, 1, "春节", output);
        TryAddLunarStatutory(year, 5, 5, "端午节", output);
        TryAddLunarStatutory(year, 8, 15, "中秋节", output);
    }

    private static void TryAddLunarStatutory(int lunarYear, int lunarMonth, int lunarDay, string name, List<StatutoryPeriod> output)
    {
        if (lunarYear < LunarCal.MinSupportedDateTime.Year + 1 || lunarYear > LunarCal.MaxSupportedDateTime.Year - 1)
            return;
        try
        {
            int leapMonth = LunarCal.GetLeapMonth(lunarYear);
            int calMonth = (leapMonth > 0 && lunarMonth >= leapMonth) ? lunarMonth + 1 : lunarMonth;
            DateTime solar = LunarCal.ToDateTime(lunarYear, calMonth, lunarDay, 0, 0, 0, 0).Date;
            output.Add(new StatutoryPeriod(name, solar, solar));
        }
        catch (ArgumentOutOfRangeException)
        {
            // 超出日历边界时静默忽略
        }
    }

    /// <summary>
    /// 基于 Jean Meeus 视太阳黄经公式计算指定公历年全部 24 节气的北京时间（UTC+8）日期。
    /// </summary>
    private static Dictionary<(int Month, int Day), string> ComputeSolarTermsForYear(int year)
    {
        var result = new Dictionary<(int Month, int Day), string>(24);
        double jan1Jd = ToJulianDayUtc(new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        for (int i = 0; i < SolarTerms.Length; i++)
        {
            var (name, targetDeg) = SolarTerms[i];
            double jd = jan1Jd + 5.5 + i * 15.2184;

            for (int iter = 0; iter < 6; iter++)
            {
                double diff = NormalizeAngleSigned(targetDeg - ComputeSolarApparentLongitude(jd));
                jd += diff / 0.9856474;
                if (Math.Abs(diff) < 1e-5) break;
            }

            // 转为北京时间（UTC+8）日期
            DateTime cst = FromJulianDayUtc(jd + 8.0 / 24.0);
            if (cst.Year == year)
                result[(cst.Month, cst.Day)] = name;
        }

        return result;
    }

    private static double ComputeSolarApparentLongitude(double jd)
    {
        double t = (jd - 2451545.0) / 36525.0;
        double l0 = 280.46646 + 36000.76983 * t + 0.0003032 * t * t;
        double m = 357.52911 + 35999.05029 * t - 0.0001537 * t * t;
        double mRad = m * (Math.PI / 180.0);

        double c = (1.914602 - 0.004817 * t - 0.000014 * t * t) * Math.Sin(mRad)
                 + (0.019993 - 0.000101 * t) * Math.Sin(2.0 * mRad)
                 + 0.000289 * Math.Sin(3.0 * mRad);

        double omegaRad = (125.04 - 1934.136 * t) * (Math.PI / 180.0);
        double apparent = l0 + c - 0.00569 - 0.00478 * Math.Sin(omegaRad);
        apparent %= 360.0;
        return apparent < 0 ? apparent + 360.0 : apparent;
    }

    private static double NormalizeAngleSigned(double deg)
    {
        double r = (deg + 180.0) % 360.0;
        if (r < 0) r += 360.0;
        return r - 180.0;
    }

    private static double ToJulianDayUtc(DateTime utc)
        => (utc - new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc)).TotalDays + 2451545.0;

    private static DateTime FromJulianDayUtc(double jd)
        => new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc).AddDays(jd - 2451545.0);
}
