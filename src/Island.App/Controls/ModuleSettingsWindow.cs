using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Island.App.Services;
using Island.App.Themes;
using Island.Core.Monitoring;

namespace Island.App.Controls;

/// <summary>
/// 通用「显示项设置」窗口（无边框 Bento 卡片风格）：
/// 顶部实时预览舞台 + 胶囊式可点击模块芯片（支持「全选 / 清空」）+ 底部主题色「完成」按钮。
/// </summary>
public sealed class ModuleSettingsWindow : Window
{
    public sealed record Module(string Key, string Label);

    private readonly IReadOnlyList<Module> _modules;
    private readonly Palette _p;
    private readonly FrameworkElement _preview;
    private readonly Func<(MonitorSnapshot? Snap, ThermalSnapshot? Thermal)> _current;
    private readonly Func<string?> _getItems;
    private readonly Action<string> _saveItems;
    private readonly Action<HashSet<string>?> _applyFilter;
    private readonly Action _onChanged;
    private readonly DispatcherTimer _timer;
    private readonly Dictionary<string, (Border Chip, Border Dot, TextBlock Label)> _chips = new();

    public ModuleSettingsWindow(
        string title,
        IReadOnlyList<Module> modules,
        Palette palette,
        FrameworkElement preview,
        Func<(MonitorSnapshot? Snap, ThermalSnapshot? Thermal)> current,
        Func<string?> getItems,
        Action<string> saveItems,
        Action<HashSet<string>?> applyFilter,
        Action onChanged)
    {
        _modules = modules;
        _p = palette;
        _preview = preview;
        _current = current;
        _getItems = getItems;
        _saveItems = saveItems;
        _applyFilter = applyFilter;
        _onChanged = onChanged;

        Width = 584;
        Height = preview.Height + 258;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;

        // 1. 实时预览舞台卡片
        var previewStage = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = RenderKit.Faint(_p.SurfaceAlt, _p.IsDark ? 0.65 : 0.85),
            BorderBrush = RenderKit.Faint(_p.Track, _p.IsDark ? 0.58 : 0.72),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(16, 12, 16, 10),
            Child = new Border
            {
                Height = preview.Height + 4,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = preview,
            },
        };

        // 2. 可点击胶囊模块芯片组
        var itemsPanel = new WrapPanel { Margin = new Thickness(16, 2, 16, 4) };
        var selected = Parse(getItems());
        foreach (var m in modules)
        {
            string key = m.Key;
            bool initOn = selected is null || selected.Contains(key);
            var dot = new Border
            {
                Width = 7, Height = 7, CornerRadius = new CornerRadius(3.5),
                Margin = new Thickness(0, 0, 7, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            var lbl = new TextBlock
            {
                Text = m.Label, FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(dot);
            row.Children.Add(lbl);

            var chip = new Border
            {
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(11, 6, 12, 6),
                Margin = new Thickness(0, 0, 8, 8),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
                Child = row,
            };
            _chips[key] = (chip, dot, lbl);
            UpdateChipVisual(key, initOn);

            chip.MouseLeftButtonUp += (_, e) =>
            {
                var cur = Parse(_getItems());
                bool nowOn = cur is null || cur.Contains(key);
                Toggle(key, !nowOn);
                e.Handled = true;
            };
            itemsPanel.Children.Add(chip);
        }

        var hint = new TextBlock
        {
            Text = "点击胶囊切换模块显隐；上方为每秒刷新的真实数据预览。",
            Foreground = RenderKit.BrushOf(_p.TextDim),
            FontSize = 11,
            Margin = new Thickness(18, 0, 16, 8),
        };

        var body = new StackPanel();
        body.Children.Add(previewStage);
        body.Children.Add(itemsPanel);
        body.Children.Add(hint);

        // 3. 底部栏：左侧「全选 / 清空」快捷按钮 + 右侧「完成」主按钮
        var footer = new DockPanel { LastChildFill = false };
        var leftBtns = new StackPanel { Orientation = Orientation.Horizontal };
        var selectAllBtn = FluentChrome.PillButton("全选", _p);
        selectAllBtn.Margin = new Thickness(0, 0, 8, 0);
        selectAllBtn.Click += (_, _) => SetAll(true);
        var clearBtn = FluentChrome.PillButton("清空", _p);
        clearBtn.Click += (_, _) => SetAll(false);
        leftBtns.Children.Add(selectAllBtn);
        leftBtns.Children.Add(clearBtn);
        DockPanel.SetDock(leftBtns, Dock.Left);
        footer.Children.Add(leftBtns);

        var doneBtn = FluentChrome.PillButton("完成", _p, primary: true);
        doneBtn.Width = 88;
        doneBtn.IsDefault = true;
        doneBtn.Click += (_, _) => Close();
        DockPanel.SetDock(doneBtn, Dock.Right);
        footer.Children.Add(doneBtn);

        FluentChrome.ApplyBentoWindow(this, title, _p, body, footer, resizable: false);

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(); }
        };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => RefreshPreview();
        _timer.Start();
        Closed += (_, _) => _timer.Stop();
        RefreshPreview();
    }

