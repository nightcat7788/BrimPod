using System;
using System.IO;
using System.Linq;
using Island.App.Services;
using Island.Core.Monitoring;

namespace Island.Tests;

/// <summary>
/// 桌面独立悬浮宠物核心策略、散步状态机、设置持久化与四语言词条测试。
/// 所有设置落盘测试均使用 Settings.DirectoryOverride 隔离到临时目录，绝不触碰用户真实配置。
/// </summary>
internal static class DesktopPetTests
{
    public static void Run(Action<string, bool> check)
    {
        TestDimensionsAndNormalize(check);
        TestResolvePlacement(check);
        TestSnapFromDragAndRoundTrip(check);
        TestDockBackZone(check);
        TestDetachThresholds(check);
        TestEffectiveCompactView(check);
        TestStrollEngine(check);
        TestSettingsClampAndRoundTrip(check);
        TestI18nCoverage(check);
    }

    private static void TestDimensionsAndNormalize(Action<string, bool> check)
    {
        check("DesktopPet: NormalizeSize 大小写兼容与非法值回退 medium",
            DesktopPetPolicy.NormalizeSize("small") == "small"
            && DesktopPetPolicy.NormalizeSize(" SMALL ") == "small"
            && DesktopPetPolicy.NormalizeSize("medium") == "medium"
            && DesktopPetPolicy.NormalizeSize("LARGE") == "large"
            && DesktopPetPolicy.NormalizeSize(null) == "medium"
            && DesktopPetPolicy.NormalizeSize("") == "medium"
            && DesktopPetPolicy.NormalizeSize("xxl") == "medium");

        var sm = DesktopPetPolicy.GetDimensions("small");
        var md = DesktopPetPolicy.GetDimensions("medium");
        var lg = DesktopPetPolicy.GetDimensions("large");
        var fallback = DesktopPetPolicy.GetDimensions("unknown");

        check("DesktopPet: 三档尺寸几何参数精确匹配契约",
            sm == new DesktopPetDimensions(116, 98, 1.32, 30, 44)
            && md == new DesktopPetDimensions(140, 114, 1.72, 38, 52)
            && lg == new DesktopPetDimensions(172, 134, 2.22, 48, 61)
            && fallback == md
            && DesktopPetPolicy.GetSizeLabel("small") == "小号"
            && DesktopPetPolicy.GetSizeLabel("medium") == "中号"
            && DesktopPetPolicy.GetSizeLabel("large") == "大号");
    }

    private static void TestResolvePlacement(Action<string, bool> check)
    {
        var work = new DockRect(0, 0, 1920, 1040);
        var dims = DesktopPetPolicy.GetDimensions("medium");

        var defPlace = DesktopPetPolicy.ResolvePlacement(0.88, 0.88, work, dims);
        check("DesktopPet: ResolvePlacement 正常位置严格落在工作区内且未误判底边吸附",
            defPlace.Left >= work.Left && defPlace.Left + dims.WindowW <= work.Right
            && defPlace.Top >= work.Top && defPlace.Top + dims.WindowH <= work.Bottom
            && Math.Abs(defPlace.Left - (1920 - 140) * 0.88) < 1e-9
            && Math.Abs(defPlace.Top - (1040 - 114) * 0.88) < 1e-9
            && !defPlace.PerchedBottom);

        // 越界与 NaN/Infinity 防御
        var clampedLow = DesktopPetPolicy.ResolvePlacement(-5.0, -2.0, work, dims);
        var clampedHigh = DesktopPetPolicy.ResolvePlacement(3.0, 4.0, work, dims);
        var nanPlace = DesktopPetPolicy.ResolvePlacement(double.NaN, double.PositiveInfinity, work, dims);
        check("DesktopPet: ResolvePlacement 越界与 NaN/Infinity 夹紧安全不产出非有限值",
            Math.Abs(clampedLow.Left - 0.0) < 1e-9 && Math.Abs(clampedLow.Top - 0.0) < 1e-9
            && Math.Abs(clampedHigh.Left - (1920 - 140)) < 1e-9
            && Math.Abs(clampedHigh.Top - (1040 - 114)) < 1e-9
            && clampedHigh.PerchedBottom
            && double.IsFinite(nanPlace.Left) && double.IsFinite(nanPlace.Top)
            && Math.Abs(nanPlace.NormX - 0.88) < 1e-9 && Math.Abs(nanPlace.NormY - 0.88) < 1e-9);

        // 负坐标副屏与极小/零尺寸工作区防御
        var negWork = new DockRect(-1920, 40, 1920, 1000);
        var negPlace = DesktopPetPolicy.ResolvePlacement(0.5, 1.0, negWork, dims);
        var tinyWork = new DockRect(10, 20, 80, 60);
        var tinyPlace = DesktopPetPolicy.ResolvePlacement(0.5, 0.5, tinyWork, dims);
        var zeroWork = new DockRect(0, 0, 0, 0);
        var zeroPlace = DesktopPetPolicy.ResolvePlacement(0.5, 0.5, zeroWork, dims);
        check("DesktopPet: ResolvePlacement 支持负坐标副屏并对极小/零工作区安全兜底",
            Math.Abs(negPlace.Left - (-1920 + (1920 - 140) * 0.5)) < 1e-9
            && Math.Abs(negPlace.Top - (40 + 1000 - 114)) < 1e-9
            && negPlace.PerchedBottom
            && Math.Abs(tinyPlace.Left - 10.0) < 1e-9 && Math.Abs(tinyPlace.Top - 20.0) < 1e-9
            && double.IsFinite(zeroPlace.Left) && double.IsFinite(zeroPlace.Top));
    }

