using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Island.App.Animation;
using Island.App.Services;
using Island.App.Themes;
using Island.Core.Monitoring;

namespace Island.App.Controls;

public sealed partial class MonitorPage
{
    // ==================== 二级子视图：月历 / 农历 / 节假日倒计时 + 番茄钟 ====================

    private CalendarMonthGrid GetCachedCalendarGrid(DateTime today)
    {
        int yr = _calYear > 0 ? _calYear : today.Year;
        int mo = _calMonth is >= 1 and <= 12 ? _calMonth : today.Month;
        if (_calGridCache is not null
            && _calGridCache.Year == yr
            && _calGridCache.Month == mo
            && _calGridToday == today)
        {
            return _calGridCache;
        }
        _calYear = yr;
        _calMonth = mo;
        _calGridToday = today;
        _calGridCache = LunarCalendarEngine.BuildMonthGrid(yr, mo, today, mondayFirst: true);
        return _calGridCache;
    }

    private void DrawCalendarAndTimerView(DrawingContext dc, Palette pal, double W, double H, double ppd)
    {
        var today = DateTime.Today;
        var grid = GetCachedCalendarGrid(today);
        double radBtn = pal.SquareCorners ? 3 : 7;
        Color activeTxt = (pal.Accent.R * 299 + pal.Accent.G * 587 + pal.Accent.B * 114) / 1000 > 155
            ? Color.FromRgb(0x14, 0x18, 0x20) : Colors.White;

        // 1. 顶栏：左「← 返回」 ｜ 中「< 2026年12月 > 干支年 今天」 ｜ 右「下一个法定节假日倒计时」
        const double topH = 24;
        double topY = 1;

        var backFt = RenderKit.Text($"← {I18n.T("返回")}", 9.5, _hoverCalBtn == "back" ? pal.Text : pal.TextDim, _hoverCalBtn == "back", ppd, translate: false);
        double backW = Math.Clamp(backFt.WidthIncludingTrailingWhitespace + 14, 52, 92);
        _calBackBtnRect = DrawDetailPillButton(dc, pal, $"← {I18n.T("返回")}", 0, topY, backW, 22, false, _hoverCalBtn == "back", pal.Accent, radBtn, ppd);

        // 右侧：法定节假日倒计时胶囊
        double rightEdge = W;
        var nextHoliday = LunarCalendarEngine.GetNextHolidayCountdown(today);
        if (nextHoliday is not null)
        {
            string hRaw = nextHoliday.IsToday
                ? $"距离 {nextHoliday.Name} 就是今天"
                : $"距离 {nextHoliday.Name} 还有 {nextHoliday.DaysRemaining} 天";
            string hText = I18n.T(hRaw);
            Color hCol = nextHoliday.IsToday ? DownTint(pal) : pal.Accent;
            var hFt = RenderKit.Trimmed(hText, 9.2, hCol, Math.Max(80, W * 0.36), true, ppd);
            double hW = hFt.WidthIncludingTrailingWhitespace + 14;
            var hRect = RenderKit.SafeRect(W - hW, topY + 1, hW, 20);
            dc.DrawRoundedRectangle(RenderKit.Faint(hCol, pal.IsDark ? 0.16 : 0.11),
                RenderKit.PenOf(hCol, 0.75, 0.45), hRect, radBtn, radBtn);
            dc.DrawText(hFt, new Point(hRect.X + 7, hRect.Y + (hRect.Height - hFt.Height) / 2 - 0.2));
            rightEdge = hRect.X - 6;
        }

        // 中部月份导航
        double nx = _calBackBtnRect.Right + 8;
        _calPrevMonthRect = DrawDetailPillButton(dc, pal, "‹", nx, topY, 22, 22, false, _hoverCalBtn == "prev", pal.Accent, radBtn, ppd);
        nx = _calPrevMonthRect.Right + 4;

        string ymStr = I18n.T($"{grid.Year}年{grid.Month}月");
        var ymFt = RenderKit.Text(ymStr, 11, pal.Text, true, ppd, translate: false);
        dc.DrawText(ymFt, new Point(nx + 2, topY + (22 - ymFt.Height) / 2));
        nx += ymFt.WidthIncludingTrailingWhitespace + 6;

        _calNextMonthRect = DrawDetailPillButton(dc, pal, "›", nx, topY, 22, 22, false, _hoverCalBtn == "next", pal.Accent, radBtn, ppd);
        nx = _calNextMonthRect.Right + 5;

        bool isCurrentMonth = grid.Year == today.Year && grid.Month == today.Month;
        string todayLbl = I18n.T("今天");
        var todayFt = RenderKit.Text(todayLbl, 9.0, pal.Text, true, ppd, translate: false);
        double todayW = Math.Max(34, todayFt.WidthIncludingTrailingWhitespace + 10);
        if (nx + todayW <= rightEdge)
        {
            _calTodayBtnRect = DrawDetailPillButton(dc, pal, todayLbl, nx, topY + 1, todayW, 20,
                isCurrentMonth, _hoverCalBtn == "today", pal.Accent, radBtn, ppd);
            nx = _calTodayBtnRect.Right + 6;
        }
        else
        {
            _calTodayBtnRect = Rect.Empty;
        }

        if (!string.IsNullOrEmpty(grid.LunarYearHeader) && rightEdge - nx >= 46)
        {
            var gzFt = RenderKit.Trimmed(grid.LunarYearHeader, 9.2, pal.TextTertiary, rightEdge - nx, false, ppd);
            dc.DrawText(gzFt, new Point(nx, topY + (22 - gzFt.Height) / 2));
        }

        // 2. 主体分区：上 6×7 月历卡 + 下 倒计时/番茄钟控制卡
        const double cardGap = 7;
        double bodyY = topY + topH + 5;
        double bodyH = Math.Max(160, H - bodyY - 2);
        double timerCardH = Math.Clamp(Math.Floor(bodyH * 0.255), 74, 86);
        double calCardH = Math.Max(120, bodyH - cardGap - timerCardH);

        var calCard = RenderKit.SafeRect(0, bodyY, W, calCardH);
        var timerCard = RenderKit.SafeRect(0, bodyY + calCardH + cardGap, W, timerCardH);
        DrawCard(dc, calCard, pal);
        DrawCard(dc, timerCard, pal);

        DrawCalendarGridCard(dc, pal, grid, calCard, activeTxt, ppd);
        DrawTimerControlCard(dc, pal, timerCard, activeTxt, ppd);
    }

