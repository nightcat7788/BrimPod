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
    }
}
