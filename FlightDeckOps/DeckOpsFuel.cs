using System;
using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// 加油区（步骤2）：只加油，不改挂载。
    ///
    ///   · 加油位**允许保持折叠**（挂满弹也允许）——折翼只看位子功能，加油不影响机翼。
    ///   · 可编辑加油流量（面板里逐机调整，FuelRateOverride；&lt;0 = 用 cfg 默认）。
    ///   · 加油所需时间用**飞机 ini 的燃油重量**算：需要补的油量(kg) ÷ 流量(kg/s)。
    ///     油量取自 AircraftParameters._maxFuel（机型 ini [Performance] MaxFuel）。
    /// </summary>
    internal static class DeckOpsFuel
    {
        /// <summary>进入加油区：算好本次要加多少、要多久。</summary>
        /// <summary>
        /// **取油量**（`cur` / `max`，kg）—— **直升机走 `Helicopter._hp`，固定翼走 `Aircraft.Ap`**。
        ///
        /// 用户 2026-10-11："直升机读取油量失败"：以前只认 `Aircraft`（`ac.Ap`），直升机走到这里
        /// 直接被判成"没有油量数据"⇒ maxFuel 读成 0 ⇒ 出库油量写不进去、面板显示 0%、
        /// **"低于起飞门限"被误拒**（日志：`海雕 1 油量 0 % 低于起飞门限 15 %`）。
        /// </summary>
        public static bool TryGet(ObjectBase obj, out float cur, out float max)
        {
            cur = 0f; max = 0f;
            try
            {
                var ac = obj as Aircraft;
                if (ac != null)
                {
                    if (ac.Ap == null) return false;
                    max = ac.Ap._maxFuel; cur = ac.Ap._currentFuelMass;
                    return max > 0f;
                }
                var h = obj as Helicopter;
                if (h != null)
                {
                    if (h._hp == null) return false;
                    max = h._hp._maxFuel; cur = h._hp._currentFuelMass;
                    return max > 0f;
                }
            }
            catch { /* 忽略 */ }
            return false;
        }

        /// <summary>这一架的油量比例（0..1）；取不到返回 0。</summary>
        public static float Fraction(ObjectBase obj)
        {
            float cur, max;
            if (!TryGet(obj, out cur, out max) || max <= 0f) return 0f;
            return UnityEngine.Mathf.Clamp01(cur / max);
        }

        /// <summary>
        /// **写回油量**：改 `_currentFuelMass`，并把 `RangeInKm` 一起按比例改 ——
        /// 原版 `OnUpdate` 每帧用 `RangeInKm` 反推 `_currentFuelMass`，不同步就白改
        /// （`Aircraft.cs` / `Helicopter.cs` 里都是 `_currentFuelMass = _maxFuel * RangeInKm / _maxRangeInKm`）。
        /// 加油走 `Aircraft.ReceiveFuel`（它会算航程），直升机没有那个方法，直接写。
        /// </summary>
        public static void SetOil(ObjectBase obj, float kg)
        {
            try
            {
                var ac = obj as Aircraft;
                if (ac != null && ac.Ap != null && ac.Ap._maxFuel > 0f)
                {
                    ac.Ap._currentFuelMass = kg;
                    obj.RangeInKm.Value = ac.Ap._maxRangeInKm * UnityEngine.Mathf.Clamp01(kg / ac.Ap._maxFuel);
                    return;
                }
                var h = obj as Helicopter;
                if (h != null && h._hp != null && h._hp._maxFuel > 0f)
                {
                    h._hp._currentFuelMass = kg;
                    obj.RangeInKm.Value = h._hp._maxRangeInKm * UnityEngine.Mathf.Clamp01(kg / h._hp._maxFuel);
                }
            }
            catch { /* 忽略 */ }
        }

        public static void Begin(DeckOpsAircraft e)
        {
            try
            {
                float cur0, max0;
                if (e == null || e.Vehicle == null || !TryGet(e.Vehicle, out cur0, out max0)) return;

                float need = max0 - cur0;
                if (need <= 1e-3f)
                {
                    e.FuelDuration = 0f;
                    e.FuelElapsed = 0f;
                    FlightDeckOpsDebug.Diag("FlightDeckOps: " + e.DisplayName + " 已是满油，无需加油");
                    return;
                }

                float rate = EffectiveRate(e);
                e.FuelDuration = rate > 0f ? need / rate : 0f;
                e.FuelElapsed = 0f;

                FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 开始加油 需补 "
                    + need.ToString("0") + "kg，流量 " + rate.ToString("0") + "kg/s，预计 "
                    + e.FuelDuration.ToString("0.#") + "s");
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: Fuel.Begin 异常: " + ex);
            }
        }

        /// <summary>每帧按流量补油。</summary>
        public static void Tick(DeckOpsAircraft e, float dt)
        {
            try
            {
                float cur, max;
                if (e == null || e.Vehicle == null || !TryGet(e.Vehicle, out cur, out max)) return;

                if (cur >= max - 1e-3f)
                {
                    e.FuelElapsed = e.FuelDuration;
                    return;
                }

                float rate = EffectiveRate(e);
                if (rate <= 0f)
                {
                    // 流量 0 = 瞬时加满（`ReceiveFuel` 只属于 `Aircraft` ⇒ 统一走 `SetOil`，直升机也认）
                    SetOil(e.Vehicle, max);
                    e.FuelElapsed = e.FuelDuration;
                    e.Job = DeckOpsSpotJob.None;
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 瞬时加满");
                    return;
                }

                float add = rate * dt;
                float actual;
                var acT = e.Vehicle as Aircraft;
                if (acT != null) actual = acT.ReceiveFuel(add, 1f, true);   // 固定翼：走原版（它会算航程）
                else
                {
                    float newKg = Mathf.Min(max, cur + add);
                    actual = newKg - cur;
                    SetOil(e.Vehicle, newKg);                               // 直升机：直接写（它没有 ReceiveFuel）
                }
                e.FuelElapsed += dt;

                float curAfter, maxAfter;
                TryGet(e.Vehicle, out curAfter, out maxAfter);
                if (actual <= 0f && curAfter >= maxAfter - 1e-3f)
                {
                    e.FuelElapsed = e.FuelDuration;
                    e.Job = DeckOpsSpotJob.None;
                    e.NeedsAttention = true;      // 甲板图上闪烁提示（选中后停）
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 加油完成");
                }
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: Fuel.Tick 异常: " + ex);
            }
        }

        /// <summary>
        /// 《到达加油位自动加油》巡检的间隔（秒，**游戏内时间** —— 用户 2026-10-14："自动加油需要用游戏内时间"）。
        /// 原来按 `Time.unscaledTime`（真实时间）节流，倍速下"每 5 秒"跟加油本身（`rate × GameTime.deltaTime`）
        /// 的时基不一致：100 倍速时真实 5 秒＝游戏内 500 秒，巡检等于几乎不跑。
        /// </summary>
        private const float AutoScanInterval = 5f;
        private static float _autoScanAccum;

        /// <summary>
        /// **每 5 秒巡检一次**（用户 2026-10-13："自动加油功能应该 5 秒检测一次加油位上是否有没油的飞机" /
        /// "检测甲板上的飞机是否在加油位上、是否没油、并且不在加油"）。
        ///
        /// 判据（**四条全满足才自动开加**）：
        ///   ① 在**带加油功能**的位子上停着（`IsParked` + 位子功能带 `Fueling`）；
        ///   ② **油没满**（`cur < max`）；
        ///   ③ **不在加油**（`FuelDuration > 0 && FuelElapsed < FuelDuration` 就跳过）；
        ///   ④ 也没在忙别的（正在整备的话不抢，等它整完下一轮巡检再接上）。
        /// 只在 cfg《到达加油位自动加油》开着时做（关掉就完全不自动）。
        ///
        /// 为什么要巡检而不只是"到位那一刻"：勾选是**运行时**开的（勾之前已经停在那儿的飞机不会自己开始），
        /// 而且中途被打断/让给别人之后也需要能自己接上。
        /// </summary>
        /// <param name="dt">游戏内时间增量（`GameTime.deltaTime`，由 `FlightDeckOpsDriver` 传）。</param>
        public static void TickAuto(float dt)
        {
            try
            {
                var cfg = FlightDeckOpsConfig.Loaded;
                if (cfg != null && !cfg.AutoRefuelOnArrival) return;       // 开关关掉 → 完全不自动
                if (dt > 0f) _autoScanAccum += dt;
                if (_autoScanAccum < AutoScanInterval) return;
                _autoScanAccum = 0f;

                var list = FlightDeckOpsRuntime.Snapshot();
                for (int i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    if (e == null || e.Vehicle == null || e.Vehicle.IsDestroyed) continue;
                    if (!e.IsParked) continue;                                        // ① 得停在位子上
                    if ((e.CurrentSpotFeatures & DeckOpsFeature.Fueling) == 0) continue;   // ① 位子得带加油功能
                    // ③④ **只有"作业真在进行中"才不抢**（加油/整备互斥）。以前这里写的是
                    //   `e.EffectiveJob == Service` —— 那玩意儿对**"整备+加油"的共同点**会把所有停在那儿的飞机
                    //   都当成"正在整备"跳过去（相位是 AtRearming，其实根本没开工）⇒ 共同点上的自动加油
                    //   永远不生效（用户 2026-10-13："加油位自动加油应该也对于共同点有效"）。
                    //   `JobInProgress` 才是"真在整备/加油且没收尾"，用它 ✔。
                    if (e.JobInProgress) continue;
                    float cur, max;
                    if (!TryGet(e.Vehicle, out cur, out max) || max <= 1f) continue;
                    if (cur >= max - 1f) continue;                                    // ② 已满油
                    e.Job = DeckOpsSpotJob.Fuel;                                      // 开加（Begin 里还会再判一次满油）
                    Begin(e);
                }
            }
            catch { /* 忽略 */ }
        }

        /// <summary>本机实际生效的加油流量（kg/s）。</summary>
        public static float EffectiveRate(DeckOpsAircraft e)
        {
            if (e != null && e.FuelRateOverride >= 0f) return e.FuelRateOverride;
            return DeckOpsTuning.FuelRate(e != null ? e.Deck : null);
        }

        /// <summary>面板改流量后重新计时。</summary>
        public static void OnRateChanged(DeckOpsAircraft e)
        {
            try
            {
                if (e == null) return;
                if (e.Phase == DeckOpsPhase.AtFueling) Begin(e);
            }
            catch { /* 忽略 */ }
        }
    }
}
