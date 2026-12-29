using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Island.App.Themes;
using Island.Core.Monitoring;

namespace Island.Avalonia;

/// <summary>
/// 剪贴板条目的「查看详情」窗口（第五十九轮，右键菜单项）。
/// 完整显示这一条的内容，并给出类型、来源时间、行数 / 尺寸等元信息。
/// 用标准 Avalonia Window（非岛体的无边框透明窗口），有标题栏、可缩放、Esc 关闭。
/// </summary>
public sealed class ClipDetailWindow : Window
{
    public ClipDetailWindow(SharedClipItem item, Palette? palette = null)
    {
        var pal = palette ?? Palette.Dark;
        Title = I18n.T("剪贴板详情");
        Width = 720; Height = 520;
        MinWidth = 380; MinHeight = 240;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(pal.Surface);
        Foreground = new SolidColorBrush(pal.Text);

        var textBrush = new SolidColorBrush(pal.Text);
        var dimBrush = new SolidColorBrush(pal.TextDim);

        // ---- 元信息栏：类型 / 时间 / 行数 / 字符数 ----
        var meta = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Margin = new Thickness(16, 12, 16, 0) };
        void Meta(string label, string value)
        {
            var sp = new StackPanel { Spacing = 1 };
            sp.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 11,
                Foreground = dimBrush,
            });
            sp.Children.Add(new TextBlock
            {
                Text = value,
                FontSize = 13,
                Foreground = textBrush,
            });
            meta.Children.Add(sp);
        }
        Meta(I18n.T("类型"), I18n.T(KindLabel(item.Kind)));
        Meta(I18n.T("复制时间"), item.At.ToString("yyyy-MM-dd HH:mm:ss"));
        if (item.Kind == SharedClipKind.Text || item.Kind == SharedClipKind.Code)
        {
            Meta(I18n.T("行数"), item.Lines.ToString());
            Meta(I18n.T("字符数"), item.Text.Length.ToString());
        }
        else if (item.Kind == SharedClipKind.Image && item.Image is { } img)
        {
            Meta(I18n.T("大小"), $"{img.Length / 1024} KB");
        }
        else if (item.Kind == SharedClipKind.Link)
        {
            Meta(I18n.T("链接"), item.Text);
        }
        if (item.Pinned) Meta(I18n.T("状态"), I18n.T("常驻（不按保留期清除）"));

        // ---- 正文：等宽字体、保留原始换行与缩进 ----
        var body = new TextBox
        {
            Text = item.Kind == SharedClipKind.Image && item.Image is { } png2
                ? $"{I18n.T("图片")} · {png2.Length / 1024} KB"
                : item.Text,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Menlo, SF Mono, Consolas, Monaco, monospace"),
            FontSize = 13,
            Background = new SolidColorBrush(pal.SurfaceAlt),
            Foreground = textBrush,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(16, 12),
            Margin = new Thickness(16, 10, 16, 16),
        };

        var root = new DockPanel();
        DockPanel.SetDock(meta, Dock.Top);
        root.Children.Add(meta);
        var scroll = new ScrollViewer
        {
            Content = body,
            HorizontalScrollBarVisibility = global::Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = global::Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
        root.Children.Add(scroll);
        Content = root;
        KeyDown += (_, e) =>
        {
            if (e.Key == global::Avalonia.Input.Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        };
    }

    private static string KindLabel(SharedClipKind k) => k switch
    {
        SharedClipKind.Link => "链接",
        SharedClipKind.Code => "代码",
        SharedClipKind.Color => "颜色",
        SharedClipKind.Image => "图片",
        _ => "文字",
    };
}
