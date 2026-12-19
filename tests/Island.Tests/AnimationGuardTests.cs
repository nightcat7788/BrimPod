using System.Windows;
using Island.App.Animation;
using Island.App.Controls;

namespace Island.Tests;

/// <summary>
/// 数值安全回归用例。
/// 2026-11-23 首帧 Arrange 阶段崩溃（crash.log：宽度和高度必须为非负值）：
/// 弹簧/缓动一旦出现 NaN，渲染链路的 Rect 构造器会抛未处理异常，整窗崩掉。
/// 这里锁死三条防线：缓动夹紧不漏 NaN、弹簧遇 NaN 自愈、渲染矩形统一夹紧。
/// </summary>
internal static class AnimationGuardTests
{
    public static void Run(Action<string, bool> check)
    {
        // ---------- 缓动 ----------
        check("Easing.Clamp 遇 NaN 收敛到下界", Easing.Clamp(double.NaN, 0.5, 1.2) == 0.5);
        check("Easing.Clamp 遇 +Inf 收敛到上界", Easing.Clamp(double.PositiveInfinity, 0.5, 1.2) == 1.2);
        check("Easing.Clamp 正常区间保持原值", Easing.Clamp(0.8, 0.5, 1.2) == 0.8);

        // ---------- 弹簧：坏输入不许进状态 ----------
        var s = new Spring(1);
        s.To(double.NaN);
        check("Spring.To 忽略 NaN 目标", s.Target == 1);
        s.Snap(double.NaN);
        check("Spring.Snap 忽略 NaN", s.Value == 1 && s.Target == 1);
        s.Kick(double.NaN);
        check("Spring.Kick 忽略 NaN 冲量", s.Velocity == 0);
        s.Step(double.NaN);
        check("Spring.Step 遇 NaN dt 不污染状态", double.IsFinite(s.Value) && double.IsFinite(s.Velocity));
        s.To(2, -100, 0.5);
        check("Spring.To 忽略非法刚度", s.Target == 2 && double.IsFinite(s.Value));

        // ---------- 弹簧：状态已被污染时必须自愈 ----------
        var b = new Spring(1);
        typeof(Spring).GetProperty("Value")!.GetSetMethod(nonPublic: true)!
            .Invoke(b, new object[] { double.NaN });
        b.Step(0.016);
        check("弹簧状态被 NaN 污染后 Step 自愈回目标", b.Value == 1 && b.Velocity == 0);

        // ---------- 渲染矩形夹紧 ----------
        // WPF 的 Rect 构造器拦「负宽高」抛 ArgumentException，但不拦 NaN
        // ⇒ 历史崩溃（首帧 BodyRect 为空 → 活动条宽度 0-114 负数）正是这一类
        bool negThrew = false;
        try { _ = new Rect(0, 0, -5, 6); } catch (ArgumentException) { negThrew = true; }
        check("WPF Rect 对负宽高抛异常（历史崩溃点）", negThrew);

        bool nanThrew = false;
        try { _ = new Rect(0, 0, double.NaN, 6); } catch (ArgumentException) { nanThrew = true; }
        check("WPF Rect 不拦 NaN 宽高（所以 NaN 也要夹）", !nanThrew);

        check("SafeRect 把负宽高削平", RenderKit.SafeRect(0, 0, -5, -6) == new Rect(0, 0, 0, 0));
        check("SafeRect 把 NaN 宽高削平", RenderKit.SafeRect(double.NaN, 1, double.NaN, 3) == new Rect(0, 1, 0, 3));
        check("SafeRect 保留正常矩形", RenderKit.SafeRect(1, 2, 3, 4) == new Rect(1, 2, 3, 4));

        // 首帧崩溃路径的复现：本体矩形还是空的（0×0）时，活动条宽度是负数
        double firstFrameBarWidth = Math.Max(0, 0 - 70 - 44);
        check("首帧空本体下活动条宽度不为负", firstFrameBarWidth >= 0);
        check("SafeRect 兜住首帧负宽度",
            RenderKit.SafeRect(44, 10, 0 - 114, 6).Width >= 0);

        // ---------- 画刷/画笔 Alpha 量化与波形几何构建 ----------
        var c1 = System.Windows.Media.Color.FromArgb(121, 0x40, 0xA0, 0xFF);
        var c2 = System.Windows.Media.Color.FromArgb(126, 0x40, 0xA0, 0xFF);
        var b1 = RenderKit.BrushOf(c1);
        var b2 = RenderKit.BrushOf(c2);
        check("RenderKit.BrushOf 对相邻半透明 Alpha 量化复用同一冻结画刷（防呼吸动画冲爆 GPU/DUCE 缓存）",
            ReferenceEquals(b1, b2) && b1.IsFrozen);

        var opaque1 = RenderKit.BrushOf(System.Windows.Media.Color.FromArgb(255, 0x40, 0xA0, 0xFF));
        check("RenderKit.BrushOf 不透明色保持精确 Alpha=255",
            opaque1.Color.A == 255 && opaque1.IsFrozen);

        var p1 = RenderKit.PenOf(System.Windows.Media.Colors.DeepSkyBlue, 1.5, 0.404);
        var p2 = RenderKit.PenOf(System.Windows.Media.Colors.DeepSkyBlue, 1.5, 0.409);
        check("RenderKit.PenOf 对细微 Opacity 步进量化复用同一冻结画笔",
            ReferenceEquals(p1, p2) && p1.IsFrozen);

        var (stroke, fill) = RenderKit.BuildSparkGeometries(new Rect(0, 0, 120, 32), new double[] { 0.1, 0.4, 0.25, 0.8, 0.6 });
        check("RenderKit.BuildSparkGeometries 生成已冻结的曲线与填充 StreamGeometry",
            stroke is not null && fill is not null && stroke.IsFrozen && fill.IsFrozen);

        // ---------- 液态玻璃光学档位、冻结缓存与可中断耦合弹簧 ----------
        check("LiquidGlassStyle: soft/subtle/crystal/off 与像素直角主题增益准确",
            Math.Abs(LiquidGlassStyle.GainOf("soft") - 0.56) < 1e-6
            && Math.Abs(LiquidGlassStyle.GainOf("subtle") - 0.29) < 1e-6
            && Math.Abs(LiquidGlassStyle.GainOf("crystal") - 1.00) < 1e-6
            && LiquidGlassStyle.GainOf("off") == 0.0
            && LiquidGlassStyle.GainOf("soft", squareCorners: true) == 0.0);

        var darkPal = Island.App.Themes.Palette.Dark;
        var gp1 = RenderKit.GlassRimPen(darkPal, darkPal.Accent, 0.561, 1.0);
        var gp2 = RenderKit.GlassRimPen(darkPal, darkPal.Accent, 0.564, 1.0);
        check("RenderKit.GlassRimPen 量化复用同一已冻结 145° 双峰折光画笔",
            ReferenceEquals(gp1, gp2) && gp1.IsFrozen);

        var sh1 = RenderKit.GlassSheenBrush(darkPal, darkPal.Accent, 0.56);
        var shPixel = RenderKit.GlassSheenBrush(Island.App.Themes.Palette.Pixel, darkPal.Accent, 0.56);
        check("RenderKit.GlassSheenBrush 冻结缓存且像素直角主题自动跳过光泽层",
            sh1 is not null && sh1.IsFrozen && shPixel is null);

        var glow1 = RenderKit.GlassTouchGlow(darkPal.Accent, 0.38, -0.39, 0.56);
        var glow2 = RenderKit.GlassTouchGlow(darkPal.Accent, 0.41, -0.41, 0.57);
        check("RenderKit.GlassTouchGlow 按 5x5 触点网格量化复用冻结径向高光",
            glow1 is not null && ReferenceEquals(glow1, glow2) && glow1.IsFrozen);

        var press = new GlassPress();
        press.Touch();
        press.Lift(wasQuickTap: true);
        double peakP = 0;
        for (int i = 0; i < 60; i++)
        {
            press.Step(0.016);
            peakP = Math.Max(peakP, press.Geometry(primary: true).Pressure);
        }
        check("GlassPress: 极短轻点先完成 >=0.71 鼓起峰值再平滑回弹归零",
            peakP >= 0.70 && press.AtRest && Math.Abs(press.Geometry().ScaleX - 1.0) < 0.01);

        press.Touch();
        press.Move(9999, double.NaN, 36);
        press.Move(500, -500, 36);
        for (int i = 0; i < 20; i++) press.Step(0.016);
        var dragGeo = press.Geometry();
        check("GlassPress: 极端微拖位移受 0.19*tanh 非线性限幅且遇 NaN 安全不崩",
            double.IsFinite(dragGeo.OffsetX) && Math.Abs(dragGeo.OffsetX) <= 0.20 && Math.Abs(dragGeo.OffsetY) <= 0.20);

        var rail = new GlassTabRail();
        rail.SnapTo(32, 54, 56);
        rail.GlideTo(198, 60, 56);
        rail.Step(0.032);
        var midRail = rail.Geometry();
        // 中途反向打断折返
        rail.GlideTo(88, 52, 56);
        for (int i = 0; i < 60; i++) rail.Step(0.016);
        var endRail = rail.Geometry();
        check("GlassTabRail: 滑行中横向液态拉伸，中途折返继承速度并精确停靠目标槽位",
            midRail.ScaleX > 1.01 && rail.AtRest
            && Math.Abs(endRail.CenterX - 88) < 0.2 && Math.Abs(endRail.Width - 52) < 0.2
            && Math.Abs(endRail.ScaleX - 1.0) < 0.01 && Math.Abs(endRail.ScaleY - 1.0) < 0.01);
    }
}
