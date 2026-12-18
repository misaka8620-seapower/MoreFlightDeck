using System;
using System.Collections.Generic;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// 按条件**导入**原版【执行空中行动】状态（用户 2026-10-10："当有飞机在目标为起飞位、
    /// 或在排队位或降落航线时，为航母导入执行空中行动命令，原版的。当飞机离舰或着舰停止后移除这个状态。"）。
    ///
    /// 原版 `FlightDeck.OnUpdate` 每帧按"甲板上还有非 RTB / 非冷却 / 非等待的任务"算出
    /// `_baseObject._performingAirOps`；为真就把船推进 `VesselStates.PerformingAirOps`：
    ///   · 舰船状态栏写"执行空中行动"（`Status/PerformingAirOps`）；
    ///   · `onFixedUpdate` 把船开成迎风、速度顶到 20 节（降落/起飞需要的相对风）；
    ///   · 开降落灯、把时间加速钳到 `Globals._flightDeckTCLimit`。
    ///
    /// 归 mod 管的船，原版那套判据完全失效（mod 的飞机在大部分时间**没有 FlightDeckTask**，
    /// 原版会算出 false，降落时航母就不迎风了）→ 这里用 mod 自己的相位重新算：
    ///   · **需要**：有飞机处于 `MovingToLaunch`（派往/停在起飞位）、`Launching`（已交还原版、正在弹射滑跑）、
    ///     `Approaching`（排队区 + 进场航线 + 下滑着舰全程）；
    ///   · **移除**：飞机离舰（`Launching → Airborne`）或着舰停稳（`Approaching → PostLanding`）后自动为假。
    ///
    /// ⚠ 恢复原版语义的副作用：这段时间玩家舰会被原版 `WeaponSelector` 的
    ///   `_blockedByFlightDeck && _performingAirOps` 拦着**不能开火**，时间加速也会被钳到
    ///   `_flightDeckTCLimit` —— 两者都是原版"执行空中行动"的固有行为。
    /// </summary>
    [HarmonyPatch(typeof(FlightDeck), nameof(FlightDeck.OnUpdate))]
    internal static class DeckOpsPerformingAirOpsPatch
    {
        /// <summary>当前被本 mod 置为"执行空中行动"的舰（只在开/关真的切换时打日志）。</summary>
        private static readonly HashSet<ObjectBase> On = new HashSet<ObjectBase>();

        [HarmonyPostfix]
        private static void Postfix(FlightDeck __instance)
        {
            try
            {
                var ob = __instance != null ? __instance._baseObject : null;
                if (ob == null) return;
                if (!DeckOpsRegistry.IsEnabled(__instance)) return;      // 没启用 mod 的船照旧

                bool want = WantAirOps(__instance);

                // ★ **时间加速**（用户 2026-10-11："把在甲板上锁 30 倍速时间给删了，就 100 倍，
                //   只有降落锁 30 倍"；2026-10-12："有飞机在降落锁定状态的话，锁 30 倍速"）：
                //   甲板阶段不钳（`Globals._flightDeckTCLimit` 抬到 100）；**降落期间**的钳制改到
                //   每帧全局跑（见 `DeckOpsAirOpsTuning.Tick`），比挂在这个 postfix 上更可靠
                //   —— 这个 `OnUpdate` 不一定每帧都跑到。

                if (want && !ob._performingAirOps)
                {
                    ob._performingAirOps = true;
                    if (On.Add(ob))
                        FlightDeckOpsDebug.Info("FlightDeckOps: " + ob.getUIDAndName()
                            + " 进入【执行空中行动】（有飞机在起飞位/排队区/降落航线）");
                }
                else if (!want && ob._performingAirOps)
                {
                    ob._performingAirOps = false;
                    if (On.Remove(ob))
                        FlightDeckOpsDebug.Info("FlightDeckOps: " + ob.getUIDAndName()
                            + " 退出【执行空中行动】（飞机已离舰/着舰停稳）");
                }
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 空中行动状态异常（忽略）: " + e.Message);
            }
        }

        /// <summary>本舰是否有飞机在"目标起飞位 / 排队区 / 降落航线"。</summary>
        private static bool WantAirOps(FlightDeck deck)
        {
            try
            {
                var list = FlightDeckOpsRuntime.Snapshot();
                for (int i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    if (e == null || !ReferenceEquals(e.Deck, deck)) continue;
                    switch (e.Phase)
                    {
                        case DeckOpsPhase.MovingToLaunch:   // 派往 / 停在起飞位
                        case DeckOpsPhase.Launching:        // 已交还原版，正在弹射/滑跑（离舰前）
                        case DeckOpsPhase.Approaching:      // 排队区 + 进场航线 + 下滑着舰（停稳前）
                            return true;
                    }
                }
            }
            catch { /* 忽略 */ }
            return false;
        }
    }

    /// <summary>
    /// **补上原版"执行空中行动"里那段"顶到 20 节 + 保持直航向"**（用户 2026-10-11：
    /// "执行空中行动状态，应该还有航速条件，查一下"）。
    ///
    /// 原版 `VesselStates.PerformingAirOps.onFixedUpdate` 的判据是私有字段 **`_handlingPlane`**：
    /// 遍历 `_vessel._obp._flightDeck.FlightDeckTasks`，**只要有任务的载机是 `Aircraft` 且不是 VTOL** 就置真；
    /// 置真之后才走那一支 —— `SpeedCommand < 19.9 kn` 就 `SetSpeedCommand(new ConstantSpeed(20f, _vessel))`，
    /// 并且若无航向指令就 `SetCourse(当前航向)`（**保持直航向不转向**）。起降要的相对风就是这么来的。
    ///
    /// 而 mod 的飞机**大部分时间没有原版 `FlightDeckTask`**（甲板滑行/进场全由 mod 驱动）⇒ 原版永远认不出
    /// `_handlingPlane` ⇒ **航母在起降期间既不顶速、也不保持直航向** —— `DeckOpsAirOpsCut` 只拿到了
    /// 状态栏文案/降落灯/时间加速钳制那一半，这一半漏了。
    ///
    /// 补法：Prefix 里，只要本舰归 mod 管、且有**固定翼**处在 `MovingToLaunch / Launching / Approaching`，
    /// 就把 `_handlingPlane` 置真 —— 后面**照旧走原版那段逻辑**（顶 20 节、设舵、清航向），
    /// 语义与原版一致（直升机不是 `Aircraft`、VTOL 按原版也被排除）。
    /// </summary>
    [HarmonyPatch(typeof(VesselStates.PerformingAirOps), nameof(VesselStates.PerformingAirOps.onFixedUpdate))]
    internal static class DeckOpsAirOpsSpeedPatch
    {
        [HarmonyPrefix]
        private static void Prefix(object __instance)
        {
            try
            {
                var vessel = FieldRef.Get<Vessel>(__instance, "_vessel");
                if (vessel == null) return;
                var cfg = FlightDeckOpsConfig.Loaded;
                if (cfg != null && !cfg.AirOpsSpeedPush) return;      // 排查开关（cfg `AirOpsSpeedPush=0`）
                var obp = vessel._obp;
                var deck = obp != null ? obp._flightDeck : null;
                if (deck == null || !DeckOpsRegistry.IsEnabled(deck)) return;
                if (FieldRef.Get<bool>(__instance, "_handlingPlane")) return;   // 原版自己已经认出来了 → 别重复
                if (!HasFixedWingBusy(deck)) return;
                FieldRef.Set(__instance, "_handlingPlane", true);
            }
            catch { /* 忽略 */ }
        }

        /// <summary>本舰有没有**固定翼**在起降流程里（照原版语义：直升机/VTOL 不算）。</summary>
        private static bool HasFixedWingBusy(FlightDeck deck)
        {
            try
            {
                var list = FlightDeckOpsRuntime.Snapshot();
                for (int i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    if (e == null || !ReferenceEquals(e.Deck, deck)) continue;
                    if (e.Phase != DeckOpsPhase.MovingToLaunch && e.Phase != DeckOpsPhase.Launching
                        && e.Phase != DeckOpsPhase.Approaching) continue;
                    var ac = e.Vehicle as Aircraft;
                    if (ac == null) continue;                                  // 直升机不是 Aircraft
                    if (ac.Ap != null && ac.Ap._isVTOL) continue;               // VTOL 不吃甲板风（原版也不认）
                    return true;
                }
            }
            catch { /* 忽略 */ }
            return false;
        }
    }
}