    private static void TestSnapFromDragAndRoundTrip(Action<string, bool> check)
    {
        var work = new DockRect(0, 0, 1920, 1040);
        var dims = DesktopPetPolicy.GetDimensions("medium"); // 140x114; maxTop = 926

        // 距底边 24 DIP 内轻柔吸附到底边
        var snapExact = DesktopPetPolicy.SnapFromDrag(1200, 902, work, dims); // 926 - 902 = 24
        var snapClose = DesktopPetPolicy.SnapFromDrag(1200, 920, work, dims);
        var noSnap = DesktopPetPolicy.SnapFromDrag(1200, 901.5, work, dims); // 926 - 901.5 = 24.5 > 24
        check("DesktopPet: SnapFromDrag 距工作区底边 <= 24 DIP 轻坐吸附，> 24 DIP 自由悬浮",
            snapExact.PerchedBottom && Math.Abs(snapExact.Top - 926.0) < 1e-9 && Math.Abs(snapExact.NormY - 1.0) < 1e-9
            && snapClose.PerchedBottom && Math.Abs(snapClose.Top - 926.0) < 1e-9
            && !noSnap.PerchedBottom && Math.Abs(noSnap.Top - 901.5) < 1e-9);

        // 归一化往返零跳变
        var restoredFree = DesktopPetPolicy.ResolvePlacement(noSnap.NormX, noSnap.NormY, work, dims);
        var restoredPerched = DesktopPetPolicy.ResolvePlacement(snapExact.NormX, snapExact.NormY, work, dims);
        check("DesktopPet: SnapFromDrag 与 ResolvePlacement 归一化比例往返零跳变",
            Math.Abs(restoredFree.Left - noSnap.Left) < 1e-9
            && Math.Abs(restoredFree.Top - noSnap.Top) < 1e-9
            && Math.Abs(restoredPerched.Left - snapExact.Left) < 1e-9
            && Math.Abs(restoredPerched.Top - snapExact.Top) < 1e-9
            && restoredPerched.PerchedBottom);

        // 越界拖出屏幕外自动钳回工作区且底边越界触发 PerchedBottom
        var pastCorner = DesktopPetPolicy.SnapFromDrag(2500, 1400, work, dims);
        var pastTopLeft = DesktopPetPolicy.SnapFromDrag(-300, -100, work, dims);
        check("DesktopPet: SnapFromDrag 越界拖拽永不出屏",
            Math.Abs(pastCorner.Left - (1920 - 140)) < 1e-9
            && Math.Abs(pastCorner.Top - (1040 - 114)) < 1e-9
            && pastCorner.PerchedBottom
            && Math.Abs(pastTopLeft.Left - 0.0) < 1e-9
            && Math.Abs(pastTopLeft.Top - 0.0) < 1e-9
            && !pastTopLeft.PerchedBottom);
    }

