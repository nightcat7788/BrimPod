using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Island.App.Services;
using Island.App.Themes;
using Island.Core.Monitoring;

namespace Island.Avalonia;

/// <summary>
/// macOS 独立图形化设置中心窗口（对齐 Windows 版 SettingsWindow）：
/// 提供主题、收起视图、展开方式、胶囊造型与装饰、小形象款式、剪贴板保留策略与天气城市的一站式可视化配置。
/// </summary>
public sealed class MacSettingsWindow : Window
{
    public sealed class Host
    {
        public Action<string> SetTheme = _ => { };
        public Action<string> SetLanguage = _ => { };
        public Action<string> SetEdge = _ => { };
        public Action<bool> SetPositionLocked = _ => { };
        public Action ResetPosition = () => { };
        public Action<int> SetMonitorInterval = _ => { };
        public Action<string> SetView = _ => { };
        public Action<string> SetExpandMode = _ => { };
        public Action<string> SetPetStyle = _ => { };
        public Action<string> SetPetColor = _ => { };
        public Action<string> SetPetAccessory = _ => { };
        public Action<bool> SetPetBubbleEnabled = _ => { };
        public Action<bool> SetPetContextReactEnabled = _ => { };
        public Action<bool> SetPetDetached = _ => { };
        public Action<string> SetDesktopPetSize = _ => { };
        public Action<bool> SetDesktopPetStroll = _ => { };
        public Action<bool> SetDesktopPetAlwaysOnTop = _ => { };
        public Action<bool> SetAutoCycle = _ => { };
        public Action<bool> SetPetHoverOnly = _ => { };
        public Action<int> SetPetPhaseSeconds = _ => { };
        public Action<int> SetInfoPhaseSeconds = _ => { };
        public Action<bool> SetDecorNotch = _ => { };
        public Action<bool> SetDecorLetters = _ => { };
        public Action<bool> SetComboNumericHero = _ => { };
        public Action<string> SetGlassReflection = _ => { };
        public Action<string> SetClipRetention = _ => { };
        public Action<string> SetWeatherCity = _ => { };
        public Action<bool> SetAlwaysOnTop = _ => { };
        public Action<bool> SetHideFullscreen = _ => { };
        public Action<bool> SetHideInScreenshots = _ => { };
        public Action<bool> SetClickThrough = _ => { };
        public Action<bool> SetImeToastEnabled = _ => { };
        public Action<int> SetPeripheralLowBatteryPercent = _ => { };
        public Action<int, int> SetQuotaThresholds = (_, _) => { };
        public Action<bool> SetAutoCloseBuiltin = _ => { };
        public Action McpChanged = () => { };
        public Action ResetAll = () => { };
        public AiQuotaEngine? AiQuota;
        public ISecretStore? AiSecrets;
        public Action ApplyAiQuotaConfig = () => { };
        public Action ApplyAiQuotaDisplayOnly = () => { };
    }

    private static readonly (string Id, string Label)[] Edges =
    {
        ("top", "屏幕顶部"), ("bottom", "屏幕底部"), ("left", "屏幕左侧"), ("right", "屏幕右侧"), ("free", "屏幕自由悬浮"),
    };

    private static readonly (string Id, string Label)[] MonitorIntervals =
    {
        ("500", "0.5 秒（高频）"), ("1000", "1 秒（默认）"), ("2000", "2 秒（省电）"), ("5000", "5 秒（极简）"),
    };

    private static readonly (string Id, string Label)[] Themes =
    {
        ("Dark", "深色"), ("Light", "浅色"), ("OneDark", "One Dark Pro"),
        ("GitHubDark", "GitHub Dark"), ("Dracula", "Dracula"), ("NightOwl", "Night Owl"),
        ("IslandAuto", "海岛假日 · 自动日夜"), ("IslandDay", "海岛假日 · 白天"), ("IslandNight", "海岛假日 · 夜晚"),
        ("Cyberpunk", "赛博朋克"), ("Pixel", "像素方块"),
    };

    private static readonly (string Id, string Label)[] Views =
    {
        ("clock", "时间胶囊"), ("combo", "信息胶囊"), ("dash", "仪表盘"), ("ai", "AI 额度"), ("media", "媒体律动"), ("pet", "小形象"),
    };

    private static readonly (string Id, string Label)[] ExpandModes =
    {
        ("hover", "悬停展开"), ("always", "常驻展开"), ("never", "仅点击展开"),
    };

    private static readonly (string Id, string Label)[] GlassReflections =
    {
        ("soft", "自然融合（默认）"), ("subtle", "低调微光"), ("crystal", "晶莹通透"), ("off", "关闭（经典纯色）"),
    };

    private static readonly (string Id, string Label)[] PetAccessories =
    {
        ("auto", "情境自动"),
        ("none", "无配饰"),
        ("sprout", "小芽"),
        ("bow", "蝴蝶结"),
        ("headphones", "耳机"),
        ("sunglasses", "墨镜"),
        ("crown", "皇冠"),
        ("halo", "光环"),
    };

    private static readonly (string Id, string Label)[] DesktopPetSizes =
    {
        ("small", DesktopPetPolicy.GetSizeLabel("small")),
        ("medium", DesktopPetPolicy.GetSizeLabel("medium")),
        ("large", DesktopPetPolicy.GetSizeLabel("large")),
    };