    private void DrawCalendarGridCard(DrawingContext dc, Palette pal, CalendarMonthGrid grid, Rect card, Color activeTxt, double ppd)
    {
        const double padX = 8;
        const double padY = 6;
        double innerX = card.X + padX;
        double innerW = Math.Max(70, card.Width - padX * 2);
        double colW = innerW / 7.0;

        // 星期头（周一 ~ 周日）
        string[] weekDays = { "一", "二", "三", "四", "五", "六", "日" };
        const double headerH = 16;
        double y = card.Y + padY;
        for (int c = 0; c < 7; c++)
        {
            bool weekend = c >= 5;
            var wf = RenderKit.Text(weekDays[c], 9.2, weekend ? UpTint(pal) : pal.TextTertiary, true, ppd);
            dc.DrawText(wf, new Point(innerX + c * colW + (colW - wf.Width) / 2, y + (headerH - wf.Height) / 2));
        }
        y += headerH + 2;

        // 6×7 日历网格
        double gridH = Math.Max(60, card.Bottom - padY - y);
        double rowH = gridH / 6.0;
        double cellRad = pal.SquareCorners ? 2.5 : 6;
        Color holidayC = DownTint(pal);
        Color workC = UpTint(pal);

        _calCellRects.Clear();
        int count = Math.Min(42, grid.Days.Count);
        for (int i = 0; i < count; i++)
        {
            var cell = grid.Days[i];
            int row = i / 7;
            int col = i % 7;
            var cellRect = RenderKit.SafeRect(innerX + col * colW + 1.5, y + row * rowH + 1, Math.Max(10, colW - 3), Math.Max(12, rowH - 2));
            _calCellRects.Add(cellRect);

            bool hover = i == _hoverCalCellIdx;
            if (cell.IsToday)
            {
                dc.DrawRoundedRectangle(RenderKit.BrushOf(pal.Accent), null, cellRect, cellRad, cellRad);
            }
            else if (hover)
            {
                dc.DrawRoundedRectangle(RenderKit.Faint(pal.Text, pal.IsDark ? 0.09 : 0.06), null, cellRect, cellRad, cellRad);
            }
            else if (cell.IsHoliday && cell.IsCurrentMonth)
            {
                dc.DrawRoundedRectangle(RenderKit.Faint(holidayC, pal.IsDark ? 0.08 : 0.07), null, cellRect, cellRad, cellRad);
            }

            double alpha = cell.IsCurrentMonth ? 1.0 : 0.36;
            Color dayColor = cell.IsToday ? activeTxt
                : cell.IsWeekend ? (cell.IsCurrentMonth ? UpTint(pal) : Color.FromArgb((byte)(alpha * 255), pal.TextDim.R, pal.TextDim.G, pal.TextDim.B))
                : (cell.IsCurrentMonth ? pal.Text : Color.FromArgb((byte)(alpha * 255), pal.TextDim.R, pal.TextDim.G, pal.TextDim.B));

            var dayFt = RenderKit.Text(cell.Date.Day.ToString(), 11, dayColor, cell.IsToday || cell.IsCurrentMonth, ppd, translate: false);
            double dayY = cellRect.Y + Math.Max(1, (cellRect.Height - 22) / 2);
            dc.DrawText(dayFt, new Point(cellRect.X + (cellRect.Width - dayFt.Width) / 2, dayY));

            // 休 / 班 角标
            if (cell.HolidayKind != CalendarHolidayKind.None)
            {
                Color badgeCol = cell.IsHoliday ? holidayC : workC;
                Color badgeTextCol = cell.IsToday ? activeTxt : badgeCol;
                var bFt = RenderKit.Text(cell.BadgeText, 7.5, badgeTextCol, true, ppd);
                double bw = Math.Max(11, bFt.WidthIncludingTrailingWhitespace + 3);
                var bRect = RenderKit.SafeRect(cellRect.Right - bw - 1.5, cellRect.Y + 1.5, bw, 10.5);
                dc.DrawRoundedRectangle(
                    cell.IsToday ? RenderKit.Faint(activeTxt, 0.22) : RenderKit.Faint(badgeCol, pal.IsDark ? 0.22 : 0.16),
                    null, bRect, 2.5, 2.5);
                dc.DrawText(bFt, new Point(bRect.X + (bRect.Width - bFt.Width) / 2, bRect.Y + (bRect.Height - bFt.Height) / 2 - 0.2));
            }

            // 农历 / 节气 / 节日次行
            if (!string.IsNullOrEmpty(cell.DisplaySubLabel) && cellRect.Height >= 24)
            {
                Color subColor = cell.IsToday ? activeTxt
                    : (cell.HasHighlightSubLabel && cell.IsCurrentMonth ? pal.Accent
                    : (cell.IsCurrentMonth ? pal.TextTertiary : Color.FromArgb((byte)(alpha * 255), pal.TextTertiary.R, pal.TextTertiary.G, pal.TextTertiary.B)));
                var subFt = RenderKit.Trimmed(cell.DisplaySubLabel, 8.0, subColor, Math.Max(14, cellRect.Width - 4), cell.HasHighlightSubLabel && cell.IsCurrentMonth, ppd);
                dc.DrawText(subFt, new Point(cellRect.X + (cellRect.Width - subFt.Width) / 2, cellRect.Bottom - subFt.Height - 1.5));
            }
        }
    }

