using System;

namespace Island.Core.Monitoring;

/// <summary>
/// 闭式解析二阶阻尼弹簧与「容器先于内容」动效耦合数学（参考 DotIsle motion.rs / morph_transition.rs）：
/// - 解析解在任意时间点无数值积分漂移，中途打断（Retarget）天然保持位置与速度 C¹ 连续；
/// - 单主控进度驱动透明度 / 缩放 / 位移衍生通道，避免展开过程「文字浮在未张开的容器外」；
/// - 提供超界双曲橡皮筋阻力（RubberBand）与收起态「按悬停区段直达对应页」命中映射。
/// </summary>
public struct AnalyticSpring
{
    private double _from;
    private double _to;
    private double _vel;
    private double _startSec;
    private double _omega;
    private double _zeta;

    public double Target => _to;

    public AnalyticSpring(double initial, double omega = 18.0, double zeta = 0.85, double nowSec = 0.0)
    {
        _from = _to = double.IsFinite(initial) ? initial : 0.0;
        _vel = 0.0;
        _startSec = double.IsFinite(nowSec) ? nowSec : 0.0;
        _omega = double.IsFinite(omega) && omega > 0 ? omega : 18.0;
        _zeta = double.IsFinite(zeta) && zeta >= 0.05 ? zeta : 0.85;
    }

    public (double Position, double Velocity) Sample(double nowSec)
    {
        double t = Math.Max(0.0, nowSec - _startSec);
        if (t == 0.0 || !double.IsFinite(_omega) || _omega <= 0.0)
            return (_from, _vel);

        double d = _from - _to;
        if (Math.Abs(d) < 1e-12 && Math.Abs(_vel) < 1e-12)
            return (_to, 0.0);

        double w = _omega;
        double z = Math.Max(0.05, _zeta);

        if (Math.Abs(z - 1.0) <= 1e-5)
        {
            double b = _vel + w * d;
            double e = Math.Exp(-w * t);
            return (_to + (d + b * t) * e, (_vel - w * b * t) * e);
        }

        if (z < 1.0)
        {
            double wd = w * Math.Sqrt(1.0 - z * z);
            double a = d;
            double b = (_vel + z * w * d) / wd;
            double e = Math.Exp(-z * w * t);
            double sinT = Math.Sin(wd * t);
            double cosT = Math.Cos(wd * t);
            double env = a * cosT + b * sinT;
            double pos = _to + e * env;
            double vel = e * ((-z * w * env) + (b * wd * cosT - a * wd * sinT));
            return (pos, vel);
        }

        double s = Math.Sqrt(z * z - 1.0);
        double r1 = -w * (z - s);
        double r2 = -w * (z + s);
        double denom = r1 - r2;
        if (Math.Abs(denom) < 1e-9) return (_to, 0.0);
        double c1 = (_vel - r2 * d) / denom;
        double c2 = d - c1;
        double e1 = c1 * Math.Exp(r1 * t);
        double e2 = c2 * Math.Exp(r2 * t);
        return (_to + e1 + e2, r1 * e1 + r2 * e2);
    }

    public void Retarget(double to, double nowSec, double? omega = null, double? zeta = null)
    {
        if (!double.IsFinite(to)) return;
        var (pos, vel) = Sample(nowSec);
        _from = double.IsFinite(pos) ? pos : to;
        _to = to;
        _vel = double.IsFinite(vel) ? vel : 0.0;
        _startSec = double.IsFinite(nowSec) ? nowSec : _startSec;
        if (omega is { } w && double.IsFinite(w) && w > 0) _omega = w;
        if (zeta is { } z && double.IsFinite(z) && z >= 0.05) _zeta = z;
    }

    public void Snap(double value, double nowSec)
    {
        if (!double.IsFinite(value)) return;
        _from = _to = value;
        _vel = 0.0;
        if (double.IsFinite(nowSec)) _startSec = nowSec;
    }

