using Island.Core.Monitoring;

namespace Island.Tests;

internal static class DockDragTests
{
    public static void Run(Action<string, bool> check)
    {
        check("Dock 拖动：距离使用欧氏距离而非曼哈顿距离",
            Math.Abs(DockDragPolicy.Distance(0, 0, 3, 4) - 5) < 1e-9);
        check("Dock 拖动：小于 4 DIP 仍是点击，达到 4 DIP 才起拖",
            !DockDragPolicy.ShouldStart(10, 10, 13.99, 10)
            && DockDragPolicy.ShouldStart(10, 10, 14, 10));
        check("Dock 拖动：整条拖动中、已按下拖动键、按住 Alt 这三种情况都不触发悬停展开，其余情况照常",
            !DockDragPolicy.SuppressHoverOpen(false, false, false)
            && DockDragPolicy.SuppressHoverOpen(true, false, false)
            && DockDragPolicy.SuppressHoverOpen(false, true, false)
            && DockDragPolicy.SuppressHoverOpen(false, false, true));

        check("Dock 吸附：上边缘保持水平中心",
            DockDragPolicy.SnapToNearestEdge(500, 10, 0, 0, 1000, 800) is { Edge: "top", PosAlongEdge: 0.5 });
        check("Dock 吸附：右边缘保持垂直中心",
            DockDragPolicy.SnapToNearestEdge(990, 400, 0, 0, 1000, 800) is { Edge: "right", PosAlongEdge: 0.5 });
        check("Dock 吸附：下边缘保持水平中心",
            DockDragPolicy.SnapToNearestEdge(500, 790, 0, 0, 1000, 800) is { Edge: "bottom", PosAlongEdge: 0.5 });

        var left = DockDragPolicy.SnapToNearestEdge(10, 200, 0, 0, 1000, 800);
        check("Dock 吸附：左边缘保存沿边归一化位置",
            left.Edge == "left" && Math.Abs(left.PosAlongEdge - 0.25) < 1e-9);
        check("Dock 吸附：越界位置先钳制，比例保留安全边界",
            DockDragPolicy.SnapToNearestEdge(-100, -100, 0, 0, 1000, 800).PosAlongEdge == 0.02);
        check("Dock 吸附：非法工作区返回顶部中心而不是 NaN",
            DockDragPolicy.SnapToNearestEdge(double.NaN, 0, 0, 0, 0, 0) is { Edge: "top", PosAlongEdge: 0.5 });

        check("Dock 吸附：按本体半宽留边，拖到屏幕角上整条胶囊仍在屏幕内",
            DockDragPolicy.SnapToNearestEdge(-80, -80, 0, 0, 1000, 800, marginX: 211, marginY: 27) is { Edge: "top", PosAlongEdge: 0.211 }
            && DockDragPolicy.SnapToNearestEdge(1080, -80, 0, 0, 1000, 800, marginX: 211, marginY: 27) is { Edge: "top", PosAlongEdge: 0.789 });
        check("Dock 吸附：左右停靠按本体半高留边，选边仍按实际松手位置",
            DockDragPolicy.SnapToNearestEdge(995, 10, 0, 0, 1000, 800, marginX: 211, marginY: 27) is { Edge: "right", PosAlongEdge: 0.03375 });
        check("Dock 吸附：留边超过工作区一半时退回中线，非法留边按 0 处理",
            DockDragPolicy.SnapToNearestEdge(-80, -80, 0, 0, 1000, 800, marginX: 600, marginY: 600).PosAlongEdge == 0.5
            && DockDragPolicy.SnapToNearestEdge(-80, -80, 0, 0, 1000, 800, double.NaN, double.PositiveInfinity) is { Edge: "top", PosAlongEdge: 0.02 });

        // 模拟 macOS 连续两帧拖动（起拖窗位 500、抓取相对窗位 100）：
        // 第 1 帧屏幕指针 620（相对 500 为 120）→ 窗位 520；
        // 第 2 帧屏幕指针 621（相对新窗位 520 为 101）→ 窗位 521（不能弹回 501）。
        var (x1, y1) = DockDragPolicy.StepWindowPosition(500, 10, pointerX: 120, pointerY: 25, grabPointerX: 100, grabPointerY: 20);
        var (x2, y2) = DockDragPolicy.StepWindowPosition(x1, y1, pointerX: 101, pointerY: 21, grabPointerX: 100, grabPointerY: 20);
        check("Dock 拖动：逐帧相对当前窗位累加位移，连续拖动不回弹闪动",
            x1 == 520 && y1 == 15 && x2 == 521 && y2 == 16);

        RunFreeDropSnapTests(check);
        RunFreeBoundsTests(check);
        RunExpandedDropRoundTripTests(check);
        RunDefensiveAndI18nTests(check);
    }