    private static void TestDockBackZone(Action<string, bool> check)
    {
        var capsule = new DockRect(800, 8, 320, 36); // [800..1120] x [8..44], 32 DIP 吸附区 -> [768..1152] x [-24..76]
        check("DesktopPet: IsInDockBackZone 命中胶囊本体及 32 DIP 外扩区，区外与空胶囊返回 false",
            DesktopPetPolicy.IsInDockBackZone(960, 26, capsule)
            && DesktopPetPolicy.IsInDockBackZone(768, 76, capsule)
            && DesktopPetPolicy.IsInDockBackZone(1152, 8, capsule)
            && !DesktopPetPolicy.IsInDockBackZone(767.9, 26, capsule)
            && !DesktopPetPolicy.IsInDockBackZone(960, 76.1, capsule)
            && !DesktopPetPolicy.IsInDockBackZone(double.NaN, 26, capsule)
            && !DesktopPetPolicy.IsInDockBackZone(960, 26, new DockRect(800, 8, 0, 36))
            && !DesktopPetPolicy.IsInDockBackZone(960, 26, new DockRect(800, 8, 320, 0)));
    }

    private static void TestDetachThresholds(Action<string, bool> check)
    {
        check("DesktopPet: ShouldDetachFromCollapsed 仅在 Alt 按住 + pet 视图 + 位移 >= 18 DIP 时分离",
            DesktopPetPolicy.ShouldDetachFromCollapsed(true, true, 18.0)
            && DesktopPetPolicy.ShouldDetachFromCollapsed(true, true, 25.0)
            && !DesktopPetPolicy.ShouldDetachFromCollapsed(true, true, 17.9)
            && !DesktopPetPolicy.ShouldDetachFromCollapsed(false, true, 40.0)
            && !DesktopPetPolicy.ShouldDetachFromCollapsed(true, false, 40.0)
            && !DesktopPetPolicy.ShouldDetachFromCollapsed(true, true, double.NaN));

        check("DesktopPet: ShouldDetachFromSubView 拖离 >= 24 DIP 或拖出舞台卡片即分离",
            DesktopPetPolicy.ShouldDetachFromSubView(24.0, false)
            && DesktopPetPolicy.ShouldDetachFromSubView(5.0, true)
            && !DesktopPetPolicy.ShouldDetachFromSubView(23.9, false)
            && !DesktopPetPolicy.ShouldDetachFromSubView(double.NaN, false));
    }

    private static void TestEffectiveCompactView(Action<string, bool> check)
    {
        check("DesktopPet: ResolveEffectiveCompactView 拖出后严禁胶囊再显示 pet（绝不双份重复）",
            DesktopPetPolicy.ResolveEffectiveCompactView("pet", "clock", petDetached: true) == "clock"
            && DesktopPetPolicy.ResolveEffectiveCompactView("pet", "pet", petDetached: true) == "combo"
            && DesktopPetPolicy.ResolveEffectiveCompactView("pet", "", petDetached: true) == "combo"
            && DesktopPetPolicy.ResolveEffectiveCompactView("pet", "invalid", petDetached: true) == "combo"
            && DesktopPetPolicy.ResolveEffectiveCompactView("media", "clock", petDetached: true) == "media"
            && DesktopPetPolicy.ResolveEffectiveCompactView("pet", "clock", petDetached: false) == "pet");
    }

