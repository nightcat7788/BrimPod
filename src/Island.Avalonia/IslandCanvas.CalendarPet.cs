using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Island.App.Animation;
using Island.App.Themes;
using Island.Core.Monitoring;

namespace Island.Avalonia;

public sealed partial class IslandCanvas
{
    /// <summary>打开监控页二级「月历与倒计时」子视图（不新增第 7 个顶栏页签）。</summary>
    public void OpenCalendarSubView()
    {
        bool wasPet = _monitorSubView == MonitorSubView.Pet;
        var today = DateTime.Today;
        if (_calYear <= 0 || _calMonth is < 1 or > 12)
        {
            _calYear = today.Year;
            _calMonth = today.Month;
        }
        _monitorSubView = MonitorSubView.Calendar;
        _hoverCalEntry = false;
        _hoverTrafficEntry = false;
        _hoverPetEntry = false;
        HoverProcessCard = false;
        _hoverCalBtn = null;
        _hoverPetBtn = null;
        _petStageHover = false;
        _petStageDetector.Reset();
        CancelPetStagePress();
        Cursor = null;
        MarkDirty();
        if (wasPet) PetSubViewChanged?.Invoke();
    }

    /// <summary>打开监控页二级「宠物伙伴」子视图（不新增第 7 个顶栏页签）。</summary>
    public void OpenPetSubView()
    {
        bool changed = _monitorSubView != MonitorSubView.Pet;
        _monitorSubView = MonitorSubView.Pet;
        _hoverCalEntry = false;
        _hoverTrafficEntry = false;
        _hoverPetEntry = false;
        HoverProcessCard = false;
        _hoverCalBtn = null;
        _hoverPetBtn = null;
        _petStageHover = false;
        _petStageLook = new Point(0, 0);
        _petStageDetector.Reset();
        CancelPetStagePress();
        Cursor = null;
        MarkDirty();
        if (changed) PetSubViewChanged?.Invoke();
    }

    /// <summary>若当前处于监控页二级子视图（流量统计、月历倒计时或宠物伙伴）则优先退回监控主视图并返回 true。</summary>
    public bool ExitMonitorSubView()
    {
        if (_monitorSubView == MonitorSubView.Main) return false;
        if (_monitorSubView == MonitorSubView.Traffic) return ExitTrafficDetail();
        bool wasPet = _monitorSubView == MonitorSubView.Pet;
        _monitorSubView = MonitorSubView.Main;
        _hoverCalBtn = null;
        _hoverPetBtn = null;
        _petStageHover = false;
        _petStageDetector.Reset();
        CancelPetStagePress();
        Cursor = null;
        MarkDirty();
        if (wasPet) PetSubViewChanged?.Invoke();
        return true;
    }

    // ==================== 监控页二级下钻：宠物伙伴子视图 ====================

