using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Island.App.Animation;
using Island.App.Themes;
using Island.Core.Monitoring;

namespace Island.Avalonia;

public sealed partial class IslandWindow
{
    /// <summary>
    private List<LunarSettings.ScreenSetting> _lunarMenuCache = new();
    private DateTime _lunarMenuReadAt = DateTime.MinValue;

    /// <summary>
    /// 动态重建"屏幕设置"菜单：每块屏幕列出自动跟随开关 + 亮度范围档位。
    /// 菜单 Opening 是同步事件，不能在里面等 plutil 子进程（之前每次右键托盘冻结一下）。
    /// 策略：先用 2 秒内的缓存立即建菜单；过期则后台读、读完再重建一次。
    /// </summary>
    private void RebuildLunarSettingsMenu(NativeMenu menu)
    {
        bool fresh = (DateTime.Now - _lunarMenuReadAt).TotalSeconds < 2;
        if (!fresh)
        {
            RunBg(() =>
            {
                var list = LunarSettings.Read();
                Dispatcher.UIThread.Post(() =>
                {
                    _lunarMenuCache = list; _lunarMenuReadAt = DateTime.Now;
                    if (menu.Parent is not null) BuildLunarSettingsMenu(menu, list);   // 菜单还开着才重建
                });
            });
        }
        BuildLunarSettingsMenu(menu, _lunarMenuCache);
    }

