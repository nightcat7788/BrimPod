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
    /// <summary>屏幕页：按下。命中滑块或按钮返回 true。</summary>
    public bool HandleScreenPress(Point pos)
    {
        if (!IsExpanded || Page != "screens") return false;
        if (BuiltinToggleButton.Contains(pos)) { BuiltinToggleClicked?.Invoke(); return true; }
        if (BuiltinKeepButton.Contains(pos)) { BuiltinKeepClicked?.Invoke(); return true; }
        foreach (var (id, r) in ScreenFollowToggles)
            if (r.Contains(pos)) { FollowToggled?.Invoke(id); return true; }
        foreach (var (id, r) in ScreenPresetSaveButtons)
            if (r.Contains(pos)) { PresetAction?.Invoke(id, true); return true; }
        foreach (var (id, r) in ScreenPresetRestoreButtons)
            if (r.Contains(pos)) { PresetAction?.Invoke(id, false); return true; }
        foreach (var (id, r) in ScreenColorResetButtons)
            if (r.Contains(pos)) { ColorResetClicked?.Invoke(id); return true; }
        foreach (var (id, r) in ScreenAutoColorToggles)
            if (r.Contains(pos)) { AutoColorToggled?.Invoke(id, !IsAutoColorOn(id)); return true; }
        foreach (var (id, opt) in ScreenColorTempOptions)
            for (int i = 0; i < opt.Boxes.Length; i++)
                if (opt.Boxes[i].Contains(pos)) { ColorTempPresetSelected?.Invoke(id, opt.Values[i]); return true; }
        foreach (var (id, arr) in ScreenRgbBars)
            for (int i = 0; i < arr.Length; i++)
                if (arr[i].Contains(pos))
                {
                    DraggingScreen = id; DraggingVcp = DisplayControl.VcpRed + i * 2;
                    ApplyRgbDrag(pos);
                    return true;
                }
        foreach (var (id, r) in ScreenRetryButtons)
            if (r.Contains(pos)) { RetryRequested?.Invoke(id); return true; }
        foreach (var (id, r) in ScreenRangeOptions)
            for (int i = 0; i < r.Length; i++)
                if (r[i].Contains(pos))
                {
                    RangeSelected?.Invoke(id, ScreenRangeChoices[i].min, ScreenRangeChoices[i].max);
                    return true;
                }
        foreach (var (id, r) in ScreenSettingsRows)
            if (r.Contains(pos))
            {
                if (!ScreenSettingsOpen.Remove(id)) ScreenSettingsOpen.Add(id);
                Dirty = true;
                SettingsRowClicked?.Invoke(id);
                return true;
            }
        foreach (var (id, r) in ScreenMuteToggles)
            if (r.Contains(pos))
            {
                // 切换而不是"一律设为静音"：之前写死 true，点第二次也还是静音。
                var cur = Screens.FirstOrDefault(x => x.Id == id);
                bool nowMuted = cur?.Mute is null ? true : cur.Mute.Value == 1;
                MuteToggled?.Invoke(id, !nowMuted);
                return true;
            }
        foreach (var (id, r) in ScreenBrightnessBars)
            if (r.Contains(pos)) { DraggingVcp = DisplayControl.VcpBrightness; DraggingScreen = id; ApplyDrag(pos); return true; }
        foreach (var (id, r) in ScreenContrastBars)
            if (r.Contains(pos)) { DraggingVcp = DisplayControl.VcpContrast; DraggingScreen = id; ApplyDrag(pos); return true; }
        foreach (var (id, r) in ScreenVolumeBars)
            if (r.Contains(pos)) { DraggingVcp = DisplayControl.VcpVolume; DraggingScreen = id; ApplyDrag(pos); return true; }
        return false;
    }

    /// <summary>屏幕页：拖动中。</summary>
    public bool HandleScreenDrag(Point pos)
    {
        if (DraggingVcp == 0) return false;
        if (DraggingVcp is DisplayControl.VcpRed or DisplayControl.VcpGreen or DisplayControl.VcpBlue)
        {
            ApplyRgbDrag(pos);
            return true;
        }
        var dict = DraggingVcp switch
        {
            DisplayControl.VcpContrast => ScreenContrastBars,
            DisplayControl.VcpVolume => ScreenVolumeBars,
            _ => ScreenBrightnessBars,
        };
        if (dict.TryGetValue(DraggingScreen, out var bar)) ApplyDrag(pos);
        return true;
    }

    public void EndScreenDrag() => DraggingVcp = 0;

    private void ApplyDrag(Point pos)
    {
        var dict = DraggingVcp switch
        {
            DisplayControl.VcpContrast => ScreenContrastBars,
            DisplayControl.VcpVolume => ScreenVolumeBars,
            _ => ScreenBrightnessBars,
        };
        if (!dict.TryGetValue(DraggingScreen, out var bar)) return;
        int pct = (int)Math.Round(Math.Clamp((pos.X - bar.X) / bar.Width, 0, 1) * 100);
        SliderDragged?.Invoke(DraggingScreen, DraggingVcp, pct);
    }

    /// <summary>RGB 增益拖动（颜色设置）。热区数组下标 0/1/2 = 红/绿/蓝。</summary>
    private void ApplyRgbDrag(Point pos)
    {
        if (!ScreenRgbBars.TryGetValue(DraggingScreen, out var arr)) return;
        int idx = DraggingVcp switch
        {
            DisplayControl.VcpGreen => 1,
            DisplayControl.VcpBlue => 2,
            _ => 0,
        };
        if (idx >= arr.Length) return;
        var bar = arr[idx];
        int pct = (int)Math.Round(Math.Clamp((pos.X - bar.X) / bar.Width, 0, 1) * 100);
        RgbDragged?.Invoke(DraggingScreen, DraggingVcp, pct);
    }


    /// <summary>
    /// 屏幕页：显示器控制。布局对齐参考界面（LunarCN 主窗口）的**纵向流式卡片**：
    ///   卡片头（行首图标 + 名称 / 副标题）→ 每个控制项独占一行（行首图标 + 标签 + 滑轨 + 数值）
    ///   → 开关行 → 状态行 → 可展开的「设置与预设」。面板宽 560（参考是 698），高度按内容自适应。
    /// 配色沿用主题 token，不照搬参考图的浅色。
    /// </summary>
    /// <summary>单张外接屏卡片高度（DrawScreensPage 与 MeasureScreensHeight 共用，杜绝两处高度计算漂移）。</summary>
    private double ExternalScreenCardHeight(DdcScreen s, bool hasBuiltin)
    {
        const double cardPad = 16, rowH = 34;
        double card = 38 + 2 + rowH;                 // 头 + 亮度
        card += 28;                                  // 亮度范围（三档分段）
        card += rowH;                                // 对比度
        if (hasBuiltin) card += rowH;                // 跟随开关
        card += rowH;                                // 音量
        if (s.Mute is not null) card += rowH;        // 静音开关
        card += 24 + 3 * 30 + 38;                    // 颜色标题 + 三条 RGB 滑条 + 重置按钮
        card += ScreenColorTempValues.TryGetValue(s.Id, out var presets) && presets.Length > 0 ? 28 : 24; // 色温档位行或自动色温单独行
        card += 30 + 30;                             // 状态行 + 折叠行
        if (ScreenSettingsOpen.Contains(s.Id)) card += 32; // 展开后的预设保存行
        return card + cardPad - 4;
    }

    private void DrawScreensPage(DrawingContext dc, Palette pal, Rect r, double y0)
    {
        ScreenBrightnessBars.Clear(); ScreenContrastBars.Clear(); ScreenVolumeBars.Clear();
        ScreenFollowToggles.Clear(); ScreenPresetSaveButtons.Clear(); ScreenPresetRestoreButtons.Clear();
        ScreenRetryButtons.Clear(); ScreenMuteToggles.Clear();
        ScreenSettingsRows.Clear(); ScreenRangeOptions.Clear();
        ScreenRgbBars.Clear(); ScreenColorResetButtons.Clear();
        ScreenAutoColorToggles.Clear(); ScreenColorTempOptions.Clear();
        BuiltinToggleButton = default; BuiltinKeepButton = default; ScreensFooterHint = default;

        double x = r.X + 20, w = r.Width - 40, y = y0;
        const double cardPad = 16, cardGap = 12, radius = 12, iconBox = 14, iconGap = 8, rowH = 34;
        double labelColW = Math.Ceiling(RenderKit.Text("显示器音量", 11, pal.Text).WidthIncludingTrailingWhitespace) + 16;

        if (Screens.Count == 0 && !BuiltinOff)
        {
            var t = RenderKit.Text("未检测到屏幕控制通道（随包工具缺失或非 Apple Silicon）", 11, pal.TextDim);
            dc.DrawText(t, new Point(x, y + 30));
            return;
        }

        // ---------- 共用绘制件 ----------
        void Card(double cy, double ch)
            => dc.DrawRectangle(RenderKit.BrushOf(pal.Elevated), RenderKit.PenOf(pal.Rim, 1, 0.55),
                 new RoundedRect(SafeRect(x, cy, w, ch), radius));

        double ScreenCardHeight(DdcScreen s, bool hasBuiltin) => ExternalScreenCardHeight(s, hasBuiltin);

        // 卡片头：行首图标（强调色）+ 名称 / 副标题。返回内容起始 y。
        double CardHead(double cy, Glyph g, string name, string sub)
        {
            double iy = cy + cardPad;
            DrawIcon(dc, g, x + cardPad, iy + 8, pal.Accent, 1.2);
            double tx = x + cardPad + iconBox + iconGap;
            dc.DrawText(RenderKit.Trimmed(name, 12.5, pal.Text, w - 2 * cardPad - 40, true), new Point(tx, iy - 3));
            dc.DrawText(RenderKit.Trimmed(sub, 9.5, pal.TextTertiary, w - 2 * cardPad - 40, false), new Point(tx, iy + 16));
            return iy + 38;
        }

        // 一行滑块：行首图标 + 标签 ·············· 滑轨 ······●······ 数值
        // 对齐参考图：滑轨有**刻度点**，滑块是**圆钮**（不是纯色填充条）。
        // 不支持的项：不画滑轨，数值处显示"不支持"，不返回热区。
        Rect Slider(double sy, Glyph g, string label, int pct,
                    bool loaded = true, bool ok = true, bool paused = false, (int min, int max)? range = null)
        {
            double ly = sy + 3;
            DrawIcon(dc, g, x + cardPad + 1, ly + 6, ok ? pal.TextDim : pal.TextTertiary, 1.0);
            double lx = x + cardPad + iconBox + iconGap;
            dc.DrawText(RenderKit.Text(label, 11, ok ? pal.Text : pal.TextTertiary), new Point(lx, ly - 1));
            // 标签列宽按最长标签（"显示器音量"）实测，滑轨起点统一 → 三行的滑轨左对齐
            double bx = lx + labelColW, bw = w - (bx - x) - cardPad - 52;
            double by = sy + 6, barH = 4;
            double kx0 = bx + 6, kx1 = bx + bw - 6;      // 圆钮可活动范围（两端各留 6）

            dc.DrawRectangle(RenderKit.BrushOf(pal.Track), null, new RoundedRect(SafeRect(bx, by, bw, barH), 2));
            if (ok)
            {
                // 范围外压暗（告诉用户"这里写不进去"）
                if (range is { } rg)
                {
                    if (rg.min > 0)
                        dc.DrawRectangle(RenderKit.Faint(pal.Surface, 0.55), null,
                            new RoundedRect(SafeRect(bx, by, Math.Max(1, bw * rg.min / 100.0), barH), 2));
                    if (rg.max < 100)
                        dc.DrawRectangle(RenderKit.Faint(pal.Surface, 0.55), null,
                            new RoundedRect(SafeRect(bx + bw * rg.max / 100.0, by, Math.Max(1, bw * (100 - rg.max) / 100.0), barH), 2));
                }
                double f = Math.Clamp(pct / 100.0, 0, 1);
                if (loaded && f > 0.002)
                    dc.DrawRectangle(RenderKit.BrushOf(paused ? pal.Warning : pal.Accent), null,
                        new RoundedRect(SafeRect(bx, by, Math.Max(3, (kx0 - bx) + (kx1 - kx0) * f), barH), 2));
            }
            // 刻度点（参考图同款：轨道下方一排小点）
            for (int i = 1; i < 20; i++)
                dc.DrawEllipse(RenderKit.BrushOf(pal.TextTertiary), null, new Point(bx + bw * i / 20.0, by + barH + 5), 0.8, 0.8);

            if (!ok)
            {
                dc.DrawText(RenderKit.Text("不支持", 11, pal.TextTertiary, true), new Point(bx + bw + 10, ly - 1));
                return default;
            }
            if (loaded)
            {
                double kx = kx0 + (kx1 - kx0) * Math.Clamp(pct / 100.0, 0, 1);
                double ky = by + barH / 2;
                dc.DrawEllipse(RenderKit.BrushOf(pal.Elevated), null, new Point(kx, ky), 9, 9);    // 圆钮外圈：与卡片底色同色，盖住轨道
                dc.DrawEllipse(RenderKit.BrushOf(paused ? pal.Warning : pal.Text), null, new Point(kx, ky), 6.5, 6.5);
            }
            dc.DrawText(RenderKit.Text(loaded ? $"{pct}%" : "--", 11, paused ? pal.Warning : pal.Text, true),
                new Point(bx + bw + 10, ly - 1));
            return SafeRect(bx, by - 10, bw, barH + 22);
        }

        Rect Toggle(double tx, double ty, bool on, bool enabled = true)
        {
            var box = SafeRect(tx, ty, 36, 20);
            dc.DrawRectangle(RenderKit.Faint(on ? pal.Accent : pal.Track, enabled ? (on ? 0.95 : 1) : 0.4), null, new RoundedRect(box, 10));
            dc.DrawEllipse(RenderKit.BrushOf(enabled && on ? pal.Surface : enabled ? pal.Text : pal.TextTertiary), null,
                new Point(tx + (on ? 26 : 10), ty + 10), 7, 7);
            return box.Inflate(new Thickness(6, 6));
        }

        // 按钮：primary=实心；否则浅底描边（对齐参考图：主操作是灰底实心，次要操作是浅底）
        Rect Button(double bx, double by, string label, bool enabled, bool primary = false, Color? tint = null)
        {
            var t = RenderKit.Text(label, 10.5, !enabled ? pal.TextTertiary : primary ? pal.Surface : (tint ?? pal.Text), true);
            double bw = t.WidthIncludingTrailingWhitespace + 20, bh = 24;
            var box = SafeRect(bx, by, bw, bh);
            var bg = primary ? RenderKit.BrushOf(tint ?? pal.Accent) : RenderKit.Faint(tint ?? pal.Text, enabled ? 0.08 : 0.03);
            dc.DrawRectangle(bg, primary ? null : RenderKit.PenOf(pal.Rim, 1, enabled ? 0.7 : 0.3), new RoundedRect(box, 7));
            dc.DrawText(t, new Point(bx + 10, by + 4));
            return box;
        }

        bool hasBuiltinScreen = Screens.Any(s => s.Builtin);

        // ---------- 卡片 ①：内建屏 ----------
        if (hasBuiltinScreen || BuiltinOff)
        {
            double cy = y;
            Card(cy, cardPad + 38 + 2 + (hasBuiltinScreen ? rowH : 0) + 24 + cardPad);     // 先画底（含上下 cardPad，防按钮贴底边）
            double inner = CardHead(cy, Glyph.Laptop, I18n.T(BuiltinOff ? "内建屏（已关闭）" : "笔记本屏幕"),
                BuiltinOff
                    ? (BuiltinOffCountdown is { } c && c > 0 ? I18n.T($"{c} 秒后自动恢复 · 不确认会自动打开") : I18n.T("已保持关闭 · 退出或拔掉外接屏会自动恢复"))
                    : I18n.T("关闭内置屏幕后，键盘和触控板仍可使用。"));
            double by = inner + 2;
            // 内建屏的亮度滑块并入这张卡（参考图：内建屏只有一张卡，不单独再出一张）
            var builtinScreen = Screens.FirstOrDefault(t => t.Builtin);
            if (builtinScreen is { } bs)
            {
                var bset = ScreenSettings.FirstOrDefault(k => k.Uuid == bs.Uuid);
                ScreenBrightnessBars[bs.Id] = Slider(by - 4, Glyph.SunLine, "亮度", bs.Brightness,
                    bs.ValuesLoaded, bs.BrightnessOk, false, (bset?.Min ?? 0, bset?.Max ?? 100));
                by += rowH;
            }
            if (BuiltinOff)
            {
                BuiltinToggleButton = Button(x + cardPad, by, "恢复内置屏幕", true, primary: true);
                if (BuiltinOffCountdown is { } cd && cd > 0)
                    BuiltinKeepButton = Button(x + cardPad + BuiltinToggleButton.Width + 8, by, "保持关闭", true, tint: pal.Warning);
            }
            else
            {
                BuiltinToggleButton = Button(x + cardPad, by, "关闭内置屏幕", true);
            }
            y = by + 24 + cardPad + cardGap;
        }

        // ---------- 卡片 ②：每块屏 ----------
        foreach (var s in Screens)
        {
            if (s.Builtin) continue;   // 内建屏已并入顶部「笔记本屏幕」卡片
            var setting = ScreenSettings.FirstOrDefault(k => k.Uuid == s.Uuid);
            var paused = DisplayControl.PausedControls(s.Uuid);
            bool briPaused = paused.Contains(DisplayControl.VcpBrightness);
            (int min, int max) range = (setting?.Min ?? 0, setting?.Max ?? 100);
            bool settingsOpen = ScreenSettingsOpen.Contains(s.Id);
            bool follow = setting?.FollowBuiltin ?? false;

            double cy = y;
            Card(cy, ScreenCardHeight(s, hasBuiltinScreen));     // 先画底
            double inner = CardHead(cy, s.Builtin ? Glyph.Laptop : Glyph.Disk, s.Name,
                I18n.T(s.Builtin ? "内置显示器 · 系统调光" : "外接显示器 · 硬件调光"));

            // 亮度（内建屏只有这一行）
            double ry = inner + 2;
            ScreenBrightnessBars[s.Id] = Slider(ry, Glyph.SunLine, "亮度", s.Brightness,
                s.ValuesLoaded, s.BrightnessOk, briPaused, range);
            ry += rowH;

            // 亮度范围（每屏可调区间）：**提到主卡片** —— 之前藏在「设置与预设」折叠区里，
            // 用户几乎发现不了这个功能。它和亮度是直接相关的，放一起才说得通。
            if (!s.Builtin)
            {
                double lx = x + cardPad + iconBox + iconGap;
                dc.DrawText(RenderKit.Text("亮度范围", 10, pal.TextTertiary), new Point(lx, ry + 3));
                double cx = lx + 54;
                var rects = new Rect[ScreenRangeChoices.Length];
                int curIdx = RangeChoiceIndex(range.min, range.max);
                for (int i = 0; i < ScreenRangeChoices.Length; i++)
                {
                    var ch = ScreenRangeChoices[i];
                    bool sel = i == curIdx;
                    var st = RenderKit.Text(ch.name, 10, sel ? pal.Surface : pal.TextDim, sel);
                    double sw2 = st.WidthIncludingTrailingWhitespace + 14;
                    var box = SafeRect(cx, ry - 1, sw2, 21);
                    dc.DrawRectangle(sel ? RenderKit.BrushOf(pal.Accent) : RenderKit.Faint(pal.Text, 0.06),
                        sel ? null : RenderKit.PenOf(pal.Rim, 1, 0.6), new RoundedRect(box, 6));
                    dc.DrawText(st, new Point(cx + 7, ry + 2));
                    rects[i] = box; cx += sw2 + 5;
                }
                ScreenRangeOptions[s.Id] = rects;
                ry += 28;
            }

            if (!s.Builtin)
            {
                ScreenContrastBars[s.Id] = Slider(ry, Glyph.Contrast, "对比度", s.Contrast,
                    s.ValuesLoaded, s.ContrastOk, paused.Contains(DisplayControl.VcpContrast));
                ry += rowH;

                // 开关行：跟随内建屏（只有真有内建屏才有意义）
                if (hasBuiltinScreen)
                {
                    double lx = x + cardPad + iconBox + iconGap;
                    dc.DrawText(RenderKit.Text("自动亮度 · 跟随内建屏", 11, pal.Text), new Point(lx, ry + 4));
                    ScreenFollowToggles[s.Id] = Toggle(x + w - cardPad - 36, ry + 4, follow);
                    // 保留亮度滑块热区：用户手动拖动时宿主 OnSliderDragged 会自动关闭「跟随内建屏」，避免滑块看起来可拖却无响应
                    ry += rowH;
                }

                // 音量
                ScreenVolumeBars[s.Id] = Slider(ry, Glyph.Speaker, "显示器音量", s.Volume,
                    s.ValuesLoaded, s.VolumeOk, paused.Contains(DisplayControl.VcpVolume));
                ry += rowH;

                // 静音开关（VCP 141）。显示器不支持时**不显示**（不摆假控件）。
                // 数据早就读到了（DdcScreen.Mute），只是之前没画出来。
                if (s.Mute is { } mv)
                {
                    bool muted = mv == 1;   // 1=静音 2=有声（参考版 MuteState 枚举）
                    double lx2 = x + cardPad + iconBox + iconGap;
                    dc.DrawText(RenderKit.Text("静音", 11, muted ? pal.Up : pal.Text),
                        new Point(lx2, ry + 4));
                    ScreenMuteToggles[s.Id] = Toggle(x + w - cardPad - 36, ry + 4, muted);
                    ry += rowH;
                }
            }

            // ---------- 颜色设置（RGB 硬件增益 + 重置，对齐 LunarCN 功能表 M08）----------
            // 只有显示器**真的支持** RGB 增益时才显示（读不到就不显示，不摆假控件）。
            if (!s.Builtin)
            {
                // 外接屏恒显示颜色区：读不到时显示 "--"，而不是把整个功能藏起来
                // （用户就永远看不到这个功能了）。三态同其余读数。
                int rv = s.Red ?? -1, gv = s.Green ?? -1, bv = s.Blue ?? -1;
                var ct = RenderKit.Text("颜色", 10, pal.TextTertiary);
                dc.DrawText(ct, new Point(x + cardPad + iconBox + iconGap, ry + 1));
                // 「重置颜色」不在标题行：色温行的右边还有「自动色温」开关，
                // 两个右对齐控件上下只隔一行会挤在一起。重置按钮挪到 RGB 滑条之后。
                ry += 24;

                // 色温档位（显示器自带的白点预设，VCP 20）：只列显示器**实测有效**的档
                if (ScreenColorTempValues.TryGetValue(s.Id, out var presets) && presets.Length > 0)
                {
                    var boxes = new Rect[presets.Length];
                    double bx = x + cardPad + iconBox + iconGap;
                    double by = ry - 2;
                    dc.DrawText(RenderKit.Text("色温", 10, pal.TextTertiary), new Point(x + cardPad, by + 3));
                    bx += 34;
                    for (int i = 0; i < presets.Length; i++)
                    {
                        int v = presets[i];
                        bool sel = s.ColorTempPreset == v;
                        var label = RenderKit.Text(PresetLabel(v, s.ColorTempPreset == v), 10, sel ? pal.Surface : pal.TextDim, sel);
                        double bw2 = label.WidthIncludingTrailingWhitespace + 14;
                        var box = SafeRect(bx, by, bw2, 21);
                        dc.DrawRectangle(sel ? RenderKit.BrushOf(pal.Accent) : RenderKit.Faint(pal.Text, 0.06),
                            sel ? null : RenderKit.PenOf(pal.Rim, 1, 0.6), new RoundedRect(box, 6));
                        dc.DrawText(label, new Point(bx + 7, by + 3));
                        boxes[i] = box;
                        bx += bw2 + 5;
                    }
                    ScreenColorTempOptions[s.Id] = (boxes, presets);

                    // 「自动色温」开关放这一行右侧：开 = 交给显示器自己的标准白点，
                    // 关 = 下面的 RGB / 色温档由用户手动调。
                    // （放在标题行会和「重置颜色」按钮打架 —— 宽度不够。）
                    bool autoOn = IsAutoColorOn(s.Id);
                    double aw = x + w - cardPad;
                    var at = RenderKit.Text("自动色温", 10, autoOn ? pal.Accent : pal.TextTertiary);
                    dc.DrawText(at, new Point(aw - at.WidthIncludingTrailingWhitespace - 40, by + 3));
                    ScreenAutoColorToggles[s.Id] = Toggle(aw - 36, by, autoOn);
                    ry += 28;
                }
                else
                {
                    // 显示器不支持色温预设时，自动色温开关单独占一行
                    bool autoOn = IsAutoColorOn(s.Id);
                    double aw = x + w - cardPad;
                    var at = RenderKit.Text("自动色温", 10, autoOn ? pal.Accent : pal.TextTertiary);
                    dc.DrawText(at, new Point(aw - at.WidthIncludingTrailingWhitespace - 40, ry + 1));
                    ScreenAutoColorToggles[s.Id] = Toggle(aw - 36, ry - 1, autoOn);
                    ry += 24;
                }

                // 三条 RGB 滑条（复用 Slider 的样式：轨道 + 刻度点 + 圆钮）
                var bars = new Rect[3];
                var rgbVals = new[] { rv, gv, bv };
                var rgbIcons = new[] { Glyph.RgbRed, Glyph.RgbGreen, Glyph.RgbBlue };
                var rgbCols = new[] { Color.FromRgb(0xFF, 0x6B, 0x6B), Color.FromRgb(0x5A, 0xD1, 0x5A), Color.FromRgb(0x6B, 0x9C, 0xFF) };
                var rgbNames = new[] { "红", "绿", "蓝" };
                for (int i = 0; i < 3; i++)
                {
                    double sy = ry + i * 30;
                    DrawIcon(dc, rgbIcons[i], x + cardPad + 1, sy + 8, rgbCols[i], 0.9);
                    dc.DrawText(RenderKit.Text(rgbNames[i], 10, pal.TextDim), new Point(x + cardPad + 14 + 4, sy + 3));
                    double bx = x + cardPad + 40, bw = w - (bx - x) - cardPad - 46;
                    double by = sy + 4, barH = 4;
                    dc.DrawRectangle(RenderKit.BrushOf(pal.Track), null, new RoundedRect(SafeRect(bx, by, bw, barH), 2));
                    double f = rgbVals[i] < 0 ? 0 : Math.Clamp(rgbVals[i] / 100.0, 0, 1);
                    if (rgbVals[i] >= 0 && f > 0.002)
                        dc.DrawRectangle(RenderKit.BrushOf(rgbCols[i]), null,
                            new RoundedRect(SafeRect(bx, by, Math.Max(4, bw * f), barH), 2));
                    for (int t = 1; t < 20; t++)
                        dc.DrawEllipse(RenderKit.BrushOf(pal.TextTertiary), null, new Point(bx + bw * t / 20.0, by + barH + 4), 0.7, 0.7);
                    if (rgbVals[i] >= 0)
                    {
                        double kx = bx + Math.Max(6, Math.Min(bw - 6, bw * f));
                        dc.DrawEllipse(RenderKit.BrushOf(pal.Elevated), null, new Point(kx, by + barH / 2), 8, 8);
                        dc.DrawEllipse(RenderKit.BrushOf(rgbCols[i]), null, new Point(kx, by + barH / 2), 6, 6);
                    }
                    dc.DrawText(RenderKit.Text(rgbVals[i] >= 0 ? $"{rgbVals[i]}%" : "--", 10,
                        rgbVals[i] >= 0 ? pal.Text : pal.TextTertiary, true), new Point(bx + bw + 8, sy + 3));
                    bars[i] = SafeRect(bx, by - 10, bw, barH + 20);
                }
                ScreenRgbBars[s.Id] = bars;
                ry += 3 * 30;

                // 重置颜色（放在 RGB 滑条之后，不和色温行的「自动色温」开关抢位置）
                var resetBtn = Button(x + cardPad + iconBox + iconGap, ry - 2, "重置颜色", true);
                ScreenColorResetButtons[s.Id] = resetBtn;
                ry += 38;
            }

            // 状态行 + 右侧动作（参考图：左"已读取当前设置"，右是动作按钮）
            bool pausedNow = paused.Count > 0;
            string rawMsg = pausedNow
                ? "写入已暂停：显示器未确认目标值 · 检查连接线与 DDC/CI"
                : string.IsNullOrEmpty(s.Message) ? (s.ValuesLoaded ? "已读取当前设置" : "正在读取…") : s.Message;
            Color mc = pausedNow ? pal.Warning
                : (rawMsg.Contains("失败") || rawMsg.Contains("超时") || rawMsg.StartsWith("亮度：")) ? pal.Warning : pal.TextTertiary;
            double right = x + w - cardPad;
            if (pausedNow)
            {
                var rb = Button(right - 84, ry - 4, "允许重试", true, tint: pal.Warning);
                ScreenRetryButtons[s.Id] = rb; right = rb.X - 10;
            }
            else if (setting?.Brightness is { } pb0)
            {
                var rb = Button(right - 84, ry - 4, "恢复预设", true);
                ScreenPresetRestoreButtons[s.Id] = rb; right = rb.X - 6;
                var pt = RenderKit.Text($"{I18n.T("预设")} {pb0:F0}%", 9.5, pal.TextTertiary);
                right -= pt.WidthIncludingTrailingWhitespace;
                dc.DrawText(pt, new Point(right, ry + 1));
            }
            dc.DrawText(RenderKit.Trimmed(LocalizeScreenStatus(rawMsg), 10, mc, Math.Max(40, right - (x + cardPad + iconBox + iconGap) - 10), false),
                new Point(x + cardPad + iconBox + iconGap, ry + 1));
            ry += 30;

            // 「设置与预设」折叠行（参考图：› 设置与预设）
            var chevron = RenderKit.Text(settingsOpen ? "⌄" : "›", 13, pal.Accent, true);
            dc.DrawText(chevron, new Point(x + cardPad + 3, ry));
            dc.DrawText(RenderKit.Text("设置与预设", 11, pal.TextDim), new Point(x + cardPad + iconBox + iconGap - 2, ry + 3));
            ScreenSettingsRows[s.Id] = SafeRect(x + 4, ry - 6, w - 8, 28);
            ry += 30;

            if (settingsOpen)
            {
                double lx = x + cardPad + iconBox + iconGap;

                // 预设：保存 / 更新
                dc.DrawText(RenderKit.Text("预设", 10, pal.TextTertiary), new Point(lx, ry + 4));
                var saveBtn = Button(lx + 64, ry - 1, setting?.Brightness is null ? "保存当前为预设" : "更新预设", s.ValuesLoaded);
                ScreenPresetSaveButtons[s.Id] = saveBtn;
                var tip = RenderKit.Trimmed(I18n.T("保存亮度 / 对比度 / 音量的当前设备值"), 9.5, pal.TextTertiary,
                    Math.Max(20, x + w - cardPad - saveBtn.Right - 10), false);
                dc.DrawText(tip, new Point(saveBtn.Right + 10, ry + 4));
                ry += 32;
            }

            y = cy + ScreenCardHeight(s, hasBuiltinScreen) + cardGap;
        }

        // ---------- 收尾：跟随状态 + 窗口底部说明（对齐参考图最下方那行灰字）----------
        if (!string.IsNullOrEmpty(AutoFollowStatus))
        {
            var st = RenderKit.Trimmed(LocalizeAutoFollowStatus(AutoFollowStatus), 9.5, pal.TextTertiary, w, false);
            dc.DrawText(st, new Point(x, y + 2));
            y += 16;
        }
        var hint = RenderKit.Trimmed(I18n.T("亮度拖动即生效；对比度、音量同样即时生效。外接屏需在显示器菜单中开启 DDC/CI。"), 9.5, pal.TextTertiary, w, false);
        dc.DrawText(hint, new Point(x, y + 4));
        ScreensFooterHint = SafeRect(x, y, w, 18);
    }

    private static string LocalizeScreenStatus(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return raw;
        string direct = I18n.T(raw);
        if (direct != raw || I18n.Current == AppLanguage.ZhCn) return direct;
        string[] parts = raw.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        string sep = I18n.Current == AppLanguage.En ? ": " : "：";
        for (int i = 0; i < parts.Length; i++)
        {
            string p = parts[i].Trim();
            string tp = I18n.T(p);
            if (tp == p)
            {
                int colon = p.IndexOf('：');
                if (colon > 0 && colon < p.Length - 1)
                {
                    string lhs = p[..colon];
                    string rhs = p[(colon + 1)..];
                    string withColon = lhs + "：";
                    string tlhs = I18n.T(withColon);
                    tp = tlhs != withColon
                        ? tlhs + I18n.T(rhs)
                        : $"{I18n.T(lhs)}{sep}{I18n.T(rhs)}";
                }
            }
            parts[i] = tp;
        }
        return string.Join(" · ", parts);
    }

    private static string LocalizeAutoFollowStatus(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return raw;
        string direct = I18n.T(raw);
        if (direct != raw || I18n.Current == AppLanguage.ZhCn) return direct;
        const string pausePrefix = "自动亮度有屏暂停：";
        if (raw.StartsWith(pausePrefix, StringComparison.Ordinal))
        {
            string[] items = raw[pausePrefix.Length..].Split('；', StringSplitOptions.RemoveEmptyEntries);
            string sep = I18n.Current == AppLanguage.En ? ": " : "：";
            for (int i = 0; i < items.Length; i++)
            {
                int colon = items[i].IndexOf('：');
                if (colon > 0 && colon < items[i].Length - 1)
                    items[i] = $"{items[i][..colon]}{sep}{I18n.T(items[i][(colon + 1)..])}";
            }
            return I18n.T(pausePrefix) + string.Join(I18n.Current == AppLanguage.En ? "; " : "；", items);
        }
        int cIdx = raw.IndexOf('：');
        if (cIdx > 0 && cIdx < raw.Length - 1)
        {
            string withColon = raw[..(cIdx + 1)];
            string tlhs = I18n.T(withColon);
            if (tlhs != withColon)
                return tlhs + I18n.T(raw[(cIdx + 1)..]);
        }
        return direct;
    }

    /// <summary>

    /// <summary>
    /// 色温档位标签。显示器厂商的预设索引含义各不相同（实测 DELL U3225QE 有效索引为
    /// 1/4/5/6/8/9/11/12，其中 12 = 用户自定义），没有统一标准，所以**不编造**色温名称，
    /// 只标出「用户」（我们手动调色的那一档）和其余的编号档。
    /// </summary>
    private static string PresetLabel(int preset, bool selected) => preset == 12 ? "用户" : $"档 {preset}";

    /// <summary>
    /// 屏幕页实际内容高度——展开面板高度按它算，不写死。
    /// 组成：顶部提示（无内建屏时 20）+ 内建屏顶栏（有内建屏时 34+10 / 已关闭 56+10）
    ///      + 每张卡片（内建 68 / 外接 150）+ 间距 10 + 底部状态行 20。
    /// </summary>
    /// <summary>
    /// 屏幕页实际内容高度——展开面板高度按它算，不写死。
    /// 必须和 DrawScreensPage 的排布**逐项一致**（常量同名同值）：
    ///   卡片头 38 + 每个控制行 34 + 状态行 30 + 折叠行 30 (+ 展开区 64) + 上下内边距。
    /// </summary>
    public double MeasureScreensHeight()
    {
        const double cardPad = 16, cardGap = 12, rowH = 34;
        if (Screens.Count == 0 && !BuiltinOff) return 60;
        double h = 0;
        bool hasBuiltin = Screens.Any(s => s.Builtin);
        if (hasBuiltin || BuiltinOff) h += cardPad + 38 + 2 + (hasBuiltin ? rowH : 0) + 24 + cardPad + cardGap;   // 笔记本屏幕卡（含上下 cardPad）
        foreach (var s in Screens)
        {
            if (s.Builtin) continue;                                    // 已并入笔记本屏幕卡
            h += ExternalScreenCardHeight(s, hasBuiltin) + cardGap;
        }
        if (!string.IsNullOrEmpty(AutoFollowStatus)) h += 16;
        return h + 22;
    }

}