    private void DrawPetCompanionSubView(DrawingContext dc, Palette pal, Rect r, double y0)
    {
        _petBackBtn = _petDetachBtn = _petStageRect = _petStylePrevBtn = _petStyleNextBtn = _petColorPrevBtn = _petColorNextBtn = default;
        for (int i = 0; i < _petActionBtns.Length; i++) _petActionBtns[i] = default;
        for (int i = 0; i < _petAccBtns.Length; i++) _petAccBtns[i] = default;

        const double pad = 16;
        double left = r.X + pad;
        double W = Math.Max(220, r.Width - pad * 2);
        double cardRad = pal.SquareCorners ? 3 : 11;
        double btnRad = pal.SquareCorners ? 3 : 7;

        var st = _petState;
        int level = Math.Max(1, st.Level);
        int span = Math.Max(1, st.LevelSpan);
        double frac = st.IsMaxLevel ? 1.0 : Math.Clamp((double)st.LevelProgress / span, 0.0, 1.0);
        string moodLabel = I18n.T(PetCompanionCatalog.GetMoodLabel(st.EffectiveMood));

        Rect PillBtn(string key, string text, double x, double y, double w, double h, bool primary = false, bool disabled = false)
        {
            bool hov = !disabled && _hoverPetBtn == key;
            var rect = SafeRect(x, y, w, h);
            IBrush bg = disabled
                ? RenderKit.Faint(pal.Track, 0.42)
                : primary
                    ? RenderKit.Faint(pal.Accent, hov ? 1.0 : 0.88)
                    : RenderKit.Faint(pal.Elevated, hov ? 0.98 : 0.84);
            IPen? pen = primary
                ? null
                : RenderKit.PenOf(hov ? pal.Accent : pal.Rim, 0.85, disabled ? 0.30 : (hov ? 0.78 : 0.52));
            dc.DrawRectangle(bg, pen, new RoundedRect(rect, btnRad));
            Color fg = disabled ? pal.TextTertiary : (primary ? pal.Surface : (hov ? pal.Text : pal.TextDim));
            var ft = RenderKit.Trimmed(I18n.T(text), 9.8, fg, Math.Max(24, rect.Width - 10), primary || hov);
            dc.DrawText(ft, new Point(
                rect.X + (rect.Width - ft.WidthIncludingTrailingWhitespace) / 2,
                rect.Y + (rect.Height - ft.Height) / 2 - 0.3));
            return rect;
        }

        // ① 顶部控制栏：← 返回 | 宠物伙伴 | 放到桌面/收回灵动岛 | 当前心情胶囊
        var backFt = RenderKit.Text("← 返回", 9.8, pal.TextDim);
        double backW = Math.Clamp(backFt.WidthIncludingTrailingWhitespace + 16, 56, 92);
        _petBackBtn = PillBtn("back", "← 返回", left, y0, backW, 22);

        var moodBadgeFt = RenderKit.Trimmed(moodLabel, 9.6, pal.Accent, 136, true);
        double moodBadgeW = Math.Clamp(moodBadgeFt.WidthIncludingTrailingWhitespace + 16, 54, 148);
        var moodBadgeRect = SafeRect(left + W - moodBadgeW, y0 + 1, moodBadgeW, 20);
        dc.DrawRectangle(RenderKit.Faint(pal.Accent, pal.IsDark ? 0.18 : 0.12),
            RenderKit.PenOf(pal.Accent, 0.75, 0.50), new RoundedRect(moodBadgeRect, pal.SquareCorners ? 3 : 10));
        dc.DrawText(moodBadgeFt, new Point(
            moodBadgeRect.X + (moodBadgeRect.Width - moodBadgeFt.WidthIncludingTrailingWhitespace) / 2,
            moodBadgeRect.Y + (moodBadgeRect.Height - moodBadgeFt.Height) / 2 - 0.3));

        string detachLabel = _petDetached ? "收回灵动岛" : "放到桌面";
        var detachFt = RenderKit.Trimmed(I18n.T(detachLabel), 9.6, pal.Text, 136, true);
        double detachW = Math.Clamp(detachFt.WidthIncludingTrailingWhitespace + 18, 72, 144);
        _petDetachBtn = PillBtn("detach", detachLabel, moodBadgeRect.X - detachW - 6, y0, detachW, 22, primary: _petDetached);

        double titleAvail = Math.Max(48, _petDetachBtn.X - (_petBackBtn.Right + 10) - 6);
        var titleFt = RenderKit.Trimmed(I18n.T("宠物伙伴"), 12.5, pal.Text, titleAvail, true);
        dc.DrawText(titleFt, new Point(_petBackBtn.Right + 10, y0 + (22 - titleFt.Height) / 2));

        // ② 主视觉区：左大号互动舞台 + 右好感进度/今日统计/3 轻互动按钮
        double heroY = y0 + 28;
        const double heroH = 148;
        const double colGap = 10;
        double stageW = Math.Clamp(W * 0.40, 180, 220);
        double infoW = Math.Max(180, W - stageW - colGap);

        _petStageRect = SafeRect(left, heroY, stageW, heroH);
        bool stageGlow = _petStageHover || st.PurrIntensity > 0.05 || st.CelebrateIntensity > 0.05;
        dc.DrawRectangle(
            RenderKit.Faint(pal.Elevated, pal.IsDark ? 0.90 : 0.96),
            RenderKit.PenOf(stageGlow ? pal.Accent : pal.Rim, stageGlow ? 1.1 : 0.8, stageGlow ? 0.78 : 0.52),
            new RoundedRect(_petStageRect, cardRad));

        // 实时 2x 宠物矢量预览（跟随光标、点击戳戳、悬停轻抚触发呼噜；拖出至桌面时轻度柔化并显示悬浮徽标）
        _petStageCenter = new Point(_petStageRect.X + _petStageRect.Width * 0.5, _petStageRect.Y + _petStageRect.Height * 0.44);
        Pet.CpuTemp = Snapshot?.CpuTemp;
        Pet.DiskActive = OperatingSystem.IsMacOS() ? 0 : (Snapshot?.DiskUsagePercent ?? 0);
        Pet.SurfaceColor = pal.Elevated;
        Pet.AccentColor = pal.Accent;
        Pet.Draw(dc, _petStageCenter.X, _petStageCenter.Y, 1.58, _petDetached ? 0.46 : 1.0, _petStageLook, _petStageHover);

        // 已在桌面悬浮徽标（舞台左上角）
        if (_petDetached)
        {
            var floatFt = RenderKit.Trimmed(I18n.T("已在桌面悬浮"), 8.8, pal.Accent, stageW * 0.62, true);
            double fw = Math.Clamp(floatFt.WidthIncludingTrailingWhitespace + 12, 52, stageW - 16);
            var fRect = SafeRect(_petStageRect.X + 8, _petStageRect.Y + 8, fw, 18);
            dc.DrawRectangle(RenderKit.Faint(pal.Accent, pal.IsDark ? 0.22 : 0.14),
                RenderKit.PenOf(pal.Accent, 0.8, 0.65), new RoundedRect(fRect, pal.SquareCorners ? 3 : 9));
            dc.DrawText(floatFt, new Point(
                fRect.X + (fRect.Width - floatFt.WidthIncludingTrailingWhitespace) / 2,
                fRect.Y + (fRect.Height - floatFt.Height) / 2 - 0.3));
        }

        // 舞台右上角：瞬态互动情绪气泡芯片
        if (st.Bubble.Active && !string.IsNullOrWhiteSpace(st.Bubble.Text))
        {
            double fade = Math.Clamp(st.Bubble.RemainingSeconds / 0.25, 0.0, 1.0);
            var bFt = RenderKit.Trimmed(I18n.T(st.Bubble.Text), 9.4, pal.Text, stageW * 0.62, true);
            double bw = Math.Clamp(bFt.WidthIncludingTrailingWhitespace + 14, 38, stageW - 16);
            var bRect = SafeRect(_petStageRect.Right - bw - 8, _petStageRect.Y + 8, bw, 20);
            using (dc.PushOpacity(fade))
            {
                dc.DrawRectangle(RenderKit.Faint(pal.Surface, 0.95), RenderKit.PenOf(pal.Accent, 0.85, 0.7),
                    new RoundedRect(bRect, pal.SquareCorners ? 3 : 10));
                dc.DrawText(bFt, new Point(
                    bRect.X + (bRect.Width - bFt.WidthIncludingTrailingWhitespace) / 2,
                    bRect.Y + (bRect.Height - bFt.Height) / 2 - 0.3));
            }
        }

        // 舞台底部提示语
        string stageTip = _petDetached ? "悬停轻抚小形象可触发呼噜互动" : "拖出宠物或点击放到桌面";
        var tipFt = RenderKit.Trimmed(I18n.T(stageTip), 8.8, pal.TextTertiary, stageW - 16, false);
        dc.DrawText(tipFt, new Point(
            _petStageRect.X + (_petStageRect.Width - tipFt.WidthIncludingTrailingWhitespace) / 2,
            _petStageRect.Bottom - tipFt.Height - 8));

        // 右卡：等级、亲密度进度条、今日统计、3 个轻互动按钮
        var infoCard = SafeRect(_petStageRect.Right + colGap, heroY, infoW, heroH);
        dc.DrawRectangle(
            RenderKit.Faint(pal.Elevated, pal.IsDark ? 0.88 : 0.95),
            RenderKit.PenOf(pal.Rim, 0.8, 0.52),
            new RoundedRect(infoCard, cardRad));

        double ix = infoCard.X + 12;
        double iw = Math.Max(120, infoCard.Width - 24);
        double iy = infoCard.Y + 11;

        var lvBadgeFt = RenderKit.Text($"Lv.{level}", 10.5, pal.Surface, true);
        double lvBadgeW = Math.Max(36, lvBadgeFt.WidthIncludingTrailingWhitespace + 12);
        var lvBadgeRect = SafeRect(ix, iy, lvBadgeW, 20);
        dc.DrawRectangle(RenderKit.BrushOf(pal.Accent), null, new RoundedRect(lvBadgeRect, pal.SquareCorners ? 3 : 10));
        dc.DrawText(lvBadgeFt, new Point(
            lvBadgeRect.X + (lvBadgeRect.Width - lvBadgeFt.WidthIncludingTrailingWhitespace) / 2,
            lvBadgeRect.Y + (lvBadgeRect.Height - lvBadgeFt.Height) / 2 - 0.3));

        string progressLabel = st.IsMaxLevel ? I18n.T("已满级") : $"{st.LevelProgress}/{span}";
        var progFt = RenderKit.Text(progressLabel, 10, st.IsMaxLevel ? pal.Accent : pal.TextDim, true);
        dc.DrawText(progFt, new Point(ix + iw - progFt.WidthIncludingTrailingWhitespace, iy + 3));

        double affAvail = Math.Max(48, (ix + iw - progFt.WidthIncludingTrailingWhitespace) - (lvBadgeRect.Right + 8) - 6);
        var affFt = RenderKit.Trimmed(I18n.T("亲密度"), 11, pal.Text, affAvail, true);
        dc.DrawText(affFt, new Point(lvBadgeRect.Right + 8, iy + 2.5));

        // 亲密进度条
        double barY = iy + 27;
        dc.DrawRectangle(RenderKit.BrushOf(pal.Track), null, new RoundedRect(SafeRect(ix, barY, iw, 6), 3));
        if (frac > 0.005)
            dc.DrawRectangle(RenderKit.BrushOf(pal.Accent), null, new RoundedRect(SafeRect(ix, barY, Math.Max(6, iw * frac), 6), 3));

        // 今日陪伴与互动统计
        double statY = barY + 13;
        string compStr = I18n.T($"已陪伴 {st.TodayCompanionMinutes} 分钟");
        string interStr = I18n.T($"{st.TodayInteractions} 次互动");
        var statFt = RenderKit.Trimmed($"{compStr} · {interStr}", 9.6, pal.TextDim, iw, false);
        dc.DrawText(statFt, new Point(ix, statY));

        string moodRowText = $"{I18n.T("当前心情")}: {moodLabel}";
        var moodRowFt = RenderKit.Trimmed(moodRowText, 9.4, pal.TextTertiary, iw, false);
        dc.DrawText(moodRowFt, new Point(ix, statY + 17));

        // 3 个轻互动按钮：摸摸头 / 投喂零食 / 逗一逗
        double actY = infoCard.Bottom - 40;
        const double actGap = 6, actH = 29;
        double actW = Math.Max(50, (iw - actGap * 2) / 3.0);
        _petActionBtns[0] = PillBtn("act0", "摸摸头", ix, actY, actW, actH, primary: true);
        _petActionBtns[1] = PillBtn("act1", "投喂零食", ix + actW + actGap, actY, actW, actH);
        _petActionBtns[2] = PillBtn("act2", "逗一逗", ix + (actW + actGap) * 2, actY, actW, actH);

        // ③ 配饰选择器卡片（2 行 × 4 列，解锁可点、未解锁灰显 Lv.X 解锁）
        double accCardY = heroY + heroH + 10;
        const double accCardH = 98;
        var accCard = SafeRect(left, accCardY, W, accCardH);
        dc.DrawRectangle(
            RenderKit.Faint(pal.Elevated, pal.IsDark ? 0.88 : 0.95),
            RenderKit.PenOf(pal.Rim, 0.8, 0.52),
            new RoundedRect(accCard, cardRad));

        double ax0 = accCard.X + 12;
        double aw = Math.Max(180, accCard.Width - 24);
        var accTitleFt = RenderKit.Text("配饰", 10.8, pal.Text, true);
        dc.DrawText(accTitleFt, new Point(ax0, accCard.Y + 8));

        string effAccLabel = PetCompanionCatalog.TryGetAccessory(st.EffectiveAccessory, out var effInfo)
            ? I18n.T(effInfo.Label) : I18n.T("无配饰");
        var effAccFt = RenderKit.Trimmed(effAccLabel, 9.4, pal.TextTertiary, aw * 0.5, false);
        dc.DrawText(effAccFt, new Point(ax0 + aw - effAccFt.WidthIncludingTrailingWhitespace, accCard.Y + 9));

        const double cellGapX = 6, cellGapY = 6, cellH = 28;
        double cellW = Math.Max(46, (aw - cellGapX * 3) / 4.0);
        double gridTop = accCard.Y + 29;
        for (int i = 0; i < PetAccessoryOrder.Length && i < _petAccBtns.Length; i++)
        {
            string accId = PetAccessoryOrder[i];
            if (!PetCompanionCatalog.TryGetAccessory(accId, out var info)) continue;
            bool unlocked = level >= info.UnlockLevel;
            bool selected = string.Equals(ConfiguredPetAccessory, accId, StringComparison.OrdinalIgnoreCase);
            bool hov = unlocked && _hoverPetBtn == $"acc{i}";
            int row = i / 4;
            int col = i % 4;
            var cell = SafeRect(ax0 + col * (cellW + cellGapX), gridTop + row * (cellH + cellGapY), cellW, cellH);
            _petAccBtns[i] = cell;

            IBrush bg = !unlocked
                ? RenderKit.Faint(pal.Track, 0.36)
                : selected
                    ? RenderKit.Faint(pal.Accent, pal.IsDark ? 0.24 : 0.16)
                    : RenderKit.Faint(pal.Surface, hov ? 0.92 : 0.66);
            IPen pen = !unlocked
                ? RenderKit.PenOf(pal.Rim, 0.7, 0.28)
                : RenderKit.PenOf(selected || hov ? pal.Accent : pal.Rim, selected ? 1.05 : 0.8, selected ? 0.85 : (hov ? 0.7 : 0.45));
            dc.DrawRectangle(bg, pen, new RoundedRect(cell, btnRad));

            if (unlocked)
            {
                var lblFt = RenderKit.Trimmed(I18n.T(info.Label), 9.6, selected ? pal.Accent : pal.Text, cell.Width - 10, selected || hov);
                dc.DrawText(lblFt, new Point(
                    cell.X + (cell.Width - lblFt.WidthIncludingTrailingWhitespace) / 2,
                    cell.Y + (cell.Height - lblFt.Height) / 2 - 0.3));
            }
            else
            {
                var lblFt = RenderKit.Trimmed(I18n.T(info.Label), 8.6, pal.TextTertiary, cell.Width - 8, false);
                var lockFt = RenderKit.Trimmed(I18n.T($"Lv.{info.UnlockLevel} 解锁"), 8.0, pal.TextTertiary, cell.Width - 8, false);
                dc.DrawText(lblFt, new Point(
                    cell.X + (cell.Width - lblFt.WidthIncludingTrailingWhitespace) / 2,
                    cell.Y + 2));
                dc.DrawText(lockFt, new Point(
                    cell.X + (cell.Width - lockFt.WidthIncludingTrailingWhitespace) / 2,
                    cell.Y + cell.Height - lockFt.Height - 2));
            }
        }

        // ④ 外观与配色快捷切换栏（款式 & 配色双循环器）
        double lookY = accCardY + accCardH + 10;
        double lookH = Math.Clamp(r.Bottom - lookY - 12, 48, 58);
        var lookCard = SafeRect(left, lookY, W, lookH);
        dc.DrawRectangle(
            RenderKit.Faint(pal.Elevated, pal.IsDark ? 0.88 : 0.95),
            RenderKit.PenOf(pal.Rim, 0.8, 0.52),
            new RoundedRect(lookCard, cardRad));

        double lx0 = lookCard.X + 12;
        double lw = Math.Max(180, lookCard.Width - 24);
        var lookTitleFt = RenderKit.Text("外观与配色", 10.2, pal.TextDim, true);
        dc.DrawText(lookTitleFt, new Point(lx0, lookCard.Y + 6));

        double cycY = lookCard.Y + 24;
        const double cycH = 24, arrowW = 24;
        double halfW = Math.Max(90, (lw - 10) / 2.0);

        string curStyleLabel = Pet.Style;
        foreach (var (id, lbl) in PetFaceAv.Styles)
            if (id == Pet.Style) { curStyleLabel = I18n.T(lbl); break; }
        string curColorLabel = Pet.ColorTheme;
        foreach (var (id, lbl) in PetFaceAv.ColorThemes)
            if (id == Pet.ColorTheme) { curColorLabel = I18n.T(lbl); break; }

        void DrawCycler(string prevKey, string nextKey, string valueText, double x, out Rect prevR, out Rect nextR)
        {
            prevR = PillBtn(prevKey, "‹", x, cycY, arrowW, cycH);
            nextR = PillBtn(nextKey, "›", x + halfW - arrowW, cycY, arrowW, cycH);
            var mid = SafeRect(prevR.Right + 4, cycY, Math.Max(20, halfW - arrowW * 2 - 8), cycH);
            dc.DrawRectangle(RenderKit.Faint(pal.Surface, 0.65), RenderKit.PenOf(pal.Rim, 0.7, 0.4), new RoundedRect(mid, btnRad));
            var vFt = RenderKit.Trimmed(valueText, 9.6, pal.Text, mid.Width - 10, true);
            dc.DrawText(vFt, new Point(
                mid.X + (mid.Width - vFt.WidthIncludingTrailingWhitespace) / 2,
                mid.Y + (mid.Height - vFt.Height) / 2 - 0.3));
        }

        DrawCycler("style-prev", "style-next", curStyleLabel, lx0, out _petStylePrevBtn, out _petStyleNextBtn);
        DrawCycler("color-prev", "color-next", curColorLabel, lx0 + halfW + 10, out _petColorPrevBtn, out _petColorNextBtn);
    }