    public bool AtRest(double nowSec, double posEps = 0.002, double velEps = 0.01)
    {
        var (pos, vel) = Sample(nowSec);
        return Math.Abs(pos - _to) <= posEps && Math.Abs(vel) <= velEps;
    }
}

/// <summary>
/// 展开/收起衍生通道耦合：单一主进度 <c>p</c> 经 Smoothstep 映射出容器不透明度与内容渐显曲线，
/// 保证「容器先行张开、内容随后长出」，中途打断时同向/反向完全同步无跳变。
/// </summary>
public static class MotionCoupling
{
    public static double Smoothstep(double p, double edge0, double edge1)
    {
        if (!double.IsFinite(p)) return 0.0;
        double span = Math.Max(1e-6, Math.Abs(edge1 - edge0));
        double t = Math.Clamp((p - edge0) / span, 0.0, 1.0);
        return t * t * (3.0 - 2.0 * t);
    }

    /// <summary>展开面板底面透明度（p ∈ [0.14, 0.72] 迅速成形）。</summary>
    public static double CardOpacity(double p) => Smoothstep(p, 0.14, 0.72);

    /// <summary>内部控件透明度（p ∈ [0.36, 0.94]，容器过半后再渐入文字与图表）。</summary>
    public static double ContentOpacity(double p) => Smoothstep(p, 0.36, 0.94);

    /// <summary>内容入场微缩放（0.94 → 1.00，不从零凭空放大）。</summary>
    public static double ContentScale(double p) => 0.94 + 0.06 * Smoothstep(p, 0.0, 0.78);

    /// <summary>内容纵向轻微落位偏移（8 DIP → 0）。</summary>
    public static double ContentOffsetY(double p) => 8.0 * (1.0 - Smoothstep(p, 0.20, 0.92));

    /// <summary>过渡柔化包络 16p²(1-p)²：中间阶段柔和，两端静止严格归 0。</summary>
    public static double SoftnessEnvelope(double p)
    {
        if (!double.IsFinite(p)) return 0.0;
        double q = Math.Clamp(p, 0.0, 1.0);
        return 16.0 * q * q * (1.0 - q) * (1.0 - q);
    }

    /// <summary>超界双曲橡皮筋阻力（越界后渐进阻尼，不硬钳死）。</summary>
    public static double RubberBand(double delta, double limit, double constant = 0.55)
    {
        if (!double.IsFinite(delta)) return 0.0;
        double lim = Math.Max(1.0, Math.Abs(limit));
        double abs = Math.Abs(delta);
        if (abs <= lim) return delta;
        double over = abs - lim;
        double resisted = (over * lim * constant) / (lim + constant * over);
        return Math.CopySign(lim + resisted, delta);
    }

    /// <summary>
    /// 按指针悬停在收起胶囊上的横向位置，决定展开后优先打开的页面（Part under pointer，借鉴 BrimDeck v1.3.3）：
    /// 返回 pageId（"monitor" / "media" / "devices" / "clips"）或 null（保持用户上次页签）。
    /// </summary>
    public static string? PickExpandedPage(string? compactView, double relX, double capsuleWidth)
    {
        if (string.IsNullOrEmpty(compactView)) return null;
        return compactView switch
        {
            "media" => "media",
            "monitor" or "dash" => "monitor",
            "devices" => "devices",
            "clipboard" => "clips",
            // combo 信息胶囊：左侧通常是时钟/监控环，中间监控，右侧网速/电池（在右 22% 处偏设备/监控）
            "combo" when capsuleWidth > 80 && relX / capsuleWidth >= 0.78 => "devices",
            "combo" => "monitor",
            _ => null,
        };
    }
}


/// <summary>拖动释放后的停靠结果。</summary>
public readonly record struct DockSnapPlacement(string Edge, double PosAlongEdge);

