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

/// <summary>自由拖动或边缘磁吸释放后的停靠结果。</summary>
public readonly record struct FreeDropPlacement(
    string Edge, double PosAlongEdge, double FreePosX, double FreePosY);

/// <summary>自由悬浮模式下的本体矩形与展开方向。</summary>
public readonly record struct FreeBodyLayout(
    double Left, double Top, double Width, double Height, bool ExpandsUpward);

/// <summary>
/// 整条胶囊拖动的共享纯策略：4 DIP 欧氏起拖、24 DIP 外边缘磁吸、自由悬浮归一化与智能内向展开。
/// 输入事件、指针捕获与渲染仍由各平台宿主负责。
/// </summary>
public static class DockDragPolicy
{
    public const double StartDistanceDip = 4.0;
    public const double PickupScale = 1.04;
    public const double EdgeSnapDistanceDip = 24.0;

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
            || !IsValidWorkArea(workLeft, workTop, workWidth, workHeight))
            return new DockSnapPlacement("top", 0.5);

        double x = Math.Clamp(centerX, workLeft, workLeft + workWidth);
        double y = Math.Clamp(centerY, workTop, workTop + workHeight);
        var (edge, _) = PickNearestEdge(
            y - workTop,
            workLeft + workWidth - x,
            workTop + workHeight - y,
            x - workLeft);
        double pos = ComputePosAlongEdge(edge, x, y, workLeft, workTop, workWidth, workHeight, marginX, marginY);
        return new DockSnapPlacement(edge, pos);
    }

    /// <summary>
    /// 自由拖动释放决策：按本体四条外边缘到工作区四边距离判定 24 DIP 磁吸（越过边界的负距离同样触发磁吸）；
    /// 命中边缘时返回对应边与留白后的沿边比例（同时计算合理归一化自由坐标），否则返回 Edge="free" 及夹紧后的归一化坐标。
    /// </summary>
    public static FreeDropPlacement ResolveDropPlacement(
        double centerX, double centerY, double bodyW, double bodyH,
        double workLeft, double workTop, double workWidth, double workHeight,
        double snapDistanceDip = EdgeSnapDistanceDip, double padDip = 6.0)
    {
        if (!double.IsFinite(centerX) || !double.IsFinite(centerY)
            || !IsValidWorkArea(workLeft, workTop, workWidth, workHeight))
            return new FreeDropPlacement("top", 0.5, 0.5, 0.08);

        double bw = SanitizeNonNegative(bodyW);
        double bh = SanitizeNonNegative(bodyH);
        double pad = SanitizeNonNegative(padDip);
        double snap = double.IsFinite(snapDistanceDip) ? Math.Max(0.0, snapDistanceDip) : EdgeSnapDistanceDip;

        double distTop = (centerY - bh * 0.5) - workTop;
        double distRight = (workLeft + workWidth) - (centerX + bw * 0.5);
        double distBottom = (workTop + workHeight) - (centerY + bh * 0.5);
        double distLeft = (centerX - bw * 0.5) - workLeft;

        var (edge, minDist) = PickNearestEdge(distTop, distRight, distBottom, distLeft);
        double marginX = bw * 0.5 + pad;
        double marginY = bh * 0.5 + pad;
        var (freeX, freeY) = NormalizeFreeCenter(
            centerX, centerY, marginX, marginY, workLeft, workTop, workWidth, workHeight);

        if (minDist <= snap)
        {
            double pos = ComputePosAlongEdge(
                edge, centerX, centerY, workLeft, workTop, workWidth, workHeight, marginX, marginY);
            return new FreeDropPlacement(edge, pos, freeX, freeY);
        }

        return new FreeDropPlacement("free", Math.Clamp(freeX, 0.02, 0.98), freeX, freeY);
    }

    /// <summary>
    /// 展开态顶栏拖放释放决策：按展开面板四条外边缘判断 24 DIP 边缘磁吸；
    /// 未磁吸时根据展开面板中心在工作区上半区（顶边锚定）或下半区（底边锚定）反推紧凑胶囊自由锚点，
    /// 使随后调用 ComputeFreeBodyBounds 还原出的展开面板坐标与松手落点零跳变对齐。
    /// </summary>
    public static FreeDropPlacement ResolveExpandedDropPlacement(
        double expandedLeft, double expandedTop, double expandedW, double expandedH,
        double compactW, double compactRefH,
        double workLeft, double workTop, double workWidth, double workHeight,
        double snapDistanceDip = EdgeSnapDistanceDip, double padDip = 6.0)
    {
        if (!double.IsFinite(expandedLeft) || !double.IsFinite(expandedTop)
            || !double.IsFinite(expandedW) || !double.IsFinite(expandedH)
            || !IsValidWorkArea(workLeft, workTop, workWidth, workHeight))
            return new FreeDropPlacement("top", 0.5, 0.5, 0.08);

        double ew = Math.Max(0.0, expandedW);
        double eh = Math.Max(0.0, expandedH);
        double cw = double.IsFinite(compactW) && compactW > 0 ? compactW : ew;
        double refH = double.IsFinite(compactRefH) && compactRefH > 0 ? compactRefH : eh;
        double pad = SanitizeNonNegative(padDip);
        double snap = double.IsFinite(snapDistanceDip) ? Math.Max(0.0, snapDistanceDip) : EdgeSnapDistanceDip;

        double distTop = expandedTop - workTop;
        double distRight = (workLeft + workWidth) - (expandedLeft + ew);
        double distBottom = (workTop + workHeight) - (expandedTop + eh);
        double distLeft = expandedLeft - workLeft;

        var (edge, minDist) = PickNearestEdge(distTop, distRight, distBottom, distLeft);
        double compactMarginX = cw * 0.5 + pad;
        double compactMarginY = refH * 0.5 + pad;

        double clampedExpLeft = ClampSpanOrigin(expandedLeft, ew, workLeft, workWidth, pad);
        double clampedExpTop = ClampSpanOrigin(expandedTop, eh, workTop, workHeight, pad);
        double expandedCenterX = expandedLeft + ew * 0.5;
        double expandedCenterY = expandedTop + eh * 0.5;
        bool upperHalf = (clampedExpTop + eh * 0.5) <= workTop + workHeight * 0.5;
        double compactCenterX = clampedExpLeft + ew * 0.5;
        double compactCenterY = upperHalf
            ? clampedExpTop + refH * 0.5
            : clampedExpTop + eh - refH * 0.5;

        var (freeX, freeY) = NormalizeFreeCenter(
            compactCenterX, compactCenterY, compactMarginX, compactMarginY,
            workLeft, workTop, workWidth, workHeight);

        if (minDist <= snap)
        {
            double pos = ComputePosAlongEdge(
                edge, expandedCenterX, expandedCenterY,
                workLeft, workTop, workWidth, workHeight,
                compactMarginX, compactMarginY);
            return new FreeDropPlacement(edge, pos, freeX, freeY);
        }

        return new FreeDropPlacement("free", Math.Clamp(freeX, 0.02, 0.98), freeX, freeY);
    }

    /// <summary>
    /// 自由悬浮模式布局与智能内向展开计算：
    /// 上半屏（anchorY &lt;= workTop + workHeight * 0.5）锁定紧凑顶边向下展开；
    /// 下半屏（anchorY &gt; workTop + workHeight * 0.5）锁定紧凑底边向上展开；
    /// 最终 Left / Top 严格夹紧在工作区安全留白内，任何尺寸均不出屏，且 bodyH == compactRefH 时中心精确对齐 (anchorX, anchorY)。
    /// </summary>
    public static FreeBodyLayout ComputeFreeBodyBounds(
        double freePosX, double freePosY,
        double bodyW, double bodyH, double compactRefH,
        double workLeft, double workTop, double workWidth, double workHeight,
        double padDip = 6.0)
    {
        double bw = SanitizeNonNegative(bodyW);
        double bh = SanitizeNonNegative(bodyH);
        if (!IsValidWorkArea(workLeft, workTop, workWidth, workHeight))
        {
            double fallbackLeft = double.IsFinite(workLeft) ? workLeft : 0.0;
            double fallbackTop = double.IsFinite(workTop) ? workTop : 0.0;
            return new FreeBodyLayout(fallbackLeft, fallbackTop, bw, bh, false);
        }

        double fx = double.IsFinite(freePosX) ? Math.Clamp(freePosX, 0.0, 1.0) : 0.5;
        double fy = double.IsFinite(freePosY) ? Math.Clamp(freePosY, 0.0, 1.0) : 0.08;
        double refH = double.IsFinite(compactRefH) && compactRefH > 0 ? compactRefH : bh;
        double pad = SanitizeNonNegative(padDip);

        double anchorX = workLeft + fx * workWidth;
        double anchorY = workTop + fy * workHeight;
        bool expandsUpward = fy > 0.5;

        double rawLeft = anchorX - bw * 0.5;
        double rawTop = expandsUpward
            ? (anchorY + refH * 0.5) - bh
            : anchorY - refH * 0.5;

        double left = ClampSpanOrigin(rawLeft, bw, workLeft, workWidth, pad);
        double top = ClampSpanOrigin(rawTop, bh, workTop, workHeight, pad);
        return new FreeBodyLayout(left, top, bw, bh, expandsUpward);
    }

    private static bool IsValidWorkArea(double workLeft, double workTop, double workWidth, double workHeight)
        => double.IsFinite(workLeft) && double.IsFinite(workTop)
           && double.IsFinite(workWidth) && double.IsFinite(workHeight)
           && workWidth > 0 && workHeight > 0;

    private static double SanitizeNonNegative(double value)
        => double.IsFinite(value) ? Math.Max(0.0, value) : 0.0;

    private static (string Edge, double MinDist) PickNearestEdge(
        double distTop, double distRight, double distBottom, double distLeft)
    {
        string edge = "top";
        double best = distTop;
        if (distRight < best) { best = distRight; edge = "right"; }
        if (distBottom < best) { best = distBottom; edge = "bottom"; }
        if (distLeft < best) { best = distLeft; edge = "left"; }
        return (edge, best);
    }

    private static double ComputePosAlongEdge(
        string edge, double centerX, double centerY,
        double workLeft, double workTop, double workWidth, double workHeight,
        double marginX, double marginY)
    {
        double x = Math.Clamp(centerX, workLeft, workLeft + workWidth);
        double y = Math.Clamp(centerY, workTop, workTop + workHeight);
        double mx = double.IsFinite(marginX) ? Math.Clamp(marginX, 0, workWidth * 0.5) : 0;
        double my = double.IsFinite(marginY) ? Math.Clamp(marginY, 0, workHeight * 0.5) : 0;
        double t = edge is "left" or "right"
            ? (Math.Clamp(y, workTop + my, workTop + workHeight - my) - workTop) / workHeight
            : (Math.Clamp(x, workLeft + mx, workLeft + workWidth - mx) - workLeft) / workWidth;
        return Math.Clamp(t, 0.02, 0.98);
    }

    private static (double FreeX, double FreeY) NormalizeFreeCenter(
        double centerX, double centerY, double marginX, double marginY,
        double workLeft, double workTop, double workWidth, double workHeight)
    {
        double mx = Math.Clamp(marginX, 0.0, workWidth * 0.5);
        double my = Math.Clamp(marginY, 0.0, workHeight * 0.5);
        double cx = Math.Clamp(centerX, workLeft + mx, workLeft + workWidth - mx);
        double cy = Math.Clamp(centerY, workTop + my, workTop + workHeight - my);
        return (
            Math.Clamp((cx - workLeft) / workWidth, 0.0, 1.0),
            Math.Clamp((cy - workTop) / workHeight, 0.0, 1.0));
    }

    private static double ClampSpanOrigin(
        double rawOrigin, double span, double workOrigin, double workSpan, double pad)
    {
        double min = workOrigin + pad;
        double max = workOrigin + workSpan - span - pad;
        return min <= max
            ? Math.Clamp(rawOrigin, min, max)
            : workOrigin + Math.Max(0.0, (workSpan - span) * 0.5);
    }
}
