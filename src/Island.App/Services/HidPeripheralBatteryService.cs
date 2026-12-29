using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Island.Core.Monitoring;
using Microsoft.Win32.SafeHandles;

namespace Island.App.Services;

/// <summary>
/// Windows 原生 2.4GHz / USB HID 无线外设电量采样器（纯 Win32 setupapi + hid.dll，零外部驱动、零 NuGet 依赖）。
/// 参考 Sapd/HeadsetControl 开源协议，支持：
///  - Logitech G 系列无线耳机（HID++ 电压曲线）+ Logitech Lightspeed / Unifying / Bolt 无线键鼠（HID++ 2.0 0x1004/0x1000）
///  - Corsair Void / Void Pro / Void Elite / HS 系列无线耳机
///  - SteelSeries Arctis 1/7/7+/9/Pro 与 Nova 5/7/Pro 系列无线耳机
///  - HyperX Cloud Flight / Cloud II Wireless / Cloud Alpha Wireless
/// </summary>
internal static class HidPeripheralBatteryService
{
    private static readonly Dictionary<string, (int Failures, DateTime BackoffUntil)> _backoff = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object _candidateCacheGate = new();
    private static HidCandidate[]? _cachedCandidates;
    private static long _cachedCandidatesTick;
    private const long CandidateCacheTtlMs = 180_000;
    private const int ReadTimeoutMs = 450;

    private readonly record struct HidCandidate(
        string Path,
        ushort Vid,
        ushort Pid,
        ushort UsagePage,
        ushort Usage,
        int InputLen,
        int OutputLen,
        int FeatureLen,
        string? ProductName,
        string InstanceGroup);

    /// <summary>收到系统 WM_DEVICECHANGE 插拔通知时立即作废 HID 接收器接口缓存。</summary>
    public static void InvalidateDeviceCache()
    {
        lock (_candidateCacheGate)
        {
            _cachedCandidates = null;
            _cachedCandidatesTick = 0;
        }
    }

