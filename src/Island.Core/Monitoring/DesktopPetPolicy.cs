using System;

namespace Island.Core.Monitoring;

/// <summary>平台无关矩形（屏幕 DIP 坐标，用于工作区或灵动岛胶囊边界）。</summary>
public readonly record struct DockRect(double Left, double Top, double Width, double Height)
{
    public double Right => Left + Width;
    public double Bottom => Top + Height;
    public bool IsValid => double.IsFinite(Left) && double.IsFinite(Top)
                           && double.IsFinite(Width) && double.IsFinite(Height)
                           && Width > 0 && Height > 0;
}

/// <summary>桌面悬浮宠物尺寸档位参数（DIP）。</summary>
public readonly record struct DesktopPetDimensions(
    double WindowW,
    double WindowH,
    double PetScale,
    double HitRadius,
    double PetCenterY);

/// <summary>桌面悬浮宠物落位结果（屏幕 DIP 坐标、工作区归一化比例与是否轻坐底边）。</summary>
public readonly record struct DesktopPetPlacement(
    double Left,
    double Top,
    double NormX,
    double NormY,
    bool PerchedBottom);

/// <summary>桌面宠单步散步输出（热路径零堆分配）。</summary>
public readonly record struct DesktopPetStrollStep(
    double DeltaX,
    double StepBobY,
    double FacingX,
    bool IsWalking);

/// <summary>
/// 桌面独立悬浮宠物纯策略（Windows WPF / macOS Avalonia 共用，零 UI 与系统 API 依赖）：
/// 1. 尺寸档位归一与几何参数（small / medium / large）；
/// 2. 工作区严格夹紧落位、拖拽底边轻坐吸附与归一化比例往返；
/// 3. 拖回灵动岛胶囊磁吸收回区判定、收起态 Alt+Drag / 二级子视图拖出阈值判定；
/// 4. 拖出期胶囊防双份重复宠物视图回退。
/// </summary>
public static class DesktopPetPolicy
{
    public const double DefaultPosX = 0.88;
    public const double DefaultPosY = 0.88;
    public const double DefaultBottomSnapMargin = 24.0;
    public const double DefaultDockBackMargin = 32.0;
    public const double DefaultCollapsedDetachThreshold = 18.0;
    public const double DefaultSubViewDetachThreshold = 24.0;

    private static readonly DesktopPetDimensions SmallDims = new(116, 98, 1.32, 30, 44);
    private static readonly DesktopPetDimensions MediumDims = new(140, 114, 1.72, 38, 52);
    private static readonly DesktopPetDimensions LargeDims = new(172, 134, 2.22, 48, 61);

    /// <summary>将尺寸档位字符串归一为 small / medium / large（非法或空值回退 medium）。</summary>
    public static string NormalizeSize(string? size)
    {
        if (string.IsNullOrWhiteSpace(size)) return "medium";
        return size.Trim().ToLowerInvariant() switch
        {
            "small" => "small",
            "large" => "large",
            _ => "medium",
        };
    }

    /// <summary>返回指定尺寸档位对应的桌面宠窗口宽高、缩放、命中半径与纵向中心（DIP）。</summary>
    public static DesktopPetDimensions GetDimensions(string? size) => NormalizeSize(size) switch
    {
        "small" => SmallDims,
        "large" => LargeDims,
        _ => MediumDims,
    };

    /// <summary>返回尺寸档位对应的无歧义中文标签（供 I18n.T 翻译，避免与输入法徽标「中」冲突）。</summary>
    public static string GetSizeLabel(string? size) => NormalizeSize(size) switch
    {
        "small" => "小号",
        "large" => "大号",
        _ => "中号",
    };

    /// <summary>
    /// 按工作区归一化比例解析桌面宠屏幕坐标，严格夹紧在 <paramref name="workArea"/> 内；
    /// 对 NaN / Infinity / 零尺寸工作区安全兜底，永不产出 NaN 或出屏坐标。
    /// </summary>
    public static DesktopPetPlacement ResolvePlacement(
        double normX,
        double normY,
        in DockRect workArea,
        in DesktopPetDimensions dims)
    {
        double w = SanitizeDim(dims.WindowW, MediumDims.WindowW);
        double h = SanitizeDim(dims.WindowH, MediumDims.WindowH);
        double nx = double.IsFinite(normX) ? Math.Clamp(normX, 0.0, 1.0) : DefaultPosX;
        double ny = double.IsFinite(normY) ? Math.Clamp(normY, 0.0, 1.0) : DefaultPosY;

        if (!workArea.IsValid)
        {
            double safeLeft = double.IsFinite(workArea.Left) ? workArea.Left : 0.0;
            double safeTop = double.IsFinite(workArea.Top) ? workArea.Top : 0.0;
            return new DesktopPetPlacement(safeLeft, safeTop, nx, ny, PerchedBottom: false);
        }

        double spanX = Math.Max(0.0, workArea.Width - w);
        double spanY = Math.Max(0.0, workArea.Height - h);
        double left = workArea.Left + nx * spanX;
        double top = workArea.Top + ny * spanY;
        bool perched = spanY <= 1e-6 || (workArea.Bottom - (top + h)) <= 1.0;
        return new DesktopPetPlacement(left, top, nx, ny, perched);
    }