    private static void RunFreeDropSnapTests(Action<string, bool> check)
    {
        // 1920x1080 工作区，宽胶囊 400x40
        var topExact = DockDragPolicy.ResolveDropPlacement(960, 44, 400, 40, 0, 0, 1920, 1080); // outerTop = 24
        var topOutside = DockDragPolicy.ResolveDropPlacement(960, 44.1, 400, 40, 0, 0, 1920, 1080); // outerTop = 24.1
        check("自由拖放：顶部外边缘 <= 24 DIP 磁吸 top，> 24 DIP 进入 free 模式",
            topExact.Edge == "top" && Math.Abs(topExact.PosAlongEdge - 0.5) < 1e-9
            && topExact.FreePosX is >= 0 and <= 1 && topExact.FreePosY is >= 0 and <= 1
            && topOutside.Edge == "free"
            && Math.Abs(topOutside.FreePosX - 0.5) < 1e-9
            && Math.Abs(topOutside.FreePosY - 44.1 / 1080.0) < 1e-9);

        // 宽胶囊靠近左边（外左边距 10 <= 24，外顶边距 80 > 24）：虽然中心距顶(100)小于距左(210)，仍必须按外边缘吸附 left
        var wideLeft = DockDragPolicy.ResolveDropPlacement(210, 100, 400, 40, 0, 0, 1920, 1080);
        var wideRight = DockDragPolicy.ResolveDropPlacement(1710, 100, 400, 40, 0, 0, 1920, 1080);
        var bottomSnap = DockDragPolicy.ResolveDropPlacement(960, 1045, 400, 40, 0, 0, 1920, 1080); // outerBottom = 1065, dist = 15
        check("自由拖放：宽胶囊按四条外边缘判定 24 DIP 磁吸（左/右/下准确命中）",
            wideLeft.Edge == "left" && Math.Abs(wideLeft.PosAlongEdge - 100.0 / 1080.0) < 1e-9
            && wideRight.Edge == "right" && Math.Abs(wideRight.PosAlongEdge - 100.0 / 1080.0) < 1e-9
            && bottomSnap.Edge == "bottom" && Math.Abs(bottomSnap.PosAlongEdge - 0.5) < 1e-9);

        // 拖出边界外（外边缘距离为负数）同样触发磁吸，且沿边比例与自由坐标均安全夹紧
        var pastLeft = DockDragPolicy.ResolveDropPlacement(-50, 540, 400, 40, 0, 0, 1920, 1080);
        var pastBottom = DockDragPolicy.ResolveDropPlacement(960, 1120, 400, 40, 0, 0, 1920, 1080);
        check("自由拖放：越过边界（负外边距）同样磁吸且沿边与自由坐标在安全区间",
            pastLeft.Edge == "left" && Math.Abs(pastLeft.PosAlongEdge - 0.5) < 1e-9
            && pastLeft.FreePosX >= (200.0 + 6.0) / 1920.0 - 1e-9
            && pastBottom.Edge == "bottom" && Math.Abs(pastBottom.PosAlongEdge - 0.5) < 1e-9
            && pastBottom.FreePosY <= (1080.0 - 20.0 - 6.0) / 1080.0 + 1e-9);

        // 屏幕中心自由停放（支持负坐标副屏）
        var midFree = DockDragPolicy.ResolveDropPlacement(-960, 640, 300, 36, -1920, 100, 1920, 1080);
        check("自由拖放：副屏中心停放返回 free 及精确归一化坐标",
            midFree.Edge == "free"
            && Math.Abs(midFree.FreePosX - 0.5) < 1e-9
            && Math.Abs(midFree.FreePosY - 0.5) < 1e-9);
    }

