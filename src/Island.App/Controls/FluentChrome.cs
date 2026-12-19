using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shell;
using Island.App.Themes;
using Island.Core.Monitoring;

namespace Island.App.Controls;

/// <summary>
/// 二级弹窗与右键菜单共享的 Fluent / Bento 视觉组件：
/// - 无边框圆角窗口外壳（双层细描边免 DropShadowEffect 卡顿，支持可拖拽标题栏与可选缩放边框）；
/// - 随主题切换的圆角悬浮 ContextMenu / MenuItem / Separator 样式；
/// - 6px 细滚动条与统一胶囊按钮。
/// </summary>
internal static class FluentChrome
{
    public static Style ThinScrollBarStyle(Palette p)
    {
        string thumbColor = p.IsDark ? "#4DFFFFFF" : "#3D000000";
        string thumbHover = p.IsDark ? "#85FFFFFF" : "#6B000000";
        string xaml = $@"
<Style xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation""
       xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml""
       TargetType=""ScrollBar"">
    <Setter Property=""Width"" Value=""6""/>
    <Setter Property=""MinWidth"" Value=""6""/>
    <Setter Property=""Height"" Value=""6""/>
    <Setter Property=""MinHeight"" Value=""6""/>
    <Setter Property=""Background"" Value=""Transparent""/>
    <Setter Property=""Template"">
        <Setter.Value>
            <ControlTemplate TargetType=""ScrollBar"">
                <Grid Background=""Transparent"">
                    <Track x:Name=""PART_Track"" IsDirectionReversed=""True"">
                        <Track.Thumb>
                            <Thumb>
                                <Thumb.Template>
                                    <ControlTemplate TargetType=""Thumb"">
                                        <Border x:Name=""bar"" CornerRadius=""3"" Margin=""0.5,1.5"" Background=""{thumbColor}""/>
                                        <ControlTemplate.Triggers>
                                            <Trigger Property=""IsMouseOver"" Value=""True"">
                                                <Setter TargetName=""bar"" Property=""Background"" Value=""{thumbHover}""/>
                                            </Trigger>
                                        </ControlTemplate.Triggers>
                                    </ControlTemplate>
                                </Thumb.Template>
                            </Thumb>
                        </Track.Thumb>
                    </Track>
                </Grid>
            </ControlTemplate>
        </Setter.Value>
    </Setter>
    <Style.Triggers>
        <Trigger Property=""Orientation"" Value=""Horizontal"">
            <Setter Property=""Width"" Value=""Auto""/>
            <Setter Property=""Height"" Value=""6""/>
            <Setter Property=""Template"">
                <Setter.Value>
                    <ControlTemplate TargetType=""ScrollBar"">
                        <Grid Background=""Transparent"">
                            <Track x:Name=""PART_Track"" IsDirectionReversed=""False"">
                                <Track.Thumb>
                                    <Thumb>
                                        <Thumb.Template>
                                            <ControlTemplate TargetType=""Thumb"">
                                                <Border x:Name=""hbar"" CornerRadius=""3"" Margin=""1.5,0.5"" Background=""{thumbColor}""/>
                                                <ControlTemplate.Triggers>
                                                    <Trigger Property=""IsMouseOver"" Value=""True"">
                                                        <Setter TargetName=""hbar"" Property=""Background"" Value=""{thumbHover}""/>
                                                    </Trigger>
                                                </ControlTemplate.Triggers>
                                            </ControlTemplate>
                                        </Thumb.Template>
                                    </Thumb>
                                </Track.Thumb>
                            </Track>
                        </Grid>
                    </ControlTemplate>
                </Setter.Value>
            </Setter>
        </Trigger>
    </Style.Triggers>
</Style>";
        return (Style)XamlReader.Parse(xaml);
    }

