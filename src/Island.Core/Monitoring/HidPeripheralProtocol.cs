using System;
using System.Collections.Generic;

namespace Island.Core.Monitoring;

/// <summary>无线外设 HID 电池状态（对齐 Sapd/HeadsetControl 语义）。</summary>
public enum HidBatteryStatus
{
    Unavailable = 0,
    Available = 1,
    Charging = 2,
}

/// <summary>单次 HID 电池解析结果（Percent 为 -1 表示充电中但固件未回报具体百分比，绝不伪造）。</summary>
public sealed record HidBatteryReading(
    int Percent,
    HidBatteryStatus Status,
    int? VoltageMv = null,
    bool? MicMuted = null)
{
    public bool IsValid => Status != HidBatteryStatus.Unavailable && (Percent is >= 0 and <= 100 || Status == HidBatteryStatus.Charging);
}

/// <summary>无线外设 HID 协议族（参考 Sapd/HeadsetControl 开源协议定义）。</summary>
public enum HidProtocolKind
{
    LogitechHidppVoltage,
    LogitechHidpp20Unified,
    CorsairVoid,
    SteelSeriesArctis7,
    SteelSeriesArctis1,
    SteelSeriesArctis9,
    SteelSeriesArctis7Plus,
    SteelSeriesNova7Discrete,
    SteelSeriesNova7Percent,
    SteelSeriesNova5,
    SteelSeriesNovaPro,
    HyperXCloudFlight,
    HyperXCloud2Wireless,
    HyperXCloudAlphaWireless,
    RazerMouseFeature,
    RazerHeadsetStatus2020,
    RazerHeadsetPa,
    RazerHeadsetBarracuda,
    RazerHeadsetMtk,
    RazerHeadsetV3x,
    RapooGen1,
    AtkHfdKeyboard,
    AtkBytechKeyboard,
    AtkNearlinkMouse,
    AtkHechiMouse,
    AtkYogoKeyboard,
    WobRainyBe,
    WobRainyRdr,
    BeiyinMouseFeature,
    PlayStationDualSense,
    PlayStationDualShock4,
}

/// <summary>单个已验证的 2.4G / USB HID 无线外设协议档案。</summary>
public sealed record HidDeviceProfile(
    ushort VendorId,
    ushort ProductId,
    string DisplayName,
    string DeviceKind,
    HidProtocolKind Protocol,
    ushort UsagePage,
    ushort UsageId,
    byte[] CommandBytes,
    int RequestLength,
    int ResponseLength,
    int CalibrationIndex = 0);

/// <summary>
/// 跨平台 2.4GHz / USB HID 无线外设电量协议表与报文解析器（纯 .NET，零 OS 依赖）。
/// 协议字节、VID/PID 与电压放电曲线参考开源项目 Sapd/HeadsetControl (GPL-3.0 协议研究参考实现)。
/// 支持：Logitech G 系列 / HID++ 2.0、Corsair Void/HS 系列、SteelSeries Arctis/Nova 系列、HyperX Cloud 系列。
/// </summary>
public static class HidPeripheralProtocol
{
    public const ushort VendorLogitech = 0x046D;
    public const ushort VendorSteelSeries = 0x1038;
    public const ushort VendorCorsair = 0x1B1C;
    public const ushort VendorHyperXKingston = 0x0951;
    public const ushort VendorHyperXHp = 0x03F0;
    public const ushort VendorRazer = 0x1532;
    public const ushort VendorRapoo = 0x24AE;
    public const ushort VendorAtk = 0x373B;
    public const ushort VendorVgn = 0x391D;
    public const ushort VendorWobkey = 0x36B0;
    public const ushort VendorMchose = 0x41E4;
    public const ushort VendorEweadnBeiyin = 0x372E;
    public const ushort VendorSony = 0x054C;

    // Logitech 电压放电曲线（mV -> %，降序排列，参考 HeadsetControl logitech_calibrations.hpp）
    private static readonly (int[] Pct, int[] Mv)[] LogitechCalibrations =
    {
        // 0: Default
        (new[] { 100, 50, 30, 20, 5, 0 }, new[] { 4100, 3850, 3780, 3730, 3650, 3300 }),
        // 1: G533
        (new[] { 100, 50, 30, 20, 5, 0 }, new[] { 4200, 3850, 3790, 3750, 3680, 3330 }),
        // 2: G535
        (new[] { 100, 50, 30, 20, 5, 0 }, new[] { 4175, 3817, 3766, 3730, 3664, 3310 }),
        // 3: G633 / G635 / G733 / G933 / G935
        (new[] { 100, 80, 60, 40, 20, 10, 5, 0 }, new[] { 4100, 3950, 3850, 3750, 3650, 3500, 3300, 3150 }),
        // 4: G Pro / G Pro X / G Pro X2
        (new[] { 100, 50, 30, 20, 5, 0 }, new[] { 4150, 3830, 3780, 3740, 3670, 3320 }),
    };

    private static readonly HidDeviceProfile[] Profiles = BuildProfiles();

    public static IReadOnlyList<HidDeviceProfile> AllProfiles => Profiles;

