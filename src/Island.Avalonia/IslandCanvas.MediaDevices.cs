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
    /// <summary>媒体页按钮及进度条点击命中（上一曲 / 播放暂停 / 下一曲 / Seek 跳转）。</summary>
    public bool HandleMediaPress(Point pos)
    {
        if (!IsExpanded || Page != "media") return false;
        if (Media.DurationSeconds > 1 && _mediaSeekRect.Width > 10)
        {
            var seekHit = new Rect(_mediaSeekRect.X - 4, _mediaSeekRect.Y - 7, _mediaSeekRect.Width + 8, _mediaSeekRect.Height + 14);
            if (seekHit.Contains(pos))
            {
                double frac = Math.Clamp((pos.X - _mediaSeekRect.X) / _mediaSeekRect.Width, 0, 1);
                MediaSeekRequested?.Invoke(frac * Media.DurationSeconds);
                return true;
            }
        }
        if (_mediaPrevBtn.Contains(pos)) { TriggerMacMediaTap(0); MediaPrevClicked?.Invoke(); return true; }
        if (_mediaPlayBtn.Contains(pos)) { TriggerMacMediaTap(1); MediaPlayPauseClicked?.Invoke(); return true; }
        if (_mediaNextBtn.Contains(pos)) { TriggerMacMediaTap(2); MediaNextClicked?.Invoke(); return true; }
        return false;
    }

    private void TriggerMacMediaTap(int idx)
    {
        bool reduced = _glassReflection == LiquidGlassStyle.Off || _palette.SquareCorners;
        if (reduced || (uint)idx >= (uint)_macMediaPress.Length) return;
        _macMediaPress[idx].Touch(false);
        _macMediaPress[idx].Lift(wasQuickTap: true, reducedMotion: false);
        MarkDirty();
    }

    private global::Avalonia.Media.Imaging.Bitmap? ResolveMediaArtwork(byte[]? bytes)
    {
        if (ReferenceEquals(bytes, _mediaArtBytes)) return _mediaArtBmp;
        _mediaArtBytes = bytes;
        try { _mediaArtBmp?.Dispose(); } catch { }
        _mediaArtBmp = null;
        if (bytes is { Length: > 0 })
        {
            try
            {
                using var ms = new MemoryStream(bytes);
                _mediaArtBmp = new global::Avalonia.Media.Imaging.Bitmap(ms);
            }
            catch { _mediaArtBmp = null; }
        }
        return _mediaArtBmp;
    }

    /// <summary>展开态媒体播放页（对齐 Windows v1.3.5 Studio 卡片：黑胶/封面 + 状态微标 + 独立歌词微卡 + 全宽 24 段频谱 + 时间轴与控制圆钮）。</summary>
    private void DrawMediaPage(DrawingContext dc, Palette pal, Rect r, double y0)
    {
        _mediaPrevBtn = _mediaPlayBtn = _mediaNextBtn = _mediaSeekRect = default;
        var m = Media;
        double cardH = Math.Max(164, r.Bottom - y0 - 12);
        var cardRect = SafeRect(r.X + 14, y0 + 2, Math.Max(160, r.Width - 28), cardH);
        dc.DrawRectangle(
            RenderKit.Faint(pal.Elevated, pal.IsDark ? 0.72 : 0.88),
            RenderKit.PenOf(pal.Rim, 0.85, pal.IsDark ? 0.58 : 0.72),
            new RoundedRect(cardRect, 14));

        double coverSize = Math.Clamp(Math.Min(136, cardH - 36), 104, 136);
        double cx = cardRect.X + 16;
        double cy = cardRect.Y + (cardRect.Height - coverSize) / 2;
        var coverBox = SafeRect(cx, cy, coverSize, coverSize);
        dc.DrawRectangle(RenderKit.Faint(pal.Accent, pal.IsDark ? 0.16 : 0.12), null,
            new RoundedRect(SafeRect(cx - 3, cy - 3, coverSize + 6, coverSize + 6), 18));

        var artBmp = ResolveMediaArtwork(m.ArtworkBytes);
        if (artBmp is not null)
        {
            using (dc.PushClip(new RoundedRect(coverBox, 15)))
                dc.DrawImage(artBmp, coverBox);
            dc.DrawRectangle(null, RenderKit.PenOf(pal.Rim, 1, 0.55), new RoundedRect(coverBox, 15));
        }
        else
        {
            // 深炭黑黑胶唱片同心纹路（深浅主题均清晰高质感）
            var sleeve = pal.IsDark ? Color.FromRgb(0x16, 0x1A, 0x24) : Color.FromRgb(0x1F, 0x26, 0x35);
            dc.DrawRectangle(RenderKit.BrushOf(sleeve), RenderKit.PenOf(pal.Rim, 1, 0.45), new RoundedRect(coverBox, 15));
            var diskC = new Point(cx + coverSize / 2, cy + coverSize / 2);
            double diskR = coverSize * 0.37;
            dc.DrawEllipse(RenderKit.BrushOf(Color.FromRgb(0x0E, 0x11, 0x18)),
                RenderKit.PenOf(Color.FromArgb(60, 255, 255, 255), 1.0), diskC, diskR, diskR);
            dc.DrawEllipse(null, RenderKit.PenOf(Color.FromArgb(26, 255, 255, 255), 0.9), diskC, diskR * 0.78, diskR * 0.78);
            dc.DrawEllipse(null, RenderKit.PenOf(Color.FromArgb(20, 255, 255, 255), 0.8), diskC, diskR * 0.56, diskR * 0.56);
            dc.DrawEllipse(RenderKit.Faint(pal.Accent, 0.92), null, diskC, diskR * 0.30, diskR * 0.30);
            dc.DrawEllipse(RenderKit.BrushOf(Color.FromRgb(0x12, 0x16, 0x20)), null, diskC, 4.0, 4.0);
        }

        if (m.HasMedia)
        {
            string bLabel = m.IsPlaying ? "播放中" : "已暂停";
            var bFt = RenderKit.Text(bLabel, 8.5, Colors.White, true);
            double bw = bFt.WidthIncludingTrailingWhitespace + 16;
            var bRect = SafeRect(coverBox.Right - bw - 6, coverBox.Bottom - 22, bw, 16);
            dc.DrawRectangle(RenderKit.Faint(Colors.Black, 0.62), null, new RoundedRect(bRect, 8));
            var dotCol = m.IsPlaying ? Color.FromRgb(0x3F, 0xC1, 0x5E) : Color.FromRgb(0x94, 0xA3, 0xB8);
            dc.DrawEllipse(RenderKit.BrushOf(dotCol), null, new Point(bRect.X + 7, bRect.Y + 8), 2.4, 2.4);
            dc.DrawText(bFt, new Point(bRect.X + 12, bRect.Y + (16 - bFt.Height) / 2));
        }

        double tx = cx + coverSize + 18;
        double tw = Math.Max(100, cardRect.Right - 16 - tx);
        double ctrlY = cardRect.Bottom - 36;
        double seekY = ctrlY - 22;
        double ty = cardRect.Y + 12;

        // 来源标签胶囊
        var appTxt = string.IsNullOrEmpty(m.AppName)
            ? RenderKit.Text("系统媒体控制", 9.5, pal.Accent, true)
            : RenderKit.Trimmed(m.AppName, 9.5, pal.Accent, Math.Max(40, tw - 14), true);
        var pill = SafeRect(tx, ty, appTxt.WidthIncludingTrailingWhitespace + 14, 18);
        dc.DrawRectangle(RenderKit.Faint(pal.Accent, 0.16), RenderKit.PenOf(pal.Accent, 0.7, 0.35), new RoundedRect(pill, 9));
        dc.DrawText(appTxt, new Point(tx + 7, ty + (18 - appTxt.Height) / 2));
        ty += 22;

        string title = m.HasMedia && !string.IsNullOrEmpty(m.Title) ? m.Title : I18n.T("暂无正在播放的媒体");
        string artist = m.HasMedia && !string.IsNullOrEmpty(m.Artist)
            ? (string.IsNullOrEmpty(m.Album) ? m.Artist : $"{m.Artist} · {m.Album}")
            : I18n.T("打开 Apple Music / Spotify / 浏览器播放音频后自动同步");
        dc.DrawText(RenderKit.Trimmed(title, 16, pal.Text, tw, true), new Point(tx, ty));
        ty += 21;
        dc.DrawText(RenderKit.Trimmed(artist, 11.2, pal.TextDim, tw, false), new Point(tx, ty));
        ty += 17;

        // 独立同步歌词微卡片
        bool hasLyric = m.HasMedia && !string.IsNullOrWhiteSpace(m.LyricCurrent);
        if (hasLyric)
        {
            string second = !string.IsNullOrWhiteSpace(m.LyricTrans) ? m.LyricTrans : m.LyricNext;
            bool hasSecond = !string.IsNullOrWhiteSpace(second);
            double lH = hasSecond ? 38 : 23;
            var lRect = SafeRect(tx, ty, tw, lH);
            dc.DrawRectangle(RenderKit.Faint(pal.Surface, pal.IsDark ? 0.56 : 0.82),
                RenderKit.PenOf(pal.Rim, 0.7, 0.45), new RoundedRect(lRect, 8));
            dc.DrawRectangle(RenderKit.BrushOf(pal.Accent), null,
                new RoundedRect(SafeRect(lRect.X + 4, lRect.Y + 4, 2.5, lH - 8), 1.25));
            var l1 = RenderKit.Trimmed(m.LyricCurrent, 11, pal.Accent, tw - 18, true);
            dc.DrawText(l1, new Point(lRect.X + 12, lRect.Y + (hasSecond ? 3 : (lH - l1.Height) / 2)));
            if (hasSecond)
                dc.DrawText(RenderKit.Trimmed(second, 9.6, pal.TextTertiary, tw - 18, false), new Point(lRect.X + 12, lRect.Y + 20));
            ty += lH + 6;
        }

        // 全宽 24 段插值频谱柱（与进度条右对齐）
        double availSpecH = Math.Max(12, Math.Min(hasLyric ? 20 : 30, seekY - ty - 8));
        if (availSpecH >= 12)
        {
            const int nVis = 24;
            const double bGap = 3.0;
            double barW = Math.Max(2.5, (tw - bGap * (nVis - 1)) / nVis);
            double specY = seekY - availSpecH - 8;
            var bars = AudioBars;
            var trBrush = RenderKit.Faint(pal.Track, pal.IsDark ? 0.34 : 0.45);
            for (int i = 0; i < nVis; i++)
            {
                double raw = 0.16;
                if (m.IsPlaying && bars is { Length: > 0 })
                {
                    double pos = bars.Length > 1 ? i * (bars.Length - 1.0) / (nVis - 1.0) : 0;
                    int i0 = (int)pos;
                    int i1 = Math.Min(bars.Length - 1, i0 + 1);
                    double f = pos - i0;
                    raw = Math.Clamp(bars[i0] * (1 - f) + bars[i1] * f, 0.10, 1.0);
                }
                double bh = Math.Max(3, raw * availSpecH);
                double bx = tx + i * (barW + bGap);
                dc.DrawRectangle(trBrush, null, new RoundedRect(SafeRect(bx, specY, barW, availSpecH), barW / 2));
                dc.DrawRectangle(RenderKit.Faint(pal.Accent, m.IsPlaying ? 0.65 + 0.35 * raw : 0.38), null,
                    new RoundedRect(SafeRect(bx, specY + availSpecH - bh, barW, bh), barW / 2));
            }
        }

        // 可点击拖动播放进度条 + 液态玻璃滑块 + 时间戳
        double mediaGlassGain = LiquidGlassStyle.GainOf(_glassReflection, pal.SquareCorners);
        double frac = m.DurationSeconds > 1 ? Math.Clamp(m.PositionSeconds / m.DurationSeconds, 0, 1) : 0;
        _mediaSeekRect = SafeRect(tx, seekY, tw, 4.5);
        dc.DrawRectangle(RenderKit.BrushOf(pal.Track), null, new RoundedRect(_mediaSeekRect, 2.2));
        if (frac > 0.005)
            dc.DrawRectangle(RenderKit.BrushOf(pal.Accent), null, new RoundedRect(SafeRect(tx, seekY, Math.Max(4, tw * frac), 4.5), 2.2));
        if (m.DurationSeconds > 1 && mediaGlassGain > 0.02)
        {
            double thumbX = tx + tw * frac;
            var thumbBox = SafeRect(thumbX - 6.5, seekY - 2.25, 13, 9);
            RenderKit.DrawGlassLens(dc, thumbBox, 4.5, pal, Colors.White, pal.IsDark ? 0.30 : 0.65, pal.Accent, mediaGlassGain, rimThickness: 1.0);
        }
        static string FmtSec(double s)
        {
            if (!double.IsFinite(s) || s < 0) s = 0;
            var ts = TimeSpan.FromSeconds(s);
            return ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}" : $"{ts.Minutes}:{ts.Seconds:D2}";
        }
        var pFt = RenderKit.Text(FmtSec(m.PositionSeconds), 9.5, pal.TextTertiary);
        var dFt = RenderKit.Text(m.DurationSeconds > 1 ? FmtSec(m.DurationSeconds) : "--:--", 9.5, pal.TextTertiary);
        dc.DrawText(pFt, new Point(tx, seekY + 6));
        dc.DrawText(dFt, new Point(tx + tw - dFt.WidthIncludingTrailingWhitespace, seekY + 6));

        // 播放控制按钮：上一曲 / 播放暂停 / 下一曲（液态玻璃弹性鼓起镜片）
        Rect MediaBtn(int idx, double bx, double by, double bw, double bh, string glyph, bool primary)
        {
            var hitBox = SafeRect(bx, by, bw, bh);
            var g = _macMediaPress[idx].Geometry(primary, mediaGlassGain <= 0.02);
            double dw = bw * g.ScaleX, dh = bh * g.ScaleY;
            var drawBox = SafeRect(bx + (bw - dw) * 0.5, by + (bh - dh) * 0.5, dw, dh);
            if (primary)
                dc.DrawRectangle(RenderKit.Faint(pal.Accent, 0.20 + 0.10 * g.Pressure), null,
                    new RoundedRect(SafeRect(drawBox.X - 3, drawBox.Y - 3, drawBox.Width + 6, drawBox.Height + 6), (drawBox.Height + 6) / 2));
            if (mediaGlassGain > 0.02)
            {
                RenderKit.DrawGlassLens(dc, drawBox, drawBox.Height / 2, pal,
                    primary ? pal.Accent : pal.Surface,
                    primary ? 0.88 : (pal.IsDark ? 0.76 : 0.92),
                    primary ? Colors.White : pal.Accent,
                    primary ? Math.Min(1.15, mediaGlassGain * 1.2) : mediaGlassGain,
                    pressure: (primary ? 0.20 : 0.05) + 0.80 * g.Pressure,
                    rimThickness: primary ? 1.15 : 0.95);
            }
            else
            {
                dc.DrawRectangle(primary ? RenderKit.BrushOf(pal.Accent) : RenderKit.Faint(pal.Surface, pal.IsDark ? 0.72 : 0.95),
                    primary ? null : RenderKit.PenOf(pal.Rim, 0.9, 0.6), new RoundedRect(drawBox, drawBox.Height / 2));
            }
            var gt = RenderKit.Text(glyph, (primary ? 13.5 : 11.5) * g.GlyphScale, primary ? Colors.White : pal.Text, true);
            dc.DrawText(gt, new Point(drawBox.X + (drawBox.Width - gt.WidthIncludingTrailingWhitespace) / 2, drawBox.Y + (drawBox.Height - gt.Height) / 2));
            return hitBox;
        }
        double midBtnX = tx + tw / 2;
        _mediaPrevBtn = MediaBtn(0, midBtnX - 74, ctrlY + 2, 34, 30, "⏮", false);
        _mediaPlayBtn = MediaBtn(1, midBtnX - 22, ctrlY, 44, 34, m.IsPlaying ? "⏸" : "▶", true);
        _mediaNextBtn = MediaBtn(2, midBtnX + 40, ctrlY + 2, 34, 30, "⏭", false);
    }
    /// 设备电量页（对齐 BrimDeck「设备电量」页）：每个设备一个大电量环，
    /// 环内是设备类型图标，下方是大号百分比 + 名称 + 状态（低电量/偏低/充电中）。
    /// 读不到电量的设备不显示——绝不编造数值。
    /// </summary>
    private readonly record struct DeviceCardModel(DeviceBattery.Device Device, string? PartsSubtitle);

    private IReadOnlyList<DeviceBattery.Device>? _cachedDeviceCardsSrc;
    private IReadOnlyDictionary<string, AirPodsReading>? _cachedDeviceCardsAp;
    private int _cachedDeviceCardsI18nVer = -1;
    private List<DeviceCardModel>? _cachedDeviceCards;

    private List<DeviceCardModel> BuildDeviceCards()
    {
        int i18nVer = I18n.Version;
        if (_cachedDeviceCards is not null
            && ReferenceEquals(_cachedDeviceCardsSrc, Devices)
            && ReferenceEquals(_cachedDeviceCardsAp, _airPodsReadings)
            && _cachedDeviceCardsI18nVer == i18nVer)
        {
            return _cachedDeviceCards;
        }
        var cards = new List<DeviceCardModel>(Devices.Count);
        string leftLbl = I18n.T("左");
        string rightLbl = I18n.T("右");
        string caseLbl = I18n.T("盒");

        // 将同一副 AirPods/蓝牙耳机的 Left/Right/Case 分项行（若存在）聚合为单张多部件卡，并走 AirPodsBleParser.FormatPartsSubtitle
        var groupedParts = new Dictionary<string, (string BaseName, string Kind, string Id, int? L, int? R, int? C, bool LC, bool RC, bool CC)>(StringComparer.OrdinalIgnoreCase);
        var partOrder = new List<string>();
        var standalone = new List<DeviceBattery.Device>();

        foreach (var dev in Devices)
        {
            if (TryParseAirPodsPartName(dev.Name, out string baseName, out char slot))
            {
                if (!groupedParts.TryGetValue(baseName, out var acc))
                {
                    acc = (baseName, dev.Kind, dev.Id, null, null, null, false, false, false);
                    partOrder.Add(baseName);
                }
                if (slot == 'L') { acc.L = dev.Percent; acc.LC = dev.Charging; }
                else if (slot == 'R') { acc.R = dev.Percent; acc.RC = dev.Charging; }
                else { acc.C = dev.Percent; acc.CC = dev.Charging; }
                groupedParts[baseName] = acc;
            }
            else
            {
                standalone.Add(dev);
            }
        }

        foreach (var baseName in partOrder)
        {
            var g = groupedParts[baseName];
            var reading = new AirPodsReading(
                ModelId: 0,
                ModelName: g.BaseName,
                IsSingleUnit: false,
                LeftPercent: g.L,
                RightPercent: g.R,
                CasePercent: g.C,
                LeftCharging: g.LC,
                RightCharging: g.RC,
                CaseCharging: g.CC,
                IsFlipped: false);
            int summaryPct = Math.Clamp(reading.SummaryPercent >= 0 ? reading.SummaryPercent : 0, 0, 100);
            var synth = new DeviceBattery.Device(g.Kind, g.BaseName, summaryPct, reading.AnyCharging, g.Id);
            string sub = AirPodsBleParser.FormatPartsSubtitle(reading, leftLbl, rightLbl, caseLbl);
            cards.Add(new DeviceCardModel(synth, sub));
        }

        foreach (var dev in standalone)
        {
            string? partsSub = null;
            if (_airPodsReadings is not null
                && (_airPodsReadings.TryGetValue(dev.Id, out var r) || _airPodsReadings.TryGetValue(dev.Name, out r))
                && r.HasAnyBattery)
            {
                partsSub = AirPodsBleParser.FormatPartsSubtitle(r, leftLbl, rightLbl, caseLbl);
            }
            cards.Add(new DeviceCardModel(dev, partsSub));
        }

        _cachedDeviceCardsSrc = Devices;
        _cachedDeviceCardsAp = _airPodsReadings;
        _cachedDeviceCardsI18nVer = i18nVer;
        return _cachedDeviceCards = cards;
    }

    private static bool TryParseAirPodsPartName(string name, out string baseName, out char slot)
    {
        baseName = "";
        slot = '\0';
        if (string.IsNullOrWhiteSpace(name)) return false;
        string trimmed = name.Trim();
        if (!trimmed.Contains("AirPods", StringComparison.OrdinalIgnoreCase)
            && !trimmed.Contains("Beats", StringComparison.OrdinalIgnoreCase)
            && !trimmed.Contains("Buds", StringComparison.OrdinalIgnoreCase))
            return false;

        static bool StripSuffix(string s, string suffix, out string stripped)
        {
            if (s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && s.Length > suffix.Length + 2)
            {
                stripped = s[..^suffix.Length].TrimEnd(' ', '-', '·', '(', '（');
                return stripped.Length > 0;
            }
            stripped = "";
            return false;
        }

        if (StripSuffix(trimmed, " Left", out baseName) || StripSuffix(trimmed, "-Left", out baseName) || StripSuffix(trimmed, " (Left)", out baseName) || StripSuffix(trimmed, " 左耳", out baseName))
        { slot = 'L'; return true; }
        if (StripSuffix(trimmed, " Right", out baseName) || StripSuffix(trimmed, "-Right", out baseName) || StripSuffix(trimmed, " (Right)", out baseName) || StripSuffix(trimmed, " 右耳", out baseName))
        { slot = 'R'; return true; }
        if (StripSuffix(trimmed, " Case", out baseName) || StripSuffix(trimmed, "-Case", out baseName) || StripSuffix(trimmed, " (Case)", out baseName) || StripSuffix(trimmed, " 充电盒", out baseName))
        { slot = 'C'; return true; }
        return false;
    }

    private void DrawDevicesPage(DrawingContext dc, Palette pal, Rect r, double y0)
    {
        double x = r.X + 18, w = r.Width - 36, y = y0;
        var cards = BuildDeviceCards();
        if (cards.Count == 0)
        {
            var emptyBox = SafeRect(x + Math.Max(0, (w - 360) / 2), y + 24, Math.Min(360, w), 108);
            dc.DrawRectangle(RenderKit.Faint(pal.Elevated, 0.8), RenderKit.PenOf(pal.Rim, 0.85, 0.6), new RoundedRect(emptyBox, 14));
            var t1 = RenderKit.Text("未检测到带电量汇报的外设或电池", 12.5, pal.Text, true);
            dc.DrawText(t1, new Point(emptyBox.X + (emptyBox.Width - t1.WidthIncludingTrailingWhitespace) / 2, emptyBox.Y + 30));
            var t2 = RenderKit.Trimmed(I18n.T("支持蓝牙鼠标 / 键盘 / 耳机 / 手柄及本机内置电池"), 10.5, pal.TextDim, emptyBox.Width - 28, false);
            dc.DrawText(t2, new Point(emptyBox.X + (emptyBox.Width - t2.WidthIncludingTrailingWhitespace) / 2, emptyBox.Y + 56));
            return;
        }

        // 顶部设备状态汇总胶囊（对齐 Windows v1.3.5 + 自定义外设低电阈值）
        int chargingCnt = 0, minPct = 101;
        for (int i = 0; i < cards.Count; i++)
        {
            var dev = cards[i].Device;
            if (dev.Charging) chargingCnt++;
            if (dev.Percent >= 0 && dev.Percent < minPct) minPct = dev.Percent;
        }
        string sumStr = minPct <= 100
            ? $"已连接 {cards.Count} 台设备 · 最低电量 {minPct}%{(chargingCnt > 0 ? $" · {chargingCnt} 台充电中" : "")}"
            : $"已连接 {cards.Count} 台设备{(chargingCnt > 0 ? $" · {chargingCnt} 台充电中" : "")}";
        var sumFt = RenderKit.Trimmed(I18n.T(sumStr), 10.2, pal.TextDim, w - 24, false);
        var sumPill = SafeRect(x, y, Math.Min(w, sumFt.WidthIncludingTrailingWhitespace + 26), 22);
        dc.DrawRectangle(RenderKit.Faint(pal.Elevated, 0.85), RenderKit.PenOf(pal.Rim, 0.8, 0.55), new RoundedRect(sumPill, 11));
        var dotCol = minPct <= _peripheralLowBatteryPercent ? pal.Up : (chargingCnt > 0 ? DownC : pal.Accent);
        dc.DrawEllipse(RenderKit.BrushOf(dotCol), null, new Point(sumPill.X + 11, sumPill.Y + 11), 3, 3);
        dc.DrawText(sumFt, new Point(sumPill.X + 19, sumPill.Y + (22 - sumFt.Height) / 2));
        y += 30;

        // 每个设备一张 Bento 卡：柔光底晕 + 大电量环 + 图标 + 百分比(含充电⚡) + 名称 + 多部件副标题/24h历史 + 状态胶囊
        const double cardW = 130, cardH = 180, gap = 10;
        int perRow = Math.Max(1, (int)((w + gap) / (cardW + gap)));
        int rowCnt = Math.Min(perRow, cards.Count);
        double rowStartX = x + Math.Max(0, (w - (rowCnt * cardW + (rowCnt - 1) * gap)) / 2);

        for (int i = 0; i < cards.Count; i++)
        {
            var card = cards[i];
            var dev = card.Device;
            double cx = (cards.Count <= perRow ? rowStartX : x) + (i % perRow) * (cardW + gap);
            double cy = y + (i / perRow) * (cardH + gap);
            var box = SafeRect(cx, cy, cardW, cardH);
            dc.DrawRectangle(RenderKit.Faint(pal.Elevated, pal.IsDark ? 0.82 : 0.92),
                RenderKit.PenOf(pal.Rim, 0.85, 0.6), new RoundedRect(box, 13));

            int lowThr = dev.Kind == "内置" ? 20 : _peripheralLowBatteryPercent;
            int warnThr = Math.Min(90, Math.Max(40, lowThr + 15));
            Color c = dev.Charging ? DownC : dev.Percent <= lowThr ? pal.Up : dev.Percent <= warnThr ? pal.Warning : ResColor(Res.Batt, pal);

            const double ring = 58;
            double rx = cx + cardW / 2, ry = cy + 16 + ring / 2;
            dc.DrawEllipse(RenderKit.Faint(c, pal.IsDark ? 0.10 : 0.08), null, new Point(rx, ry), ring / 2 + 4, ring / 2 + 4);
            RenderKit.Ring(dc, new Point(rx, ry), ring, 5.2, dev.Percent / 100.0, pal.Track, c);

            string lowName = dev.Name.ToLowerInvariant();
            Glyph g = dev.Kind == "内置" ? Glyph.Battery
                : (lowName.Contains("headset") || lowName.Contains("airpods") || lowName.Contains("buds")
                    || lowName.Contains("arctis") || lowName.Contains("cloud") || lowName.Contains("void")
                    || lowName.Contains("耳机")) ? Glyph.Speaker
                : Glyph.Battery;
            DrawIcon(dc, g, rx - (12 * 1.1) / 2, ry, pal.Text, 1.1);

            string pctLabel = dev.Charging ? $"{dev.Percent}%⚡" : $"{dev.Percent}%";
            var pct = RenderKit.Text(pctLabel, dev.Charging ? 18.5 : 20, c, true);
            dc.DrawText(pct, new Point(rx - pct.WidthIncludingTrailingWhitespace / 2, cy + 16 + ring + 8));

            var nm = RenderKit.Trimmed(dev.Name, 11, pal.Text, cardW - 14, true);
            dc.DrawText(nm, new Point(rx - nm.WidthIncludingTrailingWhitespace / 2, cy + 16 + ring + 35));

            if (!string.IsNullOrEmpty(card.PartsSubtitle))
            {
                var pt = RenderKit.Trimmed(card.PartsSubtitle, 8.6, pal.Accent, cardW - 10, true);
                dc.DrawText(pt, new Point(rx - pt.WidthIncludingTrailingWhitespace / 2, cy + 16 + ring + 51));
            }
            else
            {
                var history = BatteryHistoryService.Summarize(dev.HistoryKey, TimeSpan.FromHours(24));
                if (history.Count > 0)
                {
                    string historyText = history.Count == 1
                        ? I18n.T($"24h 记录 {history.LastPercent}%")
                        : I18n.T($"24h {history.FirstPercent}→{history.LastPercent}% · 低 {history.LowestPercent}%");
                    var ht = RenderKit.Trimmed(historyText, 8.5, pal.TextTertiary, cardW - 12, false);
                    dc.DrawText(ht, new Point(rx - ht.WidthIncludingTrailingWhitespace / 2, cy + 16 + ring + 51));
                }
            }

            string state = dev.Charging ? $"⚡ {I18n.T("充电中")}"
                : dev.Percent <= lowThr ? I18n.T("电量低")
                : dev.Percent <= warnThr ? I18n.T("电量偏低")
                : I18n.T("电量充足");
            bool hl = dev.Charging || dev.Percent <= warnThr;
            var st = RenderKit.Text(state, 9.5, hl ? c : pal.TextDim, hl);
            double pw = Math.Min(cardW - 14, st.WidthIncludingTrailingWhitespace + 14);
            var stPill = SafeRect(rx - pw / 2, cy + cardH - 25, pw, 17);
            dc.DrawRectangle(hl ? RenderKit.Faint(c, pal.IsDark ? 0.16 : 0.12) : RenderKit.Faint(pal.Surface, 0.72),
                null, new RoundedRect(stPill, 8.5));
            dc.DrawText(st, new Point(rx - st.WidthIncludingTrailingWhitespace / 2, stPill.Y + (17 - st.Height) / 2));
        }
    }
    /// <summary>设备页高度：与 DrawDevicesPage 严格一致（顶部汇总胶囊 30 + 每行 Bento 卡 180 + 间距 10）。</summary>
    public double MeasureDevicesHeight()
    {
        const double cardW = 130, cardH = 180, gap = 10;
        int count = BuildDeviceCards().Count;
        if (count == 0) return 144;              // 空状态 Bento 引导卡（24 + 108 + 12）
        double w = 524;                          // 与 DrawDevicesPage 的 r.Width - 36（560 - 36）一致
        int perRow = Math.Max(1, (int)((w + gap) / (cardW + gap)));
        int rows = (count + perRow - 1) / perRow;
        return 30 + rows * cardH + (rows - 1) * gap + 12;
    }

}