    private static HidCandidate[] GetOrEnumerateCandidates()
    {
        long now = Environment.TickCount64;
        lock (_candidateCacheGate)
        {
            if (_cachedCandidates is not null && _cachedCandidatesTick != 0 && now - _cachedCandidatesTick < CandidateCacheTtlMs)
                return _cachedCandidates;
        }

        var list = new List<HidCandidate>(4);
        HidD_GetHidGuid(out Guid hidGuid);
        IntPtr devInfoSet = SetupDiGetClassDevsW(ref hidGuid, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (devInfoSet != IntPtr.Zero && devInfoSet != new IntPtr(-1))
        {
            try
            {
                var ifaceData = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
                for (uint idx = 0; SetupDiEnumDeviceInterfaces(devInfoSet, IntPtr.Zero, ref hidGuid, idx, ref ifaceData); idx++)
                {
                    string? path = GetDevicePath(devInfoSet, ref ifaceData);
                    if (string.IsNullOrEmpty(path)) continue;
                    // 快速路径预筛：非受支持厂商 VID 直接跳过，避免对数十个主板/触控板/键鼠 HID 节点执行 CreateFileW 系统调用
                    if (!HidPeripheralProtocol.IsSupportedVendorInPath(path)) continue;
                    if (!TryReadMetadata(path, out ushort vid, out ushort pid, out ushort usagePage, out ushort usage,
                            out int inputLen, out int outputLen, out int featureLen, out string? productName))
                        continue;
                    list.Add(new HidCandidate(
                        path, vid, pid, usagePage, usage, inputLen, outputLen, featureLen, productName,
                        ExtractPhysicalInstanceKey(path, vid, pid)));
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(devInfoSet);
            }
        }

        var arr = list.Count == 0 ? Array.Empty<HidCandidate>() : list.ToArray();
        lock (_candidateCacheGate)
        {
            _cachedCandidates = arr;
            _cachedCandidatesTick = Environment.TickCount64;
        }
        return arr;
    }

    /// <summary>扫描当前所有已连接的 2.4GHz / USB HID 无线外设并读取真实电量（读不到不输出）。</summary>
    public static List<DeviceInfo> SampleAll(Action<string>? log = null)
    {
        var candidates = GetOrEnumerateCandidates();
        var results = new List<DeviceInfo>();
        if (candidates.Length == 0) return results;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var cand in candidates)
        {
            string path = cand.Path;
            if (_backoff.TryGetValue(path, out var bo) && DateTime.UtcNow < bo.BackoffUntil)
                continue;

            ushort vid = cand.Vid, pid = cand.Pid, usagePage = cand.UsagePage, usage = cand.Usage;
            int inputLen = cand.InputLen, outputLen = cand.OutputLen, featureLen = cand.FeatureLen;
            string? productName = cand.ProductName;
            string instanceGroup = cand.InstanceGroup;

                // 0) Razer 无线键鼠（90 字节 Feature Report 协议）
                var razerModel = HidPeripheralProtocol.FindRazerModel(vid, pid);
                if (razerModel is not null && featureLen >= 90 && MatchesRazerInterface(path, razerModel.InterfaceIndex))
                {
                    string key = $"RAZER:{instanceGroup}";
                    if (seen.Contains(key)) continue;

                    try
                    {
                        var reading = QueryRazerMouse(path, razerModel, featureLen);
                        if (reading is { IsValid: true })
                        {
                            seen.Add(key);
                            ClearBackoff(path);
                            string name = !string.IsNullOrWhiteSpace(productName) ? productName! : razerModel.DisplayName;
                            results.Add(new DeviceInfo(
                                name, razerModel.DeviceKind, reading.Percent,
                                reading.Status == HidBatteryStatus.Charging, FormatSubtitle(reading),
                                StableKey: $"razer:{path}"));
                        }
                        else
                        {
                            RecordFailure(path);
                        }
                    }
                    catch (Exception ex)
                    {
                        RecordFailure(path);
                        log?.Invoke($"Razer HID 查询异常 ({razerModel.DisplayName}): {ex.GetType().Name}: {ex.Message}");
                    }
                    continue;
                }

                // 1) 精确匹配协议档案（HeadsetControl / Razer Headset / ATK / WOBKEY / MCHOSE / PlayStation 等）
                var profile = HidPeripheralProtocol.FindProfile(vid, pid, usagePage, usage);
                if (profile is null && HidPeripheralProtocol.IsWobRdrReceiver(vid, pid, usagePage, usage, inputLen, outputLen, productName))
                {
                    string wobName = !string.IsNullOrWhiteSpace(productName) ? productName! : "WOBKEY / PMO Wireless";
                    profile = new HidDeviceProfile(vid, pid, wobName, "keyboard", HidProtocolKind.WobRainyRdr, usagePage, usage, Array.Empty<byte>(), outputLen, inputLen, 1);
                }

                if (profile is not null)
                {
                    string key = $"HID:{instanceGroup}:{profile.Protocol}";
                    if (seen.Contains(key)) continue;

                    try
                    {
                        var reading = QueryProfile(path, profile, inputLen, outputLen, featureLen);
                        if (reading is { IsValid: true })
                        {
                            seen.Add(key);
                            ClearBackoff(path);
                            string name = !string.IsNullOrWhiteSpace(productName) ? productName! : profile.DisplayName;
                            string sub = FormatSubtitle(reading);
                            results.Add(new DeviceInfo(
                                name, profile.DeviceKind, reading.Percent,
                                reading.Status == HidBatteryStatus.Charging, sub,
                                StableKey: $"hid:{path}"));
                        }
                        else
                        {
                            RecordFailure(path);
                        }
                    }
                    catch (Exception ex)
                    {
                        RecordFailure(path);
                        log?.Invoke($"HID 外设查询异常 ({profile.DisplayName}): {ex.GetType().Name}: {ex.Message}");
                    }
                    continue;
                }

                // 1b) Rapoo 0xBA 接收器/无线键鼠查询接口
                if (HidPeripheralProtocol.IsRapooQueryInterface(vid, pid, usagePage, usage, outputLen))
                {
                    string key = $"RAPOO:{instanceGroup}";
                    if (seen.Contains(key)) continue;

                    try
                    {
                        var reading = QueryRapoo(path, pid, inputLen, outputLen);
                        if (reading is { IsValid: true })
                        {
                            seen.Add(key);
                            ClearBackoff(path);
                            string name = !string.IsNullOrWhiteSpace(productName) ? productName! : "Rapoo Wireless";
                            results.Add(new DeviceInfo(
                                name, InferRapooKind(name), reading.Percent,
                                reading.Status == HidBatteryStatus.Charging, FormatSubtitle(reading),
                                StableKey: $"rapoo:{path}"));
                        }
                        else
                        {
                            RecordFailure(path);
                        }
                    }
                    catch (Exception ex)
                    {
                        RecordFailure(path);
                        log?.Invoke($"Rapoo HID 查询异常 ({vid:X4}:{pid:X4}): {ex.GetType().Name}: {ex.Message}");
                    }
                    continue;
                }

                // 2) Logitech HID++ 2.0 通用接收器 / 无线键鼠（Lightspeed / Unifying / Bolt）
                if (HidPeripheralProtocol.IsLogitechHidpp20Interface(vid, usagePage, usage) && outputLen >= 20 && inputLen >= 7)
                {
                    string key = $"HIDPP20:{instanceGroup}";
                    if (seen.Contains(key)) continue;

                    try
                    {
                        var logiDevices = QueryLogitechHidpp20(path, productName, inputLen, outputLen);
                        if (logiDevices.Count > 0)
                        {
                            seen.Add(key);
                            ClearBackoff(path);
                            results.AddRange(logiDevices);
                        }
                        else
                        {
                            RecordFailure(path);
                        }
                    }
                    catch (Exception ex)
                    {
                        RecordFailure(path);
                        log?.Invoke($"Logitech HID++ 2.0 查询异常 ({vid:X4}:{pid:X4}): {ex.GetType().Name}: {ex.Message}");
                    }
                }
        }

        if (_backoff.Count > 64) PruneBackoff(candidates);
        return results;
    }

    private static void PruneBackoff(HidCandidate[] liveCandidates)
    {
        var livePaths = new HashSet<string>(liveCandidates.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var c in liveCandidates) livePaths.Add(c.Path);
        List<string>? stale = null;
        var now = DateTime.UtcNow;
        foreach (var kv in _backoff)
        {
            if (!livePaths.Contains(kv.Key) && now >= kv.Value.BackoffUntil)
                (stale ??= new List<string>()).Add(kv.Key);
        }
        if (stale is null) return;
        foreach (string k in stale) _backoff.Remove(k);
    }

    private static string FormatSubtitle(HidBatteryReading r)
    {
        if (r.Status == HidBatteryStatus.Charging)
            return r.VoltageMv is > 0 ? $"充电中 · {r.VoltageMv / 1000.0:F2}V" : "2.4G · 充电中";
        if (r.MicMuted == true)
            return "2.4G · 麦克风静音";
        if (r.VoltageMv is > 2500 and < 4600)
            return $"2.4G · {r.VoltageMv / 1000.0:F2}V";
        return "2.4G 无线";
    }

    private static void ClearBackoff(string path) => _backoff.Remove(path);

    private static void RecordFailure(string path)
    {
        _backoff.TryGetValue(path, out var cur);
        int fails = cur.Failures + 1;
        DateTime until = fails >= 3 ? DateTime.UtcNow.AddSeconds(60) : DateTime.MinValue;
        _backoff[path] = (fails, until);
    }

    private static HidBatteryReading? QueryProfile(string path, HidDeviceProfile profile, int inputLen, int outputLen, int featureLen)
    {
        using var handle = OpenIoHandle(path);
        if (handle is null || handle.IsInvalid) return null;

        int readSize = Math.Max(inputLen, profile.ResponseLength);

        switch (profile.Protocol)
        {
            case HidProtocolKind.HyperXCloud2Wireless:
            {
                var reqLvl = BuildPadded(new byte[] { 0x06, 0xFF, 0xBB, 0x02 }, Math.Max(52, outputLen));
                var respLvl = Transceive(handle, reqLvl, readSize, ReadTimeoutMs);
                if (respLvl is null) return null;

                var reqChg = BuildPadded(new byte[] { 0x06, 0xFF, 0xBB, 0x03 }, Math.Max(52, outputLen));
                var respChg = Transceive(handle, reqChg, readSize, ReadTimeoutMs);
                if (respChg is null) return null;

                return HidPeripheralProtocol.ParseHyperXCloud2Wireless(respLvl, respChg);
            }

            case HidProtocolKind.HyperXCloudAlphaWireless:
            {
                int reqLen = Math.Max(31, outputLen);
                var connResp = Transceive(handle, BuildPadded(new byte[] { 0x21, 0xBB, 0x03 }, reqLen), readSize, ReadTimeoutMs);
                if (connResp is null || connResp.Length < 4 || connResp[3] == 0x01)
                    return new HidBatteryReading(-1, HidBatteryStatus.Unavailable);

                var chargeResp = Transceive(handle, BuildPadded(new byte[] { 0x21, 0xBB, 0x0C }, reqLen), readSize, ReadTimeoutMs);
                if (chargeResp is { Length: >= 4 } && chargeResp[3] == 0x01)
                    return new HidBatteryReading(-1, HidBatteryStatus.Charging);

                var batResp = Transceive(handle, BuildPadded(new byte[] { 0x21, 0xBB, 0x0B }, reqLen), readSize, ReadTimeoutMs);
                if (batResp is null) return null;
                return HidPeripheralProtocol.ParseHyperXCloudAlpha(connResp, chargeResp ?? Array.Empty<byte>(), batResp);
            }

            case HidProtocolKind.RazerHeadsetStatus2020:
            {
                int fLen = Math.Max(64, featureLen);
                var req = BuildPadded(profile.CommandBytes, fLen);
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    if (!SetFeatureOverlapped(handle, req, 400)) return null;
                    Thread.Sleep(150);
                    var rep = GetFeatureOverlapped(handle, 0xFF, fLen, 450);
                    if (rep is null) continue;
                    var r = HidPeripheralProtocol.ParseRazerStatus2020(rep, out bool stale);
                    if (r.IsValid || r.Status == HidBatteryStatus.Charging) return r;
                    if (!stale) return null;
                }
                return null;
            }

            case HidProtocolKind.RazerHeadsetV3x:
            {
                int fLen = Math.Max(64, featureLen);
                var req = BuildPadded(profile.CommandBytes, fLen);
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    if (!SetFeatureOverlapped(handle, req, 400)) return null;
                    Thread.Sleep(50);
                    var rep = GetFeatureOverlapped(handle, 0x07, fLen, 450);
                    if (rep is null) continue;
                    var r = HidPeripheralProtocol.ParseRazerV3xBattery(rep);
                    if (r.IsValid) return r;
                }
                return null;
            }

            case HidProtocolKind.RazerHeadsetPa:
            {
                int wLen = Math.Max(64, outputLen);
                WriteOverlapped(handle, BuildPadded(HidPeripheralProtocol.BuildRazerPaRemote(true), wLen), 250);
                Thread.Sleep(35);
                WriteOverlapped(handle, BuildPadded(HidPeripheralProtocol.BuildRazerPaRemote(true), wLen), 250);
                try
                {
                    var resp = TransceiveFiltered(handle, BuildPadded(HidPeripheralProtocol.BuildRazerPaQuery(0x21), wLen),
                        Math.Max(64, inputLen), 650, bytes => HidPeripheralProtocol.ParseRazerPaBattery(bytes));
                    if (resp is not { IsValid: true }) return null;

                    var chgResp = Transceive(handle, BuildPadded(HidPeripheralProtocol.BuildRazerPaQuery(0x2A), wLen), Math.Max(64, inputLen), 300);
                    if (chgResp is not null && HidPeripheralProtocol.ParseRazerPaCharging(chgResp) == true)
                        return new HidBatteryReading(resp.Percent, HidBatteryStatus.Charging);
                    return resp;
                }
                finally
                {
                    WriteOverlapped(handle, BuildPadded(HidPeripheralProtocol.BuildRazerPaRemote(false), wLen), 200);
                }
            }

            case HidProtocolKind.RazerHeadsetBarracuda:
            {
                int wLen = Math.Max(64, outputLen);
                WriteOverlapped(handle, BuildPadded(HidPeripheralProtocol.BuildRazerBarracudaRemote(true), wLen), 250);
                Thread.Sleep(50);
                try
                {
                    var resp = TransceiveFiltered(handle, BuildPadded(HidPeripheralProtocol.BuildRazerBarracudaQuery(0x21), wLen),
                        Math.Max(64, inputLen), 750, bytes => HidPeripheralProtocol.ParseRazerBarracudaBattery(bytes));
                    if (resp is not { IsValid: true }) return null;

                    var chgResp = Transceive(handle, BuildPadded(HidPeripheralProtocol.BuildRazerBarracudaQuery(0x2A), wLen), Math.Max(64, inputLen), 350);
                    if (chgResp is not null && HidPeripheralProtocol.ParseRazerBarracudaCharging(chgResp) == true)
                        return new HidBatteryReading(resp.Percent, HidBatteryStatus.Charging);
                    return resp;
                }
                finally
                {
                    WriteOverlapped(handle, BuildPadded(HidPeripheralProtocol.BuildRazerBarracudaRemote(false), wLen), 200);
                }
            }

            case HidProtocolKind.RazerHeadsetMtk:
            {
                byte domain = (byte)(profile.CalibrationIndex & 0x80);
                bool askCharging = (profile.CalibrationIndex & 0x01) != 0;
                int wLen = Math.Max(64, outputLen);
                var resp = TransceiveFiltered(handle, BuildPadded(HidPeripheralProtocol.BuildRazerMtkQuery(0x21, domain), wLen),
                    Math.Max(64, inputLen), 700, bytes => HidPeripheralProtocol.ParseRazerMtkBattery(bytes, domain));
                if (resp is not { IsValid: true }) return null;

                if (askCharging)
                {
                    var chg = Transceive(handle, BuildPadded(HidPeripheralProtocol.BuildRazerMtkQuery(0x2A, domain), wLen), Math.Max(64, inputLen), 350);
                    if (chg is not null && HidPeripheralProtocol.ParseRazerMtkCharging(chg, domain) == true)
                        return new HidBatteryReading(resp.Percent, HidBatteryStatus.Charging);
                }
                return resp;
            }

            case HidProtocolKind.BeiyinMouseFeature:
            {
                int fLen = Math.Max(64, featureLen);
                var req = HidPeripheralProtocol.BuildBeiyinRequest(fLen);
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    if (!SetFeatureOverlapped(handle, req, 400)) return null;
                    Thread.Sleep(attempt == 0 ? 30 : 60);
                    var rep = GetFeatureOverlapped(handle, 0x03, fLen, 450);
                    if (rep is null) continue;
                    var parsed = HidPeripheralProtocol.ParseBeiyinBattery(rep);
                    if (parsed.IsValid) return parsed;
                }
                return null;
            }