    // ==================== 监控页二级下钻：月历 / 农历 + 倒计时 / 番茄钟子视图 ====================

    private CalendarMonthGrid GetCachedMonthGrid(int year, int month, DateTime today)
    {
        if (_calGridCache is not null && _calCacheYear == year && _calCacheMonth == month && _calCacheToday == today)
            return _calGridCache;
        _calCacheYear = year;
        _calCacheMonth = month;
        _calCacheToday = today;
        return _calGridCache = LunarCalendarEngine.BuildMonthGrid(year, month, today);
    }

    private void DrawCalendarSubView(DrawingContext dc, Palette pal, Rect r, double y0)
    {
        _calBackBtn = _calPrevBtn = _calTodayBtn = _calNextBtn = default;
        _timerPrimaryBtn = _timerResetBtn = _timerAckBtn = _timerRestartBtn = default;
        for (int i = 0; i < _timerPresetBtns.Length; i++) _timerPresetBtns[i] = default;

        const double pad = 16;
        double left = r.X + pad;
        double W = Math.Max(200, r.Width - pad * 2);
        double cardRad = pal.SquareCorners ? 3 : 11;
        double btnRad = pal.SquareCorners ? 3 : 7;
        DateTime today = DateTime.Today;
        var grid = GetCachedMonthGrid(_calYear, _calMonth, today);

        Rect PillBtn(string key, string text, double x, double y, double w, double h, bool primary = false)
        {
            bool hov = _hoverCalBtn == key;
            var rect = SafeRect(x, y, w, h);
            IBrush bg = primary
                ? RenderKit.Faint(pal.Accent, hov ? 1.0 : 0.90)
                : RenderKit.Faint(pal.Elevated, hov ? 0.98 : 0.84);
            IPen? pen = primary
                ? null
                : RenderKit.PenOf(hov ? pal.Accent : pal.Rim, 0.85, hov ? 0.75 : 0.55);
            dc.DrawRectangle(bg, pen, new RoundedRect(rect, btnRad));
            var ft = RenderKit.Text(text, 9.8, primary ? pal.Surface : (hov ? pal.Text : pal.TextDim), primary || hov);
            dc.DrawText(ft, new Point(rect.X + (rect.Width - ft.WidthIncludingTrailingWhitespace) / 2,
                rect.Y + (rect.Height - ft.Height) / 2 - 0.3));
            return rect;
        }

        // ① 顶部控制栏：← 返回 | 2026-12 丙午马年 | ‹ 今天 ›
        var backFt = RenderKit.Text("← 返回", 9.8, pal.TextDim);
        double backW = Math.Clamp(backFt.WidthIncludingTrailingWhitespace + 16, 56, 92);
        _calBackBtn = PillBtn("back", "← 返回", left, y0, backW, 22);

        double rightX = left + W;
        _calNextBtn = PillBtn("next", "›", rightX - 24, y0, 24, 22);
        rightX -= 28;
        var todayFt = RenderKit.Text("今天", 9.8, pal.Text);
        double todayW = Math.Clamp(todayFt.WidthIncludingTrailingWhitespace + 14, 42, 74);
        _calTodayBtn = PillBtn("today", "今天", rightX - todayW, y0, todayW, 22);
        rightX -= todayW + 4;
        _calPrevBtn = PillBtn("prev", "‹", rightX - 24, y0, 24, 22);
        rightX -= 28;

        string monthHeader = string.IsNullOrEmpty(grid.LunarYearHeader)
            ? $"{grid.Year}-{grid.Month:D2}"
            : $"{grid.Year}-{grid.Month:D2} · {grid.LunarYearHeader}";
        double titleAvail = Math.Max(80, rightX - (_calBackBtn.Right + 10));
        var mhFt = RenderKit.Trimmed(monthHeader, 12, pal.Text, titleAvail, true);
        dc.DrawText(mhFt, new Point(_calBackBtn.Right + 10, y0 + (22 - mhFt.Height) / 2));

        // ② 农历今日 + 最近法定节假日倒计时条
        double stripY = y0 + 28;
        var stripRect = SafeRect(left, stripY, W, 24);
        dc.DrawRectangle(RenderKit.Faint(pal.Elevated, 0.85), RenderKit.PenOf(pal.Rim, 0.75, 0.5), new RoundedRect(stripRect, 8));

        string todayLunar = LunarCalendarEngine.FormatLunarDate(today);
        string leftInfo = string.IsNullOrEmpty(todayLunar)
            ? $"{today:yyyy-MM-dd}"
            : $"{I18n.T("农历")} · {todayLunar}";
        var hc = LunarCalendarEngine.GetNextHolidayCountdown(today);
        string rightInfo = "";
        if (hc is not null)
        {
            rightInfo = hc.IsToday
                ? I18n.T($"距离 {hc.Name} 就是今天")
                : I18n.T($"距离 {hc.Name} 还有 {hc.DaysRemaining} 天");
        }
        double rightReserve = 0;
        if (!string.IsNullOrEmpty(rightInfo))
        {
            var rFt = RenderKit.Text(rightInfo, 9.6, pal.Accent, true);
            rightReserve = rFt.WidthIncludingTrailingWhitespace + 18;
            var badgeBox = SafeRect(stripRect.Right - rightReserve + 2, stripRect.Y + 3, rightReserve - 6, 18);
            dc.DrawRectangle(RenderKit.Faint(pal.Accent, 0.16), null, new RoundedRect(badgeBox, 6));
            dc.DrawText(rFt, new Point(badgeBox.X + (badgeBox.Width - rFt.WidthIncludingTrailingWhitespace) / 2,
                badgeBox.Y + (badgeBox.Height - rFt.Height) / 2 - 0.3));
        }
        var lFt = RenderKit.Trimmed(leftInfo, 9.8, pal.TextDim, Math.Max(80, W - rightReserve - 16), false);
        dc.DrawText(lFt, new Point(stripRect.X + 10, stripRect.Y + (24 - lFt.Height) / 2));

        // ③ 6×7 阴阳双历网格卡
        double gridY = stripY + 30;
        const double gridH = 216;
        var gridCard = SafeRect(left, gridY, W, gridH);
        dc.DrawRectangle(RenderKit.Faint(pal.Elevated, pal.IsDark ? 0.86 : 0.94),
            RenderKit.PenOf(pal.Rim, 0.8, 0.55), new RoundedRect(gridCard, cardRad));

        double innerX = gridCard.X + 8;
        double innerW = Math.Max(140, gridCard.Width - 16);
        double colW = innerW / 7.0;
        string[] weekHeaders = { "一", "二", "三", "四", "五", "六", "日" };
        for (int c = 0; c < 7; c++)
        {
            var wh = RenderKit.Text(weekHeaders[c], 9.2, c >= 5 ? pal.Accent : pal.TextTertiary, true);
            dc.DrawText(wh, new Point(innerX + c * colW + (colW - wh.WidthIncludingTrailingWhitespace) / 2, gridCard.Y + 5));
        }
        dc.DrawLine(RenderKit.PenOf(pal.Hairline, 0.8, 0.5),
            new Point(innerX, gridCard.Y + 21), new Point(innerX + innerW, gridCard.Y + 21));

        double cellsTop = gridCard.Y + 24;
        double cellH = (gridH - 28) / 6.0;
        Color holCol = ReadableCached(DownC, pal);
        Color workCol = pal.Warning;

        for (int i = 0; i < grid.Days.Count && i < 42; i++)
        {
            var cell = grid.Days[i];
            int row = i / 7;
            int col = i % 7;
            var box = SafeRect(innerX + col * colW + 1.5, cellsTop + row * cellH + 1, colW - 3, cellH - 2);

            if (cell.IsToday)
            {
                dc.DrawRectangle(RenderKit.Faint(pal.Accent, pal.IsDark ? 0.28 : 0.20),
                    RenderKit.PenOf(pal.Accent, 1.1, 0.85), new RoundedRect(box, 6));
            }
            else if (cell.IsHoliday && cell.IsCurrentMonth)
            {
                dc.DrawRectangle(RenderKit.Faint(holCol, pal.IsDark ? 0.13 : 0.10), null, new RoundedRect(box, 6));
            }
            else if (cell.IsWorkdayAdjustment && cell.IsCurrentMonth)
            {
                dc.DrawRectangle(RenderKit.Faint(workCol, pal.IsDark ? 0.13 : 0.10), null, new RoundedRect(box, 6));
            }

            Color dayCol = cell.IsToday ? pal.Text
                : !cell.IsCurrentMonth ? pal.TextTertiary
                : cell.IsWeekend ? pal.Accent
                : pal.Text;
            var dayFt = RenderKit.Text(cell.Date.Day.ToString(), 10.5, dayCol, cell.IsToday || cell.IsCurrentMonth);
            dc.DrawText(dayFt, new Point(box.X + (box.Width - dayFt.WidthIncludingTrailingWhitespace) / 2, box.Y + 1.5));

            if (!string.IsNullOrEmpty(cell.BadgeText))
            {
                Color bCol = cell.IsHoliday ? holCol : workCol;
                var bFt = RenderKit.Text(cell.BadgeText, 7.2, bCol, true);
                dc.DrawText(bFt, new Point(box.Right - bFt.WidthIncludingTrailingWhitespace - 2.5, box.Y + 1.5));
            }

            if (!string.IsNullOrEmpty(cell.DisplaySubLabel))
            {
                Color subCol = cell.HasHighlightSubLabel
                    ? (cell.IsCurrentMonth ? pal.Accent : pal.TextTertiary)
                    : (cell.IsCurrentMonth ? pal.TextDim : pal.TextTertiary);
                var subFt = RenderKit.Trimmed(cell.DisplaySubLabel, 7.6, subCol, Math.Max(14, box.Width - 4), cell.HasHighlightSubLabel && cell.IsCurrentMonth);
                dc.DrawText(subFt, new Point(box.X + (box.Width - subFt.WidthIncludingTrailingWhitespace) / 2,
                    Math.Min(box.Bottom - subFt.Height - 1, box.Y + 14.5)));
            }
        }

        // ④ 底部紧凑倒计时 / 番茄钟快捷控制条（5m / 15m / 25m / 45m + 开始/暂停/重置/到期操作）
        double timerY = gridY + gridH + 8;
        double timerH = Math.Max(74, r.Bottom - timerY - 12);
        var timerCard = SafeRect(left, timerY, W, timerH);
        dc.DrawRectangle(RenderKit.Faint(pal.Elevated, pal.IsDark ? 0.88 : 0.94),
            RenderKit.PenOf(_countdown.IsFinished ? pal.Accent : pal.Rim, 0.9, _countdown.IsFinished ? 0.8 : 0.55),
            new RoundedRect(timerCard, cardRad));

        double tx = timerCard.X + 12;
        double topRowY = timerCard.Y + 8;
        Color timerColor = _countdown.IsFinished ? pal.Up : (_countdown.IsPaused ? pal.Warning : pal.Accent);
        var titleFt = RenderKit.Text($"⏱ {I18n.T("倒计时")} / {I18n.T("番茄钟")}", 10, pal.TextDim, true);
        dc.DrawText(titleFt, new Point(tx, topRowY + 4));

        string readoutText = _countdown.IsActive || _countdown.IsFinished
            ? _countdown.FormattedRemaining
            : I18n.T("空闲");
        var readoutFt = RenderKit.Text(readoutText, 15.5, _countdown.IsActive || _countdown.IsFinished ? timerColor : pal.Text, true);
        dc.DrawText(readoutFt, new Point(tx + titleFt.WidthIncludingTrailingWhitespace + 12, topRowY));

        if (_countdown.IsFinished || _countdown.IsPaused)
        {
            string tag = _countdown.IsFinished ? "计时结束" : "暂停";
            var tagFt = RenderKit.Text(tag, 8.8, timerColor, true);
            var tagBox = SafeRect(tx + titleFt.WidthIncludingTrailingWhitespace + 12 + readoutFt.WidthIncludingTrailingWhitespace + 8,
                topRowY + 3, tagFt.WidthIncludingTrailingWhitespace + 10, 16);
            dc.DrawRectangle(RenderKit.Faint(timerColor, 0.16), null, new RoundedRect(tagBox, 8));
            dc.DrawText(tagFt, new Point(tagBox.X + 5, tagBox.Y + (16 - tagFt.Height) / 2 - 0.3));
        }

        // 右侧主操作按钮
        double btnRight = timerCard.Right - 12;
        if (_countdown.IsFinished)
        {
            _timerRestartBtn = PillBtn("trestart", "再来一次", btnRight - 64, topRowY, 64, 22, primary: true);
            _timerAckBtn = PillBtn("tack", "知道了", _timerRestartBtn.X - 60, topRowY, 54, 22, primary: false);
        }
        else if (_countdown.IsActive)
        {
            _timerResetBtn = PillBtn("treset", "重置", btnRight - 48, topRowY, 48, 22, primary: false);
            string toggleLbl = _countdown.IsRunning ? "暂停" : "继续";
            _timerPrimaryBtn = PillBtn("tprimary", toggleLbl, _timerResetBtn.X - 58, topRowY, 52, 22, primary: true);
        }
        else
        {
            _timerPrimaryBtn = PillBtn("tprimary", "开始", btnRight - 56, topRowY, 56, 22, primary: true);
        }

        // 细进度条
        double barY = topRowY + 27;
        double barW = Math.Max(60, timerCard.Width - 24);
        dc.DrawRectangle(RenderKit.Faint(pal.Track, 0.8), null, new RoundedRect(SafeRect(tx, barY, barW, 3.5), 1.75));
        if (_countdown.IsActive || _countdown.IsFinished)
        {
            double fillW = barW * Math.Clamp(_countdown.Progress, 0, 1);
            if (fillW > 1)
                dc.DrawRectangle(RenderKit.BrushOf(timerColor), null, new RoundedRect(SafeRect(tx, barY, Math.Max(4, fillW), 3.5), 1.75));
        }

        // 预设快捷按钮：5m / 15m / 25m / 45m
        double presetY = barY + 9;
        int lastPresetMin = (int)Math.Round(_countdown.LastPresetDuration.TotalMinutes);
        double px = tx;
        int[] presets = CountdownTimerEngine.DefaultPresetMinutes;
        for (int i = 0; i < presets.Length && i < _timerPresetBtns.Length; i++)
        {
            int mins = presets[i];
            bool selected = lastPresetMin == mins;
            string lbl = $"{mins}m";
            _timerPresetBtns[i] = PillBtn($"tp{i}", lbl, px, presetY, 46, 21, primary: selected && !_countdown.IsActive);
            px += 52;
        }
    }

}
