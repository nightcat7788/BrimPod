using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Island.App.Services;
using Island.App.Themes;
using Island.Core.Monitoring;

namespace Island.App.Controls;

public sealed partial class SettingsWindow
{
    // ---------- 四个分页 ----------

    private UIElement WrapScroll(UIElement content) => new ScrollViewer
    {
        Content = content,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
    };

    private UIElement BuildAppearancePage()
    {
        var panel = new StackPanel { Margin = new Thickness(4, 4, 6, 4) };
        // LiteMonitor 式两列网格：标签在上、控件在下
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        void Cell(int row, int col, string label, UIElement control)
        {
            var cell = new StackPanel { Margin = new Thickness(0, 4, 14, 8) };
            cell.Children.Add(new TextBlock
            {
                Text = label, FontSize = 11,
                Foreground = BrushOf(_p.TextDim), Margin = new Thickness(2, 0, 0, 4),
            });
            if (control is FrameworkElement fe)
            {
                fe.HorizontalAlignment = HorizontalAlignment.Left;
                fe.VerticalAlignment = VerticalAlignment.Center;
            }
            cell.Children.Add(control);
            Grid.SetRow(cell, row); Grid.SetColumn(cell, col);
            grid.Children.Add(cell);
        }

        // 每个回调都"先写设置再通知宿主"：宿主回调在岛体窗口缺席时是空转的，
        // 只靠它落盘会让用户在设置中心改的东西既不生效也不写盘，重启后全丢。
        Cell(0, 0, "面板主题", Combo(Themes, _settings.Theme,
            v => { _settings.Theme = v; _settings.RequestSave(); _host.SetTheme(v); }));
        _edgeCombo = Combo(Edges, _settings.Edge,
            v => { _settings.Edge = v; _settings.RequestSave(); _host.SetEdge(v); });
        Cell(0, 1, "停靠边缘", _edgeCombo);
        Cell(1, 0, "收起视图", Combo(Views, _settings.CompactView,
            v => { _settings.CompactView = v; _settings.RequestSave(); _host.SetCompactView(v); }));
        Cell(1, 1, "小形象款式", Combo(PetStyles, _settings.PetStyle,
            v => { _settings.PetStyle = v; _settings.RequestSave(); _host.SetPetStyle(v); }));
        Cell(2, 0, "小形象配色", Combo(PetColors, _settings.PetColor,
            v => { _settings.PetColor = v; _settings.RequestSave(); _host.SetPetColor(v); }));
        ComboBox? langCb = null;
        langCb = Combo(I18n.GetLanguageChoices(), I18n.NormalizeSettingCode(_settings.Language),
            v =>
            {
                _settings.Language = v;
                _settings.RequestSave();
                _host.SetLanguage(v);
                Title = I18n.T("BrimPod 设置");
                if (langCb is { Items.Count: > 0 } && langCb.Items[0] is ComboBoxItem autoItem)
                    autoItem.Content = I18n.GetLanguageChoices()[0].Label;
                FluentChrome.LocalizeTree(this);
                RefreshNotificationStatus();
                _refreshAutostartText?.Invoke();
                _refreshPawnIoText?.Invoke();
                _refreshAiColumnsUi?.Invoke();
                if (_lastStatusRaw is not null) ShowStatus(_lastStatusRaw);
            });
        Cell(2, 1, "界面语言", langCb);
        _petAccessoryCombo = Combo(PetAccessories, _settings.PetAccessory,
            v => { _settings.PetAccessory = v; _settings.RequestSave(); _host.SetPetAccessory(v); });
        Cell(3, 0, "小形象配饰", _petAccessoryCombo);

        var card = Card("外观设置");
        card.Add(grid);
        panel.Children.Add(card);

        var decor = Card("胶囊造型与装饰（Mac 同款）");
        decor.Add(Row("液态玻璃折光质感", Combo(GlassReflections, _settings.GlassReflection,
            v => { _settings.GlassReflection = v; _settings.RequestSave(); _host.SetGlassReflection(v); })));
        decor.Add(ToggleRow("贴顶刘海造型（关闭为默认悬浮纯圆角时间胶囊）", _settings.DecorNotch,
            v => { _settings.DecorNotch = v; _settings.RequestSave(); _host.SetDecorNotch(v); }));
        decor.Add(ToggleRow("字母标识环（圆环内显示 C / M / G / D，关闭显示矢量图标）", _settings.DecorLetters,
            v => { _settings.DecorLetters = v; _settings.RequestSave(); _host.SetDecorLetters(v); }));
        decor.Add(ToggleRow("信息胶囊数字主角样式（大号粗体百分比，关闭为时间同级经典版）", _settings.ComboNumericHero,
            v => { _settings.ComboNumericHero = v; _settings.RequestSave(); _host.SetComboNumericHero(v); }, last: true));
        panel.Children.Add(decor);
        return panel;
    }