    private static void RunFreeBoundsTests(Action<string, bool> check)
    {
        // 上半屏（<= 50%）：锁顶边向下展开
        var upperCollapsed = DockDragPolicy.ComputeFreeBodyBounds(0.5, 0.25, 300, 36, 36, 0, 0, 1920, 1080, padDip: 6);
        var upperExpanded = DockDragPolicy.ComputeFreeBodyBounds(0.5, 0.25, 540, 340, 36, 0, 0, 1920, 1080, padDip: 6);
        var midExpanded = DockDragPolicy.ComputeFreeBodyBounds(0.5, 0.5, 540, 340, 36, 0, 0, 1920, 1080, padDip: 6);
        check("自由悬浮布局：上半屏与中线锁顶边向下展开，收起态中心精确落在锚点",
            !upperCollapsed.ExpandsUpward && !upperExpanded.ExpandsUpward && !midExpanded.ExpandsUpward
            && Math.Abs((upperCollapsed.Left + upperCollapsed.Width * 0.5) - 960) < 1e-9
            && Math.Abs((upperCollapsed.Top + upperCollapsed.Height * 0.5) - 270) < 1e-9
            && Math.Abs(upperExpanded.Top - upperCollapsed.Top) < 1e-9
            && Math.Abs((upperExpanded.Left + upperExpanded.Width * 0.5) - 960) < 1e-9);

        // 下半屏（> 50%）：锁底边向上展开
        var lowerCollapsed = DockDragPolicy.ComputeFreeBodyBounds(0.5, 0.8, 300, 36, 36, 0, 0, 1920, 1080, padDip: 6);
        var lowerExpanded = DockDragPolicy.ComputeFreeBodyBounds(0.5, 0.8, 540, 340, 36, 0, 0, 1920, 1080, padDip: 6);
        check("自由悬浮布局：下半屏锁底边向上展开，收起态中心精确落在锚点",
            lowerCollapsed.ExpandsUpward && lowerExpanded.ExpandsUpward
            && Math.Abs((lowerCollapsed.Left + lowerCollapsed.Width * 0.5) - 960) < 1e-9
            && Math.Abs((lowerCollapsed.Top + lowerCollapsed.Height * 0.5) - 864) < 1e-9
            && Math.Abs((lowerExpanded.Top + lowerExpanded.Height) - (lowerCollapsed.Top + lowerCollapsed.Height)) < 1e-9);

        // 四角极限位置展开：严格夹紧在 [workLeft+pad, workRight-bodyW-pad] / [workTop+pad, workBottom-bodyH-pad] 内绝不出屏
        var topLeftExp = DockDragPolicy.ComputeFreeBodyBounds(0.01, 0.02, 540, 340, 36, 100, 50, 1280, 720, padDip: 6);
        var botRightExp = DockDragPolicy.ComputeFreeBodyBounds(0.99, 0.98, 540, 340, 36, 100, 50, 1280, 720, padDip: 6);
        check("自由悬浮布局：靠近屏幕四角展开时严格夹紧在工作区安全留白内，永不出屏",
            topLeftExp.Left >= 106 - 1e-9 && topLeftExp.Left + topLeftExp.Width <= 1380 - 6 + 1e-9
            && topLeftExp.Top >= 56 - 1e-9 && topLeftExp.Top + topLeftExp.Height <= 770 - 6 + 1e-9
            && botRightExp.Left >= 106 - 1e-9 && botRightExp.Left + botRightExp.Width <= 1380 - 6 + 1e-9
            && botRightExp.Top >= 56 - 1e-9 && botRightExp.Top + botRightExp.Height <= 770 - 6 + 1e-9
            && !topLeftExp.ExpandsUpward && botRightExp.ExpandsUpward);
    }