    private static HidDeviceProfile[] BuildProfiles()
    {
        var list = new List<HidDeviceProfile>();

        // 1. Logitech G 系列无线耳机（HID++ 电压协议）
        list.Add(new(VendorLogitech, 0x0A66, "Logitech G533", "headset", HidProtocolKind.LogitechHidppVoltage, 0xFF43, 0x0202, new byte[] { 0x07, 0x01 }, 20, 7, 1));
        list.Add(new(VendorLogitech, 0x0AC4, "Logitech G535", "headset", HidProtocolKind.LogitechHidppVoltage, 0x000C, 0x0001, new byte[] { 0x05, 0x0D }, 20, 7, 2));

        foreach (var (pid, name) in new (ushort, string)[]
        {
            (0x0A5C, "Logitech G633"), (0x0A89, "Logitech G635"),
            (0x0A5B, "Logitech G933"), (0x0A87, "Logitech G935"),
            (0x0AB5, "Logitech G733"), (0x0AFE, "Logitech G733"), (0x0B1F, "Logitech G733"),
        })
        {
            list.Add(new(VendorLogitech, pid, name, "headset", HidProtocolKind.LogitechHidppVoltage, 0xFF43, 0x0202, new byte[] { 0x08, 0x0A }, 20, 7, 3));
        }

        foreach (var (pid, name) in new (ushort, string)[]
        {
            (0x0AA7, "Logitech G PRO"), (0x0AAA, "Logitech G PRO X"), (0x0ABA, "Logitech G PRO X"),
            (0x0AFB, "Logitech G PRO X2"), (0x0AFC, "Logitech G PRO X2"),
        })
        {
            list.Add(new(VendorLogitech, pid, name, "headset", HidProtocolKind.LogitechHidppVoltage, 0xFF43, 0x0202, new byte[] { 0x06, 0x0D }, 20, 7, 4));
        }

        // 2. Corsair Void / Void Pro / Void Elite / HS 系列
        foreach (ushort pid in new ushort[]
        {
            0x1B1C, 0x1B27, 0x0A14, 0x0A16, 0x0A17, 0x0A1D, 0x0A1A,
            0x1B2A, 0x1B23, 0x1B29, 0x0A55, 0x0A51, 0x0A52, 0x0A38,
            0x0A4F, 0x0A2B, 0x0A75, 0x0A56,
        })
        {
            list.Add(new(VendorCorsair, pid, "Corsair Wireless Headset", "headset", HidProtocolKind.CorsairVoid, 0xFFC5, 0x0001, new byte[] { 0xC9, 0x64 }, 2, 5));
        }

        // 3. SteelSeries Arctis Legacy 系列
        foreach (var (pid, name) in new (ushort, string)[]
        {
            (0x1260, "SteelSeries Arctis 7"), (0x12AD, "SteelSeries Arctis 7 (2019)"),
            (0x1252, "SteelSeries Arctis Pro"), (0x1280, "SteelSeries Arctis Pro GameDAC"),
        })
        {
            list.Add(new(VendorSteelSeries, pid, name, "headset", HidProtocolKind.SteelSeriesArctis7, 0xFF43, 0x0202, new byte[] { 0x06, 0x18 }, 31, 8));
        }

        foreach (var (pid, name) in new (ushort, string)[]
        {
            (0x12B3, "SteelSeries Arctis 1"), (0x12B6, "SteelSeries Arctis 1 Xbox"),
            (0x12D7, "SteelSeries Arctis 7X"), (0x12D5, "SteelSeries Arctis 7P"),
        })
        {
            list.Add(new(VendorSteelSeries, pid, name, "headset", HidProtocolKind.SteelSeriesArctis1, 0xFF43, 0x0202, new byte[] { 0x06, 0x12 }, 31, 8));
        }

        foreach (ushort pid in new ushort[] { 0x12C2, 0x12C4 })
        {
            list.Add(new(VendorSteelSeries, pid, "SteelSeries Arctis 9", "headset", HidProtocolKind.SteelSeriesArctis9, 0xFF43, 0x0202, new byte[] { 0x00, 0x20 }, 31, 12));
        }

        // 4. SteelSeries Arctis 7+ & Nova 系列
        foreach (var (pid, name) in new (ushort, string)[]
        {
            (0x220E, "SteelSeries Arctis 7+"), (0x2212, "SteelSeries Arctis 7+ PS5"),
            (0x2216, "SteelSeries Arctis 7+ Xbox"), (0x2236, "SteelSeries Arctis 7+"),
        })
        {
            list.Add(new(VendorSteelSeries, pid, name, "headset", HidProtocolKind.SteelSeriesArctis7Plus, 0xFFC0, 0x0001, new byte[] { 0x00, 0xB0 }, 64, 64));
        }

        foreach (var (pid, name) in new (ushort, string)[]
        {
            (0x2202, "SteelSeries Arctis Nova 7"), (0x2206, "SteelSeries Arctis Nova 7X"),
            (0x220A, "SteelSeries Arctis Nova 7P"), (0x223A, "SteelSeries Arctis Nova 7"),
            (0x227A, "SteelSeries Arctis Nova 7"), (0x22A4, "SteelSeries Arctis Nova 7X"),
        })
        {
            list.Add(new(VendorSteelSeries, pid, name, "headset", HidProtocolKind.SteelSeriesNova7Discrete, 0xFFC0, 0x0001, new byte[] { 0x00, 0xB0 }, 64, 64));
        }

        foreach (var (pid, name) in new (ushort, string)[]
        {
            (0x22A1, "SteelSeries Arctis Nova 7"), (0x227E, "SteelSeries Arctis Nova 7 Gen 2"),
            (0x2258, "SteelSeries Arctis Nova 7X"), (0x229E, "SteelSeries Arctis Nova 7X"),
            (0x22AD, "SteelSeries Arctis Nova 7X"), (0x22A9, "SteelSeries Arctis Nova 7"),
            (0x22A5, "SteelSeries Arctis Nova 7X"), (0x22A7, "SteelSeries Arctis Nova 7P"),
        })
        {
            list.Add(new(VendorSteelSeries, pid, name, "headset", HidProtocolKind.SteelSeriesNova7Percent, 0xFFC0, 0x0001, new byte[] { 0x00, 0xB0 }, 64, 64));
        }

        foreach (var (pid, name) in new (ushort, string)[]
        {
            (0x2232, "SteelSeries Arctis Nova 5"), (0x2253, "SteelSeries Arctis Nova 5X"),
        })
        {
            list.Add(new(VendorSteelSeries, pid, name, "headset", HidProtocolKind.SteelSeriesNova5, 0xFFC0, 0x0001, new byte[] { 0x00, 0xB0 }, 64, 64));
        }

        foreach (var (pid, name) in new (ushort, string)[]
        {
            (0x12E0, "SteelSeries Arctis Nova Pro"), (0x12E5, "SteelSeries Arctis Nova Pro X"),
        })
        {
            list.Add(new(VendorSteelSeries, pid, name, "headset", HidProtocolKind.SteelSeriesNovaPro, 0xFFC0, 0x0001, new byte[] { 0x06, 0xB0 }, 31, 64));
        }

        // 5. HyperX Cloud 系列无线耳机
        foreach (ushort pid in new ushort[] { 0x16C4, 0x1723 })
        {
            list.Add(new(VendorHyperXKingston, pid, "HyperX Cloud Flight", "headset", HidProtocolKind.HyperXCloudFlight, 0, 0, new byte[] { 0x21, 0xFF, 0x05 }, 20, 20));
        }

        foreach (ushort pid in new ushort[] { 0x0696, 0x018B })
        {
            list.Add(new(VendorHyperXHp, pid, "HyperX Cloud II Wireless", "headset", HidProtocolKind.HyperXCloud2Wireless, 0xFF90, 0x0303, new byte[] { 0x06, 0xFF, 0xBB, 0x02 }, 52, 20));
        }

        list.Add(new(VendorHyperXHp, 0x098D, "HyperX Cloud Alpha Wireless", "headset", HidProtocolKind.HyperXCloudAlphaWireless, 0, 0, new byte[] { 0x21, 0xBB, 0x0B }, 31, 31));

        // 6. Razer 无线耳机系列（VID 0x1532）
        foreach (var (pid, name) in new (ushort, string)[] { (0x0528, "Razer BlackShark V2 Pro (2020)"), (0x051C, "Razer Nari") })
        {
            list.Add(new(VendorRazer, pid, name, "headset", HidProtocolKind.RazerHeadsetStatus2020, 0xFF00, 0x0001, BuildRazerStatus2020Request(), 64, 64));
        }
        foreach (var (pid, name) in new (ushort, string)[]
        {
            (0x0555, "Razer BlackShark V2 Pro (2023)"), (0x0556, "Razer BlackShark V2 Pro (2023)"), (0x0583, "Razer BlackShark V2 Pro"),
        })
        {
            list.Add(new(VendorRazer, pid, name, "headset", HidProtocolKind.RazerHeadsetPa, 0xFF00, 0x0001, BuildRazerPaQuery(0x21), 64, 64));
            list.Add(new(VendorRazer, pid, name, "headset", HidProtocolKind.RazerHeadsetPa, 0xFF14, 0x0001, BuildRazerPaQuery(0x21), 64, 64));
        }
        list.Add(new(VendorRazer, 0x053A, "Razer Barracuda Pro", "headset", HidProtocolKind.RazerHeadsetBarracuda, 0xFF00, 0x0000, BuildRazerBarracudaQuery(0x21), 64, 64));
        foreach (var (pid, name, domain, bothPages) in new (ushort, string, byte, bool)[]
        {
            (0x056C, "Razer Kraken V4", 0x80, false),
            (0x0565, "Razer BlackShark V2 HyperSpeed", 0x80, false),
            (0x056E, "Razer BlackShark V2 HyperSpeed", 0x00, false),
            (0x0568, "Razer Kraken V4 Pro", 0x80, true),
            (0x0567, "Razer Kraken V4 Pro", 0x00, true),
            (0x0588, "Razer Kraken Kitty V3 Pro", 0x80, true),
            (0x0587, "Razer Kraken Kitty V3 Pro", 0x00, true),
        })
        {
            byte auxFlag = (byte)(domain | (pid is 0x056C ? 0 : 1));
            list.Add(new(VendorRazer, pid, name, "headset", HidProtocolKind.RazerHeadsetMtk, 0xFF14, 0x0001, BuildRazerMtkQuery(0x21, domain), 64, 64, auxFlag));
            if (bothPages)
                list.Add(new(VendorRazer, pid, name, "headset", HidProtocolKind.RazerHeadsetMtk, 0xFF00, 0x0001, BuildRazerMtkQuery(0x21, domain), 64, 64, auxFlag));
        }
        foreach (var pid in new ushort[] { 0x057D, 0x0A5B })
        {
            list.Add(new(VendorRazer, pid, "Razer BlackShark V3 X HyperSpeed", "headset", HidProtocolKind.RazerHeadsetV3x, 0, 0, BuildRazerV3xRequest(), 64, 64));
        }

        // 7. ATK / VGN 无线键鼠系列（0x373B / 0x391D）
        foreach (ushort pid in new ushort[] { 0x111F, 0x114E, 0x1152, 0x111E, 0x114D, 0x1151, 0x1231 })
        {
            list.Add(new(VendorAtk, pid, "ATK Wireless Keyboard", "keyboard", HidProtocolKind.AtkHfdKeyboard, 0xFF60, 0x0061, new byte[] { 0x00, 0x02, 0x96, 0x24 }, 33, 6));
        }
        foreach (var (vid, pid, name) in new (ushort, ushort, string)[]
        {
            (VendorAtk, 0x1242, "ATK Wireless Keyboard"), (VendorAtk, 0x1244, "ATK Wireless Keyboard"),
            (VendorAtk, 0x124B, "ATK Wireless Keyboard"), (VendorAtk, 0x1255, "ATK RS8 Neo"),
            (VendorVgn, 0x2A03, "VGN V98Pro V4"), (VendorVgn, 0x2A04, "VGN V98Pro V4"),
            (VendorVgn, 0x2A0A, "VGN V98Pro V4 TIMI"), (VendorVgn, 0x2A06, "VGN V87Pro V2"), (VendorVgn, 0x2A08, "VGN V108Pro"),
            (VendorVgn, 0x200B, "VGN V98Pro V4"), (VendorVgn, 0x200C, "VGN V98Pro V4"),
            (VendorVgn, 0x201C, "VGN V98Pro V4 TIMI"), (VendorVgn, 0x2015, "VGN V87Pro V2"), (VendorVgn, 0x2018, "VGN V108Pro"),
        })
        {
            list.Add(new(vid, pid, name, "keyboard", HidProtocolKind.AtkBytechKeyboard, 0xFF60, 0x0061, Array.Empty<byte>(), 64, 64));
        }
        foreach (var (pid, name) in new (ushort, string)[]
        {
            (0x108B, "ATK X1 Nearlink"), (0x108C, "ATK X1 Nearlink"),
            (0x1156, "ATK F1 Nearlink"), (0x1179, "ATK F1 Nearlink"), (0x11B5, "ATK A9 Ultimate Nearlink"),
        })
        {
            list.Add(new(VendorAtk, pid, name, "mouse", HidProtocolKind.AtkNearlinkMouse, 0xFFB2, 0x0001, Array.Empty<byte>(), 64, 10));
        }
        foreach (var (pid, isCable) in new (ushort, bool)[] { (0x1147, true), (0x1148, false), (0x1196, false) })
        {
            list.Add(new(VendorAtk, pid, "ATK A9 PRO MAX", "mouse", HidProtocolKind.AtkHechiMouse, 0xFFA0, 0x0002, new byte[] { 0x0B, 0x13 }, 64, 21, isCable ? 0 : 1));
        }
        foreach (ushort pid in new ushort[] { 0x1200, 0x11FF, 0x119C, 0x119B })
        {
            list.Add(new(VendorAtk, pid, "ATK YOGO 75", "keyboard", HidProtocolKind.AtkYogoKeyboard, 0xFF60, 0x0061, Array.Empty<byte>(), 33, 11));
        }

        // 8. WOBKEY Rainy75 / Rainy98 & PMO / Zen 65 键盘（VID 0x36B0）
        foreach (var (pid, name, isReceiver) in new (ushort, string, bool)[]
        {
            (0x3071, "WOBKEY Rainy75 V2", true), (0x3075, "WOBKEY Rainy75 V2", false),
            (0x3091, "WOBKEY Rainy98", true), (0x3098, "WOBKEY Rainy98", false),
        })
        {
            list.Add(new(VendorWobkey, pid, name, "keyboard", HidProtocolKind.WobRainyBe, 0xFF60, 0x0061, Array.Empty<byte>(), 257, 257, isReceiver ? 1 : 0));
        }
        foreach (var (pid, name) in new (ushort, string)[]
        {
            (0x3004, "PMO Aurora80"), (0x3009, "PMO Wave75"), (0x3025, "WOBKEY Zen 65"),
        })
        {
            list.Add(new(VendorWobkey, pid, name, "keyboard", HidProtocolKind.WobRainyRdr, 0xFF60, 0x0061, Array.Empty<byte>(), 65, 65, 0));
        }

        // 9. MCHOSE G7 Max & EWEADN Beiyin 鼠标（Feature Report 0x03）
        foreach (ushort pid in new ushort[] { 0x1204, 0x1001, 0x1003 })
        {
            list.Add(new(VendorMchose, pid, "MCHOSE G7 MAX", "mouse", HidProtocolKind.BeiyinMouseFeature, 0xFF00, 0x0001, BuildBeiyinRequest(64), 64, 7));
        }
        foreach (ushort pid in new ushort[] { 0x1026, 0x1027, 0x1029, 0x103D, 0x105E, 0x106E, 0x107B, 0x107C, 0x108A, 0x108D, 0x101F, 0x1020, 0x104F })
        {
            list.Add(new(VendorEweadnBeiyin, pid, "EWEADN Wireless Mouse", "mouse", HidProtocolKind.BeiyinMouseFeature, 0xFF00, 0x0001, BuildBeiyinRequest(64), 64, 7));
        }

        // 10. PlayStation DualSense & DualShock 4 手柄（VID 0x054C，Passive Input Report）
        foreach (var (pid, name, proto) in new (ushort, string, HidProtocolKind)[]
        {
            (0x0CE6, "PlayStation DualSense", HidProtocolKind.PlayStationDualSense),
            (0x0DF2, "PlayStation DualSense Edge", HidProtocolKind.PlayStationDualSense),
            (0x05C4, "PlayStation DualShock 4", HidProtocolKind.PlayStationDualShock4),
            (0x09CC, "PlayStation DualShock 4 V2", HidProtocolKind.PlayStationDualShock4),
            (0x0BA0, "PlayStation DualShock 4 USB", HidProtocolKind.PlayStationDualShock4),
        })
        {
            list.Add(new(VendorSony, pid, name, "gamepad", proto, 0x0001, 0x0005, Array.Empty<byte>(), 64, 64));
        }

        return list.ToArray();
    }

