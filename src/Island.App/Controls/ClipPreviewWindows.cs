using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Island.App.Services;
using Island.App.Themes;
using Island.Core.Monitoring;

namespace Island.App.Controls;

/// <summary>
/// 剪贴板条目的「查看详情」弹窗（Bento 可缩放无边框窗口，自动跟随深浅主题）：
/// 顶部胶囊元数据卡片 + 6px 细滚动条等宽正文框 + 一键复制与 Esc 关闭。
/// </summary>
public sealed class ClipDetailWindow : Window
{
    public ClipDetailWindow(ClipboardItem item, Palette? palette = null)
    {
        var p = palette ?? Palette.Dark;
        Width = 720;
        Height = 520;
        MinWidth = 420;
        MinHeight = 280;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var meta = new WrapPanel { Margin = new Thickness(16, 12, 16, 4) };
        void AddMeta(string label, string value, bool highlight = false)
        {
            var pill = new Border
            {
                CornerRadius = new CornerRadius(8),
                Background = highlight
                    ? RenderKit.Faint(p.Accent, p.IsDark ? 0.16 : 0.10)
                    : RenderKit.Faint(p.SurfaceAlt, p.IsDark ? 0.72 : 0.88),
                BorderBrush = RenderKit.Faint(highlight ? p.Accent : p.Track, 0.55),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 5, 10, 5),
                Margin = new Thickness(0, 0, 8, 6),
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new TextBlock
            {
                Text = label + " ",
                FontSize = 11,
                Foreground = RenderKit.BrushOf(p.TextDim),
                VerticalAlignment = VerticalAlignment.Center,
            });
            row.Children.Add(new TextBlock
            {
                Text = value,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = RenderKit.BrushOf(highlight ? p.Accent : p.Text),
                VerticalAlignment = VerticalAlignment.Center,
            });
            pill.Child = row;
            meta.Children.Add(pill);
        }

        AddMeta("类型", CategoryLabel(item.Category));
        AddMeta("时间", item.At.ToString("yyyy-MM-dd HH:mm:ss"));
        if (item.Category == "image" && item.ImagePng is { Length: > 0 } png)
        {
            AddMeta("大小", $"{Math.Max(1, png.Length / 1024)} KB");
        }
        else
        {
            AddMeta("行数", item.Lines.ToString());
            AddMeta("字符", item.Full.Length.ToString());
        }
        if (item.Pinned) AddMeta("状态", "★ 常驻不淘汰", highlight: true);

        var bodyBox = new TextBox
        {
            Text = item.Category == "image" && item.ImagePng is { Length: > 0 } p2
                ? I18n.T($"（图片条目，{Math.Max(1, p2.Length / 1024)} KB）")
                : item.Full,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI"),
            FontSize = 13,
            Background = Brushes.Transparent,
            Foreground = RenderKit.BrushOf(p.Text),
            CaretBrush = RenderKit.BrushOf(p.Accent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(12, 10, 12, 10),
        };

        var bodyCard = new Border
        {
            CornerRadius = new CornerRadius(11),
            Background = RenderKit.Faint(p.SurfaceAlt, p.IsDark ? 0.65 : 0.85),
            BorderBrush = RenderKit.Faint(p.Track, p.IsDark ? 0.58 : 0.72),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(16, 2, 16, 12),
            Child = bodyBox,
        };

        var bodyHost = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(meta, Dock.Top);
        bodyHost.Children.Add(meta);
        bodyHost.Children.Add(bodyCard);

        var status = new TextBlock
        {
            Text = "按 Esc 快速关闭",
            FontSize = 11.5,
            Foreground = RenderKit.BrushOf(p.TextDim),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
        };

        var copyBtn = FluentChrome.PillButton("复制全部", p, primary: true);
        copyBtn.Margin = new Thickness(0, 0, 8, 0);
        copyBtn.Click += (_, _) =>
        {
            bool ok = ClipboardService.CopyBack(item);
            status.Foreground = RenderKit.BrushOf(ok ? p.Accent : p.Warning);
            status.Text = I18n.T(ok ? "✓ 已复制到剪贴板" : "剪贴板被占用，请稍后重试");
        };
        var closeBtn = FluentChrome.PillButton("关闭", p);
        closeBtn.Click += (_, _) => Close();

        var footer = new DockPanel { LastChildFill = false };
        var leftActions = new StackPanel { Orientation = Orientation.Horizontal };
        leftActions.Children.Add(copyBtn);
        leftActions.Children.Add(status);
        DockPanel.SetDock(leftActions, Dock.Left);
        DockPanel.SetDock(closeBtn, Dock.Right);
        footer.Children.Add(leftActions);
        footer.Children.Add(closeBtn);

        FluentChrome.ApplyBentoWindow(this, "剪贴板详情", p, bodyHost, footer, resizable: true);

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(); }
        };
    }

    private static string CategoryLabel(string cat) => cat switch
    {
        "link" => "链接",
        "code" => "代码",
        "color" => "颜色",
        "image" => "图片",
        _ => "文本",
    };
}