    /// <summary>
    /// 拖拽释放落位：严格夹紧在 <paramref name="workArea"/> 内；
    /// 距工作区底边（任务栏/Dock 上沿）&lt;= <paramref name="bottomSnapMargin"/> DIP 时轻柔吸附到底边（<c>PerchedBottom = true</c>），
    /// 并同步反算更新后的工作区归一化比例 <c>(NormX, NormY)</c>。
    /// </summary>
    public static DesktopPetPlacement SnapFromDrag(
        double rawLeft,
        double rawTop,
        in DockRect workArea,
        in DesktopPetDimensions dims,
        double bottomSnapMargin = DefaultBottomSnapMargin)
    {
        if (!workArea.IsValid)
            return ResolvePlacement(DefaultPosX, DefaultPosY, workArea, dims);

        double w = SanitizeDim(dims.WindowW, MediumDims.WindowW);
        double h = SanitizeDim(dims.WindowH, MediumDims.WindowH);
        double snapMargin = double.IsFinite(bottomSnapMargin)
            ? Math.Max(0.0, bottomSnapMargin)
            : DefaultBottomSnapMargin;

        double spanX = Math.Max(0.0, workArea.Width - w);
        double spanY = Math.Max(0.0, workArea.Height - h);
        double maxLeft = workArea.Left + spanX;
        double maxTop = workArea.Top + spanY;

        double left = double.IsFinite(rawLeft)
            ? Math.Clamp(rawLeft, workArea.Left, maxLeft)
            : workArea.Left + DefaultPosX * spanX;
        double top = double.IsFinite(rawTop)
            ? Math.Clamp(rawTop, workArea.Top, maxTop)
            : workArea.Top + DefaultPosY * spanY;

        bool perchedBottom = (maxTop - top) <= snapMargin;
        if (perchedBottom)
            top = maxTop;

        double normX = spanX > 1e-6
            ? Math.Clamp((left - workArea.Left) / spanX, 0.0, 1.0)
            : 0.5;
        double normY = perchedBottom
            ? 1.0
            : (spanY > 1e-6 ? Math.Clamp((top - workArea.Top) / spanY, 0.0, 1.0) : 1.0);

        return new DesktopPetPlacement(left, top, normX, normY, perchedBottom);
    }

    /// <summary>
    /// 判断桌面宠中心是否进入灵动岛胶囊外扩 <paramref name="margin"/> DIP 的磁吸收回区。
    /// 胶囊矩形无效或宽高非正时始终返回 false。
    /// </summary>
    public static bool IsInDockBackZone(
        double petCenterX,
        double petCenterY,
        in DockRect capsuleScreenRect,
        double margin = DefaultDockBackMargin)
    {
        if (!capsuleScreenRect.IsValid) return false;
        if (!double.IsFinite(petCenterX) || !double.IsFinite(petCenterY)) return false;

        double m = double.IsFinite(margin) ? Math.Max(0.0, margin) : DefaultDockBackMargin;
        return petCenterX >= capsuleScreenRect.Left - m
               && petCenterX <= capsuleScreenRect.Right + m
               && petCenterY >= capsuleScreenRect.Top - m
               && petCenterY <= capsuleScreenRect.Bottom + m;
    }

    /// <summary>收起态胶囊 pet 视图 Alt+左键拖出判定（不冲突普通左键自由拖动胶囊）。</summary>
    public static bool ShouldDetachFromCollapsed(
        bool altHeld,
        bool isPetView,
        double dragDistDip,
        double thresholdDip = DefaultCollapsedDetachThreshold)
    {
        if (!altHeld || !isPetView || !double.IsFinite(dragDistDip))
            return false;
        double thr = double.IsFinite(thresholdDip) && thresholdDip > 0
            ? thresholdDip
            : DefaultCollapsedDetachThreshold;
        return dragDistDip >= thr;
    }