    private void BuildLunarSettingsMenu(NativeMenu menu, List<LunarSettings.ScreenSetting> screens)
    {
        menu.Items.Clear();
        var live = _canvas.Screens;
        if (live.Count == 0)
        {
            menu.Items.Add(new NativeMenuItem(I18n.T("正在检测屏幕（或打开一次屏幕页）…")) { IsEnabled = false });
            RunBg(() =>
            {
                var detected = DisplayControl.ListNames();
                if (detected.Count == 0) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_canvas.Screens.Count == 0) _canvas.Screens = detected;
                    if (menu.Parent is not null) BuildLunarSettingsMenu(menu, _lunarMenuCache);
                });
            });
            return;
        }

        foreach (var sc in live)
        {
            var setting = screens.FirstOrDefault(k => k.Uuid == sc.Uuid);
            string uuid = sc.Uuid;
            var sub = new NativeMenu();

            // ---- 直接调亮度：每 10% 一档，勾选当前值 ----
            // 原来这个子菜单只有"亮度范围档位"（写 plist），没有任何能立刻改亮度的入口。
            // 内建屏/外接屏共用一条路：都走 SetPercentEx —— 它内部已经做了
            // 范围钳制、暂停检查、写后回读。旧实现在这里另写了一份"写成功就把 UI 设成目标值"，
            // 没用设备回读值，也没走范围和暂停，和面板两个入口行为不一致。
            {
                var bri = new NativeMenuItem(I18n.T("亮度"));
                var briSub = new NativeMenu();
                bool briPaused = DisplayControl.IsWritePaused(sc.Uuid, DisplayControl.VcpBrightness);
                var (rmin, rmax) = DisplayControl.GetBrightnessRange(sc.Uuid);
                for (int p = 100; p >= 10; p -= 10)
                {
                    int pct = p;
                    bool inRange = pct >= rmin && pct <= rmax;
                    var item = new NativeMenuItem(inRange ? $"{pct}%" : I18n.T($"{pct}%（范围外）"))
                    {
                        ToggleType = NativeMenuItemToggleType.Radio,
                        IsChecked = sc.BrightnessOk && sc.ValuesLoaded && Math.Abs(sc.Brightness - pct) < 6,
                        // 范围外的档位照常可点：内核会钳到边界，点 90% 实际写到上限 ——
                        // 但要让用户看得见"这一档不在范围内"。亮度项被暂停时全部禁用。
                        IsEnabled = !briPaused,
                    };
                    if (briPaused) item.ToolTip = I18n.T("此项写入已暂停，请到屏幕页点\"允许重试\"");
                    string u = sc.Uuid; uint id = sc.Id; bool builtin = sc.Builtin;
                    item.Click += (_, _) => RunBg(() =>
                    {
                        var res = DisplayControl.SetPercentEx(u, id, DisplayControl.VcpBrightness, pct, builtin);
                        int? back = res.Level?.PercentRounded;
                        string msg = res.Status switch
                        {
                            DisplayControl.DdcStatus.Ok => "亮度已调整并读取确认",
                            DisplayControl.DdcStatus.WriteUnconfirmed => "写入已暂停：显示器未确认目标值",
                            DisplayControl.DdcStatus.Paused => "此项写入已暂停",
                            _ => "写入失败：" + (res.Message ?? "请检查连接后重试"),
                        };
                        Dispatcher.UIThread.Post(() =>
                        {
                            // 用设备回读值刷新（而不是目标值），并把结果写进这张卡的状态行
                            _canvas.Screens = _canvas.Screens.Select(x => x.Id == id ? x with
                            {
                                Brightness = res.Ok && back is { } rb ? rb : x.Brightness,
                                Message = msg,
                            } : x).ToList();
                            _canvas.MarkDirty();
                        });
                    });
                    briSub.Items.Add(item);
                }
                if (briPaused)
                    briSub.Items.Add(new NativeMenuItem(I18n.T("写入已暂停 · 到屏幕页点\"允许重试\"")) { IsEnabled = false });
                else if (rmin > 0 || rmax < 100)
                    briSub.Items.Add(new NativeMenuItem(I18n.T($"当前范围 {rmin}–{rmax}%，范围外会写到边界")) { IsEnabled = false });
                bri.Menu = briSub;
                sub.Items.Add(bri);
            }

            // 自动跟随内建屏（只在真有内建屏时才有意义）
            if (live.Any(s => s.Builtin))
            {
                var follow = new NativeMenuItem(I18n.T("自动亮度 · 跟随内建屏"))
                {
                    ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = setting?.FollowBuiltin ?? false,
                };
                follow.Click += (_, _) =>
                {
                    bool next = !follow.IsChecked;
                    follow.IsChecked = next;
                    RunBg(() =>
                    {
                        LunarSettings.SetFollow(uuid, next);
                        var updated = LunarSettings.Read();
                        Dispatcher.UIThread.Post(() =>
                        {
                            _canvas.ScreenSettings = updated;
                            SyncSettingsToKernel(updated);
                            UpdateDemand();
                        });
                    });
                };
                sub.Items.Add(follow);
            }

            // 静音（VCP 141）。显示器不支持时不显示这一项（不摆假控件）。
            if (sc.Mute is { } mv)
            {
                bool muted = mv == 1;   // 1=静音 2=有声
                var muteItem = new NativeMenuItem(I18n.T(muted ? "取消静音" : "静音"))
                {
                    ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = muted,
                };
                string mu = sc.Uuid; uint mid = sc.Id;
                muteItem.Click += (_, _) =>
                {
                    bool next = !muteItem.IsChecked;
                    RunBg(() =>
                    {
                        bool ok = DisplayControl.SetMute(mu, mid, next);
                        Dispatcher.UIThread.Post(() =>
                        {
                            muteItem.IsChecked = ok ? next : muted;
                            _canvas.Screens = _canvas.Screens.Select(s => s.Id == mid ? s with
                            {
                                Mute = ok ? (next ? 1 : 2) : s.Mute,
                                Message = ok ? (next ? "已静音" : "已取消静音") : "静音失败，请检查显示器设置",
                            } : s).ToList();
                            _canvas.MarkDirty();
                        });
                    });
                };
                sub.Items.Add(muteItem);
            }

            // 亮度范围档位（写 plist，给自动跟随引擎限定范围）
            foreach (var (name, lo, hi) in new[] { ("全范围 0-100", 0, 100), ("护眼 10-90", 10, 90), ("窄范围 20-80", 20, 80) })
            {
                string n = name;
                var item = new NativeMenuItem(I18n.T(n))
                {
                    ToggleType = NativeMenuItemToggleType.Radio,
                    IsChecked = setting is not null && setting.Min == lo && setting.Max == hi,
                };
                item.Click += (_, _) => RunBg(() =>
                {
                    if (LunarSettings.SetRange(uuid, lo, hi)) DisplayControl.SetBrightnessRange(uuid, lo, hi);
                });
                sub.Items.Add(item);
            }
            sub.Items.Add(new NativeMenuItem(
                setting is null ? I18n.T("当前亮度 ") + (sc.ValuesLoaded ? $"{sc.Brightness}%" : I18n.T("读取中"))
                                : I18n.T($"当前 {setting.Min}-{setting.Max}% · 预设 {setting.Brightness:F0}%")) { IsEnabled = false });

            string name2 = sc.Name.Length > 12 ? sc.Name[..12] : sc.Name;
            menu.Items.Add(new NativeMenuItem($"{I18n.T("屏幕")} {name2}") { Menu = sub });
        }
    }

    // ---------- 菜单栏托盘（macOS 菜单栏 / Windows 通知区） ----------
    private void SetupTray()
    {
        try
        {
            // 菜单栏专用单色模板图标（黑+alpha）：macOS 自动按深/浅菜单栏反相，
            // 品牌彩色 logo 在深色栏上会糊成一团，不适合当状态栏图标
            using var stream = AssetLoader.Open(new Uri("avares://Island.Avalonia/menubar-44.png"));
            _tray = new TrayIcon { Icon = new WindowIcon(stream), ToolTipText = Island.Core.Monitoring.I18n.BrandName };
            NativeMenuItem Item(string header, Action act)
            {
                var mi = new NativeMenuItem(Island.Core.Monitoring.I18n.T(header));
                mi.Click += (_, _) => act();
                return mi;
            }
            var menu = new NativeMenu();
            menu.Items.Add(Item("设置中心…", OpenSettingsWindow));
            menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(Item("时间胶囊", () => UserPickedView("clock")));
            menu.Items.Add(Item("信息胶囊", () => UserPickedView("combo")));
            menu.Items.Add(Item("仪表盘", () => UserPickedView("dash")));
            menu.Items.Add(Item("AI 额度", () => UserPickedView("ai")));
            menu.Items.Add(Item("媒体律动", () => UserPickedView("media")));
            menu.Items.Add(Item("小形象", () => UserPickedView("pet")));
            menu.Items.Add(new NativeMenuItemSeparator());

            // 倒计时 / 番茄钟快捷子菜单（含 5/15/25/45m 预设、暂停/继续、再来一次、知道了与月历子视图入口）
            var timerMenu = new NativeMenu();
            foreach (int mins in CountdownTimerEngine.DefaultPresetMinutes)
            {
                int m = mins;
                string label = m == 25
                    ? $"{m} {I18n.T("分钟")} · {I18n.T("番茄钟")}"
                    : $"{m} {I18n.T("分钟")}";
                var mi = new NativeMenuItem(label);
                mi.Click += (_, _) => StartCountdownMinutes(m);
                timerMenu.Items.Add(mi);
            }
            timerMenu.Items.Add(new NativeMenuItemSeparator());
            var pauseResumeItem = new NativeMenuItem(I18n.T("暂停"));
            pauseResumeItem.Click += (_, _) => ToggleCountdownPause();
            timerMenu.Items.Add(pauseResumeItem);
            var restartItem = new NativeMenuItem(I18n.T("再来一次"));
            restartItem.Click += (_, _) => RestartCountdown();
            timerMenu.Items.Add(restartItem);
            var ackResetItem = new NativeMenuItem(I18n.T("重置"));
            ackResetItem.Click += (_, _) =>
            {
                if (_countdown.State == CountdownState.Finished) AcknowledgeCountdown();
                else ResetCountdown();
            };
            timerMenu.Items.Add(ackResetItem);
            timerMenu.Items.Add(new NativeMenuItemSeparator());
            timerMenu.Items.Add(Item("月历与倒计时", () =>
            {
                UserPickedPage("monitor");
                _canvas.OpenCalendarSubView();
                SetExpanded(true);
            }));
            timerMenu.Opening += (_, _) =>
            {
                var st = _countdown.State;
                pauseResumeItem.IsEnabled = st is CountdownState.Running or CountdownState.Paused;
                pauseResumeItem.Header = st == CountdownState.Paused ? I18n.T("继续") : I18n.T("暂停");
                ackResetItem.IsEnabled = st != CountdownState.Idle;
                ackResetItem.Header = st == CountdownState.Finished ? I18n.T("知道了") : I18n.T("重置");
            };
            menu.Items.Add(new NativeMenuItem($"{I18n.T("倒计时")} / {I18n.T("番茄钟")}") { Menu = timerMenu });
            // Mac 功能开关：显示器控制（内置月光功能，无需另装/另启动）
            if (OperatingSystem.IsMacOS())
            {
                var lunarMenu = new NativeMenu();
                lunarMenu.Items.Add(Item("打开屏幕控制面板", () => { UserPickedPage("screens"); SetExpanded(true); RefreshScreens(); }));
                var settingsHost = new NativeMenuItem(Island.Core.Monitoring.I18n.T("屏幕设置")) { Menu = new NativeMenu() };
                lunarMenu.Items.Add(settingsHost);
                lunarMenu.Items.Add(new NativeMenuItemSeparator());
                var builtinActionItem = new NativeMenuItem(Island.Core.Monitoring.I18n.T("关闭内建屏"));
                bool? hasBuiltinKnown = null;
                RunBg(() =>
                {
                    bool hb = DisplayControl.ListNames().Any(s => s.Builtin);
                    Dispatcher.UIThread.Post(() => hasBuiltinKnown = hb);
                });
                builtinActionItem.Click += (_, _) =>
                {
                    if (DisplayControl.IsBuiltinOff)
                    {
                        RunBg(() =>
                        {
                            RestoreBuiltinAndForget();
                            Dispatcher.UIThread.Post(() =>
                            {
                                _canvas.BuiltinOff = false;
                                _canvas.BuiltinOffCountdown = null;
                                _canvas.MarkDirty();
                                RefreshScreens();
                            });
                        });
                    }
                    else
                    {
                        _ = System.Threading.Tasks.Task.Run(async () =>
                        {
                            try
                            {
                                var (b, ext) = DisplayControl.FindBuiltinFast();
                                string? err = CloseBuiltinAndRemember(b.id, b.uuid, ext);
                                await Dispatcher.UIThread.InvokeAsync(() =>
                                {
                                    _canvas.BuiltinOff = DisplayControl.IsBuiltinOff;
                                    _canvas.BuiltinOffCountdown = DisplayControl.BuiltinOffCountdown;
                                    if (err is not null)
                                    {
                                        _canvas.AutoFollowStatus = "关闭失败：" + err;
                                    }
                                    else
                                    {
                                        _canvas.Screens = _canvas.Screens.Where(s => !s.Builtin).ToList();
                                        if (_canvas.BuiltinOff) _builtinCountdownTimer.Start();
                                    }
                                    _canvas.MarkDirty();
                                });
                            }
                            catch (Exception ex)
                            {
                                await Dispatcher.UIThread.InvokeAsync(() =>
                                {
                                    _canvas.AutoFollowStatus = "关闭失败：" + ex.Message;
                                    _canvas.MarkDirty();
                                });
                            }
                        });
                    }
                };
                lunarMenu.Items.Add(builtinActionItem);
                lunarMenu.Opening += (_, _) =>
                {
                    RebuildLunarSettingsMenu(settingsHost.Menu!);
                    bool off = DisplayControl.IsBuiltinOff;
                    bool hb = off || _canvas.Screens.Any(s => s.Builtin) || (hasBuiltinKnown ?? true);
                    builtinActionItem.Header = Island.Core.Monitoring.I18n.T(off ? "恢复内建屏" : "关闭内建屏");
                    builtinActionItem.IsVisible = hb;
                };
                menu.Items.Add(new NativeMenuItem(Island.Core.Monitoring.I18n.T("显示器控制")) { Menu = lunarMenu });
            }
            // 主题子菜单（9 套，与 Windows 版同名；海岛假日拆成日/夜/自动三项）
            var themeMenu = new NativeMenu();
            foreach (var t in new[] { ("Dark", "深色"), ("Light", "浅色"), ("OneDark", "One Dark Pro"),
                     ("GitHubDark", "GitHub Dark"), ("Dracula", "Dracula"), ("NightOwl", "Night Owl"),
                     ("IslandAuto", "海岛假日 · 自动日夜"), ("IslandDay", "海岛假日 · 白天"), ("IslandNight", "海岛假日 · 夜晚"),
                     ("Cyberpunk", "赛博朋克"), ("Pixel", "像素方块") })
            {
                string n = t.Item1;
                var mi = new NativeMenuItem(Island.Core.Monitoring.I18n.T(t.Item2)) { ToggleType = NativeMenuItemToggleType.Radio, IsChecked = _themeName == n };
                mi.Click += (_, _) => SetTheme(n);
                themeMenu.Items.Add(mi);
            }
            var themeHost = new NativeMenuItem(Island.Core.Monitoring.I18n.T("面板主题")) { Menu = themeMenu };
            themeMenu.Opening += (_, _) =>
            {
                int i = 0;
                foreach (var t in new[] { "Dark", "Light", "OneDark", "GitHubDark", "Dracula", "NightOwl", "IslandAuto", "IslandDay", "IslandNight", "Cyberpunk", "Pixel" })
                    if (i < themeMenu.Items.Count) ((NativeMenuItem)themeMenu.Items[i++]).IsChecked = _themeName == t;
            };
            menu.Items.Add(themeHost);

            // ---------- 收起样式（单选）+ 自动轮换 ----------
            var styleMenu = new NativeMenu();
            var styleItems = new List<(string Name, string Label, NativeMenuItem Item)>();
            foreach (var (n, label) in new[] { ("clock", "时间胶囊"), ("combo", "信息胶囊"), ("dash", "仪表盘"), ("ai", "AI 额度"), ("media", "媒体律动"), ("pet", "小形象") })
            {
                var mi = new NativeMenuItem(Island.Core.Monitoring.I18n.T(label)) { ToggleType = NativeMenuItemToggleType.Radio, IsChecked = _canvas.View == n };
                mi.Click += (_, _) => UserPickedView(n);   // 落盘 + 记录手选
                styleItems.Add((n, label, mi));
                styleMenu.Items.Add(mi);
            }
            styleMenu.Items.Add(new NativeMenuItemSeparator());
            // 自动轮换与长期小形象保持强互斥（对齐设置中心与 Windows 端）
            var cycleItem = new NativeMenuItem(Island.Core.Monitoring.I18n.T("自动轮换（小形象 ⇄ 信息胶囊）"))
            { ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = _autoCycle && !_petHoverOnly };
            var hoverPetItem = new NativeMenuItem(Island.Core.Monitoring.I18n.T("长期小形象（悬停展开信息）"))
            { ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = _petHoverOnly };
            cycleItem.Click += (_, _) =>
            {
                bool next = !_autoCycle;
                if (next && _petHoverOnly) SetPetHoverOnlyMode(false);
                _autoCycle = next;
                UpdateSetting(s => s.AutoCycleViews = _autoCycle);
                cycleItem.IsChecked = _autoCycle;
                hoverPetItem.IsChecked = _petHoverOnly;
                if (_autoCycle) StartPetCycle();
                else _cycleTimer.Stop();
            };
            styleMenu.Items.Add(cycleItem);
            hoverPetItem.Click += (_, _) =>
            {
                bool next = !_petHoverOnly;
                if (next && _autoCycle)
                {
                    _autoCycle = false;
                    UpdateSetting(s => s.AutoCycleViews = false);
                    _cycleTimer.Stop();
                }
                SetPetHoverOnlyMode(next);
                hoverPetItem.IsChecked = _petHoverOnly;
                cycleItem.IsChecked = _autoCycle;
            };
            styleMenu.Items.Add(hoverPetItem);
            var styleHost = new NativeMenuItem(Island.Core.Monitoring.I18n.T("收起样式")) { Menu = styleMenu };
            styleMenu.Opening += (_, _) =>
            {
                foreach (var it in styleItems) it.Item.IsChecked = _canvas.View == it.Name;
                cycleItem.IsChecked = _autoCycle && !_petHoverOnly;
                hoverPetItem.IsChecked = _petHoverOnly;
            };
            menu.Items.Add(styleHost);

            // ---------- 小形象款式 ----------
            var petStyleMenu = new NativeMenu();
            var petStyleItems = new List<(string Id, NativeMenuItem Item)>();
            foreach (var (id, label) in PetFaceAv.Styles)
            {
                var mi = new NativeMenuItem(Island.Core.Monitoring.I18n.T(label)) { ToggleType = NativeMenuItemToggleType.Radio, IsChecked = _canvas.Pet.Style == id };
                mi.Click += (_, _) => SetPetStyle(id);
                petStyleItems.Add((id, mi));
                petStyleMenu.Items.Add(mi);
            }
            var petStyleHost = new NativeMenuItem(Island.Core.Monitoring.I18n.T("小形象款式")) { Menu = petStyleMenu };
            petStyleMenu.Opening += (_, _) =>
            {
                foreach (var it in petStyleItems) it.Item.IsChecked = _canvas.Pet.Style == it.Id;
            };
            menu.Items.Add(petStyleHost);
            menu.Items.Add(Item("宠物伙伴", () =>
            {
                UserPickedPage("monitor");
                _canvas.OpenPetSubView();
                SetExpanded(true);
            }));
            var detachPetItem = new NativeMenuItem(Island.Core.Monitoring.I18n.T(_petDetached ? "收回灵动岛" : "放到桌面"));
            detachPetItem.Click += (_, _) => SetPetDetached(!_petDetached, showWelcomeBack: _petDetached);
            menu.Items.Add(detachPetItem);
            menu.Opening += (_, _) =>
            {
                detachPetItem.Header = Island.Core.Monitoring.I18n.T(_petDetached ? "收回灵动岛" : "放到桌面");
            };

            // ---------- 收起态装饰 ----------
            var decorMenu = new NativeMenu();
            void AddDecor(string label, Func<bool> get, Action<bool> set, Action<Island.App.Services.Settings, bool> persist)
            {
                var mi = new NativeMenuItem(Island.Core.Monitoring.I18n.T(label)) { ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = get() };
                mi.Click += (_, _) =>
                {
                    bool next = !get();
                    set(next);
                    UpdateSetting(s => persist(s, next));
                    RefreshCollapsedWidth();
                };
                decorMenu.Items.Add(mi);
            }
            AddDecor("刘海融合造型", () => _canvas.DecorNotch, v => _canvas.DecorNotch = v, (s, v) => s.DecorNotch = v);
            AddDecor("字母标识环 C/M/G/D", () => _canvas.DecorLetters, v => _canvas.DecorLetters = v, (s, v) => s.DecorLetters = v);
            var decorHost = new NativeMenuItem(Island.Core.Monitoring.I18n.T("收起态装饰")) { Menu = decorMenu };
            decorMenu.Opening += (_, _) =>
            {
                var items = decorMenu.Items.OfType<NativeMenuItem>().ToList();
                if (items.Count == 2)
                {
                    items[0].IsChecked = _canvas.DecorNotch;
                    items[1].IsChecked = _canvas.DecorLetters;
                }
            };
            menu.Items.Add(decorHost);

            // ---------- 信息胶囊样式 ----------
            var style2Menu = new NativeMenu();
            var heroItem = new NativeMenuItem(Island.Core.Monitoring.I18n.T("数字主角")) { ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = _canvas.ComboNumericHero };
            var classicItem = new NativeMenuItem(Island.Core.Monitoring.I18n.T("经典版（时间同级）")) { ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = !_canvas.ComboNumericHero };
            void SetComboStyle(bool hero)
            {
                _canvas.ComboNumericHero = hero;
                UpdateSetting(s => s.ComboNumericHero = hero);
                RefreshCollapsedWidth();
                heroItem.IsChecked = hero;
                classicItem.IsChecked = !hero;
            }
            heroItem.Click += (_, _) => SetComboStyle(true);
            classicItem.Click += (_, _) => SetComboStyle(false);
            style2Menu.Items.Add(heroItem);
            style2Menu.Items.Add(classicItem);
            var style2Host = new NativeMenuItem(Island.Core.Monitoring.I18n.T("胶囊样式")) { Menu = style2Menu };
            style2Menu.Opening += (_, _) =>
            {
                heroItem.IsChecked = _canvas.ComboNumericHero;
                classicItem.IsChecked = !_canvas.ComboNumericHero;
            };
            menu.Items.Add(style2Host);

            // ---------- 行为设置 ----------
            var behMenu = new NativeMenu();
            var topItem = new NativeMenuItem(Island.Core.Monitoring.I18n.T("常驻置顶")) { ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = _alwaysOnTop };
            topItem.Click += (_, _) =>
            {
                _alwaysOnTop = !_alwaysOnTop;
                ApplyAlwaysOnTop();
                UpdateSetting(s => s.AlwaysOnTop = _alwaysOnTop);
            };
            behMenu.Items.Add(topItem);
            var hideFsItem = new NativeMenuItem(Island.Core.Monitoring.I18n.T("全屏游戏/视频时自动隐藏")) { ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = _hideFullscreen };
            hideFsItem.Click += (_, _) =>
            {
                _hideFullscreen = !_hideFullscreen;
                ApplyAlwaysOnTop();
                UpdateSetting(s => s.HideFullscreen = _hideFullscreen);
            };
            behMenu.Items.Add(hideFsItem);
            var thruItem = new NativeMenuItem(Island.Core.Monitoring.I18n.T("鼠标穿透")) { ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = _clickThrough };
            thruItem.Click += (_, _) =>
            {
                _clickThrough = !_clickThrough;
                ApplyClickThrough();
                UpdateSetting(s => s.ClickThrough = _clickThrough);
            };
            behMenu.Items.Add(thruItem);
            var lockPosItem = new NativeMenuItem(Island.Core.Monitoring.I18n.T("锁定当前位置"))
            {
                ToggleType = NativeMenuItemToggleType.CheckBox,
                IsChecked = _settings.PositionLocked,
            };
            lockPosItem.Click += (_, _) => SetPositionLocked(!_settings.PositionLocked);
            behMenu.Items.Add(lockPosItem);
            behMenu.Items.Add(Item("重置位置（顶部居中）", ResetPositionToTopCenter));
            behMenu.Items.Add(new NativeMenuItemSeparator());
            var expMenu = new NativeMenu();
            var expItems = new List<(string Name, string Label, NativeMenuItem Item)>();
            foreach (var (n, label) in new[] { ("hover", "悬停展开"), ("always", "常驻展开"), ("never", "仅点击展开") })
            {
                var mi = new NativeMenuItem(Island.Core.Monitoring.I18n.T(label)) { ToggleType = NativeMenuItemToggleType.Radio, IsChecked = _expandMode == n };
                mi.Click += (_, _) =>
                {
                    _expandMode = n;
                    ApplyExpandMode();
                    UpdateSetting(s => s.ExpandMode = n);
                };
                expItems.Add((n, label, mi));
                expMenu.Items.Add(mi);
            }
            var expHost = new NativeMenuItem(Island.Core.Monitoring.I18n.T("展开方式")) { Menu = expMenu };
            expMenu.Opening += (_, _) =>
            {
                foreach (var it in expItems) it.Item.IsChecked = _expandMode == it.Name;
            };
            behMenu.Items.Add(expHost);

            var clipRetMenu = new NativeMenu();
            var clipRetItems = new List<(string Name, NativeMenuItem Item)>();
            foreach (var n in ClipboardHistory.RetentionOptions)
            {
                var mi = new NativeMenuItem(Island.Core.Monitoring.I18n.T(ClipboardHistory.RetentionLabel(n))) { ToggleType = NativeMenuItemToggleType.Radio, IsChecked = _clipRetention == n };
                mi.Click += (_, _) =>
                {
                    _clipRetention = n;
                    _clips.SetRetention(n);
                    UpdateSetting(s => s.ClipboardRetention = n);
                    RunBg(() =>
                    {
                        if (ClipboardHistory.RetentionDays(_clips.Retention) > 0) _clips.ApplyRetention();
                        _clips.Save();
                        Dispatcher.UIThread.Post(() =>
                        {
                            _canvas.Clips = _clips.Items;
                            _canvas.MarkDirty();
                        });
                    });
                };
                clipRetItems.Add((n, mi));
                clipRetMenu.Items.Add(mi);
            }
            var clipRetHost = new NativeMenuItem(Island.Core.Monitoring.I18n.T("剪贴板保留")) { Menu = clipRetMenu };
            clipRetMenu.Opening += (_, _) =>
            {
                foreach (var it in clipRetItems) it.Item.IsChecked = _clipRetention == it.Name;
            };
            behMenu.Items.Add(clipRetHost);

            bool autoClose = _settings.AutoCloseBuiltin;
            var autoCloseItem = new NativeMenuItem(Island.Core.Monitoring.I18n.T("启动时关闭内建屏")) { ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = autoClose };
            autoCloseItem.Click += (_, _) =>
            {
                bool next = !autoCloseItem.IsChecked;
                if (!next && DisplayControl.IsBuiltinOff)
                    RunBg(() => DisplayControl.RestoreBuiltin());
                UpdateSetting(s => s.AutoCloseBuiltin = next);
                autoCloseItem.IsChecked = next;
                Console.Error.WriteLine($"[display] 启动自动关内建屏开关 → {next}");
            };
            behMenu.Items.Add(autoCloseItem);
            behMenu.Opening += (_, _) =>
            {
                topItem.IsChecked = _alwaysOnTop;
                hideFsItem.IsChecked = _hideFullscreen;
                thruItem.IsChecked = _clickThrough;
                lockPosItem.IsChecked = _settings.PositionLocked;
                autoCloseItem.IsChecked = _settings.AutoCloseBuiltin;
            };

            menu.Items.Add(new NativeMenuItem(Island.Core.Monitoring.I18n.T("行为")) { Menu = behMenu });

            var langMenu = new NativeMenu();
            foreach (var (code, label) in Island.Core.Monitoring.I18n.GetLanguageChoices())
            {
                string c = code;
                var lmi = new NativeMenuItem(label)
                {
                    ToggleType = NativeMenuItemToggleType.Radio,
                    IsChecked = Island.Core.Monitoring.I18n.NormalizeSettingCode(_settings.Language) == c,
                };
                lmi.Click += (_, _) => SetMacLanguage(c);
                langMenu.Items.Add(lmi);
            }
            menu.Items.Add(new NativeMenuItem(Island.Core.Monitoring.I18n.T("界面语言")) { Menu = langMenu });

            menu.Items.Add(Item("退出", QuitGracefully));
            _tray.Menu = menu;
            _tray.IsVisible = true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[tray] init failed: {ex}");
        }
    }
}
