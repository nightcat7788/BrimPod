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
    // ==================== 二级下钻：网络流量统计子视图 ====================

    private void DrawTrafficDetailView(DrawingContext dc, Palette pal, MonitorSnapshot? s, double W, double H, double ppd)
    {
        var ts = s?.TrafficStats ?? TrafficStatsSnapshot.Empty;
        double radBtn = pal.SquareCorners ? 3 : 7;
        double radPill = pal.SquareCorners ? 2.5 : 8;
        Color activeTxt = (pal.Accent.R * 299 + pal.Accent.G * 587 + pal.Accent.B * 114) / 1000 > 155
            ? Color.FromRgb(0x14, 0x18, 0x20) : Colors.White;

        // 1. 顶栏：左「← 返回监控」 ｜ 中「网络流量统计」+ 实时速率微胶囊 ｜ 右「今日|7日|30日」+ 防误触「重置」
        const double topH = 24;
        double topY = 1;

        var backFt = RenderKit.Text("← 返回监控", 9.5, _hoverDetailBtn == "back" ? pal.Text : pal.TextDim, _hoverDetailBtn == "back", ppd);
        double backW = Math.Clamp(backFt.WidthIncludingTrailingWhitespace + 14, 62, 108);
        _backBtnRect = DrawDetailPillButton(dc, pal, "← 返回监控", 0, topY, backW, 22, false, _hoverDetailBtn == "back", pal.Accent, radBtn, ppd);

        // 右侧从右往左排，绝不越界或与标题碰撞
        double rx = W;
        bool confirmReset = DateTime.UtcNow < _resetConfirmUntilUtc;
        string resetLabel = confirmReset ? "确认清零?" : "重置";
        var resetFt = RenderKit.Text(resetLabel, 9.2, confirmReset ? pal.Up : pal.TextDim, confirmReset, ppd);
        double resetW = Math.Max(confirmReset ? 62 : 36, resetFt.WidthIncludingTrailingWhitespace + 12);
        rx -= resetW;
        _resetBtnRect = RenderKit.SafeRect(rx, topY, resetW, 22);
        {
            var rBg = confirmReset
                ? RenderKit.Faint(pal.Up, pal.IsDark ? 0.24 : 0.16)
                : (_hoverDetailBtn == "reset" ? RenderKit.Faint(pal.Warning, pal.IsDark ? 0.18 : 0.12) : RenderKit.Faint(pal.SurfaceAlt, 0.90));
            var rPen = confirmReset
                ? RenderKit.PenOf(pal.Up, 0.95, 0.85)
                : (_hoverDetailBtn == "reset" ? RenderKit.PenOf(pal.Warning, 0.85, 0.65) : RenderKit.PenOf(pal.Track, 0.8, 0.6));
            dc.DrawRoundedRectangle(rBg, rPen, _resetBtnRect, radBtn, radBtn);
            var rTxt = RenderKit.Text(resetLabel, 9.2,
                confirmReset ? pal.Up : (_hoverDetailBtn == "reset" ? pal.Warning : pal.TextDim), confirmReset, ppd);
            dc.DrawText(rTxt, new Point(_resetBtnRect.X + (_resetBtnRect.Width - rTxt.WidthIncludingTrailingWhitespace) / 2,
                _resetBtnRect.Y + (_resetBtnRect.Height - rTxt.Height) / 2 - 0.2));
        }
        rx -= 5;

        // 今日 | 7日 | 30日 三段胶囊
        string[] rangeLabels = { "今日", "7日", "30日" };
        double[] segWs = new double[3];
        double totalSegW = 3;
        for (int i = 0; i < 3; i++)
        {
            var lt = RenderKit.Text(rangeLabels[i], 9.2, pal.Text, true, ppd);
            segWs[i] = Math.Max(31, Math.Ceiling(lt.WidthIncludingTrailingWhitespace + 10));
            totalSegW += segWs[i];
        }
        rx -= totalSegW;
        var segTrack = RenderKit.SafeRect(rx, topY, totalSegW, 22);
        dc.DrawRoundedRectangle(RenderKit.Faint(pal.Track, pal.IsDark ? 0.85 : 0.92), null, segTrack, radBtn, radBtn);
        double sx = segTrack.X + 1.5;
        for (int i = 0; i < 3; i++)
        {
            var itemRect = RenderKit.SafeRect(sx, topY + 1.5, segWs[i], 19);
            _rangeBtnRects[i] = itemRect;
            bool active = _trafficRange == i;
            bool hover = _hoverDetailBtn == $"range{i}";
            if (active)
                dc.DrawRoundedRectangle(RenderKit.BrushOf(pal.Accent), null, itemRect, Math.Max(2, radBtn - 1.5), Math.Max(2, radBtn - 1.5));
            else if (hover)
                dc.DrawRoundedRectangle(RenderKit.Faint(pal.Text, pal.IsDark ? 0.10 : 0.07), null, itemRect, Math.Max(2, radBtn - 1.5), Math.Max(2, radBtn - 1.5));
            var lt = RenderKit.Text(rangeLabels[i], 9.2, active ? activeTxt : (hover ? pal.Text : pal.TextDim), active, ppd);
            dc.DrawText(lt, new Point(itemRect.X + (itemRect.Width - lt.WidthIncludingTrailingWhitespace) / 2,
                itemRect.Y + (itemRect.Height - lt.Height) / 2 - 0.2));
            sx += segWs[i];
        }

        // 中部标题 + 实时速率微胶囊（仅在有足够空间时绘制，确保零碰撞）
        double centerLeft = _backBtnRect.Right + 8;
        double centerRight = rx - 6;
        if (centerRight > centerLeft + 24)
        {
            double maxTitleW = centerRight - centerLeft;
            var titleFt = RenderKit.Trimmed("网络流量统计", 11, pal.Text, maxTitleW, true, ppd);
            dc.DrawText(titleFt, new Point(centerLeft, topY + (22 - titleFt.Height) / 2));

            double pillStart = centerLeft + titleFt.WidthIncludingTrailingWhitespace + 6;
            double pillAvail = centerRight - pillStart;
            if (s is not null && pillAvail >= 76)
            {
                string dnS = $"↓{MonitorSnapshot.FormatSpeedFixed(s.DownloadSpeed).Trim()}";
                string upS = $"↑{MonitorSnapshot.FormatSpeedFixed(s.UploadSpeed).Trim()}";
                var dnFt = RenderKit.Text(dnS, 8.6, DownTint(pal), true, ppd);
                var upFt = RenderKit.Text(upS, 8.6, UpTint(pal), true, ppd);
                double liveW = dnFt.WidthIncludingTrailingWhitespace + 5 + upFt.WidthIncludingTrailingWhitespace + 12;
                if (liveW <= pillAvail)
                {
                    var liveRect = RenderKit.SafeRect(pillStart, topY + 2.5, liveW, 17);
                    dc.DrawRoundedRectangle(RenderKit.Faint(pal.SurfaceAlt, 0.90), RenderKit.PenOf(pal.Track, 0.7, 0.55), liveRect, radPill, radPill);
                    double tx = liveRect.X + 6;
                    dc.DrawText(dnFt, new Point(tx, liveRect.Y + (17 - dnFt.Height) / 2 - 0.2));
                    dc.DrawText(upFt, new Point(tx + dnFt.WidthIncludingTrailingWhitespace + 5, liveRect.Y + (17 - upFt.Height) / 2 - 0.2));
                }
            }
        }

        // 2. 双栏 Bento 主体：左栏（上汇总趋势卡 + 下网卡分项卡） ｜ 右栏（整高应用流量榜卡）
        const double colGap = 8, cardGap = 7;
        double bodyY = topY + topH + 5;
        double bodyH = Math.Max(120, H - bodyY - 2);
        double leftW = Math.Floor(W * 0.565);
        double rightX = leftW + colGap;
        double rightW = Math.Max(120, W - rightX);

        double topCardH = Math.Floor((bodyH - cardGap) * 0.59);
        double botCardH = Math.Max(74, bodyH - cardGap - topCardH);

        var summaryCard = RenderKit.SafeRect(0, bodyY, leftW, topCardH);
        var adapterCard = RenderKit.SafeRect(0, bodyY + topCardH + cardGap, leftW, botCardH);
        var appCard = RenderKit.SafeRect(rightX, bodyY, rightW, bodyH);

        DrawCard(dc, summaryCard, pal);
        DrawCard(dc, adapterCard, pal);
        DrawCard(dc, appCard, pal);

        DrawTrafficSummaryCard(dc, pal, s, ts, summaryCard, ppd);
        DrawTrafficAdaptersCard(dc, pal, ts, adapterCard, ppd);
        DrawTrafficAppsCard(dc, pal, s, ts, appCard, activeTxt, ppd);
    }

    private void DrawTrafficSummaryCard(DrawingContext dc, Palette pal, MonitorSnapshot? s, TrafficStatsSnapshot ts, Rect card, double ppd)
    {
        const double padX = 11;
        double x0 = card.X + padX;
        double iw = Math.Max(60, card.Width - padX * 2);
        double y = card.Y + 8;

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
        DailyTrafficPoint[]? dailyWindow = _trafficRange == 0 ? null : SelectDailyWindow(ts.DailyHistory, daysCount);

        // 1. 卡片标题行 + 悬停某日柱子时右上角精确读数
        double cy = y + 7;
        dc.DrawRoundedRectangle(RenderKit.BrushOf(pal.Accent), null, RenderKit.SafeRect(x0, cy - 5, 3, 10), 1.5, 1.5);
        var titleFt = RenderKit.Text(periodTitle, 10, pal.TextDim, true, ppd);
        dc.DrawText(titleFt, new Point(x0 + 7, cy - titleFt.Height / 2));

        if (dailyWindow is not null && _hoverDayIdx >= 0 && _hoverDayIdx < dailyWindow.Length)
        {
            var dp = dailyWindow[_hoverDayIdx];
            string dateStr = dp.Date ?? "";
            string shortDate = dateStr.Length >= 10 ? dateStr[5..10] : dateStr;
            var dDate = RenderKit.Text(shortDate, 8.6, pal.TextDim, true, ppd);
            var dDn = RenderKit.Text($"↓{MonitorSnapshot.FormatBytes(dp.DownBytes)}", 8.6, DownTint(pal), true, ppd);
            var dUp = RenderKit.Text($"↑{MonitorSnapshot.FormatBytes(dp.UpBytes)}", 8.6, UpTint(pal), true, ppd);
            double tipW = dDate.WidthIncludingTrailingWhitespace + dDn.WidthIncludingTrailingWhitespace + dUp.WidthIncludingTrailingWhitespace + 18;
            double maxTipW = Math.Max(40, card.Right - padX - (x0 + 7 + titleFt.WidthIncludingTrailingWhitespace + 6));
            if (tipW <= maxTipW)
            {
                var tipRect = RenderKit.SafeRect(card.Right - padX - tipW, y - 1, tipW, 16);
                double tRad = pal.SquareCorners ? 2.5 : 5;
                dc.DrawRoundedRectangle(RenderKit.Faint(pal.Surface, pal.IsDark ? 0.85 : 0.94),
                    RenderKit.PenOf(pal.Accent, 0.75, 0.55), tipRect, tRad, tRad);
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
            var totFt = RenderKit.Text(MonitorSnapshot.FormatBytes(curDown + curUp), 9.2, pal.TextTertiary, true, ppd);
            dc.DrawText(totFt, new Point(card.Right - padX - totFt.WidthIncludingTrailingWhitespace, cy - totFt.Height / 2));
        }
        y += 17;

        // 2. 大字累计上下行读数
        double bl = Math.Round(y + 16);
        Color dnCol = DownTint(pal);
        Color upCol = UpTint(pal);
        var dArrow = RenderKit.Text("↓", 13, dnCol, true, ppd);
        var dVal = RenderKit.Text(MonitorSnapshot.FormatBytes(curDown), 15.5, pal.Text, true, ppd);
        RenderKit.Baseline(dc, dArrow, x0, bl);
        RenderKit.Baseline(dc, dVal, x0 + dArrow.WidthIncludingTrailingWhitespace + 2, bl);

        double upStart = Math.Max(x0 + iw * 0.48, x0 + dArrow.WidthIncludingTrailingWhitespace + dVal.WidthIncludingTrailingWhitespace + 14);
        if (upStart + 44 < card.Right - padX)
        {
            var uArrow = RenderKit.Text("↑", 13, upCol, true, ppd);
            var uVal = RenderKit.Trimmed(MonitorSnapshot.FormatBytes(curUp), 15.5, pal.Text,
                Math.Max(30, card.Right - padX - upStart - uArrow.WidthIncludingTrailingWhitespace - 2), true, ppd);
            RenderKit.Baseline(dc, uArrow, upStart, bl);
            RenderKit.Baseline(dc, uVal, upStart + uArrow.WidthIncludingTrailingWhitespace + 2, bl);
        }
        y += 22;

        // 3. 副行：本次会话 + 今日峰值（两段分排，互不重叠）
        double rightEdge = card.Right - padX;
        var peakLbl = RenderKit.Text("今日峰值", 8.6, pal.TextTertiary, false, ppd);
        var peakVal = RenderKit.Text($"↓{MonitorSnapshot.FormatSpeedFixed(ts.PeakDownSpeed).Trim()} ↑{MonitorSnapshot.FormatSpeedFixed(ts.PeakUpSpeed).Trim()}", 8.6, pal.TextDim, false, ppd);
        double peakTotalW = peakLbl.WidthIncludingTrailingWhitespace + 3 + peakVal.WidthIncludingTrailingWhitespace;
        double peakX = rightEdge - peakTotalW;

        var sessLbl = RenderKit.Text("本次会话", 8.6, pal.TextTertiary, false, ppd);
        dc.DrawText(sessLbl, new Point(x0, y));
        double sessValX = x0 + sessLbl.WidthIncludingTrailingWhitespace + 3;
        double sessValMaxW = Math.Max(30, peakX - sessValX - 8);
        var sessVal = RenderKit.Trimmed($"↓{MonitorSnapshot.FormatBytes(sessDown)} ↑{MonitorSnapshot.FormatBytes(sessUp)}", 8.6, pal.TextDim, sessValMaxW, false, ppd);
        dc.DrawText(sessVal, new Point(sessValX, y));

        if (peakX >= sessValX + 34)
        {
            dc.DrawText(peakLbl, new Point(peakX, y));
            dc.DrawText(peakVal, new Point(peakX + peakLbl.WidthIncludingTrailingWhitespace + 3, y));
        }
        y += 15;

        dc.DrawLine(RenderKit.PenOf(pal.Track, 0.8, 0.5), new Point(x0, y), new Point(rightEdge, y));
        y += 5;

        // 4. 趋势图区：今日 = 实时双面积曲线 + 上下行占比条；7日/30日 = 双色日柱状图
        double chartH = Math.Max(28, card.Bottom - y - 7);
        var chartRect = RenderKit.SafeRect(x0, y, iw, chartH);
        _dayBarHitRects.Clear();

        if (_trafficRange == 0)
        {
            double ratioH = 14;
            double sparkH = Math.Max(18, chartRect.Height - ratioH - 6);
            double halfW = (chartRect.Width - 10) / 2;

            var downArea = RenderKit.SafeRect(chartRect.X, chartRect.Y + 1, halfW, sparkH);
            var downSparkRect = RenderKit.SafeRect(downArea.X + 2, downArea.Y + 14, Math.Max(4, downArea.Width - 4), Math.Max(6, downArea.Height - 16));
            if (!ReferenceEquals(s, _detailDownSparkSnap) || downSparkRect != _detailDownSparkRect)
            {
                _detailDownSparkSnap = s;
                _detailDownSparkRect = downSparkRect;
                _detailDownSparkGeos = RenderKit.BuildSparkGeometries(downSparkRect, DownHistory, 36);
            }
            dc.DrawRoundedRectangle(RenderKit.Faint(pal.Surface, pal.IsDark ? 0.36 : 0.55), null, downArea, pal.SquareCorners ? 2 : 5, pal.SquareCorners ? 2 : 5);
            RenderKit.DrawSparkCached(dc, _detailDownSparkGeos, dnCol);
            var dnTag = RenderKit.Text($"↓ {MonitorSnapshot.FormatSpeed(s?.DownloadSpeed ?? 0)}", 8.5, dnCol, true, ppd);
            dc.DrawText(dnTag, new Point(downArea.X + 4, downArea.Y + 2));

            double rightSparkX = chartRect.X + halfW + 10;
            var upArea = RenderKit.SafeRect(rightSparkX, chartRect.Y + 1, Math.Max(20, chartRect.Right - rightSparkX), sparkH);
            var upSparkRect = RenderKit.SafeRect(upArea.X + 2, upArea.Y + 14, Math.Max(4, upArea.Width - 4), Math.Max(6, upArea.Height - 16));
            if (!ReferenceEquals(s, _detailUpSparkSnap) || upSparkRect != _detailUpSparkRect)
            {
                _detailUpSparkSnap = s;
                _detailUpSparkRect = upSparkRect;
                _detailUpSparkGeos = RenderKit.BuildSparkGeometries(upSparkRect, UpHistory, 36);
            }
            dc.DrawRoundedRectangle(RenderKit.Faint(pal.Surface, pal.IsDark ? 0.36 : 0.55), null, upArea, pal.SquareCorners ? 2 : 5, pal.SquareCorners ? 2 : 5);
            RenderKit.DrawSparkCached(dc, _detailUpSparkGeos, upCol);
            var upTag = RenderKit.Text($"↑ {MonitorSnapshot.FormatSpeed(s?.UploadSpeed ?? 0)}", 8.5, upCol, true, ppd);
            dc.DrawText(upTag, new Point(upArea.X + 4, upArea.Y + 2));

            // 上下行占比条
            double barRowY = chartRect.Bottom - ratioH + 2;
            long sumToday = Math.Max(0L, curDown) + Math.Max(0L, curUp);
            double downFrac = sumToday > 0 ? Math.Clamp(curDown / (double)Math.Max(1L, sumToday), 0, 1) : 0;
            int dnPct = sumToday > 0 ? (int)Math.Round(downFrac * 100) : 0;
            int upPct = sumToday > 0 ? 100 - dnPct : 0;

            var dPctFt = RenderKit.Text($"↓{dnPct}%", 8.5, dnCol, true, ppd);
            var uPctFt = RenderKit.Text($"↑{upPct}%", 8.5, upCol, true, ppd);
            dc.DrawText(dPctFt, new Point(chartRect.X, barRowY));
            dc.DrawText(uPctFt, new Point(chartRect.Right - uPctFt.WidthIncludingTrailingWhitespace, barRowY));

            double barX = chartRect.X + dPctFt.WidthIncludingTrailingWhitespace + 6;
            double barW = Math.Max(20, chartRect.Right - uPctFt.WidthIncludingTrailingWhitespace - 6 - barX);
            double barY = barRowY + 4;
            double barRad = pal.SquareCorners ? 1.5 : 2.5;
            dc.DrawRoundedRectangle(RenderKit.Faint(pal.Track, 0.78), null, RenderKit.SafeRect(barX, barY, barW, 5), barRad, barRad);
            if (sumToday > 0)
            {
                double dw = barW * downFrac;
                double uw = barW - dw;
                if (dw >= 2)
                    dc.DrawRoundedRectangle(RenderKit.BrushOf(dnCol), null, RenderKit.SafeRect(barX, barY, dw, 5), barRad, barRad);
                if (uw >= 2)
                    dc.DrawRoundedRectangle(RenderKit.BrushOf(upCol), null, RenderKit.SafeRect(barX + dw + (dw >= 2 ? 1 : 0), barY, Math.Max(2, uw - (dw >= 2 ? 1 : 0)), 5), barRad, barRad);
            }
        }
        else if (dailyWindow is { Length: > 0 })
        {
            double axisH = 13;
            double plotH = Math.Max(18, chartRect.Height - axisH);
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
                var hitRect = RenderKit.SafeRect(slotX, chartRect.Y, slotW, chartRect.Height);
                _dayBarHitRects.Add(hitRect);

                bool hovered = i == _hoverDayIdx;
                if (hovered)
                {
                    dc.DrawRoundedRectangle(RenderKit.Faint(pal.Accent, pal.IsDark ? 0.14 : 0.10), null,
                        RenderKit.SafeRect(slotX + 0.5, chartRect.Y, Math.Max(2, slotW - 1), plotH + 1),
                        pal.SquareCorners ? 1.5 : 4, pal.SquareCorners ? 1.5 : 4);
                }

                double bx = slotX + (slotW - barW) / 2;
                long dn = Math.Max(0L, dp.DownBytes);
                long up = Math.Max(0L, dp.UpBytes);
                long tot = dn + up;

                if (tot <= 0)
                {
                    dc.DrawRoundedRectangle(RenderKit.Faint(pal.Track, hovered ? 0.95 : 0.62), null,
                        RenderKit.SafeRect(bx, plotBottom - 2, barW, 2), 1, 1);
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
                        dc.DrawRoundedRectangle(hovered ? RenderKit.BrushOf(dnCol) : RenderKit.Faint(dnCol, 0.88), null,
                            RenderKit.SafeRect(bx, curBottom - dH, barW, dH), barRad, barRad);
                        curBottom -= dH + (uH >= 1 ? 0.8 : 0);
                    }
                    if (uH >= 1)
                    {
                        dc.DrawRoundedRectangle(hovered ? RenderKit.BrushOf(upCol) : RenderKit.Faint(upCol, 0.88), null,
                            RenderKit.SafeRect(bx, Math.Max(chartRect.Y, curBottom - uH), barW, uH), barRad, barRad);
                    }
                }

                // 横轴日期刻度：7日全标，30日标首/中/尾防重叠
                bool showTick = n <= 7 || i == 0 || i == n / 2 || i == n - 1;
                if (showTick)
                {
                    string dateStr = dp.Date ?? "";
                    string lbl = dateStr.Length >= 10 ? dateStr[5..10] : dateStr;
                    var tickFt = RenderKit.Text(lbl, 7.8, hovered ? pal.Text : pal.TextTertiary, hovered, ppd);
                    double tx = slotX + (slotW - tickFt.WidthIncludingTrailingWhitespace) / 2;
                    tx = Math.Clamp(tx, chartRect.X, Math.Max(chartRect.X, chartRect.Right - tickFt.WidthIncludingTrailingWhitespace));
                    dc.DrawText(tickFt, new Point(tx, plotBottom + 2));
                }
            }
        }
    }

    private void DrawTrafficAdaptersCard(DrawingContext dc, Palette pal, TrafficStatsSnapshot ts, Rect card, double ppd)
    {
        const double padX = 11;
        double x0 = card.X + padX;
        double iw = Math.Max(60, card.Width - padX * 2);
        double y = card.Y + 7;

        double cy = y + 7;
        dc.DrawRoundedRectangle(RenderKit.BrushOf(DiskTint(pal)), null, RenderKit.SafeRect(x0, cy - 5, 3, 10), 1.5, 1.5);
        var titleFt = RenderKit.Text("网卡分项", 10, pal.Text, true, ppd);
        dc.DrawText(titleFt, new Point(x0 + 7, cy - titleFt.Height / 2));

        string rangeTag = _trafficRange switch { 0 => "今日", 1 => "7日", _ => "30日" };
        var tagFt = RenderKit.Text(rangeTag, 8.8, pal.TextTertiary, false, ppd);
        dc.DrawText(tagFt, new Point(card.Right - padX - tagFt.WidthIncludingTrailingWhitespace, cy - tagFt.Height / 2));
        y += 17;

        dc.DrawLine(RenderKit.PenOf(pal.Track, 0.8, 0.5), new Point(x0, y), new Point(card.Right - padX, y));
        y += 5;

        var adapters = SortAdaptersByPeriod(ts.Adapters, _trafficRange);
        if (adapters.Length == 0)
        {
            var emptyFt = RenderKit.Text("暂无网卡流量记录", 9.8, pal.TextTertiary, false, ppd);
            dc.DrawText(emptyFt, new Point(x0, y + 6));
            return;
        }

        double availH = Math.Max(24, card.Bottom - y - 5);
        int maxShow = availH >= 74 ? 3 : 2;
        int count = Math.Min(maxShow, adapters.Length);
        double rowStep = Math.Min(28, availH / Math.Max(1, count));

        long totalPeriod = 0;
        for (int i = 0; i < adapters.Length; i++)
        {
            var (adDn, adUp) = AdapterPeriodBytes(adapters[i], _trafficRange);
            totalPeriod += Math.Max(0L, adDn) + Math.Max(0L, adUp);
        }
        double denom = Math.Max(1.0, totalPeriod);
        double miniRad = pal.SquareCorners ? 2.5 : 4.5;

        for (int i = 0; i < count; i++)
        {
            var a = adapters[i];
            var (adDn, adUp) = AdapterPeriodBytes(a, _trafficRange);
            double rcy = y + 7;

            string kindLabel = a.Kind == "wifi" ? "无线网络" : a.Kind == "ethernet" ? "有线网络" : "网络";
            Color kindCol = a.Kind == "wifi" ? CpuTint(pal) : a.Kind == "ethernet" ? DownTint(pal) : pal.TextDim;
            double pw = DrawMiniPill(dc, x0, rcy, kindLabel, kindCol, ppd, bgOpacity: 0.16, fontSize: 8.2, strong: true, cornerRad: miniRad);

            var dnFt = RenderKit.Text($"↓{MonitorSnapshot.FormatBytes(adDn)}", 8.8, DownTint(pal), true, ppd);
            var upFt = RenderKit.Text($"↑{MonitorSnapshot.FormatBytes(adUp)}", 8.8, UpTint(pal), false, ppd);
            double rightW = dnFt.WidthIncludingTrailingWhitespace + 5 + upFt.WidthIncludingTrailingWhitespace;
            double valX = card.Right - padX - rightW;
            dc.DrawText(dnFt, new Point(valX, rcy - dnFt.Height / 2));
            dc.DrawText(upFt, new Point(valX + dnFt.WidthIncludingTrailingWhitespace + 5, rcy - upFt.Height / 2));

            double nameX = x0 + pw + 5;
            double nameMaxW = Math.Max(24, valX - nameX - 5);
            var nameFt = RenderKit.Trimmed(a.Name ?? "", 9.5, a.IsUp ? pal.Text : pal.TextDim, nameMaxW, false, ppd);
            dc.DrawText(nameFt, new Point(nameX, rcy - nameFt.Height / 2));

            double frac = totalPeriod > 0 ? Math.Clamp((Math.Max(0L, adDn) + Math.Max(0L, adUp)) / denom, 0, 1) : 0;
            GradientBar(dc, RenderKit.SafeRect(x0, y + 17, iw, 3.5), frac, DownTint(pal), kindCol, pal);
            y += rowStep;
        }
    }

    private void DrawTrafficAppsCard(DrawingContext dc, Palette pal, MonitorSnapshot? s, TrafficStatsSnapshot ts, Rect card, Color activeTxt, double ppd)
    {
        _appCardRect = card;
        const double padX = 10;
        double x0 = card.X + padX;
        double iw = Math.Max(80, card.Width - padX * 2);
        double y = card.Y + 8;

        // 1. 卡片标题 + 实时|累计 分段开关
        double headCy = y + 10;
        dc.DrawRoundedRectangle(RenderKit.BrushOf(DownTint(pal)), null,
            RenderKit.SafeRect(x0, headCy - 5.5, 3, 11), 1.5, 1.5);

        var liveT = RenderKit.Text("实时", 8.8, !_appSortCumulative ? activeTxt : pal.TextDim, true, ppd);
        var cumT = RenderKit.Text("累计", 8.8, _appSortCumulative ? activeTxt : pal.TextDim, true, ppd);
        const double segH = 20;
        double segW = Math.Clamp(Math.Ceiling(Math.Max(liveT.WidthIncludingTrailingWhitespace, cumT.WidthIncludingTrailingWhitespace) * 2 + 16), 72, Math.Max(72, iw - 56));
        double segRad = pal.SquareCorners ? 3 : 10;
        double segInnerRad = pal.SquareCorners ? 2 : 8.5;
        _appSortToggleRect = RenderKit.SafeRect(card.Right - padX - segW, y, segW, segH);
        dc.DrawRoundedRectangle(
            RenderKit.Faint(pal.Track, _hoverDetailBtn == "appsort" ? 1.0 : 0.85), null, _appSortToggleRect, segRad, segRad);
        double halfW = segW / 2;
        var selRect = RenderKit.SafeRect(_appSortToggleRect.X + (_appSortCumulative ? halfW : 1.5), y + 1.5, halfW - 1.5, segH - 3);
        dc.DrawRoundedRectangle(RenderKit.BrushOf(pal.Accent), null, selRect, segInnerRad, segInnerRad);
        dc.DrawText(liveT, new Point(_appSortToggleRect.X + halfW / 2 - liveT.WidthIncludingTrailingWhitespace / 2, y + (segH - liveT.Height) / 2 - 0.3));
        dc.DrawText(cumT, new Point(_appSortToggleRect.X + halfW + halfW / 2 - cumT.WidthIncludingTrailingWhitespace / 2, y + (segH - cumT.Height) / 2 - 0.3));

        double titleMaxW = Math.Max(40, _appSortToggleRect.X - (x0 + 7) - 5);
        var titleFt = RenderKit.Trimmed("应用流量榜", 10.5, pal.Text, titleMaxW, true, ppd);
        dc.DrawText(titleFt, new Point(x0 + 7, headCy - titleFt.Height / 2));
        y += segH + 5;

        if (ts.AppTrafficNeedsAdmin)
        {
            DrawMiniPill(dc, x0, y + 7, "需提权统计流量", pal.Warning, ppd, bgOpacity: 0.16, fontSize: 8.6, strong: true,
                cornerRad: pal.SquareCorners ? 2.5 : 4.5);
            y += 18;
        }

        dc.DrawLine(RenderKit.PenOf(pal.Track, 0.8, 0.55), new Point(x0, y), new Point(card.Right - padX, y));
        y += 6;

        _appRowRects.Clear();
        if (s is null || !ts.AppTrafficReady)
        {
            var waitFt = RenderKit.Text("采样中…", 10, pal.TextTertiary, false, ppd);
            dc.DrawText(waitFt, new Point(x0, y + 8));
            return;
        }

        string sortKey = ts.AppTrafficNeedsAdmin ? "conn" : (_appSortCumulative ? "cum" : "live");
        var incoming = SortAppTraffic(ts.TopApps, ts.AppTrafficNeedsAdmin, _appSortCumulative);
        var apps = _appFreezer.Apply(incoming, frozen: _hoverAppCard || _hoverAppIdx >= 0, sortKey: sortKey);

        if (apps.Length == 0)
        {
            var emptyFt = RenderKit.Text("暂无活跃网络应用", 10, pal.TextTertiary, false, ppd);
            dc.DrawText(emptyFt, new Point(x0, y + 8));
            return;
        }

        double availH = Math.Max(28, card.Bottom - y - 6);
        int maxShow = Math.Clamp((int)Math.Floor(availH / 28.0), 3, 9);
        int count = Math.Min(maxShow, apps.Length);
        double rowStep = Math.Min(33, availH / Math.Max(1, count));

        double maxMetric = 1;
        for (int i = 0; i < count; i++)
        {
            double m = ts.AppTrafficNeedsAdmin
                ? apps[i].ActiveConnections
                : (_appSortCumulative ? (apps[i].SessionDown + apps[i].SessionUp) : (apps[i].DownSpeed + apps[i].UpSpeed));
            if (m > maxMetric) maxMetric = m;
        }

        double rowRad = pal.SquareCorners ? 3 : 6;
        for (int i = 0; i < count; i++)
        {
            var app = apps[i];
            var rowRect = RenderKit.SafeRect(x0 - 4, y, iw + 8, Math.Max(22, rowStep - 2));
            _appRowRects.Add(rowRect);
            if (i == _hoverAppIdx)
                dc.DrawRoundedRectangle(RenderKit.Faint(pal.Text, pal.IsDark ? 0.06 : 0.05), null, rowRect, rowRad, rowRad);

            double iconY = y + 3;
            var icon = RenderKit.AppIcon(app.ExePath);
            if (icon is not null)
            {
                dc.DrawImage(icon, RenderKit.SafeRect(x0, iconY, 14, 14));
            }
            else
            {
                Color badgeCol = ts.AppTrafficNeedsAdmin ? pal.Warning : (_appSortCumulative ? CpuTint(pal) : DownTint(pal));
                dc.DrawRoundedRectangle(RenderKit.Faint(badgeCol, 0.22), null,
                    RenderKit.SafeRect(x0, iconY, 14, 14), pal.SquareCorners ? 2 : 4, pal.SquareCorners ? 2 : 4);
                string appName = app.Name ?? "";
                var ini = RenderKit.Text(appName.Length > 0 ? appName[..1].ToUpperInvariant() : "?", 8.5, badgeCol, true, ppd);
                dc.DrawText(ini, new Point(x0 + 7 - ini.WidthIncludingTrailingWhitespace / 2, iconY + 7 - ini.Height / 2));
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
            else if (_appSortCumulative)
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
                rightCol = spd >= 1 ? DownTint(pal) : pal.TextTertiary;
                downPart = Math.Max(0, app.DownSpeed);
                upPart = Math.Max(0, app.UpSpeed);
            }

            var valFt = RenderKit.Text(rightText, 9.8, rightCol, true, ppd);
            double valX = card.Right - padX - valFt.WidthIncludingTrailingWhitespace;
            dc.DrawText(valFt, new Point(valX, iconY + (14 - valFt.Height) / 2));

            double nameMaxW = Math.Max(26, valX - (x0 + 19) - 5);
            var nameFt = RenderKit.Trimmed(app.Name ?? "", 10, pal.Text, nameMaxW, false, ppd);
            dc.DrawText(nameFt, new Point(x0 + 19, iconY + (14 - nameFt.Height) / 2));

            // 迷你占比条（双色区分下行/上行，连接回退模式用 Warning 色）
            double barY = iconY + 16.5;
            double barW = Math.Max(24, card.Right - padX - (x0 + 19));
            double barRad = pal.SquareCorners ? 1 : 1.2;
            dc.DrawRoundedRectangle(RenderKit.Faint(pal.Track, 0.6), null,
                RenderKit.SafeRect(x0 + 19, barY, barW, 2.4), barRad, barRad);
            double totMetric = downPart + upPart;
            if (totMetric > 0)
            {
                double totalFill = Math.Clamp(totMetric / Math.Max(1.0, maxMetric), 0.04, 1.0) * barW;
                if (ts.AppTrafficNeedsAdmin)
                {
                    dc.DrawRoundedRectangle(RenderKit.Faint(pal.Warning, 0.88), null,
                        RenderKit.SafeRect(x0 + 19, barY, Math.Max(3, totalFill), 2.4), barRad, barRad);
                }
                else
                {
                    double dFill = totalFill * (downPart / Math.Max(1e-6, totMetric));
                    double uFill = totalFill - dFill;
                    if (dFill >= 1.5)
                        dc.DrawRoundedRectangle(RenderKit.Faint(DownTint(pal), 0.88), null,
                            RenderKit.SafeRect(x0 + 19, barY, dFill, 2.4), barRad, barRad);
                    if (uFill >= 1.5)
                        dc.DrawRoundedRectangle(RenderKit.Faint(UpTint(pal), 0.88), null,
                            RenderKit.SafeRect(x0 + 19 + dFill, barY, uFill, 2.4), barRad, barRad);
                }
            }
            y += rowStep;
        }
    }

    private static Rect DrawDetailPillButton(DrawingContext dc, Palette pal, string label, double x, double y, double w, double h,
        bool active, bool hover, Color accent, double rad, double ppd)
    {
        var rect = RenderKit.SafeRect(x, y, w, h);
        var bg = active
            ? RenderKit.Faint(accent, pal.IsDark ? 0.28 : 0.18)
            : (hover ? RenderKit.Faint(pal.Text, pal.IsDark ? 0.12 : 0.08) : RenderKit.Faint(pal.SurfaceAlt, 0.90));
        var border = active
            ? RenderKit.PenOf(accent, 0.95, 0.78)
            : (hover ? RenderKit.PenOf(accent, 0.85, 0.55) : RenderKit.PenOf(pal.Track, 0.8, 0.6));
        dc.DrawRoundedRectangle(bg, border, rect, rad, rad);
        var ft = RenderKit.Text(label, 9.5, active || hover ? pal.Text : pal.TextDim, active || hover, ppd);
        dc.DrawText(ft, new Point(rect.X + (rect.Width - ft.WidthIncludingTrailingWhitespace) / 2,
            rect.Y + (rect.Height - ft.Height) / 2 - 0.2));
        return rect;
    }

    private static (long Down, long Up) AdapterPeriodBytes(AdapterTrafficStat a, int range)
        => TrafficQueryHelpers.AdapterPeriodBytes(a, range);

    private static AdapterTrafficStat[] SortAdaptersByPeriod(AdapterTrafficStat[]? raw, int range)
        => TrafficQueryHelpers.SortAdaptersByPeriod(raw, range);

    private static DailyTrafficPoint[] SelectDailyWindow(DailyTrafficPoint[]? history, int days)
        => TrafficQueryHelpers.SelectDailyWindow(history, days);

    private static AppTrafficStat[] SortAppTraffic(AppTrafficStat[]? raw, bool needsAdmin, bool cumulative)
        => TrafficQueryHelpers.SortAppTraffic(raw, needsAdmin, cumulative);

    private static void DrawTrafficLine(DrawingContext dc, Palette pal, string label, double downBytes, double upBytes,
        double x, double y, double w, bool strong, double ppd)
    {
        var lbl = RenderKit.Text(label, 9, strong ? pal.TextDim : pal.TextTertiary, strong, ppd);
        dc.DrawText(lbl, new Point(x, y));

        double colX = x + lbl.WidthIncludingTrailingWhitespace + 6;
        double remain = Math.Max(30, w - (colX - x));
        double half = remain / 2;

        var dTxt = RenderKit.Trimmed($"↓{MonitorSnapshot.FormatBytes(downBytes)}", 9,
            strong ? DownTint(pal) : pal.TextTertiary, half - 2, strong, ppd);
        dc.DrawText(dTxt, new Point(colX, y));

        var uTxt = RenderKit.Trimmed($"↑{MonitorSnapshot.FormatBytes(upBytes)}", 9,
            strong ? UpTint(pal) : pal.TextTertiary, half, strong, ppd);
        dc.DrawText(uTxt, new Point(colX + half, y));
    }
}