/// <summary>
/// 剪贴板图片的大图预览弹窗（Bento 可缩放无边框窗口，自动跟随深浅主题）：
/// 支持 6px 细滚动条浏览原图、「存到下载」「复制图片」与 Esc 关闭。
/// </summary>
public sealed class ImagePreviewWindow : Window
{
    private readonly byte[] _png;
    private readonly Palette _p;
    private readonly TextBlock _status;

    public ImagePreviewWindow(byte[] png, string sourceName, Palette? palette = null)
    {
        _png = png;
        _p = palette ?? Palette.Dark;
        Width = 880;
        Height = 620;
        MinWidth = 440;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var img = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        string dimText = "";
        try
        {
            using var ms = new MemoryStream(png);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            img.Source = bmp;
            dimText = $" · {bmp.PixelWidth}×{bmp.PixelHeight}";
        }
        catch { }

        var scroll = new ScrollViewer
        {
            Content = img,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(12),
        };
        var canvasCard = new Border
        {
            CornerRadius = new CornerRadius(11),
            Background = RenderKit.Faint(_p.SurfaceAlt, _p.IsDark ? 0.65 : 0.85),
            BorderBrush = RenderKit.Faint(_p.Track, _p.IsDark ? 0.58 : 0.72),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(16, 12, 16, 12),
            Child = scroll,
        };

        _status = new TextBlock
        {
            Text = $"{Math.Max(1, png.Length / 1024)} KB{dimText} · {I18n.T("按 Esc 快速关闭")}",
            FontSize = 11.5,
            Foreground = RenderKit.BrushOf(_p.TextDim),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(10, 0, 10, 0),
        };

        var saveBtn = FluentChrome.PillButton("存到下载", _p, primary: true);
        saveBtn.Margin = new Thickness(0, 0, 8, 0);
        saveBtn.Click += (_, _) => SaveToDownloads();

        var copyBtn = FluentChrome.PillButton("复制图片", _p);
        copyBtn.Click += (_, _) =>
        {
            var fake = new ClipboardItem(DateTime.Now, "image", sourceName, "")
            {
                Category = "image",
                ImagePng = _png,
            };
            bool ok = ClipboardService.CopyBack(fake);
            _status.Foreground = RenderKit.BrushOf(ok ? _p.Accent : _p.Warning);
            _status.Text = I18n.T(ok ? "✓ 已复制图片，可直接 Ctrl+V 粘贴" : "复制失败，剪贴板正被占用");
        };

        var closeBtn = FluentChrome.PillButton("关闭", _p);
        closeBtn.Click += (_, _) => Close();

        var footer = new DockPanel { LastChildFill = false };
        var leftActions = new StackPanel { Orientation = Orientation.Horizontal };
        leftActions.Children.Add(saveBtn);
        leftActions.Children.Add(copyBtn);
        leftActions.Children.Add(_status);
        DockPanel.SetDock(leftActions, Dock.Left);
        DockPanel.SetDock(closeBtn, Dock.Right);
        footer.Children.Add(leftActions);
        footer.Children.Add(closeBtn);

        string cleanTitle = string.IsNullOrWhiteSpace(sourceName)
            ? I18n.T("剪贴板图片预览")
            : $"{I18n.T("剪贴板图片")} · {sourceName}";
        FluentChrome.ApplyBentoWindow(this, cleanTitle, _p, canvasCard, footer, resizable: true);

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(); }
        };
    }

    private void SaveToDownloads()
    {
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, $"剪贴板-{DateTime.Now:yyyyMMdd-HHmmss}.png");
            File.WriteAllBytes(path, _png);
            _status.Foreground = RenderKit.BrushOf(_p.Accent);
            _status.Text = I18n.T($"✓ 已保存到 {path}");
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
                {
                    UseShellExecute = true,
                });
            }
            catch { }
        }
        catch (Exception ex)
        {
            _status.Foreground = RenderKit.BrushOf(_p.Warning);
            _status.Text = I18n.T("保存失败：") + ex.Message;
        }
    }
}
