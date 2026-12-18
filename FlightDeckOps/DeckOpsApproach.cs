using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// **mod 接管"进入降落航线 + 降落"整段**（用户 2026-10-10 定调：
    /// "飞机一返航就自动接管，一路接管到停稳（含着舰物理）"）。
    ///
    /// 原版降落链是：`Order.ReturnToBase → FlightDeck.createReturnTask`
    ///   → ReturnTask：ReturnToBase（飞回舰）→ HoldingPattern（排队盘旋）→ Circuit（绕圈）
    ///   → onExit → createRecoveryTask → RecoveryTask：Approach（短下滑道）→ Rollout（滑跑）
    ///   → ClearRunway → … → DeSpawn。
    ///
    /// 现在对**启用了 mod 的玩家舰**：拦下 `createReturnTask / createCircuitTask / createRecoveryTask`
    /// （都是"创建原版降落任务"的唯一入口），改由本模块驱动：
    ///   · Return —— 让飞机自己飞向本舰（照抄原版 ReturnToBase 的航点做法）；
    ///   · Glide  —— 选中降落点 + 升降机（照抄原版 TryGetRecoveryPoint 的过滤），生成一条
    ///               由 mod 决定长度/角度的下滑道航点，并按 `_approachVelocity` 设速；
    ///   · Float  —— 航点走完后直接追踪降落点（照抄原版 Approach.onUpdate 的 commandPositionOverride 那套）；
    ///   · Rollout—— 触舰后切甲板滑行物理、滑跑减速到停下（照抄原版 Rollout），
    ///               停下后交回既有的 `PostLanding` 就地待命（回收点先占着，被派走时还）。
    ///
    /// ⚠ 拦下任务创建后飞机就**没有原版 FlightDeckTask**了 —— 状态推进全在本模块，
    ///   所以每个阶段都有超时兜底，避免卡死。
    /// </summary>
    internal static class DeckOpsApproach
    {
        /// <summary>触舰判定（照抄原版 Approach.IsFinished）：水平偏差阈值 0.29761875 m。</summary>
        private const float TouchTolerance = 0.29761875f;

        /// <summary>返航阶段每多少秒重发一次"飞向本舰"航点（防漂走/被别的逻辑清掉）。</summary>
        private const float ReturnRepublishInterval = 30f;

        /// <summary>滑跑减速超过这个秒数就强制收尾（防卡在跑道上）。</summary>
        private const float RolloutTimeout = 30f;

        /// <summary>
        /// 着舰停稳要建一个原版 RecoveryTask（走它的 ClearRunway → 已有 mod 接管逻辑，
        /// 顺便给飞机一个原版 Taxi 状态机 —— mod 的甲板滑行驱动入口才有效）。
        /// 这个标志让那次创建放行，别被我们自己的 Prefix 拦掉。
        /// </summary>
        internal static bool AllowCreate;

        // ------------------------------------------------------------------
        //  Patch 入口
        // ------------------------------------------------------------------

        /// <summary>这三个"创建原版降落任务"的入口都走它。返回 true = mod 已接管（拦下原方法）。</summary>
        public static bool TakeOver(FlightDeck deck, ObjectBase obj)
        {
            try
            {
                if (deck == null || obj == null) return false;
                if (AllowCreate) return false;          // 着舰收尾自己建的那个任务要放行
                if (!DeckOpsRegistry.IsEnabled(deck)) return false;
                if (!(obj is Aircraft) && !(obj is Helicopter)) return false;
                var cfg = FlightDeckOpsConfig.Loaded;
                if (cfg != null && !cfg.TakeOverLanding) return false;
                return Begin(obj, deck);
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: 接管降落异常: " + ex.Message);
                return false;
            }
        }

        /// <summary>开始 mod 接管降落（幂等）。**编队的僚机会一起被接管**。</summary>
        public static bool Begin(ObjectBase obj, FlightDeck deck)
        {
            bool ok = BeginOne(obj, deck);
            if (ok) TryTakeOverFormation(obj, deck);
            return ok;
        }

        /// <summary>
        /// 编队一起进入 mod 降落流程（用户 2026-10-10："排队区的机制需要编队能一起进入排队"）。
        ///
        /// 原版机制（`HoldingPattern`）：编队的**每架飞机各自都有一个 ReturnTask / HoldingPattern**
        /// （`Order.ReturnToBase` 对每架都 `createReturnTask`），各自飞自己的等待航点、各自去抢降落位；
        /// **leader 抢到降落位那一刻才 `Formation.Disband()`**，其余各自排队。
        /// 所以这里在接管 leader 时，把**正在跟随编队**的僚机也一并接管，它们才会一起进排队区。
        /// </summary>
        private static void TryTakeOverFormation(ObjectBase obj, FlightDeck deck)
        {
            try
            {
                if (obj == null || !obj.IsFormationLeader || obj.Formation == null) return;
                var stations = obj.Formation.Stations;
                if (stations == null) return;
                for (int i = 0; i < stations.Count; i++)
                {
                    var st = stations[i];
                    var u = st != null ? st.UnitObject : null;
                    if (u == null || ReferenceEquals(u, obj)) continue;
                    if (!(u is Aircraft) && !(u is Helicopter)) continue;
                    if (!u.FollowingFormation) continue;
                    if (BeginOne(u, deck))
                    {
                        // 记成"随编队的僚机"：它没有 RTB 指令，解散编队后不能被"接到新指令"那条误中止
                        FlightDeckOpsRuntime.TryGet(u, out var we);
                        if (we != null) we.FormationWing = true;
                        FlightDeckOpsDebug.Info("FlightDeckOps: " + u.getUIDAndName()
                            + " 随编队进入 mod 降落流程（跟随 " + obj.getUIDAndName() + "）");
                    }
                }
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: TryTakeOverFormation 异常: " + ex.Message);
            }
        }

        /// <summary>
        /// **编队解散后，给"航点被清掉"的僚机按当前阶段重发航线**（用户 2026-10-16 报的
        /// "跳过降落主航线"就是这里漏了）。
        ///
        /// 只在**航点确实没了**（`GetNumberOfWaypoints() &lt;= 1`）时才重发：正常还在飞的僚机
        /// （航点还有好几个）不动它，免得把人家已经飞了一半的航线重置回起点。
        /// 阶段对应关系：`Glide`＝主航线（`StartGlide`）、`Holding`＝等待航点（`ReissueHoldWaypoints`）。
        /// </summary>
        private static void ResendRouteAfterDisband(ObjectBase u, FlightDeck deck)
        {
            try
            {
                DeckOpsAircraft we;
                if (!FlightDeckOpsRuntime.TryGet(u, out we) || we == null) return;
                if (we.Phase != DeckOpsPhase.Approaching) return;

                int n;
                try { n = u.GetNumberOfWaypoints(); } catch { n = 0; }
                if (n > 1) return;                                   // 还在飞 → 别动它

                if (we.ApproachStage == DeckOpsApproachStage.Holding)
                {
                    ReissueHoldWaypoints(we, u, deck);
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + we.DisplayName
                        + " 编队解散后航点被清 → 重发等待航点（不跳主航线）");
                }
                else if (we.ApproachStage == DeckOpsApproachStage.Glide)
                {
                    if (StartGlide(we, u, deck))
                        FlightDeckOpsDebug.Info("FlightDeckOps: " + we.DisplayName
                            + " 编队解散后航点被清 → 重发主航线（不跳主航线）");
                }
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: ResendRouteAfterDisband 异常: " + ex.Message);
            }
        }

        /// <summary>接管**单架**飞机（Begin 的实际实现）。</summary>
        private static bool BeginOne(ObjectBase obj, FlightDeck deck)
        {
            try
            {
                if (obj == null || deck == null || deck._baseObject == null) return false;

                DeckOpsAircraft e;
                if (!FlightDeckOpsRuntime.TryGet(obj, out e) || e == null)
                    e = FlightDeckOpsRuntime.Track(obj, deck);
                if (e == null) return false;

                if (e.Phase == DeckOpsPhase.Approaching)
                {
                    // ★ **残留阶段保护**（用户 2026-10-19："从 CAP 区返航的飞机没进排队区，
                    //   直接进了降落航线"）：飞机被 AirOps 派出去巡逻后，条目可能还停在上一次的
                    //   `Final/Float/Rollout`。原样沿用会跳过 Return→Holding 排队，直接进近。
                    //   判据：离本舰还很远（> 2×进场距离）却处在最后进近/拉平/滑跑阶段 ⇒ 重置返航。
                    bool stale = e.ApproachStage == DeckOpsApproachStage.Glide
                              || e.ApproachStage == DeckOpsApproachStage.Final
                              || e.ApproachStage == DeckOpsApproachStage.Float
                              || e.ApproachStage == DeckOpsApproachStage.Rollout
                              || e.ApproachStage == DeckOpsApproachStage.HeloLand;
                    if (stale)
                    {
                        float start = FlightDeckOpsConfig.Loaded != null
                            ? FlightDeckOpsConfig.Loaded.ApproachStartDistance : 1800f;
                        float dist = 0f;
                        try
                        {
                            Vector3 d = obj.transform.position - deck._baseObject.transform.position;
                            d.y = 0f; dist = d.magnitude;
                        }
                        catch { }
                        if (dist > Mathf.Max(1f, start) * 2f)
                        {
                            e.ApproachStage = DeckOpsApproachStage.Return;
                            e.ApproachTimer = 0f;
                            e.ApproachPointSection = "";
                            e.ApproachElevatorSection = "";
                            e.LandedHold = false;
                            e.CurrentSection = "";
                            e.TargetSection = "";
                            e.CurrentZone = DeckOpsRole.None;
                            e.TargetZone = DeckOpsRole.None;
                            obj.isLanding = true;
                            obj._flightDeckState = "Approach";
                            obj.RemoveWaypoints();
                            obj.CommandPosition = deck._baseObject._geoPosition;
                            obj.SetRelativeWaypointTask(Vector3.zero, deck._baseObject);
                            FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName
                                + " 残留进近阶段（距本舰 " + (dist / 27.559496f).ToString("0")
                                + " NM）→ 重置为返航，先回原版排队区");
                        }
                    }
                    return true;   // 已经在流程里
                }
                // 已经停在甲板上/机库里的不算"返航"（Phase 还是新建条目默认的 Hangar 时视为未追踪，要接管）
                // ★ 但**真正在空中的飞机**无论条目停在哪个阶段都必须走返航链：以前这里直接
                //   返回 false，原版 `RecoveryTask` 就被放行 ⇒ 个别飞机（条目相位残留成
                //   Launching/Recalling 等）直接进降落航线（用户 2026-10-19："仍然会有一架"）。
                if (e.Phase != DeckOpsPhase.Airborne && e.Phase != DeckOpsPhase.Hangar)
                {
                    bool flying = false;
                    try
                    {
                        if (obj.transform.parent == null)
                        {
                            if (obj is Aircraft acFly) flying = acFly._isInFlight;
                            else if (obj is Helicopter hFly) flying = hFly._isInFlight;
                        }
                    }
                    catch { }
                    if (!flying) return false;
                }

                e.Deck = deck;
                e.Phase = DeckOpsPhase.Approaching;
                e.ApproachStage = DeckOpsApproachStage.Return;
                e.ApproachTimer = 0f;
                e.PrevWaypointCount = -1;
                e.GlideIssuedAt = 0;
                e.GlidePointCount = 0;
                e.GlideReissues = 0;
                e.ApproachPointSection = "";
                e.ApproachElevatorSection = "";
                e.CurrentSection = "";
                e.TargetSection = "";
                e.CurrentZone = DeckOpsRole.None;
                e.TargetZone = DeckOpsRole.None;
                e.HoldingNow = false;
                e.HoldLaps = 0;
                e.HoldElapsed = 0f;
                e.LandedHold = false;
                e.JustLanded = false;
                e.Route.Clear();

                obj.isLanding = true;
                obj._flightDeckState = "Approach";     // 非空 → Order.ReturnToBase 不会重复创建原版任务
                obj.RemoveWaypoints();
                obj.CommandPosition = deck._baseObject._geoPosition;
                obj.SetRelativeWaypointTask(Vector3.zero, deck._baseObject);   // 先飞向本舰

                FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 返航 → mod 接管降落（进场航线由 mod 控制）");
                return true;
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: Approach.Begin 异常: " + ex.Message);
                return false;
            }
        }

        // ------------------------------------------------------------------
        //  每帧推进（由 FlightDeckOpsDriver.Update 调）
        // ------------------------------------------------------------------

        public static void Tick(float dt)
        {
            try
            {
                var list = FlightDeckOpsRuntime.Snapshot();
                for (int i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    if (e == null || e.Phase != DeckOpsPhase.Approaching) continue;
                    TickOne(e, dt);
                }
                // 《自动清空着舰区》的**重试派位 + 腾位**（每 2 秒一次）
                // ⚠ 用**游戏内时间**（用户 2026-10-14："我说的时间都是游戏时间，都要改"）——
                //   以前是 `Time.unscaledTime`（真实时间），倍速下和别的计时不是一个时基。
                //   同时留一道**真实时间的下限**（0.25 s）：这条巡检会做寻路（Dijkstra），
                //   100 倍速下"每 2 游戏秒"＝每 0.02 秒墙钟 ≈ 每帧跑一次，太贵了。
                if (GameTime.missionElapsedTime >= _nextAutoClear && Time.unscaledTime >= _nextAutoClearReal)
                {
                    _nextAutoClear = GameTime.missionElapsedTime + 2f;
                    _nextAutoClearReal = Time.unscaledTime + 0.25f;
                    AutoClearMaintenance();
                }
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: Approach.Tick 异常: " + ex.Message);
            }
        }

        /// <summary>下次巡检的时刻（**游戏内时间**，`GameTime.missionElapsedTime` 是 double）。</summary>
        private static double _nextAutoClear;
        /// <summary>同一道闸的**真实时间下限**（防止高倍速下这条会寻路的巡检每帧都跑）。</summary>
        private static float _nextAutoClearReal;

        /// <summary>
        /// 《自动清空着舰区》的两件收尾活（用户 2026-10-12）：
        ///   ① 落地停稳后**没派出去**（`PostLanding` + `ParkedOnRunway`）的，每 2 s **重试一次**自动派位；
        ///   ② **没有可用存放位**时，把**已满**的升降机（该机能用的停机位全占、上面停着待命飞机）
        ///      **回收到机库**，腾出升降机位——**只在这个前提下触发**。
        /// </summary>
        private static void AutoClearMaintenance()
        {
            var cfg = FlightDeckOpsConfig.Loaded;
            bool recall = cfg != null && cfg.AutoRecallToHangar;
            if (!recall && (cfg == null || !cfg.AutoClearLandingArea)) return;
            try
            {
                var list = FlightDeckOpsRuntime.Snapshot();
                var decks = new List<FlightDeck>();
                for (int i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    if (e == null || e.Deck == null || !DeckOpsRegistry.IsEnabled(e.Deck)) continue;
                    if (!decks.Contains(e.Deck)) decks.Add(e.Deck);
                    if (e.Phase == DeckOpsPhase.PostLanding && e.ParkedOnRunway)
                    {
                        if (recall) TryAutoRecallToHangar(e);       // 自动回收：重试最近升降机
                        else TryAutoClearLandingArea(e);            // 自动停机：重试派位
                    }
                }
                if (recall) return;   // 自动回收模式下不需要"腾存放位"那套
                for (int i = 0; i < decks.Count; i++)
                {
                    var deck = decks[i];
                    if (HasFreeParkingSpot(deck)) continue;          // 还有空存放位 → 不回收
                    TryAutoRecallFullElevators(deck);                // ② 没空位才把"满"的梯回收进机库
                }
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: AutoClearMaintenance 异常: " + ex.Message);
            }
        }

        /// <summary>这艘船还有**没被占/预定**的存放位（分区点）吗 —— 自动回收机库的触发判据。</summary>
        private static bool HasFreeParkingSpot(FlightDeck deck)
        {
            try
            {
                var prof = DeckOpsRegistry.GetOrCreate(deck);
                if (prof == null || deck == null || deck._taxiPoints == null) return false;
                for (int i = 0; i < deck._taxiPoints.Count; i++)
                {
                    var tp = deck._taxiPoints[i];
                    if (tp == null || string.IsNullOrEmpty(tp._sectionName)) continue;
                    if (!prof.Features.ContainsKey(tp._sectionName)) continue;            // 不是分区点
                    // 与自动派位同一套"可用"判据（含互斥/挡路）
                    if (DeckOpsZones.SpotUsable(deck, tp._sectionName, null)) return true;
                }
            }
            catch { /* 忽略 */ }
            return false;
        }

        /// <summary>
        /// **没有可用存放位**时，把**已满**的升降机回收到机库（用户 2026-10-12）。
        /// "已满"＝该梯用 `FreeSlotCount` 算没有空位（含单/双点互斥），且上面还停着 `OnElevator` 的飞机。
        /// 给正在进近的飞机**预留**的梯（`ApproachElevatorSection`）不动。
        /// </summary>
        private static void TryAutoRecallFullElevators(FlightDeck deck)
        {
            try
            {
                if (deck == null || deck._elevators == null) return;
                for (int i = 0; i < deck._elevators.Count; i++)
                {
                    var el = deck._elevators[i];
                    if (el == null || string.IsNullOrEmpty(el._sectionName)) continue;
                    if (DeckOpsElevatorMulti.FreeSlotCount(deck, el) > 0) continue;          // 还有空位 → 不算满
                    if (ReservedForLanding(deck, el._sectionName)) continue;                 // 降落预留 → 别动
                    var occ = DeckOpsElevatorMulti.OccupantsOf(deck, el);
                    if (occ == null || occ.Count == 0) continue;
                    DeckOpsAircraft first = null;
                    for (int k = 0; k < occ.Count; k++)
                    {
                        DeckOpsAircraft o;
                        if (FlightDeckOpsRuntime.TryGet(occ[k].Value, out o) && o != null
                            && o.Phase == DeckOpsPhase.OnElevator) { first = o; break; }
                    }
                    if (first == null) continue;
                    if (DeckOpsLanding.RecallToHangar(first))
                        FlightDeckOpsDebug.Info("FlightDeckOps: 没有可用存放位 → 已满的升降机 "
                            + el._sectionName + " 自动回收到机库（腾位）");
                }
            }
            catch { /* 忽略 */ }
        }

        /// <summary>这台梯是不是有飞机被指派要在它上面降落（进近中已选梯）→ 别动它。</summary>
        /// <summary>这台升降机是不是被"正在进场降落的那一架"预定着（`GoToElevator` 挑梯时也要避开它）。</summary>
        public static bool ReservedForLanding(FlightDeck deck, string elevatorSection)
        {
            try
            {
                var list = FlightDeckOpsRuntime.Snapshot();
                for (int i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    if (e == null || !ReferenceEquals(e.Deck, deck)) continue;
                    if (!string.IsNullOrEmpty(e.ApproachElevatorSection)
                        && string.Equals(e.ApproachElevatorSection, elevatorSection, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch { /* 忽略 */ }
            return false;
        }

        /// <summary>
        /// 这架飞机在这台梯上想停哪一位（**0 起**）：**允许多点就选靠后的存放位（双点）**，
        /// 否则返回 -1（交给 mod 自动挑第 0 位/主点）。用户 2026-10-12："允许双点则选择双点"。
        /// </summary>
        private static int WantedSlot(FlightDeck deck, Elevator el, ObjectBase veh)
        {
            try
            {
                if (deck == null || el == null || veh == null) return -1;
                if (!DeckOpsElevatorSlots.AllowsMultiSlot(deck, el, veh)) return -1;
                int n = DeckOpsElevatorMulti.SlotCount(deck, el);
                if (n < 2) return -1;
                var occ = DeckOpsElevatorMulti.OccupantsOf(deck, el);
                var used = new HashSet<int>();
                if (occ != null) for (int i = 0; i < occ.Count; i++) used.Add(occ[i].Key);
                for (int i = n - 1; i >= 1; i--) if (!used.Contains(i)) return i;   // 靠后的空存放位优先
            }
            catch { /* 忽略 */ }
            return -1;
        }

        // ------------------------------------------------------------------
        //  「同航点间隔」判据（用户 2026-10-13）：
        //   记录**每个航点**最近一次被**哪架飞机**在**什么游戏时间**走完；某架走完该航点时，
        //   若上一次是**别的飞机**、且间隔 < cfg `ApproachWaypointInterval`（默认 20s）⇒ 它跟得太紧
        //   → **打回排队区重新排队**（飞满一圈再重新抢降落位）。0/负 = 不启用。
        // ------------------------------------------------------------------
        private static readonly ConditionalWeakTable<FlightDeck, Dictionary<string, KeyValuePair<ObjectBase, double>>> WpPassed =
            new ConditionalWeakTable<FlightDeck, Dictionary<string, KeyValuePair<ObjectBase, double>>>();

        private static Dictionary<string, KeyValuePair<ObjectBase, double>> WpTable(FlightDeck deck)
        {
            if (deck == null) return null;
            Dictionary<string, KeyValuePair<ObjectBase, double>> m;
            if (!WpPassed.TryGetValue(deck, out m))
            {
                m = new Dictionary<string, KeyValuePair<ObjectBase, double>>(StringComparer.OrdinalIgnoreCase);
                WpPassed.Add(deck, m);
            }
            return m;
        }

        private static float WaypointInterval()
        {
            var cfg = FlightDeckOpsConfig.Loaded;
            return cfg != null ? cfg.ApproachWaypointInterval : 20f;
        }

        /// <summary>把"降落占用的位置"（降落点 + 升降机）还回去 —— 用于"间隔太紧被打回排队区"时。
        /// 不动机头/相位（那由 `StartHolding` 接管）；下一轮放行时 `StartGlide` 会重新占。</summary>
        private static void ReleaseApproachSlots(DeckOpsAircraft e)
        {
            try
            {
                var rp = ResolveApproachPoint(e);
                var obj = e == null ? null : e.Vehicle;
                if (rp != null && obj != null)
                {
                    try { rp.ReleaseObject(obj); rp._serviceState = FlightDeckPoint.ServiceState.Free; } catch { /* 忽略 */ }
                }
                TryReleaseElevator(e);
            }
            catch { /* 忽略 */ }
        }

        /// <summary>
        /// 每架降落中的飞机都走一遍：发现"刚刚走完一个航点"→ 查这张表（**先查后记**，好跟前机比）：
        /// 若前机是别人、且间隔不够 → **打回排队区**；否则记下"我走完了这个航点"的时间。
        /// </summary>
        private static void TickWaypointSpacing(DeckOpsAircraft e, ObjectBase obj, FlightDeck deck)
        {
            try
            {
                // ★ **只管"已经进入降落航线"的飞机**（用户 2026-10-13："只读进入降落航线的飞机"）——
                //   排队区（`Holding`）/返航（`Return`）/滑跑（`Rollout`）那几段的"航点"不是进近航线上的点
                //   （排队区的是 `HoldingPattern_i`），拿它们比间隔既没意义、又会让排队里的飞机被误打回。
                if (e.ApproachStage != DeckOpsApproachStage.Glide
                    && e.ApproachStage != DeckOpsApproachStage.Final
                    && e.ApproachStage != DeckOpsApproachStage.HeloLand) return;

                int wn;
                try { wn = obj.GetNumberOfWaypoints(); } catch { return; }
                if (wn < 0) return;

                bool justFinished = e.PrevWaypointCount >= 0 && wn < e.PrevWaypointCount
                                    && !string.IsNullOrEmpty(e.LastWpName);
                if (justFinished)
                {
                    // ★ **每过一个航点就把这一阶段的"降落速度"重新压回去**（用户 2026-10-14：
                    //   "在降落主航线…能指定速度且覆盖设置的速度，我希望在降落主航线的每一个路点上都设置好
                    //    降落速度，让它到下一个路点就能减速到正常"）—— 玩家（或别处）把速度改了，
                    //   飞机**到下一个航点就被拉回额定值**，不会一路带着错的速度落地。
                    ReassertApproachSpeed(e, obj, deck);

                    float limit = WaypointInterval();
                    var tbl = WpTable(deck);
                    bool tooClose = false;
                    KeyValuePair<ObjectBase, double> prev;
                    if (limit > 0f && tbl != null && tbl.TryGetValue(e.LastWpName, out prev)
                        && prev.Key != null && !ReferenceEquals(prev.Key, obj))
                    {
                        double gap = GameTime.missionElapsedTime - prev.Value;
                        if (gap < limit)
                        {
                            tooClose = true;
                            string pn = "?";
                            try { pn = prev.Key.getUIDAndName(); } catch { /* 忽略 */ }
                            FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 与前机在航点 "
                                + e.LastWpName + " 只隔 " + gap.ToString("0.#") + "s（< " + limit.ToString("0")
                                + "s，前机 " + pn + "）→ **打回排队区重新排队**");
                        }
                    }
                    if (tbl != null) tbl[e.LastWpName] = new KeyValuePair<ObjectBase, double>(obj, GameTime.missionElapsedTime);
                    if (tooClose)
                    {
                        // ★ **打回只返回到"排队区的倒数第二点"**（用户 2026-10-13："让路点检测返回排队区
                        //   仅返回到第二点" + 澄清："是**排队区**的倒数第二点"）——
                        //   交还降落位/升降机（别人能用），回排队区，但**不从第 1 个等待航点从头绕一圈**，
                        //   而是直接切入**倒数第二点**（`e.HoldEntry = Count-2`）：飞完剩下那两点就
                        //   算飞完一圈（`HoldLaps` 到 1）⇒ 立刻可以再抢降落位，惩罚只有最后那一小段。
                        ReleaseApproachSlots(e);                              // 位子先还回去（别人能用）
                        StartHolding(e, obj, deck, penultimateEntry: true);   // 回排队区（从倒数第 2 点切入）
                        return;
                    }
                }

                string cur = null;
                try { cur = obj.GetCurrentActiveWaypointName(); } catch { /* 忽略 */ }
                if (!string.IsNullOrEmpty(cur)) e.LastWpName = cur;
                e.PrevWaypointCount = wn;
            }
            catch { /* 忽略 */ }
        }

        /// <summary>
        /// 把这一阶段**该飞的降落速度**重新压回去（用户 2026-10-14："在降落主航线的每一个路点上都设置好
        /// 降落速度，让它到下一个路点就能减速到正常"）。
        ///
        /// 口径与该阶段的"进入时设速"完全一致（见 `StartGlide` / `SendVanillaFinalWaypoints`）：
        ///   · `Glide`：走原版 `CircuitWaypoints` 时用 `deck._circuitVelocity`；回退的直线下滑用进场速度；
        ///   · `Final` / `HeloLand`：原版 `Approach.onEnter` 的进场速度（VTOL 会被 `ApproachSpeed` 折成 60 kn）。
        /// 只在"现在这条速度指令跟额定值差 2 kn 以上"时才重发（免得每过一个点就白刷一条指令）。
        /// </summary>
        private static void ReassertApproachSpeed(DeckOpsAircraft e, ObjectBase obj, FlightDeck deck)
        {
            try
            {
                var ac = obj as Aircraft;
                if (ac == null || deck == null) return;

                float want;
                switch (e.ApproachStage)
                {
                    case DeckOpsApproachStage.Glide:
                        want = e.ApproachVanillaRoute
                             ? deck._circuitVelocity
                             : ApproachSpeed(ac, ResolveApproachPoint(e), deck);
                        break;
                    case DeckOpsApproachStage.Final:
                    case DeckOpsApproachStage.HeloLand:
                        want = ApproachSpeed(ac, ResolveApproachPoint(e), deck);
                        break;
                    default:
                        return;                       // 排队区 / 返航 / 滑跑：不在这儿管
                }
                if (want <= 1f) return;

                float cur = -1f;
                try
                {
                    var sc = ac.SpeedCommand != null && ac.SpeedCommand.HasValue ? ac.SpeedCommand.Value : null;
                    if (sc != null) cur = sc.GetDemandedSpeedInKnots(ac);
                }
                catch { /* 忽略：读不到就当"需要重发" */ }
                if (cur > 0f && Mathf.Abs(cur - want) < 2f) return;      // 已经是对的

                ac.SetSpeedCommand(new ConstantSpeed(want, ac));
                FlightDeckOpsDebug.Diag("FlightDeckOps: " + e.DisplayName + " 过航点 → 进场速度拉回 "
                    + want.ToString("0") + " kn（原 " + (cur > 0f ? cur.ToString("0") : "?") + "）");
            }
            catch { /* 忽略 */ }
        }

        private static void TickOne(DeckOpsAircraft e, float dt)
        {
            var obj = e.Vehicle;
            var deck = e.Deck;
            if (obj == null || obj.IsDestroyed || deck == null || deck._baseObject == null) return;

            e.ApproachTimer += dt;

            // 「同航点间隔」：走完一个航点就跟前机比间隔，太紧就打回排队区（用户 2026-10-13）
            TickWaypointSpacing(e, obj, deck);

            // 玩家改了指令（不再是返航）→ 放弃降落，交还常规飞行（照抄原版 ReturnToBase 的取消判据）
            try
            {
                var orderType = obj.CurrentOrder.Value.OrderType;
                // 编队里跟随的僚机不一定持有 RTB 指令（由 leader 带飞）→ 别误判成"改令"而中止。
                // ⚠ 还要认**随编队被接管的僚机**（`FormationWing`）：leader 抢到降落位后会 `Formation.Disband()`，
                //   它的 `FollowingFormation` 立刻变假，而它自己又没有 RTB 指令 ⇒ 会被这里误中止
                //   （用户 2026-10-11："编队没继承返回基地状态"）。
                if (orderType != Order.Type.ReturnToBase && !obj.FollowingFormation && !e.FormationWing)
                {
                    Abort(e, "接到新指令（" + orderType + "）");
                    return;
                }
            }
            catch { /* 拿不到指令就不判 */ }

            switch (e.ApproachStage)
            {
                case DeckOpsApproachStage.Return: TickReturn(e, obj, deck); break;
                case DeckOpsApproachStage.Holding: TickHolding(e, obj, deck); break;
                case DeckOpsApproachStage.Glide: TickGlide(e, obj, deck); break;
                case DeckOpsApproachStage.Final: TickFinal(e, obj, deck); break;
                case DeckOpsApproachStage.Float: TickFloat(e, obj, deck); break;
                case DeckOpsApproachStage.HeloLand: TickHeloLand(e, obj, deck, dt); break;
                case DeckOpsApproachStage.Rollout: TickRollout(e, obj, deck); break;
            }
        }

        private static void TickReturn(DeckOpsAircraft e, ObjectBase obj, FlightDeck deck)
        {
            var cfg = FlightDeckOpsConfig.Loaded;
            float start = cfg != null ? cfg.ApproachStartDistance : 1800f;

            Vector3 d = obj.transform.position - deck._baseObject.transform.position;
            d.y = 0f;
            if (d.magnitude <= start)
            {
                // ★ 2026-10-10 用户："返航飞机全部都要先进排队区再降落" —— 不再"有空位就直接进场"，
                //   一律先进排队区飞等待航线，飞满一圈（或兜底超时）后由 TickHolding 抢降落位。
                StartHolding(e, obj, deck);
                return;
            }

            // ★ **返回母舰的航点**：照原版 `ReturnToBase.onFixedUpdate` 的语义 ——
            //   `GetNumberOfWaypoints()==0` 就立刻重发（原版就是用母舰坐标做航点）。
            //   以前这里只在 30 秒超时后重发；中间航点一旦被别的系统清掉，飞机就没有
            //   "回母舰"的指令，容易被后续甲板逻辑直接拉进降落航线（用户 2026-10-19）。
            int nWp = -1;
            try { nWp = obj.GetNumberOfWaypoints(); } catch { }
            bool lost = nWp == 0;
            if (lost || e.ApproachTimer > ReturnRepublishInterval)
            {
                e.ApproachTimer = 0f;
                try
                {
                    obj.RemoveWaypoints();
                    obj.CommandPosition = deck._baseObject._geoPosition;
                    obj.SetRelativeWaypointTask(Vector3.zero, deck._baseObject);   // 母舰坐标航点
                    if (lost)
                        FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName
                            + " 返航航点被清 → 重发母舰航点（原版 ReturnToBase 同款）");
                }
                catch { /* 忽略 */ }
            }
        }

        private static void TickGlide(DeckOpsAircraft e, ObjectBase obj, FlightDeck deck)
        {
            // ★ **复飞收尾：把机头从着舰上仰角收敛回 0**（用户 2026-10-11："复飞应该恢复降落航线的
            //   速度与仰角"）。速度在 `GoAround` 里一次性设回 `CircuitVelocity`；仰角是绕子物体转的，
            //   得每帧收敛，差得够小就算收完（之后不再管，交给物理层）。
            if (e.RestorePitch)
            {
                if (ConvergePitch(obj, 0f) < 0.5f) e.RestorePitch = false;
            }

            int n;
            try { n = obj.GetNumberOfWaypoints(); } catch { n = 1; }

            /* ★ **加"降落锁定"的时机＝主航线的倒数第二个航点**（用户 2026-10-11："锁定阶段改为倒数第二点"；
             *   先前是"倒数第三个点"）—— **正常进场**与**复飞后重新进航线**都走这里，
             *   所以两边的时机自然统一（复飞时 `GoAround` 只负责清锁 + 重发航线，不再自己加）。
             *   剩余航点数 `n == 2` 就是"正飞向倒数第二个点"。 */
            if (n == 2) SetLandingLock(obj, "主航线倒数第二点");

            /* （复飞判定已挪到 `TickFinal` —— 见那里：最后进近的**倒数第一个点**。
             *   这里只管把主航线飞完 → 切到最后进近。） */
            if (n >= 2) return;

            // ★ **主航线被提前清空**（用户重新指派路点 / 编队或其它系统清航点）：
            //   以前这里把"剩余航点 < 2"一律当成"主航线飞完了"→ 直接跳最后进近
            //   （用户 2026-10-18："我指派路点后，直接进入了最后进近而不是走主航线"）。
            //   正常飞完一整圈不可能只用几十秒；进入主航线后 30 s 内就没了 ⇒ 判定被清，
            //   按当前降落点**重发主航线**（最多 2 次），仍然不跳主航线。
            if (e.ApproachVanillaRoute && e.GlidePointCount >= 3 && e.GlideReissues < 2
                && GameTime.missionElapsedTime - e.GlideIssuedAt < 30.0)
            {
                e.GlideReissues++;
                FlightDeckOpsDebug.Warn("FlightDeckOps: " + e.DisplayName + " 主航线提前被清空（发出后仅 "
                    + (GameTime.missionElapsedTime - e.GlideIssuedAt).ToString("0.#") + "s，剩余航点 " + n
                    + "）→ 重发主航线（不跳最后进近，第 " + e.GlideReissues + "/2 次）");
                if (ReissueGlideWaypoints(e, obj, deck)) return;
            }

            if (!e.ApproachVanillaRoute)
            {
                // ★ **直升机 / VTOL 例外**：原版对它们**也是走那两个"进近点 → 降落点"航点**的
                //   （`Approach.onEnter` 的直升机分支 / `_vtolLanding` 分支），跟舰上有没有写
                //   CircuitWaypoints 无关 —— 所以就算没有原版航线，也照原版发那两个点再进 `Float`。
                var rpEx = ResolveApproachPoint(e);
                if (obj is Helicopter || IsVtolLanding(obj, rpEx))
                {
                    if (rpEx == null) { Abort(e, "未找到降落点 " + e.ApproachPointSection); return; }
                    SendVanillaFinalWaypoints(obj, deck, rpEx);
                    e.ApproachStage = DeckOpsApproachStage.Final;
                    e.ApproachTimer = 0f;
                    return;
                }
                EnterFloat(e, obj, deck);      // mod 的直线下滑道自带下滑，直接进拉平
                return;
            }

            // 原版路线：CircuitWaypoints 飞完 → 接原版 `Approach.CreateWaypoints` 的下滑几何
            var rp = ResolveApproachPoint(e);
            if (rp == null) { Abort(e, "未找到降落点 " + e.ApproachPointSection); return; }
            // ★ 诊断（同上）：正常该飞完 9 点主航线（几百米~几公里）才到这里；**刚进航线几秒就走完**说明
            //   主航线的航点**没真飞**（没登记上 / 立刻被判走完）—— 这一行是那件事的铁证。
            if (e.ApproachTimer < 5f)
                FlightDeckOpsDebug.Warn("FlightDeckOps: " + e.DisplayName + " 主航线几乎立刻走完（进入航线后仅 "
                    + e.ApproachTimer.ToString("0.#") + "s，剩余航点 " + n + "）→ 直接进最后进近");
            SendVanillaFinalWaypoints(obj, deck, rp);
            e.ApproachStage = DeckOpsApproachStage.Final;
            e.ApproachTimer = 0f;
        }


        /// <summary>原版下滑航点飞完 → 拉平追踪降落点。</summary>
        private static void TickFinal(DeckOpsAircraft e, ObjectBase obj, FlightDeck deck)
        {
            int n;
            try { n = obj.GetNumberOfWaypoints(); } catch { n = 1; }

            /* ★ **复飞**（用户 2026-10-11："复飞的判定是在最后进近的倒数第二点，而不是主航线的"）：
             *   `Final` 段是 `SendVanillaFinalWaypoints` 发的那 5 个点（ApproachPoint1..4 + RecoveryPoint）；
             *   判定点＝**倒数第一个点**（用户 2026-10-11："将复飞的判定航点调整为倒数第一个点"）——
             *   也就是已经在飞最后那个点（`RecoveryPoint`）的时刻，这时判"跑道被占"，
             *   占着就复飞（收姿态 + 清锁定 + 回主航线，从**主航线第 5 点**重飞）。
             *   ⚠ 放在主航线（`Glide`）上判会**反复复飞**（重发后又到同一点…），永远走不到这里
             *     ⇒ 也就永远走不到 `SendVanillaFinalWaypoints` 的**加锁定**那一步
             *     （用户："复飞后没加上锁定状态"）。 */
            //   ⚠ 判定点＝**倒数第一个点**（`n == 1`，用户 2026-10-11："将复飞的判定航点调整为倒数第一个点"）——
            //     也就是已经在飞最后那个点（`RecoveryPoint`）的时刻；不占跑道才继续 `EnterFloat` 落下去。
            if (n == 1)
            {
                bool busy = RunwayBusy(e, obj, deck);
                // ★ **保底**（用户 2026-10-16："复飞触发条件也加上降落点关闭"）：
                //   面板正常情况下**关不掉**正被进近使用的降落点（见 `DeckOpsVanillaPanel.TogglePoint`），
                //   但存档/别的路径仍可能把它关上 ⇒ 这里的飞机不能硬落，复飞。
                bool closed = !DeckOpsPointToggle.IsEnabled(deck, e.ApproachPointSection);
                FlightDeckOpsDebug.Diag("FlightDeckOps: [复飞检查] " + e.DisplayName + " 最后进近剩余航点 " + n
                    + "，跑道被占=" + busy + "，降落点已关=" + closed + ((busy || closed) ? " → 复飞" : ""));
                if (busy || closed)
                {
                    // ★ **只有"降落点已关闭 + 飞机仍试图降落 + 复飞"才让红区闪烁 10 秒**
                    //   （用户 2026-10-17："降落区关闭时，有飞机尝试降落在这个降落点+复飞时，才闪"）。
                    //   正常的"跑道被占 → 复飞"不再闪（平时降落时的红区是**静态**标记，见 `DrawClearZones`）。
                    if (closed)
                    {
                        try
                        {
                            var rpz = DeckOpsMove.ResolvePoint(deck, e.ApproachPointSection) as RecoveryPoint;
                            var zone = rpz != null ? DeckOpsClearZone.ZoneOf(deck, rpz._position) : null;
                            if (zone != null) DeckOpsStatus.ShowLandingZoneOccupied(deck, zone);
                        }
                        catch { /* 忽略：提示失败不影响复飞 */ }
                    }
                    GoAround(e, obj, deck);
                    return;
                }
            }

            ApplyLandingPitch(obj);
            if (n < 2)
            {
                // ★ **直升机走原版 `HelicopterLanding`**（不是固定翼那套"拉平 → 触舰 → 滑跑"）——
                //   用户 2026-10-11："直升机降落不对，这个也抄原版的"。判定时机与原版一致：
                //   原版 `Approach.IsFinished` 对直升机就是"当前活动航点＝`RecoveryPoint`"，
                //   也就是这里的**最后一个航点**（`n < 2`）。
                if (obj is Helicopter) EnterHeloLand(e, obj, deck);
                else EnterFloat(e, obj, deck);
            }
        }

        /// <summary>
        /// **直升机落地起步**（照抄原版 `HelicopterLanding.onEnter`）：摘掉控制、退降落队列、
        /// 挂到舰上，记住机体当前本地位置与"降落点 − 机腹枢轴"的终点。
        /// </summary>
        private static void EnterHeloLand(DeckOpsAircraft e, ObjectBase obj, FlightDeck deck)
        {
            try
            {
                var h = obj as Helicopter;
                if (h == null) { ToPostLanding(e); return; }

                var rp = ResolveApproachPoint(e);
                if (rp == null) { Abort(e, "未找到降落点 " + e.ApproachPointSection); return; }

                h._hasControl = false;
                // 原版这两步（mod 走的是自己的返航链，多半本来就没人往这俩里塞 —— 照抄无害）
                try { deck._landingQueue.Remove(h); } catch { /* 忽略 */ }
                // ⚠ 原版这里 `_launchedHelicoptersCount--`（它在 `Spawn.onEnter` 里 +1）。
                //   mod 的**再出动**不给这个计数 +1（`EnsureVanillaLaunchTask` 直接跳到 `TaxiToLaunchPoint`、
                //   不走 `Spawn.onEnter`）⇒ 照抄就会**越减越负**（这个计数只用于机库生成位的横向错开），
                //   所以加一道"不为负"的护栏。
                try { if (deck._launchedHelicoptersCount > 0) deck._launchedHelicoptersCount--; } catch { /* 忽略 */ }
                try { obj.transform.SetParent(deck._baseObject.transform, true); } catch { /* 忽略 */ }

                e.HeloPos = h.transform.localPosition;
                Vector3 end = rp._position;
                end.y -= obj._obp._onGroundPivot.y;
                e.HeloEndPos = end;
                e.HeloLanded = false;
                e.HeloCurSpeed = 5f;
                e.HeloTargetSpeedKnots = 10f;
                e.HeloRotorStopNoticed = false;
                e.HeloRotorStopTime = 0.0;
                e.ApproachStage = DeckOpsApproachStage.HeloLand;
                e.ApproachTimer = 0f;
                FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 进最后进近的最后一个航点 → "
                    + "按原版 `HelicopterLanding` 垂直落到 " + rp._sectionName + "（10 节匀速挪 + 姿态回正）");
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: EnterHeloLand 异常: " + ex.Message);
                ToPostLanding(e);
            }
        }

        /// <summary>
        /// **直升机落地推进**（逐句照抄原版 `HelicopterLanding.onFixedUpdate`）：
        /// ① 没到位：把机体**本地位置**按 10 节匀速 `MoveTowards` 到降落点，同时把机体相对的
        ///    俯仰/横滚拨回 0、航向拨到降落点朝向（2°/s）；
        /// ② 到位：`setTaxiPositionAndRotation` + **关车**（`_hfcs.stopRotors()`）；
        /// ③ 旋翼停稳 → 开座舱盖 + 折机翼；
        /// ④ 停转 15 s 后收尾（交回 `ToPostLanding`，跟固定翼落完那条收尾同一套）。
        /// </summary>
        private static void TickHeloLand(DeckOpsAircraft e, ObjectBase obj, FlightDeck deck, float dt)
        {
            try
            {
                var h = obj as Helicopter;
                var rp = ResolveApproachPoint(e);
                if (h == null || rp == null) { ToPostLanding(e); return; }

                if (!e.HeloLanded)
                {
                    // 原版 `HelicopterLanding.onFixedUpdate` 的调速那一段，逐句照抄：
                    //   目标速度 `_landingSpeedKnots` 初值 10 节；一旦当前速度贴近 10（差 < 1）就降到 5 节，
                    //   之后按 `_curveDragFactor` / `_mainThrustAccelerationFactor` 往目标速度收敛。
                    float num = 10f;
                    if (e.HeloTargetSpeedKnots - e.HeloCurSpeed < 1f) e.HeloTargetSpeedKnots = 5f;
                    if (e.HeloCurSpeed >= e.HeloTargetSpeedKnots) e.HeloCurSpeed -= dt * h._curveDragFactor * num;
                    else if (e.HeloCurSpeed <= e.HeloTargetSpeedKnots) e.HeloCurSpeed += dt * h._mainThrustAccelerationFactor * num;
                    if (h._velocityInKnots >= e.HeloTargetSpeedKnots) h._velocityInKnots -= dt * h._curveDragFactor * num;
                    h._velocityInUnity = h._velocityInKnots * 0.0076554087f;

                    if (Vector3.Magnitude(e.HeloPos - e.HeloEndPos) > 1e-5f)
                    {
                        e.HeloPos = Vector3.MoveTowards(e.HeloPos, e.HeloEndPos, e.HeloCurSpeed * 0.0076554087f * dt);
                        float k = 2f;
                        float x = Mathf.MoveTowardsAngle(h.transform.localEulerAngles.x, 0f, k * dt);
                        float y = Mathf.MoveTowardsAngle(h.transform.localEulerAngles.y, rp._rotation, k * dt);
                        float z = Mathf.MoveTowardsAngle(h.transform.localEulerAngles.z, 0f, k * dt);
                        h.transform.localEulerAngles = new Vector3(x, y, z);
                        h.transform.localPosition = e.HeloPos;
                    }
                    else
                    {
                        var end = e.HeloEndPos;
                        end.y += obj._obp._onGroundPivot.y;
                        h.setTaxiPositionAndRotation(end, h.transform.localEulerAngles.y, false);
                        e.HeloLanded = true;
                        h.transform.eulerAngles = Vector3.zero;
                        h.setTaxiPositionAndRotation(rp._position, rp._rotation);
                        try { h._hfcs.stopRotors(); } catch { /* 忽略 */ }
                        // ⚠ 原版这一步**不建**甲板滑行物理 —— 它由之后的 `AlignAtElevator` / `EmbarkElevator.onEnter`
                        //   负责。而 mod 把回收链钉在 `ClearRunway`（就地待命）、永远走不到那两个状态，
                        //   所以照固定翼那条（`EnterRollout`）在这里补建一次，否则玩家之后派它去加油位会动不了。
                        try
                        {
                            h.SetTaxiPhysicsModel(deck, false, false, rp._rotation, 0f, 0.25f);
                            DeckOpsDock.EnableTrafficSeparation(h.Motioncontroller);
                        }
                        catch { /* 忽略 */ }
                        FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 已落到 " + rp._sectionName + "，关车");
                    }
                    return;
                }

                // 已落地：等旋翼停稳 → 开座舱盖 + 折机翼；再等 15 s 收尾
                bool rotorsOn = true;
                try { rotorsOn = h._hfcs.areRotorsOn(); } catch { /* 拿不到就当还在转 */ }
                if (!e.HeloRotorStopNoticed && !rotorsOn)
                {
                    e.HeloRotorStopTime = GameTime.missionElapsedTime;
                    e.HeloRotorStopNoticed = true;
                    try { obj.PlayCodeAnim("Canopy_Extend"); } catch { /* 忽略 */ }
                    try { obj.PlayCodeAnim("Wings_Fold"); } catch { /* 忽略 */ }
                }
                if (e.HeloRotorStopNoticed && GameTime.missionElapsedTime - e.HeloRotorStopTime > 15.0)
                    ToPostLanding(e);
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: TickHeloLand 异常: " + ex.Message);
                ToPostLanding(e);
            }
        }

        /// <summary>
        /// 照抄原版 `Approach.onUpdate` 的机头压制段（每帧都跑）：
        /// 把机头相对角往 `_obp._landingPitch` 收敛，收敛量 = `_pitchGain × 角度差 × dt`，
        /// 绕**机腹枢轴**（`_onGroundPivot`）沿 `transform.right` 旋转**子物体**。
        /// 原版落地姿态（上仰）就靠它；mod 之前整段漏了，所以下滑时机头是随物理前冲的俯角。
        /// </summary>
        private static void ApplyLandingPitch(ObjectBase obj) { ConvergePitch(obj, float.NaN); }

        /// <summary>
        /// 把机头**相对仰角**往 <paramref name="targetDeg"/> 收敛（传 `NaN` ＝用机型 ini 的着舰上仰角
        /// `_obp._landingPitch`），收敛量 = `_pitchGain × 角度差 × dt`，绕**机腹枢轴**（`_onGroundPivot`）
        /// 沿 `transform.right` 旋**子物体**。
        ///
        /// 返回**收敛前**还差多少度（绝对值）—— 调用方拿它判断"收尾收完了没有"
        /// （复飞时把机头从着舰上仰角收敛回 0，见 <c>GoAround</c> / `RestorePitch`）。
        /// </summary>
        private static float ConvergePitch(ObjectBase obj, float targetDeg)
        {
            try
            {
                var ac = obj as Aircraft;
                if (ac == null || obj._obp == null || obj._obp._visibleObjectsParent == null) return 0f;
                float target = float.IsNaN(targetDeg) ? obj._obp._landingPitch : targetDeg;

                float current = Utils.AngleOffAroundAxis(
                    obj._obp._visibleObjectsParent.transform.forward,
                    Vector3.ProjectOnPlane(obj.transform.forward, Vector3.up),
                    obj.transform.right);
                float num = ac.Ap._pitchGain * Mathf.DeltaAngle(current, target);
                // ★ **按步长钳制**（照抄同文件 `ApplyRolloutPitch` 的写法）：`GameTime.deltaTime` 随倍速
                //   线性放大（100 倍下比 `fixedDeltaTime` 还大 10 倍），一步迈过头就会反号越摆越猛
                //   —— 用户 2026-10-14 报的"高倍速翻跟斗"就是这类一步比例收敛环的典型发散。
                float step = Mathf.Min(GameTime.deltaTime, 0.05f);
                for (int i = 0; i < obj.transform.childCount; i++)
                    obj.transform.GetChild(i).RotateAround(
                        obj.transform.TransformPoint(obj._obp._onGroundPivot),
                        obj.transform.right,
                        num * step);
                return Mathf.Abs(Mathf.DeltaAngle(current, target));
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: ConvergePitch 异常: " + ex.Message);
                return 0f;
            }
        }

        /// <summary>
        /// 照抄原版 `Approach.CreateWaypoints`：3.5° 下滑、4 段等分（`27.559496` 是"海里 → 本地单位"），
        /// 终点就是降落点。ini 里没有这个词条（原版是硬编码几何），所以直接按原版数值还原。
        /// </summary>
        private static void SendVanillaFinalWaypoints(ObjectBase obj, FlightDeck deck, RecoveryPoint rp)
        {
            try
            {
                const float deg = 3.5f;
                const float nm = 2f;
                Quaternion q = Quaternion.Euler(0f, rp._rotation, 0f);
                Vector3 pos = rp._position;
                Vector3 v = new Vector3(0f, nm * 27.559496f * Mathf.Tan(deg * Mathf.PI / 180f), -nm * 27.559496f);

                /* ★ **直升机走原版 `Approach.onEnter` 的直升机分支**（用户 2026-10-11："直升机降落不对，
                 *   这个也抄原版的"）：原版对直升机**不**走那条 3.5° 下滑 —— 只发**两个**航点
                 *   （`_approachOffset` 那个进近点 + 降落点本身，都减去 `_landingPivot`），
                 *   而且**只放起落架**（`Gear_Extend`），襟翼/尾钩一律不放，另外置 `_isLanding`。
                 *   发完就直接返回：下面那些（`PlayApproachAnims` / 进场速度 / 5 点下滑）全是固定翼的。 */
                if (obj is Helicopter)
                {
                    try { var hLo = obj as Helicopter; if (hLo != null) hLo._isLanding = true; } catch { /* 忽略 */ }
                    try { obj.PlayCodeAnim("Gear_Extend"); } catch { /* 忽略 */ }
                    SetLandingLock(obj, "SendVanillaFinalWaypoints（直升机分支兜底）");
                    Vector3 off = rp._approachOffset;
                    off += rp._position - obj._obp._landingPivot;
                    obj.RemoveWaypoints();
                    obj.SetRelativeWaypointTask(off, deck._baseObject, "ApproachPoint", true, true);
                    obj.SetRelativeWaypointTask(rp._position - obj._obp._landingPivot, deck._baseObject, "RecoveryPoint", true, true);
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + obj.getUIDAndName()
                        + " 进场下滑（直升机 · 原版口径）：放起落架 + 2 个航点（进近点 → 降落点）");
                    return;
                }

                /* ★ **VTOL 垂直着陆也走原版口径**（用户 2026-10-12："VTOL 的降落航线也套原版的"）。
                 *   原版 `Approach.onEnter`：`_vtolLanding = Ap._isVTOL && 降落点不收 Plane/STOL`
                 *   ⇒ 这种**不走** `CreateWaypoints` 那条 3.5° 五段下滑，也是发**两个**航点
                 *   （`_approachOffset` 进近点 + 降落点本身，都减 `_landingPivot`），速度写死 **60 kn**；
                 *   航点数 < 3 时播 `Nozzles_VTOL`（喷口转垂直）。前面那些襟翼/起落架/尾钩照放。 */
                if (IsVtolLanding(obj, rp))
                {
                    PlayApproachAnims(obj, deck);                                  // 原版这里同样放襟翼/起落架/尾钩
                    try { obj.PlayCodeAnim("Nozzles_VTOL"); } catch { /* 忽略 */ }  // 原版：航点 <3 时播
                    SetLandingLock(obj, "SendVanillaFinalWaypoints（VTOL 垂直着陆）");
                    try
                    {
                        DeckOpsAircraft entV;
                        if (FlightDeckOpsRuntime.TryGet(obj, out entV) && entV != null) entV.RestorePitch = false;
                    }
                    catch { /* 忽略 */ }
                    var acV = obj as Aircraft;
                    if (acV != null) { try { acV.SetSpeedCommand(new ConstantSpeed(60f, acV)); } catch { /* 忽略 */ } }
                    Vector3 offV = rp._approachOffset;
                    offV += rp._position - obj._obp._landingPivot;
                    obj.RemoveWaypoints();
                    obj.SetRelativeWaypointTask(offV, deck._baseObject, "ApproachPoint", true, true);
                    obj.SetRelativeWaypointTask(rp._position - obj._obp._landingPivot, deck._baseObject, "RecoveryPoint", true, true);
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + obj.getUIDAndName()
                        + " 进场下滑（VTOL · 原版口径）：襟翼/起落架/尾钩 + 喷口 + 2 个航点，60 kn");
                    return;
                }

                // 从这一刻起由 `ApplyLandingPitch` 接管机头姿态 ⇒ 复飞那套"收敛回 0"的收尾要停掉
                try
                {
                    DeckOpsAircraft entGA;
                    if (FlightDeckOpsRuntime.TryGet(obj, out entGA) && entGA != null) entGA.RestorePitch = false;
                }
                catch { /* 忽略 */ }

                // 这一段对应原版 `Approach.onEnter`（进场下滑开始）—— 放襟翼/起落架/尾钩 + **切到进场速度**，
                // 原版 Circuit（绕圈）阶段既不放下起落架、也不用进场速度。
                PlayApproachAnims(obj, deck);
                // **兜底**：正常该在"主航线倒数第二点"（`TickGlide`）就加过锁了；这里只在
                // 该舰主航线点太少、走不到 `n == 2` 时补一次（幂等，不会重复设）。
                SetLandingLock(obj, "SendVanillaFinalWaypoints（兜底）");
                var acFinal = obj as Aircraft;
                if (acFinal != null) acFinal.SetSpeedCommand(new ConstantSpeed(ApproachSpeed(acFinal, rp, deck), acFinal));

                obj.RemoveWaypoints();
                obj.SetRelativeWaypointTask(pos + q * (v * 1f), deck._baseObject, "ApproachPoint1", true, true);
                obj.SetRelativeWaypointTask(pos + q * (v * 0.75f), deck._baseObject, "ApproachPoint2", true, true);
                obj.SetRelativeWaypointTask(pos + q * (v * 0.5f), deck._baseObject, "ApproachPoint3", true, true);
                obj.SetRelativeWaypointTask(pos + q * (v * 0.25f), deck._baseObject, "ApproachPoint4", true, true);
                obj.SetRelativeWaypointTask(pos, deck._baseObject, "RecoveryPoint", true, true);
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: SendVanillaFinalWaypoints 异常: " + ex.Message);
            }
        }

        /// <summary>
        /// 照抄原版 `Approach.onEnter`：**进场下滑开始**才放襟翼/起落架/尾钩。
        /// 原版 `Circuit.onEnter`（绕圈）一行动画都不播 —— mod 的 `Glide`（飞 CircuitWaypoints）阶段同样不播，
        /// 到下滑段（`Final` / 回退直线下滑）才播（用户 2026-10-10 报"现在不对"就是这里放早了）。
        /// </summary>
        private static void PlayApproachAnims(ObjectBase obj, FlightDeck deck)
        {
            try
            {
                obj.PlayCodeAnim("Flaps_Landing");
                obj.PlayCodeAnim("Gear_Extend");
                if (deck._baseObject is Vessel) obj.PlayCodeAnim("Hook_Deploy");
                // 诊断（用户 2026-10-10 问"着舰后为什么还播起落架展开"）：这行只应在**进场下滑开始**出现。
                FlightDeckOpsDebug.Info("FlightDeckOps: " + obj.getUIDAndName() + " 进场下滑：展开襟翼/起落架/尾钩（原版 Approach.onEnter 时机）");
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: PlayApproachAnims 异常: " + ex.Message);
            }
        }

        /// <summary>
        /// 原版 `Approach.onEnter` 的进场速度：一般是 `deck._approachVelocity`，
        /// 但**垂直着陆**（VTOL 且降落点不接受 Plane/STOL）时是写死的 60 kn（照抄原版）。
        /// </summary>
        private static float ApproachSpeed(Aircraft ac, RecoveryPoint rp, FlightDeck deck)
        {
            if (IsVtolLanding(ac, rp)) return 60f;
            return deck._approachVelocity;
        }

        /// <summary>
        /// 原版 `Approach.onEnter` 的 `_vtolLanding` 判据：**VTOL 机型**且**这个降落点不收 Plane/STOL**
        /// （用户 2026-10-12："VTOL 的降落航线也套原版的"）。
        /// 这种走"两航点垂直着陆"，不走 3.5° 五段下滑。
        /// </summary>
        private static bool IsVtolLanding(ObjectBase obj, RecoveryPoint rp)
        {
            try
            {
                var ac = obj as Aircraft;
                return ac != null && ac.Ap._isVTOL && rp != null
                    && !rp._allowedTypes.Contains(VehicleType.Plane)
                    && !rp._allowedTypes.Contains(VehicleType.STOL);
            }
            catch { return false; }
        }

        /// <summary>读该舰 ini 写的盘旋/进场航点（选择规则照抄原版 `Circuit.onEnter`）。</summary>
        private static List<Vector3> PickCircuitWaypoints(ObjectBase obj, RecoveryPoint rp)
        {
            try
            {
                if (rp == null) return null;
                if (obj is Helicopter) return rp._helicopterCircuitWaypoints;
                var ac = obj as Aircraft;
                if (ac != null && ac.Ap._isLarge) return rp._largeCircuitWaypoints;
                return rp._circuitWaypoints;
            }
            catch { return null; }
        }

        /// <summary>
        /// 是否启用**高倍速触舰修复**（放宽/插值的触舰判定 + 触舰吸附）。
        /// 阈值取 cfg `TouchFixMinTimeCompression`（默认 20 倍）；**0 或负 = 总是启用**（旧行为）。
        /// 用户 2026-10-12："试试只有在 20 倍速以上才采用修复降落失败的方法，低倍速就正常"。
        /// </summary>
        private static bool TouchFixOn()
        {
            var cfg = FlightDeckOpsConfig.Loaded;
            float th = cfg != null ? cfg.TouchFixMinTimeCompression : 20f;
            if (th <= 0f) return true;
            return GameTime.TimeCompression >= th;
        }

        private static void TickFloat(DeckOpsAircraft e, ObjectBase obj, FlightDeck deck)
        {
            var rp = ResolveApproachPoint(e);
            if (rp == null) { Abort(e, "未找到降落点 " + e.ApproachPointSection); return; }

            // 照抄原版 Approach.onUpdate：挂在舰上 + 直接追踪降落点
            try
            {
                // **强制挂在舰上**（不只 parent==null 时）—— 原版"撞地形/撞水面"判定只在
                // `transform.parent == null || IsDestroyed` 时跑（`Aircraft.OnUpdate`），挂在舰上就绕开那条，
                // 免得贴甲板时被误判成坠毁（用户 2026-10-11："飞机降落自爆了"）。
                var shipT = deck._baseObject != null ? deck._baseObject.transform : null;
                if (shipT != null && obj.transform.parent != shipT) obj.transform.SetParent(shipT, true);
                var ac = obj as Aircraft;
                if (ac != null && ac.Motioncontroller != null)
                {
                    ac.Motioncontroller.commandPositionOverride = true;
                    Vector3 v = Quaternion.Euler(0f, rp._rotation, 0f) * -obj._obp._landingPivot;
                    Vector3 target = deck._baseObject.transform.TransformPoint(rp._position + v);
                    ac.Motioncontroller.CommandPosition = 2f * (target - obj.transform.position) + obj.transform.position;
                }
            }
            catch (Exception ex) { FlightDeckOpsDebug.Diag("FlightDeckOps: Float 追踪异常: " + ex.Message); }

            ApplyLandingPitch(obj);

            // 触舰判定（照抄原版 Approach.IsFinished 的飞机分支）。
            // ⚠ 原版那套是"当前这一帧机腹**低于**甲板点、且**水平**偏差 ≤ 0.2976 m"——
            //   高倍速下 `GameTime.fixedDeltaTime` 被放大（30 倍 ⇒ 0.1 s/步），一帧水平走好几米，
            //   飞机**跨过**降落点时那帧的水平偏差远大于 0.3 m ⇒ 判定落空 ⇒ 直接穿甲板飞走
            //   （用户 2026-10-12："模型已经到达降落点但是着舰失败，穿模飞走"，30 倍钳速也没用）。
            //   所以**高倍速**（≥ `TouchFixMinTimeCompression`，默认 20 倍）改成鲁棒口径：
            //     ① 用**上一帧→这一帧**的机腹线段，若它**穿过**甲板面，就线性插值出刚好触舰那点，
            //        用**插值点**的水平偏差来判；
            //     ② 水平阈值放宽到 `max(0.2976, 本步水平位移)`——采样误差本来就以一步为界，
            //        这样"一步内跨过去"能被判成触舰，而不是漏判。
            //   **低倍速仍走原版口径**（用户 2026-10-12："低倍速降落的时候能看到稍微有点瞬移"）：
            //   低倍速每步水平位移本来就远小于阈值，放宽阈值 + 线段插值只会让触舰时机提前，
            //   再叠上 `EnterRollout` 的触舰吸附 = 着舰瞬间一次看得见的位置跳变。
            bool touchFix = TouchFixOn();
            bool touched = false;
            try
            {
                Vector3 belly = obj.transform.TransformPoint(obj._obp._onGroundPivot);
                Vector3 point = deck._baseObject.transform.TransformPoint(rp._position);

                if (belly.y <= point.y + 1e-5f)
                {
                    if (touchFix)
                    {
                        float travel = 0f;
                        if (e.HasLastBelly) travel = Vector3.ProjectOnPlane(belly - e.LastBelly, Vector3.up).magnitude;
                        float tol = Mathf.Max(TouchTolerance, travel);

                        Vector3 sample = belly;
                        // 这一步**从甲板面上方穿到了下方** → 插值出刚好与甲板面同高的那一点
                        if (e.HasLastBelly && e.LastBelly.y > point.y && belly.y < e.LastBelly.y)
                        {
                            float denom = e.LastBelly.y - belly.y;
                            float t = denom > 1e-6f ? (e.LastBelly.y - point.y) / denom : 1f;
                            sample = Vector3.Lerp(e.LastBelly, belly, Mathf.Clamp01(t));
                        }
                        touched = Vector3.ProjectOnPlane(point - sample, Vector3.up).magnitude <= tol;
                    }
                    else
                    {
                        // 原版口径：当前机腹与降落点的水平偏差 ≤ 0.29761875 m
                        touched = Vector3.ProjectOnPlane(point - belly, Vector3.up).magnitude <= TouchTolerance;
                    }
                }

                e.LastBelly = belly; e.HasLastBelly = true;
            }
            catch { /* 忽略 */ }

            var cfg = FlightDeckOpsConfig.Loaded;
            float timeout = (cfg != null ? cfg.ApproachFloatTimeout : 25f) + 20f;
            if (touched || e.ApproachTimer > timeout) EnterRollout(e, obj, deck, rp);
        }

        private static void TickRollout(DeckOpsAircraft e, ObjectBase obj, FlightDeck deck)
        {
            // 滑跑也**强制挂在舰上**（同上：让原版那条"撞地形/撞水面"判定压根不跑）
            try
            {
                var shipT0 = deck._baseObject != null ? deck._baseObject.transform : null;
                if (shipT0 != null && obj.transform.parent != shipT0) obj.transform.SetParent(shipT0, true);
            }
            catch { /* 忽略 */ }

            ApplyRolloutPitch(obj);      // 照抄原版 Rollout.onUpdate：仰角从 landingPitch 渐变到 groundedPitchAngle
            float v = 999f;
            try { var mc = Ctl(obj); if (mc != null) v = Mathf.Abs(mc.Velocity); } catch { /* 忽略 */ }
            if (v <= 1f || e.ApproachTimer > RolloutTimeout) ToPostLanding(e);
        }

        /// <summary>
        /// 照抄原版 `Rollout.onUpdate`：把机头角从着舰上仰（`_landingPitch`）按 25°/s 渐变到地面停放角
        /// （`Ap._groundedPitchAngle`），同样绕机腹枢轴旋子物体。
        /// </summary>
        private static void ApplyRolloutPitch(ObjectBase obj)
        {
            try
            {
                var ac = obj as Aircraft;
                if (ac == null || obj._obp == null || ac.transform.childCount == 0) return;

                var child = ac.transform.GetChild(0);
                float pitchOffset = Utils.AngleOffAroundAxis(child.forward, obj.transform.forward, obj.transform.right);
                float target = Mathf.MoveTowardsAngle(pitchOffset, ac.Ap._groundedPitchAngle, GameTime.deltaTime * 25f);
                float angle = Mathf.DeltaAngle(pitchOffset, target);
                for (int i = 0; i < ac.transform.childCount; i++)
                    obj.transform.GetChild(i).RotateAround(
                        ac.transform.TransformPoint(ac._obp._onGroundPivot),
                        ac.transform.right,
                        angle);
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: ApplyRolloutPitch 异常: " + ex.Message);
            }
        }

        // ------------------------------------------------------------------
        //  阶段切换
        // ------------------------------------------------------------------

        /// <summary>
        /// **只读预测**：这架飞机接下来会用哪个降落点（不改任何预约/占用状态）。
        ///
        /// 给"红区提前武装"用（`DeckOpsClearZone.Collect`）：判据改成"降落航线剩 ≤5 个点"之后，
        /// 那时 `ApproachPointSection` 还没写（要等 `StartGlide`），得先猜出会落哪一片，
        /// 才不至于把**本舰所有** Runway 区都锁上（用户 2026-10-16："选择的甲板区额外选了一个"）。
        /// </summary>
        internal static RecoveryPoint PredictRecoveryPoint(FlightDeck deck, ObjectBase obj)
        {
            try { return PickRecoveryPoint(deck, obj); } catch { return null; }
        }

        /// <summary>
        /// 这个降落点**此刻正被哪架飞机占着用** —— 判据与"红区武装"**同一时机**（用户 2026-10-16：
        /// "当降落航线上有飞机的时候（也就是和降落的红区同一个时间），不允许关闭这个降落点"）：
        /// 在降落航线上（`Approaching`、固定翼）、剩余航点 ≤ <see cref="DeckOpsClearZone.LandingZoneArmWaypoints"/>，
        /// 且它**已锁定或预测会用的**降落点就是 <paramref name="section"/>。
        /// 返回那架飞机（用不了返回 null），<paramref name="waypointsLeft"/> 是它的剩余航点数（提示用）。
        /// </summary>
        internal static DeckOpsAircraft RecoveryPointUser(FlightDeck deck, string section, out int waypointsLeft)
        {
            waypointsLeft = 0;
            if (deck == null || string.IsNullOrEmpty(section)) return null;
            try
            {
                var list = FlightDeckOpsRuntime.Snapshot();
                for (int i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    if (e == null || e.Vehicle == null) continue;
                    if (e.Phase != DeckOpsPhase.Approaching) continue;
                    if (e.Vehicle is Helicopter) continue;      // 与红区同一套：只算固定翼
                    int n = -1;
                    try { n = e.Vehicle.GetNumberOfWaypoints(); } catch { n = -1; }
                    if (n < 0 || n > DeckOpsClearZone.LandingZoneArmWaypoints) continue;

                    RecoveryPoint rp = null;
                    if (!string.IsNullOrEmpty(e.ApproachPointSection))
                        rp = DeckOpsMove.ResolvePoint(deck, e.ApproachPointSection) as RecoveryPoint;
                    if (rp == null) rp = PredictRecoveryPoint(deck, e.Vehicle);
                    if (rp == null) continue;
                    if (!string.Equals(rp._sectionName, section, StringComparison.OrdinalIgnoreCase)) continue;

                    waypointsLeft = n;
                    return e;
                }
            }
            catch { /* 忽略 */ }
            return null;
        }

        /// <summary>
        /// 主航线被提前清空时，**按当前已占的降落点重发主航线**（不重新占点位、不换升降机）。
        /// 返回 false = 找不到降落点，没法重发。
        /// </summary>
        private static bool ReissueGlideWaypoints(DeckOpsAircraft e, ObjectBase obj, FlightDeck deck)
        {
            try
            {
                var rp = ResolveApproachPoint(e);
                if (rp == null) return false;
                obj.RemoveWaypoints();
                var circuit = PickCircuitWaypoints(obj, rp);
                bool vanilla = circuit != null && circuit.Count > 0;
                if (vanilla)
                {
                    for (int i = 0; i < circuit.Count; i++)
                        obj.SetRelativeWaypointTask(circuit[i], deck._baseObject, "CircuitWaypoint_" + i, true, true);
                }
                else
                {
                    var cfg = FlightDeckOpsConfig.Loaded;
                    float len = cfg != null ? cfg.ApproachGlideLength : 1500f;
                    float ang = cfg != null ? cfg.ApproachGlideAngle : 3.5f;
                    float tanA = Mathf.Tan(ang * Mathf.Deg2Rad);
                    Quaternion q = Quaternion.Euler(0f, rp._rotation, 0f);
                    const int segs = 6;
                    for (int i = segs; i >= 1; i--)
                    {
                        float d = len * i / segs;
                        Vector3 p = rp._position + q * new Vector3(0f, d * tanA, -d);
                        obj.SetRelativeWaypointTask(p, deck._baseObject, "DeckOpsApproach" + i, true, true);
                    }
                    obj.SetRelativeWaypointTask(rp._position, deck._baseObject, "RecoveryPoint", true, true);
                }
                e.ApproachVanillaRoute = vanilla;
                e.GlidePointCount = vanilla ? circuit.Count : 7;
                e.GlideIssuedAt = GameTime.missionElapsedTime;
                e.ApproachTimer = 0f;
                var ac = obj as Aircraft;
                if (ac != null)
                {
                    float spd = vanilla ? deck._circuitVelocity : ApproachSpeed(ac, rp, deck);
                    ac.SetSpeedCommand(new ConstantSpeed(spd, ac));
                }
                return true;
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 重发主航线异常: " + ex.Message);
                return false;
            }
        }

        /// <summary>返航到位 → 选定降落点/升降机，生成 mod 的下滑道。返回 false = 没空位（该去排队区）。</summary>
        private static bool StartGlide(DeckOpsAircraft e, ObjectBase obj, FlightDeck deck)
        {
            try
            {
                // 进降落链 ⇒ 复位"甲板滑行时收起过起落架"的标记：这一趟该放下（mod 路线在这里就放，
                // 原版路线到 `SendVanillaFinalWaypoints` 时放），落地后被派活时还能再收一次。
                e.DeckGearRetracted = false;

                var rp = PickRecoveryPoint(deck, obj);
                if (rp == null)
                {
                    // 原因明细由 `PickRecoveryPoint` 攒好（诊断：用户 2026-10-14）
                    FlightDeckOpsDebug.Diag("FlightDeckOps: " + e.DisplayName + " 本轮没有空闲降落点 → 排队区（"
                        + (_pickRejectWhy.Length > 0 ? _pickRejectWhy : "原因未记录") + "）");
                    // ★ **告警**（用户 2026-10-15）：命令提示栏写"返航飞机无可用降落点"、甲板图把
                    //   降落甲板区闪红。纯提示，不挡路径。
                    try { DeckOpsStatus.ShowNoRecoveryPoint(deck); } catch { /* 忽略 */ }
                    return false;                 // 没有空闲降落点 → 排队区
                }

                var ac = obj as Aircraft;
                bool isLarge = ac != null && ac.Ap._isLarge;
                bool isVeryLarge = ac != null && ac.Ap._isVeryLarge;
                var el = PickElevator(rp, obj, isLarge, isVeryLarge);
                if (el == null)
                {
                    FlightDeckOpsDebug.Diag("FlightDeckOps: " + e.DisplayName + " 降落点 " + rp._sectionName
                        + " 没有可用升降机 → 排队区（" + _elevRejectWhy + "）");
                    return false;
                }

                // 占住降落点与升降机（照抄原版 TryGetRecoveryPoint 的登记动作）
                rp._lastUsageStartTime = GameTime.missionElapsedTime;
                if (!rp._incomingObjects.Contains(obj)) rp._incomingObjects.Add(obj);
                rp._serviceState = FlightDeckPoint.ServiceState.Recovering;
                if (el._incomingObjects != null && !el._incomingObjects.Contains(obj)) el._incomingObjects.Add(obj);
                el._serviceState = FlightDeckPoint.ServiceState.Recovering;

                // ★ **锁定状态**（用户 2026-10-11："加回那个锁定状态，着舰后清除"）：
                //   照原版 `HoldingPattern.TryGetRecoveryPoint`，拿到降落位就设
                //   `IsControllable = false` + `_isInFlight = false`（"这架交给甲板管、别当飞行单位"）；
                //   **着舰停稳**（`ToPostLanding`）或**中止**（`Abort`）时由 `ClearLandingLock` 清掉；
                //   复飞时也先清（见 `GoAround`），**再进最后进近时由 `SendVanillaFinalWaypoints` 加回来**。


                // 照抄原版 `HoldingPattern.TryGetRecoveryPoint`：**leader 拿到降落位 → 解散编队**，
                // 僚机从此各飞各的（它们的 ReturnTask 已由本 mod 接管，会各自排队/进场）。
                try
                {
                    if (obj.IsFormationLeader && obj.Formation != null)
                    {
                        // ★ 解散前先把僚机记下来（解散后 `Stations` 可能就空了）
                        var wingmen = new List<ObjectBase>();
                        try
                        {
                            var sts = obj.Formation.Stations;
                            if (sts != null)
                                for (int i = 0; i < sts.Count; i++)
                                {
                                    var u = sts[i] != null ? sts[i].UnitObject : null;
                                    if (u != null && !ReferenceEquals(u, obj)) wingmen.Add(u);
                                }
                        }
                        catch { /* 忽略 */ }
                        obj.Formation.Disband();
                        FlightDeckOpsDebug.Diag("FlightDeckOps: " + e.DisplayName + " 拿到降落位 → 解散编队（照原版）");
                        // ★★ **解散会把僚机的航点一起清掉**（原版 `Formation.Disband` 的语义）——
                        //   僚机正在飞的**主航线/等待航线**因此"凭空飞完"：下一帧 `TickGlide` 看到航点数
                        //   < 2 就以为路线走完 ⇒ **直接进最后进近、跳过降落主航线**（用户 2026-10-16：
                        //   "错误的触发返航最后进近，直接跳过了降落主航线"；日志实证：leader 拿到位后
                        //   0.6 s，僚机就出现了 `进场下滑`＝`SendVanillaFinalWaypoints`，而且加锁走的是
                        //   `（兜底）` 分支 ⇒ 它从没走到"主航线倒数第二点"）。
                        //   这里给"mod 管着、且航点确实被清空"的僚机**按当前阶段重发航线**。
                        for (int i = 0; i < wingmen.Count; i++) ResendRouteAfterDisband(wingmen[i], deck);
                    }
                }
                catch { /* 忽略 */ }

                e.ApproachPointSection = rp._sectionName;
                e.ApproachElevatorSection = el._sectionName;

                // ★ **AI 船**：这台梯腾出来给降落用（用户 2026-10-14："注意！我说的是AI"）：
                //   ① **梯上停了飞机就回收**（"改成着舰梯上停了飞机就回收"）；
                //   ② `DeckOpsLaunchScheduler.CanTakeAboard` 认这个预留（`ReservedForLanding`）
                //      ⇒ 降落这段时间里**不许往这台梯上生成新飞机**（"并且不允许生成"）。
                try { if (DeckOpsAi.IsAiDeck(deck)) DeckOpsLanding.ClearElevatorForLanding(deck, el); }
                catch { /* 忽略 */ }

                // 诊断（用户 2026-10-11："甲板区没有判定成功"）：**锁定降落点这一刻**就把
                // "这个降落点要净空哪个甲板区"打出来 —— 之后有别的飞机想穿过那儿就会被拒，
                // 这行是"规则武装上了没有"的凭据。
                try
                {
                    var kz = DeckOpsClearZone.ZoneOf(deck, rp._position);
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 锁定降落点 " + rp._sectionName
                        + " → 净空区 " + (kz != null ? kz.DisplayName + "（有别人要穿过它就会被拒绝）"
                                                     : "（该点不在任何甲板区里，不净空）"));
                }
                catch { /* 忽略 */ }

                /* ★ 进场航线**优先读原版 ini 写的词条**（用户 2026-10-10："读取原版写的词条完全还原"）：
                 * 该舰 `[RecoveryPointN] CircuitWaypoints=` 那组航点由原版解析成本地坐标存在 `rp._circuitWaypoints`，
                 * 原版 `Circuit.onEnter` 就是把它当相对航点发出去的 —— 我们照发一遍（mod 只负责驱动），
                 * 没有写这个词条（列表为空）才回退到 mod 的直线下滑道（cfg）。 */
                obj.RemoveWaypoints();
                var circuit = PickCircuitWaypoints(obj, rp);
                bool vanillaRoute = circuit != null && circuit.Count > 0;
                if (vanillaRoute)
                {
                    for (int i = 0; i < circuit.Count; i++)
                        obj.SetRelativeWaypointTask(circuit[i], deck._baseObject, "CircuitWaypoint_" + i, true, true);
                }
                else
                {
                    var cfg = FlightDeckOpsConfig.Loaded;
                    float len = cfg != null ? cfg.ApproachGlideLength : 1500f;
                    float ang = cfg != null ? cfg.ApproachGlideAngle : 3.5f;
                    float tanA = Mathf.Tan(ang * Mathf.Deg2Rad);
                    Quaternion q = Quaternion.Euler(0f, rp._rotation, 0f);
                    const int segs = 6;
                    for (int i = segs; i >= 1; i--)
                    {
                        float d = len * i / segs;
                        Vector3 p = rp._position + q * new Vector3(0f, d * tanA, -d);
                        obj.SetRelativeWaypointTask(p, deck._baseObject, "DeckOpsApproach" + i, true, true);
                    }
                    obj.SetRelativeWaypointTask(rp._position, deck._baseObject, "RecoveryPoint", true, true);
                    PlayApproachAnims(obj, deck);   // 回退路线本身就是下滑 → 就在这里放起落架
                }
                e.ApproachVanillaRoute = vanillaRoute;
                e.GlideIssuedAt = GameTime.missionElapsedTime;
                e.GlidePointCount = vanillaRoute ? circuit.Count : 7;

                obj.isLanding = true;

                if (ac != null)
                {
                    // ★ 分段速度照原版：进场航线对应原版 `Circuit`（用 `CircuitVelocity`），
                    //   下滑段对应原版 `Approach`（用 `ApproachVelocity`，在 `SendVanillaFinalWaypoints` 里改设）；
                    //   回退的直线下滑本身就是下滑 → 直接用进场速度。
                    float spd = vanillaRoute ? deck._circuitVelocity : ApproachSpeed(ac, rp, deck);
                    ac.SetSpeedCommand(new ConstantSpeed(spd, ac));
                    if (ac.Motioncontroller != null) ac.Motioncontroller._directPoint = true;
                }

                e.ApproachStage = DeckOpsApproachStage.Glide;
                e.ApproachTimer = 0f;
                e.PrevWaypointCount = -1;

                // ★ 诊断（用户 2026-10-13："有飞机从排队区直接进入了最后进近"）：**刚发完主航线**就读一次
                //   `GetNumberOfWaypoints()` —— 正常应该＝刚发的点数（原版路线 = circuit.Count）；
                //   如果是 0/1，说明航点压根没登记上（`_userRoot` 为空 / 立刻被判走完）⇒ 下一帧 `TickGlide`
                //   就会以为"航线飞完了"直接跳到最后进近。这一行能把这两者分开。
                try
                {
                    FlightDeckOpsDebug.Diag("FlightDeckOps: [航线] " + e.DisplayName + " 主航线发出 "
                        + (vanillaRoute ? circuit.Count : 7) + " 点 → obj.GetNumberOfWaypoints()="
                        + obj.GetNumberOfWaypoints());
                }
                catch { /* 忽略 */ }

                FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 进入进场航线 → "
                    + rp._sectionName + "（"
                    + (vanillaRoute ? "原版 CircuitWaypoints " + circuit.Count + " 点" : "mod 直线下滑（该舰没写 CircuitWaypoints）")
                    + "，速度 " + (vanillaRoute ? deck._circuitVelocity : ApproachSpeed(ac, rp, deck)).ToString("0")
                    + "kn，梯 " + el._sectionName + "）");
                return true;
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: StartGlide 异常: " + ex.Message);
                return false;
            }
        }

        // ------------------------------------------------------------------
        //  排队区（照原版 HoldingPattern：没空位就飞等待航线，等到了再进场）
        // ------------------------------------------------------------------

        /// <summary>没有空闲降落位/升降机 → 进排队区飞等待航线（航点读该舰 ini 的 HoldWaypoints）。</summary>
        private static void StartHolding(DeckOpsAircraft e, ObjectBase obj, FlightDeck deck,
                                         bool penultimateEntry = false)
        {
            try
            {
                e.ApproachStage = DeckOpsApproachStage.Holding;
                e.ApproachTimer = 0f;
                e.HoldLaps = 0;
                e.HoldElapsed = 0f;
                e.GlideReissues = 0;   // 新的一趟：主航线"提前清空重发"配额归零
                // ★ `penultimateEntry`：**只从排队区的倒数第二点切入**（用户 2026-10-13：航点间隔打回
                //   "仅返回到第二点"＝**排队区的倒数第二点**）——飞完剩下那两点就当飞完一圈，
                //   不必再绕一整圈才允许抢降落位。点数不足 2 个的等待航线就照常从头飞。
                e.HoldEntry = -1;
                if (penultimateEntry)
                {
                    var wpHold = PickHoldWaypoints(obj, deck);
                    if (wpHold != null && wpHold.Count >= 2) e.HoldEntry = wpHold.Count - 2;
                }
                var acHold = obj as Aircraft;
                if (acHold != null) acHold.SetSpeedCommand(new ConstantSpeed(deck._holdVelocity, acHold));   // 原版 HoldingPattern 用 HoldVelocity
                ReissueHoldWaypoints(e, obj, deck);
                FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 返航到达 → 进排队区等待（"
                    + (penultimateEntry ? "**从倒数第 2 点切入**，飞完剩下两点即可抢位" : "飞满一圈后才抢降落位") + "）（"
                    + (PickHoldWaypoints(obj, deck) != null ? PickHoldWaypoints(obj, deck).Count.ToString() + " 个等待航点" : "无等待航点，绕本舰")
                    + (HoldIndex(e) > 0 ? "，第 " + (HoldIndex(e) + 1) + " 层高度" : "") + "）");
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: StartHolding 异常: " + ex.Message);
            }
        }

        /// <summary>排队区兜底超时（秒）：等待航点为空/异常、飞不完一圈时，超过它照样放行去抢降落位。</summary>
        private const float HoldFallbackSeconds = 90f;

        /// <summary>排队中：等待航点飞完就重发（原版 `RepeatHoldPattern` 的语义）。
        /// ★ 必须**真的飞满一圈**（或兜底超时）才每 5 s 试一次抢降落位 —— 用户 2026-10-10：
        /// "返航飞机全部都要先进排队区再降落"（不能一进排队区就立刻被放行进近）。</summary>
        /// <summary>
        /// 清掉"锁定状态"（`StartGlide` 里照原版设的 `IsControllable = false` + `_isInFlight = false`）——
        /// **着舰停稳**（`ToPostLanding`）与**中止**（`Abort`）时各调一次（用户 2026-10-11：
        /// "加回那个锁定状态，着舰后清除"）。
        /// </summary>
        /// <param name="restoreInFlight">
        /// 要不要把 `_isInFlight` 设回 **true**。复飞/中止时飞机确实在空中 ⇒ true ✔；
        /// **但"着舰停稳"时要传 false** —— 人在甲板上，原版甲板上的飞机这个字段就是 `false`
        /// （`getObjectToLaunch` 里 `_isInFlight = false`）。以前这里一律设 true ⇒ 停稳瞬间
        /// **飞行物理重新介入** ⇒ 飞机"抽搐一下"（用户 2026-10-13）。
        /// </param>
        private static void ClearLandingLock(ObjectBase obj, string why = "", bool restoreInFlight = true)
        {
            if (obj == null) return;
            try { obj.IsControllable = true; } catch { /* 忽略 */ }
            try
            {
                var ac = obj as Aircraft;
                if (ac != null) ac._isInFlight = restoreInFlight;
                else { var h = obj as Helicopter; if (h != null) h._isInFlight = restoreInFlight; }
            }
            catch { /* 忽略 */ }
            // 诊断（用户 2026-10-11："复飞并没有重新给复飞的飞机加上锁定状态"）：加/解锁都留一行，方便对照时序。
            try
            {
                _lockedOnce.Remove(obj);      // 解除 → 下次再加时重新打一行（去重只针对"重复加"）
                FlightDeckOpsDebug.Diag("FlightDeckOps: [锁定] " + obj.getUIDAndName() + " 解除（" + why + "）");
            }
            catch { /* 忽略 */ }
        }

        /// <summary>
        /// 加上"降落锁定"（`IsControllable = false` + `_isInFlight = false`，照原版
        /// `HoldingPattern.TryGetRecoveryPoint`）。用户 2026-10-11："应该先清除降落的锁定状态，
        /// 然后再重新进降落航线让他自己加上锁定状态（防 bug）" ——
        /// 复飞时 `ClearLandingLock`，**再进最后进近**（`SendVanillaFinalWaypoints`）时由这里加回来。
        /// </summary>
        /// <summary>
        /// 已经"加过锁"的对象 —— 只为**别重复刷日志**：主航线倒数第二点那段（`TickGlide` 的 `n == 2`）
        /// **每帧**都会调到这里，不去重的话日志被 `[锁定] … 加上（主航线倒数第二点）` 刷满、
        /// 把真正有用的行全冲掉（用户 2026-10-13 让查日志时就被这个盖住了）。
        /// </summary>
        private static readonly ConditionalWeakTable<ObjectBase, object> _lockedOnce = new ConditionalWeakTable<ObjectBase, object>();

        private static void SetLandingLock(ObjectBase obj, string why = "")
        {
            if (obj == null) return;
            try { obj.IsControllable = false; } catch { /* 忽略 */ }
            try
            {
                var ac = obj as Aircraft;
                if (ac != null) ac._isInFlight = false;
                else { var h = obj as Helicopter; if (h != null) h._isInFlight = false; }
            }
            catch { /* 忽略 */ }
            try
            {
                object dummy;
                if (_lockedOnce.TryGetValue(obj, out dummy)) return;   // 已经加过、日志也打过了
                _lockedOnce.Add(obj, _lockedOnce);
                FlightDeckOpsDebug.Diag("FlightDeckOps: [锁定] " + obj.getUIDAndName() + " 加上（" + why + "）");
            }
            catch { /* 忽略 */ }
        }

        // ---- 放行间隔（整舰一份；用户 2026-10-11："间隔时间做了没"）----
        /// <summary>整舰的"上一次真正放行"的时刻（-1 = 还没放过 ⇒ 第一架立刻可放）。</summary>
        private sealed class ReleaseClock { public double LastRelease = -1.0; }
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<FlightDeck, ReleaseClock> ReleaseClocks =
            new System.Runtime.CompilerServices.ConditionalWeakTable<FlightDeck, ReleaseClock>();

        /// <summary>
        /// 距上次放行是否已满 `ApproachReleaseInterval`（全局默认见 `flightdeckops.cfg`；≤0 = 不限间隔）。
        /// 逐舰可覆盖：舰 ini 的 `[MoreFlightDeck]`/`[FlightDeck]` 段写 `ApproachReleaseInterval=`（秒）。
        /// </summary>
        private static bool ReleaseCooldownReady(FlightDeck deck)
        {
            try
            {
                if (deck == null) return true;
                float interval = DeckOpsTuning.ApproachReleaseInterval(deck);
                if (interval <= 0f) return true;
                var clock = ReleaseClocks.GetOrCreateValue(deck);
                if (clock.LastRelease < 0.0) return true;                        // 还没放过 → 立刻可放
                return GameTime.missionElapsedTime - clock.LastRelease >= interval;
            }
            catch { return true; }
        }

        /// <summary>记录"刚放行了一架"——**放行间隔从这一刻重新起算**。</summary>
        private static void MarkReleased(FlightDeck deck)
        {
            try { if (deck != null) ReleaseClocks.GetOrCreateValue(deck).LastRelease = GameTime.missionElapsedTime; }
            catch { /* 忽略 */ }
        }

        /// <summary>
        /// **复飞检测**：跑道/降落区上**有飞机占着**吗。两条判据**并存**（用户 2026-10-12：
        /// "并存（标记 or 区内有点）"）：
        ///
        /// ① **标记法**：`ParkedOnRunway` —— "降落后停着、还没被派活"的显式标记
        ///    （用户 2026-10-11 加的，原样保留）。
        /// ② **坐标点法**（用户 2026-10-12："在降落时检测甲板区内是否有飞机（检查飞机的坐标点，
        ///    不用算轮廓），然后用这个来判断复飞"）：**正在降落这架的降落点落在哪个甲板区，
        ///    就看那个区里有没有别人的飞机坐标点**（`DeckOpsClearZone.ZoneOccupant`）。
        ///    这一条专抓标记法漏掉的：**正在滑行 / 整备 / 被挪进区内**的飞机
        ///    （它们 `ParkedOnRunway` 为假，但确实压着跑道）。
        /// </summary>
        private static bool RunwayBusy(DeckOpsAircraft e, ObjectBase self, FlightDeck deck)
        {
            try
            {
                // ★ 先把"降落点所在的甲板区"找出来 —— 两条判据都要用它 **闪烁对应红区**
                //   （用户 2026-10-17："有飞机因为降落区有飞机复飞时，闪烁对应面板的红区 10 秒"）。
                RecoveryPoint rp = null;
                DeckZone zone = null;
                if (e != null)
                {
                    rp = DeckOpsMove.ResolvePoint(deck, e.ApproachPointSection) as RecoveryPoint;
                    if (rp != null) zone = DeckOpsClearZone.ZoneOf(deck, rp._position);
                }

                var list = FlightDeckOpsRuntime.Snapshot();
                for (int i = 0; i < list.Count; i++)
                {
                    var o = list[i];
                    if (o == null || !ReferenceEquals(o.Deck, deck)) continue;
                    if (o.Vehicle == null || ReferenceEquals(o.Vehicle, self) || o.Vehicle.IsDestroyed) continue;
                    // ① 显式标记（用户 2026-10-11："为降落后没动的飞机加一个标记，指定点后消去"）。
                    if (o.ParkedOnRunway) return true;
                }

                // ② 坐标点法：降落点所在甲板区里有没有别人的飞机点。
                if (e == null || rp == null) return false;
                if (zone == null) return false;      // 降落点不在任何甲板区里 → 这一条无从判，只靠标记
                string who = DeckOpsClearZone.ZoneOccupant(deck, zone, rp._position.y, self);
                if (who != null)
                {
                    FlightDeckOpsDebug.Diag("FlightDeckOps: [复飞判定] " + e.DisplayName + " 的降落区 "
                        + zone.DisplayName + " 里有点（" + who + "）→ 跑道被占");
                    return true;
                }
            }
            catch { /* 忽略 */ }
            return false;
        }

        /// <summary>
        /// **复飞**（用户 2026-10-11）：① 清空"准备降落"的姿态 —— 收起落架 / 收着舰勾 / 收襟翼；
        /// ② 把降落航线**从倒数第 5 个主航点**重设一遍（`CircuitWaypoints` 里退回去重飞）。
        ///    （用户 2026-10-11："复飞应该去**倒数第五点**而不是第五点" —— 原来是按正数第 5 个点算的。）
        /// </summary>
        private static void GoAround(DeckOpsAircraft e, ObjectBase obj, FlightDeck deck)
        {
            try
            {
                if (e == null || obj == null || deck == null) return;

                // ★ **底栏"状态："显示"复飞"，按游戏时间 20 秒**（用户 2026-10-12）。
                //   走 `DeckOpsStatus.ShowGoAround`（写原版临时反馈通道 `OrderFeedbackText`，
                //   计时用 `GameTime.missionElapsedTime` —— 见那里的说明，别用原版
                //   `ShowOrderFeedback`，它的 `Observable.Timer` 是真实时间、不跟倍速）。
                DeckOpsStatus.ShowGoAround(obj);

                // ⓪ **先清掉降落锁定**（用户 2026-10-11："应该先清除降落的锁定状态，然后再重新进降落航线
                //    让他自己加上锁定状态（防 bug）"）—— 之后到"最后进近"时由 `SendVanillaFinalWaypoints`
                //    重新 `SetLandingLock`，走一遍和第一次进场一样的路径。
                ClearLandingLock(obj, "GoAround（复飞）");

                // ① 收起落架 / 收着舰勾 / 收襟翼（原版 `ClearRunway.onEnter` 用的就是后两个名字）
                try { obj.PlayCodeAnim("Gear_Retract"); } catch { /* 忽略 */ }
                try { obj.PlayCodeAnim("Hook_Retrieve"); } catch { /* 忽略 */ }
                try { obj.PlayCodeAnim("Flaps_Landing_Retract"); } catch { /* 忽略 */ }

                // ★★ **恢复"降落航线的速度与仰角"**（用户 2026-10-11）：
                //   ① 速度：`SendVanillaFinalWaypoints` 为了下滑把速度压成了**进场速度**
                //      （`ConstantSpeed(ApproachSpeed)`，贴着失速速度）；复飞后要重飞一整圈进场航线，
                //      不能再这么慢 —— 恢复成**进场航线那一档**（照原版 `Circuit` 用 `CircuitVelocity`，
                //      与 `SendGlideWaypoints` 里设的是同一个值）。
                //   ② 仰角：下滑/拉平那段每帧把机头压到 `_obp._landingPitch`（`ApplyLandingPitch`，
                //      绕机腹枢轴转的是**子物体**），复飞后没人拧回来 ⇒ 整圈都翘着机头飞。
                //      这里起一个"把相对仰角收敛回 0"的收尾（见 `TickGlide` 里的 `RestorePitch`）。
                try
                {
                    var acGA = obj as Aircraft;
                    if (acGA != null) acGA.SetSpeedCommand(new ConstantSpeed(deck._circuitVelocity, acGA));
                }
                catch { /* 忽略 */ }
                e.RestorePitch = true;

                // ② 从倒数第 4 个主航点起重设降落航线
                var rp = ResolveApproachPoint(e);
                var wp = PickCircuitWaypoints(obj, rp);
                if (wp == null || wp.Count == 0)
                {
                    FlightDeckOpsDebug.Warn("FlightDeckOps: " + e.DisplayName
                        + " 复飞：没有 CircuitWaypoints 可重设（只能继续沿旧航点飞）");
                    return;
                }
                // ★ 复飞后从**主航线倒数第 5 点**起重飞（用户 2026-10-11："复飞应该去**倒数第五点**
                //   而不是第五点"）—— 原来是按"**正数**第 5 个点"（索引 4）算的，那几乎就是航线
                //   开头，等于**整圈重飞**；复飞要的是接回进场航线**末段**重进，所以按"倒数第 5 个点"
                //   算（索引 `Count - 5`）。点数不足 5 个时退到第 1 点（从头发）。
                //
                // ★★ **直升机例外：重飞完整航线**（用户 2026-10-11："复飞完整降落航线"）——
                //   直升机走的是 `RecoveryPoint._helicopterCircuitWaypoints`（这套通常只有一两个点），
                //   而且它的落地是垂直落，不是接地滑跑 ⇒ 从倒数第 5 点切入没有意义，直接从**第 1 点**重飞。
                int start = (obj is Helicopter) ? 0 : Mathf.Max(0, wp.Count - 5);
                obj.RemoveWaypoints();
                for (int i = start; i < wp.Count; i++)
                    obj.SetRelativeWaypointTask(wp[i], deck._baseObject, "CircuitWaypoint_" + i, true, true);

                // 重发的这组是**主航线**航点 ⇒ 阶段也要退回 `Glide`（否则还按 `Final` 驱动，
                // 状态和实际飞的航点对不上）。
                e.ApproachStage = DeckOpsApproachStage.Glide;
                e.ApproachTimer = 0f;

                // ★ **重新进入降落航线后马上加锁**（用户 2026-10-11："为什么是在飞完才加锁，
                //   我要重新进入降落航线后马上加锁"）—— 不再等到飞完主航线进最后进近才加。


                FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 降落位有飞机停着 → **复飞**"
                    + "（收起落架/尾钩/襟翼 + 清锁定），航线重设为**主航线倒数第 " + (wp.Count - start) + " 点起**"
                    + "（共 " + wp.Count + " 点，重发 " + (wp.Count - start) + " 点）");
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: GoAround 异常: " + ex.Message);
            }
        }

        /// <summary>
        /// **在降落航线上**的架数（用户 2026-10-11："把航线内最大数设为 2"）：
        /// 数 `Approaching` 且**不在排队区、也不是还在返航**的（进场航线 → 5 点短下滑 → 拉平 → 滑跑）。
        /// 排队区（`Holding`）与返航（`Return`）不算 —— 它们还没"占航线"。
        /// </summary>
        private static int OnRouteCount(FlightDeck deck)
        {
            int n = 0;
            try
            {
                var list = FlightDeckOpsRuntime.Snapshot();
                for (int i = 0; i < list.Count; i++)
                {
                    var o = list[i];
                    if (o == null || !ReferenceEquals(o.Deck, deck)) continue;
                    if (o.Phase != DeckOpsPhase.Approaching) continue;
                    if (o.ApproachStage == DeckOpsApproachStage.Holding) continue;
                    if (o.ApproachStage == DeckOpsApproachStage.Return) continue;
                    n++;
                }
            }
            catch { /* 忽略 */ }
            return n;
        }

        /// <summary>
        /// **编队继承降落排队**（照原版 `HoldingPattern.TryGetRecoveryPoint` 的"按编队站位逐个安排"）：
        /// 僚机要等**它前面最近的那个有飞机的站位**（通常就是 leader）**已经进场**才轮到它抢位；
        /// leader、不在编队的、站位找不出来的都不拦。
        ///
        /// ⚠ 之前 A 档回退时把它一起删了（用户 2026-10-11 报"编队没继承排队区返航"）——
        /// 它跟"复飞判定"是两回事，属于**放行顺序**，**要保留**。
        /// </summary>
        private static bool FormationTurnReady(ObjectBase obj)
        {
            try
            {
                if (obj == null || obj.IsFormationLeader || obj.Formation == null) return true;
                var myStation = obj.FormationStation;
                var stations = obj.Formation.Stations;
                if (myStation == null || stations == null) return true;
                int myIdx = stations.IndexOf(myStation);
                if (myIdx <= 0) return true;
                for (int i = myIdx - 1; i >= 0; i--)
                {
                    var u = stations[i] != null ? stations[i].UnitObject : null;
                    if (u == null) continue;                                  // 空站位跳过
                    DeckOpsAircraft oe;
                    if (!FlightDeckOpsRuntime.TryGet(u, out oe) || oe == null) return true;
                    if (oe.Phase != DeckOpsPhase.Approaching) return true;     // 它已经降完/还没进来 → 不拦我
                    if (oe.ApproachStage == DeckOpsApproachStage.Holding) return false;   // 它还在排队 → 我等着
                    return true;                                              // 它进场了 → 轮到我
                }
            }
            catch { /* 忽略 */ }
            return true;
        }

        private static void TickHolding(DeckOpsAircraft e, ObjectBase obj, FlightDeck deck)
        {
            e.HoldElapsed += GameTime.deltaTime;

            int n;
            try { n = obj.GetNumberOfWaypoints(); } catch { n = 1; }
            if (n < 1)
            {
                // 航点走完 = 飞完一圈；前 2 s 不计数（防"刚发布的航点还没生效就被当成走完"）
                if (e.HoldElapsed > 2f) e.HoldLaps++;
                ReissueHoldWaypoints(e, obj, deck);
            }

            if (e.HoldLaps < 1 && e.HoldElapsed <= HoldFallbackSeconds) return;   // 排队区还没飞完一圈 → 继续等

            if (e.ApproachTimer > 5f)
            {
                e.ApproachTimer = 0f;
                // **放行间隔**（用户 2026-10-11："间隔时间做了没"）：距**上一次真正放行**满
                // `ApproachReleaseInterval`（默认 30 s）才轮到下一架；**只有真放行成功才起算**（见下面 MarkReleased）。
                if (!ReleaseCooldownReady(deck)) return;

                // **同时最多几架在降落航线上**（用户 2026-10-13："可单舰 ini 定义"）——
                // 逐舰 `[MoreFlightDeck]/[FlightDeck] ApproachMaxOnRoute` 优先，没写才回退 cfg；
                // **默认 0 = 不限制**，照原版 —— 原版根本没有航线上限，用户 2026-10-11："无法做到降落路径里有更多飞机"。
                int maxOnRoute = DeckOpsTuning.ApproachMaxOnRoute(deck);
                if (maxOnRoute > 0 && OnRouteCount(deck) >= maxOnRoute) return;     // 设了上限且满了 → 接着排队
                // 抢降落位：**编队要按站位顺序来**（用户 2026-10-11："编队没继承排队区返航" —— 之前误删了）。
                if (FormationTurnReady(obj) && StartGlide(e, obj, deck))
                {
                    MarkReleased(deck);            // **只有真放行成功才起算放行间隔**（用户口径）
                    return;
                }
            }
        }

        /// <summary>
        /// 照抄原版 `HoldingPattern.RepeatHoldPattern`：把该舰 ini 的等待航点再发一遍。
        /// 并按**排队位次**加高度分层（原版 `AltitudeOffset` = PatternIndex × `_holdStackSeparation`），
        /// 多机同时排队时不会撞在一起。
        /// </summary>
        private static void ReissueHoldWaypoints(DeckOpsAircraft e, ObjectBase obj, FlightDeck deck)
        {
            try
            {
                var wp = PickHoldWaypoints(obj, deck);
                obj.RemoveWaypoints();
                if (wp == null || wp.Count == 0)
                {
                    // 该舰没写 HoldWaypoints（原版此时也是空盘旋）→ 退化成"飞向本舰"兜底
                    obj.CommandPosition = deck._baseObject._geoPosition;
                    obj.SetRelativeWaypointTask(Vector3.zero, deck._baseObject);
                    return;
                }
                float alt = HoldIndex(e) * deck._holdStackSeparation;
                // ★ **切入下标**：正常从第 1 个点起；被"航点间隔"打回时 `HoldEntry` = 倒数第二点
                //   （用户 2026-10-13："打回只返回到排队区的倒数第二点"）⇒ 只飞剩下那两点就算一圈，
                //   不必再绕一整圈。用掉一次就复位。
                int start = (e != null && e.HoldEntry >= 0 && e.HoldEntry < wp.Count) ? e.HoldEntry : 0;
                if (e != null) e.HoldEntry = -1;
                if (start > 0)
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 从排队区**倒数第 "
                        + (wp.Count - start) + " 个点**切入（共 " + wp.Count + " 点）");
                for (int i = start; i < wp.Count; i++)
                {
                    Vector3 p = wp[i];
                    p.y += alt;
                    obj.SetRelativeWaypointTask(p, deck._baseObject, "HoldingPattern_" + i, true, true);
                }
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: ReissueHoldWaypoints 异常: " + ex.Message);
            }
        }

        /// <summary>本机在排队区里的位次（0 起，按进入顺序；照原版 `HoldingPattern.PatternIndex` 的语义）。</summary>
        private static int HoldIndex(DeckOpsAircraft self)
        {
            try
            {
                int idx = 0;
                var list = FlightDeckOpsRuntime.Snapshot();
                for (int i = 0; i < list.Count; i++)
                {
                    var o = list[i];
                    if (o == null || o.Phase != DeckOpsPhase.Approaching) continue;
                    if (o.ApproachStage != DeckOpsApproachStage.Holding) continue;
                    if (ReferenceEquals(o, self)) return idx;
                    idx++;
                }
            }
            catch { /* 忽略 */ }
            return 0;
        }

        /// <summary>等待航线取自舰船 ini（选择规则照抄原版 `HoldingPattern.onEnter`）。</summary>
        private static List<Vector3> PickHoldWaypoints(ObjectBase obj, FlightDeck deck)
        {
            try
            {
                if (deck == null) return null;
                if (obj is Helicopter) return deck._helicopterHoldWaypoints;
                var ac = obj as Aircraft;
                if (ac != null && ac.Ap._isLarge) return deck._largeHoldWaypoints;
                return deck._holdWaypoints;
            }
            catch { return null; }
        }

        /// <summary>航点走完 → 直接追踪降落点。</summary>
        private static void EnterFloat(DeckOpsAircraft e, ObjectBase obj, FlightDeck deck)
        {
            e.ApproachStage = DeckOpsApproachStage.Float;
            e.ApproachTimer = 0f;
            e.HasLastBelly = false;                 // 进入拉平：清掉上一阶段的机腹采样
            FlightDeckOpsDebug.Diag("FlightDeckOps: " + e.DisplayName + " 下滑航点走完 → 追踪降落点");
        }

        /// <summary>触舰 → 切甲板滑行物理，滑跑减速（照抄原版 Rollout.onEnter）。</summary>
        private static void EnterRollout(DeckOpsAircraft e, ObjectBase obj, FlightDeck deck, RecoveryPoint rp)
        {
            try
            {
                var ac = obj as Aircraft;
                if (ac != null && ac.Motioncontroller != null) ac.Motioncontroller._directPoint = false;

                var t = obj.transform;
                t.localEulerAngles = new Vector3(0f, t.localEulerAngles.y, 0f);
                // ★ **触舰时水平也吸附到降落点**（用户 2026-10-12）：高倍速下触舰判定把水平阈值
                //   放宽到"本步水平位移"（见 `TickFloat`），不再吸附的话飞机可能停在离降落点最多一步的位置。
                //   位置是**舰体系**坐标（飞机已挂在舰上），所以直接贴 `rp._position` 的 x/z。
                //   **低倍速不吸附**（用户 2026-10-12："低倍速降落的时候能看到稍微有点瞬移"）：
                //   低倍速走的是原版触舰判定（偏差 ≤ 0.2976 m），直接贴过去就是一次硬位置跳变、
                //   慢放时看得见 —— 原版本来也不吸附，这一步留着只服务高倍速那套判定。
                if (TouchFixOn())
                {
                    float dxz = (new Vector2(t.localPosition.x - rp._position.x, t.localPosition.z - rp._position.z)).magnitude;
                    if (dxz > 0.01f)
                        FlightDeckOpsDebug.Diag("FlightDeckOps: " + e.DisplayName + " 触舰吸附 " + dxz.ToString("0.##") + " m（水平）");
                    t.localPosition = new Vector3(rp._position.x,
                        rp._position.y - obj._obp._onGroundPivot.y, rp._position.z);
                }
                obj._hasControl = false;

                float accel = 0.25f;
                float len = (rp._position - rp._exitPosition).magnitude;
                if (len > 0.11f)
                {
                    float dd = Mathf.Max((len - 0.1f) * 67.200066f, 1f);
                    float sp = obj._velocityInKnots * 0.514444f;
                    accel = sp * sp / (2f * dd * 9.81f);
                }
                if (ac != null) { ac.SetTaxiPhysicsModel(deck, false, false, rp._rotation, 0f, accel); DeckOpsDock.EnableTrafficSeparation(ac.Motioncontroller); }
                else if (obj is Helicopter h) { h.SetTaxiPhysicsModel(deck, false, false, rp._rotation, 0f, accel); DeckOpsDock.EnableTrafficSeparation(h.Motioncontroller); }

                // 着舰上仰角：原版 `Rollout.onEnter` 是**无脑再加一次** `_obp._landingPitch`，
                // 但 mod 的 `TickFinal`/`TickFloat` 每帧跑的 `ApplyLandingPitch` 是**收敛型**、
                // 触舰时机头已经到位 → 再加一次就变成**双倍上仰**（用户 2026-10-11："接触时会额外上仰"）。
                // 所以这里改成**按差值贴合**：把当前相对角补到 `_landingPitch`，不重复叠加。
                if (ac != null && obj._obp != null && obj._obp._visibleObjectsParent != null)
                {
                    float curPitch = Utils.AngleOffAroundAxis(
                        obj._obp._visibleObjectsParent.transform.forward,
                        Vector3.ProjectOnPlane(obj.transform.forward, Vector3.up),
                        obj.transform.right);
                    float dPitch = Mathf.DeltaAngle(curPitch, obj._obp._landingPitch);
                    for (int i = 0; i < ac.transform.childCount; i++)
                        obj.transform.GetChild(i).RotateAround(
                            ac.transform.TransformPoint(ac._obp._onGroundPivot),
                            ac.transform.right,
                            dPitch);
                }

                e.ApproachStage = DeckOpsApproachStage.Rollout;
                e.ApproachTimer = 0f;
                FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 触舰（" + rp._sectionName + "），滑跑减速…");
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: EnterRollout 异常: " + ex.Message);
                ToPostLanding(e);
            }
        }

        /// <summary>
        /// 停稳 → 交回就地待命（与 DeckOpsLanding 的 LandedHold 同一套语义）。
        ///
        /// ⚠ 光"停在甲板上"不够：飞机现在**没有原版 FlightDeckTask**，而 mod 的甲板滑行驱动
        /// （<see cref="DeckOpsMove.Tick"/>）只在原版 Taxi 状态机的 Prefix 里被调 ——
        /// 没有状态机就没人驱动它，之后玩家派它去加油位/起飞位也动不了。
        /// 所以这里建一个原版 `RecoveryTask`、把状态机直接推到 `ClearRunway`
        /// （`Approach.onEnter` 已被 patch 跳过，不会重走原版进场）：
        /// ClearRunway 的接管逻辑（`DeckOpsLanding.HandleTaxi`）已经是"就地停在降落点待命"，
        /// 而且给了飞机 Taxi 状态机 → 后续调度全部照旧。
        /// </summary>
        private static void ToPostLanding(DeckOpsAircraft e)
        {
            try
            {
                var obj = e.Vehicle;
                var deck = e.Deck;
                // 诊断（用户 2026-10-11："着舰后游戏直接卡住，就在停住的时机之前"）：
                // 这几行是**逐步**打的 —— 卡死时最后一行就指到卡在哪一步（`AppendAllText` 无缓冲，日志是实时的）。
                FlightDeckOpsDebug.Diag("FlightDeckOps: [着舰] A 进 ToPostLanding（" + e.DisplayName + "）");

                if (obj != null)
                {
                    obj.isLanding = false;
                    obj._hasControl = false;
                    try { var mc = Ctl(obj); if (mc != null) { mc.CommandVelocity = 0f; mc.commandPositionOverride = false; } } catch { }

                    // 原版直升机的折翼在 `HelicopterLanding.onEnter` 里；mod 接管降落跳过了那个状态
                    // （`ClearRunway.onEnter` 对直升机也不折）→ 这里照原版补一次。
                    if (obj is Helicopter) DeckOpsWings.FoldWings(e);
                }

                // ★★ **先把"已着舰"的状态落地，再去做那些可能失败的事**（用户 2026-10-14：
                //   "降落航线最大数量，似乎降落的飞机不会清理"）：原来这段在方法**最后**，
                //   中间任何一步抛异常（建原版 RecoveryTask / 折翼 / 补动画 …）都会让它被跳过
                //   ⇒ 飞机永远挂在 `Approaching` 上 ⇒ `OnRouteCount` 永不下降 ⇒ **降落航线上限永远满着，
                //   后面的飞机一直放不进来**。移到最前面就绝对不会漏。
                e.CurrentSection = e.ApproachPointSection;      // 就地停在降落点
                e.CurrentZone = DeckOpsRole.None;
                e.TargetSection = "";
                e.TargetZone = DeckOpsRole.None;
                e.LandedHold = true;                            // 回收点先占着，被派走时由 ReleaseLandingHold 还
                e.JustLanded = true;
                e.LoadoutSelectable = false;
                e.HoldingNow = false;
                e.Phase = DeckOpsPhase.PostLanding;
                e.LockdownRemaining = 0f;
                e.NeedsAttention = true;        // 降落后移交 → 甲板图上闪烁提示（选中后停）
                e.ParkedOnRunway = true;        // **"降落后没动"的标记**（跑道被占的判据，被派活时消去）
                e.CurrentSpotFeatures = DeckOpsFeature.None;    // 别把升空前那个位子的功能带过来
                e.Job = DeckOpsSpotJob.None;
                // **着舰后清除"锁定状态"**（用户 2026-10-11），但 ⚠ **`_isInFlight` 保持 false**
                // （人在甲板上，原版甲板飞机就是这个值；设 true 会让飞行物理重新介入 ⇒"抽搐一下"）。
                if (obj != null) ClearLandingLock(obj, "ToPostLanding（着舰停稳 · 保持甲板态）", restoreInFlight: false);

                // ★ **把飞机自己的航点清干净**（用户 2026-10-14："为什么降落的飞机在着舰后又会生成一串路点"）：
                //   进场航线 / 最后进近那一串航点是"飞下来"用的，落地后没人收 ⇒ 一架**停在甲板上**的飞机
                //   身上还挂着剩下的航点（原版地图上就是**一串路点**，还可能被原版当成"它还要去哪儿"）。
                //   这里落地就清空；之后 mod 靠自己的 `e.Route` 驱动甲板滑行，不用飞机的航点。
                //   （⚠ 与"`taxi._waypoints` 不能清"那条不冲突：那是 `Taxi` 状态机自己的表，
                //     这里是飞机 `_userRoot` 上的航点任务。）
                if (obj != null) { try { obj.RemoveWaypoints(); } catch { /* 忽略 */ } }

                FlightDeckOpsDebug.Diag("FlightDeckOps: [着舰] B 释放升降机前");
                // 升降机占用还掉（我们不停在升降机上）；降落点先占着（LandedHold 语义）
                TryReleaseElevator(e);
                FlightDeckOpsDebug.Diag("FlightDeckOps: [着舰] C 升降机已释放");

                var rp = ResolveApproachPoint(e);
                var el = ElevatorOf(e);
                bool handed = false;
                FlightDeckOpsDebug.Diag("FlightDeckOps: [着舰] D 降落点=" + (rp != null ? rp._sectionName : "null")
                    + " 升降机=" + (el != null ? el._sectionName : "null"));
                if (deck != null && obj != null && rp != null && el != null)
                {
                    AllowCreate = true;
                    try
                    {
                        var task = new RecoveryTask(deck, obj, rp, el);
                        FlightDeckOpsDebug.Diag("FlightDeckOps: [着舰] E RecoveryTask 已建");
                        deck.addFlightDeckTask(task, false);
                        FlightDeckOpsDebug.Diag("FlightDeckOps: [着舰] F 任务已挂到甲板，推 ClearRunway 前");
                        try { task._stateMachine.SetStateByName("ClearRunway"); handed = true; }
                        catch (Exception ex) { FlightDeckOpsDebug.Warn("FlightDeckOps: 推进 ClearRunway 失败: " + ex.Message); }
                        FlightDeckOpsDebug.Diag("FlightDeckOps: [着舰] G 已推 ClearRunway handed=" + handed);
                    }
                    catch (Exception ex)
                    {
                        FlightDeckOpsDebug.Warn("FlightDeckOps: 建回收任务失败: " + ex.Message);
                    }
                    finally { AllowCreate = false; }
                }

                // 原版 `ClearRunway.onExit` 会开座舱盖（`Canopy_Extend`）；mod 让飞机就地停在降落点，
                // 状态机停在 ClearRunway 不会走 onExit → 这里照原版补一次（用户 2026-10-10 问"降落后执行的是什么动画"）。
                FlightDeckOpsDebug.Diag("FlightDeckOps: [着舰] H 补座舱盖动画前");
                if (obj != null) { try { obj.PlayCodeAnim("Canopy_Extend"); } catch { /* 忽略 */ } }
                FlightDeckOpsDebug.Diag("FlightDeckOps: [着舰] I 动画已补，收尾字段前");

                // （状态字段 + `ClearLandingLock` 已在方法**开头**无条件落地，见那里的注释。）

                FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 着舰停稳（"
                    + (string.IsNullOrEmpty(e.CurrentSection) ? "降落点" : e.CurrentSection) + "）"
                    + (handed ? "，已交 mod 甲板驱动" : "（未建回收任务，原地待命）")
                    + "；降落 CD 将在进入位置后开始结算");

                // 降落后处理：自动回收入库 / 自动清空着舰区（二者互斥）
                var postCfg = FlightDeckOpsConfig.Loaded;
                if (postCfg != null && postCfg.AutoRecallToHangar)
                    TryAutoRecallToHangar(e);
                else
                    TryAutoClearLandingArea(e);
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: ToPostLanding 异常: " + ex.Message);
            }
        }

        /// <summary>
        /// 《自动清空着舰区》开关（cfg `AutoClearLandingArea=1`）：着舰停稳后，**自动**把飞机派往
        /// **最近的、有滑行路线的空闲存放位**（存放位/加油位/整备位都算），**也包括升降机点位** ——
        /// 免得它一直占着跑道、后面的飞机没法降（用户 2026-10-11）。
        /// </summary>
        /// <summary>段名里的序号（`TaxiPoint12` → 12，`LaunchPoint3` → 3）；认不出来给 int.MaxValue
        /// （排在最后）。给"优先停放位按序号从小到大依次停"用。</summary>
        private static int SectionIndex(string section)
        {
            try
            {
                if (string.IsNullOrEmpty(section)) return int.MaxValue;
                int i = section.Length - 1;
                while (i >= 0 && char.IsDigit(section[i])) i--;
                if (i == section.Length - 1) return int.MaxValue;      // 末尾没数字
                int v;
                return int.TryParse(section.Substring(i + 1), out v) ? v : int.MaxValue;
            }
            catch { return int.MaxValue; }
        }

        private static void TryAutoClearLandingArea(DeckOpsAircraft e)
        {
            try
            {
                var cfg = FlightDeckOpsConfig.Loaded;
                if (cfg == null || !cfg.AutoClearLandingArea || cfg.AutoRecallToHangar) return;
                var deck = e.Deck;
                var obj = e.Vehicle;
                if (deck == null || obj == null) return;

                // ★ **AI 船不走这一条**（用户 2026-10-14："飞机降落后，无法前往对应升降机"）：
                //   AI 的回收链是"着舰 → 直奔最近的空位升降机 → 回收进机库"（`DeckOpsAi.Tick`），
                //   一旦被这条自动派位丢进某个存放位，它就**永远停在甲板上**、AI 的库存再也回不去
                //   （日志实证：F-14A 着舰停稳 RecoveryPoint1 后立刻被《自动清空着舰区》派去 TaxiPoint13，
                //    之后再也没有"去升降机/回收进机库"那几步）。
                if (DeckOpsAi.IsAiDeck(deck))
                {
                    FlightDeckOpsDebug.Diag("FlightDeckOps: [AI] " + e.DisplayName
                        + " 着舰后由 AI 回收链接手（自动清空着舰区不适用）");
                    return;
                }

                var from = DeckOpsMove.CurrentPoint(e);
                if (from == null)
                {
                    FlightDeckOpsDebug.Diag("FlightDeckOps: 《自动清空着舰区》" + e.DisplayName
                        + " 未找到当前所在点位（CurrentSection=\"" + e.CurrentSection + "\"）→ 这轮不派位");
                    return;
                }
                Vector3 here = obj.transform.localPosition;
                int nCand = 0, nUsable = 0, nNoRoute = 0;      // 诊断用（挑不到位子时把原因说清楚）

                // ① 停机位候选 = **所有分区点**（存放/加油/整备这些"功能性位置"都算），
                //    过滤掉：自己脚底下那个、已被别人占/预定的、算不出滑行路线的。
                //    ★ **优先停放**（`DeckOpsPreferParking=1`）的位子：**按段名序号从小到大依次停**，
                //      不是挑最近的；**优先位全被占满了**才退到"最近的普通分区点"
                //      （用户 2026-10-11："如果有优先停机位，那就按照优先停机位的序号从小到大依次停，
                //       优先全部占用再考虑最近的点"）。
                string best = null; float bestD = float.MaxValue;
                string bestPrefer = null; int bestPreferIdx = int.MaxValue;
                var prof = DeckOpsRegistry.GetOrCreate(deck);
                if (prof != null && deck._taxiPoints != null)
                {
                    for (int i = 0; i < deck._taxiPoints.Count; i++)
                    {
                        var tp = deck._taxiPoints[i];
                        if (tp == null || string.IsNullOrEmpty(tp._sectionName)) continue;
                        if (!prof.Features.ContainsKey(tp._sectionName)) continue;             // 不是分区点
                        nCand++;
                        if (string.Equals(tp._sectionName, e.CurrentSection, StringComparison.OrdinalIgnoreCase)) continue;
                        // ★ "可用"＝**没被别人占/预定、也没被互斥或挡路封住**（用户 2026-10-12：
                        //   "存放位如果因为互斥、被挡住等原因，也应该被自动脚本视为被占用"）——
                        //   否则会挑上一个派不进去的位子（`AssignSpotTo` 被拒）→ 飞机留在跑道上。
                        if (!DeckOpsZones.SpotUsable(deck, tp._sectionName, e)) continue;
                        nUsable++;
                        if (DeckOpsMove.BuildRoute(deck, from, tp).Count == 0) { nNoRoute++; continue; }   // 算不出路线
                        bool prefer = (prof.FeatureOf(tp._sectionName) & DeckOpsFeature.PreferParking) != 0;
                        if (prefer)
                        {
                            int idx = SectionIndex(tp._sectionName);                            // 段名里的序号
                            if (idx < bestPreferIdx) { bestPreferIdx = idx; bestPrefer = tp._sectionName; }
                        }
                        else
                        {
                            float d = (tp._position - here).sqrMagnitude;
                            if (d < bestD) { bestD = d; best = tp._sectionName; }
                        }
                    }
                }
                if (bestPrefer != null)
                {
                    best = bestPrefer;
                    FlightDeckOpsDebug.Diag("FlightDeckOps: " + e.DisplayName + " 自动派位：优先停放位里序号最小的是 " + best);
                }
                if (best != null)
                {
                    if (DeckOpsZones.AssignSpotTo(e, best))
                    {
                        e.NeedsAttention = false;      // 自动派走了 → 不用玩家管，别闪（用户 2026-10-11）
                        e.ParkedOnRunway = false;      // ★ 自动派走也要消"停在跑道上"标记（用户 2026-10-11："自动停机功能也要清这个"）
                        FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName
                            + " 《自动清空着舰区》→ 存放位 " + best);
                    }
                    return;
                }

                FlightDeckOpsDebug.Diag("FlightDeckOps: 《自动清空着舰区》" + e.DisplayName
                    + " 没挑到存放位（分区点 " + nCand + " 个／可用 " + nUsable + " 个／其中算不出路线 "
                    + nNoRoute + " 个，当前在 " + e.CurrentSection + "）→ 试升降机");

                // ② 没有可用存放位 → 停到**升降机的停机位**（用户 2026-10-12："允许双点则选择双点"）。
                //    挑"这台机型**真正能占到**空位"的梯（`CanAssignFor`：算机型白名单 + 单双点互斥），
                //    允许多点的机型直接点**它靠后的存放位**（`#2`…），否则交给 mod 自动挑第 1 位。
                if (deck._elevators != null)
                {
                    string iniName = obj._obp != null ? obj._obp._objectIniName : "";
                    string bestEl = null; int bestSlot = -1; float bestElD = float.MaxValue;
                    for (int i = 0; i < deck._elevators.Count; i++)
                    {
                        var el = deck._elevators[i];
                        if (el == null || string.IsNullOrEmpty(el._sectionName)) continue;
                        if (DeckOpsMove.BuildRoute(deck, from, el).Count == 0) continue;
                        if (!DeckOpsElevatorMulti.CanAssignFor(deck, el, iniName)) continue;   // 没该机能用的空位
                        float d = (el._position - here).sqrMagnitude;
                        if (d < bestElD) { bestElD = d; bestEl = el._sectionName; bestSlot = WantedSlot(deck, el, obj); }
                    }
                    if (bestEl != null)
                    {
                        // 想指定存放位 → 用面板那套 `段名#位号`（位号 1 起）
                        string target = bestSlot >= 1 ? bestEl + "#" + (bestSlot + 1) : bestEl;
                        if (DeckOpsLanding.SendToElevator(e, target))
                        {
                            e.NeedsAttention = false;  // 自动派走了 → 不闪（同上）
                            e.ParkedOnRunway = false;  // ★ 同上：自动派走也消"停在跑道上"标记
                            FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName
                                + " 《自动清空着舰区》→ 升降机 " + target);
                        }
                        else
                            FlightDeckOpsDebug.Diag("FlightDeckOps: 《自动清空着舰区》派往升降机 "
                                + target + " 被拒绝（可能没空位）");
                    }
                }
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: TryAutoClearLandingArea 异常: " + ex.Message);
            }
        }

        /// <summary>
        /// 《降落后自动回收入库》：着舰停稳后选**离停稳位置最近的升降机**，
        /// 派过去；到梯就位后由 `RecallOnArrivalSection` 自动 `RecallToHangar` 送进机库。
        /// 与《自动清空着舰区》互斥。
        /// </summary>
        private static void TryAutoRecallToHangar(DeckOpsAircraft e)
        {
            try
            {
                var cfg = FlightDeckOpsConfig.Loaded;
                if (cfg == null || !cfg.AutoRecallToHangar) return;
                if (e == null || e.Deck == null || e.Vehicle == null) return;
                if (DeckOpsAi.IsAiDeck(e.Deck)) return;                 // AI 船本来就走回收链

                var from = DeckOpsMove.CurrentPoint(e);
                if (from == null) return;
                Vector3 here = e.Vehicle.transform.localPosition;
                string ini = e.Vehicle._obp != null ? e.Vehicle._obp._objectIniName : "";

                string bestEl = null;
                float bestD = float.MaxValue;
                if (e.Deck._elevators != null)
                {
                    for (int i = 0; i < e.Deck._elevators.Count; i++)
                    {
                        var el = e.Deck._elevators[i];
                        if (el == null || string.IsNullOrEmpty(el._sectionName)) continue;
                        if (!DeckOpsPointToggle.IsEnabled(e.Deck, el._sectionName)) continue;   // 面板关闭
                        if (!string.IsNullOrEmpty(DeckOpsZones.BlockedByVanilla(e.Deck, el._sectionName))) continue;
                        if (DeckOpsMove.BuildRoute(e.Deck, from, el).Count == 0) continue;
                        if (!DeckOpsElevatorMulti.CanAssignFor(e.Deck, el, ini)) continue;
                        float d = (el._position - here).sqrMagnitude;
                        if (d < bestD) { bestD = d; bestEl = el._sectionName; }
                    }
                }
                if (bestEl == null)
                {
                    FlightDeckOpsDebug.Diag("FlightDeckOps: " + e.DisplayName
                        + " 降落后自动回收：没有可用/可抵达的升降机 → 等待重试");
                    return;
                }

                if (DeckOpsLanding.SendToElevator(e, bestEl))
                {
                    e.RecallOnArrivalSection = bestEl;          // 到梯就位后自动回收入库
                    e.NeedsAttention = false;
                    e.ParkedOnRunway = false;
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName
                        + " 降落后自动回收 → 最近升降机 " + bestEl + "（到梯后入库）");
                }
                else
                    FlightDeckOpsDebug.Diag("FlightDeckOps: " + e.DisplayName
                        + " 降落后自动回收：派往 " + bestEl + " 被拒绝 → 等待重试");
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: TryAutoRecallToHangar 异常: " + ex.Message);
            }
        }

        private static Elevator ElevatorOf(DeckOpsAircraft e)
        {
            try
            {
                if (e == null || e.Deck == null || string.IsNullOrEmpty(e.ApproachElevatorSection)) return null;
                return e.Deck._elevators != null
                    ? e.Deck._elevators.FirstOrDefault(x => x != null && x._sectionName == e.ApproachElevatorSection)
                    : null;
            }
            catch { return null; }
        }

        /// <summary>放弃 mod 降落（玩家改令 / 数据异常）→ 还占用 + 交还常规飞行。</summary>
        private static void Abort(DeckOpsAircraft e, string reason)
        {
            try
            {
                var obj = e.Vehicle;
                var rp = ResolveApproachPoint(e);
                if (rp != null && obj != null)
                {
                    try { rp.ReleaseObject(obj); rp._serviceState = FlightDeckPoint.ServiceState.Free; } catch { }
                }
                TryReleaseElevator(e);

                e.ApproachPointSection = "";
                e.ApproachElevatorSection = "";
                e.LandedHold = false;
                e.CurrentSection = "";
                e.CurrentZone = DeckOpsRole.None;
                e.Phase = DeckOpsPhase.Airborne;
                if (obj != null)
                {
                    obj.isLanding = false;
                    obj._flightDeckState = "";
                    ClearLandingLock(obj, "Abort（中止）");          // 中止 → 交还常规飞行，锁定也清掉
                }
                FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 中止 mod 降落（" + reason + "），交还常规飞行");
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: Abort 异常: " + ex.Message);
            }
        }

        // ------------------------------------------------------------------
        //  辅助
        // ------------------------------------------------------------------

        private static RecoveryPoint ResolveApproachPoint(DeckOpsAircraft e)
        {
            if (e == null || string.IsNullOrEmpty(e.ApproachPointSection)) return null;
            return DeckOpsMove.ResolvePoint(e.Deck, e.ApproachPointSection) as RecoveryPoint;
        }

        private static void TryReleaseElevator(DeckOpsAircraft e)
        {
            try
            {
                var el = ElevatorOf(e);
                if (el == null || el._incomingObjects == null) return;
                el._incomingObjects.Remove(e.Vehicle);
                if (el._incomingObjects.Count == 0) el._serviceState = FlightDeckPoint.ServiceState.Free;
            }
            catch { /* 忽略 */ }
        }

        private static MotionController Ctl(ObjectBase obj)
        {
            if (obj is Aircraft a) return a.Motioncontroller;
            if (obj is Helicopter h) return h.Motioncontroller;
            return null;
        }

        /// <summary>
        /// 上一次 `PickRecoveryPoint` 失败的原因明细（诊断用）。
        ///
        /// 起因（用户 2026-10-14，玩家反馈）："降落航线只有 3 架停稳了才进新飞机" ——
        /// 日志里前 3 架进场后，第 4 架起一律"本轮没有空闲降落点"，
        /// 直到这 3 架**全部着舰停稳**才放行。光看这行看不出被哪条判据挡住，
        /// 所以把每个降落点、每条过滤项为什么被拒**逐条攒起来**，失败时打一行。
        /// </summary>
        private static string _pickRejectWhy = "";
        /// <summary>「选降落点全被拒」诊断的限流（原因不变时最多 2 秒一行）。</summary>
        private static float _nextPickDiag;
        private static string _lastPickDiagWhy = "";

        /// <summary>上一次 `PickElevator` 每台梯为什么不能用（诊断用，拼进上面的原因串）。</summary>
        private static string _elevRejectWhy = "";

        /// <summary>选一个空闲降落点（照抄原版 HoldingPattern.TryGetRecoveryPoint 的过滤项）。</summary>
        private static RecoveryPoint PickRecoveryPoint(FlightDeck deck, ObjectBase obj)
        {
            try
            {
                if (deck == null || deck._recoveryPoints == null || deck._recoveryPoints.Count == 0) return null;

                var ac = obj as Aircraft;
                VehicleType vt = obj is Helicopter ? VehicleType.Helicopter
                    : (ac != null && ac.Ap._isVTOL ? VehicleType.VTOL : VehicleType.Plane);
                bool isLarge = ac != null && ac.Ap._isLarge;
                bool isVeryLarge = ac != null && ac.Ap._isVeryLarge;
                string ini = obj._obp != null ? obj._obp._objectIniName : "";
                var roles = obj._obp != null ? obj._obp._unitRoles : null;

                // ★ **照原版 `HoldingPattern.TryGetRecoveryPoint` 的过滤项**（用户 2026-10-11：
                //   "现在仍然无法做到降落路径里有更多飞机，查看原版相关机制"）—— 原版只有这 4 条：
                //   · 该点距上次使用满 `_landingInterval`；· `IsAllowed(机型)`；· `CheckSupport(...)`；
                //   · `IsBlockedByPoint`。
                //   ⚠ **原版拿 `_incomingObjects` 只做"清理空引用"，从不拿它当门槛** ——
                //   mod 以前多加了"降落点有人就跳过"，而"航线上还有飞机"也算在里面 ⇒
                //   **同一时刻只可能有 1 架在降落航线上** ✗（这就是"航线上放不进更多飞机"的真凶）。
                //   现在照原版：允许多架同时进场（各飞各的 Circuit/下滑），
                //   点与点之间的"别同时用"仍由 `_landingInterval` 兜着。
                var why = new List<string>();
                for (int i = 0; i < deck._recoveryPoints.Count; i++)
                {
                    var rp = deck._recoveryPoints[i];
                    if (rp == null) { why.Add("#" + i + " 空点"); continue; }
                    string nm = string.IsNullOrEmpty(rp._sectionName) ? "#" + i : rp._sectionName;
                    if (GameTime.missionElapsedTime - rp._lastUsageStartTime < rp._landingInterval)
                    {
                        why.Add(nm + " 冷却未满(" + (GameTime.missionElapsedTime - rp._lastUsageStartTime).ToString("0")
                            + "/" + rp._landingInterval.ToString("0") + "s)");
                        continue;
                    }
                    if (!rp.IsAllowed(vt)) { why.Add(nm + " 机型不允许"); continue; }
                    if (!rp.CheckSupport(ini, roles, isLarge, isVeryLarge)) { why.Add(nm + " 不支持该机型"); continue; }
                    // ★ **降落后停在点上待命的飞机**（用户 2026-10-19："降落后停住算什么"）：
                    //   它已经不在 `_incomingObjects` 里（否则会把互斥的起飞位锁死），改用
                    //   `Claim/IsOccupied` 标记"这个点停着飞机"。这里必须显式查，否则另一架
                    //   会被派到同一个点、压上停着的那架。被派走时 `ReleaseLandingHold` 会清。
                    if (rp.IsOccupied && !ReferenceEquals(rp.OccupyingObject, obj))
                    {
                        why.Add(nm + " 停着飞机");
                        continue;
                    }
                    // ★ **原版 `IsBlockedByPoint` 的宽松版**（用户 2026-10-14 诊断结论，见 `IsBlockedByPointLenient`）：
                    //   照原版一口咬死 ⇒ "某台互斥梯只是被一架**仍在空中进近**的飞机预约着"也算封锁，
                    //   于是那架在天上飞的 5～6 分钟里整个降落点被封，后面的飞机一架都进不来
                    //   （＝玩家报的"只有 3 架停稳了才进新飞机"）。
                    if (IsBlockedByPointLenient(rp)) { why.Add(nm + " 原版互斥点忙(IsBlockedByPoint)"); continue; }
                    // ★ **降落位开关**（用户 2026-10-11："为降落位也加上起飞位那种开关，处理互斥与起飞位一样"）：
                    //   面板「开关降落位」关掉的降落位不能用来降落（与起飞位那套对称，见 `PickLaunchPointCandidates`）。
                    if (!DeckOpsPointToggle.IsEnabled(deck, rp._sectionName)) { why.Add(nm + " 开关已关"); continue; }
                    // 与**已占用的互斥点位**冲突（`DeckOpsBlocks` 双向互斥）→ 也跳过（与起飞位候选同一套判据）。
                    var clash = DeckOpsZones.BlockedBy(deck, rp._sectionName, null);
                    if (clash != null) { why.Add(nm + " 与 " + clash.DisplayName + " 互斥"); continue; }
                    // ★ **与它互斥的升降机正被使用**（含"飞机停在升降机上"）→ 这个降落点现在不能用
                    //   （用户 2026-10-12："同样需要与降落点互斥"—— 与起飞位 `AssignLaunchTo` 完全对称）。
                    string busyEl = DeckOpsZones.BlockedByBusyElevator(deck, rp._sectionName);
                    if (!string.IsNullOrEmpty(busyEl)) { why.Add(nm + " 与使用中的梯 " + busyEl + " 互斥"); continue; }
                    // 照原版：只把 `_incomingObjects` 里的空/已销毁项清掉（不拿它当过滤）
                    try
                    {
                        if (rp._incomingObjects != null)
                            for (int k = rp._incomingObjects.Count - 1; k >= 0; k--)
                            {
                                var o = rp._incomingObjects[k];
                                if (o == null || o.IsDestroyed) rp._incomingObjects.RemoveAt(k);
                            }
                    }
                    catch { /* 忽略 */ }
                    if (PickElevator(rp, obj, isLarge, isVeryLarge) == null)
                    {
                        why.Add(nm + " 无可用梯[" + _elevRejectWhy + "]");
                        continue;
                    }
                    _pickRejectWhy = "";
                    return rp;
                }

                // 全部候选被拒 → 把原因攒成一行（诊断：用户 2026-10-14）
                _pickRejectWhy = why.Count > 0 ? string.Join("；", why.ToArray()) : "无降落点";
                // ★ **限流**（用户 2026-10-17 的日志里同一行刷了 275 次/几秒）：这个函数每帧、每架排队的
                //   飞机都会调；每帧拼一串字符串 + 写日志既费性能又把关键日志埋了。原因不变时最多 2 秒一行。
                if (Time.unscaledTime >= _nextPickDiag || !string.Equals(_lastPickDiagWhy, _pickRejectWhy))
                {
                    _nextPickDiag = Time.unscaledTime + 2f;
                    _lastPickDiagWhy = _pickRejectWhy;
                    FlightDeckOpsDebug.Diag("FlightDeckOps: [选降落点] 全被拒 —— " + _pickRejectWhy
                        + "│升降机 " + ElevatorStateText(deck));
                }
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: PickRecoveryPoint 异常: " + ex.Message);
            }
            return null;
        }

        /// <summary>
        /// **原版 `IsBlockedByPoint` 的宽松版**（用户 2026-10-14，玩家反馈定位）。
        ///
        /// 原版口径（`FlightDeckPoint.IsBlockedByPoint`）：`_blockedElevators` /
        /// `_blockedLaunchPoints` / `_blockedRecoveryPoints` 里**任何一个 `IsBusy`** 就算封锁，
        /// 而 `IsBusy` ＝ `_incomingObjects.Count > 0`。
        ///
        /// 问题：mod（照原版 `HoldingPattern.TryGetRecoveryPoint`）在**飞机刚进进场航线那一刻**
        /// 就把梯登记进 `el._incomingObjects`，一直留到着舰停稳。该舰 `[RecoveryPoint1]` 与
        /// `Elevator3` 互斥 ⇒ 只要"用着 E3 的那架"还在空中飞，`IsBlockedByPoint` 恒为 true ⇒
        /// **整个降落点被封 5～6 分钟，后面所有飞机只能排队**
        /// （新日志实证：13:36 起 `IsBlockedByPoint` 一直挡到 18:46 第三架着舰停稳）。
        ///
        /// 放宽：互斥**梯**那一侧，如果那台梯只是被"**还在空中进近的 mod 飞机**"预约着
        /// （`_incomingObjects` 里每一项都对应一架 `Phase == Approaching` 的 mod 飞机），
        /// 就不算忙 —— 那只是 mod 自己排的队，不是"梯被实体占着"。
        /// 梯上真停了飞机、预约来自原版/其它来源、或互斥的是起飞位/降落点 ⇒ 照原版封锁。
        /// </summary>
        private static bool IsBlockedByPointLenient(RecoveryPoint rp)
        {
            try
            {
                if (rp == null) return true;
                if (rp._blockedLaunchPoints != null)
                    foreach (var lp in rp._blockedLaunchPoints)
                        if (lp != null && lp.IsBusy) return true;
                if (rp._blockedRecoveryPoints != null)
                    foreach (var rp2 in rp._blockedRecoveryPoints)
                        if (rp2 != null && rp2.IsBusy) return true;
                if (rp._blockedElevators != null)
                    foreach (var el in rp._blockedElevators)
                    {
                        if (el == null || !el.IsBusy) continue;
                        if (OnlyIncomingAirborneApproach(el)) continue;   // 只是 mod 的空中预约 → 不算忙
                        return true;
                    }
                return false;
            }
            catch { return rp != null && rp.IsBlockedByPoint; }
        }

        /// <summary>
        /// 这台梯的"忙"是不是**只由"还在空中进近的 mod 飞机"**造成（`IsBlockedByPointLenient` 用）。
        /// 只要有一项不属于这种情况（原版登记的、已经着舰的、已销毁的引用）就返回 false（＝照原版算忙）。
        /// </summary>
        private static bool OnlyIncomingAirborneApproach(Elevator el)
        {
            try
            {
                var list = el != null ? el._incomingObjects : null;
                if (list == null || list.Count == 0) return false;
                for (int i = 0; i < list.Count; i++)
                {
                    var o = list[i];
                    if (o == null || o.IsDestroyed) return false;      // 脏引用 → 保守，算忙
                    DeckOpsAircraft ac;
                    if (!FlightDeckOpsRuntime.TryGet(o, out ac) || ac == null) return false;
                    if (ac.Phase != DeckOpsPhase.Approaching) return false;
                }
                return true;
            }
            catch { return false; }
        }

        /// <summary>把全舰升降机的"现在能不能接机"的状态摊平成一行文本（诊断用）。</summary>
        private static string ElevatorStateText(FlightDeck deck)
        {
            try
            {
                if (deck == null || deck._elevators == null) return "(无梯)";
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < deck._elevators.Count; i++)
                {
                    var el = deck._elevators[i];
                    if (el == null) continue;
                    if (sb.Length > 0) sb.Append("，");
                    sb.Append(el._sectionName).Append("[")
                      .Append("状态=").Append(el._serviceState)
                      .Append(" 待接=").Append(el._incomingObjects != null ? el._incomingObjects.Count : -1)
                      .Append(" 单机库=").Append(el._singleVehicleHangar)
                      .Append(" 已放行=").Append(el._vehicleLaunched)
                      .Append("]");
                }
                return sb.ToString();
            }
            catch { return "(读取异常)"; }
        }

        /// <summary>
        /// 给这架落地后的飞机挑一台升降机。
        ///
        /// 口径（用户 2026-10-14）：**优先用原版"降落点绑定的梯"**
        /// —— `[RecoveryPointN] AssociatedElevators=` 读进来的 `rp._elevators`；
        /// **只有当这个键没写**（`rp._elevators` 为空）才**按序号临时指定**一台
        /// （按升降机声明顺序取第一台能接的）。
        /// ⚠ 注意：**绝不会因为"绑定的那台正被占用"就换梯** —— 占用是排队的事，不是换梯的理由
        /// （用户原话："如果没有写（注意不是这个梯被占用）就按序号临时指定一个梯"）。
        /// 只有"绑定那几台**没有一台接得下这个机型**"（不支持该机型 / 正在起飞 / 互斥点被占）才退回按序号挑，
        /// 免得永久卡在排队区。
        ///
        /// 过滤（两条路都走）：不能是正在起飞的、不能是"单机机库还没放行"的、要能接这机型的、
        /// 与它互斥的点位没被占。
        /// </summary>
        private static Elevator PickElevator(RecoveryPoint rp, ObjectBase obj, bool isLarge, bool isVeryLarge)
        {
            try
            {
                var deck = rp != null ? rp._flightDeck : null;
                if (deck == null && obj != null && obj._obp != null) deck = obj._obp._flightDeck;
                if (deck == null || deck._elevators == null) return null;
                string ini = obj._obp != null ? obj._obp._objectIniName : "";
                var roles = obj._obp != null ? obj._obp._unitRoles : null;

                // ★ **AI 船**才走"降落点绑定的梯"这套（用户 2026-10-14："注意！我说的是AI"）——
                //   玩家自己的船保持 2026-10-11 定下的老口径（全舰按"待接机最少"挑），
                //   免得布局一改"关联的梯接不下"就把玩家的降落卡住。
                if (DeckOpsAi.IsAiDeck(deck))
                {
                    // ① **降落点绑定的梯**（原版 `AssociatedElevators`）：在这几台里按"待接机最少"挑
                    var bound = rp != null ? rp._elevators : null;
                    if (bound != null && bound.Count > 0)
                    {
                        Elevator bestB = null;
                        int bestCountB = int.MaxValue;
                        var bw = new List<string>();
                        for (int i = 0; i < bound.Count; i++)
                        {
                            var elb = bound[i];
                            string w;
                            if (!UsableForLanding(deck, elb, ini, roles, isLarge, isVeryLarge, out w))
                            { bw.Add((elb != null ? elb._sectionName : "null") + "(" + w + ")"); continue; }
                            int n = elb._incomingObjects != null ? elb._incomingObjects.Count : 0;
                            if (n < bestCountB) { bestCountB = n; bestB = elb; }
                        }
                        if (bestB != null) { _elevRejectWhy = ""; return bestB; }
                        _elevRejectWhy = "绑定梯" + (rp != null ? rp._sectionName : "") + "：" + string.Join("、", bw.ToArray());
                        FlightDeckOpsDebug.Diag("FlightDeckOps: " + (rp != null ? rp._sectionName : "降落点")
                            + " 绑定的升降机没有一台接得下（" + _elevRejectWhy + "），退回按序号挑");
                    }

                    // ② **没写绑定**（或绑定那几台全不接）→ **按序号临时指定**：声明顺序第一台能接的
                    var sw = new List<string>();
                    for (int i = 0; i < deck._elevators.Count; i++)
                    {
                        var el2 = deck._elevators[i];
                        string w;
                        if (UsableForLanding(deck, el2, ini, roles, isLarge, isVeryLarge, out w))
                        { _elevRejectWhy = ""; return el2; }
                        sw.Add((el2 != null ? el2._sectionName : "null") + "(" + w + ")");
                    }
                    _elevRejectWhy = (_elevRejectWhy.Length > 0 ? _elevRejectWhy + "；" : "")
                        + "按序号：" + string.Join("、", sw.ToArray());
                    return null;
                }

                // ③ 玩家船（以及非 AI 甲板）：老口径 —— 全舰所有升降机里按"待接机最少"挑
                Elevator best = null;
                int bestCount = int.MaxValue;
                var pw = new List<string>();
                for (int i = 0; i < deck._elevators.Count; i++)
                {
                    var el = deck._elevators[i];
                    string w;
                    if (!UsableForLanding(deck, el, ini, roles, isLarge, isVeryLarge, out w))
                    { pw.Add((el != null ? el._sectionName : "null") + "(" + w + ")"); continue; }
                    int n = el._incomingObjects != null ? el._incomingObjects.Count : 0;
                    if (n < bestCount) { bestCount = n; best = el; }
                }
                _elevRejectWhy = best != null ? "" : "按序号：" + string.Join("、", pw.ToArray());
                return best;
            }
            catch { return null; }
        }

        /// <summary>
        /// 这台梯现在能不能用来接一架降落的飞机（不含"忙不忙/有没有飞机"——那些是排队的事）。
        /// `why`（诊断用，用户 2026-10-14）：被拒的原因一句话，接机时为 ""。
        /// </summary>
        private static bool UsableForLanding(FlightDeck deck, Elevator el, string ini,
                                             List<ObjectBaseParameters.UnitRoles> roles,
                                             bool isLarge, bool isVeryLarge, out string why)
        {
            why = "";
            try
            {
                if (el == null || string.IsNullOrEmpty(el._sectionName)) { why = "空梯"; return false; }
                if (!DeckOpsPointToggle.IsEnabled(deck, el._sectionName)) { why = "面板已关闭"; return false; }
                if (el._serviceState == FlightDeckPoint.ServiceState.Launching) { why = "正在起飞"; return false; }
                if (el._singleVehicleHangar && !el._vehicleLaunched) { why = "单机库没放行"; return false; }
                if (!el.CheckSupport(ini, roles, isLarge, isVeryLarge)) { why = "不支持该机型"; return false; }
                // ★ **与它互斥的点位被占用**的梯不接机（用户 2026-10-12："反之同理"）
                var blk = DeckOpsZones.BlockedBy(deck, el._sectionName, null);
                if (blk != null) { why = "互斥点被占(" + blk.DisplayName + ")"; return false; }
                string blkV = DeckOpsZones.BlockedByVanilla(deck, el._sectionName);
                if (!string.IsNullOrEmpty(blkV)) { why = "原版互斥点忙(" + blkV + ")"; return false; }
                return true;
            }
            catch (Exception ex) { why = "异常:" + ex.Message; return false; }
        }
    }

    // ----------------------------------------------------------------------
    //  拦下"创建原版降落任务"的三个入口（只有玩家舰 + 有飞机类型才接管）
    // ----------------------------------------------------------------------

    [HarmonyPatch(typeof(FlightDeck), nameof(FlightDeck.createReturnTask))]
    internal static class DeckOpsApproach_ReturnPatch
    {
        private static bool Prefix(FlightDeck __instance, ObjectBase objectToRecover)
            => !DeckOpsApproach.TakeOver(__instance, objectToRecover);
    }

    [HarmonyPatch(typeof(FlightDeck), nameof(FlightDeck.createCircuitTask))]
    internal static class DeckOpsApproach_CircuitPatch
    {
        private static bool Prefix(FlightDeck __instance, ObjectBase objectToRecover)
            => !DeckOpsApproach.TakeOver(__instance, objectToRecover);
    }

    [HarmonyPatch(typeof(FlightDeck), nameof(FlightDeck.createRecoveryTask))]
    internal static class DeckOpsApproach_RecoveryPatch
    {
        private static bool Prefix(FlightDeck __instance, ObjectBase objectToRecover)
            => !DeckOpsApproach.TakeOver(__instance, objectToRecover);
    }

    /// <summary>
    /// 着舰收尾时我们会建一个原版 RecoveryTask，它的构造器会 `setState(Approach)` →
    /// 立刻跑 `Approach.onEnter`（重设航点/速度、把飞机拉回原版进场）——把 mod 刚停稳的成果冲掉。
    /// mod 正在接管的飞机（Phase == Approaching）一律跳过原版进场。
    /// </summary>
    [HarmonyPatch(typeof(Approach), nameof(Approach.onEnter))]
    internal static class DeckOpsApproach_SkipVanillaPatch
    {
        // ⚠ 私有字段注入是 `___` + **字段名本身**。Approach 的字段叫 `_flightDeckTask`（带一个下划线），
        //   所以这里必须写 **四个**下划线 `____flightDeckTask` —— 写成三个会让 Harmony 去找 `flightDeckTask`，
        //   整类补丁应用失败（用户 2026-10-10："降落后还会执行展开起落架动画"就是这个补丁从来没生效）。
        private static bool Prefix(FlightDeckTask ____flightDeckTask)
        {
            try
            {
                var veh = ____flightDeckTask != null ? ____flightDeckTask.Vehicle : null;
                if (veh != null && FlightDeckOpsRuntime.TryGet(veh, out var e) && e != null && ModManaged(e))
                {
                    // 诊断：这一步被跳过是**正确**的（mod 已经自己飞完进场）。若日志里看不到它、
                    // 却看到"进场下滑：展开襟翼/起落架"，说明原版 Approach.onEnter 漏跑了（用户 2026-10-10 的问题 2）。
                    FlightDeckOpsDebug.Diag("FlightDeckOps: " + veh.getUIDAndName() + " 跳过原版 Approach.onEnter（mod 接管中 · "
                        + e.Phase + "）");
                    return false;
                }
            }
            catch { /* 忽略 */ }
            return true;
        }

        /// <summary>
        /// 这架是不是"**归 mod 管、且还在甲板/降落链上**"——那种情况一律**不让原版 `Approach.onEnter` 接手**。
        ///
        /// ⚠ 原来只判 `Phase == Approaching`，于是**着舰收尾那一瞬间漏网**
        /// （用户 2026-10-14："这怎么又降落后播放打开起落架了"）：
        /// `ToPostLanding` 现在是**先**把相位落成 `PostLanding`、**再**建 `RecoveryTask`
        /// （那次调整是为了"状态先落地、别被中间的异常跳过"），而 `RecoveryTask` 的构造器会
        /// `setState(Approach)` ⇒ 跑 `Approach.onEnter` ⇒ **原版那一套"放襟翼/展开起落架/伸尾钩"全会播一遍**。
        /// 判据放宽成"除 `Hangar`/`Airborne` 之外的相位都算 mod 接管中"，这条缝就补上了。
        /// </summary>
        private static bool ModManaged(DeckOpsAircraft e)
        {
            if (e == null) return false;
            switch (e.Phase)
            {
                case DeckOpsPhase.Hangar:      // 机库里，不该有 RecoveryTask
                case DeckOpsPhase.Airborne:    // 已经交还常规飞行
                    return false;
                default:
                    return true;
            }
        }
    }
}