    private void UpdateChipVisual(string key, bool on)
    {
        if (!_chips.TryGetValue(key, out var item)) return;
        item.Chip.Background = on
            ? RenderKit.Faint(_p.Accent, _p.IsDark ? 0.18 : 0.12)
            : RenderKit.Faint(_p.SurfaceAlt, _p.IsDark ? 0.65 : 0.85);
        item.Chip.BorderBrush = on
            ? RenderKit.Faint(_p.Accent, 0.72)
            : RenderKit.Faint(_p.Track, 0.65);
        item.Dot.Background = RenderKit.BrushOf(on ? _p.Accent : _p.TextTertiary);
        item.Label.Foreground = RenderKit.BrushOf(on ? _p.Text : _p.TextDim);
        item.Label.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private void SyncAllChipVisuals()
    {
        var cur = Parse(_getItems());
        foreach (var m in _modules)
            UpdateChipVisual(m.Key, cur is null || cur.Contains(m.Key));
    }

    private void SetAll(bool allOn)
    {
        _saveItems(allOn ? "" : "none");
        SyncAllChipVisuals();
        _onChanged();
        RefreshPreview();
    }

    private void RefreshPreview()
    {
        var (snap, thermal) = _current();
        switch (_preview)
        {
            case IslandCanvas c:
                c.BodyRect = new Rect(0, 0, Math.Max(1, c.Width), Math.Max(1, c.Height));
                c.NeckStrength = 0;
                c.Snapshot = snap;
                c.Thermal = thermal;
                break;
            case MonitorPage m:
                m.Snapshot = snap;
                m.Thermal = thermal;
                break;
        }
        _applyFilter(Parse(_getItems()));
        _preview.InvalidateVisual();
    }

    private static HashSet<string>? Parse(string? items)
    {
        if (string.IsNullOrWhiteSpace(items)) return null;
        string text = items.Trim();
        if (string.Equals(text, "none", StringComparison.OrdinalIgnoreCase))
            return new HashSet<string>();
        var set = new HashSet<string>(text.Split(',', StringSplitOptions.RemoveEmptyEntries));
        return set.Count == 0 ? null : set;
    }

    private void Toggle(string key, bool on)
    {
        var set = Parse(_getItems())
            ?? new HashSet<string>(_modules.Select(m => m.Key));
        if (on) set.Add(key); else set.Remove(key);
        _saveItems(set.Count == 0 ? "none"
            : set.Count == _modules.Count ? ""
            : string.Join(',', _modules.Where(m => set.Contains(m.Key)).Select(m => m.Key)));
        SyncAllChipVisuals();
        _onChanged();
        RefreshPreview();
    }
}
