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
    private UIElement BuildAiQuotaPage()
    {
        var panel = new StackPanel { Margin = new Thickness(4, 4, 6, 4) };
        var columns = QuotaColumnConfig.ParseList(_settings.AiQuotaColumnsJson);
        if (columns.Count == 0) columns = AiQuotaEngine.DetectDefaultColumns();

        void SaveColumns()
        {
            _settings.AiQuotaColumnsJson = QuotaColumnConfig.SerializeList(columns);
            _settings.RequestSave();
            _host.ApplyAiQuotaConfig();
        }

        // 1. 配额显示与按需省电说明
        var disp = Card("配额显示（按需省电模式）");
        disp.Add(Hint("仅在查看收起态「AI 额度」胶囊或展开面板「额度」页时刷新（3 分钟冷却），离开后零后台轮询、零额外功耗。API 密钥与登录凭据仅通过 Windows DPAPI 加密保存，绝不写入 settings.json。"));
        disp.Add(ToggleRow("显示剩余额度（关 = 已用比例 / 开 = 剩余比例）", _settings.AiQuotaShowRemaining,
            v => { _settings.AiQuotaShowRemaining = v; _settings.RequestSave(); _host.ApplyAiQuotaConfig(); }));
        disp.Add(ToggleRow("收起胶囊嵌套多环（外→内按短→长周期，最多 3 环）", _settings.AiQuotaNestedRings,
            v => { _settings.AiQuotaNestedRings = v; _settings.RequestSave(); _host.ApplyAiQuotaConfig(); }));
        disp.Add(ToggleRow("环内显示工具首字母", _settings.AiQuotaRingLetters,
            v => { _settings.AiQuotaRingLetters = v; _settings.RequestSave(); _host.ApplyAiQuotaConfig(); }));
        ComboBox? critCombo = null;
        var warnCombo = Combo(
            new[] { ("30", "30%"), ("40", "40%"), ("50", "50%"), ("60", "60%"), ("65", "65%"), ("70", "70%"), ("75", "75%"), ("80", "80%"), ("85", "85%"), ("90", "90%"), ("95", "95%") },
            _settings.QuotaWarningPercent.ToString(),
            v =>
            {
                _settings.QuotaWarningPercent = int.Parse(v);
                _settings.ClampValues();
                if (critCombo is not null) SyncComboSelection(critCombo, _settings.QuotaCriticalPercent.ToString());
                _settings.RequestSave();
                _host.ApplyAiQuotaConfig();
            });
        critCombo = Combo(
            new[] { ("50", "50%"), ("55", "55%"), ("60", "60%"), ("65", "65%"), ("70", "70%"), ("75", "75%"), ("80", "80%"), ("85", "85%"), ("90", "90%"), ("95", "95%"), ("99", "99%") },
            _settings.QuotaCriticalPercent.ToString(),
            v =>
            {
                int nextCrit = int.Parse(v);
                if (_settings.QuotaWarningPercent >= nextCrit)
                    _settings.QuotaWarningPercent = Math.Max(30, nextCrit - 5);
                _settings.QuotaCriticalPercent = nextCrit;
                _settings.ClampValues();
                SyncComboSelection(warnCombo, _settings.QuotaWarningPercent.ToString());
                SyncComboSelection(critCombo, _settings.QuotaCriticalPercent.ToString());
                _settings.RequestSave();
                _host.ApplyAiQuotaConfig();
            });
        disp.Add(Row("额度预警阈值", warnCombo));
        disp.Add(Row("额度告警阈值", critCombo, last: true));
        panel.Children.Add(disp);

        // 2. 列配置列表（折叠行设计：8 个工具一眼全可见，点「编辑」展开该列详情）
        var colsCard = Card("监控列配置（每页并排 4 列，点「编辑」展开单列配置）");
        var colsHost = new StackPanel();
        var topActions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        string? expandedColId = null;

        void RebuildColumnsUi()
        {
            colsHost.Children.Clear();
            var quotaOpts = AiToolCatalog.QuotaSources.Select(d => (d.Id, d.DisplayName)).ToArray();
            var statsOpts = AiToolCatalog.StatsApps.Select(d => (d.Id, d.DisplayName)).ToArray();

            for (int i = 0; i < columns.Count; i++)
            {
                int idx = i;
                var col = columns[idx];
                var desc = AiToolCatalog.Find(col.QuotaSource);
                bool isOpen = expandedColId == col.Id;
                var box = new Border
                {
                    CornerRadius = new CornerRadius(8),
                    Background = BrushOf(_p.Surface),
                    BorderBrush = BrushOf(isOpen ? _p.Accent : _p.Track),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(10, 7, 10, 7),
                    Margin = new Thickness(0, 0, 0, 6),
                };
                var sp = new StackPanel();

                // 首行：标题 + 展开编辑 / 上移 / 下移 / 测试 / 删除
                var hdr = new DockPanel();
                var btns = new StackPanel { Orientation = Orientation.Horizontal };
                DockPanel.SetDock(btns, Dock.Right);

                var statusTb = new TextBlock { FontSize = 10.5, Foreground = BrushOf(_p.TextDim), Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };

                var btnEdit = OutlineButton(isOpen ? "收起 ▴" : "编辑 ▾", _p.Accent);
                btnEdit.Padding = new Thickness(8, 2, 8, 2);
                btnEdit.Margin = new Thickness(0, 0, 4, 0);
                btnEdit.Click += (_, _) => { expandedColId = isOpen ? null : col.Id; RebuildColumnsUi(); };

                var btnUp = OutlineButton("↑", _p.TextDim);
                btnUp.Padding = new Thickness(6, 2, 6, 2);
                btnUp.Margin = new Thickness(0, 0, 3, 0);
                btnUp.IsEnabled = idx > 0;
                btnUp.Click += (_, _) => { (columns[idx - 1], columns[idx]) = (columns[idx], columns[idx - 1]); SaveColumns(); RebuildColumnsUi(); };

                var btnDown = OutlineButton("↓", _p.TextDim);
                btnDown.Padding = new Thickness(6, 2, 6, 2);
                btnDown.Margin = new Thickness(0, 0, 4, 0);
                btnDown.IsEnabled = idx + 1 < columns.Count;
                btnDown.Click += (_, _) => { (columns[idx + 1], columns[idx]) = (columns[idx], columns[idx + 1]); SaveColumns(); RebuildColumnsUi(); };

                var btnTest = OutlineButton("测试", _p.Accent);
                btnTest.Padding = new Thickness(7, 2, 7, 2);
                btnTest.Margin = new Thickness(0, 0, 4, 0);
                btnTest.Click += async (_, _) =>
                {
                    if (_host.AiQuota is null) return;
                    btnTest.IsEnabled = false;
                    statusTb.Text = I18n.T("正在测试…");
                    var (ok, msg, _) = await _host.AiQuota.TestColumnAsync(col);
                    statusTb.Text = I18n.T(msg);
                    statusTb.Foreground = BrushOf(ok ? _p.Down : _p.Warning);
                    btnTest.IsEnabled = true;
                };

                var btnDel = OutlineButton("删除", _p.Up);
                btnDel.Padding = new Thickness(7, 2, 7, 2);
                btnDel.Click += (_, _) =>
                {
                    _host.AiQuota?.DeleteColumnSecrets(col.Id);
                    columns.RemoveAt(idx);
                    SaveColumns();
                    RebuildColumnsUi();
                };

                btns.Children.Add(btnEdit);
                btns.Children.Add(btnUp);
                btns.Children.Add(btnDown);
                btns.Children.Add(btnTest);
                btns.Children.Add(btnDel);
                hdr.Children.Add(btns);
                hdr.Children.Add(new TextBlock
                {
                    Text = $"#{idx + 1}  {I18n.TryUi(col.EffectiveName)}",
                    FontSize = 12.5, FontWeight = FontWeights.SemiBold,
                    Foreground = BrushOf(_p.Text), VerticalAlignment = VerticalAlignment.Center,
                });
                sp.Children.Add(hdr);

                if (!isOpen)
                {
                    sp.Children.Add(statusTb);
                    box.Child = sp;
                    colsHost.Children.Add(box);
                    continue;
                }

                // 展开详情区
                var detailSep = new Border { Height = 1, Background = BrushOf(_p.Track), Margin = new Thickness(0, 6, 0, 6), Opacity = 0.5 };
                sp.Children.Add(detailSep);

                // 配额来源 / 统计应用
                var g1 = new Grid { Margin = new Thickness(0, 0, 0, 6) };
                g1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
                g1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var qPanel = new StackPanel();
                qPanel.Children.Add(new TextBlock { Text = "配额来源", FontSize = 10.5, Foreground = BrushOf(_p.TextDim), Margin = new Thickness(0, 0, 0, 2) });
                qPanel.Children.Add(Combo(quotaOpts, col.QuotaSource, v =>
                {
                    col.QuotaSource = v;
                    SaveColumns();
                    RebuildColumnsUi();
                }));
                g1.Children.Add(qPanel);

                var sPanel = new StackPanel();
                sPanel.Children.Add(new TextBlock { Text = "统计应用（Token & 费用）", FontSize = 10.5, Foreground = BrushOf(_p.TextDim), Margin = new Thickness(0, 0, 0, 2) });
                sPanel.Children.Add(Combo(statsOpts, col.StatsApp, v =>
                {
                    col.StatsApp = v;
                    SaveColumns();
                }));
                Grid.SetColumn(sPanel, 2);
                g1.Children.Add(sPanel);
                sp.Children.Add(g1);

                // 显示名称 + 目标金额（余额型可选）
                var g2 = new Grid { Margin = new Thickness(0, 0, 0, 6) };
                g2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
                g2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });

                var nameTb = MakeDarkTextBox(col.DisplayName, "留空使用默认名称");
                nameTb.TextChanged += (_, _) => { col.DisplayName = nameTb.Text.Trim(); SaveColumns(); };
                var nameWrap = new StackPanel();
                nameWrap.Children.Add(new TextBlock { Text = "自定义名称", FontSize = 10.5, Foreground = BrushOf(_p.TextDim), Margin = new Thickness(0, 0, 0, 2) });
                nameWrap.Children.Add(nameTb);
                g2.Children.Add(nameWrap);

                var targetTb = MakeDarkTextBox(col.TargetAmount?.ToString("0.##") ?? "", "如 100");
                targetTb.TextChanged += (_, _) =>
                {
                    if (double.TryParse(targetTb.Text.Trim(), out double t) && t > 0) col.TargetAmount = t;
                    else col.TargetAmount = null;
                    SaveColumns();
                };
                var targetWrap = new StackPanel();
                targetWrap.Children.Add(new TextBlock { Text = "目标金额（可选）", FontSize = 10.5, Foreground = BrushOf(_p.TextDim), Margin = new Thickness(0, 0, 0, 2) });
                targetWrap.Children.Add(targetTb);
                Grid.SetColumn(targetWrap, 2);
                g2.Children.Add(targetWrap);
                sp.Children.Add(g2);

                // 工具专属凭据 / 开关
                if (desc.AuthKind is QuotaAuthKind.ApiKey or QuotaAuthKind.LocalOrApiKey)
                {
                    string secKey = AiQuotaEngine.ApiKeySecretKey(col.Id);
                    bool hasKey = _host.AiSecrets?.Has(secKey) == true;
                    var keyRow = new DockPanel { Margin = new Thickness(0, 2, 0, 4) };
                    var saveKeyBtn = OutlineButton("保存密钥", _p.Accent);
                    saveKeyBtn.Padding = new Thickness(8, 2, 8, 2);
                    saveKeyBtn.Margin = new Thickness(6, 0, 0, 0);
                    var clearKeyBtn = OutlineButton("清除", _p.TextDim);
                    clearKeyBtn.Padding = new Thickness(8, 2, 8, 2);
                    clearKeyBtn.Margin = new Thickness(4, 0, 0, 0);
                    clearKeyBtn.IsEnabled = hasKey;
                    DockPanel.SetDock(clearKeyBtn, Dock.Right);
                    DockPanel.SetDock(saveKeyBtn, Dock.Right);

                    var pb = new PasswordBox
                    {
                        Height = 28, FontSize = 11.5,
                        Background = BrushOf(_p.SurfaceAlt),
                        Foreground = BrushOf(_p.Text),
                        BorderBrush = BrushOf(_p.Track),
                        BorderThickness = new Thickness(1),
                        Padding = new Thickness(6, 3, 6, 3),
                        ToolTip = hasKey ? "已通过 DPAPI 加密保存；输入新值点击保存即可替换" : (desc.Hint ?? "输入官方 API 密钥"),
                    };
                    saveKeyBtn.Click += (_, _) =>
                    {
                        if (_host.AiSecrets is null || string.IsNullOrWhiteSpace(pb.Password)) return;
                        _host.AiSecrets.Set(secKey, pb.Password);
                        pb.Clear();
                        clearKeyBtn.IsEnabled = true;
                        statusTb.Text = I18n.T("✓ 密钥已通过 DPAPI 加密保存（不写入 settings.json）");
                        statusTb.Foreground = BrushOf(_p.Down);
                        _host.ApplyAiQuotaConfig();
                    };
                    clearKeyBtn.Click += (_, _) =>
                    {
                        _host.AiSecrets?.Delete(secKey);
                        clearKeyBtn.IsEnabled = false;
                        statusTb.Text = I18n.T("已清除本机加密密钥");
                        statusTb.Foreground = BrushOf(_p.TextDim);
                        _host.ApplyAiQuotaConfig();
                    };
                    keyRow.Children.Add(clearKeyBtn);
                    keyRow.Children.Add(saveKeyBtn);
                    keyRow.Children.Add(pb);
                    sp.Children.Add(new TextBlock
                    {
                        Text = hasKey ? "API 密钥（● 已加密保存，重新输入可替换）" : "API 密钥（留空时自动尝试读取本机登录）",
                        FontSize = 10.5, Foreground = BrushOf(hasKey ? _p.Down : _p.TextDim), Margin = new Thickness(0, 0, 0, 2),
                    });
                    sp.Children.Add(keyRow);
                }

                if (desc.AuthKind == QuotaAuthKind.BrowserLogin && !string.IsNullOrEmpty(desc.OfficialDomain))
                {
                    string bKey = AiQuotaEngine.BrowserTokenSecretKey(col.QuotaSource);
                    bool loggedIn = _host.AiSecrets?.Has(bKey) == true;
                    var bRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 4) };
                    var btnBrowser = OutlineButton($"独立浏览器登录 {desc.OfficialDomain}", _p.Accent);
                    btnBrowser.Padding = new Thickness(8, 3, 8, 3);
                    btnBrowser.Click += (_, _) =>
                    {
                        string url = $"https://{desc.OfficialDomain}";
                        if (BrowserLoginHelper.LaunchIsolatedLogin(url, out string? isolatedProfile, out string err))
                        {
                            statusTb.Text = I18n.T(isolatedProfile is not null
                                ? $"已以独立临时配置打开 {url}（不影响日常浏览器）。登录后可将 Cookie/Token 粘贴到下方保存。"
                                : $"未检测到独立 Chromium 内核浏览器，已用系统默认浏览器打开 {url}。");
                            statusTb.Foreground = BrushOf(_p.Accent);
                        }
                        else
                        {
                            statusTb.Text = I18n.T($"打开浏览器失败：{err}");
                            statusTb.Foreground = BrushOf(_p.Warning);
                        }
                    };
                    bRow.Children.Add(btnBrowser);
                    if (loggedIn)
                    {
                        var btnLogout = OutlineButton("退出登录", _p.Up);
                        btnLogout.Padding = new Thickness(8, 3, 8, 3);
                        btnLogout.Margin = new Thickness(6, 0, 0, 0);
                        btnLogout.Click += (_, _) =>
                        {
                            _host.AiSecrets?.Delete(bKey);
                            statusTb.Text = I18n.T("已退出登录并删除本地加密凭据");
                            RebuildColumnsUi();
                            _host.ApplyAiQuotaConfig();
                        };
                        bRow.Children.Add(btnLogout);
                    }
                    sp.Children.Add(bRow);

                    var cookieRow = new DockPanel { Margin = new Thickness(0, 2, 0, 4) };
                    var btnSaveCookie = OutlineButton("加密保存凭据", _p.Accent);
                    btnSaveCookie.Padding = new Thickness(8, 2, 8, 2);
                    btnSaveCookie.Margin = new Thickness(6, 0, 0, 0);
                    DockPanel.SetDock(btnSaveCookie, Dock.Right);
                    var cookiePb = new PasswordBox
                    {
                        Height = 26, FontSize = 11,
                        Background = BrushOf(_p.SurfaceAlt), Foreground = BrushOf(_p.Text),
                        BorderBrush = BrushOf(_p.Track), BorderThickness = new Thickness(1),
                        Padding = new Thickness(6, 2, 6, 2),
                        ToolTip = $"仅发往 https://{desc.OfficialDomain}",
                    };
                    btnSaveCookie.Click += (_, _) =>
                    {
                        if (_host.AiSecrets is null || string.IsNullOrWhiteSpace(cookiePb.Password)) return;
                        _host.AiSecrets.Set(bKey, cookiePb.Password);
                        cookiePb.Clear();
                        statusTb.Text = I18n.T($"✓ 已加密保存，仅发往 https://{desc.OfficialDomain}");
                        statusTb.Foreground = BrushOf(_p.Down);
                        _host.ApplyAiQuotaConfig();
                    };
                    cookieRow.Children.Add(btnSaveCookie);
                    cookieRow.Children.Add(cookiePb);
                    sp.Children.Add(cookieRow);
                }

                if (col.QuotaSource is AiToolCatalog.Claude or AiToolCatalog.Codex)
                {
                    sp.Children.Add(ToggleRow("联网获取账户额度（关闭后仅统计本地会话 Token）", col.OnlineEnabled,
                        v => { col.OnlineEnabled = v; SaveColumns(); }, last: true));
                }

                if (col.QuotaSource == AiToolCatalog.Antigravity)
                {
                    bool agyFound = AiQuotaEngine.IsAgyInstalled();
                    string agyLbl = agyFound
                        ? "通过 agy CLI 读取配额（已检测到本机 agy，冷却 >= 5 分钟）"
                        : "允许通过 agy CLI 读取配额（需先安装 agy CLI，冷却 >= 5 分钟）";
                    sp.Children.Add(ToggleRow(agyLbl, col.OnlineEnabled && (col.CliProbeEnabled || agyFound),
                        v => { col.OnlineEnabled = v; col.CliProbeEnabled = v; SaveColumns(); }, last: true));
                }

                if (!string.IsNullOrEmpty(desc.Hint))
                    sp.Children.Add(new TextBlock { Text = desc.Hint, FontSize = 10, Foreground = BrushOf(_p.TextDim), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
                sp.Children.Add(statusTb);

                box.Child = sp;
                colsHost.Children.Add(box);
            }
            FluentChrome.LocalizeTree(colsHost);
        }

        var btnAutoDetect = OutlineButton("自动探测本机工具", _p.Accent);
        btnAutoDetect.Margin = new Thickness(0, 0, 8, 0);
        btnAutoDetect.Click += (_, _) =>
        {
            columns = AiQuotaEngine.DetectDefaultColumns();
            SaveColumns();
            RebuildColumnsUi();
        };

        var btnAddCol = OutlineButton("+ 添加一列", _p.Down);
        btnAddCol.Margin = new Thickness(0, 0, 8, 0);
        btnAddCol.Click += (_, _) =>
        {
            columns.Add(new QuotaColumnConfig { QuotaSource = AiToolCatalog.Claude, StatsApp = AiToolCatalog.Claude });
            SaveColumns();
            RebuildColumnsUi();
        };

        var btnRefreshNow = OutlineButton("立即刷新", _p.TextDim);
        btnRefreshNow.Click += (_, _) => { if (_host.AiQuota is not null) _ = _host.AiQuota.RefreshAsync(manual: true); };

        topActions.Children.Add(btnAutoDetect);
        topActions.Children.Add(btnAddCol);
        topActions.Children.Add(btnRefreshNow);
        colsCard.Add(topActions);
        colsCard.Add(colsHost);
        _refreshAiColumnsUi = RebuildColumnsUi;
        RebuildColumnsUi();
        panel.Children.Add(colsCard);

        // 3. 自定义模型单价覆盖（每百万 Token 美元）
        var priceCard = Card("自定义模型单价覆盖（每百万 Token / USD）");
        priceCard.Add(Hint("内置主流模型官方单价 + 每日静默同步 OpenRouter 公开目录；在此添加的单价具有最高优先级。"));
        var priceListHost = new StackPanel();
        var catalog = _host.AiQuota?.Pricing ?? new ModelPricingCatalog();
        if (!string.IsNullOrWhiteSpace(_settings.AiQuotaCustomPricesJson))
            catalog.LoadCustomPricesJson(_settings.AiQuotaCustomPricesJson);

        void RebuildPricesUi()
        {
            priceListHost.Children.Clear();
            foreach (var (m, pr) in catalog.GetCustomPricesSnapshot().OrderBy(kv => kv.Key))
            {
                string modelKey = m;
                var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                var rm = OutlineButton("移除", _p.Up);
                rm.Padding = new Thickness(6, 1, 6, 1);
                DockPanel.SetDock(rm, Dock.Right);
                rm.Click += (_, _) =>
                {
                    catalog.RemoveCustomPrice(modelKey);
                    _settings.AiQuotaCustomPricesJson = catalog.ExportCustomPricesJson();
                    _settings.RequestSave();
                    _host.ApplyAiQuotaConfig();
                    RebuildPricesUi();
                };
                row.Children.Add(rm);
                row.Children.Add(new TextBlock
                {
                    Text = $"{modelKey}  —  输入 ${pr.InputPerMillion:0.##} / 输出 ${pr.OutputPerMillion:0.##}",
                    FontSize = 11.5, Foreground = BrushOf(_p.Text), VerticalAlignment = VerticalAlignment.Center,
                });
                priceListHost.Children.Add(row);
            }
            FluentChrome.LocalizeTree(priceListHost);
        }

        var addPriceGrid = new Grid { Margin = new Thickness(0, 6, 0, 4) };
        addPriceGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        addPriceGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });
        addPriceGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });
        addPriceGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var modelTb = MakeDarkTextBox("", "模型名如 kimi-k3");
        var inTb = MakeDarkTextBox("", "输入$");
        inTb.Margin = new Thickness(6, 0, 0, 0);
        var outTb = MakeDarkTextBox("", "输出$");
        outTb.Margin = new Thickness(6, 0, 6, 0);
        var addPriceBtn = OutlineButton("添加", _p.Accent);
        addPriceBtn.Padding = new Thickness(10, 3, 10, 3);
        addPriceBtn.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(modelTb.Text)) return;
            if (!double.TryParse(inTb.Text.Trim(), out double inp) || inp < 0) return;
            if (!double.TryParse(outTb.Text.Trim(), out double outp) || outp < 0) return;
            catalog.SetCustomPrice(modelTb.Text.Trim(), new ModelPrice(inp, outp));
            _settings.AiQuotaCustomPricesJson = catalog.ExportCustomPricesJson();
            _settings.RequestSave();
            _host.ApplyAiQuotaConfig();
            modelTb.Clear(); inTb.Clear(); outTb.Clear();
            RebuildPricesUi();
        };
        addPriceGrid.Children.Add(modelTb);
        Grid.SetColumn(inTb, 1); addPriceGrid.Children.Add(inTb);
        Grid.SetColumn(outTb, 2); addPriceGrid.Children.Add(outTb);
        Grid.SetColumn(addPriceBtn, 3); addPriceGrid.Children.Add(addPriceBtn);

        priceCard.Add(addPriceGrid);
        priceCard.Add(priceListHost);
        RebuildPricesUi();
        panel.Children.Add(priceCard);

        return panel;
    }
}