            case HidProtocolKind.AtkHfdKeyboard:
            {
                if (outputLen < 6) return null;
                var req = HidPeripheralProtocol.BuildAtkHfdRequest(outputLen);
                var resp = Transceive(handle, req, Math.Max(inputLen, 33), 500);
                return resp is null ? null : HidPeripheralProtocol.ParseAtkHfdBattery(resp);
            }

            case HidProtocolKind.AtkBytechKeyboard:
            {
                if (outputLen < 64) return null;
                // Bytech 键盘要求使用非零 Output Report ID（Windows HID 驱动会立刻拒绝未声明的 Report ID）
                foreach (byte rid in new byte[] { 0x04, 0x06, 0x08 })
                {
                    var req = HidPeripheralProtocol.BuildAtkBytechRequest(rid, outputLen);
                    var resp = Transceive(handle, req, Math.Max(inputLen, 64), 450);
                    if (resp is null) continue;
                    var parsed = HidPeripheralProtocol.ParseAtkBytechBattery(resp);
                    if (parsed.IsValid) return parsed;
                }
                return null;
            }

            case HidProtocolKind.AtkNearlinkMouse:
            {
                if (outputLen < 10) return null;
                byte reportId = (byte)(profile.ProductId is 0x108B or 0x1156 or 0x11B5 ? 0x04 : 0x05);
                var resp = Transceive(handle, HidPeripheralProtocol.BuildAtkNearlinkRequest(reportId, outputLen), Math.Max(inputLen, 64), 500);
                if (resp is not null)
                {
                    var r = HidPeripheralProtocol.ParseAtkNearlinkBattery(resp);
                    if (r.IsValid) return r;
                }
                if (reportId == 0x04)
                {
                    var resp5 = Transceive(handle, HidPeripheralProtocol.BuildAtkNearlinkRequest(0x05, outputLen), Math.Max(inputLen, 64), 450);
                    return resp5 is null ? null : HidPeripheralProtocol.ParseAtkNearlinkBattery(resp5);
                }
                return null;
            }

