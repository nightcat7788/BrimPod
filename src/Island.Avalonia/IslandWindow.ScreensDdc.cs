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
    private void InitScreensCanvasEvents()
    {
        _canvas.SliderDragged += OnSliderDragged;
        _canvas.FollowToggled += OnFollowToggled;
        _canvas.PresetAction += OnPresetAction;
        _canvas.RetryRequested += OnRetryRequested;
        _canvas.MuteToggled += OnMuteToggled;
        _canvas.SettingsRowClicked += _ => UpdateExpandHeight();   // 展开/收起"设置与预设"后面板高度要跟着变
        _canvas.BuiltinToggleClicked += OnBuiltinToggle;
        // ProcessSortButton 左/右半区点击已在 HandleMonitorPress 直接设置 ProcessListByMemory 并标脏
        // 颜色设置：RGB 增益拖动 —— 走与亮度相同的「目标合并 + 串行写入」通道。
        // 不能直接 Task.Run 立即写：DDC/CI over I2C 是单总线，读操作会打断写操作
        // （实测：屏幕页 3 秒轮询时写入被显示器拒绝，返回上一次残留值）。
        // 合并 + 冷却保证同一时刻只有一个写事务在飞，轮询也会因"有待写目标"而暂停。
        _canvas.RgbDragged += (id, vcp, pct) =>
        {
            var scr = _canvas.Screens.FirstOrDefault(s => s.Id == id);
            if (scr is null) return;
            // 乐观更新（拖动要跟手）
            _canvas.Screens = _canvas.Screens.Select(s => s.Id == id ? s with
            {
                Red = vcp == DisplayControl.VcpRed ? pct : s.Red,
                Green = vcp == DisplayControl.VcpGreen ? pct : s.Green,
                Blue = vcp == DisplayControl.VcpBlue ? pct : s.Blue,
            } : s).ToList();
            _canvas.MarkDirty();
            QueueLiveTarget(id, vcp, pct, builtin: false);
        };
        RebuildColorTempOptions();



        // 「自动色温」：开 = 让显示器用自己校准的标准白点（预设回「用户」+ RGB 归 100/100/100）；
        // 关 = 下面的 RGB / 色温档由用户手动调。
        _canvas.AutoColorToggled += (id, on) =>
        {
            var scr = _canvas.Screens.FirstOrDefault(s => s.Id == id);
            if (scr is null) return;
            string u = scr.Uuid; uint sid = id;
            _canvas.ScreenAutoColorState[sid] = on;
            _canvas.MarkDirty();
            RunBg(() =>
            {
                bool ok = true;
                if (on)
                {
                    // 显示器标准白点：色温预设回「用户」，RGB 增益全部回 100
                    ok &= DisplayControl.SetPercentEx(u, sid, DisplayControl.VcpColorTempPreset, DisplayControl.ColorTempUserPreset).Ok;
                    foreach (var vcp in new[] { DisplayControl.VcpRed, DisplayControl.VcpGreen, DisplayControl.VcpBlue })
                        ok &= DisplayControl.SetPercentEx(u, sid, vcp, 100).Ok;
                }
                Dispatcher.UIThread.Post(() =>
                {
                    if (ok)
                    {
                        _canvas.Screens = _canvas.Screens.Select(s => s.Id == sid ? s with
                        {
                            Red = on ? 100 : s.Red,
                            Green = on ? 100 : s.Green,
                            Blue = on ? 100 : s.Blue,
                            ColorTempPreset = on ? DisplayControl.ColorTempUserPreset : s.ColorTempPreset,
                            Message = on ? "已切回显示器标准白点（自动色温）" : s.Message,
                        } : s).ToList();
                        UpdateSetting(st => st.AutoColorByScreen = WriteAutoColor(st.AutoColorByScreen, u, on));
                    }
                    else
                    {
                        _canvas.ScreenAutoColorState[sid] = !on;   // 失败就回滚开关
                        UpdateSetting(st => st.AutoColorByScreen = WriteAutoColor(st.AutoColorByScreen, u, !on));
                        _canvas.Screens = _canvas.Screens.Select(s => s.Id == sid ? s with
                        { Message = "切回标准白点失败，请检查显示器的 DDC/CI 设置" } : s).ToList();
                    }
                    _canvas.MarkDirty();
                });
            });
        };

        // 选择显示器的色温档位（VCP 20）
        _canvas.ColorTempPresetSelected += (id, preset) =>
        {
            var scr = _canvas.Screens.FirstOrDefault(s => s.Id == id);
            if (scr is null) return;
            string u = scr.Uuid; uint sid = id;
            RunBg(() =>
            {
                var res = DisplayControl.SetPercentEx(u, sid, DisplayControl.VcpColorTempPreset, preset);
                Dispatcher.UIThread.Post(() =>
                {
                    if (res.Ok)
                    {
                        _canvas.Screens = _canvas.Screens.Select(s => s.Id == sid ? s with
                        {
                            ColorTempPreset = preset,
                            Message = preset == DisplayControl.ColorTempUserPreset
                                ? "已切到「用户」色温（可用下方 RGB 手动微调）"
                                : $"已切到显示器的色温档位（预设 {preset}）",
                        } : s).ToList();
                        // 非「用户」档时，显示器接管白点 → 自动色温关（同步落盘）
                        if (preset != DisplayControl.ColorTempUserPreset)
                        {
                            _canvas.ScreenAutoColorState[sid] = false;
                            UpdateSetting(st => st.AutoColorByScreen = WriteAutoColor(st.AutoColorByScreen, u, false));
                        }
                    }
                    else
                    {
                        _canvas.Screens = _canvas.Screens.Select(s => s.Id == sid ? s with
                        { Message = $"该显示器不支持色温档位 {preset}" } : s).ToList();
                    }
                    _canvas.MarkDirty();
                });
            });
        };

        _canvas.ColorResetClicked += id =>
        {
            var scr = _canvas.Screens.FirstOrDefault(s => s.Id == id);
            if (scr is null) return;
            // 走统一写入通道（与拖动同一条路径）：三个通道各排一个目标，串行写，
            // 避免和屏幕页 DDC 轮询抢总线。
            _canvas.Screens = _canvas.Screens.Select(s => s.Id == id ? s with
            {
                Red = 100, Green = 100, Blue = 100,
                Message = "正在重置颜色…",
            } : s).ToList();
            _canvas.MarkDirty();
            foreach (var vcp in new[] { DisplayControl.VcpRed, DisplayControl.VcpGreen, DisplayControl.VcpBlue })
                QueueLiveTarget(id, vcp, 100, builtin: false);
        };
        _canvas.RangeSelected += (id, lo, hi) =>
        {
            var scr = _canvas.Screens.FirstOrDefault(s => s.Id == id);
            if (scr is null) return;
            string u = scr.Uuid;
            RunBg(() =>
            {
                if (LunarSettings.SetRange(u, lo, hi)) DisplayControl.SetBrightnessRange(u, lo, hi);
                var updated = LunarSettings.Read();
                Dispatcher.UIThread.Post(() =>
                {
                    _canvas.ScreenSettings = updated;
                    SyncSettingsToKernel(_canvas.ScreenSettings);
                    _canvas.MarkDirty();
                });
            });
        };
        _canvas.BuiltinKeepClicked += () => { DisplayControl.KeepBuiltinOff(); _canvas.MarkDirty(); };

        // 内建屏关闭后：每秒刷新倒计时（守护进程 15s 超时前需点"保持关闭"）
        _builtinCountdownTimer.Tick += (_, _) =>
        {
            if (!DisplayControl.IsBuiltinOff)
            {
                // 守护进程已退出（15s 超时自动恢复 / 崩溃）→ 同步 UI 并停表
                if (_canvas.BuiltinOff) { _canvas.BuiltinOff = false; _canvas.BuiltinOffCountdown = null; _canvas.MarkDirty(); }
                _builtinCountdownTimer.Stop();
                return;
            }
            _canvas.BuiltinOff = true;
            _canvas.BuiltinOffCountdown = DisplayControl.BuiltinOffCountdown;
            _canvas.MarkDirty();
        };
        // 不自动启动：内建屏关闭后才 Start（见 OnBuiltinToggle）

        // 自动跟随引擎（移植月光）：每 2 秒读内建屏亮度，外接屏分步逼近。
        // 用户正在拖或还有待写目标的屏，本轮跳过（手动优先，对齐参考版 pollAutomaticBrightness 的 liveTargets 判断）。
        _autoFollow = new AutoFollowEngine
        {
            IsBusy = uuid =>
            {
                var scr = _canvas.Screens.FirstOrDefault(s => s.Uuid == uuid);
                if (scr is null) return false;
                return (_canvas.DraggingVcp != 0 && _canvas.DraggingScreen == scr.Id)
                    || HasLiveTarget(scr.Id, DisplayControl.VcpBrightness);
            },
        };

        // 屏幕页数据：3 秒刷新（只在展开且在屏幕页时读，DDC 读取较慢）
        _screensTimer.Tick += (_, _) => RefreshScreens();
        // 启停由 UpdateDemand 统一管（只在屏幕页可见时读 DDC）

    }

    /// <summary>
    /// 按需采样（借鉴 BrimDeck ExpandedDemand + NotchBar 的 CombineLatest 采集开关）：
    /// UI 当前画什么才读什么、什么不可见就完全不采集。
    ///
    /// - 收起态胶囊：CPU/内存/网速/磁盘/温度/电量（Collapsed 集）
    /// - 展开到监控页：+ 进程榜 / GPU / CPU 频率
    /// - 剪贴板页：只监听剪贴板，不读系统监控的进程/GPU
    /// - 屏幕页：只读 DDC，不跑自动跟随引擎（它每 2 秒读一次设置 + 起 DDC 子进程）
    /// - 天气轮询：只在时钟视图时跑
    /// </summary>
    /// <summary>
    /// 重建每屏的色温档位列表。显示器厂商的预设索引不统一（实测 DELL U3225QE 有效的是
    /// 1/4/5/6/8/9/11/12，2/3/7/10 会被拒绝；12 = 用户自定义），所以给一组候选；
    /// 写失败会如实提示「该显示器不支持此档」，不会假装成功。
    /// </summary>
    private void RebuildColorTempOptions()
    {
        _canvas.ScreenColorTempValues.Clear();
        foreach (var sc in _canvas.Screens)
        {
            if (sc.Builtin || sc.ColorTempPreset is null) continue;
            int cur = sc.ColorTempPreset.Value;
            var list = new List<int> { 1, 4, 5, 6, 8, 9, 11, 12 };
            if (!list.Contains(cur)) list.Insert(0, cur);   // 读到的是别的索引时也显示出来
            _canvas.ScreenColorTempValues[sc.Id] = list.ToArray();
        }
    }
    // ---------- 每屏「自动色温」开关持久化（按 UUID，屏幕 Id 重启后会变） ----------
    /// <summary>某屏自动色温是否开（从 settings 的 "UUID:1,UUID:0" 串里读）。</summary>
    private static bool ReadAutoColor(string spec, string uuid)
    {
        foreach (var part in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int cut = part.LastIndexOf(':');
            if (cut > 0 && part[..cut] == uuid) return part[(cut + 1)..] == "1";
        }
        return false;
    }

    /// <summary>把某屏自动色温开关写进 settings（保留其它屏）。</summary>
    private static string WriteAutoColor(string spec, string uuid, bool on)
    {
        var pairs = spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(p => !p.StartsWith(uuid + ":", StringComparison.Ordinal)).ToList();
        pairs.Add($"{uuid}:{(on ? 1 : 0)}");
        return string.Join(",", pairs);
    }

    /// <summary>刷新屏幕后，按 UUID 把已保存的自动色温开关状态填回画布（屏幕 Id 已变也能对上）。</summary>
    private void RestoreAutoColorState()
    {
        try
        {
            var spec = _settings.AutoColorByScreen;
            _canvas.ScreenAutoColorState.Clear();
            foreach (var s in _canvas.Screens)
                _canvas.ScreenAutoColorState[s.Id] = ReadAutoColor(spec, s.Uuid);
        }
        catch (Exception ex) { Console.Error.WriteLine($"[settings] aut color restore: {ex.Message}"); }
    }
    // ---------- 屏幕控制页（完整移植 LunarCN） ----------
    /// <summary>只在展开且停在屏幕页时读 DDC（每次读要起子进程，较慢）。</summary>
    private bool _refreshingScreens;

    /// <summary>
    /// 把 plist 里的每屏设置同步进控制内核。**亮度范围只有同步进来才真正约束写入**——
    /// 旧实现只把范围写进 plist，滑块/菜单/自动跟随的写入完全无视它，三档范围是摆设
    /// （对齐参考版：LiveBrightnessRequest / AutomaticBrightnessPolicy 都按 range 钳制目标）。
    /// 每次读完 LunarSettings 都调一次：启动、改档位、恢复预设后都会生效。
    /// </summary>
    private static void SyncSettingsToKernel(IReadOnlyList<LunarSettings.ScreenSetting> settings)
    {
        foreach (var st in settings)
            DisplayControl.SetBrightnessRange(st.Uuid, st.Min, st.Max);
    }

    /// <summary>
    /// 刷新屏幕列表：两阶段加载。
    /// 第一阶段只枚举（58ms）→ 卡片立刻出现；
    /// 第二阶段补 DDC 读数（~2 秒）→ 滑块值随后填上。
    /// 之前是一次性读全部（DDC 串行 4 个 VCP，实测 7 秒），用户切到屏幕页是干等的。
    /// </summary>
    private async void RefreshScreens()
    {
        if (!_expanded || _canvas.Page != "screens") return;
        // 拖动中 / 还有待写目标时不刷新：3 秒轮询的设备读数会把用户刚拖到的位置拽回去
        if (_canvas.DraggingVcp != 0) return;
        lock (_liveTargetsGate)
            if (_liveTargets.Values.Any(m => m.Values.Any(t => !t.Done))) return;
        // 重入保护：切页 + 展开会连着触发两次 RefreshScreens，
        // 两次都去跑 DDC 读取还互相抢锁（实测列表迟迟不出现）。只让一个在跑。
        if (_refreshingScreens) return;
        _refreshingScreens = true;
        try
        {
            // 第一阶段：瞬时列出屏幕（不读 DDC）——卡片立刻出现，高度也按它重算。
            // **只在还没有列表时更新 UI**：_screensTimer 每 3 秒调一次 RefreshScreens，
            // 若每次都覆盖成"未加载版"（值=0），就会和第二阶段（2 秒后才补上真值）打架——
            // 结果滑块永远停在 0%（2026-11-24 真实运行验证才发现，离屏渲染看不出来）。
            var names = await System.Threading.Tasks.Task.Run(() => DisplayControl.ListNames());
            if (names.Count > 0 && _canvas.Screens.Count == 0)
            { _canvas.Screens = names; _canvas.MarkDirty(); UpdateExpandHeight(); }

            // 第二阶段：后台补 DDC 读数（先将已有 RGB / 色温读数带入，防单次总线忙导致颜色区闪烁消失）
            var prevById = _canvas.Screens.ToDictionary(s => s.Id);
            var seed = names.Select(n => prevById.TryGetValue(n.Id, out var old)
                ? n with { Red = old.Red, Green = old.Green, Blue = old.Blue, ColorTempPreset = old.ColorTempPreset }
                : n).ToList();
            var withValues = await System.Threading.Tasks.Task.Run(() => DisplayControl.ReadValues(seed));
            // 已有卡片的"状态消息"（如"亮度已实时调整并读取确认"）保留，不被例行轮询抹掉
            _canvas.Screens = withValues.Select(s => prevById.TryGetValue(s.Id, out var old) && old.Message.Length > 0 ? s with { Message = old.Message } : s).ToList();
            RebuildColorTempOptions();
            // 恢复每屏「自动色温」开关（显示器自己不存这个逻辑状态，按 UUID 从 settings 读回）
            RestoreAutoColorState();
            _canvas.ScreenSettings = await System.Threading.Tasks.Task.Run(() => LunarSettings.Read());
            SyncSettingsToKernel(_canvas.ScreenSettings);
            _canvas.BuiltinOff = DisplayControl.IsBuiltinOff;
            _canvas.BuiltinOffCountdown = DisplayControl.BuiltinOffCountdown;
            _canvas.AutoFollowStatus = _autoFollow?.Status ?? "";
            _canvas.MarkDirty();
        }
        // async void 里未捕获的异常会直接拉崩整个进程 —— 这里是 3 秒一次的轮询，
        // 读 DDC / 读 plist 偶发失败很正常，绝不能让它带走灵动岛。
        catch (Exception ex) { Console.Error.WriteLine($"[screens] refresh: {ex.GetType().Name}: {ex.Message}"); }
        finally { _refreshingScreens = false; }
    }

    // ---- 滑块写入：节流 + 尾沿保证（审查 M-2：中间值可丢，最后一个值必须落地）----
    private DispatcherTimer? _flushTimer;

    // ---------- 实时亮度/对比度/音量：目标合并 + 串行写入 + 回读刷新 ----------
    // 对齐参考版 LiveBrightnessBuffer / scheduleLiveBrightness / writeNextLiveBrightness：
    //   * 每屏每项只保留**最新**一个待写目标（旧实现每次拖动都排一个写入，拖快了排队堆积）；
    //   * 上一次写**完成**后才排下一次（内建屏 ≥50ms、外接屏 ≥150ms），不靠固定节流猜；
    //   * 写完用**设备回读值**更新 UI（旧实现乐观显示目标值，设备没跟上时界面在说谎）；
    //   * 写入未确认 → 该项暂停并丢弃其待写目标，面板出"允许重试"。
    private sealed class PendingTarget
    {
        public int Vcp, Percent; public bool Builtin; public long Seq; public bool InFlight, Done;
    }
    private readonly object _liveTargetsGate = new();
    private readonly Dictionary<uint, Dictionary<int, PendingTarget>> _liveTargets = new();
    private long _lastWriteDoneMs;

    /// <summary>某屏某项是否有待写/在写的目标（面板/自动跟随后台线程共用，加锁保线程安全）。</summary>
    private bool HasLiveTarget(uint id, int vcp)
    {
        lock (_liveTargetsGate)
            return _liveTargets.TryGetValue(id, out var m) && m.TryGetValue(vcp, out var t) && (t.InFlight || !t.Done);
    }

    /// <summary>把一次写入请求合并到该屏该项的待写目标（每项只保留最新），并排一次写入。</summary>
    private void QueueLiveTarget(uint id, int vcp, int pct, bool builtin)
    {
        lock (_liveTargetsGate)
        {
            if (!_liveTargets.TryGetValue(id, out var map)) _liveTargets[id] = map = new Dictionary<int, PendingTarget>();
            if (!map.TryGetValue(vcp, out var t)) map[vcp] = t = new PendingTarget { Vcp = vcp };
            t.Percent = pct; t.Builtin = builtin; t.Seq++; t.Done = false;
        }
        ScheduleLiveWrite();
    }

    /// <summary>滑块拖动：合并到该屏该项的最新目标，然后尝试排一次写入。</summary>
    private void OnSliderDragged(uint id, int vcp, int pct)
    {
        var screen = _canvas.Screens.FirstOrDefault(s => s.Id == id);
        if (screen is null) return;
        // 该项写入已被暂停（未确认）→ 不接受拖动，面板上有"允许重试"
        if (DisplayControl.IsWritePaused(screen.Uuid, vcp)) return;

        // 手动拖亮度 → 关闭该屏自动跟随（对齐参考版：手动接管）。
        // SetFollow 要起 plutil 子进程，后台跑。
        if (vcp == DisplayControl.VcpBrightness && _canvas.ScreenSettings.FirstOrDefault(k => k.Uuid == screen.Uuid) is { FollowBuiltin: true })
        {
            _canvas.ScreenSettings = _canvas.ScreenSettings.Select(k => k.Uuid == screen.Uuid ? k with { FollowBuiltin = false } : k).ToList();
            string u = screen.Uuid;
            System.Threading.Tasks.Task.Run(() => LunarSettings.SetFollow(u, false));
        }

        // 目标按该屏亮度范围钳制（与内核一致，滑块拖到范围外时界面立刻显示真实会写入的值）
        if (vcp == DisplayControl.VcpBrightness)
        {
            var (min, max) = DisplayControl.GetBrightnessRange(screen.Uuid);
            pct = (int)Math.Clamp(pct, min, max);
        }

        lock (_liveTargetsGate)
        {
            if (!_liveTargets.TryGetValue(id, out var map)) _liveTargets[id] = map = new Dictionary<int, PendingTarget>();
            if (!map.TryGetValue(vcp, out var t)) map[vcp] = t = new PendingTarget { Vcp = vcp };
            t.Percent = pct; t.Builtin = screen.Builtin; t.Seq++; t.Done = false;
        }

        _canvas.Screens = _canvas.Screens.Select(s => s.Id == id ? s with
        {
            Brightness = vcp == DisplayControl.VcpBrightness ? pct : s.Brightness,
            Contrast = vcp == DisplayControl.VcpContrast ? pct : s.Contrast,
            Volume = vcp == DisplayControl.VcpVolume ? pct : s.Volume,
        } : s).ToList();
        _canvas.MarkDirty();
        ScheduleLiveWrite();
    }

    /// <summary>如果该屏该项没有在写的任务，且距上次写完已过冷却 → 排一次写入。</summary>
    private void ScheduleLiveWrite()
    {
        uint dispatchId = 0; int dispatchVcp = 0, dispatchPct = 0; bool dispatchBuiltin = false; long dispatchSeq = 0;
        long waitMs = 0;
        lock (_liveTargetsGate)
        {
            foreach (var (id, map) in _liveTargets)
            foreach (var t in map.Values)
            {
                if (t.InFlight || t.Done) continue;
                int cooldown = t.Builtin ? 50 : 150;
                long since = _lastWriteDoneMs == 0 ? cooldown : Environment.TickCount64 - _lastWriteDoneMs;
                if (since < cooldown)
                {
                    waitMs = Math.Max(10, cooldown - since);
                    break;
                }
                t.InFlight = true;
                dispatchId = id; dispatchVcp = t.Vcp; dispatchPct = t.Percent; dispatchBuiltin = t.Builtin; dispatchSeq = t.Seq;
                break;
            }
        }
        if (waitMs > 0)
        {
            _flushTimer?.Stop();
            _flushTimer ??= new DispatcherTimer(DispatcherPriority.Normal);
            _flushTimer.Interval = TimeSpan.FromMilliseconds(waitMs);
            _flushTimer.Tick -= OnFlushTick; _flushTimer.Tick += OnFlushTick;
            _flushTimer.Start();
            return;
        }
        if (dispatchId == 0) return;
        var scr = _canvas.Screens.FirstOrDefault(s => s.Id == dispatchId);
        if (scr is null)
        {
            lock (_liveTargetsGate)
            {
                if (_liveTargets.TryGetValue(dispatchId, out var map) && map.TryGetValue(dispatchVcp, out var t))
                { t.InFlight = false; t.Done = true; }
            }
            return;
        }
        string uuid = scr.Uuid;
        RunBg(() =>
        {
            var res = DisplayControl.SetPercentEx(uuid, dispatchId, dispatchVcp, dispatchPct, dispatchBuiltin);
            Dispatcher.UIThread.Post(() => CompleteLiveWrite(dispatchId, dispatchVcp, dispatchSeq, res));
        });
    }

    /// <summary>一次写入完成：回读值刷新 UI；若期间有更新的目标则继续排。</summary>
    private void CompleteLiveWrite(uint id, int vcp, long seq, DisplayControl.DdcResult res)
    {
        _lastWriteDoneMs = Environment.TickCount64;
        lock (_liveTargetsGate)
        {
            if (_liveTargets.TryGetValue(id, out var map) && map.TryGetValue(vcp, out var t))
            {
                t.InFlight = false;
                // 写的时候用户又拖了（Seq 变了）→ 这个结果已过时，保留最新目标继续写
                bool stale = t.Seq != seq;
                t.Done = !stale;
                if (res.Status == DisplayControl.DdcStatus.WriteUnconfirmed || res.Status == DisplayControl.DdcStatus.Unsupported)
                {
                    // 未确认/不支持：丢弃该屏该项的待写目标（对齐参考版 liveBuffer.remove）
                    t.Done = true;
                }
            }
        }

        int? readBack = res.Level?.PercentRounded;
        string msg = res.Status switch
        {
            DisplayControl.DdcStatus.Ok => vcp == DisplayControl.VcpBrightness ? "亮度已实时调整并读取确认" : "已应用并读取确认",
            DisplayControl.DdcStatus.WriteUnconfirmed => "写入已暂停：显示器未确认目标值",
            DisplayControl.DdcStatus.Unsupported => "显示器不支持此项",
            DisplayControl.DdcStatus.Paused => "此项写入已暂停",
            _ => "写入失败：" + (res.Message ?? "请检查连接后重试"),
        };
        _canvas.Screens = _canvas.Screens.Select(s => s.Id == id ? s with
        {
            Brightness = vcp == DisplayControl.VcpBrightness && readBack is { } rb && res.Ok ? rb : s.Brightness,
            Contrast = vcp == DisplayControl.VcpContrast && readBack is { } rc && res.Ok ? rc : s.Contrast,
            Volume = vcp == DisplayControl.VcpVolume && readBack is { } rv && res.Ok ? rv : s.Volume,
            // RGB 回读值也要写回 UI（拖完可能没真正生效，回读才是真值）
            Red = vcp == DisplayControl.VcpRed && readBack is { } rr && res.Ok ? rr : s.Red,
            Green = vcp == DisplayControl.VcpGreen && readBack is { } gr && res.Ok ? gr : s.Green,
            Blue = vcp == DisplayControl.VcpBlue && readBack is { } br && res.Ok ? br : s.Blue,
            Message = msg,
        } : s).ToList();
        _canvas.MarkDirty();
        UpdateExpandHeight();
        ScheduleLiveWrite();   // 有更新的目标就接着写
    }

    private void OnFlushTick(object? s, EventArgs e) { _flushTimer?.Stop(); ScheduleLiveWrite(); }

    /// <summary>取消所有待写目标（切页/收起/关闭内建屏时调；已发出的那一次写入可能完成）。</summary>
    private void CancelLiveWrites()
    {
        lock (_liveTargetsGate)
            foreach (var map in _liveTargets.Values) foreach (var t in map.Values) t.Done = true;
    }

    private async void OnFollowToggled(uint id)
    {
        // async void：未捕获异常会拉崩进程。落盘失败时把 UI 翻回去，别让开关状态和磁盘对不上。
        var screen = _canvas.Screens.FirstOrDefault(s => s.Id == id);
        if (screen is null) return;
        var st = _canvas.ScreenSettings.FirstOrDefault(k => k.Uuid == screen.Uuid);
        bool next = !(st?.FollowBuiltin ?? false);
        // 乐观更新：先翻转 UI，再后台落盘
        _canvas.ScreenSettings = _canvas.ScreenSettings.Select(k => k.Uuid == screen.Uuid ? k with { FollowBuiltin = next } : k).ToList();
        _canvas.MarkDirty();
        string uuid = screen.Uuid;
        try
        {
            await System.Threading.Tasks.Task.Run(() => LunarSettings.SetFollow(uuid, next));
            _canvas.ScreenSettings = await System.Threading.Tasks.Task.Run(() => LunarSettings.Read());
            SyncSettingsToKernel(_canvas.ScreenSettings);
            UpdateDemand();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[screens] follow toggle: {ex.GetType().Name}: {ex.Message}");
            // 回滚乐观更新：磁盘上没改成，界面也不能显示成改了
            _canvas.ScreenSettings = _canvas.ScreenSettings.Select(k => k.Uuid == uuid ? k with { FollowBuiltin = !next } : k).ToList();
            _canvas.AutoFollowStatus = "自动跟随设置失败，请重试";
            _canvas.MarkDirty();
        }
    }

    /// <summary>允许重试写入（对齐参考版 allowRetry）：清该屏所有项的暂停，并重读设备值。</summary>
    private void OnRetryRequested(uint id)
    {
        var screen = _canvas.Screens.FirstOrDefault(s => s.Id == id);
        if (screen is null) return;
        DisplayControl.AllowRetry(screen.Uuid);
        _canvas.Screens = _canvas.Screens.Select(s => s.Id == id ? s with { Message = "已允许再次尝试写入，请调整目标值。" } : s).ToList();
        _canvas.MarkDirty();
        UpdateExpandHeight();
        _autoFollow?.PollNow();
    }

    /// <summary>静音开关。</summary>
    private void OnMuteToggled(uint id, bool muted)
    {
        var screen = _canvas.Screens.FirstOrDefault(s => s.Id == id);
        if (screen is null) return;
        // 乐观翻转，后台写；失败回读纠正
        _canvas.Screens = _canvas.Screens.Select(s => s.Id == id ? s with { Mute = muted ? 1 : 2 } : s).ToList();
        _canvas.MarkDirty();
        string uuid = screen.Uuid; uint sid = id;
        RunBg(() =>
        {
            var res = DisplayControl.SetPercentEx(uuid, sid, DisplayControl.VcpMute, muted ? 1 : 2);
            var back = DisplayControl.ReadMuteState(uuid, sid);
            Dispatcher.UIThread.Post(() =>
            {
                _canvas.Screens = _canvas.Screens.Select(s => s.Id == sid ? s with
                {
                    Mute = back.Ok ? back.Level!.Value.Current : s.Mute,
                    Message = res.Ok ? "静音已应用并读取确认" : (res.Status == DisplayControl.DdcStatus.WriteUnconfirmed ? "静音写入未确认" : "静音写入失败"),
                } : s).ToList();
                _canvas.MarkDirty();
            });
        });
    }

    /// <summary>
    /// 保存 / 恢复预设。async void 的异常会拉崩进程 —— 读 plist、写 DDC 偶发失败很常见，
    /// 所以方法体挪到 <see cref="OnPresetActionCore"/>，这里只负责兜住异常并告诉用户。
    /// </summary>
    private async void OnPresetAction(uint id, bool save)
    {
        try { await OnPresetActionCore(id, save); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[screens] preset: {ex.GetType().Name}: {ex.Message}");
            _canvas.AutoFollowStatus = save ? "预设保存失败，请重试" : "预设恢复失败，请重试";
            _canvas.MarkDirty();
        }
    }

    private async System.Threading.Tasks.Task OnPresetActionCore(uint id, bool save)
    {
        var screen = _canvas.Screens.FirstOrDefault(s => s.Id == id);
        if (screen is null) return;
        if (save)
        {
            // 对齐参考版：保存的是设备确认值；有任何待写目标时不保存
            bool hasPending;
            lock (_liveTargetsGate)
                hasPending = _liveTargets.TryGetValue(id, out var m) && m.Values.Any(t => !t.Done);
            if (hasPending)
            {
                _canvas.Screens = _canvas.Screens.Select(s => s.Id == id ? s with { Message = "亮度调节完成后才能保存预设。" } : s).ToList();
                _canvas.MarkDirty();
                return;
            }
            string su = screen.Uuid; int sb = screen.Brightness, sc = screen.Contrast, sv = screen.Volume;
            bool ok = await System.Threading.Tasks.Task.Run(() => LunarSettings.SavePreset(su, sb, sc, sv));
            _canvas.Screens = _canvas.Screens.Select(s => s.Id == id ? s with { Message = ok ? "当前设备值已保存为此显示器的预设。" : "预设保存失败。" } : s).ToList();
        }
        else
        {
            // 恢复预设：只写"与当前不同且未被暂停"的项（对齐参考版 restorePreset.changed）
            var st = _canvas.ScreenSettings.FirstOrDefault(k => k.Uuid == screen.Uuid);
            string uuid = screen.Uuid;
            bool wasFollowing = st?.FollowBuiltin == true;
            if (wasFollowing)
            {
                _canvas.ScreenSettings = _canvas.ScreenSettings.Select(k => k.Uuid == uuid ? k with { FollowBuiltin = false } : k).ToList();
                _ = System.Threading.Tasks.Task.Run(() => LunarSettings.SetFollow(uuid, false));   // 应用预设关闭跟随
            }
            RunBg(() =>
            {
                var paused = DisplayControl.PausedControls(uuid);
                int failed = 0, total = 0, skipped = 0;
                string msg;
                if (st?.Brightness is { } b && !paused.Contains(DisplayControl.VcpBrightness)) { total++; if (!DisplayControl.SetPercent(uuid, id, DisplayControl.VcpBrightness, (int)b)) failed++; }
                else if (st?.Brightness is not null) skipped++;
                if (st?.Contrast is { } c && !paused.Contains(DisplayControl.VcpContrast)) { total++; if (!DisplayControl.SetPercent(uuid, id, DisplayControl.VcpContrast, (int)c)) failed++; }
                else if (st?.Contrast is not null) skipped++;
                if (st?.Volume is { } v && !paused.Contains(DisplayControl.VcpVolume)) { total++; if (!DisplayControl.SetPercent(uuid, id, DisplayControl.VcpVolume, (int)v)) failed++; }
                else if (st?.Volume is not null) skipped++;
                msg = total == 0 ? "预设的可用项目与当前设置一致；不可用或暂停的项目已跳过。"
                    : failed == 0 ? "预设已恢复并读取确认"
                    : $"{failed}/{total} 项写入未确认（{skipped} 项已跳过）";
                Dispatcher.UIThread.Post(() => { _canvas.AutoFollowStatus = msg; _canvas.MarkDirty(); RefreshScreens(); });
            });
        }
        _canvas.ScreenSettings = await System.Threading.Tasks.Task.Run(() => LunarSettings.Read());
        SyncSettingsToKernel(_canvas.ScreenSettings);
        _canvas.MarkDirty();
    }

    // ---------- 内建屏关闭选择持久化 ----------
    /// <summary>
    /// 关闭内建屏并记住选择（下次启动有外接屏时自动关）。返回错误信息，null=成功。
    /// 阻塞操作，调用方须在后台线程。
    /// </summary>
    private string? CloseBuiltinAndRemember(uint id, string uuid, bool hasExternal)
    {
        string? err = DisplayControl.TurnOffBuiltin(id, uuid, hasExternal);
        if (err is null)
            SaveSettingImmediate(s => s.AutoCloseBuiltin = true);
        return err;
    }

    private void RestoreBuiltinAndForget()
    {
        DisplayControl.RestoreBuiltin();
        SaveSettingImmediate(s => s.AutoCloseBuiltin = false);
    }

    private void SaveSettingImmediate(Action<Island.App.Services.Settings> mutate)
    {
        try
        {
            mutate(_settings);
            _settings.Save();
        }
        catch (Exception ex) { Console.Error.WriteLine($"[settings] builtin save: {ex.Message}"); }
    }

    private void TryAutoCloseBuiltin()
    {
        try
        {
            if (!_settings.AutoCloseBuiltin) return;
            if (DisplayControl.IsBuiltinOff) return;   // 已经在关闭态（守护进程还活着）
            var (b, ext) = DisplayControl.FindBuiltinFast();
            if (b.id == 0 || !ext)
            {
                Console.Error.WriteLine("[display] 启动自动关内建屏跳过：未检测到外接屏（避免黑屏）");
                return;
            }
            string? err = CloseBuiltinAndRemember(b.id, b.uuid, ext);
            if (err is null)
            {
                // 自动关成功 → 自动「保持关闭」：否则守护进程 15 秒后自动恢复，
                // 用户还是看到内建屏回来 = 等于没记住（用户反馈的核心痛点）。
                DisplayControl.KeepBuiltinOff();
                Console.Error.WriteLine("[display] 启动自动关闭内建屏成功并保持（记住的上次选择）");
            }
            else Console.Error.WriteLine($"[display] 启动自动关内建屏失败：{err}");
            Dispatcher.UIThread.Post(() =>
            {
                _canvas.BuiltinOff = DisplayControl.IsBuiltinOff;
                _canvas.BuiltinOffCountdown = DisplayControl.BuiltinOffCountdown;
                _canvas.Screens = _canvas.Screens.Where(s => !s.Builtin).ToList();
                if (_canvas.BuiltinOff) _builtinCountdownTimer.Start();
                _canvas.MarkDirty();
                RefreshScreens();
            });
        }
        catch (Exception ex) { Console.Error.WriteLine($"[display] auto-close builtin: {ex.Message}"); }
    }

    /// <summary>内建屏开关（审查 C-1：Process I/O 必须 offload 到线程池，否则 UI 冻结 1~4 秒）。</summary>
    /// <summary>
    /// 启动 panic 侦测（2026-11-25 事件后加）：上次会话以来的内核 panic 写进 app.log。
    /// 基线 = app.log.1 的最后写入时间（上会话结束时刻）。panic 侦测失败绝不影响启动。
    /// </summary>
    private static void ReportPanicIfAny()
    {
        try
        {
            // 基线：上一个会话日志的 LastWriteTime（那正是上次运行的最后时刻）。
            // 用它而不是「本次启动时间」：从上次退出到这次启动之间发生的 panic 才是
            // 「上次会话之后」的；用启动时间会把这段漏掉。
            string? log1 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library", "Logs", "MyIsland", "app.log.1");
            var baseline = File.Exists(log1) ? File.GetLastWriteTimeUtc(log1) : DateTime.MinValue.ToUniversalTime();
            var info = PanicWatch.ScanSince(baseline);
            if (info is null) return;   // 干净：不打日志（正常启动不想多一行噪声）

            Console.Error.WriteLine($"[panic] 上次会话后发生内核 panic：{info.At:yyyy-MM-dd HH:mm:ss}");
            Console.Error.WriteLine($"[panic] 签名：{info.Signature}");
            Console.Error.WriteLine($"[panic] 文件：{info.File}");
            // dual_pipe 是「双显示管道」路径 —— 正是我们自动关内建屏所处的拓扑。
            // 同一签名复发 → 基本坐实诱因关联，应移除该功能（见 PanicWatch 类注释）。
            if (info.Signature.Contains("dual_pipe", StringComparison.Ordinal))
                Console.Error.WriteLine("[panic] 注意：dual_pipe 路径与「自动关闭内建屏」的双管道拓扑相关，若反复出现请考虑关闭该功能（托盘 → 行为）");
        }
        catch (Exception ex) { Console.Error.WriteLine($"[panic] report: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>
    /// 关闭 / 恢复内建屏。这是后果最重的按钮：如果关屏后这里崩了，用户面对的是黑掉的
    /// 笔记本屏且没有应用能恢复它。所以方法体挪到 <see cref="OnBuiltinToggleCore"/>，
    /// 这里兜住一切异常 —— 最多显示一句失败，绝不拉崩进程。
    /// </summary>
    private async void OnBuiltinToggle()
    {
        try { await OnBuiltinToggleCore(); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[display] builtin toggle: {ex.GetType().Name}: {ex.Message}");
            _canvas.BuiltinOff = DisplayControl.IsBuiltinOff;   // 以真实状态为准，别信乐观值
            _canvas.AutoFollowStatus = "内建屏开关操作失败：" + ex.Message;
            _canvas.MarkDirty();
        }
    }

    private async System.Threading.Tasks.Task OnBuiltinToggleCore()
    {
        if (DisplayControl.IsBuiltinOff)
        {
            await System.Threading.Tasks.Task.Run(RestoreBuiltinAndForget);
            _canvas.BuiltinOff = false;
            _canvas.BuiltinOffCountdown = null;
        }
        else
        {
            // 不依赖 UI 缓存，也不走 DisplayControl.List()（那会读 4 个 VCP 码，DDC 慢时可达 20+ 秒）。
            // 关闭内建屏只需要 id/uuid：用 island-screens 枚举即可（毫秒级）。
            uint id; string uuid; bool hasExternal;
            try
            {
                var (b, ext) = await System.Threading.Tasks.Task.Run(() => DisplayControl.FindBuiltinFast());
                (id, uuid, hasExternal) = (b.id, b.uuid, ext);
            }
            catch (InvalidOperationException ex) { _canvas.AutoFollowStatus = ex.Message; _canvas.MarkDirty(); return; }
            string? err = await System.Threading.Tasks.Task.Run(() => CloseBuiltinAndRemember(id, uuid, hasExternal));
            _canvas.BuiltinOff = DisplayControl.IsBuiltinOff;
            _canvas.BuiltinOffCountdown = DisplayControl.BuiltinOffCountdown;
            if (err is not null) { _canvas.AutoFollowStatus = "关闭失败：" + err; Console.Error.WriteLine($"[display] turn off: {err}"); }
            else
            {
                // 乐观更新：立即剔除内建屏卡片（不等 DDC 重读，避免关闭后卡片残留几秒）
                _canvas.Screens = _canvas.Screens.Where(s => !s.Builtin).ToList();
                _builtinCountdownTimer.Start();
            }
        }
        _canvas.MarkDirty();
    }

}
