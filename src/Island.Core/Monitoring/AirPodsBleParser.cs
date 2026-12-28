namespace Island.Core.Monitoring;

/// <summary>
/// 单次 Apple BLE Proximity Pairing (Company ID 0x004C / Type 0x07) 广播解析结果。
/// 不可用槽位（原始 nibble 为 0x0F 或超界）统一表示为 null，绝不伪造电量。
/// </summary>
public sealed record AirPodsReading(
    ushort ModelId,
    string ModelName,
    bool IsSingleUnit,
    int? LeftPercent,
    int? RightPercent,
    int? CasePercent,
    bool LeftCharging,
    bool RightCharging,
    bool CaseCharging,
    bool IsFlipped)
{
    /// <summary>是否至少包含一个有效电量槽位。</summary>
    public bool HasAnyBattery => LeftPercent.HasValue || RightPercent.HasValue || CasePercent.HasValue;

    /// <summary>所有可用部件（左耳 / 右耳 / 充电盒）中的最低电量（%）；无可用槽位时为 null。</summary>
    public int? MinAvailablePercent
    {
        get
        {
            int? min = null;
            if (LeftPercent.HasValue) min = LeftPercent.Value;
            if (RightPercent.HasValue) min = min.HasValue ? Math.Min(min.Value, RightPercent.Value) : RightPercent.Value;
            if (CasePercent.HasValue) min = min.HasValue ? Math.Min(min.Value, CasePercent.Value) : CasePercent.Value;
            return min;
        }
    }

    /// <summary>左右耳可用电量中的较低值（%）；若双耳均不可用则为 null。</summary>
    public int? MinEarbudPercent
    {
        get
        {
            if (LeftPercent.HasValue && RightPercent.HasValue)
                return Math.Min(LeftPercent.Value, RightPercent.Value);
            return LeftPercent ?? RightPercent;
        }
    }

    /// <summary>汇总最小可用电量（%），用于外设列表主读数与低电告警；无可用槽位时返回 -1。</summary>
    public int SummaryPercent => MinAvailablePercent ?? -1;

    /// <summary>任意有效部件是否处于充电中。</summary>
    public bool AnyCharging =>
        (LeftPercent.HasValue && LeftCharging)
        || (RightPercent.HasValue && RightCharging)
        || (CasePercent.HasValue && CaseCharging);
}

/// <summary>
/// 纯 C# Apple AirPods / Beats BLE Proximity Pairing 广播报文解析器（零外部依赖）。
/// 依据 Apple 公开 BLE Continuity Proximity Pairing 格式（Company ID 0x004C、Type 0x07、Length &gt;= 0x19）：
/// - Byte 0: 消息类型 0x07
/// - Byte 1: 载荷长度 &gt;= 0x19（总长 &gt;= 27 字节）
/// - Byte 3..4: 设备型号 ID（按线序高字节在前组成 ushort，如 0x0E20 = AirPods Pro）
/// - Byte 5: 状态字节，高半字节 bit 1（0x02，即整字节 0x20）为 0 表示左右耳槽位互换（flipped）
/// - Byte 6: 双耳电量（低半字节 = 主耳，高半字节 = 副耳；0x00..0x0A 对应 0..100%，0x0F 表示不可用）
/// - Byte 7: 高半字节充电标志（bit0 主耳、bit1 副耳、bit2 充电盒），低半字节充电盒电量
/// </summary>
public static class AirPodsBleParser
{
    public const ushort AppleCompanyId = 0x004C;
    public const byte ProximityPairingType = 0x07;
    public const byte MinProximityPairingLength = 0x19;
    public const int MinPayloadBytes = 27;

    /// <summary>
    /// 解析已剥离 Company ID 的 Apple Manufacturer Specific Data（例如 WinRT BluetoothLEManufacturerData）。
    /// </summary>
    public static bool TryParse(ushort companyId, ReadOnlySpan<byte> manufacturerData, out AirPodsReading? reading)
    {
        if (companyId != AppleCompanyId)
        {
            reading = null;
            return false;
        }
        return TryParseApplePayload(manufacturerData, out reading);
    }

    /// <summary>
    /// 解析前缀包含 2 字节小端 Company ID（0x4C, 0x00）的原始厂商广播帧（例如 CoreBluetooth 原始字节）。
    /// </summary>
    public static bool TryParseManufacturerFrame(ReadOnlySpan<byte> rawManufacturerDataWithCompanyId, out AirPodsReading? reading)
    {
        if (rawManufacturerDataWithCompanyId.Length < 2 + MinPayloadBytes)
        {
            reading = null;
            return false;
        }
        ushort companyId = (ushort)(rawManufacturerDataWithCompanyId[0] | (rawManufacturerDataWithCompanyId[1] << 8));
        return TryParse(companyId, rawManufacturerDataWithCompanyId[2..], out reading);
    }