            case HidProtocolKind.AtkYogoKeyboard:
            {
                if (outputLen is not (33 or 65) || inputLen < 11) return null;
                WriteOverlapped(handle, HidPeripheralProtocol.BuildAtkYogoFrame(0x10, 0x01, outputLen), 250);
                Thread.Sleep(50);
                var req = HidPeripheralProtocol.BuildAtkYogoFrame(0x30, 0x02, outputLen);
                return TransceiveFiltered(handle, req, inputLen, 800, bytes => HidPeripheralProtocol.ParseAtkYogoBattery(bytes));
            }

            case HidProtocolKind.AtkHechiMouse:
            {
                if (outputLen < 21) return null;
                bool isReceiver = profile.CalibrationIndex != 0;
                var resp = Transceive(handle, HidPeripheralProtocol.BuildAtkHechiRequest(outputLen), Math.Max(inputLen, 64), 600);
                return resp is null ? null : HidPeripheralProtocol.ParseAtkHechiBattery(resp, isReceiver);
            }

            case HidProtocolKind.WobRainyBe:
            {
                if (inputLen < 257 || outputLen < 257) return null;
                bool isReceiver = profile.CalibrationIndex != 0;
                if (isReceiver)
                {
                    var onlineResp = Transceive(handle, HidPeripheralProtocol.BuildWobBeOnlineRequest(), 257, 450);
                    if (onlineResp is not null && HidPeripheralProtocol.ParseWobBeOnline(onlineResp) == false)
                        return null;
                    WriteOverlapped(handle, HidPeripheralProtocol.BuildWobBeBeginWireless(), 250);
                    Thread.Sleep(80);
                }
                try
                {
                    var resp = TransceiveFiltered(handle, HidPeripheralProtocol.BuildWobBeRequest(), 257, 800,
                        bytes => HidPeripheralProtocol.ParseWobBeBattery(bytes));
                    return resp;
                }
                finally
                {
                    if (isReceiver)
                        WriteOverlapped(handle, HidPeripheralProtocol.BuildWobBeEndWireless(), 200);
                }
            }

