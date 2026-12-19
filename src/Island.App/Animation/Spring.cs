using System;

namespace Island.App.Animation;

/// <summary>
/// 阻尼弹簧：所有形变/位移共用。ratio &lt; 1 欠阻尼带回弹，= 1 临界阻尼，&gt; 1 过阻尼。
/// 移植自 wisland/ui/anim.py 的 Spring，用半隐式欧拉 + 子步积分保证大 dt 下稳定。
/// </summary>
public sealed class Spring
{
    public double Value { get; private set; }
    public double Velocity { get; private set; }
    public double Target { get; private set; }
    public double Stiffness { get; private set; }
    public double Damping { get; private set; }
    public double Epsilon { get; set; } = 0.05;

    public Spring(double value = 0, double stiffness = 300, double ratio = 0.8, double epsilon = 0.05)
    {
        Value = Target = value;
        Tune(stiffness, ratio);
        Epsilon = epsilon;
    }

    public void Tune(double stiffness, double ratio)
    {
        // sqrt(负刚度)=NaN、ratio<=0 会让阻尼退化 ⇒ 非有限/非法参数直接忽略，
        // 宁可保持原参数，也不要把整条弹簧推进 NaN（NaN 会一路传染到 Rect 构造并崩掉整窗）
        if (!double.IsFinite(stiffness) || stiffness <= 0) return;
        if (!double.IsFinite(ratio) || ratio <= 0) return;
        Stiffness = stiffness;
        Damping = 2.0 * ratio * Math.Sqrt(stiffness);
    }

    public void To(double target, double? stiffness = null, double? ratio = null)
    {
        if (!double.IsFinite(target)) return;
        Target = target;
        if (stiffness.HasValue || ratio.HasValue)
            Tune(stiffness ?? Stiffness, ratio ?? CurrentRatio());
    }

    /// <summary>未显式给 ratio 时按当前阻尼反推；刚度为 0 会除出 Infinity，这里兜一个默认值。</summary>
    private double CurrentRatio()
        => Stiffness > 0 ? Damping / (2.0 * Math.Sqrt(Stiffness)) : 0.8;

    /// <summary>直接跳到目标值并清空速度（无动画）。</summary>
    public void Snap(double value)
    {
        if (!double.IsFinite(value)) return;
        Value = Target = value;
        Velocity = 0;
    }

    /// <summary>给速度一个冲量，用于"惊讶"这类弹跳效果。</summary>
    public void Kick(double impulse)
    {
        if (!double.IsFinite(impulse)) return;
        Velocity += impulse;
    }

    public bool AtRest =>
        Math.Abs(Value - Target) < Epsilon && Math.Abs(Velocity) < Epsilon * 8;

    /// <summary>推进一个时间步（秒）。内部分成不超过 1/240s 的子步。</summary>
    public void Step(double dt)
    {
        if (AtRest)
        {
            Value = Target;
            Velocity = 0;
            return;
        }
        // dt 非有限（NaN）会让 (int)Math.Ceiling(NaN) 变成 int.MinValue，子步数与步长一起变成 NaN
        if (!double.IsFinite(dt) || dt <= 0) return;
        dt = Math.Min(dt, 0.1);
        int n = Math.Max(1, (int)Math.Ceiling(dt / (1.0 / 240)));
        double h = dt / n;
        for (int i = 0; i < n; i++)
        {
            double a = -Stiffness * (Value - Target) - Damping * Velocity;
            Velocity += a * h;
            Value += Velocity * h;
        }
        // 自愈：积分一旦溢出（Inf/NaN）立刻回到目标值，而不是让坏值永久留在状态里
        if (!double.IsFinite(Value) || !double.IsFinite(Velocity))
        {
            Value = Target;
            Velocity = 0;
        }
    }
}

public static class Easing
{
    // NaN 参与比较恒为 false，原实现会把 NaN 原样放行；这里把 NaN 收敛到下界，
    // ±Inf 仍按上下界正常收敛
    public static double Clamp(double x, double lo, double hi)
    {
        if (double.IsNaN(x)) return lo;
        if (x < lo) return lo;
        if (x > hi) return hi;
        return x;
    }
    public static double Lerp(double a, double b, double t) => a + (b - a) * t;
    public static double Smooth(double t) { t = Clamp(t, 0, 1); return t * t * (3 - 2 * t); }
    public static double EaseOut(double t) { t = Clamp(t, 0, 1); return 1 - Math.Pow(1 - t, 3); }
}