    private static readonly (string Id, string Label)[] Retentions =
    {
        ("session", "退出时清除（纯内存）"), ("1d", "保留 1 天"), ("7d", "保留 7 天"), ("30d", "保留 30 天"),
    };

    private static readonly (int Sec, string Label)[] PetDurationPresets =
    {
        (5, "5 秒"), (10, "10 秒（默认）"), (15, "15 秒"), (20, "20 秒"), (30, "30 秒"), (60, "60 秒"), (120, "120 秒"),
    };

    private static readonly (int Sec, string Label)[] InfoDurationPresets =
    {
        (10, "10 秒"), (15, "15 秒"), (20, "20 秒"), (30, "30 秒（默认）"), (45, "45 秒"), (60, "60 秒"), (120, "120 秒"),
    };

    private readonly Settings _settings;
    private Palette _pal;
    private readonly Host _host;
    private bool _rebuildingUi;
    private int _rebuildGeneration;
    private Border? _aiSectionBorder;
    private ScrollViewer? _scroller;

    public void ScrollToSection(string? section)
    {
        if (string.Equals(section, "ai", StringComparison.OrdinalIgnoreCase) && _aiSectionBorder is not null)
        {
            global::Avalonia.Threading.Dispatcher.UIThread.Post(
                () => _aiSectionBorder.BringIntoView(),
                global::Avalonia.Threading.DispatcherPriority.Loaded);
        }
    }