    /// <summary>展开态「监控 → 宠物伙伴」舞台直接拖出判定：拖离达到阈值或拖出舞台卡片即分离。</summary>
    public static bool ShouldDetachFromSubView(
        double dragDistDip,
        bool outsideStageCard,
        double thresholdDip = DefaultSubViewDetachThreshold)
    {
        if (outsideStageCard) return true;
        if (!double.IsFinite(dragDistDip)) return false;
        double thr = double.IsFinite(thresholdDip) && thresholdDip > 0
            ? thresholdDip
            : DefaultSubViewDetachThreshold;
        return dragDistDip >= thr;
    }

    /// <summary>
    /// 解析收起态有效视图：当宠物已拖出到桌面（<paramref name="petDetached"/> 为 true）且请求视图为 <c>"pet"</c> 时，
    /// 自动回退至非宠物信息视图（有效非 <c>"pet"</c> 的 <paramref name="fallbackInfoView"/>，否则 <c>"combo"</c>），
    /// 保证屏幕上绝不同时出现两份重复宠物。
    /// </summary>
    public static string ResolveEffectiveCompactView(
        string? requestedView,
        string? fallbackInfoView,
        bool petDetached)
    {
        string req = string.IsNullOrWhiteSpace(requestedView) ? "combo" : requestedView.Trim();
        if (!petDetached || !string.Equals(req, "pet", StringComparison.OrdinalIgnoreCase))
            return req;

        if (!string.IsNullOrWhiteSpace(fallbackInfoView))
        {
            string fb = fallbackInfoView.Trim();
            if (!string.Equals(fb, "pet", StringComparison.OrdinalIgnoreCase) && IsKnownCompactView(fb))
                return fb;
        }
        return "combo";
    }

    private static bool IsKnownCompactView(string view) => view switch
    {
        "clock" or "combo" or "dash" or "ai" or "media" or "pet" or "monitor" or "devices" or "clipboard" or "window" => true,
        _ => false,
    };

    private static double SanitizeDim(double value, double fallback)
        => double.IsFinite(value) && value > 0 ? value : fallback;
}

/// <summary>
/// 桌面宠可选「偶尔散步」状态机（零每帧堆分配，支持注入随机数便于确定性单测）：
/// - 未开启 / 暂停（悬停、拖拽、菜单打开）/ 非平静态时立即停稳并平滑回正视线；
/// - 开启且平静态下在静歇（6..14s）与轻步水平溜达（2.0..4.5s，约 28 DIP/s）间交替，
///   目标严格限制在工作区安全留白内，遇边界自动折返并输出柔和步态起伏与朝向偏移。
/// </summary>
public sealed class DesktopPetStrollEngine
{
    public const double MinRestSeconds = 6.0;
    public const double MaxRestSeconds = 14.0;
    public const double MinWalkSeconds = 2.0;
    public const double MaxWalkSeconds = 4.5;
    public const double WalkSpeedDipPerSec = 28.0;
    public const double BoundaryMarginDip = 8.0;
    public const double WalkBobAmplitudeDip = 2.2;
    public const double WalkFacingMagnitude = 0.65;

    private const double BobAngularSpeed = 8.5;
    private const double MaxStepDtSeconds = 0.25;

    private readonly Func<double> _rng;
    private bool _initialized;
    private bool _isWalking;
    private double _phaseRemainingSec;
    private int _direction = 1;
    private double _bobPhase;
    private double _facingX;

    public DesktopPetStrollEngine(Func<double>? rngNext01 = null)
    {
        _rng = rngNext01 ?? DefaultRng;
    }

    /// <summary>重置散步状态机到初始静歇状态。</summary>
    public void Reset()
    {
        _initialized = false;
        _isWalking = false;
        _phaseRemainingSec = 0.0;
        _direction = 1;
        _bobPhase = 0.0;
        _facingX = 0.0;
    }