    private static void TestStrollEngine(Action<string, bool> check)
    {
        // 确定性 RNG：0.0 -> 静歇 6.0s，0.5 -> 散步 3.25s，0.8 -> 向右 (+1)
        double[] seq = [0.0, 0.5, 0.8, 0.0, 0.5, 0.2];
        int idx = 0;
        var engine = new DesktopPetStrollEngine(() => seq[idx++ % seq.Length]);

        // 未开启 / 暂停 / 非平静态保持静止
        var sDisabled = engine.Step(0.1, 500, 140, 0, 1920, enabled: false, paused: false, isCalmMood: true);
        var sPaused = engine.Step(0.1, 500, 140, 0, 1920, enabled: true, paused: true, isCalmMood: true);
        var sUncalm = engine.Step(0.1, 500, 140, 0, 1920, enabled: true, paused: false, isCalmMood: false);
        check("DesktopPet: StrollEngine 未开启/暂停/非平静态立即停稳零位移",
            !sDisabled.IsWalking && sDisabled.DeltaX == 0 && sDisabled.StepBobY == 0
            && !sPaused.IsWalking && sPaused.DeltaX == 0 && sPaused.StepBobY == 0
            && !sUncalm.IsWalking && sUncalm.DeltaX == 0 && sUncalm.StepBobY == 0);

        // 静歇 6.0s 后进入散步：向右移动、产生柔和起伏与正向视线
        idx = 0;
        engine.Reset();
        double x = 900;
        bool walkedDuringRest = false;
        for (int i = 0; i < 59; i++)
        {
            var r = engine.Step(0.1, x, 140, 0, 1920, enabled: true, paused: false, isCalmMood: true);
            if (r.IsWalking || r.DeltaX != 0) walkedDuringRest = true;
        }
        // 第 60 步（6.0s）切入散步
        var startWalk = engine.Step(0.1, x, 140, 0, 1920, enabled: true, paused: false, isCalmMood: true);
        var walkStep = engine.Step(0.1, x, 140, 0, 1920, enabled: true, paused: false, isCalmMood: true);
        x += walkStep.DeltaX;
        check("DesktopPet: StrollEngine 确定性静歇后起走，输出合理步幅、起伏与朝向",
            !walkedDuringRest
            && startWalk.IsWalking && startWalk.FacingX > 0.5
            && walkStep.IsWalking
            && walkStep.DeltaX > 2.0 && walkStep.DeltaX < 3.5
            && walkStep.StepBobY > 0.0 && walkStep.StepBobY <= DesktopPetStrollEngine.WalkBobAmplitudeDip + 1e-9
            && Math.Abs(walkStep.FacingX - DesktopPetStrollEngine.WalkFacingMagnitude) < 1e-9);

        // 撞右边界自动折返并严格保持在 [workLeft + 8, workRight - windowW - 8] 内
        double rightLimit = 1920 - 140 - DesktopPetStrollEngine.BoundaryMarginDip; // 1772
        double bx = rightLimit - 1.0;
        var hitRight = engine.Step(0.1, bx, 140, 0, 1920, enabled: true, paused: false, isCalmMood: true);
        bx += hitRight.DeltaX;
        var bouncedLeft = engine.Step(0.1, bx, 140, 0, 1920, enabled: true, paused: false, isCalmMood: true);
        bx += bouncedLeft.DeltaX;
        check("DesktopPet: StrollEngine 遇右边界严格钳制并自动反向折返",
            bx <= rightLimit + 1e-9
            && hitRight.FacingX < 0 // 撞墙即反转方向
            && bouncedLeft.DeltaX < 0
            && Math.Abs(bouncedLeft.FacingX + DesktopPetStrollEngine.WalkFacingMagnitude) < 1e-9);

        // 散步中途悬停暂停立即停稳
        var interrupted = engine.Step(0.1, bx, 140, 0, 1920, enabled: true, paused: true, isCalmMood: true);
        check("DesktopPet: StrollEngine 行走中悬停/拖拽暂停立即停稳归零步态",
            !interrupted.IsWalking && interrupted.DeltaX == 0 && interrupted.StepBobY == 0);
    }