// ============================================================================
// 液态玻璃交互物理与材质档位（参考 Qyin Liquid Glass 2.0.0, Copyright (c) 2026 Qyin24, MIT License）
// 数学同构换算：Qyin 参数表以 (角频率 ω, 阻尼比 ζ) 表达，对应本工程 Spring(value, stiffness: ω², ratio: ζ)。
// ============================================================================

/// <summary>液态玻璃反光档位与分层光学增益（无桌面抓屏开销的 layered 路径）。</summary>
public static class LiquidGlassStyle
{
    public const string Soft = "soft";       // 自然融合（默认推荐，layered = 0.56）
    public const string Subtle = "subtle";   // 低调微光（layered = 0.29）
    public const string Crystal = "crystal"; // 晶莹通透（layered = 1.00）
    public const string Off = "off";         // 关闭（退回经典纯色描边）

    public static readonly string[] AllModes = { Soft, Subtle, Crystal, Off };

    public static string Normalize(string? mode) => mode switch
    {
        Subtle => Subtle,
        Crystal => Crystal,
        Off => Off,
        _ => Soft,
    };

    /// <summary>计算有效反光增益（0..1）；直角像素主题自动返回 0 以保持点阵硬朗质感。</summary>
    public static double GainOf(string? mode, bool squareCorners = false)
    {
        if (squareCorners) return 0.0;
        return mode switch
        {
            Crystal => 1.00,
            Subtle => 0.29,
            Off => 0.00,
            _ => 0.56,
        };
    }
}

/// <summary>液态按钮按压、微拖追手与轻点鼓起回弹形变几何快照。</summary>
public readonly record struct GlassPressGeometry(
    double Pressure,
    double OffsetX,
    double OffsetY,
    double ScaleX,
    double ScaleY,
    double GlyphScale);

/// <summary>
/// 可中断液态玻璃按钮物理控制器（移植自 Qyin 2.0 Press / defaults.json, MIT）：
/// - 按压 ω=28/ζ=0.78，轻点越过 0.71 阈值后以 ω=20/ζ=0.59 鼓起回弹；
/// - 按住微拖按控件宽度归一化：0.19 * tanh(2.4 * 位移 / 宽度) 非线性柔顺跟手；
/// - 弹性脉冲波 ω=32/ζ=0.325 驱动横向舒展与纵向回弹耦合，中途随时重按无缝继承速度。
/// </summary>
public sealed class GlassPress
{
    private readonly Spring _p = new(0, 28 * 28, 0.78, 0.0015);
    private readonly Spring _x = new(0, 37 * 37, 0.78, 0.0015);
    private readonly Spring _y = new(0, 37 * 37, 0.78, 0.0015);
    private readonly Spring _wave = new(0, 32 * 32, 0.325, 0.002);
    private bool _waitTapPeak;

    public bool IsHolding { get; private set; }

    public bool AtRest => !IsHolding && !_waitTapPeak
        && _p.AtRest && _x.AtRest && _y.AtRest && _wave.AtRest;

    public void Touch(bool reducedMotion = false)
    {
        IsHolding = true;
        _waitTapPeak = false;
        _p.To(1.0, 28 * 28, 0.78);
        if (!reducedMotion)
        {
            double nextV = Easing.Clamp(_wave.Velocity + 46.0, 23.0, 48.0);
            _wave.Kick(nextV - _wave.Velocity);
        }
    }

    public void Move(double dx, double dy, double controlSize, bool reducedMotion = false)
    {
        double w = Math.Max(1.0, double.IsFinite(controlSize) ? controlSize : 36.0);
        if (reducedMotion || !double.IsFinite(dx) || !double.IsFinite(dy))
        {
            _x.To(0, 37 * 37, 0.78);
            _y.To(0, 37 * 37, 0.78);
            return;
        }
        _x.To(0.19 * Math.Tanh(2.4 * dx / w), 37 * 37, 0.78);
        _y.To(0.19 * Math.Tanh(2.4 * dy / w), 37 * 37, 0.78);
    }

