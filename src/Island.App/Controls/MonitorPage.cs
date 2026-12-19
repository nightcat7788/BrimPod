using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Island.App.Services;
using Island.App.Themes;
using Island.Core.Monitoring;

namespace Island.App.Controls;

/// <summary>
/// 展开面板的系统监控页（Bento 卡片式双栏自绘布局）：
/// - 左栏三张高内聚圆角卡片：处理器与显卡（CPU 读数+走势+逐核柱+GPU 摘要）/ 内存与磁盘（进度渐变条+逐盘读写与容量）/ 网络与能耗（上下行双曲线+延迟+功耗+矢量电池）；
/// - 右栏整高卡片：进程榜（CPU/内存胶囊分段开关 + 真实应用图标 + 迷你占比条 + 悬停高亮 + 一键任务管理器 + 底部今日/会话流量盒）。
/// 读数变化只触发轻量 OnRender，不重建 XAML 视觉树；所有画刷/画笔/文本/渐变均走冻结缓存。
/// </summary>
public sealed class MonitorPage : DpiAwareElement
{
    public MonitorSnapshot? Snapshot { get; set; }
    public ThermalSnapshot? Thermal { get; set; }
    public double[]? CpuHistory { get; set; }
    /// <summary>下行/上行各自的历史（网速卡片左右两条填充曲线）。</summary>
    public double[]? DownHistory { get; set; }
    public double[]? UpHistory { get; set; }
    public Palette? Palette { get; set; }

    /// <summary>进程榜排序："cpu"（默认）或 "mem"。</summary>
    public string TopSort { get; private set; } = "cpu";

    // 交互热区与悬停态
    private Rect _sortToggleRect;
    private Rect _taskMgrRect;
    private Rect _procCardRect;
    private readonly List<Rect> _procRowRects = new(6);
    private bool _hoverSort;
    private bool _hoverTaskMgr;
    private bool _hoverProcCard;
    private int _hoverProcIdx = -1;
    private readonly ProcessOrderFreezer _procFreezer = new();
    private MonitorSnapshot? _pausedSnapshot;
    private ThermalSnapshot? _pausedThermal;

    // 显示项过滤（null = 全部；宿主由 Settings.MonitorItems 注入）
    public HashSet<string>? Items { get; set; }
    private bool Want(string key) => Items is null || Items.Contains(key);

    // 核心峰值保持游标（仅在快照真正更新时衰减，避免 120Hz 鼠标悬停移动加速峰值衰减）
    private readonly double[] _corePeaks = new double[32];
    private MonitorSnapshot? _lastPeakSnap;

    // 走势图几何缓存（同一快照与矩形尺寸下悬停/温度局部重绘零 StreamGeometry 分配与零 GPU 资源重传）
    private MonitorSnapshot? _cpuSparkSnap, _downSparkSnap, _upSparkSnap;
    private Rect _cpuSparkRect, _downSparkRect, _upSparkRect;
    private (StreamGeometry? Line, StreamGeometry? Under) _cpuSparkGeos, _downSparkGeos, _upSparkGeos;

    /// <summary>非管理员运行时为 true：温度位显示轻量「需提权」标签而不是「—」。</summary>
    public bool TempNeedAdmin { get; set; }

    // 语义配色（清晰区分各硬件维度，深浅主题分别校准 WCAG 对比度）
    private static readonly Color CpuC = Color.FromRgb(0x2E, 0x9B, 0xFF);
    private static readonly Color MemC = Color.FromRgb(0x4F, 0xE3, 0xD7);
    private static readonly Color GpuC = Color.FromRgb(0xF2, 0x72, 0xA8);
    private static readonly Color DownC = Color.FromRgb(0x30, 0xD1, 0x58);
    private static readonly Color UpC = Color.FromRgb(0xFF, 0x9F, 0x5A);
    private static readonly Color PowerC = Color.FromRgb(0xF5, 0xC2, 0x42);
    private static readonly Color DiskC = Color.FromRgb(0x7C, 0x9E, 0xFF);

    private static Color CpuTint(Palette p) => p.IsDark ? CpuC : Color.FromRgb(0x0B, 0x6E, 0xD6);
    private static Color MemTint(Palette p) => p.IsDark ? MemC : Color.FromRgb(0x0D, 0x8F, 0x84);
    private static Color GpuTint(Palette p) => p.IsDark ? GpuC : Color.FromRgb(0xC9, 0x3D, 0x7B);
    private static Color DownTint(Palette p) => p.IsDark ? DownC : Color.FromRgb(0x16, 0x94, 0x4A);
    private static Color UpTint(Palette p) => p.IsDark ? UpC : Color.FromRgb(0xD4, 0x5F, 0x1A);
    private static Color DiskTint(Palette p) => p.IsDark ? DiskC : Color.FromRgb(0x44, 0x65, 0xD8);
    private static Color PowerTint(Palette p) => p.IsDark ? PowerC : Color.FromRgb(0xC9, 0x88, 0x0A);

    private static string CompactDriveCap(DiskStat d)
    {
        static string F(double gb) => gb >= 1024 ? $"{gb / 1024:F1}T" : $"{gb:F0}G";
        return $"{F(d.UsedGB)}/{F(d.TotalGB)}";
    }

    /// <summary>温度分级：≤60° 绿 / 60°–90° 黄 / ≥90° 红（浅色主题自动加深保证高对比度）。</summary>
    private static Color TempColor(double t, Palette p)
    {
        if (p.IsDark) return RenderKit.ThermalColor(t);
        return t >= 90 ? Color.FromRgb(0xD6, 0x28, 0x28)
            : t > 60 ? Color.FromRgb(0xC6, 0x7B, 0x08)
            : Color.FromRgb(0x15, 0x8F, 0x48);
    }

    /// <summary>渐变画刷缓存（冻结，每帧零分配）。</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(int From, int To), LinearGradientBrush>
        _gradients = new();

    private static int Argb(Color c) => (c.A << 24) | (c.R << 16) | (c.G << 8) | c.B;

    private static LinearGradientBrush GradientOf(Color from, Color to)
        => _gradients.GetOrAdd((Argb(from), Argb(to)), _ =>
        {
            var g = new LinearGradientBrush(from, to, 0);
            g.Freeze();
            return g;
        });

