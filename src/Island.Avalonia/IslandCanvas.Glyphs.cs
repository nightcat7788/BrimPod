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
    // ============ 胶囊监控图标（12×12 单位矢量，描边式） ============
    // 用 StreamGeometry 自绘而非 emoji：跨机型字体一致、可随数值分级配色。
    private enum Glyph { Cpu, Gpu, Mem, Down, Up, Battery, Disk, Ssd, Thermo, Ping, Spark,
                         // 天气（时钟视图用，矢量绘制不用 emoji——emoji 各系统渲染不一致）
                         Sun, Cloud, Rain, Snow, Fog, Bolt,
                         // 显示器控制页的行首图标（描边式，对齐参考界面 LunarCN 的行图标）
                         SunLine, Contrast, Speaker, Laptop,
                         // 颜色设置：红 / 绿 / 蓝增益
                         RgbRed, RgbGreen, RgbBlue,
                         // 剪贴板（收起态显示条数，对齐 BrimDeck 的收件箱图标）
                         ClipBox }

    /// <summary>在 (x,cy) 处画一枚 12×12 图标，返回其宽度（恒 12）。</summary>
    private readonly double[] _curveBuf = new double[96];
    // ---- 图标预构建缓存（性能优化）----
    // 几何与颜色无关，仅按 Glyph 缓存（总计约 25 项，永不膨胀），描边复用 RenderKit.PenOf。
    private static readonly Dictionary<Glyph, (Geometry stroke, Geometry fill)> _iconCache = new();


    /// <summary>把一个图标的描边段和填充形状构建成两个独立 Geometry（基准 12×12）。
    /// 填充形状用 RectangleGeometry / EllipseGeometry（原生支持圆角和椭圆），描边段用 StreamGeometry。</summary>
    private static (Geometry stroke, Geometry fill) BuildIcon(Glyph g)
    {
        var stroke = new StreamGeometry();
        var fills = new StreamGeometry();
        using (var sctx = stroke.Open())
        using (var fctx = fills.Open())
        {
            void Begin(double x, double y) => sctx.BeginFigure(new Point(x, y), false);
            void Line(double x, double y) => sctx.LineTo(new Point(x, y));
            void End() => sctx.EndFigure(false);
            void Box(double x, double y, double w, double h, double r = 0)   // 描边矩形
            {
                if (r <= 0)
                {
                    sctx.BeginFigure(new Point(x, y), false);
                    sctx.LineTo(new Point(x + w, y)); sctx.LineTo(new Point(x + w, y + h)); sctx.LineTo(new Point(x, y + h));
                    sctx.EndFigure(true);
                }
                else
                {
                    // 圆角矩形路径：四段弧
                    var rr = new Rect(x, y, w, h);
                    sctx.BeginFigure(new Point(rr.X + r, rr.Y), false);
                    sctx.LineTo(new Point(rr.Right - r, rr.Y));
                    sctx.ArcTo(new Point(rr.Right, rr.Y + r), new Size(r, r), 0, false, SweepDirection.Clockwise);
                    sctx.LineTo(new Point(rr.Right, rr.Bottom - r));
                    sctx.ArcTo(new Point(rr.Right - r, rr.Bottom), new Size(r, r), 0, false, SweepDirection.Clockwise);
                    sctx.LineTo(new Point(rr.X + r, rr.Bottom));
                    sctx.ArcTo(new Point(rr.X, rr.Bottom - r), new Size(r, r), 0, false, SweepDirection.Clockwise);
                    sctx.LineTo(new Point(rr.X, rr.Y + r));
                    sctx.ArcTo(new Point(rr.X + r, rr.Y), new Size(r, r), 0, false, SweepDirection.Clockwise);
                    sctx.EndFigure(true);
                }
            }
            // 填充形状也用 StreamGeometry 画（不用 GeometryGroup）：GeometryGroup 依赖平台实现，
            // 缓存跨次复用时可能不画出来（实测天气图标整个不显示）。统一成路径最稳。
            void FRect(double x, double y, double w, double h, double r = 0)   // 填充矩形（r>0 圆角）
            {
                if (r <= 0)
                {
                    fctx.BeginFigure(new Point(x, y), true);
                    fctx.LineTo(new Point(x + w, y)); fctx.LineTo(new Point(x + w, y + h)); fctx.LineTo(new Point(x, y + h));
                    fctx.EndFigure(true);
                }
                else
                {
                    var rr = new Rect(x, y, w, h);
                    fctx.BeginFigure(new Point(rr.X + r, rr.Y), true);
                    fctx.LineTo(new Point(rr.Right - r, rr.Y));
                    fctx.ArcTo(new Point(rr.Right, rr.Y + r), new Size(r, r), 0, false, SweepDirection.Clockwise);
                    fctx.LineTo(new Point(rr.Right, rr.Bottom - r));
                    fctx.ArcTo(new Point(rr.Right - r, rr.Bottom), new Size(r, r), 0, false, SweepDirection.Clockwise);
                    fctx.LineTo(new Point(rr.X + r, rr.Bottom));
                    fctx.ArcTo(new Point(rr.X, rr.Bottom - r), new Size(r, r), 0, false, SweepDirection.Clockwise);
                    fctx.LineTo(new Point(rr.X, rr.Y + r));
                    fctx.ArcTo(new Point(rr.X + r, rr.Y), new Size(r, r), 0, false, SweepDirection.Clockwise);
                    fctx.EndFigure(true);
                }
            }
            void FPoly(params (double x, double y)[] pts)                       // 填充多边形（不用弧，避开自相交抵消）
            {
                if (pts.Length == 0) return;
                fctx.BeginFigure(new Point(pts[0].x, pts[0].y), true);
                for (int i = 1; i < pts.Length; i++) fctx.LineTo(new Point(pts[i].x, pts[i].y));
                fctx.EndFigure(true);
            }
            void FEllipse(double cx, double cy, double rx, double ry)           // 填充椭圆（两段弧）
            {
                fctx.BeginFigure(new Point(cx + rx, cy), true);
                fctx.ArcTo(new Point(cx - rx, cy), new Size(rx, ry), 0, true, SweepDirection.Clockwise);
                fctx.ArcTo(new Point(cx + rx, cy), new Size(rx, ry), 0, true, SweepDirection.Clockwise);
                fctx.EndFigure(true);
            }

            switch (g)
            {
                case Glyph.Cpu:
                    Box(3, 3, 6, 6);
                    FEllipse(6, 6, 1.4, 1.4);
                    foreach (var (ax, ay, bx, by) in new[] { (5.0, 1, 5, 3), (7, 1, 7, 3), (5, 9, 5, 11), (7, 9, 7, 11),
                                                              (1, 5, 3, 5), (1, 7, 3, 7), (9, 5, 11, 5), (9, 7, 11, 7) })
                    { Begin(ax, ay); Line(bx, by); End(); }
                    break;
                case Glyph.Gpu:
                    // 简化成与其它资源图标同风格的**几何形**：
                    // 原来「方框 + 圆 + 三条辐射线」细节太多，缩到 11px 后糊成一团（看着像摄像头）。
                    // 现在用「双层方框 + 中心点」，与 CPU 的方框、SSD 的格子同一套语言。
                    Box(2.2, 2.2, 7.6, 7.6, 1.4);
                    FRect(3.8, 3.8, 4.4, 4.4);
                    FEllipse(6, 6, 1.1, 1.1);
                    break;
                case Glyph.Mem:
                    Box(1, 4, 10, 4);
                    for (int i = 0; i < 4; i++) { Begin(2.5 + i * 2.2, 8); Line(2.5 + i * 2.2, 10); End(); }
                    break;
                case Glyph.Down:
                    Begin(6, 1); Line(6, 10); End();
                    Begin(2.5, 6.5); Line(6, 10); Line(9.5, 6.5); End();
                    break;
                case Glyph.Up:
                    Begin(6, 11); Line(6, 2); End();
                    Begin(2.5, 5.5); Line(6, 2); Line(9.5, 5.5); End();
                    break;
                case Glyph.Battery:
                    Box(1, 3, 9, 6);
                    FRect(10, 5, 1.5, 2);
                    FRect(2.2, 4.2, 4, 3.6);
                    break;
                case Glyph.Disk:
                    Begin(1, 3); Line(11, 3); End();
                    Begin(1, 3); Line(1, 9); End();
                    Begin(11, 3); Line(11, 9); End();
                    Begin(1, 9); Line(11, 9); End();
                    Begin(1, 6); Line(11, 6); End();
                    break;
                case Glyph.Ssd:
                    Box(0.8, 3, 10.4, 6, 1);
                    FRect(2, 4.2, 2.4, 3.6);
                    FRect(5.1, 4.2, 2.4, 3.6);
                    Begin(8.9, 4.4); Line(8.9, 7.6); End();
                    Begin(10.3, 4.4); Line(10.3, 7.6); End();
                    break;
                case Glyph.Thermo:
                    Box(4.3, 0.8, 3.4, 7, 1.5);
                    FRect(5.2, 3.2, 1.6, 4.4);
                    FEllipse(6, 9, 2.7, 2.5);
                    break;
                case Glyph.Ping:
                    Begin(1, 9); Line(2.2, 9); End();
                    Begin(4, 7.5); Line(5.5, 6); End();
                    Begin(7, 5); Line(8.5, 3.5); End();
                    Begin(10, 2.5); Line(11, 1.5); End();
                    break;
                case Glyph.Spark:
                    Begin(6, 1); Line(6, 4); End();
                    Begin(6, 8); Line(6, 11); End();
                    Begin(1, 6); Line(4, 6); End();
                    Begin(8, 6); Line(11, 6); End();
                    FEllipse(6, 6, 1.4, 1.4);
                    break;
                // ---- 天气图标 ----
                case Glyph.Sun:   // 太阳：实心圆 + 8 道短光芒
                    {
                        var pts = new (double, double)[14];
                        for (int i = 0; i < 14; i++)
                        { double a = i * Math.PI * 2 / 14; pts[i] = (6 + Math.Cos(a) * 2.6, 6 + Math.Sin(a) * 2.6); }
                        FPoly(pts);
                    }
                    for (int i = 0; i < 8; i++)
                    {
                        double a = i * Math.PI / 4;
                        double c1 = Math.Cos(a), s1 = Math.Sin(a);
                        Begin(6 + c1 * 4.2, 6 + s1 * 4.2); Line(6 + c1 * 5.6, 6 + s1 * 5.6); End();
                    }
                    break;
                case Glyph.Cloud: // 云：多边形拼的云团（不用弧：弧在 NonZero 下会自相抵消）
                    FPoly((3.2, 5.2), (5.0, 5.2), (5.6, 4.4), (7.0, 4.4), (7.8, 5.3), (9.4, 5.3), (9.4, 8.4), (3.2, 8.4));
                    break;
                case Glyph.Rain:  // 云 + 三条雨线
                    FPoly((3.2, 6.0), (5.0, 6.0), (5.6, 5.2), (7.0, 5.2), (7.8, 6.1), (9.4, 6.1), (9.4, 8.6), (3.2, 8.6));
                    for (int i = 0; i < 3; i++)
                    { double rx = 4.2 + i * 2.0; Begin(rx, 9.4); Line(rx - 0.8, 11.2); End(); }
                    break;
                case Glyph.Snow: // 云 + 三个雪花点
                    FPoly((3.2, 6.0), (5.0, 6.0), (5.6, 5.2), (7.0, 5.2), (7.8, 6.1), (9.4, 6.1), (9.4, 8.6), (3.2, 8.6));
                    FPoly((3.2, 10.2), (4.0, 10.2), (4.0, 11.2), (3.2, 11.2));
                    FPoly((5.7, 10.8), (6.5, 10.8), (6.5, 11.6), (5.7, 11.6));
                    FPoly((8.2, 10.2), (9.0, 10.2), (9.0, 11.2), (8.2, 11.2));
                    break;
                case Glyph.Fog:  // 云 + 三条雾线
                    FPoly((3.2, 6.8), (5.0, 6.8), (5.6, 6.0), (7.0, 6.0), (7.8, 6.9), (9.4, 6.9), (9.4, 8.8), (3.2, 8.8));
                    for (int i = 0; i < 3; i++)
                    { double yy = 9.6 + i * 0.8; Begin(3.2, yy); Line(9.2, yy); End(); }
                    break;
                case Glyph.Bolt: // 闪电
                    sctx.BeginFigure(new Point(7.2, 1.0), false);
                    sctx.LineTo(new Point(3.4, 6.8)); sctx.LineTo(new Point(6.2, 6.8)); sctx.LineTo(new Point(4.8, 11.0));
                    sctx.LineTo(new Point(8.6, 5.2)); sctx.LineTo(new Point(5.8, 5.2)); sctx.EndFigure(true);
                    break;
                case Glyph.SunLine: // 亮度：空心圆 + 8 道光芒（描边，比实心 Sun 更轻，适合做行首图标）
                    // 圆 = 两段 180° 弧（不能写起点=终点的一段整圆，那样画不出来）
                    sctx.BeginFigure(new Point(8.4, 6), false);
                    sctx.ArcTo(new Point(3.6, 6), new Size(2.4, 2.4), 0, false, SweepDirection.Clockwise);
                    sctx.ArcTo(new Point(8.4, 6), new Size(2.4, 2.4), 0, false, SweepDirection.Clockwise);
                    sctx.EndFigure(false);
                    for (int i = 0; i < 8; i++)
                    {
                        double a = i * Math.PI / 4, c1 = Math.Cos(a), s1 = Math.Sin(a);
                        Begin(6 + c1 * 3.6, 6 + s1 * 3.6); Line(6 + c1 * 4.9, 6 + s1 * 4.9); End();
                    }
                    break;
                case Glyph.Contrast: // 对比度：描边圆 + 右半实心
                    sctx.BeginFigure(new Point(9.6, 6), false);
                    sctx.ArcTo(new Point(2.4, 6), new Size(3.6, 3.6), 0, false, SweepDirection.Clockwise);
                    sctx.ArcTo(new Point(9.6, 6), new Size(3.6, 3.6), 0, false, SweepDirection.Clockwise);
                    sctx.EndFigure(false);
                    {
                        // 右半圆填充：从顶点沿右侧到 底点，再用直径闭合
                        var pts = new List<(double, double)>();
                        for (int i = 0; i <= 12; i++)
                        { double a = -Math.PI / 2 + i * Math.PI / 12; pts.Add((6 + Math.Cos(a) * 3.3, 6 + Math.Sin(a) * 3.3)); }
                        FPoly(pts.ToArray());
                    }
                    break;
                case Glyph.Speaker: // 音量：喇叭 + 一道声波
                    sctx.BeginFigure(new Point(1.6, 4.4), false);
                    sctx.LineTo(new Point(3.8, 4.4)); sctx.LineTo(new Point(6.6, 2.2));
                    sctx.LineTo(new Point(6.6, 9.8)); sctx.LineTo(new Point(3.8, 7.6));
                    sctx.LineTo(new Point(1.6, 7.6)); sctx.EndFigure(true);
                    {
                        // 声波弧：用折线近似一段圆弧（圆心 (7.2,6) 半径 2.8，-50°..50°）
                        var pts = new List<(double, double)>();
                        for (int i = 0; i <= 8; i++)
                        { double a = -50 * Math.PI / 180 + i * (100 * Math.PI / 180) / 8; pts.Add((7.2 + Math.Cos(a) * 2.8, 6 + Math.Sin(a) * 2.8)); }
                        Begin(pts[0].Item1, pts[0].Item2);
                        for (int i = 1; i < pts.Count; i++) Line(pts[i].Item1, pts[i].Item2);
                        End();
                    }
                    break;
                case Glyph.ClipBox:  // 剪贴板：盒子 + 上方小夹子
                    Box(1.6, 3.2, 8.8, 7.6, 1.2);
                    Begin(4.2, 3.2); Line(4.2, 1.8); Line(7.8, 1.8); Line(7.8, 3.2); End();
                    break;
                case Glyph.RgbRed:   // 红增益：实心圆点
                    FEllipse(6, 6, 3.6, 3.6);
                    break;
                case Glyph.RgbGreen: // 绿增益
                    FEllipse(6, 6, 3.6, 3.6);
                    break;
                case Glyph.RgbBlue:  // 蓝增益
                    FEllipse(6, 6, 3.6, 3.6);
                    break;
                case Glyph.Laptop: // 笔记本：屏幕 + 底座
                    Box(2.4, 2.2, 7.2, 5.2, 0.8);
                    Begin(1.2, 9.4); Line(10.8, 9.4); End();
                    Begin(3.6, 8.2); Line(3.6, 9.4); End();
                    Begin(8.4, 8.2); Line(8.4, 9.4); End();
                    break;
            }
        }
        return (stroke, fills);
    }

    /// </summary>
    private static void DrawTrashIcon(DrawingContext dc, Palette pal, double x, double cy)
    {
        var pen = RenderKit.PenOf(pal.TextDim, 1.2, 0.9);
        // 桶盖：横线
        dc.DrawLine(pen, new Point(x - 5, cy - 3.5), new Point(x + 5, cy - 3.5));
        // 提手：短竖 + 顶横
        dc.DrawLine(pen, new Point(x - 2, cy - 3.5), new Point(x - 2, cy - 5));
        dc.DrawLine(pen, new Point(x - 2, cy - 5), new Point(x + 2, cy - 5));
        dc.DrawLine(pen, new Point(x + 2, cy - 5), new Point(x + 2, cy - 3.5));
        // 桶身：上宽下窄的梯形 + 两条竖纹
        dc.DrawLine(pen, new Point(x - 4, cy - 1.5), new Point(x - 3, cy + 4.5));
        dc.DrawLine(pen, new Point(x + 4, cy - 1.5), new Point(x + 3, cy + 4.5));
        dc.DrawLine(pen, new Point(x - 3, cy + 4.5), new Point(x + 3, cy + 4.5));
        dc.DrawLine(pen, new Point(x - 1.2, cy - 1), new Point(x - 1, cy + 3));
        dc.DrawLine(pen, new Point(x + 1.2, cy - 1), new Point(x + 1, cy + 3));
    }

    /// <summary>在 (x,cy) 处画一枚 12×12 图标，返回其宽度（恒 12×scale）。几何按 Glyph 单例缓存。</summary>
    private static double DrawIcon(DrawingContext dc, Glyph g, double x, double cy, Color color, double scale = 1.0)
    {
        if (!_iconCache.TryGetValue(g, out var geos)) _iconCache[g] = geos = BuildIcon(g);
        using (dc.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(x, cy - 6 * scale)))
        {
            if (geos.stroke.Bounds.Width > 0 && geos.stroke.Bounds.Height > 0) dc.DrawGeometry(null, RenderKit.PenOf(color, 1.3 * scale), geos.stroke);
            if (geos.fill.Bounds.Width > 0 && geos.fill.Bounds.Height > 0) dc.DrawGeometry(RenderKit.BrushOf(color), null, geos.fill);
        }
        return 12 * scale;
    }

}