    private static void RunExpandedDropRoundTripTests(Action<string, bool> check)
    {
        const double ew = 540, eh = 340, cw = 300, refH = 36, pad = 6;

        // 上半屏展开面板拖放 → 往返 ComputeFreeBodyBounds 零跳变
        var upDrop = DockDragPolicy.ResolveExpandedDropPlacement(
            expandedLeft: 420, expandedTop: 120, ew, eh, cw, refH,
            workLeft: 0, workTop: 0, workWidth: 1920, workHeight: 1080, padDip: pad);
        var upRestored = DockDragPolicy.ComputeFreeBodyBounds(
            upDrop.FreePosX, upDrop.FreePosY, ew, eh, refH, 0, 0, 1920, 1080, padDip: pad);
        var upCollapsed = DockDragPolicy.ComputeFreeBodyBounds(
            upDrop.FreePosX, upDrop.FreePosY, cw, refH, refH, 0, 0, 1920, 1080, padDip: pad);
        check("展开态拖放：上半屏松手反推自由锚点，往返还原坐标零跳变且收起对齐顶边",
            upDrop.Edge == "free" && !upRestored.ExpandsUpward
            && Math.Abs(upRestored.Left - 420) < 1e-9
            && Math.Abs(upRestored.Top - 120) < 1e-9
            && Math.Abs(upCollapsed.Top - 120) < 1e-9
            && Math.Abs((upCollapsed.Left + cw * 0.5) - (420 + ew * 0.5)) < 1e-9);

        // 下半屏展开面板拖放 → 往返 ComputeFreeBodyBounds 零跳变（含副屏负偏移）
        var dnDrop = DockDragPolicy.ResolveExpandedDropPlacement(
            expandedLeft: -1300, expandedTop: 620, ew, eh, cw, refH,
            workLeft: -1920, workTop: 0, workWidth: 1920, workHeight: 1080, padDip: pad);
        var dnRestored = DockDragPolicy.ComputeFreeBodyBounds(
            dnDrop.FreePosX, dnDrop.FreePosY, ew, eh, refH, -1920, 0, 1920, 1080, padDip: pad);
        var dnCollapsed = DockDragPolicy.ComputeFreeBodyBounds(
            dnDrop.FreePosX, dnDrop.FreePosY, cw, refH, refH, -1920, 0, 1920, 1080, padDip: pad);
        check("展开态拖放：下半屏松手反推底边自由锚点，往返还原坐标零跳变且收起对齐底边",
            dnDrop.Edge == "free" && dnRestored.ExpandsUpward
            && Math.Abs(dnRestored.Left - (-1300)) < 1e-9
            && Math.Abs(dnRestored.Top - 620) < 1e-9
            && Math.Abs((dnCollapsed.Top + refH) - (620 + eh)) < 1e-9
            && Math.Abs((dnCollapsed.Left + cw * 0.5) - (-1300 + ew * 0.5)) < 1e-9);

        // 展开面板外边缘 <= 24 DIP 同样四边磁吸
        var snapTop = DockDragPolicy.ResolveExpandedDropPlacement(690, 18, ew, eh, cw, refH, 0, 0, 1920, 1080);
        var snapRight = DockDragPolicy.ResolveExpandedDropPlacement(1360, 200, ew, eh, cw, refH, 0, 0, 1920, 1080); // distRight = 20
        var snapBottom = DockDragPolicy.ResolveExpandedDropPlacement(690, 720, ew, eh, cw, refH, 0, 0, 1920, 1080); // distBottom = 20
        var snapLeft = DockDragPolicy.ResolveExpandedDropPlacement(20, 200, ew, eh, cw, refH, 0, 0, 1920, 1080); // distLeft = 20
        check("展开态拖放：展开面板四条外边缘 <= 24 DIP 时准确磁吸对应边缘",
            snapTop.Edge == "top"
            && snapRight.Edge == "right"
            && snapBottom.Edge == "bottom"
            && snapLeft.Edge == "left");
    }

    private static void RunDefensiveAndI18nTests(Action<string, bool> check)
    {
        var badDrop = DockDragPolicy.ResolveDropPlacement(double.NaN, double.PositiveInfinity, -10, double.NaN, 0, 0, 0, -5);
        var badExpDrop = DockDragPolicy.ResolveExpandedDropPlacement(double.NaN, 0, 540, 340, 300, 36, 0, 0, 0, 0);
        var badBounds = DockDragPolicy.ComputeFreeBodyBounds(double.NaN, double.NegativeInfinity, 540, 340, double.NaN, 0, 0, 1920, 1080);
        var oversized = DockDragPolicy.ComputeFreeBodyBounds(0.5, 0.5, 2200, 1400, 36, 0, 0, 1920, 1080);
        check("自由拖放防御：NaN/Infinity/零工作区/超大尺寸均返回有限安全值不抛异常",
            badDrop.Edge == "top" && double.IsFinite(badDrop.PosAlongEdge) && double.IsFinite(badDrop.FreePosX) && double.IsFinite(badDrop.FreePosY)
            && badExpDrop.Edge == "top" && double.IsFinite(badExpDrop.FreePosX) && double.IsFinite(badExpDrop.FreePosY)
            && double.IsFinite(badBounds.Left) && double.IsFinite(badBounds.Top) && badBounds.Left >= 6 && badBounds.Top >= 6
            && double.IsFinite(oversized.Left) && double.IsFinite(oversized.Top) && oversized.Left == 0 && oversized.Top == 0);

        string[] keys =
        [
            "自由悬浮",
            "屏幕自由悬浮",
            "锁定当前位置",
            "锁定胶囊位置",
            "防止误触拖动移位",
            "重置位置（顶部居中）",
        ];
        try
        {
            bool allTranslated = true;
            foreach (string key in keys)
            {
                I18n.SetLanguage("en");
                string en = I18n.T(key);
                I18n.SetLanguage("ja");
                string ja = I18n.T(key);
                I18n.SetLanguage("zh-TW");
                string tw = I18n.T(key);
                if (en == key || ja == key || tw == key)
                {
                    allTranslated = false;
                    break;
                }
            }
            check("I18n: 自由拖动/锁定/重置位置 6 条核心界面词条具备完整英/日/繁译文", allTranslated);
        }
        finally
        {
            I18n.SetLanguage("auto");
        }
    }
}