    /// <summary>横向圆头渐变进度条。</summary>
    private static void GradientBar(DrawingContext dc, Rect r, double frac, Color from, Color to, Palette pal)
    {
        double rad = r.Height / 2;
        dc.DrawRoundedRectangle(RenderKit.Faint(pal.Track, pal.IsDark ? 0.82 : 0.9), null, r, rad, rad);
        double w = Math.Clamp(frac, 0, 1) * r.Width;
        if (w < 2) return;
        double drawW = Math.Max(r.Height, w);
        if (drawW > r.Width) drawW = r.Width;
        dc.DrawRoundedRectangle(GradientOf(from, to), null,
            RenderKit.SafeRect(r.X, r.Y, drawW, r.Height), rad, rad);
    }

    /// <summary>紧凑微胶囊标签（温度 / 状态 / 盘符）。</summary>
    private static double DrawMiniPill(DrawingContext dc, double x, double cy, string text, Color tint, double ppd,
        double bgOpacity = 0.16, double fontSize = 9.5, bool strong = true)
    {
        var ft = RenderKit.Text(text, fontSize, tint, strong, ppd);
        double pw = ft.WidthIncludingTrailingWhitespace + 9;
        double ph = 15;
        var rect = RenderKit.SafeRect(x, cy - ph / 2, pw, ph);
        dc.DrawRoundedRectangle(RenderKit.Faint(tint, bgOpacity), null, rect, 4.5, 4.5);
        dc.DrawText(ft, new Point(rect.X + (pw - ft.WidthIncludingTrailingWhitespace) / 2, rect.Y + (ph - ft.Height) / 2 - 0.3));
        return pw;
    }

    /// <summary>绘制 Bento 卡片容器（圆角背景 + 极细高光边框）。</summary>
    private static void DrawCard(DrawingContext dc, Rect rect, Palette pal)
    {
        double rad = pal.SquareCorners ? 3 : 11;
        var bg = pal.IsDark ? RenderKit.Faint(pal.SurfaceAlt, 0.92) : RenderKit.BrushOf(pal.SurfaceAlt);
        var border = RenderKit.PenOf(pal.Track, 0.85, pal.IsDark ? 0.58 : 0.72);
        dc.DrawRoundedRectangle(bg, border, rect, rad, rad);
    }

    // 电池读数缓存（避免每帧复制设备表）
    private static DeviceInfo? _batteryCache;
    private static DateTime _batteryAt = DateTime.MinValue;