/// <summary>
/// 整条胶囊拖动的共享纯策略：4 DIP 欧氏起拖、最近工作区边缘吸附、沿边位置归一化。
/// 输入事件、指针捕获与渲染仍由各平台宿主负责。
/// </summary>
public static class DockDragPolicy
{
    public const double StartDistanceDip = 4.0;
    public const double PickupScale = 1.04;

    public static double Distance(double startX, double startY, double currentX, double currentY)
    {
        double dx = currentX - startX, dy = currentY - startY;
        if (!double.IsFinite(dx) || !double.IsFinite(dy)) return 0;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    public static bool ShouldStart(double startX, double startY, double currentX, double currentY)
        => Distance(startX, startY, currentX, currentY) >= StartDistanceDip;

    /// <summary>
    /// 这些情况下指针停在胶囊上不算「悬停」，不自动展开面板（Windows 与 macOS 共用）：
    /// 正在整条拖动、已经按下拖动键，或者按住 Alt。悬停展开模式下指针一停一百多毫秒面板就开了，
    /// 来不及按下拖动键；按住 Alt 移过来，才留得起拖的窗口。
    /// </summary>
    public static bool SuppressHoverOpen(bool moveCandidate, bool moving, bool altHeld)
        => moveCandidate || moving || altHeld;

    /// <summary>
    /// 按“当前窗口位置 + 本帧相对窗口指针偏移 - 起拖相对窗口指针偏移”推进窗口位置。
    /// 必须基于当前窗口位置而非起拖原点累加，否则移动一帧后相对窗口指针归零会把窗口拉回原点导致剧烈闪动。
    /// </summary>
    public static (int X, int Y) StepWindowPosition(
        int currentX, int currentY,
        double pointerX, double pointerY,
        double grabPointerX, double grabPointerY)
    {
        double dx = pointerX - grabPointerX;
        double dy = pointerY - grabPointerY;
        if (!double.IsFinite(dx)) dx = 0;
        if (!double.IsFinite(dy)) dy = 0;
        return (currentX + (int)Math.Round(dx), currentY + (int)Math.Round(dy));
    }

    /// <summary>
    /// 吸附到离本体中心最近的边缘，沿边比例限制在 2%–98%。
    /// marginX / marginY 传本体半宽 / 半高（可加留白）：只用来收紧沿边比例，让停靠后整条胶囊都在屏幕里；
    /// 选哪条边仍按实际松手位置判断。
    /// </summary>
    public static DockSnapPlacement SnapToNearestEdge(
        double centerX, double centerY,
        double workLeft, double workTop, double workWidth, double workHeight,
        double marginX = 0, double marginY = 0)
    {
        if (!double.IsFinite(centerX) || !double.IsFinite(centerY)
            || !double.IsFinite(workLeft) || !double.IsFinite(workTop)
            || !double.IsFinite(workWidth) || !double.IsFinite(workHeight)
            || workWidth <= 0 || workHeight <= 0)
            return new DockSnapPlacement("top", 0.5);

        double x = Math.Clamp(centerX, workLeft, workLeft + workWidth);
        double y = Math.Clamp(centerY, workTop, workTop + workHeight);
        string edge = "top";
        double best = y - workTop;
        double right = workLeft + workWidth - x;
        if (right < best) { best = right; edge = "right"; }
        double bottom = workTop + workHeight - y;
        if (bottom < best) { best = bottom; edge = "bottom"; }
        double left = x - workLeft;
        if (left < best) edge = "left";

        double mx = double.IsFinite(marginX) ? Math.Clamp(marginX, 0, workWidth / 2) : 0;
        double my = double.IsFinite(marginY) ? Math.Clamp(marginY, 0, workHeight / 2) : 0;
        double t = edge is "left" or "right"
            ? (Math.Clamp(y, workTop + my, workTop + workHeight - my) - workTop) / workHeight
            : (Math.Clamp(x, workLeft + mx, workLeft + workWidth - mx) - workLeft) / workWidth;
        return new DockSnapPlacement(edge, Math.Clamp(t, 0.02, 0.98));
    }
}