            case HidProtocolKind.WobRainyRdr:
            {
                if (outputLen < 33 || inputLen < 33) return null;
                bool isReceiver = profile.CalibrationIndex != 0;
                byte chunk = outputLen >= 65 ? (byte)0x38 : (byte)0x18;
                if (isReceiver)
                {
                    var gateResp = Transceive(handle, HidPeripheralProtocol.BuildWobRdrFrame(outputLen, 0xD0, 0x18), inputLen, 450);
                    if (gateResp is not null && HidPeripheralProtocol.ParseWobRdrOnline(gateResp) == false)
                        return null;
                }
                WriteOverlapped(handle, HidPeripheralProtocol.BuildWobRdrFrame(outputLen, 0x10, chunk), 250);
                Thread.Sleep(30);
                try
                {
                    return TransceiveFiltered(handle, HidPeripheralProtocol.BuildWobRdrFrame(outputLen, 0x30, 0x18),
                        inputLen, 700, bytes => HidPeripheralProtocol.ParseWobRdrBattery(bytes));
                }
                finally
                {
                    WriteOverlapped(handle, HidPeripheralProtocol.BuildWobRdrFrame(outputLen, 0x11, chunk), 200);
                }
            }

            case HidProtocolKind.PlayStationDualSense:
            case HidProtocolKind.PlayStationDualShock4:
            {
                bool isBluetooth = inputLen >= 78 || path.Contains("bth", StringComparison.OrdinalIgnoreCase);
                var rep = ReadOverlapped(handle, Math.Max(inputLen, 78), 200);
                if (rep is null) return null;
                var parsed = HidPeripheralProtocol.ParsePlayStationBattery(profile.ProductId, rep, isBluetooth);
                return parsed.IsValid ? parsed : null;
            }

