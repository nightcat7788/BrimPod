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
    }
}