namespace FlightDeckOpsMod
{
    /// <summary>
    /// 把**原版那道"执行空中行动就把时间加速钳到 30"的上限抬到 100**（＝游戏上限）——
    /// 于是**甲板阶段（出库/滑行/分区/起飞）不再钳速**（用户 2026-10-11："把在甲板上锁 30 倍速时间给删了，
    /// 就 100 倍，只有降落锁 30 倍"）；**降落那一段**由
    /// `DeckOpsPerformingAirOpsPatch.ApplyTimeCompression` 自己钳到 `LandingTimeCompression`。
    /// 每帧确保一次（很便宜）—— 别的 mod / 读档可能把它改回去。
    /// </summary>
    internal static class DeckOpsAirOpsTuning
    {
        private static bool _tcClamped;      // 上个 tick 是否因为我们压过速（只为少打日志）

        public static void Tick()
        {
            try
            {
                // ① 抬高"执行空中行动"的时间加速上限 → 甲板阶段（出库/滑行/分区）不钳速
                if (Globals._flightDeckTCLimit != 100f) Globals._flightDeckTCLimit = 100f;

                // ② 降落/起飞期间钳速：
                //    `GameTime.fixedDeltaTime = Time.fixedDeltaTime * 倍速 / 10`，20~30 倍以上固定步长变得很粗，
                //    最后进近会跨过降落点；大型机（P-42）滑到起飞位/交还原版起飞时也会一步跨过头 ⇒ 判坠毁。
                bool landing = AnyLanding();
                bool launch = AnyLaunchOps();
                float lim = 0f;
                if (landing) lim = LandingTCLimit();
                if (launch)
                {
                    float l = LaunchTCLimit();
                    lim = lim > 0f ? Mathf.Min(lim, l) : l;
                }

                if (lim > 0f && GameTime.TimeCompression > lim)
                {
                    GameTime.SetTimeCompression(lim);
                    if (!_tcClamped)
                    {
                        _tcClamped = true;
                        FlightDeckOpsDebug.Info("FlightDeckOps: " + (launch ? "起飞" : "降落")
                            + "期间 → 时间加速钳到 " + lim.ToString("0") + " 倍");
                    }
                }
                else if (_tcClamped)
                {
                    _tcClamped = false;
                    FlightDeckOpsDebug.Info("FlightDeckOps: 起飞/降落结束 → 时间加速不再钳制（停在 "
                        + GameTime.TimeCompression.ToString("0") + " 倍，玩家可再手动加）");
                }
            }
            catch { /* 忽略 */ }
        }