    public void Lift(bool wasQuickTap, bool reducedMotion = false)
    {
        IsHolding = false;
        _waitTapPeak = wasQuickTap && !reducedMotion && _p.Value < 0.71;
        if (!_waitTapPeak)
            _p.To(0.0, 28 * 28, 0.78);
        _x.To(0.0, 37 * 37, 0.78);
        _y.To(0.0, 37 * 37, 0.78);
    }

    public void Reset()
    {
        IsHolding = false;
        _waitTapPeak = false;
        _p.Snap(0);
        _x.Snap(0);
        _y.Snap(0);
        _wave.Snap(0);
    }

    public void Step(double dt, bool reducedMotion = false)
    {
        if (reducedMotion)
        {
            _waitTapPeak = false;
            _p.Snap(_p.Target);
            _x.Snap(0);
            _y.Snap(0);
            _wave.Snap(0);
            return;
        }
        _p.Step(dt);
        _x.Step(dt);
        _y.Step(dt);
        _wave.Step(dt);
        if (_waitTapPeak && _p.Value >= 0.71)
        {
            _waitTapPeak = false;
            _p.To(0.0, 20 * 20, 0.59);
            double targetV = Math.Max(-41.0, _wave.Velocity - 19.0);
            _wave.Kick(targetV - _wave.Velocity);
        }
    }

    public GlassPressGeometry Geometry(bool primary = false, bool reducedMotion = false)
    {
        if (reducedMotion)
            return new GlassPressGeometry(Easing.Clamp(_p.Value, 0, 1), 0, 0, 1.0, 1.0, 1.0);

        double a = Easing.Clamp(_p.Value, 0.0, 1.25);
        double x = Easing.Clamp(_x.Value, -0.35, 0.35);
        double y = Easing.Clamp(_y.Value, -0.35, 0.35);
        double dist = Math.Sqrt(x * x + y * y);
        double pulse = Easing.Clamp(_wave.Value, -0.95, 0.99) * (1.0 - Easing.Clamp(dist * 8.0, 0.0, 1.0));
        double e = (primary ? 0.063 : 0.078) * pulse;
        double sx = Easing.Clamp(1.0 + 0.105 * a + (0.44 * Math.Abs(x) - 0.16 * Math.Abs(y)) + e, 0.75, 1.45);
        double sy = Easing.Clamp(1.0 + 0.105 * a + (0.44 * Math.Abs(y) - 0.16 * Math.Abs(x)) - e, 0.75, 1.45);
        double mark = Easing.Clamp(1.0 + 0.058 * a - 0.013 * pulse, 0.85, 1.20);
        return new GlassPressGeometry(Easing.Clamp(a, 0.0, 1.0), x, y, sx, sy, mark);
    }
}

/// <summary>连续切换栏液态滑块快照。</summary>
public readonly record struct GlassTabPillGeometry(
    double CenterX,
    double Width,
    double ScaleX,
    double ScaleY,
    double Pressure,
    double LightShiftX);

/// <summary>
/// 连续导航页签栏液态滑块控制器（移植自 Qyin 2.0 tabs.js, MIT）：
/// 支持点击/滚轮连续打断折返与按住横向拖拽跟随，高速滑行时自动横向拉伸、临近槽位自动收拢按压量。
/// </summary>
public sealed class GlassTabRail
{
    private readonly Spring _cx = new(0, 39 * 39, 0.86, 0.08);
    private readonly Spring _w = new(0, 39 * 39, 0.86, 0.08);
    private readonly Spring _press = new(0, 28 * 28, 0.78, 0.003);
    private readonly Spring _speed = new(0, 41 * 41, 0.90, 0.003);
    private double _stride = 56.0;

    public bool IsInitialized { get; private set; }
    public bool IsDragging { get; private set; }

    public bool AtRest => !IsDragging && _cx.AtRest && _w.AtRest && _press.AtRest && _speed.AtRest;

    public void SnapTo(double centerX, double width, double stride = 56.0)
    {
        if (!double.IsFinite(centerX) || !double.IsFinite(width) || width <= 0) return;
        _stride = Math.Max(16.0, double.IsFinite(stride) ? stride : width);
        _cx.Snap(centerX);
        _w.Snap(width);
        _press.Snap(0);
        _speed.Snap(0);
        IsDragging = false;
        IsInitialized = true;
    }

