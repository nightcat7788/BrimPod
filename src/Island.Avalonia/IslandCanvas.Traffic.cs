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
    /// <summary>若当前处于「网络流量统计」二级子视图则退回监控主视图并返回 true。</summary>
    public bool ExitTrafficDetail()
    {
        if (_monitorSubView != MonitorSubView.Traffic) return false;
        _monitorSubView = MonitorSubView.Main;
        _trafficResetConfirmUntilUtc = DateTime.MinValue;
        _trafficResetTimer?.Stop();
        _hoverTrafficBtn = null;
        _hoverTrafficDayIdx = -1;
        _hoverTrafficAppIdx = -1;
        _hoverTrafficAppCard = false;
        _appTrafficFreezer.Reset();
        Cursor = null;
        MarkDirty();
        return true;
    }

    private void ArmTrafficResetTimer()
    {
        if (_trafficResetTimer is null)
        {
            _trafficResetTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(3),
            };
            _trafficResetTimer.Tick += (_, _) =>
            {
                _trafficResetTimer.Stop();
                if (_trafficResetConfirmUntilUtc != DateTime.MinValue && DateTime.UtcNow >= _trafficResetConfirmUntilUtc)
                {
                    _trafficResetConfirmUntilUtc = DateTime.MinValue;
                    MarkDirty();
                }
            };
        }
        _trafficResetTimer.Stop();
        _trafficResetTimer.Start();
    }

    /// <summary>监控宠物伙伴舞台拖出检测（按住舞台拖动超过阈值或拖出卡片时分离到桌面）。</summary>
    // ==================== 监控页二级下钻：网络流量统计子视图（Avalonia） ====================

    private static uint ColorKey(Color c) => (uint)((c.A << 24) | (c.R << 16) | (c.G << 8) | c.B);

    private static ImmutableLinearGradientBrush TrafficGradientOf(Color from, Color to)
    {
        var key = (ColorKey(from), ColorKey(to));
        if (_trafficGradients.TryGetValue(key, out var g)) return g;
        if (_trafficGradients.Count > 128) _trafficGradients.Clear();
        var stops = new[]
        {
            new ImmutableGradientStop(0.0, from),
            new ImmutableGradientStop(1.0, to),
        };
        g = new ImmutableLinearGradientBrush(
            stops,
            opacity: 1.0,
            transform: null,
            transformOrigin: null,
            spreadMethod: GradientSpreadMethod.Pad,
            startPoint: new RelativePoint(0, 0.5, RelativeUnit.Relative),
            endPoint: new RelativePoint(1, 0.5, RelativeUnit.Relative));
        return _trafficGradients[key] = g;
    }

    private static void DrawTrafficGradientBar(DrawingContext dc, Rect rect, double frac, Color from, Color to, Palette pal)
    {
        double rad = pal.SquareCorners ? 1.0 : rect.Height / 2;
        dc.DrawRectangle(RenderKit.Faint(pal.Track, pal.IsDark ? 0.82 : 0.90), null, new RoundedRect(rect, rad));
        double w = Math.Clamp(frac, 0, 1) * rect.Width;
        if (w < 2) return;
        double drawW = Math.Min(rect.Width, Math.Max(rect.Height, w));
        dc.DrawRectangle(TrafficGradientOf(from, to), null,
            new RoundedRect(SafeRect(rect.X, rect.Y, drawW, rect.Height), rad));
    }

    private static double DrawTrafficMiniPill(DrawingContext dc, double x, double cy, string text, Color tint, Palette pal,
        double bgOpacity = 0.16, double fontSize = 8.8, bool strong = true)
    {
        var ft = RenderKit.Text(text, fontSize, tint, strong);
        double pw = ft.WidthIncludingTrailingWhitespace + 10;
        double ph = 15;
        var rect = SafeRect(x, cy - ph / 2, pw, ph);
        double rad = pal.SquareCorners ? 2.5 : 4.5;
        dc.DrawRectangle(RenderKit.Faint(tint, bgOpacity), null, new RoundedRect(rect, rad));
        dc.DrawText(ft, new Point(rect.X + (pw - ft.WidthIncludingTrailingWhitespace) / 2,
            rect.Y + (ph - ft.Height) / 2 - 0.3));
        return pw;
    }

    private void DrawTrafficDetailPage(DrawingContext dc, Palette pal, Rect r, double y0)
    {
        var s = Snapshot;
        var ts = s?.TrafficStats ?? TrafficStatsSnapshot.Empty;
        const double pad = 16;
        double left = r.X + pad;
        double W = Math.Max(160, r.Width - pad * 2);
        double H = Math.Max(140, r.Bottom - y0 - 14);

        Color dnCol = ReadableCached(DownC, pal);
        Color upCol = ReadableCached(UpC, pal);
        Color cpuCol = ResColor(Res.Cpu, pal);
        Color diskCol = ResColor(Res.Disk, pal);
        double cardRad = pal.SquareCorners ? 3 : 11;
        double btnRad = pal.SquareCorners ? 3 : 7;
        double pillRad = pal.SquareCorners ? 2.5 : 8;
        Color activeTxt = (pal.Accent.R * 299 + pal.Accent.G * 587 + pal.Accent.B * 114) / 1000 > 155
            ? Color.FromRgb(0x14, 0x18, 0x20) : Colors.White;

        // 1. 顶栏：左「← 返回监控」｜ 中「网络流量统计」+ 实时速率微胶囊 ｜ 右「今日|7日|30日」+ 防误触「重置」
        const double topH = 24;
        double topY = y0;

        var backFt = RenderKit.Text("← 返回监控", 9.5, _hoverTrafficBtn == "back" ? pal.Text : pal.TextDim, _hoverTrafficBtn == "back");
        double backW = Math.Clamp(backFt.WidthIncludingTrailingWhitespace + 14, 62, 108);
        _trafficBackBtn = SafeRect(left, topY, backW, 22);
        {
            bool h = _hoverTrafficBtn == "back";
            dc.DrawRectangle(
                h ? RenderKit.Faint(pal.Text, pal.IsDark ? 0.12 : 0.08) : RenderKit.Faint(pal.Elevated, 0.90),
                h ? RenderKit.PenOf(pal.Accent, 0.85, 0.6) : RenderKit.PenOf(pal.Rim, 0.8, 0.6),
                new RoundedRect(_trafficBackBtn, btnRad));
            dc.DrawText(backFt, new Point(_trafficBackBtn.X + (_trafficBackBtn.Width - backFt.WidthIncludingTrailingWhitespace) / 2,
                _trafficBackBtn.Y + (_trafficBackBtn.Height - backFt.Height) / 2 - 0.2));
        }

        double rx = left + W;
        bool confirmReset = DateTime.UtcNow < _trafficResetConfirmUntilUtc;
        string resetLabel = confirmReset ? "确认清零?" : "重置";
        var resetFt = RenderKit.Text(resetLabel, 9.2,
            confirmReset ? pal.Up : (_hoverTrafficBtn == "reset" ? pal.Warning : pal.TextDim), confirmReset);
        double resetW = Math.Max(confirmReset ? 62 : 36, resetFt.WidthIncludingTrailingWhitespace + 12);
        rx -= resetW;
        _trafficResetBtn = SafeRect(rx, topY, resetW, 22);
        {
            var rBg = confirmReset
                ? RenderKit.Faint(pal.Up, pal.IsDark ? 0.24 : 0.16)
                : (_hoverTrafficBtn == "reset" ? RenderKit.Faint(pal.Warning, pal.IsDark ? 0.18 : 0.12) : RenderKit.Faint(pal.Elevated, 0.90));
            var rPen = confirmReset
                ? RenderKit.PenOf(pal.Up, 0.95, 0.85)
                : (_hoverTrafficBtn == "reset" ? RenderKit.PenOf(pal.Warning, 0.85, 0.65) : RenderKit.PenOf(pal.Rim, 0.8, 0.6));
            dc.DrawRectangle(rBg, rPen, new RoundedRect(_trafficResetBtn, btnRad));
            dc.DrawText(resetFt, new Point(_trafficResetBtn.X + (_trafficResetBtn.Width - resetFt.WidthIncludingTrailingWhitespace) / 2,
                _trafficResetBtn.Y + (_trafficResetBtn.Height - resetFt.Height) / 2 - 0.2));
        }
        rx -= 5;

        // 今日 | 7日 | 30日 三段胶囊
        string[] rangeLabels = { "今日", "7日", "30日" };
        double[] segWs = new double[3];
        double totalSegW = 3;
        for (int i = 0; i < 3; i++)
        {
            var lt = RenderKit.Text(rangeLabels[i], 9.2, pal.Text, true);
            segWs[i] = Math.Max(31, Math.Ceiling(lt.WidthIncludingTrailingWhitespace + 10));
            totalSegW += segWs[i];
        }
        rx -= totalSegW;
        var segTrack = SafeRect(rx, topY, totalSegW, 22);
        dc.DrawRectangle(RenderKit.Faint(pal.Track, pal.IsDark ? 0.85 : 0.92), null, new RoundedRect(segTrack, btnRad));
        double sx = segTrack.X + 1.5;
        for (int i = 0; i < 3; i++)
        {
            var itemRect = SafeRect(sx, topY + 1.5, segWs[i], 19);
            _trafficRangeBtns[i] = itemRect;
            bool active = _trafficRange == i;
            bool hover = _hoverTrafficBtn == $"range{i}";
            if (active)
                dc.DrawRectangle(RenderKit.BrushOf(pal.Accent), null, new RoundedRect(itemRect, Math.Max(2, btnRad - 1.5)));
            else if (hover)
                dc.DrawRectangle(RenderKit.Faint(pal.Text, pal.IsDark ? 0.10 : 0.07), null, new RoundedRect(itemRect, Math.Max(2, btnRad - 1.5)));
            var lt = RenderKit.Text(rangeLabels[i], 9.2, active ? activeTxt : (hover ? pal.Text : pal.TextDim), active);
            dc.DrawText(lt, new Point(itemRect.X + (itemRect.Width - lt.WidthIncludingTrailingWhitespace) / 2,
                itemRect.Y + (itemRect.Height - lt.Height) / 2 - 0.2));
            sx += segWs[i];
        }

        // 中部标题 + 实时速率微胶囊
        double centerLeft = _trafficBackBtn.Right + 8;
        double centerRight = rx - 6;
        if (centerRight > centerLeft + 24)
        {
            var titleFt = RenderKit.Trimmed(I18n.T("网络流量统计"), 11, pal.Text, centerRight - centerLeft, true);
            dc.DrawText(titleFt, new Point(centerLeft, topY + (22 - titleFt.Height) / 2));

            double pillStart = centerLeft + titleFt.WidthIncludingTrailingWhitespace + 6;
            double pillAvail = centerRight - pillStart;
            if (s is not null && pillAvail >= 76)
            {
                var dnFt = RenderKit.Text($"↓{MonitorSnapshot.FormatSpeedFixed(s.DownloadSpeed).Trim()}", 8.6, dnCol, true);
                var upFt = RenderKit.Text($"↑{MonitorSnapshot.FormatSpeedFixed(s.UploadSpeed).Trim()}", 8.6, upCol, true);
                double liveW = dnFt.WidthIncludingTrailingWhitespace + 5 + upFt.WidthIncludingTrailingWhitespace + 12;
                if (liveW <= pillAvail)
                {
                    var liveRect = SafeRect(pillStart, topY + 2.5, liveW, 17);
                    dc.DrawRectangle(RenderKit.Faint(pal.Elevated, 0.92), RenderKit.PenOf(pal.Rim, 0.7, 0.55), new RoundedRect(liveRect, pillRad));
                    double tx = liveRect.X + 6;
                    dc.DrawText(dnFt, new Point(tx, liveRect.Y + (17 - dnFt.Height) / 2 - 0.2));
                    dc.DrawText(upFt, new Point(tx + dnFt.WidthIncludingTrailingWhitespace + 5, liveRect.Y + (17 - upFt.Height) / 2 - 0.2));
                }
            }
        }

        // 2. 双栏 Bento 主体
        const double colGap = 9, cardGap = 8;
        double bodyY = topY + topH + 8;
        double bodyH = Math.Max(140, y0 + H - bodyY);
        double leftW = Math.Floor(W * 0.565);
        double rightX = left + leftW + colGap;
        double rightW = Math.Max(120, left + W - rightX);

        double topCardH = Math.Floor((bodyH - cardGap) * 0.59);
        double botCardH = Math.Max(80, bodyH - cardGap - topCardH);

        var summaryCard = SafeRect(left, bodyY, leftW, topCardH);
        var adapterCard = SafeRect(left, bodyY + topCardH + cardGap, leftW, botCardH);
        var appCard = SafeRect(rightX, bodyY, rightW, bodyH);

        var cardBorder = RenderKit.PenOf(pal.Rim, 0.85, pal.IsDark ? 0.50 : 0.70);
        dc.DrawRectangle(RenderKit.BrushOf(pal.Elevated), cardBorder, new RoundedRect(summaryCard, cardRad));
        dc.DrawRectangle(RenderKit.BrushOf(pal.Elevated), cardBorder, new RoundedRect(adapterCard, cardRad));
        dc.DrawRectangle(RenderKit.BrushOf(pal.Elevated), cardBorder, new RoundedRect(appCard, cardRad));

        DrawTrafficSummaryCardAv(dc, pal, s, ts, summaryCard, dnCol, upCol);
        DrawTrafficAdaptersCardAv(dc, pal, ts, adapterCard, dnCol, upCol, cpuCol, diskCol);
        DrawTrafficAppsCardAv(dc, pal, s, ts, appCard, dnCol, upCol, cpuCol, activeTxt);
    }

    private void DrawTrafficSummaryCardAv(DrawingContext dc, Palette pal, MonitorSnapshot? s, TrafficStatsSnapshot ts,
        Rect card, Color dnCol, Color upCol)
    {
        const double padX = 12;
        double x0 = card.X + padX;
        double iw = Math.Max(60, card.Width - padX * 2);
        double y = card.Y + 9;

        long curDown = _trafficRange switch
        {
            0 => s?.TrafficStats?.TodayDown ?? s?.TodayDownload ?? 0,
            1 => ts.Days7Down,
            _ => ts.Days30Down,
        };
        long curUp = _trafficRange switch
        {
            0 => s?.TrafficStats?.TodayUp ?? s?.TodayUpload ?? 0,
            1 => ts.Days7Up,
            _ => ts.Days30Up,
        };
        long sessDown = s?.TrafficStats?.SessionDown ?? s?.SessionDownload ?? 0;
        long sessUp = s?.TrafficStats?.SessionUp ?? s?.SessionUpload ?? 0;
        string periodTitle = _trafficRange switch
        {
            0 => "今日累计",
            1 => "近7日累计",
            _ => "近30日累计",
        };

        int daysCount = _trafficRange == 1 ? 7 : 30;
        DailyTrafficPoint[]? dailyWindow = _trafficRange == 0 ? null : SelectDailyWindowAv(ts.DailyHistory, daysCount);

        double cy = y + 7;
        dc.DrawRectangle(RenderKit.BrushOf(pal.Accent), null, new RoundedRect(SafeRect(x0, cy - 5, 3, 10), 1.5));
        var titleFt = RenderKit.Text(periodTitle, 10.5, pal.TextDim, true);
        dc.DrawText(titleFt, new Point(x0 + 7, cy - titleFt.Height / 2));

        if (dailyWindow is not null && _hoverTrafficDayIdx >= 0 && _hoverTrafficDayIdx < dailyWindow.Length)
        {
            var dp = dailyWindow[_hoverTrafficDayIdx];
            string dateStr = dp.Date ?? "";
            string shortDate = dateStr.Length >= 10 ? dateStr[5..10] : dateStr;
            var dDate = RenderKit.Text(shortDate, 8.8, pal.TextDim, true);
            var dDn = RenderKit.Text($"↓{MonitorSnapshot.FormatBytes(dp.DownBytes)}", 8.8, dnCol, true);
            var dUp = RenderKit.Text($"↑{MonitorSnapshot.FormatBytes(dp.UpBytes)}", 8.8, upCol, true);
            double tipW = dDate.WidthIncludingTrailingWhitespace + dDn.WidthIncludingTrailingWhitespace + dUp.WidthIncludingTrailingWhitespace + 18;
            double maxTipW = Math.Max(40, card.Right - padX - (x0 + 7 + titleFt.WidthIncludingTrailingWhitespace + 6));
            if (tipW <= maxTipW)
            {
                var tipRect = SafeRect(card.Right - padX - tipW, y - 1, tipW, 16);
                dc.DrawRectangle(RenderKit.Faint(pal.Surface, pal.IsDark ? 0.85 : 0.94),
                    RenderKit.PenOf(pal.Accent, 0.75, 0.55), new RoundedRect(tipRect, pal.SquareCorners ? 2.5 : 5));
                double tx = tipRect.X + 5;
                dc.DrawText(dDate, new Point(tx, tipRect.Y + (16 - dDate.Height) / 2 - 0.2));
                tx += dDate.WidthIncludingTrailingWhitespace + 4;
                dc.DrawText(dDn, new Point(tx, tipRect.Y + (16 - dDn.Height) / 2 - 0.2));
                tx += dDn.WidthIncludingTrailingWhitespace + 4;
                dc.DrawText(dUp, new Point(tx, tipRect.Y + (16 - dUp.Height) / 2 - 0.2));
            }
        }
        else
        {
            var totFt = RenderKit.Text(MonitorSnapshot.FormatBytes(curDown + curUp), 9.5, pal.TextTertiary, true);
            dc.DrawText(totFt, new Point(card.Right - padX - totFt.WidthIncludingTrailingWhitespace, cy - totFt.Height / 2));
        }
        y += 18;

        // 大字累计上下行读数
        double bl = Math.Round(y + 16);
        var dArrow = RenderKit.Text("↓", 13.5, dnCol, true);
        var dVal = RenderKit.Text(MonitorSnapshot.FormatBytes(curDown), 16, pal.Text, true);
        RenderKit.Baseline(dc, dArrow, x0, bl);
        RenderKit.Baseline(dc, dVal, x0 + dArrow.WidthIncludingTrailingWhitespace + 2, bl);

        double upStart = Math.Max(x0 + iw * 0.48, x0 + dArrow.WidthIncludingTrailingWhitespace + dVal.WidthIncludingTrailingWhitespace + 14);
        if (upStart + 44 < card.Right - padX)
        {
            var uArrow = RenderKit.Text("↑", 13.5, upCol, true);
            var uVal = RenderKit.Trimmed(MonitorSnapshot.FormatBytes(curUp), 16, pal.Text,
                Math.Max(30, card.Right - padX - upStart - uArrow.WidthIncludingTrailingWhitespace - 2), true);
            RenderKit.Baseline(dc, uArrow, upStart, bl);
            RenderKit.Baseline(dc, uVal, upStart + uArrow.WidthIncludingTrailingWhitespace + 2, bl);
        }
        y += 23;

        // 副行：本次会话 + 今日峰值
        double rightEdge = card.Right - padX;
        var peakLbl = RenderKit.Text("今日峰值", 8.8, pal.TextTertiary);
        var peakVal = RenderKit.Text($"↓{MonitorSnapshot.FormatSpeedFixed(ts.PeakDownSpeed).Trim()} ↑{MonitorSnapshot.FormatSpeedFixed(ts.PeakUpSpeed).Trim()}", 8.8, pal.TextDim);
        double peakW = peakLbl.WidthIncludingTrailingWhitespace + 3 + peakVal.WidthIncludingTrailingWhitespace;
        double peakX = rightEdge - peakW;

        var sessLbl = RenderKit.Text("本次会话", 8.8, pal.TextTertiary);
        dc.DrawText(sessLbl, new Point(x0, y));
        double sessValX = x0 + sessLbl.WidthIncludingTrailingWhitespace + 3;
        var sessVal = RenderKit.Trimmed($"↓{MonitorSnapshot.FormatBytes(sessDown)} ↑{MonitorSnapshot.FormatBytes(sessUp)}",
            8.8, pal.TextDim, Math.Max(30, peakX - sessValX - 8), false);
        dc.DrawText(sessVal, new Point(sessValX, y));
        if (peakX >= sessValX + 34)
        {
            dc.DrawText(peakLbl, new Point(peakX, y));
            dc.DrawText(peakVal, new Point(peakX + peakLbl.WidthIncludingTrailingWhitespace + 3, y));
        }
        y += 16;

        dc.DrawLine(RenderKit.PenOf(pal.Hairline, 0.9, 0.7), new Point(x0, y), new Point(rightEdge, y));
        y += 6;

        double chartH = Math.Max(30, card.Bottom - y - 8);
        var chartRect = SafeRect(x0, y, iw, chartH);
        _trafficDayBarRects.Clear();

        if (_trafficRange == 0)
        {
            double ratioH = 15;
            double sparkH = Math.Max(20, chartRect.Height - ratioH - 7);
            double halfW = (chartRect.Width - 10) / 2;
            double subRad = pal.SquareCorners ? 2 : 5;

            var downArea = SafeRect(chartRect.X, chartRect.Y + 1, halfW, sparkH);
            dc.DrawRectangle(RenderKit.Faint(pal.Surface, pal.IsDark ? 0.42 : 0.60), null, new RoundedRect(downArea, subRad));
            int nDn = _history.Series(HistoryBuffer.Kind.Down, _curveBuf.Length, _curveBuf, 0);
            if (nDn > 1) RenderKit.Sparkline(dc, SafeRect(downArea.X + 2, downArea.Y + 14, Math.Max(4, downArea.Width - 4), Math.Max(4, downArea.Height - 16)), _curveBuf, nDn, dnCol);
            dc.DrawText(RenderKit.Text($"↓ {MonitorSnapshot.FormatSpeed(s?.DownloadSpeed ?? 0)}", 8.8, dnCol, true),
                new Point(downArea.X + 4, downArea.Y + 2));

            double rightSparkX = chartRect.X + halfW + 10;
            var upArea = SafeRect(rightSparkX, chartRect.Y + 1, Math.Max(20, chartRect.Right - rightSparkX), sparkH);
            dc.DrawRectangle(RenderKit.Faint(pal.Surface, pal.IsDark ? 0.42 : 0.60), null, new RoundedRect(upArea, subRad));
            int nUp = _history.Series(HistoryBuffer.Kind.Up, _curveBuf.Length, _curveBuf, 0);
            if (nUp > 1) RenderKit.Sparkline(dc, SafeRect(upArea.X + 2, upArea.Y + 14, Math.Max(4, upArea.Width - 4), Math.Max(4, upArea.Height - 16)), _curveBuf, nUp, upCol);
            dc.DrawText(RenderKit.Text($"↑ {MonitorSnapshot.FormatSpeed(s?.UploadSpeed ?? 0)}", 8.8, upCol, true),
                new Point(upArea.X + 4, upArea.Y + 2));

            // 上下行占比条
            double barRowY = chartRect.Bottom - ratioH + 2;
            long sumToday = Math.Max(0L, curDown) + Math.Max(0L, curUp);
            double downFrac = sumToday > 0 ? Math.Clamp(curDown / (double)Math.Max(1L, sumToday), 0, 1) : 0;
            int dnPct = sumToday > 0 ? (int)Math.Round(downFrac * 100) : 0;
            int upPct = sumToday > 0 ? 100 - dnPct : 0;

            var dPctFt = RenderKit.Text($"↓{dnPct}%", 8.8, dnCol, true);
            var uPctFt = RenderKit.Text($"↑{upPct}%", 8.8, upCol, true);
            dc.DrawText(dPctFt, new Point(chartRect.X, barRowY));
            dc.DrawText(uPctFt, new Point(chartRect.Right - uPctFt.WidthIncludingTrailingWhitespace, barRowY));

            double barX = chartRect.X + dPctFt.WidthIncludingTrailingWhitespace + 6;
            double barW = Math.Max(20, chartRect.Right - uPctFt.WidthIncludingTrailingWhitespace - 6 - barX);
            double barY = barRowY + 4;
            double barRad = pal.SquareCorners ? 1.5 : 2.5;
            dc.DrawRectangle(RenderKit.Faint(pal.Track, 0.8), null, new RoundedRect(SafeRect(barX, barY, barW, 5), barRad));
            if (sumToday > 0)
            {
                double dw = barW * downFrac;
                double uw = barW - dw;
                if (dw >= 2)
                    dc.DrawRectangle(RenderKit.BrushOf(dnCol), null, new RoundedRect(SafeRect(barX, barY, dw, 5), barRad));
                if (uw >= 2)
                    dc.DrawRectangle(RenderKit.BrushOf(upCol), null,
                        new RoundedRect(SafeRect(barX + dw + (dw >= 2 ? 1 : 0), barY, Math.Max(2, uw - (dw >= 2 ? 1 : 0)), 5), barRad));
            }
        }
        else if (dailyWindow is { Length: > 0 })
        {
            double axisH = 14;
            double plotH = Math.Max(20, chartRect.Height - axisH);
            double plotBottom = chartRect.Y + plotH;
            int n = dailyWindow.Length;
            long maxDay = 1L;
            for (int i = 0; i < n; i++)
            {
                long tot = Math.Max(0L, dailyWindow[i].DownBytes) + Math.Max(0L, dailyWindow[i].UpBytes);
                if (tot > maxDay) maxDay = tot;
            }

            double slotW = chartRect.Width / Math.Max(1, n);
            double barW = Math.Clamp(slotW * (n <= 7 ? 0.52 : 0.68), 3, 22);
            double barRad = pal.SquareCorners ? 1 : Math.Min(3, barW / 2);

            for (int i = 0; i < n; i++)
            {
                var dp = dailyWindow[i];
                double slotX = chartRect.X + i * slotW;
                _trafficDayBarRects.Add(SafeRect(slotX, chartRect.Y, slotW, chartRect.Height));

                bool hovered = i == _hoverTrafficDayIdx;
                if (hovered)
                {
                    dc.DrawRectangle(RenderKit.Faint(pal.Accent, pal.IsDark ? 0.14 : 0.10), null,
                        new RoundedRect(SafeRect(slotX + 0.5, chartRect.Y, Math.Max(2, slotW - 1), plotH + 1), pal.SquareCorners ? 1.5 : 4));
                }

                double bx = slotX + (slotW - barW) / 2;
                long dn = Math.Max(0L, dp.DownBytes);
                long up = Math.Max(0L, dp.UpBytes);
                long tot = dn + up;

                if (tot <= 0)
                {
                    dc.DrawRectangle(RenderKit.Faint(pal.Track, hovered ? 0.95 : 0.62), null,
                        new RoundedRect(SafeRect(bx, plotBottom - 2, barW, 2), 1));
                }
                else
                {
                    double totalH = Math.Max(4, (tot / (double)maxDay) * (plotH - 3));
                    double dH = dn > 0 ? totalH * (dn / (double)tot) : 0;
                    double uH = up > 0 ? totalH - dH : 0;
                    if (dn > 0 && dH < 2) { dH = 2; uH = Math.Max(0, totalH - dH); }
                    if (up > 0 && uH < 2) { uH = 2; dH = Math.Max(0, totalH - uH); }

                    double curBottom = plotBottom;
                    if (dH >= 1)
                    {
                        dc.DrawRectangle(hovered ? RenderKit.BrushOf(dnCol) : RenderKit.Faint(dnCol, 0.88), null,
                            new RoundedRect(SafeRect(bx, curBottom - dH, barW, dH), barRad));
                        curBottom -= dH + (uH >= 1 ? 0.8 : 0);
                    }
                    if (uH >= 1)
                    {
                        dc.DrawRectangle(hovered ? RenderKit.BrushOf(upCol) : RenderKit.Faint(upCol, 0.88), null,
                            new RoundedRect(SafeRect(bx, Math.Max(chartRect.Y, curBottom - uH), barW, uH), barRad));
                    }
                }

                bool showTick = n <= 7 || i == 0 || i == n / 2 || i == n - 1;
                if (showTick)
                {
                    string dateStr = dp.Date ?? "";
                    string lbl = dateStr.Length >= 10 ? dateStr[5..10] : dateStr;
                    var tickFt = RenderKit.Text(lbl, 8, hovered ? pal.Text : pal.TextTertiary, hovered);
                    double tx = slotX + (slotW - tickFt.WidthIncludingTrailingWhitespace) / 2;
                    tx = Math.Clamp(tx, chartRect.X, Math.Max(chartRect.X, chartRect.Right - tickFt.WidthIncludingTrailingWhitespace));
                    dc.DrawText(tickFt, new Point(tx, plotBottom + 2));
                }
            }
        }
    }

    private void DrawTrafficAdaptersCardAv(DrawingContext dc, Palette pal, TrafficStatsSnapshot ts, Rect card,
        Color dnCol, Color upCol, Color cpuCol, Color diskCol)
    {
        const double padX = 12;
        double x0 = card.X + padX;
        double iw = Math.Max(60, card.Width - padX * 2);
        double y = card.Y + 8;

        double cy = y + 7;
        dc.DrawRectangle(RenderKit.BrushOf(diskCol), null, new RoundedRect(SafeRect(x0, cy - 5, 3, 10), 1.5));
        var titleFt = RenderKit.Text("网卡分项", 10.5, pal.Text, true);
        dc.DrawText(titleFt, new Point(x0 + 7, cy - titleFt.Height / 2));

        string rangeTag = _trafficRange switch { 0 => "今日", 1 => "7日", _ => "30日" };
        var tagFt = RenderKit.Text(rangeTag, 9, pal.TextTertiary);
        dc.DrawText(tagFt, new Point(card.Right - padX - tagFt.WidthIncludingTrailingWhitespace, cy - tagFt.Height / 2));
        y += 18;

        dc.DrawLine(RenderKit.PenOf(pal.Hairline, 0.9, 0.7), new Point(x0, y), new Point(card.Right - padX, y));
        y += 6;

        var adapters = SortAdaptersByPeriodAv(ts.Adapters, _trafficRange);
        if (adapters.Length == 0)
        {
            dc.DrawText(RenderKit.Text("暂无网卡流量记录", 10, pal.TextTertiary), new Point(x0, y + 6));
            return;
        }

        double availH = Math.Max(26, card.Bottom - y - 6);
        int maxShow = availH >= 78 ? 3 : 2;
        int count = Math.Min(maxShow, adapters.Length);
        double rowStep = Math.Min(31, availH / Math.Max(1, count));

        long totalPeriod = 0;
        for (int i = 0; i < adapters.Length; i++)
        {
            var (adDn, adUp) = AdapterPeriodBytesAv(adapters[i], _trafficRange);
            totalPeriod += Math.Max(0L, adDn) + Math.Max(0L, adUp);
        }
        double denom = Math.Max(1.0, totalPeriod);

        for (int i = 0; i < count; i++)
        {
            var a = adapters[i];
            var (adDn, adUp) = AdapterPeriodBytesAv(a, _trafficRange);
            double rcy = y + 7;

            string kindLabel = a.Kind == "wifi" ? "无线网络" : a.Kind == "ethernet" ? "有线网络" : "网络";
            Color kindCol = a.Kind == "wifi" ? cpuCol : a.Kind == "ethernet" ? dnCol : pal.TextDim;
            double pw = DrawTrafficMiniPill(dc, x0, rcy, kindLabel, kindCol, pal, bgOpacity: 0.16, fontSize: 8.4, strong: true);

            var dnFt = RenderKit.Text($"↓{MonitorSnapshot.FormatBytes(adDn)}", 9, dnCol, true);
            var upFt = RenderKit.Text($"↑{MonitorSnapshot.FormatBytes(adUp)}", 9, upCol);
            double rightW = dnFt.WidthIncludingTrailingWhitespace + 5 + upFt.WidthIncludingTrailingWhitespace;
            double valX = card.Right - padX - rightW;
            dc.DrawText(dnFt, new Point(valX, rcy - dnFt.Height / 2));
            dc.DrawText(upFt, new Point(valX + dnFt.WidthIncludingTrailingWhitespace + 5, rcy - upFt.Height / 2));

            double nameX = x0 + pw + 5;
            double nameMaxW = Math.Max(24, valX - nameX - 5);
            var nameFt = RenderKit.Trimmed(a.Name ?? "", 9.8, a.IsUp ? pal.Text : pal.TextDim, nameMaxW, false);
            dc.DrawText(nameFt, new Point(nameX, rcy - nameFt.Height / 2));

            double frac = totalPeriod > 0 ? Math.Clamp((Math.Max(0L, adDn) + Math.Max(0L, adUp)) / denom, 0, 1) : 0;
            DrawTrafficGradientBar(dc, SafeRect(x0, y + 18, iw, 3.8), frac, dnCol, kindCol, pal);
            y += rowStep;
        }
    }

    private void DrawTrafficAppsCardAv(DrawingContext dc, Palette pal, MonitorSnapshot? s, TrafficStatsSnapshot ts,
        Rect card, Color dnCol, Color upCol, Color cpuCol, Color activeTxt)
    {
        _trafficAppCardRect = card;
        const double padX = 11;
        double x0 = card.X + padX;
        double iw = Math.Max(80, card.Width - padX * 2);
        double y = card.Y + 9;

        double headCy = y + 10;
        dc.DrawRectangle(RenderKit.BrushOf(dnCol), null, new RoundedRect(SafeRect(x0, headCy - 5.5, 3, 11), 1.5));

        var liveT = RenderKit.Text("实时", 9, !_trafficAppCumulative ? activeTxt : pal.TextDim, true);
        var cumT = RenderKit.Text("累计", 9, _trafficAppCumulative ? activeTxt : pal.TextDim, true);
        const double segH = 20;
        double segW = Math.Clamp(Math.Ceiling(Math.Max(liveT.WidthIncludingTrailingWhitespace, cumT.WidthIncludingTrailingWhitespace) * 2 + 16), 74, Math.Max(74, iw - 56));
        double segRad = pal.SquareCorners ? 3 : 10;
        double segInnerRad = pal.SquareCorners ? 2 : 8.5;
        _trafficAppSortBtn = SafeRect(card.Right - padX - segW, y, segW, segH);
        dc.DrawRectangle(RenderKit.Faint(pal.Track, _hoverTrafficBtn == "appsort" ? 1.0 : 0.85), null,
            new RoundedRect(_trafficAppSortBtn, segRad));
        double halfW = segW / 2;
        var selRect = SafeRect(_trafficAppSortBtn.X + (_trafficAppCumulative ? halfW : 1.5), y + 1.5, halfW - 1.5, segH - 3);
        dc.DrawRectangle(RenderKit.BrushOf(pal.Accent), null, new RoundedRect(selRect, segInnerRad));
        dc.DrawText(liveT, new Point(_trafficAppSortBtn.X + halfW / 2 - liveT.WidthIncludingTrailingWhitespace / 2, y + (segH - liveT.Height) / 2 - 0.3));
        dc.DrawText(cumT, new Point(_trafficAppSortBtn.X + halfW + halfW / 2 - cumT.WidthIncludingTrailingWhitespace / 2, y + (segH - cumT.Height) / 2 - 0.3));

        double titleMaxW = Math.Max(40, _trafficAppSortBtn.X - (x0 + 7) - 5);
        var titleFt = RenderKit.Trimmed(I18n.T("应用流量榜"), 10.8, pal.Text, titleMaxW, true);
        dc.DrawText(titleFt, new Point(x0 + 7, headCy - titleFt.Height / 2));
        y += segH + 5;

        if (ts.AppTrafficNeedsAdmin)
        {
            DrawTrafficMiniPill(dc, x0, y + 7, "需提权统计流量", pal.Warning, pal, bgOpacity: 0.16, fontSize: 8.8, strong: true);
            y += 18;
        }

        dc.DrawLine(RenderKit.PenOf(pal.Hairline, 0.9, 0.7), new Point(x0, y), new Point(card.Right - padX, y));
        y += 6;

        _trafficAppRowRects.Clear();
        if (s is null || !ts.AppTrafficReady)
        {
            dc.DrawText(RenderKit.Text("采样中…", 10, pal.TextTertiary), new Point(x0, y + 8));
            return;
        }

        string sortKey = ts.AppTrafficNeedsAdmin ? "conn" : (_trafficAppCumulative ? "cum" : "live");
        var incoming = SortAppTrafficAv(ts.TopApps, ts.AppTrafficNeedsAdmin, _trafficAppCumulative);
        var apps = _appTrafficFreezer.Apply(incoming, frozen: _hoverTrafficAppCard || _hoverTrafficAppIdx >= 0, sortKey: sortKey);

        if (apps.Length == 0)
        {
            dc.DrawText(RenderKit.Text("暂无活跃网络应用", 10, pal.TextTertiary), new Point(x0, y + 8));
            return;
        }

        double availH = Math.Max(28, card.Bottom - y - 6);
        int maxShow = Math.Clamp((int)Math.Floor(availH / 30.0), 3, 10);
        int count = Math.Min(maxShow, apps.Length);
        double rowStep = Math.Min(35, availH / Math.Max(1, count));

        double maxMetric = 1;
        for (int i = 0; i < count; i++)
        {
            double m = ts.AppTrafficNeedsAdmin
                ? apps[i].ActiveConnections
                : (_trafficAppCumulative ? (apps[i].SessionDown + apps[i].SessionUp) : (apps[i].DownSpeed + apps[i].UpSpeed));
            if (m > maxMetric) maxMetric = m;
        }

        double rowRad = pal.SquareCorners ? 3 : 6;
        for (int i = 0; i < count; i++)
        {
            var app = apps[i];
            var rowRect = SafeRect(x0 - 4, y, iw + 8, Math.Max(24, rowStep - 2));
            _trafficAppRowRects.Add(rowRect);
            if (i == _hoverTrafficAppIdx)
                dc.DrawRectangle(RenderKit.Faint(pal.Text, pal.IsDark ? 0.06 : 0.05), null, new RoundedRect(rowRect, rowRad));

            double iconY = y + 3;
            byte[]? iconBytes = app.ExePath is { Length: > 0 } ep ? AppIcons?.Get(ep) : null;
            var bmp = RenderKit.Bitmap(iconBytes);
            if (bmp is not null)
            {
                RenderKit.DrawBitmap(dc, bmp, SafeRect(x0, iconY, 15, 15));
            }
            else
            {
                Color badgeCol = ts.AppTrafficNeedsAdmin ? pal.Warning : (_trafficAppCumulative ? cpuCol : dnCol);
                dc.DrawRectangle(RenderKit.Faint(badgeCol, 0.22), null,
                    new RoundedRect(SafeRect(x0, iconY, 15, 15), pal.SquareCorners ? 2 : 4));
                string appName = app.Name ?? "";
                var ini = RenderKit.Text(appName.Length > 0 ? appName[..1].ToUpperInvariant() : "?", 8.5, badgeCol, true);
                dc.DrawText(ini, new Point(x0 + 7.5 - ini.WidthIncludingTrailingWhitespace / 2, iconY + 7.5 - ini.Height / 2));
            }

            string rightText;
            Color rightCol;
            double downPart, upPart;
            if (ts.AppTrafficNeedsAdmin)
            {
                rightText = $"{app.ActiveConnections} 连接";
                rightCol = pal.Warning;
                downPart = app.ActiveConnections;
                upPart = 0;
            }
            else if (_trafficAppCumulative)
            {
                long tot = Math.Max(0L, app.SessionDown) + Math.Max(0L, app.SessionUp);
                rightText = MonitorSnapshot.FormatBytes(tot);
                rightCol = tot > 0 ? pal.Text : pal.TextTertiary;
                downPart = Math.Max(0L, app.SessionDown);
                upPart = Math.Max(0L, app.SessionUp);
            }
            else
            {
                double spd = Math.Max(0, app.DownSpeed) + Math.Max(0, app.UpSpeed);
                rightText = MonitorSnapshot.FormatSpeed(spd);
                rightCol = spd >= 1 ? dnCol : pal.TextTertiary;
                downPart = Math.Max(0, app.DownSpeed);
                upPart = Math.Max(0, app.UpSpeed);
            }

            var valFt = RenderKit.Text(rightText, 9.8, rightCol, true);
            double valX = card.Right - padX - valFt.WidthIncludingTrailingWhitespace;
            dc.DrawText(valFt, new Point(valX, iconY + (15 - valFt.Height) / 2));

            double nameMaxW = Math.Max(26, valX - (x0 + 20) - 5);
            var nameFt = RenderKit.Trimmed(app.Name ?? "", 10.2, pal.Text, nameMaxW, false);
            dc.DrawText(nameFt, new Point(x0 + 20, iconY + (15 - nameFt.Height) / 2));

            double barY = iconY + 17.5;
            double barW = Math.Max(24, card.Right - padX - (x0 + 20));
            double barRad = pal.SquareCorners ? 1 : 1.2;
            dc.DrawRectangle(RenderKit.Faint(pal.Track, 0.62), null, new RoundedRect(SafeRect(x0 + 20, barY, barW, 2.5), barRad));
            double totMetric = downPart + upPart;
            if (totMetric > 0)
            {
                double totalFill = Math.Clamp(totMetric / Math.Max(1.0, maxMetric), 0.04, 1.0) * barW;
                if (ts.AppTrafficNeedsAdmin)
                {
                    dc.DrawRectangle(RenderKit.Faint(pal.Warning, 0.88), null,
                        new RoundedRect(SafeRect(x0 + 20, barY, Math.Max(3, totalFill), 2.5), barRad));
                }
                else
                {
                    double dFill = totalFill * (downPart / Math.Max(1e-6, totMetric));
                    double uFill = totalFill - dFill;
                    if (dFill >= 1.5)
                        dc.DrawRectangle(RenderKit.Faint(dnCol, 0.88), null,
                            new RoundedRect(SafeRect(x0 + 20, barY, dFill, 2.5), barRad));
                    if (uFill >= 1.5)
                        dc.DrawRectangle(RenderKit.Faint(upCol, 0.88), null,
                            new RoundedRect(SafeRect(x0 + 20 + dFill, barY, uFill, 2.5), barRad));
                }
            }
            y += rowStep;
        }
    }

    private static (long Down, long Up) AdapterPeriodBytesAv(AdapterTrafficStat a, int range)
        => TrafficQueryHelpers.AdapterPeriodBytes(a, range);

    private static AdapterTrafficStat[] SortAdaptersByPeriodAv(AdapterTrafficStat[]? raw, int range)
        => TrafficQueryHelpers.SortAdaptersByPeriod(raw, range);

    private static DailyTrafficPoint[] SelectDailyWindowAv(DailyTrafficPoint[]? history, int days)
        => TrafficQueryHelpers.SelectDailyWindow(history, days);

    private static AppTrafficStat[] SortAppTrafficAv(AppTrafficStat[]? raw, bool needsAdmin, bool cumulative)
        => TrafficQueryHelpers.SortAppTraffic(raw, needsAdmin, cumulative);

}
