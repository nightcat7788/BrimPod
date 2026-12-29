using Island.Core.Monitoring;

namespace Island.Tests;

internal static class MotionPhysicsTests
{
    public static void Run(Action<string, bool> check)
    {
        // 1. 容器先于内容耦合数学
        check("MotionCoupling 容器先于内容曲线满足 CardOpacity >= ContentOpacity",
            MotionCoupling.CardOpacity(0.45) > MotionCoupling.ContentOpacity(0.45)
            && MotionCoupling.CardOpacity(0.0) == 0.0
            && MotionCoupling.ContentOpacity(1.0) == 1.0
            && MotionCoupling.ContentScale(0.0) >= 0.94
            && Math.Abs(MotionCoupling.ContentScale(1.0) - 1.0) < 1e-9);

        // 2. 超界双曲橡皮筋阻力
        check("RubberBand 界内线性、超界渐进阻尼并保持符号",
            Math.Abs(MotionCoupling.RubberBand(12, 26) - 12) < 1e-9
            && MotionCoupling.RubberBand(80, 26) > 26
            && MotionCoupling.RubberBand(80, 26) < 55
            && MotionCoupling.RubberBand(-80, 26) < -26);

        // 3. Part-under-pointer 命中映射
        check("PickExpandedPage 命中媒体与 combo 右侧设备区域",
            MotionCoupling.PickExpandedPage("media", 50, 200) == "media"
            && MotionCoupling.PickExpandedPage("devices", 40, 160) == "devices"
            && MotionCoupling.PickExpandedPage("clipboard", 20, 120) == "clips"
            && MotionCoupling.PickExpandedPage("combo", 290, 320) == "devices"
            && MotionCoupling.PickExpandedPage("combo", 80, 320) == "monitor");
    }
}
