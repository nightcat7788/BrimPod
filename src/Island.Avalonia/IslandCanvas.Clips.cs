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
    /// <summary>剪贴板页：20 条环形循环，两列各 10 条全部可见（纯本地内存，不写盘）。
    /// 按内容类型差异化显示（借鉴 BrimDeck）：链接 host 主色 + 🔗，颜色显示色块 + 等宽，代码等宽 + ⌘，点击粘回。</summary>
    private void DrawClipsPage(DrawingContext dc, Palette pal, Rect r, double y0)
    {
        ClipRows.Clear();
        ClipDeleteRows.Clear();
        ClipFilterButtons.Clear();
        _clipVisibleIdx.Clear();
        _fileRows.Clear();
        _filesClearBtn = default;
        ClipClearButton = default;
        ClipExportButton = default;
        ClipScrollBar = default;
        double x = r.X + 24, y = y0;
        if (Clips.Count == 0 && StagedFiles.Count == 0)
        {
            var t = RenderKit.Text("复制文字或拖入文件到灵动岛即可暂存", 12, pal.TextDim);
            dc.DrawText(t, new Point(x, y + 30));
            return;
        }

        // ---- 分类标签栏（参考图：全部 / ●常用 / ●工作 / ●代码）----
        // 彩色圆点沿用参考语义：常用青 / 工作绿 / 代码紫；"全部"无点。
        (string Id, string Label, Color? Dot)[] tabs =
        {
            ("all", "全部", null),
            ("common", "常用", Color.FromRgb(0x5F, 0xD3, 0xA0)),
            ("work", "工作", Color.FromRgb(0x60, 0xC0, 0x78)),
            ("code", "代码", Color.FromRgb(0x8E, 0x9B, 0xF5)),
        };
        double tx = x;
        foreach (var (id, label, dot) in tabs)
        {
            bool active = _clipFilter == id;
            double dotW = dot is { } ? 8 : 0;
            var lt = RenderKit.Text(label, 11, active ? pal.Text : pal.TextDim, active);
            var box = SafeRect(tx - 7, y - 5, dotW + lt.WidthIncludingTrailingWhitespace + 14, 22);
            if (active)
                dc.DrawRectangle(RenderKit.Faint(pal.Accent, 0.18), null, new RoundedRect(box, 7));
            if (dot is { } dc0)
            {
                dc.DrawEllipse(RenderKit.BrushOf(dc0), null, new Point(tx, y + 6), 3, 3);
            }
            dc.DrawText(lt, new Point(tx + dotW, y));
            ClipFilterButtons[id] = box;
            tx += box.Width + 2;
        }

        // 右上角从左到右：导出全部 · 计数 · 垃圾桶。
        // 【踩过的坑】三者必须从最右的图标出发、用图标的**真实边界**往左依次排。
        // 第五十九轮把垃圾桶移到这里时计数仍停在"最右端" → 图标压住计数（"5/20" 读成 "5量0"）。
        // 第一次修又把余量算反：DrawTrashIcon 的横向范围是 [x-5.6, x+5.6]（含 1.2px 描边），
        // 计数右缘 = trashRight - 8 却落到了 trashX+2 —— 仍压在图标中心上。
        // 这里以 IconHalf = 6 为图标半宽（取整上界），间距 8，不再依赖拍脑袋的数字。
        const double IconHalf = 6, IconGap = 8;
        double trashX = r.Right - 24 - 14;          // 垃圾桶中心：最右
        double iconLeft = trashX - IconHalf;        // 图标左缘
        int visibleCap = SharedClipRetention.DefaultMaxCount;
        int visibleTotal = Math.Min(visibleCap, Clips.Count);
        string countLabel = Clips.Count > visibleCap ? $"{visibleTotal}/{Clips.Count}" : $"{visibleTotal}/{visibleCap}";
        var count = RenderKit.Text(countLabel, 10, pal.TextTertiary);
        double countRight = iconLeft - IconGap;                                 // 计数右缘与图标留 8px
        double countX = countRight - count.WidthIncludingTrailingWhitespace;
        var export = RenderKit.Text("导出全部", 10, pal.TextDim);
        double exportX = countX - 10 - export.WidthIncludingTrailingWhitespace;  // 导出在计数左侧
        dc.DrawText(export, new Point(exportX, y));
        ClipExportButton = SafeRect(exportX - 6, y - 5, export.WidthIncludingTrailingWhitespace + 12, 22);
        dc.DrawText(count, new Point(countX, y));

        // 垃圾桶图标（BrimDeck 位置 —— 分类标签行的右端）
        DrawTrashIcon(dc, pal, trashX, y + 6);
        ClipClearButton = SafeRect(trashX - 7, y - 6, 20, 22);

        // ---- 筛选后的可见条目：记录 显示行→原始索引 的映射 ----
        var source = Clips.Take(20).Select((c, i) => (c, i)).ToList();
        if (_clipFilter != "all") source = source.Where(e => ClipTagOf(e.c) == _clipFilter).ToList();
        y += 30;   // 标签栏占一行

        if (source.Count == 0)
        {
            var none = RenderKit.Text("这个分类下暂无记录", 11, pal.TextDim);
            dc.DrawText(none, new Point(x, y + 10));
            return;
        }

        // 两列：左列前半、右列后半。每行 30px。
        double colW = (r.Width - 48 - 20) / 2;
        double rowH = 30;
        int perCol = (source.Count + 1) / 2;
        // 底部文件中转暂存条（有拖入文件时自动显示，对齐 Windows 版文件中转架）
        double fileStripH = StagedFiles.Count > 0 ? Math.Min(3, StagedFiles.Count) * 24 + 26 : 0;
        double listTop = y;
        double listBottom = r.Bottom - 8 - fileStripH;
        double viewH = Math.Max(rowH, listBottom - listTop);
        double rowsH = Math.Ceiling(source.Count / 2.0) * rowH;
        // 滚动偏移夹在合法范围：内容不足时为 0，超出时最多滚到底。
        _clipScroll = Math.Clamp(_clipScroll, 0, Math.Max(0, rowsH - viewH));
        _clipViewH = viewH;
        _clipContentH = rowsH;

        var clipViewport = SafeRect(r.X, listTop, r.Width, viewH);
        using (dc.PushClip(clipViewport))
        {
        for (int vis = 0; vis < source.Count; vis++)
        {
            var (c, origIdx) = source[vis];
            _clipVisibleIdx.Add(origIdx);
            double cx = x + (vis / perCol) * (colW + 20);
            double cy = listTop + (vis % perCol) * rowH - _clipScroll;
            // 完全在可见区外的行不画也不登记热区（避免滚出可见区的行遮挡顶部筛选标签）
            if (cy + rowH <= listTop || cy >= listBottom) continue;
            var rawRow = SafeRect(cx, cy, colW, rowH - 4).Intersect(clipViewport);
            if (rawRow.Width <= 0 || rawRow.Height <= 0) continue;
            ClipRows[vis] = rawRow;

            // 类型圆点（参考图每条左侧带颜色点）
            Color tagColor = ClipTagOf(c) switch
            {
                "code" => Color.FromRgb(0x8E, 0x9B, 0xF5),
                "work" => Color.FromRgb(0x60, 0xC0, 0x78),
                _ => Color.FromRgb(0x5F, 0xD3, 0xA0),
            };
            dc.DrawEllipse(RenderKit.BrushOf(tagColor), null, new Point(cx + 3, cy + 11), 2.5, 2.5);

            double textStart = cx + 12;
            double textW = colW - 12 - 66;   // 右侧给相对时间 + 删除留位
            Color color = vis == 0 ? pal.Text : pal.TextDim;

            switch (c.Kind)
            {
                case SharedClipKind.Link:
                {
                    if (Uri.TryCreate(c.Text.Trim(), UriKind.Absolute, out var u))
                    {
                        var host = RenderKit.Trimmed(u.Host, 11, pal.Accent, textW * 0.55, false);
                        dc.DrawText(host, new Point(textStart, cy));
                        var path = RenderKit.Trimmed(u.PathAndQuery, 10, pal.TextTertiary, textW - host.WidthIncludingTrailingWhitespace - 4, false);
                        dc.DrawText(path, new Point(textStart + host.WidthIncludingTrailingWhitespace + 4, cy + 1));
                    }
                    else { var p = RenderKit.Trimmed(c.Preview, 11, pal.Accent, textW, false); dc.DrawText(p, new Point(textStart, cy)); }
                    break;
                }
                case SharedClipKind.Color:
                {
                    if (ClipColorParser.ParseColor(c.Text) is { } col)
                        dc.DrawRectangle(RenderKit.BrushOf(col),
                            col.A < 255 ? RenderKit.PenOf(pal.Rim, 1, 0.8) : null,
                            new RoundedRect(SafeRect(textStart, cy + 3, 14, 14), 3));
                    var hex = RenderKit.Trimmed(c.Text.Trim().ToUpperInvariant(), 10.5, color, textW - 20, false);
                    dc.DrawText(hex, new Point(textStart + 20, cy + 1));
                    break;
                }
                case SharedClipKind.Code:
                {
                    // 代码用等宽字体（BrimDeck 同款）：等宽才能看出缩进与对齐关系。
                    var prev = RenderKit.MonoTrimmed(c.Preview, 10.5, color, textW, false);
                    dc.DrawText(prev, new Point(textStart, cy + 1));
                    break;
                }
                case SharedClipKind.Image:
                {
                    if (GetClipThumb(c) is { } tb)
                        dc.DrawImage(tb, SafeRect(textStart, cy + 2, Math.Min(56, tb.Size.Width * 18 / Math.Max(1, tb.Size.Height)), Math.Min(18, tb.Size.Height)));
                    var sz = RenderKit.Trimmed(c.Preview, 10.5, color, textW - 60, false);
                    dc.DrawText(sz, new Point(textStart + 60, cy + 3));
                    break;
                }
                default:
                {
                    var plain = RenderKit.Trimmed(c.Preview, 11, color, textW, false);
                    dc.DrawText(plain, new Point(textStart, cy));
                    break;
                }
            }

            // 右侧先画相对时间与删除 ×，再按剩余空间排布「+N 行」避免重叠
            double right = cx + colW;
            var tm = RenderKit.Text(RelTime(c.At), 9.5, pal.TextTertiary);
            double tmX = right - 20 - tm.WidthIncludingTrailingWhitespace;
            dc.DrawText(tm, new Point(tmX, cy + 2));
            if (c.Lines > 1 && c.Kind != SharedClipKind.Image)
            {
                var more = RenderKit.Text($"+{c.Lines - 1} 行", 9.5, pal.TextTertiary);
                double mx = textStart + Math.Min(textW, TextWidth(c, textW)) + 6;
                double maxMoreX = tmX - 6 - more.WidthIncludingTrailingWhitespace;
                if (maxMoreX > textStart + 24)
                    dc.DrawText(more, new Point(Math.Min(mx, maxMoreX), cy + 2));
            }
            var del = RenderKit.Text("×", 12, pal.TextDim);
            dc.DrawText(del, new Point(right - 4, cy + 1));
            var delRect = SafeRect(right - 10, cy - 2, 16, rowH - 4).Intersect(clipViewport);
            if (delRect.Width > 0 && delRect.Height > 0) ClipDeleteRows[vis] = delRect;
        }
        }   // ← 结束列表裁剪

        // 滚动条：内容超出可见区才画（右侧竖条，滑块高度按比例）
        if (rowsH > viewH + 2)
        {
            double trackX = r.Right - 8;
            double trackH = viewH;
            dc.DrawRectangle(RenderKit.Faint(pal.Hairline, 0.5), null,
                new RoundedRect(SafeRect(trackX, listTop, 3, trackH), 1.5));
            double ratio = viewH / rowsH;
            double thumbH = Math.Max(24, trackH * ratio);
            double maxScroll = rowsH - viewH;
            double thumbY = listTop + (maxScroll > 0 ? (_clipScroll / maxScroll) * (trackH - thumbH) : 0);
            dc.DrawRectangle(RenderKit.Faint(pal.TextDim, 0.45), null,
                new RoundedRect(SafeRect(trackX, thumbY, 3, thumbH), 1.5));
            ClipScrollBar = SafeRect(trackX - 4, listTop, 11, trackH);
        }
        else ClipScrollBar = new Rect();

        // 绘制底部文件中转暂存架（拖入文件后显示；点击在 Finder 中定位，点 × 移除）
        if (StagedFiles.Count > 0)
        {
            double fy = listBottom + 6;
            dc.DrawLine(RenderKit.PenOf(pal.Hairline, 1, 0.7), new Point(x, fy), new Point(r.Right - 24, fy));
            fy += 6;
            var fh = RenderKit.Text($"文件中转（{StagedFiles.Count}）· 点击定位", 10, pal.TextTertiary, true);
            dc.DrawText(fh, new Point(x, fy));
            var fclr = RenderKit.Text("清空文件", 10, pal.TextDim);
            double fclrX = r.Right - 24 - fclr.WidthIncludingTrailingWhitespace;
            dc.DrawText(fclr, new Point(fclrX, fy));
            _filesClearBtn = SafeRect(fclrX - 6, fy - 3, fclr.WidthIncludingTrailingWhitespace + 12, 18);
            fy += 18;
            foreach (var sf in StagedFiles.Take(3))
            {
                var rowRect = SafeRect(x, fy, r.Width - 48, 22);
                var nm = RenderKit.Trimmed($"📄 {sf.Name}", 11, pal.Text, r.Width - 130, false);
                dc.DrawText(nm, new Point(x, fy + 2));
                var sz = RenderKit.Text(sf.SizeText, 9.5, pal.TextTertiary);
                dc.DrawText(sz, new Point(r.Right - 46 - sz.WidthIncludingTrailingWhitespace, fy + 4));
                var dx = RenderKit.Text("×", 12, pal.TextDim);
                dc.DrawText(dx, new Point(r.Right - 30, fy + 2));
                var delRect = SafeRect(r.Right - 36, fy, 16, 22);
                _fileRows.Add((sf.FullPath, rowRect, delRect));
                fy += 24;
            }
        }
    }

    private readonly Dictionary<SharedClipItem, global::Avalonia.Media.IImage> _clipThumbs = new();

    /// <summary>剪贴板条目被删或清空后，立即释放并移除对应缩略图缓存（防止已删截图滞留内存）。</summary>
    private void PruneClipThumbs(IReadOnlyList<SharedClipItem> current)
    {
        if (_clipThumbs.Count == 0) return;
        if (current.Count == 0)
        {
            foreach (var img in _clipThumbs.Values)
                if (img is IDisposable disp) { try { disp.Dispose(); } catch { } }
            _clipThumbs.Clear();
            return;
        }
        List<SharedClipItem>? stale = null;
        foreach (var k in _clipThumbs.Keys)
        {
            bool keep = false;
            for (int i = 0; i < current.Count; i++)
            {
                if (current[i].At == k.At && ReferenceEquals(current[i].Image, k.Image))
                {
                    keep = true;
                    break;
                }
            }
            if (!keep) (stale ??= new List<SharedClipItem>()).Add(k);
        }
        if (stale is not null)
        {
            foreach (var k in stale)
            {
                if (_clipThumbs.Remove(k, out var oldImg) && oldImg is IDisposable disp)
                {
                    try { disp.Dispose(); } catch { }
                }
            }
        }
    }

    /// <summary>图片剪贴项的缩略图（解码一次缓存；ClipItem 是 record，按值相等）。</summary>
    private global::Avalonia.Media.IImage? GetClipThumb(SharedClipItem c)
    {
        if (c.Image is not { } png) return null;
        if (_clipThumbs.TryGetValue(c, out var cached)) return cached;
        try
        {
            using var ms = new System.IO.MemoryStream(png);
            var full = global::Avalonia.Media.Imaging.Bitmap.DecodeToWidth(ms, 112);
            if (_clipThumbs.Count >= 24)
            {
                foreach (var k in _clipThumbs.Keys.Take(4).ToList())
                {
                    if (_clipThumbs.Remove(k, out var oldImg) && oldImg is IDisposable disp)
                    {
                        try { disp.Dispose(); } catch { }
                    }
                }
            }
            _clipThumbs[c] = full;
            return full;
        }
        catch { return null; }
    }

    /// <summary>剪贴板行热区（点击粘回）；键=显示行号，原始索引查 <see cref="_clipVisibleIdx"/>。</summary>
    public Dictionary<int, Rect> ClipRows { get; } = new();
    /// <summary>每行的删除小热区（行尾 ×）；键=显示行号。</summary>
    public Dictionary<int, Rect> ClipDeleteRows { get; } = new();
    /// <summary>剪贴板条目显示行号 → 原始 Clips 索引（筛选后行号与原始索引不一致，靠它映射，防止点错条目）。</summary>
    private readonly List<int> _clipVisibleIdx = new();

    /// <summary>
    /// 画剪贴板右键菜单浮层。自绘（不用 NSMenu）：这个浮窗没有系统焦点，
    /// NSMenu 的菜单跟踪跑不起来。
    /// </summary>
    private void DrawClipMenu(DrawingContext dc, Palette pal, Rect panel)
    {
        if (!_clipMenuOpen) return;
        _clipMenuItems.Clear();
        _clipMenuRects.Clear();

        // 菜单项：BrimDeck 右键菜单的精简版（macOS 无焦点浮窗里放太多项反而难用）
        var target = _clipMenuTarget >= 0 && _clipMenuTarget < Clips.Count ? Clips[_clipMenuTarget] : null;
        bool pinned = target?.Pinned == true;
        _clipMenuItems.Add(new ClipMenuItem("paste", "粘贴到当前窗口"));
        _clipMenuItems.Add(new ClipMenuItem("copy", "只复制不粘贴"));
        _clipMenuItems.Add(new ClipMenuItem("pin", pinned ? "取消常驻" : "标记常驻", pinned));
        _clipMenuItems.Add(new ClipMenuItem("detail", "查看详情"));
        _clipMenuItems.Add(new ClipMenuItem("delete", "删除"));

        const double itemH = 26, padX = 12, menuW = 152;
        double h = _clipMenuItems.Count * itemH + 10;
        // 贴着鼠标弹出，超出面板就往内收
        double mx = Math.Min(_clipMenuPos.X, panel.Right - menuW - 8);
        double my = Math.Min(_clipMenuPos.Y, panel.Bottom - h - 8);
        mx = Math.Max(panel.X + 8, mx);
        my = Math.Max(panel.Y + 8, my);

        // 浮层：比面板更亮的表面 + 描边 + 阴影（用两层不同透明度模拟）
        var rect = SafeRect(mx, my, menuW, h);
        dc.DrawRectangle(RenderKit.Faint(Colors.Black, 0.35), null, new RoundedRect(rect, 9));
        dc.DrawRectangle(RenderKit.BrushOf(pal.Elevated), RenderKit.PenOf(pal.Rim, 1, 0.9), new RoundedRect(rect, 9));

        double iy = my + 5;
        foreach (var it in _clipMenuItems)
        {
            var row = SafeRect(mx + 5, iy, menuW - 10, itemH);
            // 已勾选项：左侧打勾
            if (it.Checked)
            {
                var ck = RenderKit.Text("✓", 11, pal.Accent, true);
                dc.DrawText(ck, new Point(mx + padX, iy + 4));
            }
            var label = RenderKit.Text(it.Label, 11.5, it.Id == "delete" ? pal.Up : pal.Text);
            dc.DrawText(label, new Point(mx + padX + (it.Checked ? 14 : 0), iy + 4));
            _clipMenuRects[it.Id] = row;
            iy += itemH;
        }
    }
    /// <summary>当前分类标签：all/common/work/code。</summary>
    private string _clipFilter = "all";
    /// <summary>剪贴板列表滚动偏移（px）。内容超出可见区时可滚动。</summary>
    private double _clipScroll;
    /// <summary>剪贴板列表上一次的总内容高度（算滚动条比例用）。</summary>
    private double _clipContentH;
    /// <summary>剪贴板列表可见区高度。</summary>
    private double _clipViewH;
    /// <summary>分类标签热区，键=标签 id，供点击切换筛选。</summary>
    public Dictionary<string, Rect> ClipFilterButtons { get; } = new();
    /// <summary>「清空」按钮热区。</summary>
    public Rect ClipClearButton { get; private set; }
    /// <summary>「导出全部」按钮热区。</summary>
    public Rect ClipExportButton { get; private set; }
    /// <summary>滚动条热区（内容超出时有效，空 Rect = 无需滚动）。</summary>
    public Rect ClipScrollBar { get; private set; }

    // ==================== 剪贴板右键菜单（自绘浮层）====================
    // macOS 上这个浮窗没有系统焦点体系，NSMenu 弹不出来（也没法在无焦点窗口里
    // 走 AppKit 的菜单跟踪），所以自己画一个菜单层：记录每项热区，点谁执行谁。
    /// <summary>菜单项定义。</summary>
    public readonly record struct ClipMenuItem(string Id, string Label, bool Checked = false, bool Separator = false);

    private readonly List<ClipMenuItem> _clipMenuItems = new();
    private readonly Dictionary<string, Rect> _clipMenuRects = new();
    private bool _clipMenuOpen;
    private Point _clipMenuPos;
    private int _clipMenuTarget = -1;      // 菜单针对的剪贴板显示行号
    /// <summary>右键菜单项被点中（id 见 ClipMenuItem.Id），由宿主执行实际动作。</summary>
    public event Action<string>? ClipMenuAction;

    /// <summary>触发右键菜单动作（宿主点击命中后调用）。</summary>
    public void RaiseClipMenuAction(string id) => ClipMenuAction?.Invoke(id);

    /// <summary>右键菜单是否开着（宿主点击时先判它）。</summary>
    public bool ClipMenuVisible => _clipMenuOpen;
    /// <summary>菜单针对的条目显示行号（-1 = 无）。</summary>
    public int ClipMenuTarget => _clipMenuTarget;

    /// <summary>打开剪贴板右键菜单（针对某个显示行，内部自动映射到原始 Clips 索引）。</summary>
    public void OpenClipMenu(int visRow, Point at)
    {
        int origIdx = visRow >= 0 && visRow < _clipVisibleIdx.Count ? _clipVisibleIdx[visRow] : visRow;
        if (origIdx < 0 || origIdx >= Clips.Count) return;
        _clipMenuTarget = origIdx;
        _clipMenuPos = at;
        _clipMenuOpen = true;
        Dirty = true;
    }

    /// <summary>关闭右键菜单。</summary>
    public void CloseClipMenu()
    {
        if (!_clipMenuOpen) return;
        _clipMenuOpen = false;
        _clipMenuItems.Clear();
        _clipMenuRects.Clear();
        Dirty = true;
    }

    /// <summary>菜单里某项的命中（返回 id，未命中返回 null）。</summary>
    public string? HitClipMenu(Point pos)
    {
        if (!_clipMenuOpen) return null;
        foreach (var (id, rect) in _clipMenuRects)
            if (rect.Contains(pos)) return id;
        return null;
    }

    /// <summary>
    /// 剪贴板列表滚轮滚动。返回 true 表示已消费（避免被外层当成切视图）。
    /// </summary>
    public bool ScrollClips(double delta)
    {
        if (_clipContentH <= _clipViewH + 2) return false;
        _clipScroll = Math.Clamp(_clipScroll - delta, 0, Math.Max(0, _clipContentH - _clipViewH));
        Dirty = true;
        return true;
    }

    /// <summary>把一条剪贴记录归到参考图的四个标签之一（全部=不过滤）。基于已有 ClipKind，不编造来源。</summary>
    private static string ClipTagOf(SharedClipItem c) => c.Kind switch
    {
        SharedClipKind.Code => "code",       // 代码：紫点
        SharedClipKind.Link => "work",       // 链接：绿点（工作/资料链接）
        _ => "common",                 // 文字/颜色/图片：常用，青点
    };

    /// <summary>相对时间："刚刚" / "X分钟前" / "X小时前" / "X天前"。</summary>
    private static string RelTime(DateTime at)
    {
        var d = DateTime.Now - at;
        if (d.TotalSeconds < 60) return "刚刚";
        if (d.TotalMinutes < 60) return $"{Math.Max(1, (int)d.TotalMinutes)}分钟前";
        if (d.TotalHours < 24) return $"{(int)d.TotalHours}小时前";
        return $"{(int)d.TotalDays}天前";
    }
    /// <summary>用户点了一条剪贴板记录（宿主负责写回剪贴板）。</summary>
    public event Action<int>? ClipPicked;
    /// <summary>用户点了某行的删除 ×（敏感信息立刻清掉）。</summary>
    public event Action<int>? ClipDeleted;
    /// <summary>用户点了「清空」。</summary>
    public event Action? ClipCleared;
    /// <summary>用户点了「导出全部」（文字存 txt / 图片存 png 到下载目录）。</summary>
    public event Action? ClipExportAll;

    /// <summary>剪贴板页点击：命中标签/行返回 true。</summary>
    public bool HandleClipPress(Point pos)
    {
        if (!IsExpanded || Page != "clips") return false;
        // 标签切换（最优先）
        foreach (var (id, rect) in ClipFilterButtons)
            if (rect.Contains(pos))
            {
                if (_clipFilter != id) { _clipFilter = id; Dirty = true; }
                return true;
            }
        // 删除 × 优先于整行点击（× 在行热区内，先判小热区）
        foreach (var (vis, rect) in ClipDeleteRows)
            if (rect.Contains(pos))
            {
                if (vis < _clipVisibleIdx.Count) ClipDeleted?.Invoke(_clipVisibleIdx[vis]);
                return true;
            }
        if (_filesClearBtn.Contains(pos)) { FilesClearRequested?.Invoke(); return true; }
        foreach (var (path, rowRect, delRect) in _fileRows)
        {
            if (delRect.Contains(pos)) { FileRemoveRequested?.Invoke(path); return true; }
            if (rowRect.Contains(pos)) { FileRevealRequested?.Invoke(path); return true; }
        }
        if (ClipClearButton.Contains(pos)) { ClipCleared?.Invoke(); return true; }
        if (ClipExportButton.Contains(pos)) { ClipExportAll?.Invoke(); return true; }
        foreach (var (vis, rect) in ClipRows)
            if (rect.Contains(pos))
            {
                if (vis < _clipVisibleIdx.Count) ClipPicked?.Invoke(_clipVisibleIdx[vis]);
                return true;
            }
        return false;
    }

    /// <summary>一条剪贴记录在预览区实际占用的宽度（用于把「+N 行」标在文本右侧）。</summary>
    private static double TextWidth(SharedClipItem c, double maxW)
    {
        var t = c.Kind switch
        {
            SharedClipKind.Code => RenderKit.MonoTrimmed(c.Preview, 10.5, Colors.White, maxW, false),
            SharedClipKind.Link => RenderKit.Trimmed(c.Preview, 11, Colors.White, maxW, false),
            SharedClipKind.Color => RenderKit.Trimmed(c.Preview, 10.5, Colors.White, maxW - 20, false),
            SharedClipKind.Image => RenderKit.Trimmed(c.Preview, 10.5, Colors.White, maxW - 60, false),
            _ => RenderKit.Trimmed(c.Preview, 11, Colors.White, maxW, false),
        };
        return Math.Min(t.WidthIncludingTrailingWhitespace, maxW);
    }

    /// <summary>垃圾桶图标（描边式，12×12）：桶盖 + 提手 + 桶身。
    /// 剪贴板页「清空」按钮用（BrimDeck 位置：分类标签行右端）。
    /// 不走 Glyph 枚举 —— 那套几何都按 12×12 网格缓存，塞一个只此一处用的图标不划算。
}
