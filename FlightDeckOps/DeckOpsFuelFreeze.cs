using System;
using HarmonyLib;
using SeaPower;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// **甲板上的飞机不耗油**（用户 2026-10-17："甲板上的飞机不应该消耗油量"）。
    ///
    /// 原版油耗只有两条入口：
    ///   · `Aircraft.UpdateFuelConsumption(float)` —— 飞行物理（`FixedWingFlightPhysics` /
    ///     `FormationFlightPhysics`）每帧调，按**飞行距离**扣 `RangeInKm`；
    ///   · `Helicopter.UpdateFuelConsumption()` —— `Helicopter.OnUpdate` 里 `if (_isInFlight)` 才调，
    ///     按游戏时间扣。
    ///
    /// 归 mod 管的飞机只要还在甲板（不是 `Airborne` / `Approaching` / `Launching`），
    /// 这两条入口一律**整天跳过**：不管它此刻误挂了什么物理控制器、`_isInFlight` 有没有被
    /// 别的原版状态改回 true，甲板停/滑行都不掉油。起飞（`Launching`，已交还原版）与在空中照旧消耗。
    /// </summary>
    internal static class DeckOpsFuelFreeze
    {
        /// <summary>这架现在算不算"在甲板上"（归 mod 管 + 非空中/进场/起飞交还阶段）。</summary>
        internal static bool IsDeckBound(ObjectBase ob)
        {
            try
            {
                DeckOpsAircraft e;
                if (!FlightDeckOpsRuntime.TryGet(ob, out e) || e == null) return false;
                switch (e.Phase)
                {
                    case DeckOpsPhase.Airborne:
                    case DeckOpsPhase.Approaching:
                    case DeckOpsPhase.Launching:   // 已交还原版起飞链 → 该耗就耗
                        return false;
                    default:
                        return true;
                }
            }
            catch { return false; }
        }
    }

    [HarmonyPatch(typeof(Aircraft), nameof(Aircraft.UpdateFuelConsumption))]
    internal static class DeckOpsNoDeckFuelAircraftPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(Aircraft __instance)
        {
            try { return !DeckOpsFuelFreeze.IsDeckBound(__instance); }
            catch { return true; }
        }
    }

    [HarmonyPatch(typeof(Helicopter), nameof(Helicopter.UpdateFuelConsumption))]
    internal static class DeckOpsNoDeckFuelHelicopterPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(Helicopter __instance)
        {
            try { return !DeckOpsFuelFreeze.IsDeckBound(__instance); }
            catch { return true; }
        }
    }
}