    private UIElement BuildBehaviorPage()
    {
        var panel = new StackPanel { Margin = new Thickness(4, 4, 6, 4) };

        var expand = Card("展开方式");
        expand.Add(Row("悬停/常驻/长关", Combo(ExpandModes, _settings.ExpandMode,
            v => { _settings.ExpandMode = v; _settings.RequestSave(); _host.SetExpandMode(v); }), last: true));
        panel.Children.Add(expand);

        var behavior = Card("行为开关");
        // 「长期显示灵动岛」与「全屏隐藏 / 最大化缩条」互斥：任一打开自动关闭对立项，避免同时勾选导致全屏游戏不隐藏的困惑
        const string indMaxLabel = "最大化时缩成指示条";
        const string hideFsLabel = "全屏游戏/视频时自动隐藏";
        const string alwaysVisLabel = "长期显示灵动岛（全屏/最大化也不隐藏，与上方避让互斥）";
        var indMaxToggle = new ToggleSwitch(_p, _settings.IndicatorOnMaximize && !_settings.AlwaysVisible, indMaxLabel);
        var hideFsToggle = new ToggleSwitch(_p, _settings.HideFullscreen && !_settings.AlwaysVisible, hideFsLabel);
        var alwaysVisToggle = new ToggleSwitch(_p, _settings.AlwaysVisible, alwaysVisLabel);
        indMaxToggle.Changed += v =>
        {
            _settings.IndicatorOnMaximize = v;
            if (v && _settings.AlwaysVisible)
            {
                _settings.AlwaysVisible = false;
                alwaysVisToggle.IsChecked = false;
            }
            _settings.RequestSave();
        };
        hideFsToggle.Changed += v =>
        {
            _settings.HideFullscreen = v;
            if (v && _settings.AlwaysVisible)
            {
                _settings.AlwaysVisible = false;
                alwaysVisToggle.IsChecked = false;
            }
            _settings.RequestSave();
        };
        alwaysVisToggle.Changed += v =>
        {
            _settings.AlwaysVisible = v;
            if (v)
            {
                _settings.HideFullscreen = false;
                _settings.IndicatorOnMaximize = false;
                hideFsToggle.IsChecked = false;
                indMaxToggle.IsChecked = false;
            }
            _settings.RequestSave();
        };
        behavior.Add(Row(indMaxLabel, indMaxToggle));
        behavior.Add(Row(hideFsLabel, hideFsToggle));
        // 「长期小形象」与「自动轮换」互斥：任一打开时自动关闭另一项，避免旧配置下两者同时勾选却不切换的困惑
        const string hoverLabel = "长期小形象（鼠标悬停展开信息，与自动轮换互斥）";
        const string cycleLabel = "小形象 ⇄ 信息胶囊 自动轮换";
        var hoverToggle = new ToggleSwitch(_p, _settings.PetHoverOnly, hoverLabel);
        var cycleToggle = new ToggleSwitch(_p, _settings.AutoCycleViews && !_settings.PetHoverOnly, cycleLabel);
        hoverToggle.Changed += v =>
        {
            _settings.PetHoverOnly = v;
            if (v)
            {
                _settings.AutoCycleViews = false;
                cycleToggle.IsChecked = false;
            }
            _settings.RequestSave();
            _host.SetPetHoverOnly(v);
        };
        cycleToggle.Changed += v =>
        {
            _settings.AutoCycleViews = v;
            if (v)
            {
                _settings.PetHoverOnly = false;
                hoverToggle.IsChecked = false;
            }
            _settings.RequestSave();
            _host.SetPetAutoCycle(v);
        };
        behavior.Add(Row(hoverLabel, hoverToggle));
        behavior.Add(Row(cycleLabel, cycleToggle));
        behavior.Add(Row("小形象展示时长", Combo(
            new[] { ("5", "5 秒"), ("10", "10 秒（默认）"), ("15", "15 秒"), ("20", "20 秒"), ("30", "30 秒"), ("60", "60 秒"), ("120", "120 秒") },
            _settings.PetPhaseSeconds.ToString(),
            v => { int sec = int.Parse(v); _settings.PetPhaseSeconds = sec; _settings.RequestSave(); _host.SetPetPhaseSeconds(sec); })));
        behavior.Add(Row("信息胶囊展示时长", Combo(
            new[] { ("10", "10 秒"), ("15", "15 秒"), ("20", "20 秒"), ("30", "30 秒（默认）"), ("45", "45 秒"), ("60", "60 秒"), ("120", "120 秒") },
            _settings.InfoPhaseSeconds.ToString(),
            v => { int sec = int.Parse(v); _settings.InfoPhaseSeconds = sec; _settings.RequestSave(); _host.SetInfoPhaseSeconds(sec); })));
        _petBubbleToggle = new ToggleSwitch(_p, _settings.PetBubbleEnabled, "小形象情绪气泡");
        _petBubbleToggle.Changed += v => { _settings.PetBubbleEnabled = v; _settings.RequestSave(); _host.SetPetBubbleEnabled(v); };
        behavior.Add(RowWithSubtitle("小形象情绪气泡", "互动或情境变化时弹出 1.5 秒轻语气泡", _petBubbleToggle));
        _petContextReactToggle = new ToggleSwitch(_p, _settings.PetContextReactEnabled, "小形象情境联动");
        _petContextReactToggle.Changed += v => { _settings.PetContextReactEnabled = v; _settings.RequestSave(); _host.SetPetContextReactEnabled(v); };
        behavior.Add(RowWithSubtitle("小形象情境联动", "跟随听歌、倒计时、电量与负载变化自动切换表情", _petContextReactToggle));
        _petDetachedToggle = new ToggleSwitch(_p, _settings.PetDetached, "桌面独立小宠");
        _petDetachedToggle.Changed += v => { _settings.PetDetached = v; _settings.RequestSave(); _host.SetPetDetached(v); };
        behavior.Add(RowWithSubtitle("桌面独立小宠", "可拖出宠物到桌面悬浮（支持 Alt 拖出与拖回吸附）", _petDetachedToggle));
        _desktopPetSizeCombo = Combo(DesktopPetSizes, DesktopPetPolicy.NormalizeSize(_settings.DesktopPetSize),
            v => { _settings.DesktopPetSize = v; _settings.RequestSave(); _host.SetDesktopPetSize(v); });
        behavior.Add(Row("桌面宠大小", _desktopPetSizeCombo));
        _desktopPetStrollToggle = new ToggleSwitch(_p, _settings.DesktopPetStroll, "桌面宠偶尔散步");
        _desktopPetStrollToggle.Changed += v => { _settings.DesktopPetStroll = v; _settings.RequestSave(); _host.SetDesktopPetStroll(v); };
        behavior.Add(RowWithSubtitle("桌面宠偶尔散步", "开启后在桌面空闲时偶发小步溜达，默认原地安静陪伴", _desktopPetStrollToggle));
        _desktopPetAlwaysOnTopToggle = new ToggleSwitch(_p, _settings.DesktopPetAlwaysOnTop, "桌面宠始终置顶");
        _desktopPetAlwaysOnTopToggle.Changed += v => { _settings.DesktopPetAlwaysOnTop = v; _settings.RequestSave(); _host.SetDesktopPetAlwaysOnTop(v); };
        behavior.Add(Row("桌面宠始终置顶", _desktopPetAlwaysOnTopToggle));
        behavior.Add(ToggleRow("鼠标穿透（只显示不拦截，游戏适用）", _settings.ClickThrough,
            v => { _settings.ClickThrough = v; _settings.RequestSave(); _host.SetClickThrough(v); }));
        // 渲染模式在创建窗口之前就定了，所以只写设置、重启后才生效
        behavior.Add(ToggleRow("软件渲染（更省 CPU 和内存，重启后生效）", _settings.SoftwareRender,
            v => { _settings.SoftwareRender = v; _settings.RequestSave(); }));
        behavior.Add(ToggleRow("截图中隐藏（防截图/录屏入镜）", _settings.HideInScreenshots,
            v => { _settings.HideInScreenshots = v; _settings.RequestSave(); _host.BehaviorOptionsChanged(); }));
        behavior.Add(ToggleRow("顶部胶囊避让窗口关闭按钮", _settings.AvoidWindowButtons,
            v => { _settings.AvoidWindowButtons = v; _settings.RequestSave(); _host.BehaviorOptionsChanged(); }));
        behavior.Add(ToggleRow("顶部胶囊避让浏览器/WPS 标签栏", _settings.AvoidBrowserTabs,
            v => { _settings.AvoidBrowserTabs = v; _settings.RequestSave(); _host.BehaviorOptionsChanged(); }));
        behavior.Add(ToggleRow("切换输入法或 Caps Lock 时弹出轻提示", _settings.ImeToastEnabled,
            v => { _settings.ImeToastEnabled = v; _settings.RequestSave(); _host.BehaviorOptionsChanged(); }));
        behavior.Add(ToggleRow("允许拖入底部任务栏空隙吸附（零注入）", _settings.TaskbarDockEnabled,
            v => { _settings.TaskbarDockEnabled = v; _settings.RequestSave(); _host.BehaviorOptionsChanged(); }));
        var lockPosToggle = new ToggleSwitch(_p, _settings.PositionLocked, "锁定胶囊位置");
        lockPosToggle.Changed += v => { _settings.PositionLocked = v; _settings.RequestSave(); _host.SetPositionLocked(v); };
        behavior.Add(RowWithSubtitle("锁定胶囊位置", "防止误触拖动移位", lockPosToggle));

        var resetPosBtn = OutlineButton("重置位置（顶部居中）", _p.Accent);
        resetPosBtn.Height = 28;
        resetPosBtn.Padding = new Thickness(12, 0, 12, 0);
        resetPosBtn.Click += (_, _) =>
        {
            _settings.PositionLocked = false;
            _settings.Edge = "top";
            _settings.PosAlongEdge = 0.5;
            _settings.FreePosX = 0.5;
            _settings.FreePosY = 0.08;
            _settings.TaskbarDocked = false;
            _settings.TargetScreenBounds = "";
            _settings.RequestSave();
            _host.ResetPosition();
            lockPosToggle.IsChecked = false;
            SyncComboSelection(_edgeCombo, "top");
        };
        behavior.Add(Row("重置位置", resetPosBtn));

        var fsWlBox = MakeDarkTextBox(_settings.FullscreenWhitelist, "逗号分隔的进程名（如 chrome.exe, code.exe），命中时不隐藏");
        fsWlBox.Width = 220;
        fsWlBox.TextChanged += (_, _) => { if (!_ready) return; _settings.FullscreenWhitelist = fsWlBox.Text.Trim(); _settings.RequestSave(); _host.BehaviorOptionsChanged(); };
        behavior.Add(Row("全屏隐藏白名单", fsWlBox));

        var maxWlBox = MakeDarkTextBox(_settings.MaximizeWhitelist, "逗号分隔的进程名（如 chrome.exe），命中时不缩成小黑条");
        maxWlBox.Width = 220;
        maxWlBox.TextChanged += (_, _) => { if (!_ready) return; _settings.MaximizeWhitelist = maxWlBox.Text.Trim(); _settings.RequestSave(); _host.BehaviorOptionsChanged(); };
        behavior.Add(Row("最大化缩条白名单", maxWlBox));

        behavior.Add(Row(alwaysVisLabel, alwaysVisToggle, last: true));
        panel.Children.Add(behavior);

        var assistant = Card("系统通知与划词翻译");
        const string notificationLabel = "监听 Windows 通知并汇总到灵动岛（不拦截系统横幅）";
        _notificationToggle = new ToggleSwitch(_p, _settings.NotificationsEnabled, notificationLabel);
        _notificationError = Hint("");
        _notificationError.Foreground = BrushOf(_p.Warning);
        _notificationToggle.Changed += v =>
        {
            _settings.NotificationsEnabled = v;
            _settings.RequestSave();
            _host.BehaviorOptionsChanged();
            RefreshNotificationStatus();
        };
        assistant.Add(Row(notificationLabel, _notificationToggle));
        assistant.Add(_notificationError);
        RefreshNotificationStatus();
        var notifFilterBox = MakeDarkTextBox(_settings.NotificationsAppFilter, "留空监听全部应用，否则填逗号分隔的应用名关键字");
        notifFilterBox.Width = 220;
        notifFilterBox.TextChanged += (_, _) => { if (!_ready) return; _settings.NotificationsAppFilter = notifFilterBox.Text.Trim(); _settings.RequestSave(); _host.BehaviorOptionsChanged(); };
        assistant.Add(Row("通知应用过滤", notifFilterBox));

        assistant.Add(ToggleRow("启用划词翻译（拖选文字后光标旁浮出「译」按钮）", _settings.TranslateEnabled,
            v => { _settings.TranslateEnabled = v; _settings.RequestSave(); _host.BehaviorOptionsChanged(); }));
        assistant.Add(Row("翻译目标语言", Combo(
            new[] { ("zh-CN", "简体中文"), ("zh-TW", "繁體中文"), ("en", "English"), ("ja", "日本語") },
            _settings.TranslateTargetLang,
            v => { _settings.TranslateTargetLang = v; _settings.RequestSave(); })));
        var transUrlBox = MakeDarkTextBox(_settings.TranslateApiUrl, "留空使用免费 MyMemory；可填 OpenAI 兼容 HTTPS 接口地址");
        transUrlBox.Width = 220;
        transUrlBox.TextChanged += (_, _) => { if (!_ready) return; _settings.TranslateApiUrl = transUrlBox.Text.Trim(); _settings.RequestSave(); };
        assistant.Add(Row("自定义翻译接口（可选）", transUrlBox));
        var transModelBox = MakeDarkTextBox(_settings.TranslateModel, "留空默认 gpt-4o-mini；可填 deepseek-chat / qwen-turbo 等模型名");
        transModelBox.Width = 220;
        transModelBox.TextChanged += (_, _) => { if (!_ready) return; _settings.TranslateModel = transModelBox.Text.Trim(); _settings.RequestSave(); };
        assistant.Add(Row("自定义翻译模型（可选）", transModelBox));
        var transKeyBox = new PasswordBox
        {
            Width = 220, Height = 28, Padding = new Thickness(6, 3, 6, 3),
            Foreground = BrushOf(_p.Text), Background = BrushOf(_p.SurfaceAlt),
            BorderBrush = BrushOf(_p.Track), BorderThickness = new Thickness(1),
            ToolTip = "API Key 加密保存在系统凭据库，不会明文写入 settings.json",
        };
        transKeyBox.Password = _host.AiSecrets?.Get("translate_api_key") ?? "";
        transKeyBox.PasswordChanged += (_, _) =>
        {
            if (!_ready) return;
            string val = transKeyBox.Password.Trim();
            if (string.IsNullOrEmpty(val)) _host.AiSecrets?.Delete("translate_api_key");
            else _host.AiSecrets?.Set("translate_api_key", val);
        };
        assistant.Add(Row("翻译 API Key（加密存储）", transKeyBox, last: true));
        panel.Children.Add(assistant);

        // 监控：刷新率 + 高温告警（阈值可调）
        var monitor = Card("监控");
        monitor.Add(Row("数据刷新率", Combo(
            new[] { ("500", "0.5 秒（流畅）"), ("1000", "1 秒（推荐）"), ("2000", "2 秒（省电）"), ("5000", "5 秒（最省）") },
            _settings.MonitorIntervalMs.ToString(),
            v =>
            {
                int ms = int.Parse(v);
                _settings.MonitorIntervalMs = ms;
                _settings.RequestSave();
                _host.SetMonitorInterval(ms);
            })));
        monitor.Add(ToggleRow("高温告警（超阈值弹浮条提醒）", _settings.TempAlertEnabled,
            v => { _settings.TempAlertEnabled = v; _settings.RequestSave(); }));
        monitor.Add(Row("告警阈值", Combo(
            new[] { ("80", "80°（敏感）"), ("85", "85°"), ("90", "90°（默认 · 红温档）"), ("95", "95°（宽松）") },
            _settings.TempAlertThreshold.ToString(),
            v => { _settings.TempAlertThreshold = int.Parse(v); _settings.RequestSave(); })));
        monitor.Add(ToggleRow("低电量告警（拔电且低于阈值时弹浮条提醒）", _settings.BatteryAlertEnabled,
            v => { _settings.BatteryAlertEnabled = v; _settings.RequestSave(); }));
        monitor.Add(Row("低电告警阈值", Combo(
            new[] { ("15", "15%"), ("20", "20%（默认）"), ("30", "30%"), ("40", "40%") },
            _settings.BatteryAlertThreshold.ToString(),
            v => { _settings.BatteryAlertThreshold = int.Parse(v); _settings.RequestSave(); })));
        monitor.Add(Row("外设低电提醒阈值", Combo(
            new[] { ("5", "5%"), ("10", "10%"), ("15", "15%"), ("20", "20%（默认）"), ("25", "25%"), ("30", "30%"), ("40", "40%"), ("50", "50%") },
            _settings.PeripheralLowBatteryPercent.ToString(),
            v => { _settings.PeripheralLowBatteryPercent = int.Parse(v); _settings.ClampValues(); _settings.RequestSave(); _host.BehaviorOptionsChanged(); })));
        monitor.Add(ToggleRow("外设分级低电提醒（10% 严重 / 5% 紧急）", _settings.BatteryAlertTiered,
            v => { _settings.BatteryAlertTiered = v; _settings.RequestSave(); }));
        monitor.Add(ToggleRow("记录电量历史（仅本地，保留 30 天）", _settings.BatteryHistoryEnabled,
            v =>
            {
                _settings.BatteryHistoryEnabled = v;
                _settings.RequestSave();
                BatteryHistoryService.SetEnabled(v);
            }, last: true));
        panel.Children.Add(monitor);

        var mcp = Card("本地 AI 访问（MCP 只读）");
        mcp.Add(ToggleRow("允许本地 AI 客户端只读查询硬件与 AI 额度（默认关闭）", _settings.McpEnabled,
            v => { _settings.McpEnabled = v; _settings.RequestSave(); _host.McpChanged(); }));
        var mcpBtns = new StackPanel { Orientation = Orientation.Horizontal };
        string exePath = Environment.ProcessPath ?? "BrimPod.exe";
        void FlashCopied(Border btn, string origKey)
        {
            if (btn.Child is not TextBlock tb) return;
            RestoreFlashButton();
            _flashTarget = tb;
            _flashOrigKey = origKey;
            tb.Text = I18n.T("已复制") + " ✓";
            _flashTimer.Stop();
            _flashTimer.Start();
        }
        Border? copyCfgBtn = null;
        copyCfgBtn = GhostLink("复制 MCP 配置", () =>
        {
            try { Clipboard.SetText(McpReadOnlyServer.BuildClientConfigJson(exePath)); FlashCopied(copyCfgBtn!, "复制 MCP 配置"); } catch { }
        });
        copyCfgBtn.Margin = new Thickness(0, 0, 8, 0);
        Border? copyPromptBtn = null;
        copyPromptBtn = GhostLink("复制 AI 配置指令", () =>
        {
            try { Clipboard.SetText(McpReadOnlyServer.BuildAiSetupPrompt(exePath, I18n.Current)); FlashCopied(copyPromptBtn!, "复制 AI 配置指令"); } catch { }
        });
        mcpBtns.Children.Add(copyCfgBtn);
        mcpBtns.Children.Add(copyPromptBtn);
        mcp.Add(Row("快捷接入", mcpBtns, last: true));
        panel.Children.Add(mcp);

        var hotkeys = Card("全局快捷键与手势速查");
        hotkeys.Add(Hint("Ctrl + Alt + Space：展开 / 收起灵动岛\n"
            + "Ctrl + Alt + D：循环切换收起胶囊样式（信息胶囊 / 时间胶囊 / 媒体 / 仪表盘）\n"
            + "Ctrl + Alt + S：循环切换展开面板页签\n"
            + "收起胶囊上滚动滚轮 / 单击鼠标中键：快速切换胶囊视图\n"
            + "左键拖动胶囊或面板顶栏空白区：任意位置自由悬浮，靠近屏幕边缘 24px 内自动磁吸；Esc 取消\n"
            + "连续左键三击胶囊：一键进入半透明专注模式"));
        panel.Children.Add(hotkeys);
        return panel;
    }

