using Island.Core.Monitoring;

namespace Island.Tests;

internal static class HidPeripheralProtocolTests
{
    public static void Run(Action<string, bool> check)
    {
        // 1. 档案表匹配（Logitech / Corsair / SteelSeries / HyperX）
        var gpro = HidPeripheralProtocol.FindProfile(0x046D, 0x0AAA, 0xFF43, 0x0202);
        check("HID 匹配 Logitech G PRO X", gpro is not null && gpro.Protocol == HidProtocolKind.LogitechHidppVoltage);

        var wrongUsage = HidPeripheralProtocol.FindProfile(0x046D, 0x0AAA, 0x0001, 0x0002);
        check("HID UsagePage 不匹配时拒绝命中", wrongUsage is null);

        var corsair = HidPeripheralProtocol.FindProfile(0x1B1C, 0x0A55, 0xFFC5, 0x0001);
        check("HID 匹配 Corsair Void/HS", corsair is not null && corsair.Protocol == HidProtocolKind.CorsairVoid);

        var nova7Gen2 = HidPeripheralProtocol.FindProfile(0x1038, 0x227E, 0xFFC0, 0x0001);
        check("HID 匹配 SteelSeries Nova 7 Gen2", nova7Gen2 is not null && nova7Gen2.Protocol == HidProtocolKind.SteelSeriesNova7Percent);

        var flight = HidPeripheralProtocol.FindProfile(0x0951, 0x16C4, 0xFF00, 0x0001);
        check("HID 通配 UsagePage 匹配 HyperX Cloud Flight", flight is not null && flight.Protocol == HidProtocolKind.HyperXCloudFlight);

        check("HID++ 2.0 通用接口判定", HidPeripheralProtocol.IsLogitechHidpp20Interface(0x046D, 0xFF00, 0x0001));
        check("非 Logitech 拒绝 HID++ 2.0", !HidPeripheralProtocol.IsLogitechHidpp20Interface(0x1038, 0xFF00, 0x0001));
        check("HID 路径快速预筛命中 Logitech/Corsair/SteelSeries",
            HidPeripheralProtocol.IsSupportedVendorInPath(@"\\?\hid#vid_046d&pid_0aaa&mi_03#7&123")
            && HidPeripheralProtocol.IsSupportedVendorInPath(@"\\?\hid#VID_1B1C&pid_0a55")
            && HidPeripheralProtocol.IsSupportedVendorInPath(@"\\?\hid#vid_1038&pid_227e"));
        check("HID 路径快速预筛跳过无关系统设备",
            !HidPeripheralProtocol.IsSupportedVendorInPath(@"\\?\hid#vid_8086&pid_0001")
            && !HidPeripheralProtocol.IsSupportedVendorInPath(null));

        // 2. Logitech HID++ 电压解析（正常 / 充电 / 离线 / 过低电压）
        byte[] gproResp = { 0x11, 0xFF, 0x06, 0x0D, 0x0E, 0xF6 /* 3830mV = 50% */, 0x01 };
        var rLogi = HidPeripheralProtocol.ParseSingleResponse(gpro!, gproResp);
        check("Logitech G PRO 3830mV 映射 50%", rLogi.Status == HidBatteryStatus.Available && rLogi.Percent == 50 && rLogi.VoltageMv == 3830);

        byte[] gproChg = { 0x11, 0xFF, 0x06, 0x0D, 0x10, 0x36 /* 4150mV = 100% */, 0x03 };
        var rLogiChg = HidPeripheralProtocol.ParseSingleResponse(gpro!, gproChg);
        check("Logitech G PRO 充电中标志", rLogiChg.Status == HidBatteryStatus.Charging && rLogiChg.Percent == 100);

        byte[] gproOff = { 0x11, 0xFF, 0xFF, 0x0D, 0x00, 0x00, 0x00 };
        var rLogiOff = HidPeripheralProtocol.ParseSingleResponse(gpro!, gproOff);
        check("Logitech 0xFF 离线返回 Unavailable", !rLogiOff.IsValid && rLogiOff.Status == HidBatteryStatus.Unavailable);

        // 3. Logitech HID++ 2.0 通用键鼠电池（0x1004 Unified Battery）
        byte[] hidpp20 = { 0x11, 0x01, 0x07, 0x1A, 78, 0x04, 0x00 };
        var rH20 = HidPeripheralProtocol.ParseLogitechHidpp20Battery(hidpp20, true);
        check("Logitech HID++ 2.0 78% 放电", rH20.IsValid && rH20.Percent == 78 && rH20.Status == HidBatteryStatus.Available);

        byte[] hidpp20Chg = { 0x11, 0x01, 0x07, 0x1A, 64, 0x04, 0x01 };
        var rH20Chg = HidPeripheralProtocol.ParseLogitechHidpp20Battery(hidpp20Chg, true);
        check("Logitech HID++ 2.0 64% 充电中", rH20Chg.IsValid && rH20Chg.Percent == 64 && rH20Chg.Status == HidBatteryStatus.Charging);

        // 4. Corsair Void 报文（含 bit7 麦克风上翻静音位 + 充电 + 离线）
        byte[] corNormal = { 100, 0, (byte)(82 | 0x80), 177, 1 };
        var rCor = HidPeripheralProtocol.ParseCorsairVoid(corNormal);
        check("Corsair Void 剥离 bit7 麦克风位得 82%", rCor.IsValid && rCor.Percent == 82 && rCor.MicMuted == true && rCor.Status == HidBatteryStatus.Available);

        byte[] corChg = { 100, 0, 55, 177, 4 };
        var rCorChg = HidPeripheralProtocol.ParseCorsairVoid(corChg);
        check("Corsair Void status=4 充电中", rCorChg.IsValid && rCorChg.Percent == 55 && rCorChg.Status == HidBatteryStatus.Charging);

        byte[] corOff = { 100, 0, 0, 177, 0 };
        check("Corsair Void status=0 离线", !HidPeripheralProtocol.ParseCorsairVoid(corOff).IsValid);

        // 5. SteelSeries Arctis 7+ / Nova 7 (Discrete 0..4 & Gen2 %) / Nova 5 / Nova Pro
        var arctis7p = HidPeripheralProtocol.FindProfile(0x1038, 0x220E, 0xFFC0, 0x0001)!;
        var rA7p = HidPeripheralProtocol.ParseSingleResponse(arctis7p, new byte[] { 0xB0, 0x03, 0x03, 0x00 });
        check("SteelSeries Arctis 7+ 档位 3/4 -> 75%", rA7p.IsValid && rA7p.Percent == 75 && rA7p.Status == HidBatteryStatus.Available);

        var rN7g2 = HidPeripheralProtocol.ParseSingleResponse(nova7Gen2!, new byte[] { 0xB0, 0x00, 91, 0x01 });
        check("SteelSeries Nova 7 Gen2 91% 充电中", rN7g2.IsValid && rN7g2.Percent == 91 && rN7g2.Status == HidBatteryStatus.Charging);

        var rN7off = HidPeripheralProtocol.ParseSingleResponse(nova7Gen2!, new byte[] { 0xB0, 0x00, 0, 0x00 });
        check("SteelSeries Nova 7 离线拒绝伪造", !rN7off.IsValid);

        // 6. HyperX Cloud Flight / Cloud II Wireless / Cloud Alpha Wireless
        byte[] flightChg = new byte[20];
        flightChg[3] = 0x10; flightChg[4] = 0x20; // > 0x100B => Charging (percent=-1 不伪造)
        var rFlChg = HidPeripheralProtocol.ParseHyperXCloudFlight(flightChg);
        check("HyperX Cloud Flight 充电中不伪造百分比", rFlChg.IsValid && rFlChg.Status == HidBatteryStatus.Charging && rFlChg.Percent == -1);

        byte[] c2Lvl = { 0x06, 0xFF, 0xBB, 0x02, 0x00, 0x0F, 0x3C, 88 };
        byte[] c2Chg = { 0x06, 0xFF, 0xBB, 0x03, 0x01 };
        var rC2 = HidPeripheralProtocol.ParseHyperXCloud2Wireless(c2Lvl, c2Chg);
        check("HyperX Cloud II Wireless 88% 充电中", rC2.IsValid && rC2.Percent == 88 && rC2.Status == HidBatteryStatus.Charging && rC2.VoltageMv == 0x0F3C);

        var rAlpha = HidPeripheralProtocol.ParseHyperXCloudAlpha(
            new byte[] { 0x21, 0xBB, 0x03, 0x02 },
            new byte[] { 0x21, 0xBB, 0x0C, 0x00 },
            new byte[] { 0x21, 0xBB, 0x0B, 67 });
        check("HyperX Cloud Alpha Wireless 67%", rAlpha.IsValid && rAlpha.Percent == 67 && rAlpha.Status == HidBatteryStatus.Available);

        // 7. v1.2 扩展外设（Razer / Rapoo / ATK / WOBKEY / MCHOSE / PlayStation）
        check("HID 路径快速预筛命中 v1.2 新增厂商 VID",
            HidPeripheralProtocol.IsSupportedVendorInPath(@"\\?\hid#vid_1532&pid_00c0")
            && HidPeripheralProtocol.IsSupportedVendorInPath(@"\\?\hid#vid_24ae&pid_1231")
            && HidPeripheralProtocol.IsSupportedVendorInPath(@"\\?\hid#vid_373b&pid_1148")
            && HidPeripheralProtocol.IsSupportedVendorInPath(@"\\?\hid#vid_36b0&pid_3071")
            && HidPeripheralProtocol.IsSupportedVendorInPath(@"\\?\hid#vid_41e4&pid_1204")
            && HidPeripheralProtocol.IsSupportedVendorInPath(@"\\?\hid#vid_054c&pid_0ce6"));

        var razerMouse = HidPeripheralProtocol.FindRazerModel(0x1532, 0x00C0);
        byte[] rzReq = HidPeripheralProtocol.BuildRazerFeatureRequest(0x1F, 0x07, 0x80);
        byte[] rzReply = new byte[90];
        rzReply[0] = 0x02; rzReply[6] = 0x07; rzReply[7] = 0x80; rzReply[9] = 204;
        rzReply[88] = HidPeripheralProtocol.RazerChecksum(rzReply);
        var rzParsed = HidPeripheralProtocol.ParseRazerReply(rzReply, 0x07, 0x80);
        var rzBat = HidPeripheralProtocol.ParseRazerMouseBattery(rzParsed!.Value.Value, charging: false);
        check("Razer Viper V3 Pro 目录与 90 字节校验和/电量解析 (204/255 = 80%)",
            razerMouse is not null && rzReq[88] == HidPeripheralProtocol.RazerChecksum(rzReq) && rzBat.Percent == 80);

        byte[] paBat = new byte[64];
        paBat[0] = 0x02; paBat[2] = 0x50; paBat[3] = 0x49; paBat[12] = 0x21; paBat[13] = 0x01; paBat[14] = 0x01; paBat[15] = 79;
        var rPa = HidPeripheralProtocol.ParseRazerPaBattery(paBat);
        check("Razer BlackShark V2 Pro 2023 PA 协议解析 79%", rPa.IsValid && rPa.Percent == 79);

        var rapoo = HidPeripheralProtocol.ParseRapooGen1Battery(new byte[] { 0xBA, 0x01, 0x02, 44 });
        check("Rapoo 0xBA 解析 44% 充电中", rapoo.IsValid && rapoo.Percent == 44 && rapoo.Status == HidBatteryStatus.Charging);

        var atkHechi = HidPeripheralProtocol.ParseAtkHechiBattery(new byte[]
        {
            0x0B, 0x13, 0x05, 0x00, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x01, 66, 0, 0x01
        }, isReceiver: true);
        check("ATK A9 PRO MAX HECHI 解析 66% 充电中", atkHechi.IsValid && atkHechi.Percent == 66 && atkHechi.Status == HidBatteryStatus.Charging);

        byte[] wobBe = new byte[257];
        wobBe[0] = 0x00; wobBe[1] = 0xBE; wobBe[2] = 0xBB; wobBe[3] = 0x06; wobBe[4] = 88; wobBe[5] = 0x02; wobBe[6] = 0xED;
        var rWob = HidPeripheralProtocol.ParseWobBeBattery(wobBe);
        check("WOBKEY Rainy75 V2 BE 协议解析 88% 充电中", rWob.IsValid && rWob.Percent == 88 && rWob.Status == HidBatteryStatus.Charging);

        var beiyin = HidPeripheralProtocol.ParseBeiyinBattery(new byte[] { 0x03, 0x50, 0x00, 0x0B, 0x02, 0x01, 0x80 | 72 });
        check("MCHOSE G7 Max / Beiyin 解析 72% 充电中", beiyin.IsValid && beiyin.Percent == 72 && beiyin.Status == HidBatteryStatus.Charging);

        byte[] dsUsb = new byte[64];
        dsUsb[0] = 0x01; dsUsb[53] = 0x17; // state=1 (charging), level=7 => 75%
        var rDs = HidPeripheralProtocol.ParsePlayStationBattery(0x0CE6, dsUsb, bluetooth: false);
        check("PlayStation DualSense USB 报告解析 75% 充电中", rDs.IsValid && rDs.Percent == 75 && rDs.Status == HidBatteryStatus.Charging);

        byte[] atk64 = HidPeripheralProtocol.BuildAtkBytechRequest(0x08, 64);
        byte[] atk65 = HidPeripheralProtocol.BuildAtkBytechRequest(0x08, 65);
        check("ATK Bytech 64/65 字节帧校验和落在末尾有效字节",
            atk64.Length == 64 && atk64[63] != 0
            && atk65.Length == 65 && atk65[63] == 0 && atk65[64] == atk64[63]);
    }
}