    /// <summary>推进一帧散步状态并返回水平位移增量、步态垂直起伏、视线朝向与行走标记。</summary>
    public DesktopPetStrollStep Step(
        double dtSec,
        double currentLeft,
        double windowW,
        double workLeft,
        double workRight,
        bool enabled,
        bool paused,
        bool isCalmMood)
    {
        double dt = double.IsFinite(dtSec) && dtSec > 0.0
            ? Math.Min(dtSec, MaxStepDtSeconds)
            : 0.0;

        if (!enabled || paused || !isCalmMood)
        {
            _isWalking = false;
            _initialized = false;
            _bobPhase = 0.0;
            if (!enabled)
            {
                _facingX = 0.0;
            }
            else if (dt > 0.0)
            {
                DecayFacing(dt, rate: 6.0);
            }
            return new DesktopPetStrollStep(0.0, 0.0, _facingX, IsWalking: false);
        }

        if (!double.IsFinite(currentLeft) || !double.IsFinite(windowW)
            || !double.IsFinite(workLeft) || !double.IsFinite(workRight)
            || windowW <= 0.0)
        {
            _isWalking = false;
            _bobPhase = 0.0;
            return new DesktopPetStrollStep(0.0, 0.0, _facingX, IsWalking: false);
        }

        double minX = workLeft + BoundaryMarginDip;
        double maxX = workRight - windowW - BoundaryMarginDip;
        if (maxX - minX < 4.0)
        {
            _isWalking = false;
            _bobPhase = 0.0;
            if (dt > 0.0) DecayFacing(dt, rate: 6.0);
            return new DesktopPetStrollStep(0.0, 0.0, _facingX, IsWalking: false);
        }

        if (!_initialized)
        {
            _initialized = true;
            _isWalking = false;
            _phaseRemainingSec = SampleRange(MinRestSeconds, MaxRestSeconds);
            _bobPhase = 0.0;
        }

        if (dt <= 0.0)
            return new DesktopPetStrollStep(0.0, 0.0, _facingX, _isWalking);

        _phaseRemainingSec -= dt;

        if (!_isWalking)
        {
            DecayFacing(dt, rate: 5.0);
            if (_phaseRemainingSec <= 1e-9)
            {
                _isWalking = true;
                _phaseRemainingSec = SampleRange(MinWalkSeconds, MaxWalkSeconds);
                _bobPhase = 0.0;

                if (currentLeft <= minX + 12.0)
                    _direction = 1;
                else if (currentLeft >= maxX - 12.0)
                    _direction = -1;
                else
                    _direction = Next01() < 0.5 ? -1 : 1;

                _facingX = _direction * WalkFacingMagnitude;
                return new DesktopPetStrollStep(0.0, 0.0, _facingX, IsWalking: true);
            }

            return new DesktopPetStrollStep(0.0, 0.0, _facingX, IsWalking: false);
        }

        if (_phaseRemainingSec <= 1e-9)
        {
            _isWalking = false;
            _phaseRemainingSec = SampleRange(MinRestSeconds, MaxRestSeconds);
            _bobPhase = 0.0;
            return new DesktopPetStrollStep(0.0, 0.0, _facingX, IsWalking: false);
        }

        // 遇边界自动折返，避免卡墙或越界
        if (currentLeft <= minX && _direction < 0)
            _direction = 1;
        else if (currentLeft >= maxX && _direction > 0)
            _direction = -1;

        double rawNext = currentLeft + _direction * WalkSpeedDipPerSec * dt;
        double nextLeft;
        if (_direction < 0 && rawNext <= minX)
        {
            nextLeft = minX;
            _direction = 1;
        }
        else if (_direction > 0 && rawNext >= maxX)
        {
            nextLeft = maxX;
            _direction = -1;
        }
        else
        {
            double lowBound = Math.Min(currentLeft, minX);
            double highBound = Math.Max(currentLeft, maxX);
            nextLeft = Math.Clamp(rawNext, lowBound, highBound);
        }

        double deltaX = nextLeft - currentLeft;
        _bobPhase += dt * BobAngularSpeed;
        if (_bobPhase > Math.PI * 200.0)
            _bobPhase %= Math.PI * 2.0;
        double stepBobY = Math.Abs(Math.Sin(_bobPhase)) * WalkBobAmplitudeDip;
        _facingX = _direction * WalkFacingMagnitude;

        return new DesktopPetStrollStep(deltaX, stepBobY, _facingX, IsWalking: true);
    }

    private void DecayFacing(double dt, double rate)
    {
        double factor = Math.Clamp(1.0 - dt * rate, 0.0, 1.0);
        _facingX *= factor;
        if (Math.Abs(_facingX) < 0.01)
            _facingX = 0.0;
    }

    private double Next01()
    {
        double v = _rng();
        if (!double.IsFinite(v)) return 0.5;
        return Math.Clamp(v, 0.0, 0.9999999);
    }

    private double SampleRange(double min, double max) => min + Next01() * (max - min);

    private static double DefaultRng() => Random.Shared.NextDouble();
}