    private static DeviceInfo? BatteryDevice()
    {
        if ((DateTime.Now - _batteryAt).TotalSeconds < 2) return _batteryCache;
        _batteryAt = DateTime.Now;
        _batteryCache = DeviceService.Snapshot.FirstOrDefault(d => d.Kind == "battery");
        return _batteryCache;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        var pt = e.GetPosition(this);
        if (_sortToggleRect.Contains(pt))
        {
            double mid = _sortToggleRect.X + _sortToggleRect.Width / 2;
            string next = pt.X < mid ? "cpu" : "mem";
            if (next == TopSort) next = TopSort == "cpu" ? "mem" : "cpu";
            TopSort = next;
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        if (_taskMgrRect.Contains(pt))
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("taskmgr.exe")
                {
                    UseShellExecute = true,
                });
            }
            catch { }
            e.Handled = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var pt = e.GetPosition(this);
        bool hSort = _sortToggleRect.Contains(pt);
        bool hTm = _taskMgrRect.Contains(pt);
        bool hCard = _procCardRect.Contains(pt);
        int hProc = -1;
        for (int i = 0; i < _procRowRects.Count; i++)
        {
            if (_procRowRects[i].Contains(pt)) { hProc = i; break; }
        }
        Cursor = (hSort || hTm) ? Cursors.Hand : Cursors.Arrow;
        if (hSort != _hoverSort || hTm != _hoverTaskMgr || hProc != _hoverProcIdx || hCard != _hoverProcCard)
        {
            _hoverSort = hSort;
            _hoverTaskMgr = hTm;
            _hoverProcCard = hCard;
            _hoverProcIdx = hProc;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoverSort || _hoverTaskMgr || _hoverProcIdx != -1 || _hoverProcCard)
        {
            _hoverSort = false;
            _hoverTaskMgr = false;
            _hoverProcCard = false;
            _hoverProcIdx = -1;
            Cursor = Cursors.Arrow;
            InvalidateVisual();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        var pal = Palette ?? Palette.Dark;
        double W = ActualWidth, H = ActualHeight;
        if (W < 140 || H < 100) return;

        // 透明底保障全区域鼠标移动/离开命中
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, W, H));

        // 按住 Ctrl 临时暂停监控刷新（借鉴 Argus），松开自动恢复实时快照
        bool ctrlPaused = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        MonitorSnapshot? s;
        ThermalSnapshot? th;
        if (ctrlPaused && _pausedSnapshot is not null)
        {
            s = _pausedSnapshot;
            th = _pausedThermal;
        }
        else
        {
            s = Snapshot;
            th = Thermal;
            _pausedSnapshot = s;
            _pausedThermal = th;
        }
        double ppd = Ppd;

        bool showTopProc = Want("topproc") && W >= 320;
        const double colGap = 8;
        const double cardGap = 7;
        double leftW = showTopProc ? Math.Floor(W * 0.595) : W;
        double rightX = leftW + colGap;
        double rightW = W - rightX;

        // 动态计算左栏三张卡片高度（按可见开关自适应分配，彻底杜绝溢出或大片空白）
        bool showCpuCard = Want("cpu") || Want("cores") || Want("gpu");
        bool showMemCard = Want("mem") || Want("disk");
        bool showNetCard = Want("net") || Want("power");

        var leftCards = new List<(string Id, double Weight, double MinH)>(3);
        if (showCpuCard)
        {
            double wCpu = (Want("cpu") ? 1.15 : 0) + (Want("cores") ? 1.05 : 0) + (Want("gpu") ? 0.85 : 0);
            leftCards.Add(("cpu", Math.Max(1.0, wCpu), Want("cores") ? 104 : 68));
        }
        if (showMemCard)
        {
            double wMem = (Want("mem") ? 1.05 : 0) + (Want("disk") ? 1.10 : 0);
            leftCards.Add(("mem", Math.Max(0.9, wMem), 68));
        }
        if (showNetCard)
        {
            double wNet = (Want("net") ? 1.05 : 0) + (Want("power") ? 0.65 : 0);
            leftCards.Add(("net", Math.Max(0.8, wNet), 56));
        }

        if (leftCards.Count > 0)
        {
            double totalGap = cardGap * (leftCards.Count - 1);
            double availH = Math.Max(60, H - totalGap - 2);
            double sumWeight = 0;
            foreach (var c in leftCards) sumWeight += c.Weight;

            double y = 1;
            for (int i = 0; i < leftCards.Count; i++)
            {
                var card = leftCards[i];
                double ch = i == leftCards.Count - 1
                    ? Math.Max(48, H - 1 - y)
                    : Math.Max(card.MinH, Math.Floor(availH * (card.Weight / sumWeight)));
                if (y + ch > H - 1) ch = Math.Max(40, H - 1 - y);
                var rect = RenderKit.SafeRect(0, y, leftW, ch);
                DrawCard(dc, rect, pal);

                switch (card.Id)
                {
                    case "cpu":
                        DrawCpuGpuCard(dc, pal, s, th, rect, ppd);
                        break;
                    case "mem":
                        DrawMemDiskCard(dc, pal, s, th, rect, ppd);
                        break;
                    case "net":
                        DrawNetPowerCard(dc, pal, s, th, rect, ppd);
                        break;
                }
                y += ch + cardGap;
            }
        }

        if (showTopProc)
        {
            var rightRect = RenderKit.SafeRect(rightX, 1, rightW, Math.Max(80, H - 2));
            DrawCard(dc, rightRect, pal);
            DrawTopProcessesCard(dc, pal, s, rightRect, ppd);
        }
        else
        {
            _sortToggleRect = Rect.Empty;
            _taskMgrRect = Rect.Empty;
            _procCardRect = Rect.Empty;
            _procRowRects.Clear();
        }

        if (ctrlPaused)
        {
            var badgeFt = RenderKit.Text("已暂停", 9, pal.Accent, true, ppd);
            double bw = badgeFt.WidthIncludingTrailingWhitespace + 12;
            var badgeRect = RenderKit.SafeRect(W - bw - 6, 4, bw, 16);
            dc.DrawRoundedRectangle(RenderKit.Faint(pal.Surface, 0.92), RenderKit.PenOf(pal.Accent, 0.9, 0.7), badgeRect, 8, 8);
            dc.DrawText(badgeFt, new Point(badgeRect.X + 6, badgeRect.Y + (16 - badgeFt.Height) / 2));
        }
    }

    /// <summary>左栏卡片 1：CPU 读数与实时走势 + 逐核负载柱 + GPU 独立状态条。</summary>
    private void DrawCpuGpuCard(DrawingContext dc, Palette pal, MonitorSnapshot? s, ThermalSnapshot? th, Rect card, double ppd)
    {
        const double padX = 11;
        double x0 = card.X + padX;
        double iw = Math.Max(60, card.Width - padX * 2);
        double y = card.Y + 8;

        bool hasCpu = Want("cpu");
        bool hasCores = Want("cores") && s?.CoreUsages is { Length: > 0 };
        bool hasGpu = Want("gpu") && s is not null;

        // 1. CPU 主行：色点 + CPU + 大号占用率 + 主频 + 温度胶囊 ｜ 右侧平滑走势曲线
        if (hasCpu)
        {
            double rowH = 26;
            double cy = y + rowH / 2;
            double bl = Math.Round(cy + 6.5);

            // 右侧走势图先定边界，左侧信息严格裁剪在 sparkX 之前，彻底零重叠
            double sparkW = Math.Clamp(iw * 0.28, 56, 84);
            double sparkX = card.Right - padX - sparkW;
            double leftLimit = sparkX - 8;

            // 左侧标签徽章 + 大号数字
            dc.DrawRoundedRectangle(RenderKit.BrushOf(CpuC), null,
                RenderKit.SafeRect(x0, cy - 6, 3, 12), 1.5, 1.5);
            double x = x0 + 7;

            var cpuLbl = RenderKit.Text("CPU", 10.5, pal.TextDim, true, ppd);
            RenderKit.Baseline(dc, cpuLbl, x, bl - 1);
            x += cpuLbl.WidthIncludingTrailingWhitespace + 6;

            double cpuVal = s?.CpuUsage ?? 0;
            Color cpuCol = s is null ? pal.Text : RenderKit.LevelColor(cpuVal, pal.Text, pal);
            var numFt = RenderKit.Text(s is null ? "—" : $"{Math.Round(cpuVal)}", 19, cpuCol, true, ppd);
            RenderKit.Baseline(dc, numFt, x, bl);
            x += numFt.WidthIncludingTrailingWhitespace + 1;

            var pctFt = RenderKit.Text("%", 10, pal.TextDim, true, ppd);
            RenderKit.Baseline(dc, pctFt, x, bl - 1);
            x += pctFt.WidthIncludingTrailingWhitespace + 7;

            if (s is not null)
            {
                double freqGHz = th?.CpuClockGHz is { } realClk && realClk > 0.1 ? realClk : s.CpuFrequencyGHz;
                if (freqGHz > 0.1)
                {
                    var freqFt = RenderKit.Text($"{freqGHz:F2}GHz", 9.5, pal.TextTertiary, false, ppd);
                    if (x + freqFt.WidthIncludingTrailingWhitespace + 6 <= leftLimit)
                    {
                        RenderKit.Baseline(dc, freqFt, x, bl - 1);
                        x += freqFt.WidthIncludingTrailingWhitespace + 6;
                    }
                }

                // 温度胶囊（有温度按分级着彩，非提权时显示紧凑「需提权」标签）
                if (th?.CpuTemp is { } ct)
                {
                    string tStr = $"{Math.Round(ct)}°";
                    if (x + 30 <= leftLimit)
                        DrawMiniPill(dc, x, cy, tStr, TempColor(ct, pal), ppd);
                }
                else if (TempNeedAdmin && x + 38 <= leftLimit)
                {
                    DrawMiniPill(dc, x, cy, "需提权", pal.Warning, ppd, bgOpacity: 0.14, fontSize: 8.5, strong: false);
                }
            }

            var cpuSparkArea = RenderKit.SafeRect(sparkX, y + 2, sparkW, rowH - 4);
            if (!ReferenceEquals(s, _cpuSparkSnap) || cpuSparkArea != _cpuSparkRect)
            {
                _cpuSparkSnap = s;
                _cpuSparkRect = cpuSparkArea;
                _cpuSparkGeos = RenderKit.BuildSparkGeometries(cpuSparkArea, CpuHistory, 36);
            }
            RenderKit.DrawSparkCached(dc, _cpuSparkGeos, CpuTint(pal));
            y += rowH + 6;
        }

        bool advancePeak = !ReferenceEquals(s, _lastPeakSnap);
        if (advancePeak) _lastPeakSnap = s;

        // 2. 逐核负载柱（最多 16 核，带峰值保持游标线）
        if (hasCores && s?.CoreUsages is { Length: > 0 } cores)
        {
            double gpuReserve = hasGpu ? 32 : 8;
            double bh = Math.Clamp(card.Bottom - y - gpuReserve - 4, 22, 42);
            int n = Math.Min(16, cores.Length);
            double gap = n > 12 ? 2.5 : 3.5;
            double bw = Math.Max(4, (iw - gap * (n - 1)) / n);
            var peakPen = RenderKit.PenOf(pal.Text, 1.3, 0.72);
            double rad = Math.Min(3.5, bw / 2);

            for (int i = 0; i < n; i++)
            {
                double v = Math.Clamp(cores[i] / 100.0, 0, 1);
                if (i < _corePeaks.Length)
                {
                    _corePeaks[i] = advancePeak
                        ? Math.Max(v, _corePeaks[i] * 0.965 - 0.004)
                        : Math.Max(v, _corePeaks[i]);
                }
                double peak = i < _corePeaks.Length ? _corePeaks[i] : v;

                double bx = x0 + i * (bw + gap);
                dc.DrawRoundedRectangle(RenderKit.Faint(pal.Track, pal.IsDark ? 0.78 : 0.85), null,
                    RenderKit.SafeRect(bx, y, bw, bh), rad, rad);

                double fill = Math.Max(3, v * bh);
                Color barCol = RenderKit.LevelColor(v * 100, i < n / 2 ? CpuTint(pal) : MemTint(pal), pal);
                dc.DrawRoundedRectangle(RenderKit.BrushOf(barCol), null,
                    RenderKit.SafeRect(bx, y + bh - fill, bw, fill), rad, rad);

                if (bw >= 5 && peak > 0.06)
                {
                    double py = Math.Clamp(y + bh - peak * bh, y + 2.5, y + bh - 2.5);
                    dc.DrawLine(peakPen, new Point(bx + 1.5, py), new Point(bx + bw - 1.5, py));
                }
            }
            y += bh + 6;
        }

        // 3. GPU 底部独立子行（发丝线隔开 + 百分比 + 温度 + 显存 + 紧凑进度条）
        if (hasGpu && s is not null && card.Bottom - y >= 22)
        {
            if (hasCpu || hasCores)
            {
                dc.DrawLine(RenderKit.PenOf(pal.Track, 0.8, 0.55),
                    new Point(x0, y), new Point(card.Right - padX, y));
                y += 5;
            }

            double rowH = Math.Max(18, card.Bottom - y - 5);
            double cy = y + rowH / 2;
            double bl = Math.Round(cy + 4.5);

            double gpuPct = Math.Max(s.GpuUsage, th?.GpuLoad ?? 0);

            // 右侧预留紧凑 GPU 进度条（与上方 CPU 曲线同宽对齐），永不和左侧读数撞车
            double barW = Math.Clamp(iw * 0.28, 56, 80);
            double barX = card.Right - padX - barW;
            double leftMax = barX - 8;

            dc.DrawRoundedRectangle(RenderKit.BrushOf(GpuTint(pal)), null,
                RenderKit.SafeRect(x0, cy - 5, 3, 10), 1.5, 1.5);
            double x = x0 + 7;

            var gLbl = RenderKit.Text("GPU", 10, pal.TextDim, true, ppd);
            RenderKit.Baseline(dc, gLbl, x, bl);
            x += gLbl.WidthIncludingTrailingWhitespace + 6;

            var gVal = RenderKit.Text($"{Math.Round(gpuPct)}%", 12.5,
                RenderKit.LevelColor(gpuPct, pal.Text, pal), true, ppd);
            RenderKit.Baseline(dc, gVal, x, bl);
            x += gVal.WidthIncludingTrailingWhitespace + 6;

            if (th?.GpuTemp is { } gt && x + 30 <= leftMax)
            {
                x += DrawMiniPill(dc, x, cy, $"{Math.Round(gt)}°", TempColor(gt, pal), ppd) + 6;
            }
            if (th?.GpuMemoryUsedGB is { } gmu && x + 46 <= leftMax)
            {
                string vram = th.GpuMemoryTotalGB is { } gtot && gtot > 0.5
                    ? $"显存 {gmu:F1}/{gtot:F0}G" : $"显存 {gmu:F1}G";
                var vFt = RenderKit.Trimmed(vram, 9.5, pal.TextTertiary, leftMax - x, false, ppd);
                RenderKit.Baseline(dc, vFt, x, bl);
                x += vFt.WidthIncludingTrailingWhitespace + 6;
            }
            else if (x + 48 <= leftMax)
            {
                string gpuTitle = !string.IsNullOrEmpty(th?.GpuHardwareName) ? th.GpuHardwareName : s.GpuName;
                if (!string.IsNullOrEmpty(gpuTitle))
                {
                    var nameFt = RenderKit.Trimmed(gpuTitle, 9.5, pal.TextTertiary, leftMax - x, false, ppd);
                    RenderKit.Baseline(dc, nameFt, x, bl);
                }
            }

            GradientBar(dc, RenderKit.SafeRect(barX, cy - 2.5, barW, 5), gpuPct / 100.0, GpuC, Color.FromRgb(0xC8, 0x6B, 0xFF), pal);
        }
    }

    /// <summary>左栏卡片 2：内存用量渐变条 + 磁盘活动读写与容量进度条。</summary>
    private void DrawMemDiskCard(DrawingContext dc, Palette pal, MonitorSnapshot? s, ThermalSnapshot? th, Rect card, double ppd)
    {
        const double padX = 11;
        double x0 = card.X + padX;
        double iw = Math.Max(60, card.Width - padX * 2);
        double y = card.Y + 8;

        bool hasMem = Want("mem");
        bool hasDisk = Want("disk") && s is not null;

        // 1. 内存区块
        if (hasMem)
        {
            double cy = y + 8;
            double bl = Math.Round(cy + 4.5);

            dc.DrawRoundedRectangle(RenderKit.BrushOf(MemTint(pal)), null,
                RenderKit.SafeRect(x0, cy - 5, 3, 10), 1.5, 1.5);
            double x = x0 + 7;

            var mLbl = RenderKit.Text("内存", 10.5, pal.TextDim, true, ppd);
            RenderKit.Baseline(dc, mLbl, x, bl);
            x += mLbl.WidthIncludingTrailingWhitespace + 6;

            double rightEdge = card.Right - padX;
            if (s is not null)
            {
                var mp = RenderKit.Text($"{Math.Round(s.MemoryUsagePercent)}%", 12.5,
                    RenderKit.LevelColor(s.MemoryUsagePercent, MemTint(pal), pal), true, ppd);
                double rightStart = rightEdge - mp.WidthIncludingTrailingWhitespace;
                RenderKit.Baseline(dc, mp, rightStart, bl);

                var used = RenderKit.Text($"{s.MemoryUsedGB:F1}", 12.5, pal.Text, true, ppd);
                var tot = RenderKit.Text($"/{s.MemoryTotalGB:F0}GB", 10, pal.TextDim, false, ppd);
                RenderKit.Baseline(dc, used, x, bl); x += used.WidthIncludingTrailingWhitespace;
                RenderKit.Baseline(dc, tot, x, bl); x += tot.WidthIncludingTrailingWhitespace + 8;

                if (s.CommitLimitGB > 0.1 && rightStart - x >= 66)
                {
                    double cpct = s.CommitGB / s.CommitLimitGB * 100;
                    var cm = RenderKit.Trimmed($"提交 {s.CommitGB:F0}/{s.CommitLimitGB:F0}G", 9.5,
                        RenderKit.LevelColor(cpct, pal.TextTertiary, pal), rightStart - x - 6, false, ppd);
                    RenderKit.Baseline(dc, cm, x, bl);
                }
            }
            else
            {
                var wait = RenderKit.Text("—", 12, pal.TextDim, true, ppd);
                RenderKit.Baseline(dc, wait, x, bl);
            }

            y += 20;
            double memFrac = s is null ? 0 : Math.Clamp(s.MemoryUsagePercent / 100.0, 0, 1);
            GradientBar(dc, RenderKit.SafeRect(x0, y, iw, 5), memFrac, CpuTint(pal), MemTint(pal), pal);
            y += 11;
        }

        // 2. 磁盘区块（系统盘配容量条 + 可选副盘紧凑行）
        if (hasDisk && s is not null && card.Bottom - y >= 24)
        {
            if (hasMem)
            {
                dc.DrawLine(RenderKit.PenOf(pal.Track, 0.8, 0.55),
                    new Point(x0, y), new Point(card.Right - padX, y));
                y += 6;
            }

            var rows = new List<DiskStat>(2);
            if (s.Disks is { Length: > 0 } dl) rows.AddRange(dl);
            if (rows.Count == 0)
                rows.Add(new DiskStat
                {
                    Name = s.DriveName, ActivePercent = s.DiskUsagePercent,
                    ReadSpeed = s.DiskReadSpeed, WriteSpeed = s.DiskWriteSpeed,
                    UsedGB = s.DriveUsedGB, TotalGB = s.DriveTotalGB,
                });

            int maxRows = (card.Bottom - y) >= 44 ? 2 : 1;
            for (int idx = 0; idx < Math.Min(maxRows, rows.Count); idx++)
            {
                var d = rows[idx];
                double cy = y + 8;
                double bl = Math.Round(cy + 4.5);
                double rightEdge = card.Right - padX;

                // 右侧：容量配额
                double leftMax = rightEdge;
                if (d.TotalGB > 0.1)
                {
                    var capFt = RenderKit.Text(CompactDriveCap(d), 9.5, pal.TextTertiary, false, ppd);
                    leftMax = rightEdge - capFt.WidthIncludingTrailingWhitespace - 6;
                    RenderKit.Baseline(dc, capFt, rightEdge - capFt.WidthIncludingTrailingWhitespace, bl);
                }

                // 左侧：盘符微胶囊 + 活动% + 读写速度 + SSD 温度
                string letter = d.Name.Length > 0 ? $"{d.Name[..1]}:" : "D:";
                double x = x0 + DrawMiniPill(dc, x0, cy, letter, DiskTint(pal), ppd, bgOpacity: 0.18, fontSize: 9.5) + 6;

                var dPct = RenderKit.Text($"{Math.Round(d.ActivePercent)}%", 11.5,
                    RenderKit.LevelColor(d.ActivePercent, pal.Text, pal), true, ppd);
                RenderKit.Baseline(dc, dPct, x, bl);
                x += dPct.WidthIncludingTrailingWhitespace + 7;

                if (idx == 0 && th?.SsdTemp is { } st && x + 28 <= leftMax)
                {
                    x += DrawMiniPill(dc, x, cy, $"{Math.Round(st)}°", TempColor(st, pal), ppd, fontSize: 9) + 6;
                }

                if (leftMax - x >= 44)
                {
                    string rwText = $"读 {MonitorSnapshot.FormatSpeed(d.ReadSpeed)}  写 {MonitorSnapshot.FormatSpeed(d.WriteSpeed)}";
                    var rwFt = RenderKit.Trimmed(rwText, 9.5, pal.TextDim, leftMax - x, false, ppd);
                    RenderKit.Baseline(dc, rwFt, x, bl);
                }

                y += 18;
                if (idx == 0 && d.TotalGB > 0.1 && card.Bottom - y >= 6)
                {
                    GradientBar(dc, RenderKit.SafeRect(x0, y, iw, 4), d.UsedGB / d.TotalGB, MemTint(pal), DiskTint(pal), pal);
                    y += 7;
                }
            }
        }
    }

    /// <summary>左栏卡片 3：下行/上行双曲线 + 功耗 / 延迟 / 开机时长 / 矢量电池。</summary>
    private void DrawNetPowerCard(DrawingContext dc, Palette pal, MonitorSnapshot? s, ThermalSnapshot? th, Rect card, double ppd)
    {
        const double padX = 11;
        double x0 = card.X + padX;
        double iw = Math.Max(60, card.Width - padX * 2);
        double y = card.Y + 8;

        bool hasNet = Want("net") && s is not null;
        bool hasPower = Want("power");

        // 1. 上下行双曲线（左右等分两列，固定曲线起点零抖动且箭头紧贴数值）
        if (hasNet && s is not null)
        {
            double colW = (iw - 12) / 2;
            double rowH = hasPower ? Math.Min(30, Math.Max(22, card.Height * 0.48)) : Math.Max(26, card.Height - 16);
            double bl = Math.Round(y + 11.5);
            Color dnCol = DownTint(pal);
            Color upCol = UpTint(pal);
            const double speedReserve = 56;

            // 左：下行
            var di = RenderKit.Text("↓", 11.5, dnCol, true, ppd);
            RenderKit.Baseline(dc, di, x0, bl);
            var dr = RenderKit.Text(MonitorSnapshot.FormatSpeedFixed(s.DownloadSpeed).TrimStart(), 11.5, pal.Text, true, ppd);
            RenderKit.Baseline(dc, dr, x0 + 11, bl);
            double sx1 = x0 + Math.Max(speedReserve, 11 + dr.WidthIncludingTrailingWhitespace + 6);
            double sw1 = x0 + colW - sx1;
            if (sw1 >= 24)
            {
                var downArea = RenderKit.SafeRect(sx1, y + 1, sw1, rowH - 5);
                if (!ReferenceEquals(s, _downSparkSnap) || downArea != _downSparkRect)
                {
                    _downSparkSnap = s;
                    _downSparkRect = downArea;
                    _downSparkGeos = RenderKit.BuildSparkGeometries(downArea, DownHistory, 36);
                }
                RenderKit.DrawSparkCached(dc, _downSparkGeos, dnCol);
            }

            // 中间极淡竖分隔
            dc.DrawLine(RenderKit.PenOf(pal.Track, 0.8, 0.45),
                new Point(x0 + colW + 6, y + 2), new Point(x0 + colW + 6, y + rowH - 5));

            // 右：上行
            double x2 = x0 + colW + 12;
            var ui = RenderKit.Text("↑", 11.5, upCol, true, ppd);
            RenderKit.Baseline(dc, ui, x2, bl);
            var ur = RenderKit.Text(MonitorSnapshot.FormatSpeedFixed(s.UploadSpeed).TrimStart(), 11.5, pal.Text, true, ppd);
            RenderKit.Baseline(dc, ur, x2 + 11, bl);
            double sx2 = x2 + Math.Max(speedReserve, 11 + ur.WidthIncludingTrailingWhitespace + 6);
            double sw2 = card.Right - padX - sx2;
            if (sw2 >= 24)
            {
                var upArea = RenderKit.SafeRect(sx2, y + 1, sw2, rowH - 5);
                if (!ReferenceEquals(s, _upSparkSnap) || upArea != _upSparkRect)
                {
                    _upSparkSnap = s;
                    _upSparkRect = upArea;
                    _upSparkGeos = RenderKit.BuildSparkGeometries(upArea, UpHistory, 36);
                }
                RenderKit.DrawSparkCached(dc, _upSparkGeos, upCol);
            }

            y += rowH + 2;
        }

        // 2. 底部状态条：功耗 + Ping + 风扇/开机 ｜ 右侧精致矢量电池
        if (hasPower && card.Bottom - y >= 18)
        {
            if (hasNet)
            {
                dc.DrawLine(RenderKit.PenOf(pal.Track, 0.8, 0.55),
                    new Point(x0, y), new Point(card.Right - padX, y));
                y += 4;
            }

            double rowH = Math.Max(16, card.Bottom - y - 5);
            double cy = y + rowH / 2;
            double bl = Math.Round(cy + 4);
            double rightLimit = card.Right - padX;
            Color pwrCol = PowerTint(pal);

            // 先画右侧矢量电池并锁定右边界，防止左侧文字撞上电池
            var batDev = BatteryDevice();
            double? batPct = batDev?.Percent ?? s?.BatteryPercent;
            bool batCharging = (batDev?.Charging ?? false) || (batDev?.PluggedIn ?? false) || (s?.BatteryCharging ?? false);
            if (batPct is { } bpVal)
            {
                int pctInt = (int)Math.Round(Math.Clamp(bpVal, 0, 100));
                Color bc = batCharging ? DownTint(pal)
                         : pctInt <= 20 ? pal.Up
                         : pctInt <= 40 ? pal.Warning
                         : CpuTint(pal);
                var pctTxt = RenderKit.Text($"{pctInt}%", 11, pal.Text, true, ppd);
                double txtX = rightLimit - pctTxt.WidthIncludingTrailingWhitespace;
                RenderKit.Baseline(dc, pctTxt, txtX, bl);

                double iconW = 20, iconH = 10;
                double iconX = txtX - 5 - iconW - 2.5;
                double iconY = cy - iconH / 2;
                dc.DrawRoundedRectangle(null, RenderKit.PenOf(bc, 1.25, 0.92),
                    RenderKit.SafeRect(iconX, iconY, iconW, iconH), 2.5, 2.5);
                dc.DrawRoundedRectangle(RenderKit.BrushOf(bc), null,
                    RenderKit.SafeRect(iconX + iconW + 1, iconY + 2.8, 1.8, 4.4), 0.7, 0.7);
                double fillW = Math.Max(2, (iconW - 4) * (pctInt / 100.0));
                dc.DrawRoundedRectangle(RenderKit.BrushOf(bc), null,
                    RenderKit.SafeRect(iconX + 2, iconY + 2, fillW, iconH - 4), 1.2, 1.2);

                double nextLimit = iconX - 6;
                if (batCharging)
                {
                    var bBolt = RenderKit.Text("⚡", 8.5, pwrCol, true, ppd);
                    dc.DrawText(bBolt, new Point(iconX - bBolt.Width - 2, iconY - 1));
                    nextLimit = iconX - bBolt.Width - 7;
                }
                rightLimit = nextLimit;
            }

            // 左侧状态项（按优先级依次放：功耗 → Ping → 风扇/主板 → 已开机，空间不足自动停止绝不重叠）
            double x = x0;
            var bolt = RenderKit.Text("⚡", 10.5, pwrCol, ppd: ppd);
            RenderKit.Baseline(dc, bolt, x, bl);
            x += 13;

            string power = th?.CpuPower is { } p && p > 0.01 ? $"{p:F1}W"
                : th?.PlatformPower is { } pp && pp > 0.01 ? $"{pp:F1}W"
                : th?.GpuPower is { } gp && gp > 0.01 ? $"{gp:F1}W" : "—";
            var pw = RenderKit.Text(power, 10.5, pal.Text, true, ppd);
            RenderKit.Baseline(dc, pw, x, bl);
            x += pw.WidthIncludingTrailingWhitespace + 8;

            if (s is not null && s.PingMs >= 0 && x + 44 <= rightLimit)
            {
                var pc = s.PingMs <= 50 ? DownTint(pal) : s.PingMs <= 120 ? pal.Warning : pal.Up;
                x += DrawMiniPill(dc, x, cy, $"{s.PingMs}ms", pc, ppd, bgOpacity: 0.14, fontSize: 9) + 7;
            }

            string? extra = (th?.CpuFanRpm ?? th?.GpuFanRpm) is { } f && f > 0.01
                ? $"{Math.Round(f)} rpm"
                : th?.MotherboardTemp is { } mb ? $"主板 {Math.Round(mb)}°" : null;
            if (extra is not null && rightLimit - x >= 48)
            {
                var exFt = RenderKit.Trimmed(extra, 9.5, pal.TextDim, rightLimit - x, false, ppd);
                RenderKit.Baseline(dc, exFt, x, bl);
                x += exFt.WidthIncludingTrailingWhitespace + 7;
            }

            if (s is not null && s.UptimeHours > 0 && rightLimit - x >= 50)
            {
                var upFt = RenderKit.Trimmed($"运行 {MonitorSnapshot.FormatUptime(s.UptimeHours)}", 9.5, pal.TextTertiary, rightLimit - x, false, ppd);
                RenderKit.Baseline(dc, upFt, x, bl);
            }
        }
    }

    /// <summary>右栏整高卡片：进程榜（CPU/内存胶囊开关 + 真实图标 + 迷你占比条 + 任务管理器 + 底部今日/会话流量盒）。</summary>
    private void DrawTopProcessesCard(DrawingContext dc, Palette pal, MonitorSnapshot? s, Rect card, double ppd)
    {
        _procCardRect = card;
        const double padX = 10;
        double x0 = card.X + padX;
        double iw = Math.Max(80, card.Width - padX * 2);
        double y = card.Y + 8;

        // 1. 卡片顶栏：标题 + CPU|内存 分段胶囊开关
        double headCy = y + 10;
        dc.DrawRoundedRectangle(RenderKit.BrushOf(pal.Accent), null,
            RenderKit.SafeRect(x0, headCy - 5.5, 3, 11), 1.5, 1.5);
        var titleFt = RenderKit.Text("进程榜", 11, pal.Text, true, ppd);
        dc.DrawText(titleFt, new Point(x0 + 7, headCy - titleFt.Height / 2));

        const double segW = 70, segH = 20;
        _sortToggleRect = RenderKit.SafeRect(card.Right - padX - segW, y, segW, segH);
        dc.DrawRoundedRectangle(
            RenderKit.Faint(pal.Track, _hoverSort ? 1.0 : 0.85), null, _sortToggleRect, 10, 10);
        double halfW = segW / 2;
        var selRect = RenderKit.SafeRect(_sortToggleRect.X + (TopSort == "cpu" ? 1.5 : halfW), y + 1.5, halfW - 1.5, segH - 3);
        dc.DrawRoundedRectangle(RenderKit.BrushOf(pal.Accent), null, selRect, 8.5, 8.5);
        Color activeTxt = (pal.Accent.R * 299 + pal.Accent.G * 587 + pal.Accent.B * 114) / 1000 > 155
            ? Color.FromRgb(0x14, 0x18, 0x20) : Colors.White;
        var cpuT = RenderKit.Text("CPU", 9, TopSort == "cpu" ? activeTxt : pal.TextDim, true, ppd);
        var memT = RenderKit.Text("内存", 9, TopSort == "mem" ? activeTxt : pal.TextDim, true, ppd);
        dc.DrawText(cpuT, new Point(_sortToggleRect.X + halfW / 2 - cpuT.Width / 2, y + (segH - cpuT.Height) / 2 - 0.3));
        dc.DrawText(memT, new Point(_sortToggleRect.X + halfW + halfW / 2 - memT.Width / 2, y + (segH - memT.Height) / 2 - 0.3));
        y += segH + 5;

        // 2. 元信息行：进程/线程数（自动截断不重叠） + 一键任务管理器
        _taskMgrRect = Rect.Empty;
        if (s is not null && s.ProcessCount > 0)
        {
            var tmLabel = RenderKit.Text("任务管理器 ›", 9, pal.Accent, true, ppd);
            double tmW = tmLabel.WidthIncludingTrailingWhitespace + 8;
            double tmX = card.Right - padX - tmW + 4;
            _taskMgrRect = RenderKit.SafeRect(tmX, y - 1, tmW, 15);
            if (_hoverTaskMgr)
                dc.DrawRoundedRectangle(RenderKit.Faint(pal.Accent, 0.16), null, _taskMgrRect, 5, 5);
            dc.DrawText(tmLabel, new Point(tmX + 4, y + (13 - tmLabel.Height) / 2));

            double cntMaxW = Math.Max(30, tmX - x0 - 4);
            var counts = RenderKit.Trimmed($"{s.ProcessCount}进程 · {s.ThreadCount}线程", 9, pal.TextTertiary, cntMaxW, false, ppd);
            dc.DrawText(counts, new Point(x0, y + (13 - counts.Height) / 2));
            y += 17;
        }

        dc.DrawLine(RenderKit.PenOf(pal.Track, 0.8, 0.55), new Point(x0, y), new Point(card.Right - padX, y));
        y += 6;

        // 3. 底部流量统计盒先留出固定高度，中间空间全部给进程列表（最多 6 条）
        double footBoxH = s is not null ? 38 : 0;
        double listBottom = card.Bottom - (footBoxH > 0 ? footBoxH + 10 : 8);

        _procRowRects.Clear();
        var rawTops = TopSort == "mem" ? s?.TopProcessesByMem : s?.TopProcesses;
        var tops = _procFreezer.Apply(rawTops, frozen: _hoverProcCard || _hoverProcIdx >= 0, sortKey: TopSort);
        if (tops is null || tops.Length == 0)
        {
            var wait = RenderKit.Text("采样中…", 10, pal.TextTertiary, ppd: ppd);
            dc.DrawText(wait, new Point(x0, y + 8));
        }
        else
        {
            int maxShow = Math.Clamp((int)Math.Floor((listBottom - y) / 27.0), 3, 7);
            int count = Math.Min(maxShow, tops.Length);
            double rowStep = count > 0 ? Math.Min(34, (listBottom - y) / count) : 28;

            // 归一化分母（内存按总内存或榜首 1.15 倍，CPU 按 100%）
            double memRef = s is not null && s.MemoryTotalGB > 0.5
                ? s.MemoryTotalGB * 1024.0 * 0.35
                : Math.Max(512.0, tops[0].MemoryMB * 1.15);

            for (int i = 0; i < count; i++)
            {
                var p = tops[i];
                var rowRect = RenderKit.SafeRect(x0 - 4, y, iw + 8, Math.Max(22, rowStep - 2));
                _procRowRects.Add(rowRect);

                if (i == _hoverProcIdx)
                    dc.DrawRoundedRectangle(RenderKit.Faint(pal.Text, pal.IsDark ? 0.06 : 0.05), null, rowRect, 6, 6);

                double iconY = y + 3;
                var icon = RenderKit.AppIcon(p.ExePath);
                if (icon is not null)
                {
                    dc.DrawImage(icon, RenderKit.SafeRect(x0, iconY, 14, 14));
                }
                else
                {
                    Color badgeCol = TopSort == "mem" ? MemTint(pal) : CpuTint(pal);
                    dc.DrawRoundedRectangle(RenderKit.Faint(badgeCol, 0.22), null,
                        RenderKit.SafeRect(x0, iconY, 14, 14), 4, 4);
                    var ini = RenderKit.Text(p.Name.Length > 0 ? p.Name[..1].ToUpperInvariant() : "?", 8.5, badgeCol, true, ppd);
                    dc.DrawText(ini, new Point(x0 + 7 - ini.Width / 2, iconY + 7 - ini.Height / 2));
                }

                string mainText;
                Color mainColor;
                double barFrac;
                Color barColor;
                if (TopSort == "mem")
                {
                    mainText = p.MemoryMB >= 1024 ? $"{p.MemoryMB / 1024:F1}G" : $"{p.MemoryMB:F0}M";
                    mainColor = pal.Text;
                    barFrac = Math.Clamp(p.MemoryMB / Math.Max(1, memRef), 0.04, 1.0);
                    barColor = MemTint(pal);
                }
                else
                {
                    mainText = $"{p.CpuPercent:F1}%";
                    mainColor = RenderKit.LevelColor(p.CpuPercent, pal.Text, pal);
                    barFrac = Math.Clamp(p.CpuPercent / 100.0, 0.02, 1.0);
                    barColor = RenderKit.LevelColor(p.CpuPercent, CpuTint(pal), pal);
                }

                var mainFt = RenderKit.Text(mainText, 10.5, mainColor, true, ppd);
                double mainX = card.Right - padX - mainFt.WidthIncludingTrailingWhitespace;
                dc.DrawText(mainFt, new Point(mainX, iconY + (14 - mainFt.Height) / 2));

                double nameMaxW = Math.Max(28, mainX - (x0 + 19) - 6);
                var nameFt = RenderKit.Trimmed(p.Name, 10.5, pal.Text, nameMaxW, false, ppd);
                dc.DrawText(nameFt, new Point(x0 + 19, iconY + (14 - nameFt.Height) / 2));

                // 迷你占比条（紧贴进程名下方，一眼分辨负载权重）
                double barY = iconY + 16.5;
                double barTotalW = Math.Max(24, card.Right - padX - (x0 + 19));
                dc.DrawRoundedRectangle(RenderKit.Faint(pal.Track, 0.6), null,
                    RenderKit.SafeRect(x0 + 19, barY, barTotalW, 2.4), 1.2, 1.2);
                dc.DrawRoundedRectangle(RenderKit.Faint(barColor, 0.85), null,
                    RenderKit.SafeRect(x0 + 19, barY, Math.Max(3, barTotalW * barFrac), 2.4), 1.2, 1.2);

                y += rowStep;
            }
        }

        // 4. 底部内嵌流量盒（今日累计 + 本次会话）
        if (s is not null)
        {
            var footBox = RenderKit.SafeRect(x0 - 2, card.Bottom - footBoxH - 6, iw + 4, footBoxH);
            dc.DrawRoundedRectangle(RenderKit.Faint(pal.Surface, pal.IsDark ? 0.58 : 0.72),
                RenderKit.PenOf(pal.Track, 0.7, 0.45), footBox, 7, 7);

            double fx = footBox.X + 8;
            double fw = Math.Max(40, footBox.Width - 16);
            double fy1 = footBox.Y + 5;
            double fy2 = footBox.Y + 21;

            DrawTrafficLine(dc, pal, "今日", s.TodayDownload, s.TodayUpload, fx, fy1, fw, strong: true, ppd);
            DrawTrafficLine(dc, pal, "会话", s.SessionDownload, s.SessionUpload, fx, fy2, fw, strong: false, ppd);
        }
    }

    private static void DrawTrafficLine(DrawingContext dc, Palette pal, string label, double downBytes, double upBytes,
        double x, double y, double w, bool strong, double ppd)
    {
        var lbl = RenderKit.Text(label, 9, strong ? pal.TextDim : pal.TextTertiary, strong, ppd);
        dc.DrawText(lbl, new Point(x, y));

        double colX = x + lbl.WidthIncludingTrailingWhitespace + 6;
        double remain = Math.Max(30, w - (colX - x));
        double half = remain / 2;

        var dTxt = RenderKit.Trimmed($"↓{MonitorSnapshot.FormatBytes(downBytes)}", 9,
            strong ? DownTint(pal) : pal.TextTertiary, half - 2, strong, ppd);
        dc.DrawText(dTxt, new Point(colX, y));

        var uTxt = RenderKit.Trimmed($"↑{MonitorSnapshot.FormatBytes(upBytes)}", 9,
            strong ? UpTint(pal) : pal.TextTertiary, half, strong, ppd);
        dc.DrawText(uTxt, new Point(colX + half, y));
    }
}