            default:
            {
                var req = HidPeripheralProtocol.BuildRequest(profile, outputLen);
                var resp = Transceive(handle, req, readSize, ReadTimeoutMs);
                if (resp is null) return null;
                return HidPeripheralProtocol.ParseSingleResponse(profile, resp);
            }
        }
    }

    private static List<DeviceInfo> QueryLogitechHidpp20(string path, string? productName, int inputLen, int outputLen)
    {
        var list = new List<DeviceInfo>();
        using var handle = OpenIoHandle(path);
        if (handle is null || handle.IsInvalid) return list;

        // 0xFF = 直连/单设备接收器，0x01..0x06 = Unifying / Bolt / Lightspeed 接收器槽位
        byte[] slots = { 0xFF, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06 };
        const byte swId = 0x0A;

        foreach (byte devIdx in slots)
        {
            // 先查 Feature 0x1004 (Unified Battery)，再回退 Feature 0x1000 (Battery Status)
            bool isUnified = true;
            byte? featIdx = QueryHidpp20FeatureIndex(handle, devIdx, 0x10, 0x04, swId, inputLen, outputLen);
            if (featIdx is null)
            {
                isUnified = false;
                featIdx = QueryHidpp20FeatureIndex(handle, devIdx, 0x10, 0x00, swId, inputLen, outputLen);
            }
            if (featIdx is null)
                continue;

            byte func = isUnified ? (byte)(0x10 | swId) : (byte)(0x00 | swId);
            var req = HidPeripheralProtocol.BuildHidpp20LongRequest(devIdx, featIdx.Value, func, 0, 0, outputLen);
            var resp = TransceiveHidpp20(handle, req, devIdx, featIdx.Value, inputLen);
            if (resp is null) continue;

            var reading = HidPeripheralProtocol.ParseLogitechHidpp20Battery(resp, isUnified);
            if (!reading.IsValid) continue;

            string name = !string.IsNullOrWhiteSpace(productName) ? productName! : "Logitech Wireless";
            if (devIdx != 0xFF && list.Count > 0) name = $"{name} #{devIdx}";
            string kind = InferLogitechKind(name);
            list.Add(new DeviceInfo(name, kind, reading.Percent, reading.Status == HidBatteryStatus.Charging,
                FormatSubtitle(reading), StableKey: $"logitech:{path}:{devIdx}"));

            // 若直连槽位 0xFF 已命中，避免在同一单设备接收器上重复扫描 1..6
            if (devIdx == 0xFF) break;
        }

        return list;
    }

    private static byte? QueryHidpp20FeatureIndex(
        SafeFileHandle handle, byte devIdx, byte featHi, byte featLo, byte swId, int inputLen, int outputLen)
    {
        var req = HidPeripheralProtocol.BuildHidpp20LongRequest(devIdx, 0x00, swId, featHi, featLo, outputLen);
        var resp = TransceiveHidpp20(handle, req, devIdx, 0x00, inputLen);
        if (resp is null || resp.Length < 5) return null;
        if (resp[2] == 0xFF || resp[2] == 0x8F) return null;
        return resp[4] == 0 ? null : resp[4];
    }

    private static byte[]? TransceiveHidpp20(SafeFileHandle handle, byte[] request, byte expectedDevIdx, byte expectedFeatIdx, int inputLen)
    {
        if (!WriteOverlapped(handle, request, 200)) return null;

        var deadline = Environment.TickCount64 + ReadTimeoutMs;
        for (int attempt = 0; attempt < 6; attempt++)
        {
            int rem = (int)(deadline - Environment.TickCount64);
            if (rem <= 0) break;
            var resp = ReadOverlapped(handle, Math.Max(inputLen, 20), rem);
            if (resp is null || resp.Length < 7) break;
            if ((resp[0] == 0x10 || resp[0] == 0x11) && resp[1] == expectedDevIdx)
            {
                if (resp[2] == expectedFeatIdx || resp[2] == 0xFF || resp[2] == 0x8F)
                    return resp;
            }
        }
        return null;
    }

    private static string InferLogitechKind(string name)
    {
        string low = name.ToLowerInvariant();
        if (low.Contains("headset") || low.Contains("g733") || low.Contains("g535") || low.Contains("g533")
            || low.Contains("g935") || low.Contains("g933") || low.Contains("g435") || low.Contains("astro"))
            return "headset";
        if (low.Contains("keyboard") || low.Contains("mx keys") || low.Contains("g915") || low.Contains("g715") || low.Contains("k380"))
            return "keyboard";
        return "mouse";
    }

    private static byte[] BuildPadded(byte[] prefix, int totalLength)
    {
        var buf = new byte[Math.Max(prefix.Length, totalLength)];
        Array.Copy(prefix, buf, prefix.Length);
        return buf;
    }

    private static byte[]? Transceive(SafeFileHandle handle, byte[] request, int readSize, int timeoutMs)
    {
        if (!WriteOverlapped(handle, request, 250))
            return null;
        return ReadOverlapped(handle, readSize, timeoutMs);
    }

    private static HidBatteryReading? TransceiveFiltered(
        SafeFileHandle handle, byte[] request, int readSize, int timeoutMs, Func<byte[], HidBatteryReading> parser)
    {
        if (!WriteOverlapped(handle, request, 250)) return null;
        var deadline = Environment.TickCount64 + timeoutMs;
        for (int attempt = 0; attempt < 6; attempt++)
        {
            int rem = (int)(deadline - Environment.TickCount64);
            if (rem <= 0) break;
            var resp = ReadOverlapped(handle, readSize, rem);
            if (resp is null) break;
            var r = parser(resp);
            if (r.IsValid) return r;
        }
        return null;
    }

    private static bool MatchesRazerInterface(string path, int expectedInterface)
    {
        if (expectedInterface < 0) return true;
        string mi = $"&mi_{expectedInterface:x2}";
        return !path.Contains("&mi_", StringComparison.OrdinalIgnoreCase)
            || path.Contains(mi, StringComparison.OrdinalIgnoreCase);
    }

    private static HidBatteryReading? QueryRazerMouse(string path, HidPeripheralProtocol.RazerModelProfile model, int featureLen)
    {
        using var handle = OpenIoHandle(path);
        if (handle is null || handle.IsInvalid) return null;

        byte? batRaw = QueryRazerCommand(handle, model, featureLen, 0x07, 0x80);
        if (batRaw is null) return null;

        bool charging = false;
        if (model.SupportsCharging)
        {
            byte? chgRaw = QueryRazerCommand(handle, model, featureLen, 0x07, 0x84);
            charging = chgRaw is not null && chgRaw.Value != 0;
        }
        return HidPeripheralProtocol.ParseRazerMouseBattery(batRaw.Value, charging);
    }

    private static byte? QueryRazerCommand(
        SafeFileHandle handle, HidPeripheralProtocol.RazerModelProfile model, int featureLen, byte cmdClass, byte cmdId)
    {
        int totalLen = Math.Max(featureLen, 91);
        var req = new byte[totalLen];
        HidPeripheralProtocol.BuildRazerFeatureRequest(model.TransactionId, cmdClass, cmdId).CopyTo(req, 1);

        int waitMs = Math.Clamp(model.WaitMicroseconds / 1000, 2, 120);
        for (int attempt = 0; attempt < 4; attempt++)
        {
            if (attempt > 0) Thread.Sleep(15);
            if (!SetFeatureOverlapped(handle, req, 400)) return null;
            Thread.Sleep(waitMs);
            var rep = GetFeatureOverlapped(handle, 0x00, totalLen, 450);
            if (rep is null || rep.Length < 91) return null;
            var parsed = HidPeripheralProtocol.ParseRazerReply(rep.AsSpan(1, 90), cmdClass, cmdId);
            if (parsed is null) continue;
            if (parsed.Value.Status == 0x02) return parsed.Value.Value;
            if (parsed.Value.Status is not (0x01 or 0x04)) return null;
        }
        return null;
    }

    private static HidBatteryReading? QueryRapoo(string path, ushort pid, int inputLen, int outputLen)
    {
        using var handle = OpenIoHandle(path);
        if (handle is null || handle.IsInvalid) return null;

        bool isCable = pid == 0x4431;
        var req = HidPeripheralProtocol.BuildRapooGen1Request(isCable, Math.Max(32, outputLen));
        if (!WriteOverlapped(handle, req, 250)) return null;
        Thread.Sleep(65);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var rep = GetInputReportOverlapped(handle, 0xBA, Math.Max(32, inputLen), 450);
            if (rep is null) break;
            var st = HidPeripheralProtocol.ParseRapooGen1Status(rep);
            if (st == true)
            {
                var r = HidPeripheralProtocol.ParseRapooGen1Battery(rep);
                if (r.IsValid) return r;
            }
            if (st == false) Thread.Sleep(45);
        }
        return null;
    }

    private static string InferRapooKind(string name)
    {
        string low = name.ToLowerInvariant();
        if (low.Contains("keyboard") || low.Contains("ralemo") || low.Contains("v700")) return "keyboard";
        return "mouse";
    }

    // ==================== Win32 Overlapped HID I/O ====================

    private static SafeFileHandle? OpenIoHandle(string path)
    {
        var h = CreateFileW(
            path,
            GENERIC_READ | GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_FLAG_OVERLAPPED,
            IntPtr.Zero);
        return h.IsInvalid ? null : h;
    }

    private static IntPtr AllocOverlapped(ManualResetEvent ev, out bool addedRef)
    {
        addedRef = false;
        ev.SafeWaitHandle.DangerousAddRef(ref addedRef);
        IntPtr ovPtr = IntPtr.Zero;
        try
        {
            ovPtr = Marshal.AllocHGlobal(Marshal.SizeOf<NativeOverlapped>());
            var ov = new NativeOverlapped { EventHandle = ev.SafeWaitHandle.DangerousGetHandle() };
            Marshal.StructureToPtr(ov, ovPtr, fDeleteOld: false);
            return ovPtr;
        }
        catch
        {
            if (ovPtr != IntPtr.Zero) Marshal.FreeHGlobal(ovPtr);
            if (addedRef)
            {
                ev.SafeWaitHandle.DangerousRelease();
                addedRef = false;
            }
            throw;
        }
    }

    /// <summary>
    /// 提取同一物理 USB/蓝牙接收器的实例分组键（剥离 &amp;col01 / &amp;mi_02 等子集合后缀，保留端口实例 ID），
    /// 既能在同一接收器枚举多个 HID 集合时去重，又不会把第二只同型号接收器/手柄误吞掉。
    /// </summary>
    internal static string ExtractPhysicalInstanceKey(string path, ushort vid, ushort pid)
    {
        string low = path.ToLowerInvariant();
        int hash1 = low.IndexOf('#');
        int hash2 = hash1 >= 0 ? low.IndexOf('#', hash1 + 1) : -1;
        int hash3 = hash2 >= 0 ? low.IndexOf('#', hash2 + 1) : -1;
        if (hash2 >= 0 && hash3 > hash2)
        {
            string inst = low[(hash2 + 1)..hash3];
            // 端口实例形如 "7&1a2b3c4d&0&0001"：剥离末尾 4 位集合序号，使同一物理设备的多集合共享键，不同 USB 端口拥有独立键
            int lastAmp = inst.LastIndexOf('&');
            if (lastAmp > 0) inst = inst[..lastAmp];
            return $"{vid:X4}:{pid:X4}:{inst}";
        }
        return $"{vid:X4}:{pid:X4}";
    }

    private static bool WriteOverlapped(SafeFileHandle handle, byte[] data, int timeoutMs)
    {
        if (data.Length == 0) return false;
        IntPtr mem = Marshal.AllocHGlobal(data.Length);
        var ev = new ManualResetEvent(false);
        bool addedRef = false;
        IntPtr ovPtr = IntPtr.Zero;
        try
        {
            ovPtr = AllocOverlapped(ev, out addedRef);
            Marshal.Copy(data, 0, mem, data.Length);
            bool ok = WriteFile(handle, mem, (uint)data.Length, out _, ovPtr);
            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                if (err != ERROR_IO_PENDING) return false;
                if (!ev.WaitOne(timeoutMs))
                {
                    CancelIoEx(handle, ovPtr);
                    if (!ev.WaitOne(1000)) { mem = IntPtr.Zero; ovPtr = IntPtr.Zero; }
                    return false;
                }
                if (!GetOverlappedResult(handle, ovPtr, out _, false))
                    return false;
            }
            return true;
        }
        finally
        {
            if (mem != IntPtr.Zero) Marshal.FreeHGlobal(mem);
            // 仅在内核 IRP 确认已结束或已取消时才释放 OVERLAPPED 与事件句柄引用，防止 GC 终结器提前关闭内核仍在使用的事件句柄
            if (ovPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(ovPtr);
                if (addedRef) ev.SafeWaitHandle.DangerousRelease();
                ev.Dispose();
            }
        }
    }

    private static byte[]? ReadOverlapped(SafeFileHandle handle, int length, int timeoutMs)
    {
        if (length <= 0) return null;
        IntPtr mem = Marshal.AllocHGlobal(length);
        var ev = new ManualResetEvent(false);
        bool addedRef = false;
        IntPtr ovPtr = IntPtr.Zero;
        try
        {
            ovPtr = AllocOverlapped(ev, out addedRef);
            bool ok = ReadFile(handle, mem, (uint)length, out uint bytesRead, ovPtr);
            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                if (err != ERROR_IO_PENDING) return null;
                if (!ev.WaitOne(timeoutMs))
                {
                    CancelIoEx(handle, ovPtr);
                    if (!ev.WaitOne(1000)) { mem = IntPtr.Zero; ovPtr = IntPtr.Zero; }
                    return null;
                }
                if (!GetOverlappedResult(handle, ovPtr, out bytesRead, false))
                    return null;
            }
            if (bytesRead == 0) return null;
            int n = (int)Math.Min(bytesRead, (uint)length);
            var buf = new byte[n];
            Marshal.Copy(mem, buf, 0, n);
            return buf;
        }
        finally
        {
            if (mem != IntPtr.Zero) Marshal.FreeHGlobal(mem);
            if (ovPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(ovPtr);
                if (addedRef) ev.SafeWaitHandle.DangerousRelease();
                ev.Dispose();
            }
        }
    }

    private static bool TryReadMetadata(
        string path, out ushort vid, out ushort pid, out ushort usagePage, out ushort usage,
        out int inputLen, out int outputLen, out int featureLen, out string? productName)
    {
        vid = pid = usagePage = usage = 0;
        inputLen = outputLen = featureLen = 0;
        productName = null;

        using var h = CreateFileW(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (h.IsInvalid) return false;

        var attrs = new HIDD_ATTRIBUTES { Size = Marshal.SizeOf<HIDD_ATTRIBUTES>() };
        if (!HidD_GetAttributes(h, ref attrs)) return false;
        vid = attrs.VendorID;
        pid = attrs.ProductID;

        if (HidD_GetPreparsedData(h, out IntPtr preparsed) && preparsed != IntPtr.Zero)
        {
            try
            {
                if (HidP_GetCaps(preparsed, out var caps) == HIDP_STATUS_SUCCESS)
                {
                    usagePage = caps.UsagePage;
                    usage = caps.Usage;
                    inputLen = caps.InputReportByteLength;
                    outputLen = caps.OutputReportByteLength;
                    featureLen = caps.FeatureReportByteLength;
                }
            }
            finally
            {
                HidD_FreePreparsedData(preparsed);
            }
        }

        var strBuf = new byte[256];
        if (HidD_GetProductString(h, strBuf, (uint)strBuf.Length))
        {
            string s = Encoding.Unicode.GetString(strBuf);
            int nul = s.IndexOf('\0');
            if (nul >= 0) s = s[..nul];
            s = s.Trim();
            if (s.Length > 0) productName = s;
        }

        return usagePage != 0 || inputLen > 0 || featureLen > 0;
    }

    private static string? GetDevicePath(IntPtr devInfoSet, ref SP_DEVICE_INTERFACE_DATA ifaceData)
    {
        SetupDiGetDeviceInterfaceDetailW(devInfoSet, ref ifaceData, IntPtr.Zero, 0, out uint reqSize, IntPtr.Zero);
        if (reqSize < 6 || reqSize > 4096) return null;

        IntPtr buf = Marshal.AllocHGlobal((int)reqSize);
        try
        {
            Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
            if (!SetupDiGetDeviceInterfaceDetailW(devInfoSet, ref ifaceData, buf, reqSize, out _, IntPtr.Zero))
                return null;
            return Marshal.PtrToStringUni(IntPtr.Add(buf, 4));
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    // ==================== Win32 P/Invoke 声明 ====================

    private const uint DIGCF_PRESENT = 0x00000002;
    private const uint DIGCF_DEVICEINTERFACE = 0x00000010;
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    private const int ERROR_IO_PENDING = 997;
    private const int HIDP_STATUS_SUCCESS = 0x00110000;

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public int cbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDD_ATTRIBUTES
    {
        public int Size;
        public ushort VendorID;
        public ushort ProductID;
        public ushort VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDP_CAPS
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [DllImport("hid.dll")]
    private static extern void HidD_GetHidGuid(out Guid hidGuid);

    [DllImport("hid.dll")]
    private static extern bool HidD_GetAttributes(SafeFileHandle hidDeviceObject, ref HIDD_ATTRIBUTES attributes);

    [DllImport("hid.dll")]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle hidDeviceObject, out IntPtr preparsedData);

    [DllImport("hid.dll")]
    private static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(IntPtr preparsedData, out HIDP_CAPS capabilities);

    [DllImport("hid.dll")]
    private static extern bool HidD_GetProductString(SafeFileHandle hidDeviceObject, byte[] buffer, uint bufferLength);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(
        IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid,
        uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(
        IntPtr deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData,
        IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize,
        out uint requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition,
        uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(
        SafeFileHandle hFile, IntPtr lpBuffer, uint nNumberOfBytesToWrite,
        out uint lpNumberOfBytesWritten, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(
        SafeFileHandle hFile, IntPtr lpBuffer, uint nNumberOfBytesToRead,
        out uint lpNumberOfBytesRead, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetOverlappedResult(
        SafeFileHandle hFile, IntPtr lpOverlapped,
        out uint lpNumberOfBytesTransferred, bool bWait);

    private const uint IOCTL_HID_SET_FEATURE = 0xB0191;
    private const uint IOCTL_HID_GET_FEATURE = 0xB0192;
    private const uint IOCTL_HID_GET_INPUT_REPORT = 0xB01A2;

    private static bool SetFeatureOverlapped(SafeFileHandle handle, byte[] data, int timeoutMs)
    {
        var copy = new byte[data.Length];
        Array.Copy(data, copy, data.Length);
        return HidControlIoctl(handle, IOCTL_HID_SET_FEATURE, copy, isOutput: false, timeoutMs);
    }

    private static byte[]? GetFeatureOverlapped(SafeFileHandle handle, byte reportId, int length, int timeoutMs)
    {
        var buf = new byte[Math.Max(2, length)];
        buf[0] = reportId;
        return HidControlIoctl(handle, IOCTL_HID_GET_FEATURE, buf, isOutput: true, timeoutMs) ? buf : null;
    }

    private static byte[]? GetInputReportOverlapped(SafeFileHandle handle, byte reportId, int length, int timeoutMs)
    {
        var buf = new byte[Math.Max(2, length)];
        buf[0] = reportId;
        return HidControlIoctl(handle, IOCTL_HID_GET_INPUT_REPORT, buf, isOutput: true, timeoutMs) ? buf : null;
    }

    private static bool HidControlIoctl(SafeFileHandle handle, uint ioctl, byte[] buffer, bool isOutput, int timeoutMs)
    {
        IntPtr mem = Marshal.AllocHGlobal(buffer.Length);
        var ev = new ManualResetEvent(false);
        bool addedRef = false;
        IntPtr ovPtr = IntPtr.Zero;
        try
        {
            ovPtr = AllocOverlapped(ev, out addedRef);
            Marshal.Copy(buffer, 0, mem, buffer.Length);
            bool ok = DeviceIoControl(handle, ioctl, mem, (uint)buffer.Length, mem, (uint)buffer.Length, out _, ovPtr);
            if (!ok)
            {
                if (Marshal.GetLastWin32Error() != ERROR_IO_PENDING) return false;
                if (!ev.WaitOne(timeoutMs))
                {
                    CancelIoEx(handle, ovPtr);
                    if (!ev.WaitOne(1000)) { mem = IntPtr.Zero; ovPtr = IntPtr.Zero; }
                    return false;
                }
                if (!GetOverlappedResult(handle, ovPtr, out _, false))
                    return false;
            }
            if (isOutput) Marshal.Copy(mem, buffer, 0, buffer.Length);
            return true;
        }
        finally
        {
            if (mem != IntPtr.Zero) Marshal.FreeHGlobal(mem);
            if (ovPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(ovPtr);
                if (addedRef) ev.SafeWaitHandle.DangerousRelease();
                ev.Dispose();
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice, uint dwIoControlCode,
        IntPtr lpInBuffer, uint nInBufferSize,
        IntPtr lpOutBuffer, uint nOutBufferSize,
        out uint lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(SafeFileHandle hFile, IntPtr lpOverlapped);
}