    private void DrawTimerControlCard(DrawingContext dc, Palette pal, Rect card, Color activeTxt, double ppd)
    {
        const double padX = 11;
        double x0 = card.X + padX;
        double y0 = card.Y + 8;
        double radBtn = pal.SquareCorners ? 3 : 7;
        var snap = Countdown;

        // 左侧区：标题 + 大号剩余时间 + 细进度条
        double leftW = Math.Clamp(card.Width * 0.31, 130, 175);
        dc.DrawRoundedRectangle(RenderKit.BrushOf(pal.Accent), null, RenderKit.SafeRect(x0, y0 + 2, 3, 10), 1.5, 1.5);
        string titleLabel = $"{I18n.T("倒计时")} / {I18n.T("番茄钟")}";
        var tFt = RenderKit.Trimmed(titleLabel, 9.8, pal.TextDim, leftW - 10, true, ppd);
        dc.DrawText(tFt, new Point(x0 + 7, y0));

        string readout = snap.State switch
        {
            CountdownState.Running or CountdownState.Paused => snap.FormattedRemaining,
            CountdownState.Finished => I18n.T("计时结束"),
            _ => CountdownTimerEngine.FormatDuration(TimeSpan.FromMinutes(Math.Clamp(CustomTimerMinutes, 1, 180))),
        };
        Color readoutColor = snap.IsFinished ? pal.Warning
            : snap.IsRunning ? pal.Accent
            : pal.Text;
        var rFt = RenderKit.Trimmed(readout, snap.IsFinished ? 15 : 21, readoutColor, leftW, true, ppd);
        double readoutY = y0 + 16;
        dc.DrawText(rFt, new Point(x0, readoutY));

        double barY = Math.Min(card.Bottom - 10, readoutY + 28);
        var barRect = RenderKit.SafeRect(x0, barY, leftW - 6, 4.5);
        double progress = snap.State == CountdownState.Idle ? 0 : snap.Progress;
        GradientBar(dc, barRect, progress, pal.Accent, snap.IsFinished ? pal.Warning : DownTint(pal), pal);

        // 右侧区（两排紧凑控制条）：上排 预设 5m/15m/25m/45m + 自定义分钟；下排 主操作 + 次操作
        double rightX = x0 + leftW + 8;
        double rightW = Math.Max(120, card.Right - padX - rightX);

        double row1Y = card.Y + 9;
        double px = rightX;
        for (int i = 0; i < CountdownTimerEngine.DefaultPresetMinutes.Length && i < _calPresetRects.Length; i++)
        {
            int mins = CountdownTimerEngine.DefaultPresetMinutes[i];
            string pLbl = $"{mins}m";
            bool selected = snap.State == CountdownState.Idle && CustomTimerMinutes == mins;
            double pw = 36;
            if (px + pw <= card.Right - padX)
            {
                _calPresetRects[i] = DrawDetailPillButton(dc, pal, pLbl, px, row1Y, pw, 22,
                    selected, _hoverCalBtn == $"preset{i}", pal.Accent, radBtn, ppd);
                px += pw + 4;
            }
            else
            {
                _calPresetRects[i] = Rect.Empty;
            }
        }

        // 自定义分钟步进器（- / 25 分钟 / +）
        double remW = card.Right - padX - px;
        if (remW >= 78)
        {
            double stepX = card.Right - padX - Math.Min(remW, 114);
            _calMinusRect = DrawDetailPillButton(dc, pal, "−", stepX, row1Y, 22, 22, false, _hoverCalBtn == "minus", pal.Accent, radBtn, ppd);
            double plusX = card.Right - padX - 22;
            _calPlusRect = DrawDetailPillButton(dc, pal, "+", plusX, row1Y, 22, 22, false, _hoverCalBtn == "plus", pal.Accent, radBtn, ppd);
            double midX = _calMinusRect.Right + 3;
            double midW = Math.Max(26, plusX - 3 - midX);
            string customLbl = I18n.T($"{CustomTimerMinutes} 分钟");
            _calCustomStartRect = DrawDetailPillButton(dc, pal, customLbl, midX, row1Y, midW, 22,
                false, _hoverCalBtn == "custom", pal.Accent, radBtn, ppd);
        }
        else
        {
            _calMinusRect = _calCustomStartRect = _calPlusRect = Rect.Empty;
        }

        // 第二排：状态主/次动作按钮
        double row2Y = card.Bottom - 31;
        string primaryLbl = snap.State switch
        {
            CountdownState.Running => I18n.T("暂停"),
            CountdownState.Paused => I18n.T("继续"),
            CountdownState.Finished => I18n.T("再来一次"),
            _ => I18n.T("开始"),
        };
        string? secondaryLbl = snap.State switch
        {
            CountdownState.Running or CountdownState.Paused => I18n.T("重置"),
            CountdownState.Finished => I18n.T("知道了"),
            _ => null,
        };

        double primaryW = secondaryLbl is null ? Math.Min(136, rightW) : Math.Min(116, (rightW - 6) * 0.56);
        _calPrimaryActionRect = DrawDetailPillButton(dc, pal, primaryLbl, rightX, row2Y, primaryW, 23,
            true, _hoverCalBtn == "primary", snap.IsFinished ? pal.Warning : pal.Accent, radBtn, ppd);

        if (secondaryLbl is not null)
        {
            double secX = _calPrimaryActionRect.Right + 6;
            double secW = Math.Min(98, Math.Max(52, card.Right - padX - secX));
            _calSecondaryActionRect = DrawDetailPillButton(dc, pal, secondaryLbl, secX, row2Y, secW, 23,
                false, _hoverCalBtn == "secondary", pal.Accent, radBtn, ppd);
        }
        else
        {
            _calSecondaryActionRect = Rect.Empty;
            // 空闲提示文字
            double hintX = _calPrimaryActionRect.Right + 8;
            double hintW = card.Right - padX - hintX;
            if (hintW > 40)
            {
                var hFt = RenderKit.Trimmed(I18n.T("空闲"), 9.2, pal.TextTertiary, hintW, false, ppd);
                dc.DrawText(hFt, new Point(hintX, row2Y + (23 - hFt.Height) / 2));
            }
        }
    }
}