    private static void TestSettingsClampAndRoundTrip(Action<string, bool> check)
    {
        var def = new Settings();
        check("DesktopPet: Settings 桌面宠出厂默认值符合契约",
            !def.PetDetached
            && Math.Abs(def.DesktopPetPosX - 0.88) < 1e-9
            && Math.Abs(def.DesktopPetPosY - 0.88) < 1e-9
            && def.DesktopPetScreenBounds == ""
            && def.DesktopPetSize == "medium"
            && !def.DesktopPetStroll
            && def.DesktopPetAlwaysOnTop
            && Settings.DesktopPetSizeValues.SequenceEqual(["small", "medium", "large"]));

        var dirty = new Settings
        {
            DesktopPetPosX = double.NaN,
            DesktopPetPosY = 2.5,
            DesktopPetScreenBounds = null!,
            DesktopPetSize = "huge",
        };
        dirty.ClampValues();
        check("DesktopPet: Settings.ClampValues 安全修正 NaN/越界坐标与非法尺寸档位",
            Math.Abs(dirty.DesktopPetPosX - 0.88) < 1e-9
            && Math.Abs(dirty.DesktopPetPosY - 1.0) < 1e-9
            && dirty.DesktopPetScreenBounds == ""
            && dirty.DesktopPetSize == "medium");

        string tempDir = Path.Combine(Path.GetTempPath(), "brimpod-dpet-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string? prev = Settings.DirectoryOverride;
        try
        {
            Settings.DirectoryOverride = tempDir;
            using (var s = new Settings
            {
                PetDetached = true,
                DesktopPetPosX = 0.22,
                DesktopPetPosY = 1.0,
                DesktopPetScreenBounds = "0,0,2560,1440",
                DesktopPetSize = "large",
                DesktopPetStroll = true,
                DesktopPetAlwaysOnTop = false,
            })
            {
                s.Save();
            }

            using var loaded = Settings.Load();
            check("DesktopPet: Settings 桌面宠 7 项字段 JSON 持久化往返完全一致",
                loaded.PetDetached
                && Math.Abs(loaded.DesktopPetPosX - 0.22) < 1e-9
                && Math.Abs(loaded.DesktopPetPosY - 1.0) < 1e-9
                && loaded.DesktopPetScreenBounds == "0,0,2560,1440"
                && loaded.DesktopPetSize == "large"
                && loaded.DesktopPetStroll
                && !loaded.DesktopPetAlwaysOnTop);
        }
        finally
        {
            Settings.DirectoryOverride = prev;
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void TestI18nCoverage(Action<string, bool> check)
    {
        static bool HasHan(string s)
        {
            foreach (char c in s)
                if (c is >= '\u4E00' and <= '\u9FFF') return true;
            return false;
        }

        string[] keys =
        [
            "放到桌面",
            "收回灵动岛",
            "松手收回灵动岛",
            "已在桌面悬浮",
            "桌面独立小宠",
            "可拖出宠物到桌面悬浮（支持 Alt 拖出与拖回吸附）",
            "桌面宠大小",
            "桌面宠偶尔散步",
            "开启后在桌面空闲时偶发小步溜达，默认原地安静陪伴",
            "桌面宠始终置顶",
            "桌面宠位置已重置",
            "小",
            "中等",
            "大",
            "小号",
            "中号",
            "大号",
            "偶尔散步",
            "大小",
            "始终置顶",
            "打开宠物伙伴",
            "欢迎回来 ♥",
            "按住 Alt 拖出到桌面，或点击按钮释放",
            "拖出宠物或点击放到桌面",
        ];

        try
        {
            I18n.SetLanguage("en");
            bool enOk = keys.All(k =>
            {
                string tr = I18n.T(k);
                return tr != k && !HasHan(tr);
            });

            I18n.SetLanguage("ja");
            bool jaOk = keys.All(k => !string.IsNullOrWhiteSpace(I18n.T(k)))
                        && I18n.T("放到桌面") == "デスクトップに出す"
                        && I18n.T("收回灵动岛") == "アイランドに戻す"
                        && I18n.T("欢迎回来 ♥") == "おかえり ♥";

            I18n.SetLanguage("zh-TW");
            bool twOk = keys.All(k => !string.IsNullOrWhiteSpace(I18n.T(k)))
                        && I18n.T("收回灵动岛") == "收回靈動島"
                        && I18n.T("已在桌面悬浮") == "已在桌面懸浮"
                        && I18n.T("打开宠物伙伴") == "開啟寵物夥伴";

            // 保护既有输入法徽标 "中" 不被误改
            I18n.SetLanguage("en");
            bool imePreserved = I18n.T("中") == "ZH";

            check("DesktopPet: 四语言 I18n 全部桌面宠词条完整覆盖且不破坏既有键",
                enOk && jaOk && twOk && imePreserved);
        }
        finally
        {
            I18n.SetLanguage("auto");
        }
    }
}