        /// <summary>降落期间的时间加速上限（cfg `LandingTimeCompression`，默认 30；0/负 = 不钳）。</summary>
        private static float LandingTCLimit()
        {
            var cfg = FlightDeckOpsConfig.Loaded;
            return cfg != null && cfg.LandingTimeCompression > 0f ? cfg.LandingTimeCompression : 30f;
        }

        /// <summary>起飞（滑向/到达起飞位/交还原版）期间的时间加速上限（默认 30；0/负 = 不钳）。</summary>
        private static float LaunchTCLimit()
        {
            var cfg = FlightDeckOpsConfig.Loaded;
            return cfg != null && cfg.LaunchTimeCompression > 0f ? cfg.LaunchTimeCompression : 30f;
        }

        /// <summary>有没有飞机在滑向/停在/交还原版起飞位。</summary>
        private static bool AnyLaunchOps()
        {
            try
            {
                var list = FlightDeckOpsRuntime.Snapshot();
                for (int i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    if (e == null || e.Deck == null || !DeckOpsRegistry.IsEnabled(e.Deck)) continue;
                    switch (e.Phase)
                    {
                        case DeckOpsPhase.MovingToLaunch:
                        case DeckOpsPhase.MovingToLaunchHold:
                        case DeckOpsPhase.AtLaunchHold:
                        case DeckOpsPhase.AtLaunchReady:
                        case DeckOpsPhase.Launching:
                            return true;
                    }
                }
            }
            catch { /* 忽略 */ }
            return false;
        }

        /// <summary>
        /// 有没有飞机处在**降落锁定**期间：`Approaching` 且已过排队区（进场航线 → 下滑 → 拉平 → 滑跑），
        /// 或已触舰、还在降落锁定（`LockdownRemaining &gt; 0`）。返航/排队区不算 —— 那时不用钳。
        /// </summary>
        private static bool AnyLanding()
        {
            try
            {
                var list = FlightDeckOpsRuntime.Snapshot();
                for (int i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    if (e == null) continue;
                    if (e.Deck == null || !DeckOpsRegistry.IsEnabled(e.Deck)) continue;
                    if (e.LockdownRemaining > 0f) return true;              // 触舰后的降落锁定
                    if (e.Phase != DeckOpsPhase.Approaching) continue;
                    if (e.ApproachStage == DeckOpsApproachStage.Return) continue;
                    if (e.ApproachStage == DeckOpsApproachStage.Holding) continue;
                    return true;
                }
            }
            catch { /* 忽略 */ }
            return false;
        }
    }
}
