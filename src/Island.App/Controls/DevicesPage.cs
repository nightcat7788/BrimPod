using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Island.App.Services;
using Island.App.Themes;
using Island.Core.Monitoring;

namespace Island.App.Controls;

/// <summary>
/// 设备电量页（Bento 卡片式电量面板）：
/// 顶部状态汇总栏 + 每设备独立圆角卡片（柔和主色底晕 + 大电量环 + 矢量设备剪影
/// + 零分配冻结闪电角标 + 大号百分比 + 状态胶囊 + 悬停高亮）。
/// </summary>
public sealed class DevicesPage : DpiAwareElement
{
    public Palette? Palette { get; set; }

    /// <summary>外设低电提醒与高亮阈值（百分比，默认 20%，范围 5..50%）。</summary>
    public int LowBatteryThreshold { get; set; } = 20;

    /// <summary>可选外部预览/测试注入设备列表；为空时读取实时 DeviceService.Snapshot。</summary>
    internal IReadOnlyList<DeviceInfo>? OverrideDevices { get; set; }

    private readonly List<Rect> _cardRects = new();
    private int _hoverIdx = -1;

    private static readonly StreamGeometry CachedBolt = BuildBoltGeometry();
    private static readonly StreamGeometry CachedHeadsetArc = BuildHeadsetArcGeometry();
    private readonly Dictionary<string, (int Percent, bool Charging, long Tick, string Text)> _historyTextCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static StreamGeometry BuildBoltGeometry()
    {
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(new Point(0.8, -4.6), true, true);
            c.LineTo(new Point(-3.2, 0.5), false, false);
            c.LineTo(new Point(-0.2, 0.5), false, false);
            c.LineTo(new Point(-1.0, 4.6), false, false);
            c.LineTo(new Point(3.2, -0.5), false, false);
            c.LineTo(new Point(0.2, -0.5), false, false);
        }
        g.Freeze();
        return g;
    }

    private static StreamGeometry BuildHeadsetArcGeometry()
    {
        var arc = new StreamGeometry();
        using (var ctx = arc.Open())
        {
            ctx.BeginFigure(new Point(-10, 1), false, false);
            ctx.ArcTo(new Point(10, 1), new Size(10, 10.5), 0, false, SweepDirection.Clockwise, true, false);
        }
        arc.Freeze();
        return arc;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var p = e.GetPosition(this);
        int hit = -1;
        for (int i = 0; i < _cardRects.Count; i++)
            if (_cardRects[i].Contains(p)) { hit = i; break; }
        if (hit != _hoverIdx)
        {
            _hoverIdx = hit;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoverIdx != -1)
        {
            _hoverIdx = -1;
            InvalidateVisual();
        }
    }

    private static Color LevelColor(DeviceInfo d, Palette pal, int lowThreshold)
    {
        if (d.Charging || d.PluggedIn)
            return pal.IsDark ? Color.FromRgb(0x34, 0xD3, 0x99) : Color.FromRgb(0x16, 0xA3, 0x4A);
        int low = d.Kind == "battery" ? 20 : Math.Clamp(lowThreshold, 5, 50);
        int warn = Math.Min(60, low + 15);
        if (d.Percent >= 0 && d.Percent <= low)
            return pal.IsDark ? Color.FromRgb(0xF8, 0x71, 0x71) : Color.FromRgb(0xDC, 0x26, 0x26);
        if (d.Percent >= 0 && d.Percent <= warn)
            return pal.IsDark ? Color.FromRgb(0xFB, 0xBF, 0x24) : Color.FromRgb(0xD9, 0x77, 0x06);
        return d.Kind == "battery"
            ? (pal.IsDark ? Color.FromRgb(0x38, 0xBD, 0xF8) : Color.FromRgb(0x02, 0x84, 0xC7))
            : pal.Accent;
    }

    private static string StatusText(DeviceInfo d, int lowThreshold)
    {
        bool isMultiPart = !string.IsNullOrWhiteSpace(d.Subtitle) && d.Subtitle!.Contains('·');
        if (isMultiPart) return d.Subtitle!;
        if (d.Charging)
        {
            string chgLabel = !string.IsNullOrWhiteSpace(d.Subtitle)
                ? I18n.TryUi(d.Subtitle!)
                : I18n.T("充电中");
            return chgLabel.Contains('⚡') ? chgLabel : $"⚡ {chgLabel}";
        }
        int low = d.Kind == "battery" ? 20 : Math.Clamp(lowThreshold, 5, 50);
        int warn = Math.Min(60, low + 15);
        if (d.Percent >= 0 && d.Percent <= low) return "电量低";
        if (d.Percent >= 0 && d.Percent <= warn) return "电量偏低";
        if (!string.IsNullOrWhiteSpace(d.Subtitle)) return d.Subtitle!;
        return KindLabel(d.Kind);
    }

    private static string KindLabel(string kind) => kind switch
    {
        "mouse" => "无线鼠标",
        "keyboard" => "无线键盘",
        "headset" => "无线耳机",
        "earbuds" => "真无线耳机",
        "gamepad" => "无线控制器",
        "battery" => "本机电池",
        _ => kind,
    };

    private string HistoryText(DeviceInfo d)
    {
        long nowTick = Environment.TickCount64;
        bool chg = d.Charging || d.PluggedIn;
        if (_historyTextCache.TryGetValue(d.HistoryKey, out var hit)
            && hit.Percent == d.Percent && hit.Charging == chg && nowTick - hit.Tick < 10_000)
        {
            return hit.Text;
        }
        var h = BatteryHistoryService.Summarize(d.HistoryKey, TimeSpan.FromHours(24));
        string text = h.Count == 0 ? ""
            : h.Count == 1 ? $"24h 记录 {h.LastPercent}%"
            : $"24h {h.FirstPercent}→{h.LastPercent}% · 低 {h.LowestPercent}%";
        if (_historyTextCache.Count > 32) _historyTextCache.Clear();
        _historyTextCache[d.HistoryKey] = (d.Percent, chg, nowTick, text);
        return text;
    }

    protected override void OnRender(DrawingContext dc)
    {
        var pal = Palette ?? Palette.Dark;
        double W = ActualWidth, H = ActualHeight;
        if (W < 100 || H < 80) return;
        double ppd = Ppd;

        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, W, H));
        _cardRects.Clear();

        var devices = OverrideDevices ?? DeviceService.Snapshot;
        if (devices.Count == 0)
        {
            var emptyBox = RenderKit.SafeRect(Math.Max(16, (W - 360) / 2), Math.Max(16, (H - 128) / 2), Math.Min(360, W - 32), 128);
            dc.DrawRoundedRectangle(RenderKit.Faint(pal.SurfaceAlt, pal.IsDark ? 0.65 : 0.85),
                RenderKit.PenOf(pal.Track, 0.85, 0.6), emptyBox, 14, 14);
            Point ic = new(emptyBox.X + emptyBox.Width / 2, emptyBox.Y + 38);
            dc.DrawEllipse(RenderKit.Faint(pal.Accent, 0.14), RenderKit.PenOf(pal.Accent, 0.9, 0.35), ic, 18, 18);
            DrawDeviceSilhouette(dc, "headset", "", ic, pal.Accent, pal.Surface);

            var t1 = RenderKit.Text("未检测到带电量汇报的外设或电池", 12.5, pal.Text, true, ppd);
            dc.DrawText(t1, new Point(emptyBox.X + (emptyBox.Width - t1.Width) / 2, emptyBox.Y + 68));
            var t2 = RenderKit.Trimmed("支持蓝牙耳机 / 手柄、2.4G HID 无线键鼠及本机电池", 10.5, pal.TextDim, emptyBox.Width - 28, false, ppd);
            dc.DrawText(t2, new Point(emptyBox.X + (emptyBox.Width - t2.Width) / 2, emptyBox.Y + 90));
            return;
        }

        int n = Math.Min(devices.Count, 5);
        int chargingCnt = 0;
        int minPct = 101;
        for (int i = 0; i < devices.Count; i++)
        {
            if (devices[i].Charging || devices[i].PluggedIn) chargingCnt++;
            if (devices[i].Percent >= 0 && devices[i].Percent < minPct) minPct = devices[i].Percent;
        }

        // 顶部状态汇总条
        const double headerH = 26;
        string summary = minPct <= 100
            ? $"已连接 {devices.Count} 台设备 · 最低电量 {minPct}%{(chargingCnt > 0 ? $" · {chargingCnt} 台充电中" : "")}"
            : $"已连接 {devices.Count} 台设备{(chargingCnt > 0 ? $" · {chargingCnt} 台充电中" : "")}";
        var sumFt = RenderKit.Trimmed(summary, 10.5, pal.TextDim, W - 24, false, ppd);
        var sumPill = RenderKit.SafeRect(2, 2, Math.Min(W - 4, sumFt.WidthIncludingTrailingWhitespace + 26), 22);
        dc.DrawRoundedRectangle(RenderKit.Faint(pal.SurfaceAlt, pal.IsDark ? 0.72 : 0.88),
            RenderKit.PenOf(pal.Track, 0.8, 0.55), sumPill, 11, 11);
        int lowThreshold = Math.Clamp(LowBatteryThreshold, 5, 50);
        Color dotC = minPct <= lowThreshold ? (pal.IsDark ? Color.FromRgb(0xF8, 0x71, 0x71) : Color.FromRgb(0xDC, 0x26, 0x26))
            : (chargingCnt > 0 ? Color.FromRgb(0x34, 0xD3, 0x99) : pal.Accent);
        dc.DrawEllipse(RenderKit.BrushOf(dotC), null, new Point(sumPill.X + 11, sumPill.Y + 11), 3.0, 3.0);
        dc.DrawText(sumFt, new Point(sumPill.X + 19, sumPill.Y + (22 - sumFt.Height) / 2));

        // Bento 设备卡片网格（垂直居中、紧凑留白）
        const double gap = 10;
        double availH = Math.Max(160, H - headerH - 12);
        double cardH = Math.Clamp(availH, 186, 210);
        double topY = headerH + 6 + Math.Max(0, (availH - cardH) / 2);
        double maxCardW = n <= 2 ? 176 : (n == 3 ? 156 : 132);
        double cardW = Math.Min(maxCardW, (W - 4 - gap * (n - 1)) / Math.Max(1, n));
        double totalW = cardW * n + gap * (n - 1);
        double x0 = (W - totalW) / 2;

        for (int i = 0; i < n; i++)
        {
            var d = devices[i];
            var color = LevelColor(d, pal, lowThreshold);
            bool hover = i == _hoverIdx;
            double x = x0 + i * (cardW + gap);
            var card = RenderKit.SafeRect(x, topY, cardW, cardH);
            _cardRects.Add(card);

            // 卡片底板 + 悬停主题色描边
            dc.DrawRoundedRectangle(
                RenderKit.Faint(pal.SurfaceAlt, hover ? (pal.IsDark ? 0.92 : 0.98) : (pal.IsDark ? 0.72 : 0.88)),
                hover ? RenderKit.PenOf(color, 1.1, 0.75) : RenderKit.PenOf(pal.Track, 0.85, pal.IsDark ? 0.58 : 0.72),
                card, 13, 13);

            double cx = card.X + card.Width / 2;
            double ringR = Math.Min(30, cardW * 0.25);
            const double stroke = 5.5;
            double ringCy = card.Y + 20 + ringR;

            // 1. 柔和底晕 + 大电量环
            dc.DrawEllipse(RenderKit.Faint(color, pal.IsDark ? 0.10 : 0.08), null, new Point(cx, ringCy), ringR + 5, ringR + 5);
            double share = d.Percent >= 0 ? d.Percent / 100.0 : (d.Charging ? 1.0 : 0.05);
            RenderKit.Ring(dc, new Point(cx, ringCy), ringR * 2 + stroke, stroke, Math.Max(0.02, share), pal.Track, color);

            // 2. 环内极简矢量设备剪影
            DrawDeviceSilhouette(dc, d.Kind, d.Name, new Point(cx, ringCy), pal.Text, pal.SurfaceAlt);

            // 3. 充电/接通电源角标（零分配冻结几何）
            if (d.Charging || d.PluggedIn)
            {
                double bx = cx + ringR * 0.72, by = ringCy + ringR * 0.72;
                dc.DrawEllipse(RenderKit.BrushOf(pal.SurfaceAlt), null, new Point(bx, by), 10.5, 10.5);
                dc.DrawEllipse(RenderKit.BrushOf(Color.FromRgb(0x22, 0xC5, 0x5E)), null, new Point(bx, by), 8.5, 8.5);
                dc.PushTransform(RenderKit.TranslateOf(bx, by));
                dc.DrawGeometry(RenderKit.BrushOf(Colors.White), null, CachedBolt);
                dc.Pop();
            }

            double y = ringCy + ringR + 14;

            // 4. 大号百分比
            if (d.Percent >= 0)
            {
                var num = RenderKit.Text($"{d.Percent}", 21, color, true, ppd);
                var pct = RenderKit.Text("%", 11, color, true, ppd);
                double numW = num.WidthIncludingTrailingWhitespace + pct.WidthIncludingTrailingWhitespace + 1;
                double baseY = Math.Round(y + 20 * 0.82);
                RenderKit.Baseline(dc, num, cx - numW / 2, baseY);
                RenderKit.Baseline(dc, pct, cx - numW / 2 + num.WidthIncludingTrailingWhitespace + 1, baseY);
            }
            else
            {
                var chg = RenderKit.Text(d.Charging ? "充电中" : "--", 15, color, true, ppd);
                RenderKit.Baseline(dc, chg, cx - chg.Width / 2, Math.Round(y + 18 * 0.8));
            }
            y += 28;

            // 5. 设备名
            var name = RenderKit.Trimmed(d.Name, 11.5, pal.Text, cardW - 14, true, ppd);
            dc.DrawText(name, new Point(cx - name.Width / 2, y));

            // 6. 本地 24 小时历史摘要（首末读数 + 最低点；无历史不占布局）
            string historyText = HistoryText(d);
            double historyH = 0;
            if (historyText.Length > 0)
            {
                var historyFt = RenderKit.Trimmed(historyText, 8.5, pal.TextTertiary, cardW - 14, false, ppd);
                double historyY = y + name.Height + 3;
                dc.DrawText(historyFt, new Point(cx - historyFt.Width / 2, historyY));
                historyH = 13;
            }

            // 7. 底部状态胶囊（支持 AirPods 多部件三电量与充电态高亮）
            string stTxt = StatusText(d, lowThreshold);
            bool isMultiPart = !string.IsNullOrWhiteSpace(d.Subtitle) && d.Subtitle!.Contains('·');
            int devLow = d.Kind == "battery" ? 20 : lowThreshold;
            bool highlightStatus = d.Charging || d.PluggedIn || (d.Percent >= 0 && d.Percent <= Math.Min(60, devLow + 15));
            double stFont = isMultiPart ? 8.8 : 9.5;
            double maxPillTextW = Math.Max(24, cardW - (isMultiPart ? 14 : 22));
            var stFt = RenderKit.Trimmed(stTxt, stFont, highlightStatus ? color : pal.TextDim, maxPillTextW, highlightStatus, ppd);
            double pillW = Math.Min(cardW - 8, stFt.WidthIncludingTrailingWhitespace + 12);
            double pillH = 18;
            double pillY = Math.Min(card.Bottom - pillH - 10, y + name.Height + 6 + historyH);
            var stPill = RenderKit.SafeRect(cx - pillW / 2, pillY, pillW, pillH);
            dc.DrawRoundedRectangle(
                highlightStatus ? RenderKit.Faint(color, pal.IsDark ? 0.16 : 0.12) : RenderKit.Faint(pal.Surface, pal.IsDark ? 0.65 : 0.85),
                d.Charging ? RenderKit.PenOf(color, 0.8, 0.55) : null, stPill, 9, 9);
            dc.DrawText(stFt, new Point(cx - stFt.Width / 2, pillY + (pillH - stFt.Height) / 2));
        }
    }

    private static void DrawDeviceSilhouette(DrawingContext dc, string kind, string name, Point c, Color fg, Color cutout)
    {
        var fill = RenderKit.BrushOf(fg);
        var cut = RenderKit.BrushOf(cutout);
        var stroke = RenderKit.PenOf(fg, 2.0);
        var cutPen = RenderKit.PenOf(cutout, 1.4);

        switch (kind)
        {
            case "mouse":
                dc.DrawRoundedRectangle(fill, null, new Rect(c.X - 7.5, c.Y - 11.5, 15, 23), 7.5, 7.5);
                dc.DrawLine(cutPen, new Point(c.X - 7.5, c.Y - 2.5), new Point(c.X + 7.5, c.Y - 2.5));
                dc.DrawLine(cutPen, new Point(c.X, c.Y - 11.5), new Point(c.X, c.Y - 2.5));
                dc.DrawRoundedRectangle(cut, null, new Rect(c.X - 1.3, c.Y - 8.2, 2.6, 4.4), 1.3, 1.3);
                break;

            case "keyboard":
                dc.DrawRoundedRectangle(null, stroke, new Rect(c.X - 13, c.Y - 7.5, 26, 15), 3, 3);
                for (int col = 0; col < 5; col++)
                    dc.DrawRoundedRectangle(fill, null, new Rect(c.X - 9.5 + col * 4.2, c.Y - 4.2, 2.6, 2.4), 0.7, 0.7);
                for (int col = 0; col < 4; col++)
                    dc.DrawRoundedRectangle(fill, null, new Rect(c.X - 7.6 + col * 4.2, c.Y - 0.8, 2.6, 2.4), 0.7, 0.7);
                dc.DrawRoundedRectangle(fill, null, new Rect(c.X - 6.5, c.Y + 2.8, 13, 2.4), 1.1, 1.1);
                break;

            case "earbuds":
                dc.DrawEllipse(fill, null, new Point(c.X - 5.5, c.Y - 3.5), 4.2, 4.5);
                dc.DrawRoundedRectangle(fill, null, new Rect(c.X - 5.8, c.Y, 3.0, 9.5), 1.5, 1.5);
                dc.DrawEllipse(fill, null, new Point(c.X + 5.5, c.Y - 3.5), 4.2, 4.5);
                dc.DrawRoundedRectangle(fill, null, new Rect(c.X + 2.8, c.Y, 3.0, 9.5), 1.5, 1.5);
                break;

            case "headset":
                dc.PushTransform(RenderKit.TranslateOf(c.X, c.Y));
                dc.DrawGeometry(null, RenderKit.PenOf(fg, 2.3), CachedHeadsetArc);
                dc.Pop();
                dc.DrawRoundedRectangle(fill, null, new Rect(c.X - 12.2, c.Y - 0.5, 4.8, 9.5), 2.2, 2.2);
                dc.DrawRoundedRectangle(fill, null, new Rect(c.X + 7.4, c.Y - 0.5, 4.8, 9.5), 2.2, 2.2);
                break;

            case "gamepad":
                dc.DrawRoundedRectangle(fill, null, new Rect(c.X - 11.5, c.Y - 6.5, 23, 12.5), 6, 6);
                dc.DrawEllipse(fill, null, new Point(c.X - 8, c.Y + 4.5), 4.2, 5.2);
                dc.DrawEllipse(fill, null, new Point(c.X + 8, c.Y + 4.5), 4.2, 5.2);
                dc.DrawLine(cutPen, new Point(c.X - 7.5, c.Y - 0.5), new Point(c.X - 3.5, c.Y - 0.5));
                dc.DrawLine(cutPen, new Point(c.X - 5.5, c.Y - 2.5), new Point(c.X - 5.5, c.Y + 1.5));
                dc.DrawEllipse(cut, null, new Point(c.X + 6.5, c.Y - 2.2), 1.3, 1.3);
                dc.DrawEllipse(cut, null, new Point(c.X + 4.3, c.Y + 0.4), 1.3, 1.3);
                break;

            case "battery":
                dc.DrawRoundedRectangle(null, stroke, new Rect(c.X - 10.5, c.Y - 7.5, 21, 13), 2, 2);
                dc.DrawRoundedRectangle(fill, null, new Rect(c.X - 13.5, c.Y + 6.2, 27, 2.4), 1.2, 1.2);
                break;

            default:
                dc.DrawRoundedRectangle(null, stroke, new Rect(c.X - 8.5, c.Y - 10, 17, 20), 4, 4);
                dc.DrawEllipse(fill, null, new Point(c.X, c.Y), 3, 3);
                break;
        }
    }
}