    /// <summary>为 ContextMenu 注入随当前 Palette 动态刷新的 Fluent 圆角悬浮样式（无白边、支持子菜单与勾选点）。</summary>
    public static void ApplyContextMenuTheme(ContextMenu menu, Palette p)
    {
        string Hex(Color c) => $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}";
        string surf = Hex(p.Surface);
        string border = Hex(Color.FromArgb((byte)(p.IsDark ? 190 : 210), p.Track.R, p.Track.G, p.Track.B));
        string hover = p.IsDark ? "#1FFFFFFF" : "#14000000";
        string fg = Hex(p.Text);
        string fgDim = Hex(p.TextDim);
        string accent = Hex(p.Accent);
        string sep = Hex(Color.FromArgb((byte)(p.IsDark ? 120 : 150), p.Track.R, p.Track.G, p.Track.B));

        string xaml = $@"
<ResourceDictionary xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation""
                    xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml"">
    <Style TargetType=""Separator"">
        <Setter Property=""Template"">
            <Setter.Value>
                <ControlTemplate TargetType=""Separator"">
                    <Border Height=""1"" Margin=""8,4"" Background=""{sep}""/>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>
    <Style TargetType=""MenuItem"">
        <Setter Property=""Foreground"" Value=""{fg}""/>
        <Setter Property=""FontFamily"" Value=""Microsoft YaHei UI, Segoe UI""/>
        <Setter Property=""FontSize"" Value=""12""/>
        <Setter Property=""Template"">
            <Setter.Value>
                <ControlTemplate TargetType=""MenuItem"">
                    <Grid SnapsToDevicePixels=""True"">
                        <Border x:Name=""Bg"" CornerRadius=""7"" Margin=""4,1.5"" Padding=""8,6"" Background=""Transparent"">
                            <Grid>
                                <Grid.ColumnDefinitions>
                                    <ColumnDefinition Width=""18""/>
                                    <ColumnDefinition Width=""*""/>
                                    <ColumnDefinition Width=""Auto""/>
                                </Grid.ColumnDefinitions>
                                <TextBlock x:Name=""Chk"" Text=""✓"" FontSize=""11"" FontWeight=""Bold"" Foreground=""{accent}""
                                           HorizontalAlignment=""Center"" VerticalAlignment=""Center"" Visibility=""Collapsed""/>
                                <ContentPresenter Grid.Column=""1"" ContentSource=""Header"" RecognizesAccessKey=""True""
                                                  VerticalAlignment=""Center"" Margin=""2,0,12,0""/>
                                <TextBlock x:Name=""Arrow"" Grid.Column=""2"" Text=""›"" FontSize=""13"" Foreground=""{fgDim}""
                                           VerticalAlignment=""Center"" Margin=""4,0,0,1"" Visibility=""Collapsed""/>
                            </Grid>
                        </Border>
                        <Popup x:Name=""PART_Popup"" AllowsTransparency=""True"" Focusable=""False""
                               IsOpen=""{{Binding IsSubmenuOpen, RelativeSource={{RelativeSource TemplatedParent}}}}""
                               Placement=""Right"" HorizontalOffset=""-2"" PopupAnimation=""Fade"">
                            <Border CornerRadius=""11"" Margin=""4"" Padding=""3,5""
                                    Background=""{surf}"" BorderBrush=""{border}"" BorderThickness=""1"">
                                <ScrollViewer CanContentScroll=""True"" VerticalScrollBarVisibility=""Auto"">
                                    <ItemsPresenter KeyboardNavigation.DirectionalNavigation=""Cycle"" Grid.IsSharedSizeScope=""True""/>
                                </ScrollViewer>
                            </Border>
                        </Popup>
                    </Grid>
                    <ControlTemplate.Triggers>
                        <Trigger Property=""IsChecked"" Value=""True"">
                            <Setter TargetName=""Chk"" Property=""Visibility"" Value=""Visible""/>
                        </Trigger>
                        <Trigger Property=""Role"" Value=""SubmenuHeader"">
                            <Setter TargetName=""Arrow"" Property=""Visibility"" Value=""Visible""/>
                        </Trigger>
                        <Trigger Property=""IsHighlighted"" Value=""True"">
                            <Setter TargetName=""Bg"" Property=""Background"" Value=""{hover}""/>
                        </Trigger>
                        <Trigger Property=""IsEnabled"" Value=""False"">
                            <Setter Property=""Foreground"" Value=""{fgDim}""/>
                            <Setter TargetName=""Bg"" Property=""Opacity"" Value=""0.72""/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>
    <Style TargetType=""ContextMenu"">
        <Setter Property=""SnapsToDevicePixels"" Value=""True""/>
        <Setter Property=""OverridesDefaultStyle"" Value=""True""/>
        <Setter Property=""HasDropShadow"" Value=""False""/>
        <Setter Property=""Template"">
            <Setter.Value>
                <ControlTemplate TargetType=""ContextMenu"">
                    <Border CornerRadius=""12"" Margin=""4"" Padding=""3,5""
                            Background=""{surf}"" BorderBrush=""{border}"" BorderThickness=""1"">
                        <ScrollViewer CanContentScroll=""True"" VerticalScrollBarVisibility=""Auto"">
                            <ItemsPresenter KeyboardNavigation.DirectionalNavigation=""Cycle""/>
                        </ScrollViewer>
                    </Border>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>
</ResourceDictionary>";
        string cacheKey = $"{surf}|{border}|{fg}|{fgDim}|{hover}|{accent}|{sep}";
        if (!CachedContextMenuThemes.TryGetValue(cacheKey, out var dict))
        {
            if (CachedContextMenuThemes.Count > 16) CachedContextMenuThemes.Clear();
            dict = (ResourceDictionary)XamlReader.Parse(xaml);
            CachedContextMenuThemes[cacheKey] = dict;
        }
        menu.Resources = dict;
        if (dict[typeof(ContextMenu)] is Style cmStyle)
            menu.Style = cmStyle;
        LocalizeTree(menu);
    }

    private static readonly Dictionary<string, ResourceDictionary> CachedContextMenuThemes = new(StringComparer.Ordinal);

    /// <summary>统一胶囊按钮（主操作实心主题色 / 次操作描边微底 + 悬停反馈）。</summary>
    public static Button PillButton(string text, Palette p, bool primary = false, Color? customTint = null)
    {
        Color tint = customTint ?? p.Accent;
        var b = new Button
        {
            Content = text,
            Height = 29,
            Padding = new Thickness(14, 0, 14, 0),
            FontSize = 12,
            FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal,
            Cursor = Cursors.Hand,
            Foreground = primary ? Brushes.White : RenderKit.BrushOf(customTint ?? p.Text),
        };

        var normalBg = primary
            ? RenderKit.BrushOf(tint)
            : (customTint is { } ct ? RenderKit.Faint(ct, p.IsDark ? 0.14 : 0.10) : RenderKit.Faint(p.SurfaceAlt, p.IsDark ? 0.85 : 0.95));
        var hoverBg = primary
            ? RenderKit.Faint(tint, 0.86)
            : (customTint is { } ct2 ? RenderKit.Faint(ct2, p.IsDark ? 0.24 : 0.18) : RenderKit.Faint(p.Text, p.IsDark ? 0.12 : 0.08));
        var borderBrush = primary
            ? RenderKit.GlassRimBrush(p, tint, 0.56)
            : RenderKit.GlassRimBrush(p, customTint ?? p.Accent, customTint.HasValue ? 0.52 : 0.40);

        var tpl = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border), "bd");
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        bd.SetValue(Border.BackgroundProperty, normalBg);
        bd.SetValue(Border.BorderBrushProperty, borderBrush);
        bd.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));

        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);
        tpl.VisualTree = bd;

        var trHover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        trHover.Setters.Add(new Setter(Border.BackgroundProperty, hoverBg, "bd"));
        tpl.Triggers.Add(trHover);

        var trDis = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        trDis.Setters.Add(new Setter(UIElement.OpacityProperty, 0.5, "bd"));
        tpl.Triggers.Add(trDis);

        b.Template = tpl;
        return b;
    }

    /// <summary>把任意 Window 包装成统一的 Bento 无边框圆角卡片窗口（支持标题栏拖动、✕ 关闭与可选缩放边框）。</summary>
    public static void ApplyBentoWindow(
        Window win,
        string titleText,
        Palette p,
        UIElement body,
        UIElement? footer = null,
        bool resizable = false)
    {
        string localizedTitle = I18n.T(titleText);
        win.Title = localizedTitle;
        win.FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI, Yu Gothic UI, Microsoft JhengHei UI");
        win.Foreground = RenderKit.BrushOf(p.Text);
        win.WindowStyle = WindowStyle.None;

        if (resizable)
        {
            // 可缩放弹窗（如剪贴板详情/图片预览）采用 WindowChrome 以保留顺滑边缘拖拽缩放且无需软件透明合成
            win.ResizeMode = ResizeMode.CanResize;
            win.Background = RenderKit.BrushOf(p.Surface);
            WindowChrome.SetWindowChrome(win, new WindowChrome
            {
                CaptionHeight = 0,
                CornerRadius = new CornerRadius(14),
                GlassFrameThickness = new Thickness(0),
                ResizeBorderThickness = new Thickness(6),
                UseAeroCaptionButtons = false,
            });
        }
        else
        {
            win.AllowsTransparency = true;
            win.ResizeMode = ResizeMode.NoResize;
            win.Background = Brushes.Transparent;
        }

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        if (footer is not null)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 标题栏
        var header = new Border
        {
            BorderBrush = RenderKit.Faint(p.Track, 0.55),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(16, 10, 12, 10),
            Background = Brushes.Transparent,
        };
        var hGrid = new Grid();
        hGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        hGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new Border
        {
            Width = 7, Height = 7, CornerRadius = new CornerRadius(3.5),
            Background = RenderKit.BrushOf(p.Accent),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });
        titleStack.Children.Add(new TextBlock
        {
            Text = localizedTitle, FontSize = 13.5, FontWeight = FontWeights.SemiBold,
            Foreground = RenderKit.BrushOf(p.Text),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        hGrid.Children.Add(titleStack);

        var closeBtn = new Border
        {
            Width = 26, Height = 26, CornerRadius = new CornerRadius(13),
            Background = Brushes.Transparent, Cursor = Cursors.Hand,
            Child = new TextBlock
            {
                Text = "✕", FontSize = 11.5, Foreground = RenderKit.BrushOf(p.TextDim),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        closeBtn.MouseEnter += (_, _) => closeBtn.Background = RenderKit.Faint(p.Text, p.IsDark ? 0.12 : 0.08);
        closeBtn.MouseLeave += (_, _) => closeBtn.Background = Brushes.Transparent;
        closeBtn.MouseLeftButtonUp += (_, e) => { e.Handled = true; win.Close(); };
        Grid.SetColumn(closeBtn, 1);
        hGrid.Children.Add(closeBtn);
        header.Child = hGrid;
        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                if (resizable && e.ClickCount == 2)
                {
                    win.WindowState = win.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                    return;
                }
                try { win.DragMove(); } catch { }
            }
        };
        grid.Children.Add(header);

        Grid.SetRow(body, 1);
        grid.Children.Add(body);

        if (footer is not null)
        {
            var footBorder = new Border
            {
                BorderBrush = RenderKit.Faint(p.Track, 0.55),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(16, 10, 16, 12),
                Child = footer,
            };
            Grid.SetRow(footBorder, 2);
            grid.Children.Add(footBorder);
        }

        var shell = new Border
        {
            CornerRadius = new CornerRadius(resizable ? 0 : 14),
            Background = RenderKit.BrushOf(p.Surface),
            BorderBrush = RenderKit.Faint(p.Track, p.IsDark ? 0.85 : 0.72),
            BorderThickness = new Thickness(1),
            Child = grid,
        };
        shell.Resources.Add(typeof(ScrollBar), ThinScrollBarStyle(p));

        if (resizable)
        {
            win.Content = shell;
        }
        else
        {
            win.Content = new Border
            {
                CornerRadius = new CornerRadius(15),
                Background = Brushes.Transparent,
                BorderBrush = RenderKit.Faint(Colors.Black, p.IsDark ? 0.34 : 0.14),
                BorderThickness = new Thickness(2),
                Margin = new Thickness(6),
                Child = shell,
            };
        }
        LocalizeTree(win);
    }

    private static readonly DependencyProperty OrigTextProperty =
        DependencyProperty.RegisterAttached("OrigText", typeof(string), typeof(FluentChrome));
    private static readonly DependencyProperty OrigContentProperty =
        DependencyProperty.RegisterAttached("OrigContent", typeof(string), typeof(FluentChrome));
    private static readonly DependencyProperty OrigHeaderProperty =
        DependencyProperty.RegisterAttached("OrigHeader", typeof(string), typeof(FluentChrome));
    private static readonly DependencyProperty OrigToolTipProperty =
        DependencyProperty.RegisterAttached("OrigToolTip", typeof(string), typeof(FluentChrome));

    /// <summary>递归扫描 WPF 逻辑树，保留原始简体中文键并按当前语言实时替换全部静态文案、菜单项、下拉项与提示条。</summary>
    public static void LocalizeTree(DependencyObject? node)
    {
        if (node is null) return;

        if (node is FrameworkElement fe && fe.ToolTip is string tipStr &&
            !BindingOperations.IsDataBound(fe, FrameworkElement.ToolTipProperty))
        {
            string orig = (fe.GetValue(OrigToolTipProperty) as string) ?? tipStr;
            if (fe.GetValue(OrigToolTipProperty) is null) fe.SetValue(OrigToolTipProperty, orig);
            fe.ToolTip = I18n.T(orig);
        }

        if (node is TextBlock tb && !BindingOperations.IsDataBound(tb, TextBlock.TextProperty))
        {
            if (!string.IsNullOrEmpty(tb.Text))
            {
                string orig = (tb.GetValue(OrigTextProperty) as string) ?? tb.Text;
                if (tb.GetValue(OrigTextProperty) is null) tb.SetValue(OrigTextProperty, orig);
                tb.Text = I18n.T(orig);
            }
        }
        else if (node is HeaderedItemsControl hic)
        {
            if (hic.Header is string hdrStr && !BindingOperations.IsDataBound(hic, HeaderedItemsControl.HeaderProperty))
            {
                string orig = (hic.GetValue(OrigHeaderProperty) as string) ?? hdrStr;
                if (hic.GetValue(OrigHeaderProperty) is null) hic.SetValue(OrigHeaderProperty, orig);
                hic.Header = I18n.T(orig);
            }
            foreach (object? item in hic.Items)
            {
                if (item is DependencyObject childDo) LocalizeTree(childDo);
            }
        }
        else if (node is ContentControl cc && cc.Content is string contentStr &&
                 !BindingOperations.IsDataBound(cc, ContentControl.ContentProperty))
        {
            string orig = (cc.GetValue(OrigContentProperty) as string) ?? contentStr;
            if (cc.GetValue(OrigContentProperty) is null) cc.SetValue(OrigContentProperty, orig);
            cc.Content = I18n.T(orig);
        }

        if (node is ItemsControl ic && node is not HeaderedItemsControl)
        {
            foreach (object? item in ic.Items)
            {
                if (item is DependencyObject itemDo) LocalizeTree(itemDo);
            }
        }

        foreach (object? child in LogicalTreeHelper.GetChildren(node))
        {
            if (child is DependencyObject childDo)
                LocalizeTree(childDo);
        }
    }
}