    public void GlideTo(double centerX, double width, double stride = 56.0, bool reducedMotion = false)
    {
        if (!double.IsFinite(centerX) || !double.IsFinite(width) || width <= 0) return;
        if (!IsInitialized || reducedMotion)
        {
            SnapTo(centerX, width, stride);
            return;
        }
        _stride = Math.Max(16.0, double.IsFinite(stride) ? stride : width);
        IsDragging = false;
        double distNorm = Math.Abs(centerX - _cx.Value) / _stride;
        if (distNorm > 0.08)
        {
            // 限幅继承当前速度（方向折返时顺滑衔接，避免滚轮连滚过冲飞出栏外）
            double cap = (0.55 + 6.8 * distNorm) * _stride;
            double cappedV = cap * Math.Tanh(_cx.Velocity / Math.Max(1.0, cap));
            _cx.Kick(cappedV - _cx.Velocity);
            _press.To(Math.Min(1.0, 0.55 + 0.35 * Math.Min(1.5, distNorm)), 28 * 28, 0.78);
        }
        // 桌面页签滑行角频率取 ω=24 (576, ζ=0.84)，约 190ms 到位，兼具液态拉丝与跟手响应
        _cx.To(centerX, 24 * 24, 0.84);
        _w.To(width, 24 * 24, 0.84);
    }

    public void BeginDrag(double centerX, double width, double stride = 56.0)
    {
        if (!IsInitialized) SnapTo(centerX, width, stride);
        _stride = Math.Max(16.0, double.IsFinite(stride) ? stride : width);
        IsDragging = true;
        _press.To(1.0, 28 * 28, 0.78);
        _cx.To(centerX, 39 * 39, 0.86);
        _w.To(width, 39 * 39, 0.86);
    }

    public void DragTo(double pointerX, double minCenterX, double maxCenterX, double targetWidth)
    {
        if (!double.IsFinite(pointerX)) return;
        double bounded = Easing.Clamp(pointerX, minCenterX, maxCenterX);
        double over = (pointerX - bounded) / Math.Max(16.0, _stride);
        double damped = bounded + 0.18 * _stride * Math.Tanh(over);
        _cx.To(damped, 39 * 39, 0.86);
        if (double.IsFinite(targetWidth) && targetWidth > 0)
            _w.To(targetWidth, 39 * 39, 0.86);
    }

    public void EndDrag(double targetCenterX, double targetWidth, bool reducedMotion = false)
    {
        IsDragging = false;
        GlideTo(targetCenterX, targetWidth, _stride, reducedMotion);
    }

    public void Step(double dt, bool reducedMotion = false)
    {
        if (!IsInitialized) return;
        if (reducedMotion)
        {
            IsDragging = false;
            _cx.Snap(_cx.Target);
            _w.Snap(_w.Target);
            _press.Snap(0);
            _speed.Snap(0);
            return;
        }
        _cx.Step(dt);
        _w.Step(dt);
        double normDist = Math.Abs(_cx.Value - _cx.Target) / _stride;
        double normVel = Math.Abs(_cx.Velocity) / _stride;
        if (!IsDragging && _press.Target > 0 && normDist < 0.105 && normVel < 2.8)
            _press.To(0.0, 18.5 * 18.5, 0.72);
        _speed.To(Easing.Clamp(normVel / 8.0, 0.0, 1.0), 41 * 41, 0.90);
        _press.Step(dt);
        _speed.Step(dt);
    }

    public GlassTabPillGeometry Geometry(bool reducedMotion = false)
    {
        double a = reducedMotion ? 0.0 : Easing.Clamp(_press.Value, 0.0, 1.15);
        double stretch = reducedMotion ? 0.0 : Easing.Clamp(_speed.Value, 0.0, 1.0);
        // 高速横向滑行时胶囊横向拉长、纵向微收；静止态严格回归 (1.0, 1.0)
        double sx = Easing.Clamp(1.0 + a * (0.06 + 0.20 * stretch), 0.90, 1.32);
        double sy = Easing.Clamp(1.0 + a * (0.10 - 0.16 * stretch), 0.86, 1.16);
        double lightShift = reducedMotion ? 0.0 : Easing.Clamp((_cx.Velocity / Math.Max(16.0, _stride)) / 10.0, -1.0, 1.0);
        return new GlassTabPillGeometry(_cx.Value, Math.Max(0, _w.Value), sx, sy, Easing.Clamp(a, 0.0, 1.0), lightShift);
    }
}
