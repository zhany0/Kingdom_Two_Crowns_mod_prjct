using System;
using BepInEx;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using Il2CppInterop.Runtime.Injection;
using UnityEngine;

namespace BetterKingdom
{
    [BepInPlugin(PluginInfo.PLUGIN_GUID, PluginInfo.PLUGIN_NAME, PluginInfo.PLUGIN_VERSION)]
    public class Plugin : BasePlugin
    {
        public override void Load()
        {
            // 将自定义 MonoBehaviour 注册进 IL2CPP 域，之后才能 AddComponent
            ClassInjector.RegisterTypeInIl2Cpp<MapOverlayBehaviour>();
            ClassInjector.RegisterTypeInIl2Cpp<ModWindowBehaviour>();
            ClassInjector.RegisterTypeInIl2Cpp<FeatureBehaviour>();

            // 绑定并读取功能开关的持久化配置（退出游戏后保留设置）
            ModWindowBehaviour.InitConfig(Config);
            // 增量 GC 错峰（把每秒一次的整堆回收摊到多帧；不支持的运行时自动保持原样）
            FeatureBehaviour.InitIncrementalGc();

            var go = new GameObject("BetterKingdom.MapOverlay");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            go.AddComponent<MapOverlayBehaviour>();
            go.AddComponent<ModWindowBehaviour>();
            go.AddComponent<FeatureBehaviour>();

            // 应用 IMGUI 中文字体补丁（移植自 KingdomMod.DevTools，移植后可安全删除该插件）
            var harmony = new Harmony(PluginInfo.PLUGIN_GUID);
            SafePatchAll(harmony, typeof(TextGeneratorValidatedSettingsPatch));
            // 模组窗口打开期间拦截游戏 ESC 暂停菜单
            SafePatchAll(harmony, typeof(GameTryShowMenuPatch));
            SafePatchAll(harmony, typeof(GameShowMenuIfInGamePatch));
            // 模组窗口打开期间屏蔽玩家输入（移动/坐骑技能/支付等游戏内交互）
            SafePatchAll(harmony, typeof(PlayerReceiveInputPatch));
            // 游玩态补写光标显示（游戏 CursorSystem 会隐藏系统光标，MOD 需要其常显）
            SafePatchAll(harmony, typeof(CursorSystemUpdatePatch));
            // 功能实现相关补丁：摇铃立即上船、禁用守墙排队
            SafePatchAll(harmony, typeof(EmbarkeeInstantBoardPatch));
            // 税官每日利息上限由原版 8 调整为 100
            SafePatchAll(harmony, typeof(BankerInterestCapPatch));
            // 摇铃选人窗口：付钱摇铃时拦截原生的召唤，先让玩家选择各职业带走人数
            SafePatchAll(harmony, typeof(BoatSummoningBellPayPatch));
            SafePatchAll(harmony, typeof(BoatSummonBellSelectPatch));
            SafePatchAll(harmony, typeof(WallQueueArcherDistributionPatch));
            SafePatchAll(harmony, typeof(WallQueueFreeArcherDistributionPatch));
            SafePatchAll(harmony, typeof(WallQueueKnightRankPatch));
            // 骑士去拿铁剑（盔甲）途中不被“回城墙驻守”打断
            SafePatchAll(harmony, typeof(KnightKeepArmorGrabPatch));
            SafePatchAll(harmony, typeof(WorkerStationSideOnEnablePatch));
            SafePatchAll(harmony, typeof(ChargeSquadPriorityPayPatch));
            SafePatchAll(harmony, typeof(ChargeSquadPriorityCanChargePatch));
            // 避怪强制：绕过原生 ShouldFlee 的“有活不避”闸门与 Scanner 固定 6 的探测半径限制
            SafePatchAll(harmony, typeof(WorkerForceFleePatch));
            SafePatchAll(harmony, typeof(ArcherForceFleePatch));
            // 回城驻守的工人进城后切回游戏原生 Shelter(1) 驻守（围墙内不再由 MOD 接管移动）
            // 目标位于游戏编译器生成的闭包类中，类名编号随版本变化，必须运行时动态定位
            WorkerPausedNativeShelterPatch.Apply(harmony);
        }

        /// <summary>
        /// 逐个类型应用补丁：游戏更新后个别目标方法可能改名/改签名，单个补丁失败不应阻断整个插件加载。
        /// </summary>
        private static void SafePatchAll(Harmony harmony, Type patchType)
        {
            try
            {
                harmony.PatchAll(patchType);
            }
            catch (Exception e)
            {
                FeatureBehaviour.NotePatchFailure(patchType.Name, e);
            }
        }
    }

    /// <summary>
    /// 游戏在 CursorSystem.Update 里决定系统光标的显隐（游玩态隐藏、菜单/解析界面强制显示）。
    /// MOD 的地图覆盖层需要游玩时光标常显，因此在它自己的 Update 之后再补写一次：
    /// 同一帧内 MOD 是最后写入者，不会与游戏争抢同一个状态，从根上避免光标频闪。
    /// （此前在 OnGUI 里写 Cursor 属 IMGUI 渲染阶段，Unity 应用不可靠，正是频闪的来源。）
    /// </summary>
    [HarmonyPatch(typeof(CursorSystem), "Update")]
    public static class CursorSystemUpdatePatch
    {
        public static void Postfix()
        {
            if (!MapOverlayBehaviour.CursorWanted) return;

            Cursor.visible = true;
            if (Cursor.lockState != CursorLockMode.None) Cursor.lockState = CursorLockMode.None;
        }
    }

    /// <summary>
    /// MOD 窗口打开期间拦截 Player 的输入接收（Rewired 输入路由入口），
    /// 屏蔽移动、坐骑技能、支付等一切游戏内玩家交互；窗口关闭后自动恢复。
    /// </summary>
    [HarmonyPatch(typeof(Player), "IControllable_ReceiveInput")]
    public static class PlayerReceiveInputPatch
    {
        private static bool Prefix() => !ModWindowBehaviour.IsOpen;
    }

    /// <summary>
    /// 修复 IL2CPP 下 IMGUI 动态字体渲染失败的补丁：
    /// fontSize 为 0 时 TextGenerator 无法生成文本顶点，中文等文本不显示。
    /// 此时用字体默认字号兜底并重置字形样式，让 IMGUI 中文标签正常渲染。
    /// </summary>
    [HarmonyPatch(typeof(TextGenerator), "ValidatedSettings")]
    public static class TextGeneratorValidatedSettingsPatch
    {
        public static bool Prefix(TextGenerationSettings settings)
        {
            // 快路径：字号正常时直接放行，不去碰 font 的 IL2CPP 属性
            // （本补丁对游戏与 MOD 的每一次文本生成都会执行，是全局最热的补丁之一）
            if (settings.fontSize != 0) return true;
            Font font = settings.font;
            if (font == null || !font.dynamic) return true;
            settings.fontSize = font.fontSize > 0 ? font.fontSize : 14;
            settings.fontStyle = FontStyle.Normal;
            return true;
        }
    }
}