    /// <summary>解析 Apple 0x004C 载荷（首字节应为 0x07，次字节应 &gt;= 0x19）。</summary>
    public static bool TryParseApplePayload(ReadOnlySpan<byte> payload, out AirPodsReading? reading)
    {
        reading = null;
        if (payload.Length < MinPayloadBytes)
            return false;
        if (payload[0] != ProximityPairingType || payload[1] < MinProximityPairingLength)
            return false;

        ushort modelId = (ushort)((payload[3] << 8) | payload[4]);
        var (modelName, isSingleUnit) = ResolveModel(modelId);

        // Byte 5 高半字节 bit1 (0x02) 即整字节 bit5 (0x20)：为 0 表示主耳为右耳（左右互换）
        int statusHighNibble = (payload[5] >> 4) & 0x0F;
        bool isFlipped = (statusHighNibble & 0x02) == 0;

        byte podsByte = payload[6];
        int primaryNibble = podsByte & 0x0F;
        int secondaryNibble = (podsByte >> 4) & 0x0F;

        byte caseAndCharge = payload[7];
        int caseNibble = caseAndCharge & 0x0F;
        int chargeFlags = (caseAndCharge >> 4) & 0x0F;

        bool primaryCharging = (chargeFlags & 0x01) != 0;
        bool secondaryCharging = (chargeFlags & 0x02) != 0;
        bool caseCharging = (chargeFlags & 0x04) != 0;

        int? primaryPct = DecodeBatteryNibble(primaryNibble);
        int? secondaryPct = DecodeBatteryNibble(secondaryNibble);
        int? casePct = DecodeBatteryNibble(caseNibble);

        int? leftPct = isFlipped ? secondaryPct : primaryPct;
        int? rightPct = isFlipped ? primaryPct : secondaryPct;
        bool leftCharging = isFlipped ? secondaryCharging : primaryCharging;
        bool rightCharging = isFlipped ? primaryCharging : secondaryCharging;

        var candidate = new AirPodsReading(
            ModelId: modelId,
            ModelName: modelName,
            IsSingleUnit: isSingleUnit,
            LeftPercent: leftPct,
            RightPercent: rightPct,
            CasePercent: casePct,
            LeftCharging: leftPct.HasValue && leftCharging,
            RightCharging: rightPct.HasValue && rightCharging,
            CaseCharging: casePct.HasValue && caseCharging,
            IsFlipped: isFlipped);

        if (!candidate.HasAnyBattery)
            return false;

        reading = candidate;
        return true;
    }

    /// <summary>按 2 字节型号 ID 识别 AirPods / Beats 具体型号及是否单机身耳机。</summary>
    public static (string ModelName, bool IsSingleUnit) ResolveModel(ushort modelId) => modelId switch
    {
        0x0220 => ("AirPods", false),
        0x0F20 => ("AirPods 2", false),
        0x1320 => ("AirPods 3", false),
        0x1920 => ("AirPods 4", false),
        0x1B20 => ("AirPods 4 (ANC)", false),
        0x0E20 => ("AirPods Pro", false),
        0x1420 => ("AirPods Pro 2", false),
        0x2420 => ("AirPods Pro 2 (USB-C)", false),
        0x2720 => ("AirPods Pro 3", false),
        0x0A20 => ("AirPods Max", true),
        0x1F20 => ("AirPods Max (USB-C)", true),
        0x0320 => ("Powerbeats3", true),
        0x0520 => ("BeatsX", true),
        0x0620 => ("Beats Solo3", true),
        0x0920 => ("Beats Studio3", true),
        0x0B20 => ("Powerbeats Pro", false),
        0x0C20 => ("Beats Solo Pro", true),
        0x0D20 => ("Powerbeats4", true),
        0x1020 => ("Beats Flex", true),
        0x1120 => ("Beats Studio Buds", false),
        0x1220 => ("Beats Fit Pro", false),
        0x1620 => ("Beats Studio Buds+", false),
        0x1720 => ("Beats Studio Pro", true),
        0x2520 => ("Beats Solo Buds", false),
        0x2620 => ("Beats Solo 4", true),
        _ => ("AirPods", false),
    };

    /// <summary>返回汇总最小可用电量（%）；无可用槽位时返回 null。</summary>
    public static int? GetMinAvailablePercent(AirPodsReading? reading) => reading?.MinAvailablePercent;

    /// <summary>
    /// 格式化多部件副标题（例如 <c>L 90% · R 85% · 盒 70%</c>；充电部件附带 ⚡ 标记）。
    /// 仅展示有效槽位，过滤 null（原始 0x0F 不可用）部件；单机身耳机（如 AirPods Max）仅输出百分比。
    /// </summary>
    public static string FormatPartsSubtitle(
        AirPodsReading? reading,
        string leftLabel = "L",
        string rightLabel = "R",
        string caseLabel = "盒")
    {
        if (reading is null || !reading.HasAnyBattery)
            return "";

        if (reading.IsSingleUnit)
        {
            int? single = reading.LeftPercent ?? reading.RightPercent ?? reading.CasePercent;
            if (!single.HasValue) return "";
            return reading.AnyCharging ? $"{single.Value}%⚡" : $"{single.Value}%";
        }

        var parts = new List<string>(3);
        if (reading.LeftPercent.HasValue)
            parts.Add(FormatPart(leftLabel, reading.LeftPercent.Value, reading.LeftCharging));
        if (reading.RightPercent.HasValue)
            parts.Add(FormatPart(rightLabel, reading.RightPercent.Value, reading.RightCharging));
        if (reading.CasePercent.HasValue)
            parts.Add(FormatPart(caseLabel, reading.CasePercent.Value, reading.CaseCharging));

        return string.Join(" · ", parts);
    }

    private static string FormatPart(string label, int percent, bool charging)
        => charging ? $"{label} {percent}%⚡" : $"{label} {percent}%";

    private static int? DecodeBatteryNibble(int nibble)
    {
        // 0x0F 表示槽位断开/不可用；仅 0x00..0x0A（0..100%）为有效电量阶梯
        if (nibble is < 0 or > 10)
            return null;
        return nibble * 10;
    }
}
