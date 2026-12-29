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
    /// <summary>清理监控页主视图及二级子视图悬停态与手型光标。</summary>
    public void ClearMonitorHover()
    {
        bool changed = HoverProcessCard || _hoverTrafficEntry || _hoverCalEntry || _hoverPetEntry
            || _hoverTrafficBtn is not null || _hoverTrafficDayIdx != -1
            || _hoverTrafficAppIdx != -1 || _hoverTrafficAppCard || _hoverCalBtn is not null
            || _hoverPetBtn is not null || _petStageHover;
        HoverProcessCard = false;
        _hoverTrafficEntry = false;
        _hoverCalEntry = false;
        _hoverPetEntry = false;
        _hoverTrafficBtn = null;
        _hoverTrafficDayIdx = -1;
        _hoverTrafficAppIdx = -1;
        _hoverTrafficAppCard = false;
        _hoverCalBtn = null;
        _hoverPetBtn = null;
        _petStageHover = false;
        _petStageDetector.Reset();
        if (Cursor is not null) Cursor = null;
        if (changed) MarkDirty();
    }

    /// <summary>监控页指针悬停检测：处理主视图热区高亮/进程榜冻结及流量/月历/宠物子视图悬停态。</summary>
    public void HandleMonitorHover(Point pos)
    {
        if (!IsExpanded || Page != "monitor")
        {
            ClearMonitorHover();
            return;
        }
        if (_monitorSubView == MonitorSubView.Pet)
        {
            string? pbtn = null;
            bool stageHov = HitRect(_petStageRect, pos);
            if (_petStageRect.Width > 1)
                _petStageLook = new Point(pos.X - _petStageCenter.X, pos.Y - _petStageCenter.Y);
            if (stageHov)
            {
                if (_petStageDetector.RecordMove(pos.X, pos.Y, Environment.TickCount64 / 1000.0))
                    PetActionRequested?.Invoke(PetActionKind.PetStroke);
            }
            else
            {
                _petStageDetector.Reset();
            }

            int level = Math.Max(1, _petState.Level);
            if (HitRect(_petBackBtn, pos)) pbtn = "back";
            else if (HitRect(_petDetachBtn, pos)) pbtn = "detach";
            else if (HitRect(_petStylePrevBtn, pos)) pbtn = "style-prev";
            else if (HitRect(_petStyleNextBtn, pos)) pbtn = "style-next";
            else if (HitRect(_petColorPrevBtn, pos)) pbtn = "color-prev";
            else if (HitRect(_petColorNextBtn, pos)) pbtn = "color-next";
            else
            {
                for (int i = 0; i < _petActionBtns.Length; i++)
                {
                    if (HitRect(_petActionBtns[i], pos)) { pbtn = $"act{i}"; break; }
                }
                if (pbtn is null)
                {
                    for (int i = 0; i < _petAccBtns.Length && i < PetAccessoryOrder.Length; i++)
                    {
                        if (HitRect(_petAccBtns[i], pos))
                        {
                            if (PetCompanionCatalog.IsAccessoryUnlocked(PetAccessoryOrder[i], level))
                                pbtn = $"acc{i}";
                            break;
                        }
                    }
                }
            }
            Cursor = (pbtn is not null || stageHov) ? HandCursor : null;
            if (pbtn != _hoverPetBtn || stageHov != _petStageHover)
            {
                _hoverPetBtn = pbtn;
                _petStageHover = stageHov;
                MarkDirty();
            }
            return;
        }
        if (_monitorSubView == MonitorSubView.Calendar)
        {
            string? cbtn = null;
            if (HitRect(_calBackBtn, pos)) cbtn = "back";
            else if (HitRect(_calPrevBtn, pos)) cbtn = "prev";
            else if (HitRect(_calTodayBtn, pos)) cbtn = "today";
            else if (HitRect(_calNextBtn, pos)) cbtn = "next";
            else if (HitRect(_timerPrimaryBtn, pos)) cbtn = "tprimary";
            else if (HitRect(_timerResetBtn, pos)) cbtn = "treset";
            else if (HitRect(_timerAckBtn, pos)) cbtn = "tack";
            else if (HitRect(_timerRestartBtn, pos)) cbtn = "trestart";
            else
            {
                for (int i = 0; i < _timerPresetBtns.Length; i++)
                {
                    if (HitRect(_timerPresetBtns[i], pos)) { cbtn = $"tp{i}"; break; }
                }
            }
            Cursor = cbtn is not null ? HandCursor : null;
            if (cbtn != _hoverCalBtn)
            {
                _hoverCalBtn = cbtn;
                MarkDirty();
            }
            return;
        }
        if (_monitorSubView == MonitorSubView.Traffic)
        {
            string? btn = null;
            if (_trafficBackBtn.Contains(pos)) btn = "back";
            else if (_trafficResetBtn.Contains(pos)) btn = "reset";
            else if (_trafficAppSortBtn.Contains(pos)) btn = "appsort";
            else
            {
                for (int i = 0; i < 3; i++)
                {
                    if (_trafficRangeBtns[i].Contains(pos)) { btn = $"range{i}"; break; }
                }
            }
            int dayIdx = -1;
            for (int i = 0; i < _trafficDayBarRects.Count; i++)
            {
                if (_trafficDayBarRects[i].Contains(pos)) { dayIdx = i; break; }
            }
            bool hAppCard = _trafficAppCardRect.Contains(pos);
            int appIdx = -1;
            for (int i = 0; i < _trafficAppRowRects.Count; i++)
            {
                if (_trafficAppRowRects[i].Contains(pos)) { appIdx = i; break; }
            }
            Cursor = btn is not null ? HandCursor : null;
            if (btn != _hoverTrafficBtn || dayIdx != _hoverTrafficDayIdx
                || hAppCard != _hoverTrafficAppCard || appIdx != _hoverTrafficAppIdx)
            {
                _hoverTrafficBtn = btn;
                _hoverTrafficDayIdx = dayIdx;
                _hoverTrafficAppCard = hAppCard;
                _hoverTrafficAppIdx = appIdx;
                MarkDirty();
            }
            return;
        }

        bool hProc = ProcessCardRect.Contains(pos);
        bool hSort = ProcessSortButton.Contains(pos);
        bool hEntry = _trafficEntryPillRect.Contains(pos) || _trafficFooterRect.Contains(pos);
        bool hCal = HitRect(_calEntryPillRect, pos) || HitRect(_headerClockRect, pos);
        bool hPet = HitRect(_petEntryPillRect, pos);
        Cursor = (hSort || hEntry || hCal || hPet) ? HandCursor : null;
        if (hProc != HoverProcessCard || hEntry != _hoverTrafficEntry || hCal != _hoverCalEntry || hPet != _hoverPetEntry)
        {
            HoverProcessCard = hProc;
            _hoverTrafficEntry = hEntry;
            _hoverCalEntry = hCal;
            _hoverPetEntry = hPet;
            MarkDirty();
        }
    }

    public bool HandleMonitorMove(Point pos, bool leftButtonPressed)
    {
        if (!IsExpanded || Page != "monitor" || _monitorSubView != MonitorSubView.Pet)
        {
            if (_petStagePressing) CancelPetStagePress();
            return false;
        }
        if (!_petStagePressing) return false;
        if (!leftButtonPressed)
        {
            CancelPetStagePress();
            return false;
        }
        if (_petDetached || _petStageDragDetached) return false;

        double dx = pos.X - _petStagePressPos.X;
        double dy = pos.Y - _petStagePressPos.Y;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        bool outside = !HitRect(_petStageRect, pos);
        if (DesktopPetPolicy.ShouldDetachFromSubView(dist, outside))
        {
            _petStageDragDetached = true;
            _petStagePressing = false;
            Pet.Spread = 0;
            MarkDirty();
            DetachPetDragRequested?.Invoke(pos);
            return true;
        }
        return false;
    }

    /// <summary>监控宠物伙伴舞台松手：未触发拖出分离且仍命中舞台时计一次戳戳互动。</summary>
    public bool HandleMonitorRelease(Point pos)
    {
        if (!_petStagePressing) return false;
        bool wasDetached = _petStageDragDetached;
        _petStagePressing = false;
        _petStageDragDetached = false;
        Pet.Spread = 0;
        MarkDirty();
        if (!wasDetached && IsExpanded && Page == "monitor" && _monitorSubView == MonitorSubView.Pet && HitRect(_petStageRect, pos))
            PetActionRequested?.Invoke(PetActionKind.Poke);
        return true;
    }

    /// <summary>监控页：按下。处理流量统计、月历倒计时、宠物伙伴下钻入口、子视图交互及「CPU / 内存」分段按钮。</summary>
    public bool HandleMonitorPress(Point pos)
    {
        if (!IsExpanded || Page != "monitor") return false;
        if (_monitorSubView == MonitorSubView.Pet)
        {
            if (HitRect(_petBackBtn, pos)) { ExitMonitorSubView(); return true; }
            if (HitRect(_petDetachBtn, pos))
            {
                PetDetachToggleRequested?.Invoke(!_petDetached);
                return true;
            }
            if (HitRect(_petStageRect, pos))
            {
                // 按下只给可逆弹性挤压；拖出超过阈值触发桌面分离，松手未拖出才计一次戳戳
                _petStagePressing = true;
                _petStageDragDetached = false;
                _petStagePressPos = pos;
                Pet.Spread = 3.2;
                MarkDirty();
                return true;
            }
            if (HitRect(_petActionBtns[0], pos)) { PetActionRequested?.Invoke(PetActionKind.PetStroke); return true; }
            if (HitRect(_petActionBtns[1], pos)) { PetActionRequested?.Invoke(PetActionKind.Feed); return true; }
            if (HitRect(_petActionBtns[2], pos)) { PetActionRequested?.Invoke(PetActionKind.Play); return true; }
            int level = Math.Max(1, _petState.Level);
            for (int i = 0; i < _petAccBtns.Length && i < PetAccessoryOrder.Length; i++)
            {
                if (HitRect(_petAccBtns[i], pos))
                {
                    string accId = PetAccessoryOrder[i];
                    if (PetCompanionCatalog.IsAccessoryUnlocked(accId, level))
                        PetAccessorySelected?.Invoke(accId);
                    return true;
                }
            }
            if (HitRect(_petStylePrevBtn, pos) || HitRect(_petStyleNextBtn, pos))
            {
                int delta = HitRect(_petStylePrevBtn, pos) ? -1 : 1;
                int idx = Array.FindIndex(PetFaceAv.Styles, s => s.Id == Pet.Style);
                if (idx < 0) idx = 0;
                int next = (idx + delta + PetFaceAv.Styles.Length) % PetFaceAv.Styles.Length;
                PetStyleSelected?.Invoke(PetFaceAv.Styles[next].Id);
                return true;
            }
            if (HitRect(_petColorPrevBtn, pos) || HitRect(_petColorNextBtn, pos))
            {
                int delta = HitRect(_petColorPrevBtn, pos) ? -1 : 1;
                int idx = Array.FindIndex(PetFaceAv.ColorThemes, c => c.Id == Pet.ColorTheme);
                if (idx < 0) idx = 0;
                int next = (idx + delta + PetFaceAv.ColorThemes.Length) % PetFaceAv.ColorThemes.Length;
                PetColorSelected?.Invoke(PetFaceAv.ColorThemes[next].Id);
                return true;
            }
            return false;
        }
        if (_monitorSubView == MonitorSubView.Calendar)
        {
            if (HitRect(_calBackBtn, pos)) { ExitMonitorSubView(); return true; }
            if (HitRect(_calPrevBtn, pos))
            {
                var prev = new DateTime(Math.Clamp(_calYear, 2, 9998), Math.Clamp(_calMonth, 1, 12), 1).AddMonths(-1);
                _calYear = prev.Year;
                _calMonth = prev.Month;
                MarkDirty();
                return true;
            }
            if (HitRect(_calNextBtn, pos))
            {
                var next = new DateTime(Math.Clamp(_calYear, 2, 9998), Math.Clamp(_calMonth, 1, 12), 1).AddMonths(1);
                _calYear = next.Year;
                _calMonth = next.Month;
                MarkDirty();
                return true;
            }
            if (HitRect(_calTodayBtn, pos))
            {
                var today = DateTime.Today;
                _calYear = today.Year;
                _calMonth = today.Month;
                MarkDirty();
                return true;
            }
            if (HitRect(_timerAckBtn, pos)) { CountdownAcknowledgeRequested?.Invoke(); return true; }
            if (HitRect(_timerRestartBtn, pos)) { CountdownRestartRequested?.Invoke(); return true; }
            if (HitRect(_timerResetBtn, pos)) { CountdownResetRequested?.Invoke(); return true; }
            if (HitRect(_timerPrimaryBtn, pos))
            {
                if (_countdown.IsActive)
                    CountdownTogglePauseRequested?.Invoke();
                else
                {
                    int mins = Math.Clamp((int)Math.Round(_countdown.LastPresetDuration.TotalMinutes), 1, 180);
                    if (mins <= 0) mins = 25;
                    CountdownStartMinutesRequested?.Invoke(mins);
                }
                return true;
            }
            for (int i = 0; i < _timerPresetBtns.Length && i < CountdownTimerEngine.DefaultPresetMinutes.Length; i++)
            {
                if (HitRect(_timerPresetBtns[i], pos))
                {
                    CountdownStartMinutesRequested?.Invoke(CountdownTimerEngine.DefaultPresetMinutes[i]);
                    return true;
                }
            }
            return false;
        }
        if (_monitorSubView == MonitorSubView.Traffic)
        {
            if (_trafficBackBtn.Contains(pos))
            {
                ExitTrafficDetail();
                return true;
            }
            for (int i = 0; i < 3; i++)
            {
                if (_trafficRangeBtns[i].Contains(pos))
                {
                    if (_trafficRange != i)
                    {
                        _trafficRange = i;
                        _hoverTrafficDayIdx = -1;
                        MarkDirty();
                    }
                    return true;
                }
            }
            if (_trafficResetBtn.Contains(pos))
            {
                if (DateTime.UtcNow < _trafficResetConfirmUntilUtc)
                {
                    _trafficResetConfirmUntilUtc = DateTime.MinValue;
                    _trafficResetTimer?.Stop();
                    _appTrafficFreezer.Reset();
                    ResetTrafficRequested?.Invoke();
                }
                else
                {
                    _trafficResetConfirmUntilUtc = DateTime.UtcNow.AddSeconds(3);
                    ArmTrafficResetTimer();
                }
                MarkDirty();
                return true;
            }
            if (_trafficAppSortBtn.Contains(pos))
            {
                double mid = _trafficAppSortBtn.X + _trafficAppSortBtn.Width / 2;
                bool wantCum = pos.X >= mid;
                if (wantCum == _trafficAppCumulative) wantCum = !_trafficAppCumulative;
                _trafficAppCumulative = wantCum;
                _appTrafficFreezer.Reset();
                MarkDirty();
                return true;
            }
            if (_trafficResetConfirmUntilUtc != DateTime.MinValue)
            {
                _trafficResetConfirmUntilUtc = DateTime.MinValue;
                _trafficResetTimer?.Stop();
                MarkDirty();
            }
            return false;
        }

        if (HitRect(_petEntryPillRect, pos))
        {
            OpenPetSubView();
            return true;
        }
        if (HitRect(_calEntryPillRect, pos))
        {
            OpenCalendarSubView();
            return true;
        }
        if (_trafficEntryPillRect.Contains(pos) || _trafficFooterRect.Contains(pos))
        {
            _monitorSubView = MonitorSubView.Traffic;
            _hoverTrafficEntry = false;
            HoverProcessCard = false;
            _hoverTrafficBtn = null;
            _hoverTrafficDayIdx = -1;
            _hoverTrafficAppIdx = -1;
            _hoverTrafficAppCard = false;
            _appTrafficFreezer.Reset();
            Cursor = null;
            MarkDirty();
            return true;
        }
        if (ProcessSortButton.Contains(pos))
        {
            bool wantMem = pos.X >= ProcessSortButton.X + ProcessSortButton.Width / 2;
            if (ProcessListByMemory != wantMem)
            {
                ProcessListByMemory = wantMem;
                MarkDirty();
                ProcessSortToggled?.Invoke();
            }
            return true;
        }
        return false;
    }

    // ==================== 展开态：四组卡片（占用 / 温度 / 上下速度 / 电池） ====================
    private void DrawMonitorPage(DrawingContext dc, Palette pal, Rect r, double y0)
    {
        if (_monitorSubView == MonitorSubView.Pet)
        {
            ProcessSortButton = default;
            ProcessCardRect = default;
            _trafficEntryPillRect = default;
            _trafficFooterRect = default;
            _calEntryPillRect = default;
            _petEntryPillRect = default;
            DrawPetCompanionSubView(dc, pal, r, y0);
            return;
        }

        if (_monitorSubView == MonitorSubView.Calendar)
        {
            ProcessSortButton = default;
            ProcessCardRect = default;
            _trafficEntryPillRect = default;
            _trafficFooterRect = default;
            _calEntryPillRect = default;
            _petEntryPillRect = default;
            DrawCalendarSubView(dc, pal, r, y0);
            return;
        }

        if (_monitorSubView == MonitorSubView.Traffic)
        {
            ProcessSortButton = default;
            ProcessCardRect = default;
            _trafficEntryPillRect = default;
            _trafficFooterRect = default;
            _calEntryPillRect = default;
            _petEntryPillRect = default;
            DrawTrafficDetailPage(dc, pal, r, y0);
            if (MonitorPaused)
            {
                var pt = RenderKit.Text("已暂停", 9.5, pal.Accent, true);
                double pw = pt.WidthIncludingTrailingWhitespace + 12;
                var pr = SafeRect(r.Right - 18 - pw, y0 - 20, pw, 16);
                dc.DrawRectangle(RenderKit.Faint(pal.Surface, 0.92), RenderKit.PenOf(pal.Accent, 0.9, 0.7),
                    new RoundedRect(pr, pal.SquareCorners ? 3 : 8));
                dc.DrawText(pt, new Point(pr.X + 6, pr.Y + 2));
            }
            return;
        }

        _petBackBtn = _petStageRect = _petStylePrevBtn = _petStyleNextBtn = _petColorPrevBtn = _petColorNextBtn = default;
        for (int i = 0; i < _petActionBtns.Length; i++) _petActionBtns[i] = default;
        for (int i = 0; i < _petAccBtns.Length; i++) _petAccBtns[i] = default;
        _calBackBtn = _calPrevBtn = _calTodayBtn = _calNextBtn = default;
        _timerPrimaryBtn = _timerResetBtn = _timerAckBtn = _timerRestartBtn = default;
        for (int i = 0; i < _timerPresetBtns.Length; i++) _timerPresetBtns[i] = default;
        _trafficBackBtn = default;
        _trafficRangeBtns[0] = _trafficRangeBtns[1] = _trafficRangeBtns[2] = default;
        _trafficResetBtn = default;
        _trafficAppSortBtn = default;
        _trafficAppCardRect = default;
        _trafficDayBarRects.Clear();
        _trafficAppRowRects.Clear();
        _trafficEntryPillRect = default;
        _trafficFooterRect = default;
        ProcessSortButton = default;
        var s = Snapshot;
        const double pad = 18, gap = 12;
        double cardW = (r.Width - pad * 2 - gap) / 2;
        double availH = r.Bottom - y0 - pad;
        if (cardW < 120 || availH < 100) return;

        // 卡片高度按内容算，不再两行均分——原来 3 行内容撑满 230px 高度，下半大片空白。
        // 上排：标题 44 + 3 行 × 37 + 12 余量 = 167
        const double headH = 42, rowH = 44, rowGap = 7;   // 行高 44：进度条下方留 16px 给历史曲线
        double topCardH = headH + 3 * rowH + rowGap;                       // 占用 / 温度：3 行 → 148
        double botCardH = Math.Max(headH + 2 * 46 + 22, headH + 86);      // 速度：2 行 + 网络标签；电池：大字 → 156
        double topH = topCardH, botH = botCardH;
        double cardRad = pal.SquareCorners ? 3 : 12;

        // 卡片外壳 + 图标标题 + 分隔线，返回内容起始 y
        // Apple 风格：卡片用 Elevated 材质色区分层级，不加描边（描边只留给浅色主题的极淡轮廓）
        double Card(double cx, double cy0, double h, string title, Glyph icon, Color accent)
        {
            var box = SafeRect(cx, cy0, cardW, h);
            dc.DrawRectangle(RenderKit.BrushOf(pal.Elevated), null, new RoundedRect(box, cardRad));
            DrawIcon(dc, icon, cx + 15, cy0 + 19, accent);
            var t = RenderKit.Text(title, 12, pal.Text, true);
            dc.DrawText(t, new Point(cx + 33, cy0 + 12));
            dc.DrawLine(RenderKit.PenOf(pal.Hairline, 1, 0.9),
                new Point(cx + 15, cy0 + 36), new Point(cx + cardW - 15, cy0 + 36));
            return cy0 + 44;
        }

        // 复用类级 _curveBuf，避免每帧分配 new double[96]

        // 一行读数：图标 + 标签 + 右对齐数值 + 进度条 +（可选）历史曲线
        // 图标 / 数值 / 进度条 / 曲线**同色**（资源色），和收起态保持一致（对齐 BrimDeck）。
        // 语义色（温度过高）优先于资源色——异常才喊。
        void Row(double cx, double yy, Glyph g, Color c, string label, string value, double frac,
                 string? warn = null, HistoryBuffer.Kind? curve = null, double curveMax = 0)
        {
            Color main = warn is not null ? pal.Warning : c;
            DrawIcon(dc, g, cx + 15, yy + 9, main);
            var lb = RenderKit.Text(label, 10, pal.TextDim);
            dc.DrawText(lb, new Point(cx + 33, yy + 3));
            var vl = RenderKit.Text(value, 14, main, true);
            dc.DrawText(vl, new Point(cx + cardW - 15 - vl.WidthIncludingTrailingWhitespace, yy - 1));
            double bx = cx + 33, bw = cardW - 48;
            dc.DrawRectangle(RenderKit.BrushOf(pal.Track), null,
                new RoundedRect(SafeRect(bx, yy + 22, bw, 4), 2));
            double f = Math.Clamp(frac, 0, 1);
            if (f > 0.002)
                dc.DrawRectangle(RenderKit.BrushOf(main), null,
                    new RoundedRect(SafeRect(bx, yy + 22, Math.Max(4, bw * f), 4), 2));
            // 历史曲线：画在进度条右侧（BrimDeck 每张读数卡旁都有一条曲线）
            if (curve is { } k && _curveBuf.Length > 1)
            {
                int n = _history.Series(k, _curveBuf.Length, _curveBuf, curveMax);
                if (n > 1)
                    RenderKit.Sparkline(dc, new Rect(bx, yy + 29, bw, 14), _curveBuf, n, main);
            }
        }


        double x1 = r.X + pad, x2 = x1 + cardW + gap;
        double y1 = y0, y2 = y1 + topH + gap;
        // 读不到显示 "--"（Reading 三态），读到 0 显示 0%
        var stt = s?.Status ?? ReadingStatus.Empty;
        string Pct(Reading<double> r, double v) => r.HasValue ? $"{Math.Round(v)}%" : "--";

        // ① 占用：CPU / 内存 / 磁盘，各用资源色 + 历史曲线（对齐 BrimDeck）
        double cy = Card(x1, y1, topH, "占用", Glyph.Cpu, ResColor(Res.Cpu, pal));
        if (s is not null && s.GpuUsage > 0)
        {
            var gx = RenderKit.Text($"GPU {Math.Round(s.GpuUsage)}%", 10, ResColor(Res.Gpu, pal), true);
            dc.DrawText(gx, new Point(x1 + cardW - 15 - gx.WidthIncludingTrailingWhitespace, y1 + 14));
        }
        // 行高 44：进度条下方留 16px 给历史曲线（否则曲线会压到下一行的标签上）
        string diskLabel = (s is not null && (s.DiskReadSpeed + s.DiskWriteSpeed) >= 1024)
            ? $"{I18n.T("磁盘")}  {I18n.T($"读 {MonitorSnapshot.FormatSpeedFixed(s.DiskReadSpeed).Trim()} 写 {MonitorSnapshot.FormatSpeedFixed(s.DiskWriteSpeed).Trim()}")}"
            : "磁盘";
        Row(x1, cy,       Glyph.Cpu,  ResColor(Res.Cpu, pal),  "CPU",      Pct(stt.Cpu, s?.CpuUsage ?? 0),           (s?.CpuUsage ?? 0) / 100,  null, HistoryBuffer.Kind.Cpu);
        Row(x1, cy + 44,  Glyph.Mem,  ResColor(Res.Mem, pal),  "内存",     Pct(stt.Memory, s?.MemoryUsagePercent ?? 0), (s?.MemoryUsagePercent ?? 0) / 100, null, HistoryBuffer.Kind.Mem);
        Row(x1, cy + 88,  Glyph.Disk, ResColor(Res.Disk, pal), diskLabel, Pct(stt.Disk, s?.DiskUsagePercent ?? 0),   (s?.DiskUsagePercent ?? 0) / 100, null, HistoryBuffer.Kind.DiskRead, 8 * 1024 * 1024);

        // ② 温度：CPU / GPU / SSD，统一采用 ≤60°绿 / 60°–90°黄 / ≥90°红 分级配色
        cy = Card(x2, y1, topH, "温度", Glyph.Thermo, ResColor(Res.Cpu, pal));
        string Deg(double? v) => v is { } x && x > 0 ? $"{Math.Round(x)}°" : "--";
        Color TCol(double? v, Color fallback) => v is { } x && x > 0 ? TempColor(x, pal) : fallback;
        Row(x2, cy,      Glyph.Thermo, TCol(s?.CpuTemp, pal.TextTertiary), "CPU", Deg(s?.CpuTemp), (s?.CpuTemp ?? 0) / 110);
        Row(x2, cy + 44, Glyph.Gpu,    TCol(s?.GpuTemp, pal.TextTertiary), "GPU", Deg(s?.GpuTemp), (s?.GpuTemp ?? 0) / 110);
        Row(x2, cy + 88, Glyph.Ssd,    TCol(s?.SsdTemp, pal.TextTertiary), "SSD", Deg(s?.SsdTemp), (s?.SsdTemp ?? 0) / 110);

        // ③ 上下速度：图标 + 数值 + 流量条（2 MB/s 为满格）+ 右上角「统计 ›」胶囊热区
        cy = Card(x1, y2, botH, "上下速度", Glyph.Down, pal.Accent);
        {
            var statFt = RenderKit.Text("统计 ›", 9.5, pal.Accent, true);
            double pw = statFt.WidthIncludingTrailingWhitespace + 12;
            double ph = 18;
            var pill = SafeRect(x1 + cardW - 14 - pw, y2 + 10, pw, ph);
            _trafficEntryPillRect = pill;
            double pillRad = pal.SquareCorners ? 3 : 6;
            dc.DrawRectangle(
                RenderKit.Faint(pal.Accent, _hoverTrafficEntry ? (pal.IsDark ? 0.30 : 0.22) : (pal.IsDark ? 0.16 : 0.11)),
                _hoverTrafficEntry ? RenderKit.PenOf(pal.Accent, 0.85, 0.65) : null,
                new RoundedRect(pill, pillRad));
            dc.DrawText(statFt, new Point(pill.X + (pw - statFt.WidthIncludingTrailingWhitespace) / 2,
                pill.Y + (ph - statFt.Height) / 2 - 0.3));
        }
        void Speed(double yy, Glyph g, Color c, string label, double v, HistoryBuffer.Kind? curve = null)
        {
            DrawIcon(dc, g, x1 + 15, yy + 11, c);
            var lb = RenderKit.Text(label, 10, pal.TextDim);
            dc.DrawText(lb, new Point(x1 + 33, yy + 6));
            var val = RenderKit.Text(MonitorSnapshot.FormatSpeedFixed(v), 16, pal.Text, true);
            dc.DrawText(val, new Point(x1 + cardW - 15 - val.WidthIncludingTrailingWhitespace, yy + 2));
            double bx = x1 + 33, bw = cardW - 48;
            dc.DrawRectangle(RenderKit.BrushOf(pal.Track), null,
                new RoundedRect(SafeRect(bx, yy + 27, bw, 3), 1.5));
            // 对数刻度：低速（几 KB/s）也能看到明显条长，2MB/s 为满格
            double f = v <= 0 ? 0 : Math.Clamp(Math.Log10(1 + v) / Math.Log10(1 + 2 * 1024 * 1024), 0, 1);
            if (f > 0.002)
                dc.DrawRectangle(RenderKit.BrushOf(c), null,
                    new RoundedRect(SafeRect(bx, yy + 27, Math.Max(4, bw * f), 3), 1.5));
            // 历史曲线（BrimDeck 每条速率旁都有曲线）
            if (curve is { } k && _curveBuf.Length > 1)
            {
                int n = _history.Series(k, _curveBuf.Length, _curveBuf, 2 * 1024 * 1024);
                if (n > 1) RenderKit.Sparkline(dc, new Rect(bx, yy + 33, bw, 14), _curveBuf, n, c);
            }
        }
        Speed(cy,      Glyph.Down, DownC, "下行", s?.DownloadSpeed ?? 0, HistoryBuffer.Kind.Down);
        Speed(cy + 46, Glyph.Up,   UpC,   "上行", s?.UploadSpeed ?? 0, HistoryBuffer.Kind.Up);
        // 卡底信息位：今日流量 / 运行时长（可点击下钻流量统计） + 右侧电池
        string uptimePart = s is { UptimeHours: > 0 }
            ? $" · {I18n.T($"运行 {MonitorSnapshot.FormatUptime(s.UptimeHours)}")}"
            : "";
        string linkTypeText = !string.IsNullOrEmpty(s?.LinkType) ? I18n.T(s.LinkType) : "--";
        string netFooter = s is not null && (s.TodayDownload > 0 || s.TodayUpload > 0)
            ? $"{I18n.T("今日")} ↓{MonitorSnapshot.FormatBytes(s.TodayDownload)} ↑{MonitorSnapshot.FormatBytes(s.TodayUpload)}{uptimePart}"
            : $"{I18n.T("网络")} {linkTypeText}{uptimePart}";
        double footMaxW = s?.BatteryPercent is not null ? cardW * 0.62 : cardW - 30;
        var link = RenderKit.Trimmed(netFooter, 9.5, _hoverTrafficEntry ? pal.Accent : pal.TextTertiary, footMaxW, _hoverTrafficEntry);
        var footHit = SafeRect(x1 + 11, y2 + botH - 21, Math.Min(cardW - 22, link.WidthIncludingTrailingWhitespace + 10), 17);
        _trafficFooterRect = footHit;
        if (_hoverTrafficEntry)
        {
            dc.DrawRectangle(RenderKit.Faint(pal.Accent, pal.IsDark ? 0.14 : 0.10), null,
                new RoundedRect(footHit, pal.SquareCorners ? 2 : 5));
        }
        dc.DrawText(link, new Point(x1 + 15, y2 + botH - 18));
        if (s?.BatteryPercent is { } bp0)
        {
            Color bc0 = bp0 <= 20 ? pal.Up : ResColor(Res.Batt, pal);
            string battText = $"{I18n.T("电池")} {Math.Round(bp0)}%" + (s.BatteryCharging ? $" · {I18n.T("充电中")}" : "");
            var bt = RenderKit.Text(battText, 10, bc0, true);
            dc.DrawText(bt, new Point(x1 + cardW - 16 - bt.WidthIncludingTrailingWhitespace, y2 + botH - 18));
        }

        // ④ 应用榜（右下）：真实应用图标 + 名称 + 数值，右上角「CPU / 内存」切换排序依据。
        //    对齐 BrimDeck 监控页右区。电池信息挪到速度卡底部（那里本来就有"网络"这类信息位）。
        ProcessCardRect = SafeRect(x2, y2, cardW, botH);
        cy = Card(x2, y2, botH, ProcessListByMemory ? "占用最高 · 内存" : "占用最高 · CPU", Glyph.Ping, pal.Accent);

        // 右上角：CPU / 内存 分段切换
        {
            double sw = 96, sx2 = x2 + cardW - 15 - sw, sy2 = y2 + 10;
            dc.DrawRectangle(RenderKit.BrushOf(pal.Track), null, new RoundedRect(SafeRect(sx2, sy2, sw, 20), 6));
            void Seg(string label, bool on, double off)
            {
                var t = RenderKit.Text(label, 10, on ? pal.Surface : pal.TextDim, on);
                var bxx = SafeRect(sx2 + off, sy2, sw / 2, 20);
                if (on) dc.DrawRectangle(RenderKit.BrushOf(pal.Accent), null, new RoundedRect(bxx, 6));
                dc.DrawText(t, new Point(sx2 + off + (sw / 2 - t.WidthIncludingTrailingWhitespace) / 2, sy2 + 4));
            }
            Seg("CPU", !ProcessListByMemory, 0);
            Seg("内存", ProcessListByMemory, sw / 2);
            ProcessSortButton = SafeRect(sx2, sy2, sw, 20);
        }

        // 榜体：图标 + 名称 + 右侧数值（悬停时冻结行序、数值照常更新）
        var rawList = ProcessListByMemory ? (s?.TopProcessesByMem ?? System.Array.Empty<Island.Core.Monitoring.TopProcess>())
                                          : (s?.TopProcesses ?? System.Array.Empty<Island.Core.Monitoring.TopProcess>());
        var list = _procFreezer.Apply(rawList, frozen: HoverProcessCard, sortKey: ProcessListByMemory ? "mem" : "cpu");
        int rows = Math.Min(list.Length, 5);   // 数组用 Length：.Count 是 LINQ 扩展方法（方法组）
        for (int i = 0; i < rows; i++)
        {
            var tp = list[i];
            double ry = cy + i * 21;
            // 图标：优先真实应用图标，取不到用首字母圆底兜底
            byte[]? iconBytes = tp.ExePath is { Length: > 0 } ep ? AppIcons?.Get(ep) : null;
            var bmp = RenderKit.Bitmap(iconBytes);
            if (bmp is not null)
            {
                RenderKit.DrawBitmap(dc, bmp, new Rect(x2 + 16, ry, 15, 15));
            }
            else
            {
                var initial = RenderKit.Text(string.IsNullOrEmpty(tp.Name) ? "?" : tp.Name[..1].ToUpperInvariant(), 9, pal.Text, true);
                dc.DrawEllipse(RenderKit.BrushOf(pal.Track), null, new Point(x2 + 23, ry + 8), 8, 8);
                dc.DrawText(initial, new Point(x2 + 23 - initial.Width / 2, ry + 3));
            }
            var nm = RenderKit.Trimmed(tp.Name, 11, pal.Text, cardW - 110, false);
            dc.DrawText(nm, new Point(x2 + 38, ry + 1));
            string val = ProcessListByMemory ? $"{tp.MemoryMB:F0} MB" : $"{tp.CpuPercent:F0}%";
            var vt = RenderKit.Text(val, 11, pal.TextDim, true);
            dc.DrawText(vt, new Point(x2 + cardW - 16 - vt.WidthIncludingTrailingWhitespace, ry + 1));
        }
        if (rows == 0)
        {
            var none = RenderKit.Text(s?.TopProcesses is null ? "未采集（仅监控页读取）" : "暂无高占用应用", 10.5, pal.TextTertiary);
            dc.DrawText(none, new Point(x2 + 16, cy + 8));
        }

        // ⑤ 底部：左侧读数健康状态 + 右侧「宠物」「月历与倒计时」二级下钻快捷徽标（绝不增第 7 个顶栏页签）
        double statusY = Math.Min(r.Bottom - 20, y2 + botH + 9);
        string calPillLabel = _countdown.IsActive
            ? $"⏱ {_countdown.FormattedRemaining} · {I18n.T("月历与倒计时")} ›"
            : $"{DateTime.Today:MM/dd} · {I18n.T("月历与倒计时")} ›";
        var calPillFt = RenderKit.Trimmed(calPillLabel, 9.5, pal.Accent, Math.Max(110, r.Width * 0.36), true);
        double calPillW = Math.Clamp(calPillFt.WidthIncludingTrailingWhitespace + 14, 72, r.Width * 0.40);
        _calEntryPillRect = SafeRect(r.Right - pad - calPillW, statusY - 3, calPillW, 18);
        dc.DrawRectangle(
            RenderKit.Faint(pal.Accent, _hoverCalEntry ? (pal.IsDark ? 0.28 : 0.22) : (pal.IsDark ? 0.14 : 0.10)),
            _hoverCalEntry ? RenderKit.PenOf(pal.Accent, 0.85, 0.65) : null,
            new RoundedRect(_calEntryPillRect, pal.SquareCorners ? 3 : 9));
        dc.DrawText(calPillFt, new Point(
            _calEntryPillRect.X + (_calEntryPillRect.Width - calPillFt.WidthIncludingTrailingWhitespace) / 2,
            _calEntryPillRect.Y + (_calEntryPillRect.Height - calPillFt.Height) / 2 - 0.3));

        int petLv = Math.Max(1, _petState.Level);
        string petPillLabel = $"♥ {I18n.T("宠物")} · Lv.{petLv} ›";
        var petPillFt = RenderKit.Trimmed(petPillLabel, 9.5, pal.Accent, Math.Max(74, r.Width * 0.24), true);
        double petPillW = Math.Clamp(petPillFt.WidthIncludingTrailingWhitespace + 14, 66, r.Width * 0.26);
        _petEntryPillRect = SafeRect(_calEntryPillRect.X - 6 - petPillW, statusY - 3, petPillW, 18);
        dc.DrawRectangle(
            RenderKit.Faint(pal.Accent, _hoverPetEntry ? (pal.IsDark ? 0.28 : 0.22) : (pal.IsDark ? 0.14 : 0.10)),
            _hoverPetEntry ? RenderKit.PenOf(pal.Accent, 0.85, 0.65) : null,
            new RoundedRect(_petEntryPillRect, pal.SquareCorners ? 3 : 9));
        dc.DrawText(petPillFt, new Point(
            _petEntryPillRect.X + (_petEntryPillRect.Width - petPillFt.WidthIncludingTrailingWhitespace) / 2,
            _petEntryPillRect.Y + (_petEntryPillRect.Height - petPillFt.Height) / 2 - 0.3));

        double statusMaxW = Math.Max(70, _petEntryPillRect.X - (r.X + pad) - 10);
        if (s is not null)
        {
            var problems = new List<string>();
            void Check(string name, Reading<double> r)
            {
                if (r.HasValue || r.Reason == "尚未读取" || r.Reason == "首个采样周期") return;
                if (r.Reason == "无内置电池") return;   // 台式机，正常
                string colon = I18n.Current == AppLanguage.En ? ": " : "：";
                problems.Add($"{I18n.T(name)}{colon}{I18n.T(r.Reason)}");
            }
            Check("CPU", stt.Cpu); Check("内存", stt.Memory); Check("磁盘", stt.Disk);
            Check("网速", stt.NetDown); Check("CPU 温度", stt.CpuTemp); Check("GPU 温度", stt.GpuTemp);
            Check("SSD 温度", stt.SsdTemp);
            if (problems.Count > 0)
            {
                var line = RenderKit.Trimmed("⚠ " + string.Join(" · ", problems), 9, pal.Warning, statusMaxW, false);
                dc.DrawText(line, new Point(r.X + pad, statusY));
            }
            else
            {
                var ok = RenderKit.Text("读数正常", 9, pal.TextTertiary);
                dc.DrawText(ok, new Point(r.X + pad, statusY));
            }
        }
        if (MonitorPaused)
        {
            var pt = RenderKit.Text("已暂停", 9.5, pal.Accent, true);
            double pw = pt.WidthIncludingTrailingWhitespace + 12;
            var pr = SafeRect(r.Right - pad - pw, y0 - 20, pw, 16);
            dc.DrawRectangle(RenderKit.Faint(pal.Surface, 0.92), RenderKit.PenOf(pal.Accent, 0.9, 0.7),
                new RoundedRect(pr, pal.SquareCorners ? 3 : 8));
            dc.DrawText(pt, new Point(pr.X + 6, pr.Y + 2));
        }
    }

}