    /// <summary>按 VID/PID 与 UsagePage/UsageId 匹配精确外设协议（UsagePage=0 表示通配）。</summary>
    public static HidDeviceProfile? FindProfile(ushort vendorId, ushort productId, ushort usagePage, ushort usageId)
    {
        foreach (var p in Profiles)
        {
            if (p.VendorId != vendorId || p.ProductId != productId) continue;
            if (p.UsagePage != 0 && p.UsagePage != usagePage) continue;
            if (p.UsageId != 0 && p.UsageId != usageId) continue;
            return p;
        }
        return null;
    }

    /// <summary>判断是否为 Logitech HID++ 2.0 通用接收器/无线键鼠接口（VID 0x046D, UsagePage 0xFF00, Usage 1/2）。</summary>
    public static bool IsLogitechHidpp20Interface(ushort vendorId, ushort usagePage, ushort usageId)
        => vendorId == VendorLogitech && usagePage == 0xFF00 && (usageId == 0x0001 || usageId == 0x0002);

    /// <summary>
    /// 快速路径预筛：Windows HID 设备路径恒含 `vid_XXXX`。
    /// 在调用 CreateFileW / HidD_GetPreparsedData 之前先做纯内存字符串匹配，可跳过 95%+ 无关系统 HID 节点，大幅降低 CPU 与内核态切换开销。
    /// </summary>
    public static bool IsSupportedVendorInPath(string? devicePath)
    {
        if (string.IsNullOrEmpty(devicePath)) return false;
        return devicePath.Contains("vid_046d", StringComparison.OrdinalIgnoreCase)
            || devicePath.Contains("vid_1038", StringComparison.OrdinalIgnoreCase)
            || devicePath.Contains("vid_1b1c", StringComparison.OrdinalIgnoreCase)
            || devicePath.Contains("vid_0951", StringComparison.OrdinalIgnoreCase)
            || devicePath.Contains("vid_03f0", StringComparison.OrdinalIgnoreCase)
            || devicePath.Contains("vid_1532", StringComparison.OrdinalIgnoreCase)
            || devicePath.Contains("vid_24ae", StringComparison.OrdinalIgnoreCase)
            || devicePath.Contains("vid_373b", StringComparison.OrdinalIgnoreCase)
            || devicePath.Contains("vid_391d", StringComparison.OrdinalIgnoreCase)
            || devicePath.Contains("vid_36b0", StringComparison.OrdinalIgnoreCase)
            || devicePath.Contains("vid_41e4", StringComparison.OrdinalIgnoreCase)
            || devicePath.Contains("vid_372e", StringComparison.OrdinalIgnoreCase)
            || devicePath.Contains("vid_054c", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>构造发送给设备的完整 HID 请求报文（自动填充目标长度）。</summary>
    public static byte[] BuildRequest(HidDeviceProfile profile, int outputReportLength = 0)
    {
        int len = Math.Max(profile.RequestLength, outputReportLength);
        var buf = new byte[len];
        if (profile.Protocol == HidProtocolKind.LogitechHidppVoltage)
        {
            buf[0] = 0x11; // HIDPP_LONG_MESSAGE
            buf[1] = 0xFF; // HIDPP_DEVICE_RECEIVER
            Array.Copy(profile.CommandBytes, 0, buf, 2, Math.Min(profile.CommandBytes.Length, len - 2));
        }
        else
        {
            Array.Copy(profile.CommandBytes, 0, buf, 0, Math.Min(profile.CommandBytes.Length, len));
        }
        return buf;
    }

    /// <summary>构造 HID++ 2.0 请求帧（ReportId 0x11 长帧，20 字节）。</summary>
    public static byte[] BuildHidpp20LongRequest(byte deviceIndex, byte featureIndex, byte functionAndSwId, byte p0 = 0, byte p1 = 0, int outputReportLength = 20)
    {
        int len = Math.Max(20, outputReportLength);
        var buf = new byte[len];
        buf[0] = 0x11;
        buf[1] = deviceIndex;
        buf[2] = featureIndex;
        buf[3] = functionAndSwId;
        buf[4] = p0;
        buf[5] = p1;
        return buf;
    }

    /// <summary>解析单包响应协议（Logitech HID++ 电压 / Corsair Void / SteelSeries 全系 / HyperX Cloud Flight）。</summary>
    public static HidBatteryReading ParseSingleResponse(HidDeviceProfile profile, ReadOnlySpan<byte> response)
    {
        return profile.Protocol switch
        {
            HidProtocolKind.LogitechHidppVoltage => ParseLogitechHidppVoltage(response, profile.CalibrationIndex),
            HidProtocolKind.CorsairVoid => ParseCorsairVoid(response),
            HidProtocolKind.SteelSeriesArctis7 => ParseSteelSeriesDirect(response, batteryByte: 2, statusByte: -1, offlineVal: 0, chargingVal: 0xFF, min: 0, max: 100),
            HidProtocolKind.SteelSeriesArctis1 => ParseSteelSeriesDirect(response, batteryByte: 3, statusByte: 2, offlineVal: 0x01, chargingVal: 0xFF, min: 0, max: 100),
            HidProtocolKind.SteelSeriesArctis9 => ParseSteelSeriesDirect(response, batteryByte: 3, statusByte: 4, offlineVal: 0xFF, chargingVal: 0x01, min: 0x64, max: 0x9A),
            HidProtocolKind.SteelSeriesArctis7Plus => ParseSteelSeriesNova(response, offlineByte: 1, offlineVal: 0x01, chargingByte: 3, chargingVal1: 0x01, chargingVal2: 0x01, batteryByte: 2, maxRaw: 4),
            HidProtocolKind.SteelSeriesNova7Discrete => ParseSteelSeriesNova(response, offlineByte: 3, offlineVal: 0x00, chargingByte: 3, chargingVal1: 0x01, chargingVal2: 0x02, batteryByte: 2, maxRaw: 4),
            HidProtocolKind.SteelSeriesNova7Percent => ParseSteelSeriesNova(response, offlineByte: 3, offlineVal: 0x00, chargingByte: 3, chargingVal1: 0x01, chargingVal2: 0x02, batteryByte: 2, maxRaw: 100),
            HidProtocolKind.SteelSeriesNova5 => ParseSteelSeriesNova(response, offlineByte: 1, offlineVal: 0x02, chargingByte: 4, chargingVal1: 0x01, chargingVal2: 0x01, batteryByte: 3, maxRaw: 100),
            HidProtocolKind.SteelSeriesNovaPro => ParseSteelSeriesNovaPro(response),
            HidProtocolKind.HyperXCloudFlight => ParseHyperXCloudFlight(response),
            _ => new HidBatteryReading(-1, HidBatteryStatus.Unavailable),
        };
    }

    public static HidBatteryReading ParseLogitechHidppVoltage(ReadOnlySpan<byte> response, int calibrationIndex = 0)
    {
        if (response.Length < 7) return new(-1, HidBatteryStatus.Unavailable);
        if (response[2] == 0xFF) return new(-1, HidBatteryStatus.Unavailable); // 设备离线

        int voltageMv = (response[4] << 8) | response[5];
        var (pcts, mvs) = LogitechCalibrations[Math.Clamp(calibrationIndex, 0, LogitechCalibrations.Length - 1)];
        if (voltageMv < mvs[^1]) return new(-1, HidBatteryStatus.Unavailable, voltageMv);

        var status = response[6] == 0x03 ? HidBatteryStatus.Charging : HidBatteryStatus.Available;
        int pct = InterpolateVoltage(pcts, mvs, voltageMv);
        return new(pct, status, voltageMv);
    }

    public static HidBatteryReading ParseCorsairVoid(ReadOnlySpan<byte> response)
    {
        if (response.Length < 5) return new(-1, HidBatteryStatus.Unavailable);
        byte st = response[4];
        if (st == 0) return new(-1, HidBatteryStatus.Unavailable);

        bool charging = st is 4 or 5;
        if (st is not (1 or 2 or 4 or 5)) return new(-1, HidBatteryStatus.Unavailable);

        byte raw = response[2];
        bool micUp = (raw & 0x80) != 0;
        int pct = Math.Clamp(raw & 0x7F, 0, 100);
        return new(pct, charging ? HidBatteryStatus.Charging : HidBatteryStatus.Available, MicMuted: micUp);
    }

    public static HidBatteryReading ParseSteelSeriesDirect(
        ReadOnlySpan<byte> response, int batteryByte, int statusByte,
        byte offlineVal, byte chargingVal, int min, int max)
    {
        if (batteryByte < 0 || batteryByte >= response.Length)
            return new(-1, HidBatteryStatus.Unavailable);
        if (statusByte >= 0 && statusByte < response.Length && response[statusByte] == offlineVal)
            return new(-1, HidBatteryStatus.Unavailable);

        var status = (statusByte >= 0 && statusByte < response.Length && response[statusByte] == chargingVal)
            ? HidBatteryStatus.Charging
            : HidBatteryStatus.Available;

        int pct = MapRange(response[batteryByte], min, max, 0, 100);
        return new(pct, status);
    }

    public static HidBatteryReading ParseSteelSeriesNova(
        ReadOnlySpan<byte> response, int offlineByte, byte offlineVal,
        int chargingByte, byte chargingVal1, byte chargingVal2,
        int batteryByte, int maxRaw)
    {
        int need = Math.Max(Math.Max(offlineByte, chargingByte), batteryByte) + 1;
        if (response.Length < need) return new(-1, HidBatteryStatus.Unavailable);
        if (response[offlineByte] == offlineVal) return new(-1, HidBatteryStatus.Unavailable);

        byte ch = response[chargingByte];
        var status = (ch == chargingVal1 || ch == chargingVal2) ? HidBatteryStatus.Charging : HidBatteryStatus.Available;
        int pct = maxRaw == 100 ? Math.Clamp((int)response[batteryByte], 0, 100) : MapRange(response[batteryByte], 0, maxRaw, 0, 100);
        return new(pct, status);
    }

    public static HidBatteryReading ParseSteelSeriesNovaPro(ReadOnlySpan<byte> response)
    {
        if (response.Length < 16) return new(-1, HidBatteryStatus.Unavailable);
        byte st = response[15];
        if (st == 0x01) return new(-1, HidBatteryStatus.Unavailable);
        var status = st == 0x02 ? HidBatteryStatus.Charging : HidBatteryStatus.Available;
        int pct = MapRange(response[6], 0, 8, 0, 100);
        return new(pct, status);
    }

    public static HidBatteryReading ParseHyperXCloudFlight(ReadOnlySpan<byte> response)
    {
        if (response.Length < 15) return new(-1, HidBatteryStatus.Unavailable);
        int voltage = (response[3] << 8) | response[4];
        if (voltage == 0) return new(-1, HidBatteryStatus.Unavailable);
        if (voltage > 0x100B) return new(-1, HidBatteryStatus.Charging, voltage);

        double est;
        if (voltage <= 3648)
            est = 0.00125 * voltage;
        else if (voltage > 3975)
            est = 100.0;
        else
        {
            double v = voltage;
            est = 0.00000002547505 * Math.Pow(v, 4) - 0.0003900299 * Math.Pow(v, 3)
                + 2.238321 * Math.Pow(v, 2) - 5706.256 * v + 5452299.0;
        }
        return new(Math.Clamp((int)Math.Round(est), 0, 100), HidBatteryStatus.Available, voltage);
    }

    public static HidBatteryReading ParseHyperXCloud2Wireless(ReadOnlySpan<byte> levelResp, ReadOnlySpan<byte> chargingResp)
    {
        if (levelResp.Length < 8 || chargingResp.Length < 5) return new(-1, HidBatteryStatus.Unavailable);
        if (levelResp[0] != 0x06 || levelResp[1] != 0xFF || levelResp[2] != 0xBB || levelResp[3] != 0x02)
            return new(-1, HidBatteryStatus.Unavailable);
        int pct = Math.Clamp((int)levelResp[7], 0, 100);
        int mv = (levelResp[5] << 8) | levelResp[6];
        bool charging = chargingResp[4] == 0x01;
        return new(pct, charging ? HidBatteryStatus.Charging : HidBatteryStatus.Available, mv > 0 ? mv : null);
    }

    public static HidBatteryReading ParseHyperXCloudAlpha(ReadOnlySpan<byte> connResp, ReadOnlySpan<byte> chargeResp, ReadOnlySpan<byte> batResp)
    {
        if (connResp.Length < 4 || connResp[3] == 0x01) return new(-1, HidBatteryStatus.Unavailable);
        if (chargeResp.Length >= 4 && chargeResp[3] == 0x01) return new(-1, HidBatteryStatus.Charging);
        if (batResp.Length < 4) return new(-1, HidBatteryStatus.Unavailable);
        return new(Math.Clamp((int)batResp[3], 0, 100), HidBatteryStatus.Available);
    }

    /// <summary>
    /// 解析 Logitech HID++ 2.0 通用电池响应：
    ///  - Feature 0x1004 (Unified Battery, func 0x10): resp[4]=soc(0..100), resp[6]=status (0=discharging, 1=recharging, 2=almost full, 3=full)
    ///  - Feature 0x1000 (Battery Status, func 0x00): resp[4]=level(0..100), resp[6]=status (0=discharging, 1=recharging, 2=almost full, 3=full)
    /// </summary>
    public static HidBatteryReading ParseLogitechHidpp20Battery(ReadOnlySpan<byte> response, bool isUnifiedBattery)
    {
        if (response.Length < 7) return new(-1, HidBatteryStatus.Unavailable);
        if (response[2] == 0xFF || response[2] == 0x8F) return new(-1, HidBatteryStatus.Unavailable);
        int pct = response[4];
        if (pct > 100) return new(-1, HidBatteryStatus.Unavailable);
        byte st = response[6];
        bool charging = st is 1 or 2 or 3;
        return new(pct, charging ? HidBatteryStatus.Charging : HidBatteryStatus.Available);
    }

    /// <summary>分段线性插值将电压（mV，降序表）映射为 0..100 电量百分比。</summary>
    public static int InterpolateVoltage(int[] percentages, int[] voltagesMv, int mv)
    {
        if (percentages.Length == 0 || percentages.Length != voltagesMv.Length) return 0;
        if (mv >= voltagesMv[0]) return percentages[0];
        if (mv <= voltagesMv[^1]) return percentages[^1];

        for (int i = 0; i < voltagesMv.Length - 1; i++)
        {
            int vHi = voltagesMv[i];
            int vLo = voltagesMv[i + 1];
            if (mv <= vHi && mv >= vLo && vHi > vLo)
            {
                double t = (double)(mv - vLo) / (vHi - vLo);
                double p = percentages[i + 1] + t * (percentages[i] - percentages[i + 1]);
                return Math.Clamp((int)Math.Round(p), 0, 100);
            }
        }
        return 0;
    }

    public static int MapRange(int value, int inMin, int inMax, int outMin, int outMax)
    {
        if (inMax <= inMin) return outMin;
        double ratio = (double)(value - inMin) / (inMax - inMin);
        int mapped = (int)Math.Round(outMin + ratio * (outMax - outMin));
        return Math.Clamp(mapped, Math.Min(outMin, outMax), Math.Max(outMin, outMax));
    }

    // ==================== Razer 无线键鼠 90 字节 Feature Report ====================

    public sealed record RazerModelProfile(
        ushort ProductId, string DisplayName, byte TransactionId, int InterfaceIndex, int WaitMicroseconds, bool SupportsCharging, string DeviceKind);

    private static readonly RazerModelProfile[] RazerCatalog =
    {
        new(0x001F, "Razer Naga Epic", 0xFF, 0, 600, true, "mouse"),
        new(0x0024, "Razer Mamba 2012", 0xFF, 0, 600, true, "mouse"),
        new(0x0025, "Razer Mamba 2012", 0xFF, 0, 600, true, "mouse"),
        new(0x0032, "Razer Ouroboros", 0xFF, 0, 600, true, "mouse"),
        new(0x0059, "Razer Lancehead", 0x3F, 0, 600, true, "mouse"),
        new(0x005A, "Razer Lancehead", 0x3F, 0, 600, true, "mouse"),
        new(0x0062, "Razer Atheris", 0x1F, 0, 400_000, false, "mouse"),
        new(0x006F, "Razer Lancehead Wireless", 0x1F, 0, 31_000, true, "mouse"),
        new(0x0070, "Razer Lancehead Wireless", 0x1F, 0, 31_000, true, "mouse"),
        new(0x0072, "Razer Mamba Wireless", 0x3F, 0, 31_000, true, "mouse"),
        new(0x0073, "Razer Mamba Wireless", 0x3F, 0, 31_000, true, "mouse"),
        new(0x0077, "Razer Pro Click", 0x1F, 0, 31_000, true, "mouse"),
        new(0x007A, "Razer Viper Ultimate", 0xFF, 0, 59_900, true, "mouse"),
        new(0x007B, "Razer Viper Ultimate", 0xFF, 0, 59_900, true, "mouse"),
        new(0x007C, "Razer DeathAdder V2 Pro", 0x3F, 0, 59_900, true, "mouse"),
        new(0x007D, "Razer DeathAdder V2 Pro", 0x3F, 0, 59_900, true, "mouse"),
        new(0x0080, "Razer Pro Click", 0x1F, 0, 31_000, true, "mouse"),
        new(0x0083, "Razer Basilisk X HyperSpeed", 0xFF, 0, 31_000, false, "mouse"),
        new(0x0086, "Razer Basilisk Ultimate", 0x1F, 0, 31_000, true, "mouse"),
        new(0x0088, "Razer Basilisk Ultimate", 0x1F, 0, 31_000, true, "mouse"),
        new(0x008F, "Razer Naga Pro", 0x1F, 0, 600, true, "mouse"),
        new(0x0090, "Razer Naga Pro", 0x1F, 0, 31_000, true, "mouse"),
        new(0x0094, "Razer Orochi V2", 0x1F, 0, 400_000, false, "mouse"),
        new(0x0095, "Razer Orochi V2", 0x1F, 0, 400_000, false, "mouse"),
        new(0x00E0, "Razer Orochi V2", 0x1F, 0, 400_000, false, "mouse"),
        new(0x009A, "Razer Pro Click Mini", 0x1F, 0, 31_000, true, "mouse"),
        new(0x009C, "Razer DeathAdder V2 X HyperSpeed", 0x1F, 0, 31_000, false, "mouse"),
        new(0x009E, "Razer Viper Mini SE", 0x1F, 0, 59_900, true, "mouse"),
        new(0x009F, "Razer Viper Mini SE", 0x1F, 0, 59_900, true, "mouse"),
        new(0x00A4, "Razer Mouse Dock Pro", 0x1F, -1, 31_000, true, "mouse"),
        new(0x00A5, "Razer Viper V2 Pro", 0x1F, 0, 31_000, true, "mouse"),
        new(0x00A6, "Razer Viper V2 Pro", 0x1F, 0, 31_000, true, "mouse"),
        new(0x00A7, "Razer Naga V2 Pro", 0x1F, 0, 31_000, true, "mouse"),
        new(0x00A8, "Razer Naga V2 Pro", 0x1F, 0, 31_000, true, "mouse"),
        new(0x00AA, "Razer Basilisk V3 Pro", 0x1F, 0, 31_000, true, "mouse"),
        new(0x00AB, "Razer Basilisk V3 Pro", 0x1F, 0, 31_000, true, "mouse"),
        new(0x00AF, "Razer Cobra Pro", 0x1F, 0, 31_000, true, "mouse"),
        new(0x00B0, "Razer Cobra Pro", 0x1F, 0, 31_000, true, "mouse"),
        new(0x00B3, "Razer HyperPolling Wireless Dongle", 0x1F, 0, 59_900, true, "mouse"),
        new(0x00B4, "Razer Naga V2 HyperSpeed", 0x1F, 0, 31_000, false, "mouse"),
        new(0x00B6, "Razer DeathAdder V3 Pro", 0x1F, 0, 31_000, true, "mouse"),
        new(0x00B7, "Razer DeathAdder V3 Pro", 0x1F, 0, 31_000, true, "mouse"),
        new(0x00B8, "Razer Viper V3 HyperSpeed", 0x1F, 0, 59_900, false, "mouse"),
        new(0x00B9, "Razer Basilisk V3 X HyperSpeed", 0x1F, 0, 31_000, false, "mouse"),
        new(0x00BE, "Razer DeathAdder V4 Pro", 0x1F, 0, 31_000, true, "mouse"),
        new(0x00BF, "Razer DeathAdder V4 Pro", 0x1F, 0, 31_000, true, "mouse"),
        new(0x00C0, "Razer Viper V3 Pro", 0x1F, 0, 31_000, true, "mouse"),
        new(0x00C1, "Razer Viper V3 Pro", 0x1F, 0, 59_900, true, "mouse"),
        new(0x00C2, "Razer DeathAdder V3 Pro", 0x1F, 0, 31_000, true, "mouse"),
        new(0x00C3, "Razer DeathAdder V3 Pro", 0x1F, 0, 31_000, true, "mouse"),
        new(0x00C4, "Razer DeathAdder V3 HyperSpeed", 0x1F, 0, 31_000, true, "mouse"),
        new(0x00C5, "Razer DeathAdder V3 HyperSpeed", 0x1F, 0, 31_000, true, "mouse"),
        new(0x00C7, "Razer Pro Click V2 Vertical", 0x1F, 0, 31_000, true, "mouse"),
        new(0x00C8, "Razer Pro Click V2 Vertical", 0x1F, 0, 31_000, true, "mouse"),
        new(0x00CC, "Razer Basilisk V3 Pro 35K", 0x1F, 0, 31_000, true, "mouse"),
        new(0x00CD, "Razer Basilisk V3 Pro 35K", 0x1F, 0, 31_000, true, "mouse"),
        new(0x00D0, "Razer Pro Click V2", 0x1F, 0, 31_000, true, "mouse"),
        new(0x00D1, "Razer Pro Click V2", 0x1F, 0, 31_000, true, "mouse"),
        new(0x00D3, "Razer Basilisk Mobile", 0x1F, 0, 31_000, false, "mouse"),
        new(0x00D4, "Razer Basilisk Mobile", 0x1F, 0, 31_000, false, "mouse"),
        new(0x00DA, "Razer Cobra HyperSpeed", 0x1F, 0, 31_000, true, "mouse"),
        new(0x00DB, "Razer Cobra HyperSpeed", 0x1F, 0, 31_000, true, "mouse"),
        new(0x00DE, "Razer Viper V3 Pro SE", 0x1F, 0, 31_000, true, "mouse"),
        new(0x00DF, "Razer Viper V3 Pro SE", 0x1F, 0, 59_900, true, "mouse"),
        new(0x00E2, "Razer Basilisk V4 Pro", 0x1F, 3, 59_900, true, "mouse"),
        new(0x00E3, "Razer Basilisk V4 Pro", 0x1F, 3, 59_900, true, "mouse"),
        new(0x00E5, "Razer Viper V4 Pro", 0x1F, 3, 59_900, true, "mouse"),
        new(0x00E6, "Razer Viper V4 Pro", 0x1F, 3, 59_900, true, "mouse"),
        new(0x0258, "Razer BlackWidow V3 Mini HyperSpeed", 0x1F, 3, 31_000, true, "keyboard"),
        new(0x025A, "Razer BlackWidow V3 Pro", 0x3F, 2, 31_000, true, "keyboard"),
        new(0x025C, "Razer BlackWidow V3 Pro", 0x9F, 2, 31_000, true, "keyboard"),
        new(0x0271, "Razer BlackWidow V3 Mini HyperSpeed", 0x9F, 3, 31_000, true, "keyboard"),
        new(0x027B, "Razer Pro Type Ultra", 0x9F, -1, 31_000, true, "keyboard"),
        new(0x0290, "Razer DeathStalker V2 Pro", 0x9F, 2, 31_000, true, "keyboard"),
        new(0x0292, "Razer DeathStalker V2 Pro", 0x1F, 3, 31_000, true, "keyboard"),
        new(0x0296, "Razer DeathStalker V2 Pro TKL", 0x9F, 2, 31_000, true, "keyboard"),
        new(0x0298, "Razer DeathStalker V2 Pro TKL", 0x1F, 3, 31_000, true, "keyboard"),
        new(0x02B9, "Razer BlackWidow V4 Mini HyperSpeed", 0x1F, 3, 31_000, true, "keyboard"),
        new(0x02BA, "Razer BlackWidow V4 Mini HyperSpeed", 0x9F, 3, 31_000, true, "keyboard"),
        new(0x02CD, "Razer Joro", 0x1F, 3, 31_000, true, "keyboard"),
        new(0x02D5, "Razer BlackWidow V4 TKL HyperSpeed", 0x9F, 2, 31_000, true, "keyboard"),
        new(0x02D7, "Razer BlackWidow V4 TKL HyperSpeed", 0x1F, 3, 31_000, true, "keyboard"),
    };

    public static RazerModelProfile? FindRazerModel(ushort vendorId, ushort productId)
        => vendorId == VendorRazer ? Array.Find(RazerCatalog, m => m.ProductId == productId) : null;

    public static byte RazerChecksum(ReadOnlySpan<byte> packet90)
    {
        if (packet90.Length < 89) return 0;
        byte crc = 0;
        for (int i = 2; i < 88; i++) crc ^= packet90[i];
        return crc;
    }

    public static byte[] BuildRazerFeatureRequest(byte transactionId, byte cmdClass, byte cmdId, byte cmdSize = 0x02)
    {
        var bytes = new byte[90];
        bytes[1] = transactionId;
        bytes[5] = cmdSize;
        bytes[6] = cmdClass;
        bytes[7] = cmdId;
        bytes[88] = RazerChecksum(bytes);
        return bytes;
    }

    /// <summary>解析 Razer 90 字节回复包，返回 (status, value)；校验失败或包不匹配返回 null。</summary>
    public static (byte Status, byte Value)? ParseRazerReply(ReadOnlySpan<byte> packet90, byte cmdClass, byte cmdId)
    {
        if (packet90.Length != 90) return null;
        if (RazerChecksum(packet90) != packet90[88]) return null;
        if (packet90[6] != cmdClass || packet90[7] != cmdId) return null;
        return (packet90[0], packet90[9]);
    }

    public static HidBatteryReading ParseRazerMouseBattery(byte rawBattery, bool charging)
    {
        int pct = Math.Clamp(rawBattery * 100 / 255, 0, 100);
        return new(pct, charging ? HidBatteryStatus.Charging : HidBatteryStatus.Available);
    }

    // ==================== Razer 无线耳机 ====================

    private static readonly byte[] RazerStatusPrefix = { 0xFF, 0x0F, 0x05, 0xFE, 0x12, 0x04, 0x1F, 0x08, 0x05 };
    private static readonly byte[] RazerStalePrefix = { 0xFF, 0x01, 0x00, 0xFE, 0x12, 0x04, 0x1F, 0x08, 0x05 };

    public static byte[] BuildRazerStatus2020Request()
        => Pad(new byte[] { 0xFF, 0x0A, 0x00, 0xFD, 0x04, 0x12, 0xF1, 0x02, 0x05 }, 64);

    public static HidBatteryReading ParseRazerStatus2020(ReadOnlySpan<byte> response, out bool isStale)
    {
        isStale = response.Length >= RazerStalePrefix.Length && response[..RazerStalePrefix.Length].SequenceEqual(RazerStalePrefix);
        if (isStale || response.Length < 15 || !response[..RazerStatusPrefix.Length].SequenceEqual(RazerStatusPrefix))
            return new(-1, HidBatteryStatus.Unavailable);
        int mv = (response[12] << 8) | response[13];
        if (mv == 0) return new(-1, HidBatteryStatus.Unavailable);
        if (response[11] == 0x09) return new(-1, HidBatteryStatus.Charging, mv);
        int pct = response[14];
        return pct is > 0 and <= 100 ? new(pct, HidBatteryStatus.Available, mv) : new(-1, HidBatteryStatus.Unavailable);
    }

    public static byte[] BuildRazerPaRemote(bool on)
        => Pad(new byte[] { 0x02, 0x80, 0x07, 0x00, 0x00, 0x50, 0x41, 0x0E, 0x00, 0x02, 0xE1, on ? (byte)1 : (byte)0 }, 64);

    public static byte[] BuildRazerPaQuery(byte command)
        => Pad(new byte[] { 0x02, 0x80, 0x08, 0x00, 0x00, 0x50, 0x41, 0x08, 0x00, 0x03, command }, 64);

    public static HidBatteryReading ParseRazerPaBattery(ReadOnlySpan<byte> r)
    {
        if (r.Length >= 16 && r[0] == 0x02 && r[2] == 0x50 && r[3] == 0x49 && r[12] == 0x21 && r[13] == 0x01 && r[14] >= 1 && r[15] is > 0 and <= 100)
            return new(r[15], HidBatteryStatus.Available);
        return new(-1, HidBatteryStatus.Unavailable);
    }

    public static bool? ParseRazerPaCharging(ReadOnlySpan<byte> r)
        => r.Length >= 16 && r[0] == 0x02 && r[2] == 0x50 && r[3] == 0x49 && r[12] == 0x2A && r[13] == 0x01 && r[14] >= 1 ? r[15] != 0 : null;

    public static byte[] BuildRazerBarracudaRemote(bool on)
        => Pad(new byte[] { 0x01, 0x80, 0x07, 0x50, 0x41, 0x0E, 0x08, 0x02, 0xE1, on ? (byte)1 : (byte)0 }, 64);

    public static byte[] BuildRazerBarracudaQuery(byte command)
        => Pad(new byte[] { 0x01, 0x80, 0x08, 0x50, 0x41, 0x08, 0x08, 0x03, command }, 64);

    public static HidBatteryReading ParseRazerBarracudaBattery(ReadOnlySpan<byte> r)
    {
        if (r.Length >= 17 && r[0] == 0x01 && r[3] == 0x50 && r[4] == 0x49 && r[13] == 0x21 && r[14] is 0x01 or 0x02 && r[15] is > 0 and <= 32 && r[16] is > 0 and <= 100)
            return new(r[16], HidBatteryStatus.Available);
        return new(-1, HidBatteryStatus.Unavailable);
    }

    public static bool? ParseRazerBarracudaCharging(ReadOnlySpan<byte> r)
        => r.Length >= 17 && r[0] == 0x01 && r[3] == 0x50 && r[4] == 0x49 && r[13] == 0x2A && r[14] is 0x01 or 0x02 && r[15] is > 0 and <= 32 ? r[16] != 0 : null;

    private static byte XorSlice(ReadOnlySpan<byte> data, int from, int toInclusive)
    {
        byte xor = 0;
        for (int i = from; i <= toInclusive; i++) xor ^= data[i];
        return xor;
    }

    public static byte[] BuildRazerMtkQuery(byte command, byte domain = 0x80)
    {
        var frame = Pad(new byte[] { 0x02, 0x00, 0x60, 0x00, 0x00, 0x00, 0x04, 0x00, 0x00, domain, command }, 64);
        frame[62] = XorSlice(frame, 0, 61);
        return frame;
    }

    private static bool CheckRazerMtk(ReadOnlySpan<byte> r, byte command, byte domain)
    {
        if (r.Length != 64 || r[0] != 0x02 || r[1] != 0x02 || (r[2] & 0xE0) != 0x60 || r[8] != 0x80
            || (r[9] != domain && !(domain == 0x00 && r[9] == 0x80))
            || r[10] != command || r[11] is not (0x01 or 0x02) || r[12] is < 1 or > 48)
            return false;
        byte xor1To61 = XorSlice(r, 1, 61);
        return xor1To61 == r[62] || (byte)(xor1To61 ^ r[0]) == r[62];
    }

    public static HidBatteryReading ParseRazerMtkBattery(ReadOnlySpan<byte> r, byte domain = 0x80)
        => CheckRazerMtk(r, 0x21, domain) && r[13] is > 0 and <= 100
            ? new(r[13], HidBatteryStatus.Available)
            : new(-1, HidBatteryStatus.Unavailable);

    public static bool? ParseRazerMtkCharging(ReadOnlySpan<byte> r, byte domain = 0x80)
        => CheckRazerMtk(r, 0x2A, domain) ? r[13] != 0 : null;

    public static byte[] BuildRazerV3xRequest()
    {
        var frame = Pad(new byte[] { 0x07, 0x00, 0x03, 0x00, 0x00, 0x00, 0x02, 0x07, 0x80, 0x00 }, 64);
        frame[62] = XorSlice(frame, 3, 60);
        return frame;
    }

    public static HidBatteryReading ParseRazerV3xBattery(ReadOnlySpan<byte> r)
        => r.Length >= 63 && r[0] == 0x07 && r[6] == 0x02 && r[7] == 0x07 && r[8] == 0x80
            && r[10] is > 0 and <= 100 && XorSlice(r, 3, 60) == r[62]
            ? new(r[10], HidBatteryStatus.Available)
            : new(-1, HidBatteryStatus.Unavailable);

    // ==================== Rapoo (VID 0x24AE) 0xBA ====================

    public static bool IsRapooQueryInterface(ushort vendorId, ushort productId, ushort usagePage, ushort usage, int outputLength)
        => vendorId == VendorRapoo && outputLength >= 8
            && (productId is 0x1231 or 0x4431 || (usagePage >= 0xFF00 && usage == 0x000E));

    public static byte[] BuildRapooGen1Request(bool cable = false, int outputLength = 32)
    {
        var frame = new byte[Math.Max(8, outputLength)];
        frame[0] = 0xBA;
        frame[1] = (byte)(cable ? 0xFF : 0xA5);
        frame[2] = 0xAA;
        return frame;
    }

    public static bool? ParseRapooGen1Status(ReadOnlySpan<byte> reply)
    {
        int at = reply.Length > 1 && reply[0] == 0xBA ? 1 : 0;
        return reply.Length > at ? reply[at] == 0x01 : null;
    }

    public static HidBatteryReading ParseRapooGen1Battery(ReadOnlySpan<byte> reply)
    {
        int at = reply.Length > 1 && reply[0] == 0xBA ? 1 : 0;
        if (reply.Length < at + 3 || reply[at] != 0x01 || reply[at + 1] is not (1 or 2))
            return new(-1, HidBatteryStatus.Unavailable);
        int pct = Math.Clamp((int)reply[at + 2], 0, 100);
        return new(pct, reply[at + 1] == 2 ? HidBatteryStatus.Charging : HidBatteryStatus.Available);
    }

    // ==================== ATK / VGN (VID 0x373B / 0x391D) ====================

    public static byte[] BuildAtkHfdRequest(int outputLength = 33)
        => Pad(new byte[] { 0x00, 0x02, 0x96, 0x24 }, Math.Max(6, outputLength));

    public static HidBatteryReading ParseAtkHfdBattery(ReadOnlySpan<byte> r)
        => r.Length >= 6 && r[0] == 0x00 && r[1] == 0x02 && r[2] == 0x96 && r[3] == 0x24 && r[4] is > 0 and <= 100
            ? new(r[4], r[5] != 0 ? HidBatteryStatus.Charging : HidBatteryStatus.Available)
            : new(-1, HidBatteryStatus.Unavailable);

    public static byte[] BuildAtkBytechRequest(byte reportId, int outputLength = 64)
    {
        var frame = Pad(new byte[] { reportId, 0x87, 0x00, 0x00, 0x01, 0x00, 0x00 }, Math.Max(64, outputLength));
        int sum = reportId;
        for (int i = 1; i < 63; i++) sum += frame[i];
        frame[63] = (byte)(0xFF - sum % 256);
        return frame;
    }

    public static HidBatteryReading ParseAtkBytechBattery(ReadOnlySpan<byte> r)
        => r.Length >= 9 && r[1] == 0x87 && r[7] is > 0 and <= 100
            ? new(r[7], (r[8] & 0xF0) != 0 ? HidBatteryStatus.Charging : HidBatteryStatus.Available)
            : new(-1, HidBatteryStatus.Unavailable);

    public static byte[] BuildAtkNearlinkRequest(byte reportId, int outputLength = 64)
        => Pad(new byte[] { reportId, 0x00, 0x00, 0x1A }, Math.Max(10, outputLength));

    public static HidBatteryReading ParseAtkNearlinkBattery(ReadOnlySpan<byte> r)
        => r.Length >= 10 && (r[0] is 0x04 or 0x05) && r[3] == 0x1A && r[8] is > 0 and <= 100
            ? new(r[8], r[9] != 0 ? HidBatteryStatus.Charging : HidBatteryStatus.Available)
            : new(-1, HidBatteryStatus.Unavailable);

    public static byte[] BuildAtkYogoFrame(byte command, byte sequence, int outputLength)
        => Pad(new byte[] { 0x00, 0xAA, command, 0x00, 0x00, 0x00, sequence, 0x00 }, outputLength >= 65 ? 65 : 33);

    public static HidBatteryReading ParseAtkYogoBattery(ReadOnlySpan<byte> r)
    {
        int o = r.Length > 10 && r[0] == 0x00 && r[1] == 0xAA ? 1 : 0;
        return r.Length >= o + 10 && r[o] == 0xAA && r[o + 2] != 0xFF && r[o + 5] == 0x02 && r[o + 6] == 0x00 && r[o + 8] is > 0 and <= 100
            ? new(r[o + 8], r[o + 9] == 2 ? HidBatteryStatus.Charging : HidBatteryStatus.Available)
            : new(-1, HidBatteryStatus.Unavailable);
    }

    public static byte[] BuildAtkHechiRequest(int outputLength = 64)
        => Pad(new byte[] { 0x0B, 0x13 }, Math.Max(21, outputLength));

    public static HidBatteryReading ParseAtkHechiBattery(ReadOnlySpan<byte> r, bool isReceiver)
    {
        if (r.Length < 21 || r[0] != 0x0B || r[1] != 0x13 || r[2] == 0 || r[3] == 0xFF)
            return new(-1, HidBatteryStatus.Unavailable);
        if (isReceiver && r[20] != 1)
            return new(-1, HidBatteryStatus.Unavailable);
        return r[18] is > 0 and <= 100
            ? new(r[18], r[17] == 1 ? HidBatteryStatus.Charging : HidBatteryStatus.Available)
            : new(-1, HidBatteryStatus.Unavailable);
    }

    // ==================== WOBKEY Rainy75 / Rainy98 / PMO / Zen 65 ====================

    private static readonly string[] WobRdrNames = { "PMO", "WOB", "Aurora", "Wave", "Zen" };

    public static bool IsWobRdrReceiver(ushort vendorId, ushort productId, ushort usagePage, ushort usage, int inputLen, int outputLen, string? productName)
    {
        if (vendorId != VendorWobkey || productId != 0x3002 || usagePage != 0xFF60 || usage != 0x0061)
            return false;
        if (inputLen is not (33 or 65) || outputLen != inputLen) return false;
        if (string.IsNullOrEmpty(productName) || productName.Contains("URX", StringComparison.OrdinalIgnoreCase))
            return false;
        foreach (var kw in WobRdrNames)
        {
            if (productName.Contains(kw, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public static byte[] BuildWobBeBeginWireless() => Pad(new byte[] { 0x00, 0xBE, 0x93, 0x05, 0x01, 0xED }, 257);
    public static byte[] BuildWobBeEndWireless() => Pad(new byte[] { 0x00, 0xBE, 0x93, 0x05, 0x00, 0xED }, 257);
    public static byte[] BuildWobBeOnlineRequest() => Pad(new byte[] { 0x00, 0xBE, 0x65, 0x04, 0xED }, 257);
    public static byte[] BuildWobBeRequest() => Pad(new byte[] { 0x00, 0xBE, 0xBB, 0x04, 0xED }, 257);

    public static bool? ParseWobBeOnline(ReadOnlySpan<byte> r)
    {
        int o = r.Length > 5 && r[0] == 0x00 && r[1] == 0xBE ? 1 : 0;
        if (r.Length < o + 5 || r[o] != 0xBE || r[o + 1] != 0x65 || r[o + 2] != 0x05 || r[o + 4] != 0xED) return null;
        return r[o + 3] switch { 1 => true, 0 => false, _ => null };
    }

    public static HidBatteryReading ParseWobBeBattery(ReadOnlySpan<byte> r)
    {
        int o = r.Length > 6 && r[0] == 0x00 && r[1] == 0xBE ? 1 : 0;
        if (r.Length < o + 6 || r[o] != 0xBE || r[o + 1] != 0xBB)
            return new(-1, HidBatteryStatus.Unavailable);
        int len = r[o + 2];
        bool validFrame = (len == 6 && r[o + 5] == 0xED)
            || (len == 0 && r[o + 5] == 0xED && AllZero(r[(o + 6)..]))
            || (r.Length >= o + 10 && len == 10 && r[o + 9] == 0xED)
            || (r.Length >= o + 14 && len == 14 && r[o + 13] == 0xED);
        if (!validFrame) return new(-1, HidBatteryStatus.Unavailable);
        int level = r[o + 3], charge = r[o + 4];
        return level is > 0 and <= 100 && charge <= 2
            ? new(level, charge == 2 ? HidBatteryStatus.Charging : HidBatteryStatus.Available)
            : new(-1, HidBatteryStatus.Unavailable);
    }

    public static byte[] BuildWobRdrFrame(int outputLength, byte command, byte size = 0)
        => Pad(new byte[] { 0x00, 0xAA, command, 0x00, 0x00, size }, Math.Max(33, outputLength));

    public static bool? ParseWobRdrOnline(ReadOnlySpan<byte> r)
    {
        int o = r.Length > 14 && r[0] == 0x00 && r[1] == 0xAA ? 1 : 0;
        if (r.Length < o + 14 || r[o] != 0xAA || r[o + 1] != 0xD0) return null;
        return r[o + 13] == 4 ? true : r[o + 13] < 4 ? false : null;
    }

    public static HidBatteryReading ParseWobRdrBattery(ReadOnlySpan<byte> r)
    {
        int o = r.Length > 10 && r[0] == 0x00 && r[1] == 0xAA ? 1 : 0;
        if (r.Length < o + 10 || r[o] != 0xAA || r[o + 1] != 0x30 || r[o + 2] != 0x00 || r[o + 3] != 0x00 || r[o + 4] != 0x18 || r[o + 7] != 0x55)
            return new(-1, HidBatteryStatus.Unavailable);
        return r[o + 8] is > 0 and <= 100 && r[o + 9] <= 2
            ? new(r[o + 8], r[o + 9] == 1 ? HidBatteryStatus.Charging : HidBatteryStatus.Available)
            : new(-1, HidBatteryStatus.Unavailable);
    }

    // ==================== MCHOSE G7 Max / EWEADN Beiyin ====================

    public static byte[] BuildBeiyinRequest(int featureLength = 64)
    {
        var frame = Pad(new byte[] { 0x03, 0x00, 0x50, 0x00, 0x02, 0x4F, 0x81 }, Math.Max(64, featureLength));
        int sum = 0;
        for (int i = 2; i < frame.Length; i++) sum += frame[i];
        frame[1] = (byte)sum;
        return frame;
    }

    public static HidBatteryReading ParseBeiyinBattery(ReadOnlySpan<byte> r)
    {
        if (r.Length < 7 || r[0] != 0x03 || r[1] != 0x50 || r[2] != 0x00 || r[3] != 0x0B || r[4] != 0x02 || r[5] != 0x01)
            return new(-1, HidBatteryStatus.Unavailable);
        if (r[6] == 0) return new(-1, HidBatteryStatus.Unavailable);
        int level = r[6] & 0x7F;
        return level is > 0 and <= 100
            ? new(level, (r[6] & 0x80) != 0 ? HidBatteryStatus.Charging : HidBatteryStatus.Available)
            : new(-1, HidBatteryStatus.Unavailable);
    }

    // ==================== PlayStation DualSense / DualShock 4 ====================

    public static HidBatteryReading ParsePlayStationBattery(ushort productId, ReadOnlySpan<byte> r, bool bluetooth)
    {
        if (productId is 0x0CE6 or 0x0DF2)
        {
            int at = !bluetooth && r.Length >= 64 && r[0] == 0x01 ? 53 : bluetooth && r.Length >= 78 && r[0] == 0x31 ? 54 : -1;
            if (at < 0) return new(-1, HidBatteryStatus.Unavailable);
            int level = r[at] & 0x0F, state = r[at] >> 4;
            return state switch
            {
                0x0 => new(Math.Min(level * 10 + 5, 100), HidBatteryStatus.Available),
                0x1 => new(Math.Min(level * 10 + 5, 100), HidBatteryStatus.Charging),
                0x2 => new(100, HidBatteryStatus.Available),
                _ => new(-1, HidBatteryStatus.Unavailable),
            };
        }
        if (productId is 0x05C4 or 0x09CC or 0x0BA0)
        {
            int at = !bluetooth && r.Length >= 64 && r[0] == 0x01 ? 30 : bluetooth && r.Length >= 78 && r[0] == 0x11 ? 32 : -1;
            if (at < 0) return new(-1, HidBatteryStatus.Unavailable);
            int level = r[at] & 0x0F;
            bool cable = (r[at] & 0x10) != 0;
            if (cable)
            {
                if (level <= 9) return new(level * 10 + 5, HidBatteryStatus.Charging);
                if (level == 10) return new(100, HidBatteryStatus.Charging);
                if (level == 11) return new(100, HidBatteryStatus.Available);
                return new(-1, HidBatteryStatus.Unavailable);
            }
            return level <= 10 ? new(Math.Min(level * 10 + 5, 100), HidBatteryStatus.Available) : new(-1, HidBatteryStatus.Unavailable);
        }
        return new(-1, HidBatteryStatus.Unavailable);
    }

    private static byte[] Pad(byte[] prefix, int totalLength)
    {
        var buf = new byte[Math.Max(prefix.Length, totalLength)];
        Array.Copy(prefix, buf, prefix.Length);
        return buf;
    }

    private static bool AllZero(ReadOnlySpan<byte> span)
    {
        foreach (byte b in span) if (b != 0) return false;
        return true;
    }
}