    public MacSettingsWindow(Settings settings, Palette pal, Host host, string? initialSection = null)
    {
        _settings = settings;
        _pal = pal;
        _host = host;

        Width = 560;
        Height = 620;
        MinWidth = 480;
        MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        RebuildUi();

        if (!string.IsNullOrEmpty(initialSection))
            Opened += (_, _) => ScrollToSection(initialSection);

        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    /// <summary>按当前语言与主题原地重建设置中心全部控件，保持滚动位置并抑制重建期控件事件递归。</summary>
    public void RebuildUi(Palette? nextPalette = null)
    {
        if (_rebuildingUi) return;
        _rebuildingUi = true;
        _rebuildGeneration++;
        Vector? savedOffset = _scroller?.Offset;
        try
        {
        if (nextPalette is not null) _pal = nextPalette;
        var settings = _settings;
        var pal = _pal;
        var host = _host;

        Title = $"{I18n.T("BrimPod 设置中心")} · v{Settings.AppVersion}";
        Background = new SolidColorBrush(pal.Surface);
        Foreground = new SolidColorBrush(pal.Text);

        var fg = new SolidColorBrush(pal.Text);
        var dim = new SolidColorBrush(pal.TextDim);
        var cardBg = new SolidColorBrush(pal.Elevated);
        var border = new SolidColorBrush(pal.Rim);

        Border Section(string title, Control body)
        {
            var inner = new StackPanel { Spacing = 10 };
            inner.Children.Add(new TextBlock
            {
                Text = I18n.T(title),
                FontSize = 13,
                FontWeight = FontWeight.SemiBold,
                Foreground = new SolidColorBrush(pal.Accent),
            });
            inner.Children.Add(body);
            return new Border
            {
                Background = cardBg,
                BorderBrush = border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(16, 12),
                Child = inner,
            };
        }

        Grid Row(string label, Control ctl)
        {
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            var tb = new TextBlock
            {
                Text = I18n.T(label),
                FontSize = 12.5,
                Foreground = fg,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(tb, 0);
            Grid.SetColumn(ctl, 1);
            g.Children.Add(tb);
            g.Children.Add(ctl);
            return g;
        }

        ComboBox Combo((string Id, string Label)[] items, string current, Action<string> onPick)
        {
            var cb = new ComboBox { Width = 210 };
            int sel = 0;
            for (int i = 0; i < items.Length; i++)
            {
                cb.Items.Add(I18n.T(items[i].Label));
                if (items[i].Id == current) sel = i;
            }
            cb.SelectedIndex = sel;
            cb.SelectionChanged += (_, _) =>
            {
                if (_rebuildingUi) return;
                if (cb.SelectedIndex >= 0 && cb.SelectedIndex < items.Length)
                    onPick(items[cb.SelectedIndex].Id);
            };
            return cb;
        }

        CheckBox Switch(bool initial, Action<bool> onChanged)
        {
            var chk = new CheckBox { IsChecked = initial };
            chk.IsCheckedChanged += (_, _) =>
            {
                if (_rebuildingUi) return;
                onChanged(chk.IsChecked == true);
            };
            return chk;
        }

        // 1. 外观与收起胶囊
        var appear = new StackPanel { Spacing = 10 };
        appear.Children.Add(Row("界面语言", Combo(I18n.GetLanguageChoices(), I18n.NormalizeSettingCode(settings.Language), lang =>
        {
            string norm = I18n.NormalizeSettingCode(lang);
            if (norm == I18n.NormalizeSettingCode(settings.Language)) return;
            int gen = _rebuildGeneration;
            host.SetLanguage(norm);
            if (_rebuildGeneration == gen)
                RebuildUi();
        })));
        appear.Children.Add(Row("面板主题", Combo(Themes, settings.Theme, host.SetTheme)));
        var edgeCombo = Combo(Edges, settings.Edge, host.SetEdge);
        appear.Children.Add(Row("停靠屏幕边缘", edgeCombo));
        appear.Children.Add(Row("默认收起样式", Combo(Views, settings.CompactView, host.SetView)));
        appear.Children.Add(Row("小形象款式", Combo(PetFaceAv.Styles, settings.PetStyle, host.SetPetStyle)));
        appear.Children.Add(Row("小形象配色", Combo(PetFaceAv.ColorThemes, settings.PetColor, host.SetPetColor)));
        appear.Children.Add(Row("小形象配饰", Combo(PetAccessories, settings.PetAccessory, host.SetPetAccessory)));
        var petBubbleChk = Switch(settings.PetBubbleEnabled, host.SetPetBubbleEnabled);
        ToolTip.SetTip(petBubbleChk, I18n.T("互动或情境变化时弹出 1.5 秒轻语气泡"));
        appear.Children.Add(Row("小形象情绪气泡", petBubbleChk));
        var petContextChk = Switch(settings.PetContextReactEnabled, host.SetPetContextReactEnabled);
        ToolTip.SetTip(petContextChk, I18n.T("跟随听歌、倒计时、电量与负载变化自动切换表情"));
        appear.Children.Add(Row("小形象情境联动", petContextChk));
        var petDetachedChk = Switch(settings.PetDetached, host.SetPetDetached);
        ToolTip.SetTip(petDetachedChk, I18n.T("可拖出宠物到桌面悬浮（支持 Alt 拖出与拖回吸附）"));
        appear.Children.Add(Row("桌面独立小宠", petDetachedChk));
        appear.Children.Add(Row("桌面宠大小", Combo(DesktopPetSizes, DesktopPetPolicy.NormalizeSize(settings.DesktopPetSize), host.SetDesktopPetSize)));
        var petStrollChk = Switch(settings.DesktopPetStroll, host.SetDesktopPetStroll);
        ToolTip.SetTip(petStrollChk, I18n.T("开启后在桌面空闲时偶发小步溜达，默认原地安静陪伴"));
        appear.Children.Add(Row("桌面宠偶尔散步", petStrollChk));
        appear.Children.Add(Row("桌面宠始终置顶", Switch(settings.DesktopPetAlwaysOnTop, host.SetDesktopPetAlwaysOnTop)));
        appear.Children.Add(Row("液态玻璃折光质感", Combo(GlassReflections, settings.GlassReflection, host.SetGlassReflection)));
        appear.Children.Add(Row("刘海融合造型（顶部凹弧贴边）", Switch(settings.DecorNotch, host.SetDecorNotch)));
        appear.Children.Add(Row("字母标识环 C / M / G / D", Switch(settings.DecorLetters, host.SetDecorLetters)));
        appear.Children.Add(Row("信息胶囊：数字主角大字版", Switch(settings.ComboNumericHero, host.SetComboNumericHero)));

        // 2. 行为与交互
        var behavior = new StackPanel { Spacing = 10 };
        behavior.Children.Add(Row("展开方式", Combo(ExpandModes, settings.ExpandMode, host.SetExpandMode)));

        ComboBox DurationCombo((int Sec, string Label)[] presets, int currentSec, Action<int> onPick)
        {
            var opts = new List<(string Id, string Label)>(presets.Length + 1);
            bool found = false;
            foreach (var p in presets)
            {
                opts.Add((p.Sec.ToString(), p.Label));
                if (p.Sec == currentSec) found = true;
            }
            if (!found) opts.Add((currentSec.ToString(), $"{currentSec} 秒"));
            return Combo(opts.ToArray(), currentSec.ToString(), s => { if (int.TryParse(s, out int sec)) onPick(sec); });
        }

        var petDurCombo = DurationCombo(PetDurationPresets, settings.PetPhaseSeconds, host.SetPetPhaseSeconds);
        var infoDurCombo = DurationCombo(InfoDurationPresets, settings.InfoPhaseSeconds, host.SetInfoPhaseSeconds);
        CheckBox? autoCycleChk = null;
        CheckBox? petHoverOnlyChk = null;

        bool syncingPet = false;
        void SyncPetControls()
        {
            bool hoverOnly = petHoverOnlyChk?.IsChecked == true;
            bool cycleOn = autoCycleChk?.IsChecked == true;
            petDurCombo.IsEnabled = !hoverOnly && cycleOn;
            infoDurCombo.IsEnabled = !hoverOnly && cycleOn;
        }

        petHoverOnlyChk = Switch(settings.PetHoverOnly, on =>
        {
            if (syncingPet) return;
            syncingPet = true;
            try
            {
                if (on && autoCycleChk is not null && autoCycleChk.IsChecked == true)
                {
                    autoCycleChk.IsChecked = false;
                    host.SetAutoCycle(false);
                }
                host.SetPetHoverOnly(on);
                SyncPetControls();
            }
            finally { syncingPet = false; }
        });
        autoCycleChk = Switch(settings.AutoCycleViews && !settings.PetHoverOnly, on =>
        {
            if (syncingPet) return;
            syncingPet = true;
            try
            {
                if (on && petHoverOnlyChk is not null && petHoverOnlyChk.IsChecked == true)
                {
                    petHoverOnlyChk.IsChecked = false;
                    host.SetPetHoverOnly(false);
                }
                host.SetAutoCycle(on);
                SyncPetControls();
            }
            finally { syncingPet = false; }
        });
        SyncPetControls();

        behavior.Children.Add(Row("长期小形象（悬停展开，与自动轮换互斥）", petHoverOnlyChk));
        behavior.Children.Add(Row("自动轮换（小形象 ⇄ 信息胶囊）", autoCycleChk));
        behavior.Children.Add(Row("小形象展示时长", petDurCombo));
        behavior.Children.Add(Row("信息胶囊展示时长", infoDurCombo));
        behavior.Children.Add(Row("常驻置顶", Switch(settings.AlwaysOnTop, host.SetAlwaysOnTop)));
        behavior.Children.Add(Row("全屏游戏/视频时自动隐藏", Switch(settings.HideFullscreen, host.SetHideFullscreen)));
        behavior.Children.Add(Row("截图中隐藏（防截图/录屏入镜）", Switch(settings.HideInScreenshots, host.SetHideInScreenshots)));
        behavior.Children.Add(Row("鼠标穿透（游戏防误触）", Switch(settings.ClickThrough, host.SetClickThrough)));
        var imeToastChk = Switch(settings.ImeToastEnabled, host.SetImeToastEnabled);
        ToolTip.SetTip(imeToastChk, I18n.T("切换输入法或 Caps Lock 时弹出轻提示"));
        behavior.Children.Add(Row("输入法与大写提示", imeToastChk));
        var lockPosChk = Switch(settings.PositionLocked, host.SetPositionLocked);
        behavior.Children.Add(Row("锁定胶囊位置", lockPosChk));
        var resetPosBtn = new Button { Content = I18n.T("重置位置（顶部居中）") };
        resetPosBtn.Click += (_, _) =>
        {
            host.ResetPosition();
            edgeCombo.SelectedIndex = 0;
            lockPosChk.IsChecked = false;
        };
        behavior.Children.Add(Row("重置位置", resetPosBtn));
        behavior.Children.Add(Row("监控刷新间隔", Combo(MonitorIntervals, settings.MonitorIntervalMs.ToString(),
            v => { if (int.TryParse(v, out int ms)) host.SetMonitorInterval(ms); })));
        behavior.Children.Add(Row("高温告警（CPU/GPU 超阈值时提醒）", Switch(settings.TempAlertEnabled,
            v => { settings.TempAlertEnabled = v; settings.RequestSave(); })));
        behavior.Children.Add(Row("高温告警阈值", Combo(
            new[] { ("80", "80°C"), ("85", "85°C"), ("90", "90°C（默认）"), ("95", "95°C"), ("100", "100°C") },
            settings.TempAlertThreshold.ToString(),
            v => { if (int.TryParse(v, out int deg)) { settings.TempAlertThreshold = deg; settings.RequestSave(); } })));
        behavior.Children.Add(Row("低电量告警（拔电且低于阈值时提醒）", Switch(settings.BatteryAlertEnabled,
            v => { settings.BatteryAlertEnabled = v; settings.RequestSave(); })));
        behavior.Children.Add(Row("低电告警阈值", Combo(
            new[] { ("10", "10%"), ("15", "15%"), ("20", "20%（默认）"), ("30", "30%"), ("40", "40%") },
            settings.BatteryAlertThreshold.ToString(),
            v => { if (int.TryParse(v, out int level)) { settings.BatteryAlertThreshold = level; settings.RequestSave(); } })));
        var periphPresets = new List<(string Id, string Label)>
        {
            ("5", "5%"), ("10", "10%"), ("15", "15%"), ("20", "20%（默认）"), ("25", "25%"), ("30", "30%"), ("40", "40%"), ("50", "50%"),
        };
        int curPeriphPct = Math.Clamp(settings.PeripheralLowBatteryPercent, 5, 50);
        if (!periphPresets.Any(p => p.Id == curPeriphPct.ToString()))
            periphPresets.Add((curPeriphPct.ToString(), $"{curPeriphPct}%"));
        behavior.Children.Add(Row("外设低电提醒阈值", Combo(
            periphPresets.ToArray(),
            curPeriphPct.ToString(),
            v => { if (int.TryParse(v, out int pct)) host.SetPeripheralLowBatteryPercent(Math.Clamp(pct, 5, 50)); })));
        behavior.Children.Add(Row("外设分级低电提醒（10% 严重 / 5% 紧急）", Switch(settings.BatteryAlertTiered,
            v => { settings.BatteryAlertTiered = v; settings.RequestSave(); })));
        behavior.Children.Add(Row("记录电量历史（仅本地，保留 30 天）", Switch(settings.BatteryHistoryEnabled,
            v =>
            {
                settings.BatteryHistoryEnabled = v;
                settings.RequestSave();
                BatteryHistoryService.SetEnabled(v);
            })));
        if (OperatingSystem.IsMacOS())
            behavior.Children.Add(Row("启动时自动关闭内建屏", Switch(settings.AutoCloseBuiltin, host.SetAutoCloseBuiltin)));

        // 3. 内容、天气与剪贴板
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(Row("剪贴板保留策略", Combo(Retentions, settings.ClipboardRetention, host.SetClipRetention)));
        var cityBox = new TextBox
        {
            Width = 150,
            Text = settings.City,
            Watermark = I18n.T("留空自动定位"),
        };
        var cityApply = new Button { Content = I18n.T("应用"), Margin = new Thickness(6, 0, 0, 0) };
        void CommitCity() => host.SetWeatherCity(cityBox.Text?.Trim() ?? "");
        cityApply.Click += (_, _) => CommitCity();
        cityBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { CommitCity(); e.Handled = true; } };
        var cityPanel = new StackPanel { Orientation = Orientation.Horizontal };
        cityPanel.Children.Add(cityBox);
        cityPanel.Children.Add(cityApply);
        content.Children.Add(Row("天气城市（中/英文）", cityPanel));

        var hotkeys = new TextBlock
        {
            Text = I18n.T("⌘ + ⌥ + M：展开 / 收起灵动岛\n⌘ + ⌥ + D：循环切换收起胶囊样式\n⌘ + ⌥ + S：循环切换展开页签\n胶囊上双指滚动：切换视图；拖拽文件到灵动岛：暂存至剪贴板页底部中转栏\n左键拖动胶囊或面板顶栏空白区：任意位置自由悬浮，靠近屏幕边缘 24px 内自动磁吸；Esc 取消"),
            FontSize = 11.5,
            Foreground = new SolidColorBrush(pal.TextDim),
            TextWrapping = TextWrapping.Wrap,
        };

        // 4. AI 额度与统计（对齐 Windows 版设置）
        var aiPanel = new StackPanel { Spacing = 10 };
        var aiCols = QuotaColumnConfig.ParseList(settings.AiQuotaColumnsJson);
        if (aiCols.Count == 0) aiCols = AiQuotaEngine.DetectDefaultColumns();

        void SaveAiCols()
        {
            settings.AiQuotaColumnsJson = QuotaColumnConfig.SerializeList(aiCols);
            host.ApplyAiQuotaConfig();
        }

        aiPanel.Children.Add(new TextBlock
        {
            Text = I18n.T("按需省电模式：仅在查看「AI 额度」胶囊或展开「额度」页时刷新（3 分钟冷却），离开零后台开销。密钥与凭据通过 macOS 钥匙串加密保存。"),
            FontSize = 11,
            Foreground = dim,
            TextWrapping = TextWrapping.Wrap,
        });
        aiPanel.Children.Add(Row("显示剩余额度（关=已用 / 开=剩余）", Switch(settings.AiQuotaShowRemaining, v => { settings.AiQuotaShowRemaining = v; host.ApplyAiQuotaConfig(); })));
        aiPanel.Children.Add(Row("收起胶囊嵌套多环（最多 3 层）", Switch(settings.AiQuotaNestedRings, v => { settings.AiQuotaNestedRings = v; host.ApplyAiQuotaConfig(); })));
        aiPanel.Children.Add(Row("环内显示工具首字母", Switch(settings.AiQuotaRingLetters, v => { settings.AiQuotaRingLetters = v; host.ApplyAiQuotaConfig(); })));

        var warnChoices = new List<int> { 30, 50, 60, 70, 75, 80, 85, 90, 95 };
        int curWarn = Math.Clamp(settings.QuotaWarningPercent, 30, 95);
        if (!warnChoices.Contains(curWarn)) { warnChoices.Add(curWarn); warnChoices.Sort(); }

        var critChoices = new List<int> { 50, 60, 70, 80, 85, 90, 95, 98, 99 };
        int curCrit = Math.Clamp(settings.QuotaCriticalPercent, Math.Min(99, Math.Max(50, curWarn + 5)), 99);
        if (!critChoices.Contains(curCrit)) { critChoices.Add(curCrit); critChoices.Sort(); }

        bool syncingQuotaThr = false;
        ComboBox? warnCombo = null;
        ComboBox? critCombo = null;

        warnCombo = Combo(
            warnChoices.Select(v => (v.ToString(), $"{v}%")).ToArray(),
            curWarn.ToString(),
            raw =>
            {
                if (syncingQuotaThr || !int.TryParse(raw, out int nextWarn)) return;
                syncingQuotaThr = true;
                try
                {
                    int w = Math.Clamp(nextWarn, 30, 95);
                    int minCrit = Math.Min(99, Math.Max(50, w + 5));
                    int c = Math.Clamp(settings.QuotaCriticalPercent, minCrit, 99);
                    if (critCombo is not null)
                    {
                        int ci = critChoices.IndexOf(c);
                        if (ci < 0)
                        {
                            // 若当前值不在预设列表中，选最接近且 >= minCrit 的预设
                            ci = critChoices.FindIndex(x => x >= minCrit);
                            if (ci >= 0) c = critChoices[ci];
                        }
                        if (ci >= 0 && critCombo.SelectedIndex != ci)
                            critCombo.SelectedIndex = ci;
                    }
                    host.SetQuotaThresholds(w, c);
                }
                finally { syncingQuotaThr = false; }
            });

        critCombo = Combo(
            critChoices.Select(v => (v.ToString(), $"{v}%")).ToArray(),
            curCrit.ToString(),
            raw =>
            {
                if (syncingQuotaThr || !int.TryParse(raw, out int nextCrit)) return;
                syncingQuotaThr = true;
                try
                {
                    int c = Math.Clamp(nextCrit, 50, 99);
                    int maxWarn = Math.Clamp(c - 5, 30, 95);
                    int w = Math.Clamp(settings.QuotaWarningPercent, 30, maxWarn);
                    if (warnCombo is not null)
                    {
                        int wi = warnChoices.IndexOf(w);
                        if (wi < 0)
                        {
                            wi = warnChoices.FindLastIndex(x => x <= maxWarn);
                            if (wi >= 0) w = warnChoices[wi];
                        }
                        if (wi >= 0 && warnCombo.SelectedIndex != wi)
                            warnCombo.SelectedIndex = wi;
                    }
                    host.SetQuotaThresholds(w, c);
                }
                finally { syncingQuotaThr = false; }
            });

        aiPanel.Children.Add(Row("额度预警阈值", warnCombo));
        aiPanel.Children.Add(Row("额度告警阈值", critCombo));

        var aiColsHost = new StackPanel { Spacing = 8 };
        var quotaOpts = AiToolCatalog.QuotaSources.Select(d => (d.Id, d.DisplayName)).ToArray();
        var statsOpts = AiToolCatalog.StatsApps.Select(d => (d.Id, d.DisplayName)).ToArray();

        void RebuildAiCols()
        {
            aiColsHost.Children.Clear();
            for (int i = 0; i < aiCols.Count; i++)
            {
                int idx = i;
                var col = aiCols[idx];
                var desc = AiToolCatalog.Find(col.QuotaSource);
                var inner = new StackPanel { Spacing = 6 };
                var statusTb = new TextBlock { FontSize = 11, Foreground = dim, TextWrapping = TextWrapping.Wrap };

                var hdr = new DockPanel();
                var delBtn = new Button { Content = I18n.T("删除"), Margin = new Thickness(6, 0, 0, 0) };
                delBtn.Click += (_, _) =>
                {
                    host.AiQuota?.DeleteColumnSecrets(col.Id);
                    aiCols.RemoveAt(idx);
                    SaveAiCols();
                    RebuildAiCols();
                };
                var testBtn = new Button { Content = I18n.T("测试连接") };
                testBtn.Click += async (_, _) =>
                {
                    if (host.AiQuota is null) return;
                    testBtn.IsEnabled = false;
                    statusTb.Text = I18n.T("正在测试…");
                    try
                    {
                        var (_, msg, _) = await host.AiQuota.TestColumnAsync(col);
                        statusTb.Text = I18n.T(msg);
                    }
                    catch (Exception ex) { statusTb.Text = I18n.T(ex.Message); }
                    finally { testBtn.IsEnabled = true; }
                };
                var rightBtns = new StackPanel { Orientation = Orientation.Horizontal };
                rightBtns.Children.Add(testBtn);
                rightBtns.Children.Add(delBtn);
                DockPanel.SetDock(rightBtns, Dock.Right);
                hdr.Children.Add(rightBtns);
                hdr.Children.Add(new TextBlock
                {
                    Text = $"#{idx + 1} {I18n.TryUi(col.EffectiveName)}",
                    FontSize = 12,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = fg,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                inner.Children.Add(hdr);

                inner.Children.Add(Row("配额来源", Combo(quotaOpts, col.QuotaSource, v => { col.QuotaSource = v; SaveAiCols(); RebuildAiCols(); })));
                inner.Children.Add(Row("统计应用", Combo(statsOpts, col.StatsApp, v => { col.StatsApp = v; SaveAiCols(); })));

                // 目标金额仅在失焦或回车时提交并本地刷新，避免每次按键触发保存和网络拉取
                var targetBox = new TextBox { Width = 120, Text = col.TargetAmount?.ToString("0.##") ?? "", Watermark = I18n.T("可选如 100") };
                void CommitTarget()
                {
                    double? next = double.TryParse(targetBox.Text?.Trim(), out double t) && t > 0 ? t : null;
                    if (col.TargetAmount == next) return;
                    col.TargetAmount = next;
                    settings.AiQuotaColumnsJson = QuotaColumnConfig.SerializeList(aiCols);
                    host.ApplyAiQuotaDisplayOnly();
                }
                targetBox.LostFocus += (_, _) => CommitTarget();
                targetBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { CommitTarget(); e.Handled = true; } };
                inner.Children.Add(Row("目标金额", targetBox));

                if (desc.AuthKind is QuotaAuthKind.ApiKey or QuotaAuthKind.LocalOrApiKey)
                {
                    string secKey = AiQuotaEngine.ApiKeySecretKey(col.Id);
                    var keyBox = new TextBox { Width = 170, PasswordChar = '●', Watermark = I18n.T("输入官方 API 密钥") };
                    if (host.AiSecrets is { } secStore)
                    {
                        _ = System.Threading.Tasks.Task.Run(() => secStore.Has(secKey)).ContinueWith(t =>
                        {
                            if (t.Status == System.Threading.Tasks.TaskStatus.RanToCompletion && t.Result)
                                global::Avalonia.Threading.Dispatcher.UIThread.Post(() => keyBox.Watermark = I18n.T("已保存在钥匙串"));
                        });
                    }
                    var saveBtn = new Button { Content = I18n.T("保存"), Margin = new Thickness(4, 0, 0, 0) };
                    saveBtn.Click += async (_, _) =>
                    {
                        if (host.AiSecrets is null || string.IsNullOrWhiteSpace(keyBox.Text)) return;
                        string secret = keyBox.Text;
                        keyBox.Text = "";
                        saveBtn.IsEnabled = false;
                        try
                        {
                            await System.Threading.Tasks.Task.Run(() => host.AiSecrets.Set(secKey, secret));
                            keyBox.Watermark = I18n.T("已保存在钥匙串");
                            statusTb.Text = I18n.T("✓ 已加密保存至系统钥匙串");
                            host.ApplyAiQuotaConfig();
                        }
                        catch (Exception ex) { statusTb.Text = I18n.T(ex.Message); }
                        finally { saveBtn.IsEnabled = true; }
                    };
                    var keyPanel = new StackPanel { Orientation = Orientation.Horizontal };
                    keyPanel.Children.Add(keyBox);
                    keyPanel.Children.Add(saveBtn);
                    inner.Children.Add(Row("API 密钥", keyPanel));
                }

                if (desc.AuthKind == QuotaAuthKind.BrowserLogin && !string.IsNullOrEmpty(desc.OfficialDomain))
                {
                    string bKey = AiQuotaEngine.BrowserTokenSecretKey(col.QuotaSource);
                    var loginBtn = new Button { Content = $"{I18n.T("独立浏览器登录")} {desc.OfficialDomain}" };
                    loginBtn.Click += (_, _) =>
                    {
                        MacSecretStore.LaunchIsolatedLogin($"https://{desc.OfficialDomain}");
                        statusTb.Text = I18n.T("已在独立浏览器打开官网；登录后将凭据粘贴至下方保存。");
                    };
                    inner.Children.Add(loginBtn);
                    var ckBox = new TextBox { Width = 170, PasswordChar = '●', Watermark = I18n.T("粘贴登录凭据") };
                    var ckSave = new Button { Content = I18n.T("保存"), Margin = new Thickness(4, 0, 0, 0) };
                    ckSave.Click += async (_, _) =>
                    {
                        if (host.AiSecrets is null || string.IsNullOrWhiteSpace(ckBox.Text)) return;
                        string secret = ckBox.Text;
                        ckBox.Text = "";
                        ckSave.IsEnabled = false;
                        try
                        {
                            await System.Threading.Tasks.Task.Run(() => host.AiSecrets.Set(bKey, secret));
                            statusTb.Text = $"{I18n.T("✓ 已加密保存")} · https://{desc.OfficialDomain}";
                            host.ApplyAiQuotaConfig();
                        }
                        catch (Exception ex) { statusTb.Text = I18n.T(ex.Message); }
                        finally { ckSave.IsEnabled = true; }
                    };
                    var ckPanel = new StackPanel { Orientation = Orientation.Horizontal };
                    ckPanel.Children.Add(ckBox);
                    ckPanel.Children.Add(ckSave);
                    inner.Children.Add(Row("浏览器凭据", ckPanel));
                }

                if (col.QuotaSource == AiToolCatalog.Antigravity)
                {
                    bool agyFound = AiQuotaEngine.IsAgyInstalled();
                    inner.Children.Add(Row(
                        agyFound ? "通过 agy CLI 读取配额(已检测到 agy)" : "允许通过 agy CLI 读取(>=5分)",
                        Switch(col.OnlineEnabled && (col.CliProbeEnabled || agyFound), v => { col.OnlineEnabled = v; col.CliProbeEnabled = v; SaveAiCols(); })));
                }

                inner.Children.Add(statusTb);

                aiColsHost.Children.Add(new Border
                {
                    Background = new SolidColorBrush(pal.Surface),
                    BorderBrush = border,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(10, 8),
                    Child = inner,
                });
            }
        }

        var aiToolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var autoBtn = new Button { Content = I18n.T("自动探测工具") };
        autoBtn.Click += (_, _) => { aiCols = AiQuotaEngine.DetectDefaultColumns(); SaveAiCols(); RebuildAiCols(); };
        var addBtn = new Button { Content = I18n.T("+ 添加列") };
        addBtn.Click += (_, _) => { aiCols.Add(new QuotaColumnConfig { QuotaSource = AiToolCatalog.Claude, StatsApp = AiToolCatalog.Claude }); SaveAiCols(); RebuildAiCols(); };
        var refBtn = new Button { Content = I18n.T("立即刷新") };
        refBtn.Click += (_, _) => { if (host.AiQuota is not null) _ = host.AiQuota.RefreshAsync(manual: true); };
        aiToolbar.Children.Add(autoBtn);
        aiToolbar.Children.Add(addBtn);
        aiToolbar.Children.Add(refBtn);

        aiPanel.Children.Add(aiToolbar);
        aiPanel.Children.Add(aiColsHost);
        RebuildAiCols();

        var stack = new StackPanel { Spacing = 14, Margin = new Thickness(18) };
        stack.Children.Add(Section("外观与时间胶囊", appear));
        _aiSectionBorder = Section("AI 额度与统计", aiPanel);
        stack.Children.Add(_aiSectionBorder);
        stack.Children.Add(Section("交互与行为", behavior));
        stack.Children.Add(Section("剪贴板与天气", content));

        // 本地 AI 访问（只读 MCP，默认关闭）
        var mcpPanel = new StackPanel { Spacing = 8 };
        mcpPanel.Children.Add(Row("允许本地 AI 客户端只读查询硬件与 AI 额度（默认关闭）", Switch(settings.McpEnabled, v =>
        {
            settings.McpEnabled = v;
            settings.RequestSave();
            host.McpChanged();
        })));
        var mcpBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        string macExePath = Environment.ProcessPath ?? "/Applications/BrimPod.app/Contents/MacOS/Island.Avalonia";
        var copyMcpCfg = new Button { Content = I18n.T("复制 MCP 配置") };
        copyMcpCfg.Click += async (_, _) =>
        {
            try
            {
                if (Clipboard is null) return;
                await Clipboard.SetTextAsync(McpReadOnlyServer.BuildClientConfigJson(macExePath));
                copyMcpCfg.Content = I18n.T("已复制") + " ✓";
                await System.Threading.Tasks.Task.Delay(1500);
                copyMcpCfg.Content = I18n.T("复制 MCP 配置");
            }
            catch { }
        };
        var copyMcpPrompt = new Button { Content = I18n.T("复制 AI 配置指令") };
        copyMcpPrompt.Click += async (_, _) =>
        {
            try
            {
                if (Clipboard is null) return;
                await Clipboard.SetTextAsync(McpReadOnlyServer.BuildAiSetupPrompt(macExePath, I18n.Current));
                copyMcpPrompt.Content = I18n.T("已复制") + " ✓";
                await System.Threading.Tasks.Task.Delay(1500);
                copyMcpPrompt.Content = I18n.T("复制 AI 配置指令");
            }
            catch { }
        };
        mcpBtns.Children.Add(copyMcpCfg);
        mcpBtns.Children.Add(copyMcpPrompt);
        mcpPanel.Children.Add(mcpBtns);
        stack.Children.Add(Section("本地 AI 访问（MCP 只读）", mcpPanel));

        stack.Children.Add(Section("全局快捷键与手势", hotkeys));

        // 版本与按需更新检测（与 Windows 版共享 UpdateChecker）
        var updPanel = new StackPanel { Spacing = 8 };
        var updLabel = new TextBlock
        {
            Text = I18n.T($"当前版本 v{Island.App.Services.Settings.AppVersion}"),
            FontSize = 12,
            Foreground = fg,
            VerticalAlignment = VerticalAlignment.Center,
        };
        string macRelUrl = UpdateChecker.ReleasesPageUrl;
        var macOpenBtn = new Button { Content = I18n.T("前往下载"), Margin = new Thickness(6, 0, 0, 0), IsVisible = false };
        macOpenBtn.Click += (_, _) =>
        {
            if (!UpdateChecker.IsSafeOfficialReleaseUrl(macRelUrl) && macRelUrl != UpdateChecker.ReleasesPageUrl) return;
            try
            {
                using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("open", macRelUrl) { UseShellExecute = false });
            }
            catch { }
        };
        var macCheckBtn = new Button { Content = I18n.T("检查更新") };
        macCheckBtn.Click += async (_, _) =>
        {
            macCheckBtn.IsEnabled = false;
            updLabel.Text = I18n.T("正在连接 GitHub 检查最新版本…");
            try
            {
                var res = await UpdateChecker.CheckLatestAsync(Island.App.Services.Settings.AppVersion);
                macRelUrl = res.ReleaseUrl;
                updLabel.Text = I18n.T(res.Message);
                macOpenBtn.Content = res.HasUpdate ? I18n.T($"下载 v{res.LatestVersion}") : I18n.T("查看发布页");
                macOpenBtn.IsVisible = res.HasUpdate || !res.Success;
            }
            catch (Exception ex) { updLabel.Text = I18n.T(ex.Message); }
            finally { macCheckBtn.IsEnabled = true; }
        };
        var updBtns = new StackPanel { Orientation = Orientation.Horizontal };
        updBtns.Children.Add(macCheckBtn);
        updBtns.Children.Add(macOpenBtn);
        var updRow = new DockPanel();
        DockPanel.SetDock(updBtns, Dock.Right);
        updRow.Children.Add(updBtns);
        updRow.Children.Add(updLabel);
        updPanel.Children.Add(updRow);
        stack.Children.Add(Section("版本与更新", updPanel));

        var resetBtn = new Button
        {
            Content = I18n.T("全部重置"),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        resetBtn.Click += (_, _) =>
        {
            host.ResetAll();
            Close();
        };

        var closeBtn = new Button
        {
            Content = I18n.T("完成"),
            Width = 90,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        closeBtn.Click += (_, _) => Close();

        var bottomBar = new DockPanel { Margin = new Thickness(18, 6, 18, 14) };
        DockPanel.SetDock(closeBtn, Dock.Right);
        bottomBar.Children.Add(closeBtn);
        bottomBar.Children.Add(resetBtn);

        _scroller = new ScrollViewer { Content = stack };
        var root = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(bottomBar, Dock.Bottom);
        root.Children.Add(bottomBar);
        root.Children.Add(_scroller);
        Content = root;

        if (savedOffset is { } off)
        {
            var scroller = _scroller;
            scroller.Offset = off;
            global::Avalonia.Threading.Dispatcher.UIThread.Post(
                () => scroller.Offset = off,
                global::Avalonia.Threading.DispatcherPriority.Loaded);
        }
        }
        finally
        {
            _rebuildingUi = false;
        }
    }
}
