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
    // ==================== 二级子视图：宠物伙伴（互动舞台 + 好感进度 + 动作 + 配饰 + 外观配色） ====================

    private void DrawPetCompanionView(DrawingContext dc, Palette pal, double W, double H, double ppd)
    {
        var snap = PetState;
        int level = Math.Max(1, snap.Level);
        int span = Math.Max(1, snap.LevelSpan);
        double radBtn = pal.SquareCorners ? 3 : 7;
        double topY = 1;
        const double topH = 24;

        // 1. 顶栏：← 返回 ｜ 宠物伙伴 ｜ 右侧放到桌面/收回灵动岛按钮 + 当前心情徽章
        string backText = $"← {I18n.T("返回")}";
        var backFt = RenderKit.Text(backText, 9.5, _hoverPetBtn == "back" ? pal.Text : pal.TextDim, _hoverPetBtn == "back", ppd, translate: false);
        double backW = Math.Clamp(backFt.WidthIncludingTrailingWhitespace + 14, 52, 92);
        _petBackBtnRect = DrawDetailPillButton(dc, pal, backText, 0, topY, backW, 22, false, _hoverPetBtn == "back", pal.Accent, radBtn, ppd);

        var titleFt = RenderKit.Text("宠物伙伴", 11.2, pal.Text, true, ppd);
        dc.DrawText(titleFt, new Point(_petBackBtnRect.Right + 9, topY + (22 - titleFt.Height) / 2));

        string detachText = I18n.T(PetDetached ? "收回灵动岛" : "放到桌面");
        var detachFt = RenderKit.Trimmed(detachText, 9.2, pal.Text, Math.Max(64, W * 0.30), true, ppd);
        double detachW = Math.Clamp(detachFt.WidthIncludingTrailingWhitespace + 16, 68, Math.Max(68, W * 0.32));
        _petDetachBtnRect = DrawDetailPillButton(dc, pal, detachText, W - detachW, topY, detachW, 22,
            PetDetached, _hoverPetBtn == "detach", pal.Accent, radBtn, ppd);

        string moodLabel = I18n.T(PetCompanionCatalog.GetMoodLabel(snap.EffectiveMood));
        double moodAvail = Math.Max(48, _petDetachBtnRect.X - (_petBackBtnRect.Right + titleFt.WidthIncludingTrailingWhitespace + 22));
        var moodFt = RenderKit.Trimmed(moodLabel, 9.0, pal.Accent, Math.Min(moodAvail, Math.Max(48, W * 0.28)), true, ppd);
        double moodW = moodFt.WidthIncludingTrailingWhitespace + 14;
        if (moodW <= moodAvail + 12)
        {
            var moodRect = RenderKit.SafeRect(_petDetachBtnRect.X - 6 - moodW, topY + 1, moodW, 20);
            dc.DrawRoundedRectangle(RenderKit.Faint(pal.Accent, pal.IsDark ? 0.18 : 0.12),
                RenderKit.PenOf(pal.Accent, 0.75, 0.45), moodRect, radBtn, radBtn);
            dc.DrawText(moodFt, new Point(moodRect.X + 7, moodRect.Y + (moodRect.Height - moodFt.Height) / 2 - 0.2));
        }

        // 2. 双栏主体：左栏互动舞台 + 好感统计，右栏互动动作 / 配饰网格 / 外观配色
        const double colGap = 8;
        const double cardGap = 7;
        double bodyY = topY + topH + 5;
        double bodyH = Math.Max(180, H - bodyY - 2);
        double leftW = Math.Floor(W * 0.44);
        double rightX = leftW + colGap;
        double rightW = Math.Max(140, W - rightX);

        var leftCard = RenderKit.SafeRect(0, bodyY, leftW, bodyH);
        DrawCard(dc, leftCard, pal);
        DrawPetStageCard(dc, pal, snap, level, span, leftCard, radBtn, ppd);

        double actH = 66;
        double styleH = 74;
        double accH = Math.Max(90, bodyH - actH - styleH - cardGap * 2);
        var actCard = RenderKit.SafeRect(rightX, bodyY, rightW, actH);
        var accCard = RenderKit.SafeRect(rightX, actCard.Bottom + cardGap, rightW, accH);
        var styleCard = RenderKit.SafeRect(rightX, accCard.Bottom + cardGap, rightW, Math.Max(58, bodyY + bodyH - (accCard.Bottom + cardGap)));

        DrawCard(dc, actCard, pal);
        DrawCard(dc, accCard, pal);
        DrawCard(dc, styleCard, pal);

        DrawPetActionsCard(dc, pal, actCard, radBtn, ppd);
        DrawPetAccessoriesCard(dc, pal, level, accCard, radBtn, ppd);
        DrawPetAppearanceCard(dc, pal, styleCard, radBtn, ppd);
    }

    private void DrawPetStageCard(DrawingContext dc, Palette pal, PetStateSnapshot snap, int level, int span,
        Rect card, double radBtn, double ppd)
    {
        const double pad = 10;
        double x0 = card.X + pad;
        double iw = Math.Max(60, card.Width - pad * 2);
        double y = card.Y + 9;

        // 顶部等级胶囊 + 今日陪伴时长
        string lvStr = $"Lv.{level}";
        var lvFt = RenderKit.Text(lvStr, 9.5, pal.Accent, true, ppd, translate: false);
        double lvW = lvFt.WidthIncludingTrailingWhitespace + 12;
        var lvRect = RenderKit.SafeRect(x0, y, lvW, 18);
        dc.DrawRoundedRectangle(RenderKit.Faint(pal.Accent, pal.IsDark ? 0.22 : 0.14),
            RenderKit.PenOf(pal.Accent, 0.8, 0.5), lvRect, radBtn, radBtn);
        dc.DrawText(lvFt, new Point(lvRect.X + 6, lvRect.Y + (18 - lvFt.Height) / 2 - 0.2));

        string todayMinStr = I18n.T($"已陪伴 {snap.TodayCompanionMinutes} 分钟");
        var minFt = RenderKit.Trimmed(todayMinStr, 8.8, pal.TextDim, Math.Max(30, card.Right - pad - (lvRect.Right + 6)), false, ppd);
        dc.DrawText(minFt, new Point(card.Right - pad - minFt.WidthIncludingTrailingWhitespace, y + (18 - minFt.Height) / 2));

        // 底部预留亲密度进度条与互动计数区
        const double footerH = 44;
        double stageTop = y + 23;
        double stageBottom = card.Bottom - footerH - 8;
        double stageH = Math.Max(74, stageBottom - stageTop);
        _petStageRect = RenderKit.SafeRect(x0, stageTop, iw, stageH);

        double stageRad = pal.SquareCorners ? 3 : 10;
        dc.DrawRoundedRectangle(
            RenderKit.Faint(pal.Surface, pal.IsDark ? 0.68 : 0.78),
            RenderKit.PenOf(_hoverPetStage ? pal.Accent : pal.Track, _hoverPetStage ? 0.95 : 0.75, _hoverPetStage ? 0.6 : 0.55),
            _petStageRect, stageRad, stageRad);

        // 柔和舞台中心底晕
        double petCx = _petStageRect.X + _petStageRect.Width * 0.5;
        double petCy = _petStageRect.Y + _petStageRect.Height * 0.52;
        dc.DrawEllipse(RenderKit.Faint(pal.Accent, pal.IsDark ? 0.10 : 0.08), null,
            new Point(petCx, petCy), Math.Min(iw * 0.34, 54), Math.Min(stageH * 0.32, 38));

        // 瞬态轻语气泡 或 已在桌面悬浮状态徽章（舞台上方居中）
        if (snap.Bubble.Active && !string.IsNullOrWhiteSpace(snap.Bubble.Text))
        {
            double bAlpha = Math.Clamp(snap.Bubble.RemainingSeconds / 0.25, 0.0, 1.0);
            var bCol = Color.FromArgb((byte)(255 * bAlpha), pal.Text.R, pal.Text.G, pal.Text.B);
            var bFt = RenderKit.Trimmed(I18n.T(snap.Bubble.Text), 9.0, bCol, Math.Max(40, iw - 24), true, ppd);
            double bw = Math.Min(iw - 12, bFt.WidthIncludingTrailingWhitespace + 14);
            var bRect = RenderKit.SafeRect(petCx - bw * 0.5, _petStageRect.Y + 6, bw, 18);
            dc.DrawRoundedRectangle(RenderKit.Faint(pal.SurfaceAlt, 0.94 * bAlpha),
                RenderKit.PenOf(pal.Accent, 0.8, 0.5 * bAlpha), bRect, pal.SquareCorners ? 3 : 9, pal.SquareCorners ? 3 : 9);
            dc.DrawText(bFt, new Point(bRect.X + (bRect.Width - bFt.WidthIncludingTrailingWhitespace) * 0.5,
                bRect.Y + (bRect.Height - bFt.Height) * 0.5 - 0.2));
        }
        else if (PetDetached)
        {
            var badgeFt = RenderKit.Trimmed(I18n.T("已在桌面悬浮"), 8.8, pal.Accent, Math.Max(40, iw - 24), true, ppd);
            double bw = Math.Min(iw - 12, badgeFt.WidthIncludingTrailingWhitespace + 14);
            var bRect = RenderKit.SafeRect(petCx - bw * 0.5, _petStageRect.Y + 6, bw, 18);
            dc.DrawRoundedRectangle(RenderKit.Faint(pal.Accent, pal.IsDark ? 0.20 : 0.13),
                RenderKit.PenOf(pal.Accent, 0.8, 0.55), bRect, pal.SquareCorners ? 3 : 9, pal.SquareCorners ? 3 : 9);
            dc.DrawText(badgeFt, new Point(bRect.X + (bRect.Width - badgeFt.WidthIncludingTrailingWhitespace) * 0.5,
                bRect.Y + (bRect.Height - badgeFt.Height) * 0.5 - 0.2));
        }

        // 大号实时可互动宠物预览
        _previewPet.Style = PetStyle;
        _previewPet.ColorTheme = PetColor;
        _previewPet.SurfaceColor = pal.Surface;
        _previewPet.AccentColor = pal.Accent;
        _previewPet.CompanionMood = string.IsNullOrEmpty(snap.EffectiveMood) ? null : snap.EffectiveMood;
        _previewPet.EffectiveAccessory = string.IsNullOrEmpty(snap.EffectiveAccessory) ? "none" : snap.EffectiveAccessory;
        _previewPet.PurrIntensity = snap.PurrIntensity;
        _previewPet.CelebrateIntensity = snap.CelebrateIntensity;
        _previewPet.PeekIntensity = snap.PeekIntensity;
        double previewScale = Math.Clamp(Math.Min(iw, stageH) / 68.0, 1.25, 1.85);
        _previewPet.Draw(dc, petCx, petCy, previewScale, PetDetached ? 0.65 : 1.0, _petStageLook, _hoverPetStage);

        // 舞台底部提示语
        string stageHint = PetDetached ? I18n.T("已在桌面悬浮") : I18n.T("拖出宠物或点击放到桌面");
        var hintFt = RenderKit.Trimmed(stageHint, 8.3, pal.TextTertiary, Math.Max(40, iw - 12), false, ppd);
        dc.DrawText(hintFt, new Point(petCx - hintFt.WidthIncludingTrailingWhitespace * 0.5, _petStageRect.Bottom - hintFt.Height - 5));

        // 底部亲密度进度条与今日互动统计
        double fy = _petStageRect.Bottom + 8;
        var affLbl = RenderKit.Text("亲密度", 9.5, pal.TextDim, true, ppd);
        dc.DrawText(affLbl, new Point(x0, fy));

        string progText = snap.IsMaxLevel ? I18n.T("已满级") : $"{snap.LevelProgress}/{span}";
        var progFt = RenderKit.Text(progText, 9.2, snap.IsMaxLevel ? DownTint(pal) : pal.Accent, true, ppd, translate: false);
        dc.DrawText(progFt, new Point(card.Right - pad - progFt.WidthIncludingTrailingWhitespace, fy));

        double barY = fy + 15;
        double barRad = pal.SquareCorners ? 1.5 : 3.0;
        dc.DrawRoundedRectangle(RenderKit.Faint(pal.Track, 0.72), null, RenderKit.SafeRect(x0, barY, iw, 5.5), barRad, barRad);
        double pct = snap.IsMaxLevel ? 1.0 : Math.Clamp(snap.LevelProgress / (double)span, 0.0, 1.0);
        if (pct > 0.005)
        {
            dc.DrawRoundedRectangle(RenderKit.BrushOf(snap.IsMaxLevel ? DownTint(pal) : pal.Accent), null,
                RenderKit.SafeRect(x0, barY, Math.Max(5.5, iw * pct), 5.5), barRad, barRad);
        }

        string statStr = $"{I18n.T($"{snap.TodayInteractions} 次互动")} · {I18n.T("累计轻抚")} {snap.TotalPets}";
        var statFt = RenderKit.Trimmed(statStr, 8.6, pal.TextTertiary, iw, false, ppd);
        dc.DrawText(statFt, new Point(x0, barY + 9));
    }

    private void DrawPetActionsCard(DrawingContext dc, Palette pal, Rect card, double radBtn, double ppd)
    {
        const double pad = 10;
        double x0 = card.X + pad;
        double iw = Math.Max(60, card.Width - pad * 2);
        double y = card.Y + 8;

        dc.DrawRoundedRectangle(RenderKit.BrushOf(pal.Accent), null, RenderKit.SafeRect(x0, y + 2, 3, 10), 1.5, 1.5);
        var hdr = RenderKit.Text("今日互动", 10.2, pal.Text, true, ppd);
        dc.DrawText(hdr, new Point(x0 + 7, y));

        double btnY = y + 21;
        const double gap = 6;
        double btnW = Math.Max(36, (iw - gap * 2) / 3.0);
        double btnH = Math.Clamp(card.Bottom - btnY - 9, 24, 30);

        (string Key, string Label, Color Tint)[] actions =
        {
            ("act0", $"♥ {I18n.T("摸摸头")}", GpuTint(pal)),
            ("act1", $"✦ {I18n.T("投喂零食")}", PowerTint(pal)),
            ("act2", $"♪ {I18n.T("逗一逗")}", pal.Accent),
        };
        for (int i = 0; i < 3; i++)
        {
            double bx = x0 + i * (btnW + gap);
            bool hov = _hoverPetBtn == actions[i].Key;
            var rect = RenderKit.SafeRect(bx, btnY, btnW, btnH);
            _petActionRects[i] = rect;
            dc.DrawRoundedRectangle(
                RenderKit.Faint(actions[i].Tint, hov ? (pal.IsDark ? 0.28 : 0.20) : (pal.IsDark ? 0.14 : 0.10)),
                RenderKit.PenOf(actions[i].Tint, hov ? 1.0 : 0.8, hov ? 0.82 : 0.45),
                rect, radBtn, radBtn);
            var ft = RenderKit.Trimmed(actions[i].Label, 9.5, hov ? pal.Text : actions[i].Tint, Math.Max(20, btnW - 8), true, ppd);
            dc.DrawText(ft, new Point(rect.X + (rect.Width - ft.WidthIncludingTrailingWhitespace) * 0.5,
                rect.Y + (rect.Height - ft.Height) * 0.5 - 0.2));
        }
    }

    private void DrawPetAccessoriesCard(DrawingContext dc, Palette pal, int level, Rect card, double radBtn, double ppd)
    {
        const double pad = 10;
        double x0 = card.X + pad;
        double iw = Math.Max(60, card.Width - pad * 2);
        double y = card.Y + 8;

        dc.DrawRoundedRectangle(RenderKit.BrushOf(pal.Accent), null, RenderKit.SafeRect(x0, y + 2, 3, 10), 1.5, 1.5);
        var hdr = RenderKit.Text("配饰", 10.2, pal.Text, true, ppd);
        dc.DrawText(hdr, new Point(x0 + 7, y));

        if (PetCompanionCatalog.TryGetAccessory(ConfiguredPetAccessory, out var cfgInfo))
        {
            var curFt = RenderKit.Trimmed(I18n.T(cfgInfo.Label), 8.8, pal.Accent, Math.Max(40, iw * 0.55), true, ppd);
            dc.DrawText(curFt, new Point(card.Right - pad - curFt.WidthIncludingTrailingWhitespace, y + 1));
        }

        double gridY = y + 20;
        double gridH = Math.Max(56, card.Bottom - gridY - 9);
        const int cols = 4, rows = 2;
        const double gapX = 5, gapY = 5;
        double cellW = Math.Max(28, (iw - gapX * (cols - 1)) / cols);
        double cellH = Math.Max(24, (gridH - gapY * (rows - 1)) / rows);

        for (int i = 0; i < PetAccessoryOrder.Length && i < _petAccRects.Length; i++)
        {
            string id = PetAccessoryOrder[i];
            PetCompanionCatalog.TryGetAccessory(id, out var info);
            bool unlocked = level >= info.UnlockLevel;
            bool selected = string.Equals(ConfiguredPetAccessory, id, StringComparison.OrdinalIgnoreCase);
            bool hov = _hoverPetBtn == $"acc{i}";

            int r = i / cols, c = i % cols;
            var rect = RenderKit.SafeRect(x0 + c * (cellW + gapX), gridY + r * (cellH + gapY), cellW, cellH);
            _petAccRects[i] = rect;

            if (!unlocked)
            {
                dc.DrawRoundedRectangle(RenderKit.Faint(pal.Surface, pal.IsDark ? 0.35 : 0.48),
                    RenderKit.PenOf(pal.Track, 0.7, 0.35), rect, radBtn, radBtn);
                var nameFt = RenderKit.Trimmed(I18n.T(info.Label), 8.8, pal.TextTertiary, Math.Max(18, cellW - 6), false, ppd);
                var lockFt = RenderKit.Trimmed(I18n.T($"Lv.{info.UnlockLevel} 解锁"), 7.8, pal.TextTertiary, Math.Max(18, cellW - 6), false, ppd);
                double stackH = nameFt.Height + lockFt.Height + 1;
                double sy = rect.Y + (rect.Height - stackH) * 0.5;
                dc.DrawText(nameFt, new Point(rect.X + (rect.Width - nameFt.WidthIncludingTrailingWhitespace) * 0.5, sy));
                dc.DrawText(lockFt, new Point(rect.X + (rect.Width - lockFt.WidthIncludingTrailingWhitespace) * 0.5, sy + nameFt.Height + 1));
            }
            else
            {
                var bg = selected
                    ? RenderKit.Faint(pal.Accent, pal.IsDark ? 0.28 : 0.18)
                    : (hov ? RenderKit.Faint(pal.Text, pal.IsDark ? 0.12 : 0.08) : RenderKit.Faint(pal.Surface, pal.IsDark ? 0.62 : 0.75));
                var border = selected
                    ? RenderKit.PenOf(pal.Accent, 1.0, 0.85)
                    : (hov ? RenderKit.PenOf(pal.Accent, 0.85, 0.55) : RenderKit.PenOf(pal.Track, 0.75, 0.55));
                dc.DrawRoundedRectangle(bg, border, rect, radBtn, radBtn);
                var nameFt = RenderKit.Trimmed(I18n.T(info.Label), 9.0, selected || hov ? pal.Text : pal.TextDim, Math.Max(18, cellW - 6), selected || hov, ppd);
                dc.DrawText(nameFt, new Point(rect.X + (rect.Width - nameFt.WidthIncludingTrailingWhitespace) * 0.5,
                    rect.Y + (rect.Height - nameFt.Height) * 0.5 - 0.2));
            }
        }
    }

    private void DrawPetAppearanceCard(DrawingContext dc, Palette pal, Rect card, double radBtn, double ppd)
    {
        const double pad = 10;
        double x0 = card.X + pad;
        double iw = Math.Max(60, card.Width - pad * 2);
        double y = card.Y + 7;

        dc.DrawRoundedRectangle(RenderKit.BrushOf(pal.Accent), null, RenderKit.SafeRect(x0, y + 2, 3, 10), 1.5, 1.5);
        var hdr = RenderKit.Text("外观与配色", 10.0, pal.Text, true, ppd);
        dc.DrawText(hdr, new Point(x0 + 7, y));

        double rowY = y + 18;
        double rowH = 21;
        double cyclerW = Math.Clamp(iw * 0.56, 118, 172);
        double cyclerX = card.Right - pad - cyclerW;
        double lblMaxW = Math.Max(40, cyclerX - x0 - 6);

        // 行 1：款式切换
        var styleLbl = RenderKit.Trimmed(I18n.T("小形象款式"), 9.2, pal.TextDim, lblMaxW, false, ppd);
        dc.DrawText(styleLbl, new Point(x0, rowY + (rowH - styleLbl.Height) * 0.5));
        _petStylePrevRect = DrawDetailPillButton(dc, pal, "‹", cyclerX, rowY, 22, rowH, false, _hoverPetBtn == "style_prev", pal.Accent, radBtn, ppd);
        _petStyleNextRect = DrawDetailPillButton(dc, pal, "›", card.Right - pad - 22, rowY, 22, rowH, false, _hoverPetBtn == "style_next", pal.Accent, radBtn, ppd);

        int sIdx = Array.FindIndex(PetStyleItems, it => string.Equals(it.Id, PetStyle, StringComparison.Ordinal));
        string styleName = I18n.T(sIdx >= 0 ? PetStyleItems[sIdx].Label : "经典双眼");
        double valBoxX = _petStylePrevRect.Right + 4;
        double valBoxW = Math.Max(28, _petStyleNextRect.X - 4 - valBoxX);
        var valRect1 = RenderKit.SafeRect(valBoxX, rowY, valBoxW, rowH);
        dc.DrawRoundedRectangle(RenderKit.Faint(pal.Surface, pal.IsDark ? 0.62 : 0.78), RenderKit.PenOf(pal.Track, 0.7, 0.5), valRect1, radBtn, radBtn);
        var svFt = RenderKit.Trimmed(styleName, 9.0, pal.Text, Math.Max(20, valBoxW - 10), true, ppd);
        dc.DrawText(svFt, new Point(valRect1.X + (valRect1.Width - svFt.WidthIncludingTrailingWhitespace) * 0.5,
            valRect1.Y + (valRect1.Height - svFt.Height) * 0.5 - 0.2));

        // 行 2：配色切换
        double row2Y = rowY + rowH + 5;
        var colorLbl = RenderKit.Trimmed(I18n.T("小形象配色"), 9.2, pal.TextDim, lblMaxW, false, ppd);
        dc.DrawText(colorLbl, new Point(x0, row2Y + (rowH - colorLbl.Height) * 0.5));
        _petColorPrevRect = DrawDetailPillButton(dc, pal, "‹", cyclerX, row2Y, 22, rowH, false, _hoverPetBtn == "color_prev", pal.Accent, radBtn, ppd);
        _petColorNextRect = DrawDetailPillButton(dc, pal, "›", card.Right - pad - 22, row2Y, 22, rowH, false, _hoverPetBtn == "color_next", pal.Accent, radBtn, ppd);

        int cIdx = Array.FindIndex(PetColorItems, it => string.Equals(it.Id, PetColor, StringComparison.Ordinal));
        var cItem = cIdx >= 0 ? PetColorItems[cIdx] : PetColorItems[0];
        var valRect2 = RenderKit.SafeRect(valBoxX, row2Y, valBoxW, rowH);
        dc.DrawRoundedRectangle(RenderKit.Faint(pal.Surface, pal.IsDark ? 0.62 : 0.78), RenderKit.PenOf(pal.Track, 0.7, 0.5), valRect2, radBtn, radBtn);
        Color swatch = cItem.Id == "accent" ? pal.Accent : cItem.Swatch;
        var cvFt = RenderKit.Trimmed(I18n.T(cItem.Label), 9.0, pal.Text, Math.Max(20, valBoxW - 22), true, ppd);
        double contentW = 8 + 5 + cvFt.WidthIncludingTrailingWhitespace;
        double startX = valRect2.X + Math.Max(5, (valRect2.Width - contentW) * 0.5);
        dc.DrawEllipse(RenderKit.BrushOf(swatch), RenderKit.PenOf(pal.Rim, 0.6, 0.6), new Point(startX + 4, valRect2.Y + rowH * 0.5), 3.6, 3.6);
        dc.DrawText(cvFt, new Point(startX + 12, valRect2.Y + (valRect2.Height - cvFt.Height) * 0.5 - 0.2));
    }
}
