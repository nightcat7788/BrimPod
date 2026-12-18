using Island.Core.Monitoring;

namespace Island.Tests;

internal static class PeripheralAlertTests
{
    public static void Run(Action<string, bool> check)
    {
        var alerts = new PeripheralAlertEvaluator();
        check("外设告警：达到 20% 阈值只提醒一次",
            alerts.Evaluate("mouse-1", 20, charging: false) == PeripheralAlertLevel.Low
            && alerts.Evaluate("mouse-1", 19, charging: false) == PeripheralAlertLevel.None);

        check("外设告警：跌到 10% 触发严重提醒，跌到 5% 触发紧急提醒",
            alerts.Evaluate("mouse-1", 10, charging: false) == PeripheralAlertLevel.Critical
            && alerts.Evaluate("mouse-1", 5, charging: false) == PeripheralAlertLevel.Emergency
            && alerts.Evaluate("mouse-1", 4, charging: false) == PeripheralAlertLevel.None);

        check("外设告警：充电后重新布防",
            alerts.Evaluate("mouse-1", 100, charging: true) == PeripheralAlertLevel.None
            && alerts.Evaluate("mouse-1", 15, charging: false) == PeripheralAlertLevel.Low);

        check("外设告警：缺测、休眠和断连既不提醒也不重置锁存",
            alerts.Evaluate("mouse-1", -1, charging: false) == PeripheralAlertLevel.None
            && alerts.Evaluate("mouse-1", 15, charging: false, asleep: true) == PeripheralAlertLevel.None
            && alerts.Evaluate("mouse-1", 15, charging: false, connected: false) == PeripheralAlertLevel.None
            && alerts.Evaluate("mouse-1", 15, charging: false) == PeripheralAlertLevel.None);

        check("外设告警：恢复到阈值上方 10 个百分点后重新布防",
            alerts.Evaluate("mouse-1", 31, charging: false) == PeripheralAlertLevel.None
            && alerts.Evaluate("mouse-1", 20, charging: false) == PeripheralAlertLevel.Low);

        check("外设告警：关闭单设备提醒会清除其锁存",
            alerts.Evaluate("mouse-1", 15, charging: false, threshold: 0) == PeripheralAlertLevel.None
            && alerts.Evaluate("mouse-1", 15, charging: false) == PeripheralAlertLevel.Low);

        check("外设告警：不同设备互不共享状态",
            alerts.Evaluate("keyboard-1", 18, charging: false) == PeripheralAlertLevel.Low
            && alerts.Evaluate("mouse-1", 18, charging: false) == PeripheralAlertLevel.None);

        var noTiers = new PeripheralAlertEvaluator();
        check("外设告警：关闭分级后 5% 仍只产生普通低电提醒",
            noTiers.Evaluate("mouse-2", 5, charging: false, tiered: false) == PeripheralAlertLevel.Low
            && noTiers.Evaluate("mouse-2", 4, charging: false, tiered: false) == PeripheralAlertLevel.None);

        var directEmergency = new PeripheralAlertEvaluator();
        check("外设告警：首次读到 5% 直接合并为一次紧急提醒",
            directEmergency.Evaluate("headset-1", 5, charging: false) == PeripheralAlertLevel.Emergency
            && directEmergency.Evaluate("headset-1", 4, charging: false) == PeripheralAlertLevel.None);
        check("外设告警：空设备键不会生成提醒或状态",
            directEmergency.Evaluate("", 5, charging: false) == PeripheralAlertLevel.None);

        var partialRecharge = new PeripheralAlertEvaluator();
        check("外设告警：未插线状态短充至 18%（未超过阈值+10%）后再次跌落仍能重新触发严重与紧急提醒",
            partialRecharge.Evaluate("pad-1", 5, charging: false, threshold: 20) == PeripheralAlertLevel.Emergency
            && partialRecharge.Evaluate("pad-1", 18, charging: false, threshold: 20) == PeripheralAlertLevel.None
            && partialRecharge.Evaluate("pad-1", 10, charging: false, threshold: 20) == PeripheralAlertLevel.Critical
            && partialRecharge.Evaluate("pad-1", 5, charging: false, threshold: 20) == PeripheralAlertLevel.Emergency);
    }
}
