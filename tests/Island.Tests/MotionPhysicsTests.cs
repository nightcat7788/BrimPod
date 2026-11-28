using Island.Core.Monitoring;

namespace Island.Tests;

internal static class MotionPhysicsTests
{
    public static void Run(Action<string, bool> check)
    {
        // 1. 解析阻尼弹簧（欠阻尼 / 临界阻尼 / 过阻尼收敛与无 NaN 漂移）
        var under = new AnalyticSpring(0, omega: 18, zeta: 0.76, nowSec: 0);
        under.Retarget(1.0, nowSec: 0);
        var (pMid, vMid) = under.Sample(0.08);
        var (pEnd, _) = under.Sample(1.5);
        check("AnalyticSpring 欠阻尼过程单调趋近并收敛到目标",
            double.IsFinite(pMid) && pMid > 0 && pMid <= 1.2 && Math.Abs(pEnd - 1.0) < 0.002);

        // 中途反向打断保持位置与速度 C¹ 连续
        var (beforePos, beforeVel) = under.Sample(0.10);
        under.Retarget(0.0, nowSec: 0.10);
        var (afterPos, afterVel) = under.Sample(0.10);
        check("AnalyticSpring 中途打断位置与速度连续无跳变",
            Math.Abs(beforePos - afterPos) < 1e-9 && Math.Abs(beforeVel - afterVel) < 1e-9 && Math.Abs(vMid) > 0.1);

        var over = new AnalyticSpring(0, omega: 16, zeta: 1.4, nowSec: 0);
        over.Retarget(100, 0);
        var (po, _) = over.Sample(2.0);
        check("AnalyticSpring 过阻尼收敛无超调", po > 99.5 && po <= 100.0001);

        var crit = new AnalyticSpring(0, omega: 18, zeta: 1.0, nowSec: 0);
        crit.Retarget(1.0, 0);
        check("AnalyticSpring 临界阻尼 AtRest 在收敛后置 true", crit.AtRest(1.5));

        // 2. 容器先于内容耦合数学
        check("MotionCoupling 容器先于内容曲线满足 CardOpacity >= ContentOpacity",
            MotionCoupling.CardOpacity(0.45) > MotionCoupling.ContentOpacity(0.45)
            && MotionCoupling.CardOpacity(0.0) == 0.0
            && MotionCoupling.ContentOpacity(1.0) == 1.0
            && MotionCoupling.ContentScale(0.0) >= 0.94
            && Math.Abs(MotionCoupling.ContentScale(1.0) - 1.0) < 1e-9);

        check("SoftnessEnvelope 两端归零、中心峰值 1",
            MotionCoupling.SoftnessEnvelope(0.0) == 0.0
            && MotionCoupling.SoftnessEnvelope(1.0) == 0.0
            && Math.Abs(MotionCoupling.SoftnessEnvelope(0.5) - 1.0) < 1e-9);

        // 3. 超界双曲橡皮筋阻力
        check("RubberBand 界内线性、超界渐进阻尼并保持符号",
            Math.Abs(MotionCoupling.RubberBand(12, 26) - 12) < 1e-9
            && MotionCoupling.RubberBand(80, 26) > 26
            && MotionCoupling.RubberBand(80, 26) < 55
            && MotionCoupling.RubberBand(-80, 26) < -26);

        // 4. Part-under-pointer 命中映射
        check("PickExpandedPage 命中媒体与 combo 右侧设备区域",
            MotionCoupling.PickExpandedPage("media", 50, 200) == "media"
            && MotionCoupling.PickExpandedPage("devices", 40, 160) == "devices"
            && MotionCoupling.PickExpandedPage("clipboard", 20, 120) == "clips"
            && MotionCoupling.PickExpandedPage("combo", 290, 320) == "devices"
            && MotionCoupling.PickExpandedPage("combo", 80, 320) == "monitor");
    }
}