    private UIElement BuildContentPage()
    {
        var panel = new StackPanel { Margin = new Thickness(4, 4, 6, 4) };

        var weather = Card("天气");
        weather.Add(Row("天气城市", CityCombo(), last: true));
        panel.Children.Add(weather);

        var items = Card("显示项自定义");
        items.Add(Row("仪表盘显示项", GhostLink("自定义", () => _host.ShowDashSettings())));
        items.Add(Row("信息胶囊显示项", GhostLink("自定义", () => _host.ShowComboSettings())));
        items.Add(Row("监控页显示项", GhostLink("自定义", () => _host.ShowMonitorSettings()), last: true));
        panel.Children.Add(items);

        var privacy = Card("剪贴板保留与隐私保护");
        privacy.Add(Row("历史保留策略", Combo(
            PetUiCatalog.ClipRetentions,
            _settings.ClipboardRetention,
            v => { _settings.ClipboardRetention = v; _settings.RequestSave(); _host.SetClipboardRetention(v); })));
        privacy.Add(Hint("已默认过滤常见密码管理器（1Password / Bitwarden / KeePassXC 等）及系统剪贴板隐私标记；可在此追加额外排除进程名（逗号分隔）："));
        var clipTb = new TextBox
        {
            Width = 260, Height = 30, FontSize = 12,
            Text = _settings.ClipboardExcludedProcesses,
            Background = BrushOf(_p.SurfaceAlt),
            Foreground = BrushOf(_p.Text),
            BorderBrush = BrushOf(_p.Track),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 4, 8, 4),
            ToolTip = "如：wechat,dingtalk",
        };
        clipTb.TextChanged += (_, _) =>
        {
            if (!_ready) return;
            _settings.ClipboardExcludedProcesses = clipTb.Text.Trim();
            ClipboardService.SetExcludedProcesses(_settings.ClipboardExcludedProcesses);
            _settings.RequestSave();
        };
        privacy.Add(Row("追加排除进程", clipTb, last: true));
        panel.Children.Add(privacy);
        return panel;
    }

    private TextBox MakeDarkTextBox(string text, string tooltip) => new()
    {
        Height = 28, FontSize = 11.5, Text = text,
        Background = BrushOf(_p.SurfaceAlt), Foreground = BrushOf(_p.Text),
        BorderBrush = BrushOf(_p.Track), BorderThickness = new Thickness(1),
        Padding = new Thickness(6, 3, 6, 3), ToolTip = tooltip,
    };

    private UIElement BuildSystemPage()
    {
        var panel = new StackPanel { Margin = new Thickness(4, 4, 6, 4) };

        var sys = Card("系统");
        sys.Add(AutostartRow());
        sys.Add(Row("监控网卡", NicCombo(), last: true));
        panel.Children.Add(sys);

        // 版本与按需检查更新（平时零后台静默联网，仅点击按钮时查询官方 GitHub Release）
        var upd = Card("版本与更新");
        var updStatus = new TextBlock
        {
            Text = $"当前版本 v{Settings.AppVersion}",
            FontSize = 12,
            Foreground = BrushOf(_p.Text),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        string latestUrl = UpdateChecker.ReleasesPageUrl;
        UpdateAsset? latestAsset = null;
        string? downloadedPkgPath = null;

        var openRelBtn = OutlineButton("前往下载", _p.Accent);
        openRelBtn.Margin = new Thickness(6, 0, 0, 0);
        openRelBtn.Visibility = Visibility.Collapsed;
        openRelBtn.Click += (_, _) =>
        {
            if (!UpdateChecker.IsSafeOfficialReleaseUrl(latestUrl) && latestUrl != UpdateChecker.ReleasesPageUrl) return;
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(latestUrl) { UseShellExecute = true });
            }
            catch { }
        };
        var dlProgress = new ProgressBar
        {
            Height = 4, Minimum = 0, Maximum = 100, Value = 0,
            Margin = new Thickness(0, 6, 0, 2),
            Visibility = Visibility.Collapsed,
        };
        var dlBtn = OutlineButton("下载更新", _p.Accent);
        dlBtn.Margin = new Thickness(6, 0, 0, 0);
        dlBtn.Visibility = Visibility.Collapsed;
        var cancelDlBtn = OutlineButton("取消下载", _p.Warning);
        cancelDlBtn.Margin = new Thickness(6, 0, 0, 0);
        cancelDlBtn.Visibility = Visibility.Collapsed;
        var restartUpdBtn = PrimaryButton("立即重启更新");
        restartUpdBtn.Margin = new Thickness(6, 0, 0, 0);
        restartUpdBtn.Visibility = Visibility.Collapsed;
        var exitUpdBtn = OutlineButton("退出时更新", _p.TextDim);
        exitUpdBtn.Margin = new Thickness(6, 0, 0, 0);
        exitUpdBtn.Visibility = Visibility.Collapsed;

        cancelDlBtn.Click += (_, _) => { try { _updateDownloadCts?.Cancel(); } catch { } };
        dlBtn.Click += async (_, _) =>
        {
            if (latestAsset is null) return;
            dlBtn.Visibility = Visibility.Collapsed;
            cancelDlBtn.Visibility = Visibility.Visible;
            dlProgress.Visibility = Visibility.Visible;
            dlProgress.Value = 0;
            try { _updateDownloadCts?.Cancel(); } catch { }
            _updateDownloadCts?.Dispose();
            var cts = new System.Threading.CancellationTokenSource();
            _updateDownloadCts = cts;
            string? updDir = StartupService.ResolveUpdateStagingDirectory(out string? dirErr);
            if (string.IsNullOrEmpty(updDir))
            {
                cancelDlBtn.Visibility = Visibility.Collapsed;
                dlProgress.Visibility = Visibility.Collapsed;
                dlBtn.Visibility = Visibility.Visible;
                updStatus.Text = I18n.T(dirErr ?? "无法准备受保护的更新目录");
                updStatus.Foreground = BrushOf(_p.Warning);
                return;
            }
            string safeName = System.IO.Path.GetFileName(latestAsset.Name);
            string dest = System.IO.Path.Combine(updDir, safeName);
            var prog = new Progress<UpdateDownloadProgress>(p =>
            {
                dlProgress.Value = p.Ratio * 100.0;
                double mb = p.BytesRead / 1048576.0;
                double tot = p.TotalBytes / 1048576.0;
                double spd = p.BytesPerSecond / 1048576.0;
                updStatus.Text = I18n.T(p.TotalBytes > 0
                    ? $"下载中：{mb:F1}/{tot:F1} MB（{spd:F1} MB/s）"
                    : $"下载中：{mb:F1} MB（{spd:F1} MB/s）");
            });
            var (ok, err) = await UpdateChecker.DownloadAssetAsync(latestAsset, dest, prog, cts.Token);
            if (!IsLoaded) return;
            cancelDlBtn.Visibility = Visibility.Collapsed;
            if (ok)
            {
                if (StartupService.IsRunningAsAdmin()
                    && (!StartupService.TryHardenAppDirectoryAcl(updDir, out string? pkgAclErr) || !StartupService.HasAdminOnlyWriteFileAcl(dest)))
                {
                    updStatus.Text = I18n.T(pkgAclErr ?? "无法加固已下载更新包的管理员权限");
                    updStatus.Foreground = BrushOf(_p.Warning);
                    dlBtn.Visibility = Visibility.Visible;
                    return;
                }
                downloadedPkgPath = dest;
                dlProgress.Value = 100;
                updStatus.Text = I18n.T(!string.IsNullOrEmpty(latestAsset.Sha256)
                    ? $"已就绪：{safeName}（SHA-256 校验通过）"
                    : $"已就绪：{safeName}（未附带校验和）");
                updStatus.Foreground = BrushOf(_p.Accent);
                restartUpdBtn.Visibility = Visibility.Visible;
                exitUpdBtn.Visibility = Visibility.Visible;
            }
            else
            {
                updStatus.Text = I18n.T(err);
                updStatus.Foreground = BrushOf(_p.Warning);
                dlBtn.Visibility = Visibility.Visible;
            }
        };
        restartUpdBtn.Click += (_, _) =>
        {
            if (downloadedPkgPath is null || latestAsset is null) return;
            string? updDir = StartupService.ResolveUpdateStagingDirectory(out string? dirErr);
            if (string.IsNullOrEmpty(updDir))
            {
                updStatus.Text = I18n.T(dirErr ?? "无法准备受保护的更新目录");
                updStatus.Foreground = BrushOf(_p.Warning);
                return;
            }
            string? script = UpdateChecker.ScheduleWindowsUpdate(
                downloadedPkgPath, latestAsset.IsInstaller, restartAfter: true, Environment.ProcessId,
                stagingDirectory: updDir, expectedPackageSha256: latestAsset.Sha256);
            string? staged = script is null ? null : StartupService.StageUpdateScriptForAdmin(script, out string? stageErr);
            if (staged is not null) { _host.ScheduleUpdate(staged, true); Close(); }
            else
            {
                updStatus.Text = I18n.T(script is null ? "生成更新脚本失败" : "加固管理员更新脚本失败");
                updStatus.Foreground = BrushOf(_p.Warning);
            }
        };
        exitUpdBtn.Click += (_, _) =>
        {
            if (downloadedPkgPath is null || latestAsset is null) return;
            string? updDir = StartupService.ResolveUpdateStagingDirectory(out string? dirErr);
            if (string.IsNullOrEmpty(updDir))
            {
                updStatus.Text = I18n.T(dirErr ?? "无法准备受保护的更新目录");
                updStatus.Foreground = BrushOf(_p.Warning);
                return;
            }
            string? script = UpdateChecker.ScheduleWindowsUpdate(
                downloadedPkgPath, latestAsset.IsInstaller, restartAfter: false, Environment.ProcessId,
                stagingDirectory: updDir, expectedPackageSha256: latestAsset.Sha256);
            string? staged = script is null ? null : StartupService.StageUpdateScriptForAdmin(script, out _);
            if (staged is not null)
            {
                _host.ScheduleUpdate(staged, false);
                updStatus.Text = I18n.T("已安排在退出时自动更新");
                exitUpdBtn.IsEnabled = false;
            }
            else
            {
                updStatus.Text = I18n.T("无法安全暂存更新脚本");
                updStatus.Foreground = BrushOf(_p.Warning);
            }
        };

        var checkBtn = OutlineButton("检查更新", _p.TextDim);
        checkBtn.Click += async (_, _) =>
        {
            checkBtn.IsEnabled = false;
            checkBtn.Content = I18n.T("检查中…");
            updStatus.Foreground = BrushOf(_p.TextDim);
            updStatus.Text = I18n.T("正在连接 GitHub 检查最新版本…");
            var res = await UpdateChecker.CheckLatestAsync(Settings.AppVersion);
            latestUrl = res.ReleaseUrl;
            latestAsset = res.PreferredAsset;
            updStatus.Text = I18n.T(res.Message);
            updStatus.Foreground = BrushOf(!res.Success ? _p.Warning : (res.HasUpdate ? _p.Accent : _p.Text));
            openRelBtn.Content = res.HasUpdate ? I18n.T($"发布页 v{res.LatestVersion}") : I18n.T("查看发布页");
            openRelBtn.Visibility = (res.HasUpdate || !res.Success) ? Visibility.Visible : Visibility.Collapsed;
            dlBtn.Visibility = (res.HasUpdate && latestAsset is not null) ? Visibility.Visible : Visibility.Collapsed;
            checkBtn.Content = I18n.T("检查更新");
            checkBtn.IsEnabled = true;
        };
        var updBtns = new WrapPanel { Orientation = Orientation.Horizontal };
        updBtns.Children.Add(checkBtn);
        updBtns.Children.Add(dlBtn);
        updBtns.Children.Add(cancelDlBtn);
        updBtns.Children.Add(restartUpdBtn);
        updBtns.Children.Add(exitUpdBtn);
        updBtns.Children.Add(openRelBtn);
        var updDock = new DockPanel { MinHeight = 30 };
        DockPanel.SetDock(updBtns, Dock.Right);
        updDock.Children.Add(updBtns);
        updDock.Children.Add(updStatus);
        upd.Add(updDock);
        upd.Add(dlProgress);
        panel.Children.Add(upd);

        if (!_host.IsElevated)
        {
            var perm = Card("权限与免弹窗自启");
            perm.Add(Hint("读取 Intel / AMD CPU 温度需要管理员权限与 PawnIO 驱动。点击下方按钮即可一步提权重启并自动配置「免 UAC 弹窗管理员开机自启」，以后开机或双击图标都将自动以管理员身份运行。"));
            var btnRow = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 2) };
            var adminAuto = PrimaryButton("以管理员重启并开启免弹窗自启");
            adminAuto.Height = 32;
            adminAuto.Margin = new Thickness(0, 0, 8, 4);
            adminAuto.Click += (_, _) => { if (_host.RestartAsAdminWithAutoStart()) Close(); };
            var adminOnce = OutlineButton("仅本次以管理员重启", _p.Warning);
            adminOnce.Margin = new Thickness(0, 0, 0, 4);
            adminOnce.Click += (_, _) => { _host.RestartAsAdmin(); Close(); };
            btnRow.Children.Add(adminAuto);
            btnRow.Children.Add(adminOnce);
            perm.Add(btnRow);
            panel.Children.Add(perm);
        }

        // 硬件传感器驱动（PawnIO）：LHM 0.9.6 通过微软签名驱动统一支持 Intel MSR 与 AMD Ryzen SMN，无需手动高风险开关
        var drv = Card("硬件传感器驱动（PawnIO）");
        drv.Add(Hint("已通过微软签名的 PawnIO 驱动统一读取 Intel 与 AMD Ryzen CPU 温度/功耗（兼容 Win11 内存完整性，无需手动开关）。"));

        var statusDot = new Border
        {
            Width = 8, Height = 8, CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        var statusLabel = new TextBlock
        {
            FontSize = 12, FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var statusRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        statusRow.Children.Add(statusDot);
        statusRow.Children.Add(statusLabel);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var refreshBtn = OutlineButton("重新检测", _p.TextDim);
        refreshBtn.Height = 28;
        refreshBtn.Padding = new Thickness(10, 0, 10, 0);
        refreshBtn.Margin = new Thickness(0, 0, 8, 0);

        var downloadBtn = OutlineButton("下载 PawnIO", _p.Accent);
        downloadBtn.Height = 28;
        downloadBtn.Padding = new Thickness(10, 0, 10, 0);
        downloadBtn.Click += (_, _) =>
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(PawnIoDetector.DownloadUrl)
                {
                    UseShellExecute = true,
                });
            }
            catch { }
        };

        var hwSummaryText = new TextBlock
        {
            FontSize = 11,
            Foreground = BrushOf(_p.TextDim),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
        };

        (PawnIoStatus Status, string Hw, bool Elevated)? lastPawnIo = null;

        void ApplyPawnIoDisplay(PawnIoStatus st, string hw, bool elevated)
        {
            bool ok = st.IsInstalled && !st.IsDisabled;
            statusDot.Background = BrushOf(ok ? (elevated ? _p.Accent : _p.Warning) : _p.Warning);
            statusLabel.Foreground = BrushOf(ok && elevated ? _p.Text : _p.Warning);
            statusLabel.Text = I18n.T(ok
                ? (elevated ? $"{st.Summary} · 管理员权限正常" : $"{st.Summary}（需以管理员重启后读取温度）")
                : st.Summary);
            downloadBtn.Visibility = ok ? Visibility.Collapsed : Visibility.Visible;
            hwSummaryText.Text = hw.StartsWith("已识别硬件：", StringComparison.Ordinal)
                ? I18n.T("已识别硬件：") + hw["已识别硬件：".Length..]
                : I18n.T(hw);
            hwSummaryText.Visibility = string.IsNullOrWhiteSpace(hw) ? Visibility.Collapsed : Visibility.Visible;
        }

        _refreshPawnIoText = () =>
        {
            if (lastPawnIo is { } p) ApplyPawnIoDisplay(p.Status, p.Hw, p.Elevated);
        };

        void RefreshPawnIo()
        {
            bool elevated = _host.IsElevated;
            _ = System.Threading.Tasks.Task.Run(() => (PawnIoDetector.Probe(), _host.GetHardwareSummary()))
                .ContinueWith(t =>
                {
                    if (t.Status != System.Threading.Tasks.TaskStatus.RanToCompletion) return;
                    var (st, hw) = t.Result;
                    Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
                    {
                        lastPawnIo = (st, hw, elevated);
                        ApplyPawnIoDisplay(st, hw, elevated);
                    }));
                });
        }

        refreshBtn.Click += (_, _) => RefreshPawnIo();
        actions.Children.Add(refreshBtn);
        actions.Children.Add(downloadBtn);
        RefreshPawnIo();

        var drvDock = new DockPanel { Margin = new Thickness(0, 4, 0, 0), MinHeight = 32 };
        DockPanel.SetDock(actions, Dock.Right);
        drvDock.Children.Add(actions);
        drvDock.Children.Add(statusRow);
        drv.Add(drvDock);
        drv.Add(hwSummaryText);
        panel.Children.Add(drv);
        return panel;
    }

    // ---------- 开机自启 ----------

    private FrameworkElement AutostartRow()
    {
        var panel = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        var status = new TextBlock
        {
            Foreground = BrushOf(_p.TextDim),
            FontSize = 11,
            Margin = new Thickness(0, 4, 0, 2),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        bool elevated = _host.IsElevated;
        var autoToggle = new ToggleSwitch(_p, false, "开机自动启动");
        var adminToggle = new ToggleSwitch(_p, false, "管理员权限自启");
        bool syncing = false;
        (StartupMode Mode, string? Error)? lastBanner = null;

        void UpdateModeBanner(StartupMode mode, string? error = null)
        {
            lastBanner = (mode, error);
            syncing = true;
            try
            {
                autoToggle.IsChecked = mode != StartupMode.Disabled;
                adminToggle.IsChecked = mode == StartupMode.AdminTask;
            }
            finally { syncing = false; }

            if (!string.IsNullOrEmpty(error))
            {
                status.Foreground = BrushOf(_p.Warning);
                status.Text = I18n.T($"设置失败：{error}");
                status.Visibility = Visibility.Visible;
                return;
            }

            switch (mode)
            {
                case StartupMode.AdminTask:
                    status.Foreground = BrushOf(_p.Accent);
                    status.Text = I18n.T("已启用管理员计划任务：每次开机（及手动双击图标）均自动以管理员运行，免 UAC 弹窗、无需手动切换。");
                    status.Visibility = Visibility.Visible;
                    break;
                case StartupMode.StandardRunKey:
                    status.Foreground = BrushOf(_p.Warning);
                    status.Text = I18n.T("当前为普通权限自启：开机无法直接读取 CPU 温度，建议开启「管理员权限自启」免去每次手动切换。");
                    status.Visibility = Visibility.Visible;
                    break;
                default:
                    status.Text = "";
                    status.Visibility = Visibility.Collapsed;
                    break;
            }
        }

        void ApplyTargetMode(StartupMode target)
        {
            if (target == StartupMode.AdminTask && !elevated)
            {
                // 当前非管理员：一键触发 UAC 重启并由新管理员实例自动写入计划任务
                if (_host.RestartAsAdminWithAutoStart())
                {
                    Close();
                    return;
                }
                UpdateModeBanner(StartupService.GetMode(), "已取消 UAC 管理员授权");
                return;
            }

            autoToggle.IsEnabled = false;
            adminToggle.IsEnabled = false;
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                string? err = StartupService.SetMode(target, elevated);
                var actual = StartupService.GetMode();
                return (err, actual);
            }).ContinueWith(t => Dispatcher.BeginInvoke(new Action(() =>
            {
                autoToggle.IsEnabled = true;
                adminToggle.IsEnabled = true;
                if (t.Status == System.Threading.Tasks.TaskStatus.RanToCompletion)
                    UpdateModeBanner(t.Result.actual, t.Result.err);
                else
                    UpdateModeBanner(StartupMode.Disabled, "设置开机自启失败");
            })));
        }

        // 异步探测真实自启状态（精确区分 AdminTask 与 StandardRunKey）
        _refreshAutostartText = () =>
        {
            if (lastBanner is { } b) UpdateModeBanner(b.Mode, b.Error);
        };
        _ = System.Threading.Tasks.Task.Run(StartupService.GetMode)
            .ContinueWith(t =>
            {
                if (t.Status == System.Threading.Tasks.TaskStatus.RanToCompletion)
                {
                    Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                        new Action(() => UpdateModeBanner(t.Result)));
                }
            });

        autoToggle.Changed += on =>
        {
            if (syncing) return;
            if (!on)
            {
                ApplyTargetMode(StartupMode.Disabled);
                return;
            }
            // 已在管理员态下开启「开机自动启动」时默认直接走管理员计划任务，普通态走注册表（也可随时点下方开关一键升为管理员自启）
            ApplyTargetMode(elevated ? StartupMode.AdminTask : StartupMode.StandardRunKey);
        };

        adminToggle.Changed += on =>
        {
            if (syncing) return;
            if (on)
            {
                ApplyTargetMode(StartupMode.AdminTask);
            }
            else
            {
                ApplyTargetMode(autoToggle.IsChecked ? StartupMode.StandardRunKey : StartupMode.Disabled);
            }
        };

        panel.Children.Add(Row("开机自动启动", autoToggle));
        panel.Children.Add(Row("管理员权限自启（免 UAC 弹窗）", adminToggle, last: true));
        panel.Children.Add(status);
        return panel;
    }

    /// <summary>网卡选择下拉（LiteMonitor PreferredNetwork 同款：自动 + 本机物理网卡）。</summary>
    private ComboBox NicCombo()
    {
        var cb = DarkCombo();
        cb.Items.Add(new ComboBoxItem { Content = "自动选择", Tag = "" });
        cb.SelectedIndex = 0;
        bool populating = true;
        string currentPref = _settings.PreferredNetwork;
        _ = System.Threading.Tasks.Task.Run(ControlService.GetNetworkAdapters)
            .ContinueWith(t =>
            {
                if (t.Status != System.Threading.Tasks.TaskStatus.RanToCompletion) return;
                var nics = t.Result;
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
                {
                    populating = true;
                    try
                    {
                        cb.Items.Clear();
                        int selected = 0;
                        for (int i = 0; i < nics.Count; i++)
                        {
                            var item = new ComboBoxItem { Content = nics[i].Name, Tag = nics[i].Id };
                            if (string.IsNullOrEmpty(nics[i].Id)) FluentChrome.LocalizeTree(item);
                            cb.Items.Add(item);
                            if (nics[i].Id == currentPref) selected = i;
                        }
                        if (cb.Items.Count > 0) cb.SelectedIndex = selected;
                    }
                    finally { populating = false; }
                }));
            });
        cb.SelectionChanged += (_, _) =>
        {
            if (!_ready || populating || cb.SelectedItem is not ComboBoxItem { Tag: string id }) return;
            _settings.PreferredNetwork = id;
            _settings.RequestSave();
            _host.SetPreferredNic(id);
        };
        return cb;
    }

    /// <summary>
    /// 天气城市下拉。
    /// 自定义城市不在候选表里时，把它作为一项（「当前值：xxx」）插进列表并选中：
    /// 否则下拉会回落到「自动定位（IP）」，用户再点它时 SelectedIndex 本来就是 0 →
    /// SelectionChanged 不触发 → SetWeatherCity("") 永远不会被调用，就再也切不回自动定位了。
    /// </summary>
    private ComboBox CityCombo()
    {
        var cb = DarkCombo();
        cb.Items.Add(new ComboBoxItem { Content = "自动定位（IP）", Tag = "" });
        foreach (var c in Cities)
            cb.Items.Add(new ComboBoxItem { Content = c, Tag = c });

        string current = _settings.City;
        bool inList = Array.IndexOf(Cities, current) >= 0;
        if (!string.IsNullOrEmpty(current) && !inList)
            cb.Items.Add(new ComboBoxItem { Content = $"当前值：{current}", Tag = current });
        cb.Items.Add(new ComboBoxItem { Content = "自定义…", Tag = "__custom" });

        int selected = 0;
        for (int i = 0; i < cb.Items.Count; i++)
            if (cb.Items[i] is ComboBoxItem { Tag: string t } && t == current) selected = i;
        cb.SelectedIndex = selected;

        cb.SelectionChanged += (_, _) =>
        {
            if (!_ready || _cityUpdating) return;
            if (cb.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
            if (tag == "__custom")
            {
                string? input = _host.PromptCity();
                if (input is null)
                {
                    SelectCityItem(cb, _settings.City);
                    return;
                }
                _settings.City = input;
                _settings.RequestSave();
                _host.SetWeatherCity(input);
                SelectCityItem(cb, input);
            }
            else
            {
                // 空串 = 自动定位（IP）：这里必须真的调用 SetWeatherCity("")，否则切不回去
                _settings.City = tag;
                _settings.RequestSave();
                _host.SetWeatherCity(tag);
            }
        };
        return cb;
    }

    /// <summary>把城市下拉选中项切到指定城市；列表里没有就先插一项「当前值：xxx」。</summary>
    private void SelectCityItem(ComboBox cb, string city)
    {
        for (int i = 0; i < cb.Items.Count; i++)
            if (cb.Items[i] is ComboBoxItem { Tag: string t } && t == city)
            {
                _cityUpdating = true;
                try { cb.SelectedIndex = i; } finally { _cityUpdating = false; }
                return;
            }
        int at = cb.Items.Count > 0 ? cb.Items.Count - 1 : 0;   // 插在「自定义…」前面
        var cityItem = new ComboBoxItem { Content = $"当前值：{city}", Tag = city };
        FluentChrome.LocalizeTree(cityItem);
        cb.Items.Insert(at, cityItem);
        _cityUpdating = true;
        try { cb.SelectedIndex = at; } finally { _cityUpdating = false; }
    }
}
