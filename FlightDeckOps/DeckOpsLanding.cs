using System;
using System.Linq;
using System.Collections.Generic;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// 步骤4/5/6：降落与回收。
    ///
    ///   · **降落道**（步骤4）：完全走原版 —— RecoveryTask 的 Approach / Rollout / ClearRunway
    ///     （进场航线、着舰、拦阻、折翼收钩）一行不改。
    ///   · **降落后**（步骤5）：在 `ClearRunway`（清空跑道）阶段把飞机从原版回收链里**摘出来**，
    ///     由 mod 送到一个空闲**存放位**；到位后进入 cfg.PostLandingLockdown 秒的不可操作锁定，
    ///     锁定结束后回到步骤2（可被指派去加油/整备/存放/起飞）。
    ///   · **升降机回收按钮**（步骤6）：停在升降机上的飞机，按下回收 → 播升降机下行动画 →
    ///     销毁实体并把机号还给机库（对应原版 Reef/DeSpawn 的效果）。
    /// </summary>
    internal static class DeckOpsLanding
    {
        /// <summary>升降机下行 + 回收的等待秒数（原版 RecycleTime 的量级）。</summary>
        private const float RecallDelay = 8f;

        /// <summary>被 Taxi Prefix 调用。返回 true = 本帧已接管（跳过原方法）。</summary>
        public static bool HandleTaxi(Taxi taxi, DeckOpsAircraft e, FlightDeckTask task)
        {
            try
            {
                if (!(task is RecoveryTask)) return false;

                // ★ **正在等换回原版起飞任务那一下**（用户 2026-10-15："到了起飞位又不起飞了"）：
                //   换任务要延后一帧做（否则原版 `OnFixedUpdate` 会抛 "Collection was modified"），
                //   而这一帧里任务还是 `RecoveryTask` + `ClearRunway` —— **绝不能**走下面那段
                //   `DetachFromRecovery`（那会把飞机拉回 `PostLanding`，它就在起飞位彻底趴窝了）。
                //   原地钉住，等下一帧换完任务交还原版。
                if (e.AwaitingLaunchSwap)
                {
                    DeckOpsMove.Tick(taxi, e);
                    return true;
                }

                // 已摘出原版链（在途/停位）→ mod 驱动
                switch (e.Phase)
                {
                    case DeckOpsPhase.MovingToZone:
                    case DeckOpsPhase.MovingToLaunch:
                    case DeckOpsPhase.MovingToLaunchHold:
                    case DeckOpsPhase.AtLaunchHold:
                    case DeckOpsPhase.AtLaunchReady:
                    case DeckOpsPhase.AtFueling:
                    case DeckOpsPhase.AtRearming:
                    case DeckOpsPhase.AtParking:
                    case DeckOpsPhase.PostLanding:
                    case DeckOpsPhase.Recalling:
                    case DeckOpsPhase.OnElevator:
                        DeckOpsMove.Tick(taxi, e);
                        return true;
                }

                // 首次接管：清空跑道阶段（原版此时已折翼收钩）→ 摘出回收链
                if (taxi is ClearRunway)
                {
                    DetachFromRecovery(taxi, task, e);
                    DeckOpsMove.Tick(taxi, e);
                    return true;
                }

                return false;
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: Landing.HandleTaxi 异常（放行本级）: " + ex);
                return false;
            }
        }

        /// <summary>
        /// 把飞机从原版回收链"截住"，**就地停在回收点待命**，等 mod 指令。
        ///
        /// ⚠️ 关键：**不能** removeFlightDeckTask、**不能**清空 taxi._waypoints。
        ///   · 任务一旦移除，FlightDeck 就不再 tick 它的状态机，Taxi.onFixedUpdate 也就
        ///     再不会被调用 —— 本 mod 的驱动入口（Prefix）会一并失效。
        ///   · 而 ClearRunway.IsFinished 只认 `_waypoints.Count == 0`。保持 waypoint 非空，
        ///     状态机就会一直停在 ClearRunway，既不往下走到 AlignAtElevator/EmbarkElevator
        ///     （那样会被拖进升降机），也不影响我们在 Prefix 里用自己的 Route 驱动飞机。
        ///
        /// 用户 2026-10-10：**别再自动派去存放位** —— 那个"空闲存放位"很可能就是升降机平台上的位子，
        /// 看着就是"降落完又被往升降机扯"。现在落到哪儿就停在哪儿（`PostLanding` 相位 = `Hold` 钉住），
        /// 位置登记成回收点段名（之后下指令就从这儿算路由）。
        /// 回收点的占用**先留着**（不给原版，免得下一次降落又挑中同一个点压上来），
        /// 等飞机被派走时由 <see cref="ReleaseLandingHold"/> 还回去。
        /// </summary>
        private static void DetachFromRecovery(Taxi taxi, FlightDeckTask task, DeckOpsAircraft e)
        {
            var veh = e.Vehicle;

            // 升降机的占用照旧还掉（我们没停在升降机上）。
            try { task._elevator?.ReleaseObject(veh); } catch { /* 忽略 */ }
            try { if (task._elevator != null) task._elevator._serviceState = FlightDeckPoint.ServiceState.Free; } catch { /* 忽略 */ }
            // ★ **降落点的 `_incomingObjects` 必须在这里移除**（用户 2026-10-19："仍然起飞不了"）：
            //   `IsBusy` = `_incomingObjects.Count > 0`，而本舰的 `RecoveryPoint1` 与所有起飞位
            //   互斥（`BlocksLaunchPoints`）。飞机已经停稳却还挂在 incoming 里 ⇒ 起飞位被
            //   永久判为 `IsBlockedByPoint`，一架都飞不了。改用它自己的占用标记
            //   （`Claim/IsOccupied`）表示"这个点停着飞机"，`IsBlockedByPoint` 不会看它。
            try
            {
                var rpLanded = task._recoveryPoint;
                if (rpLanded != null)
                {
                    rpLanded.ReleaseObject(veh);
                    if (rpLanded.OccupyingObject == null) rpLanded.Claim(veh);
                }
            }
            catch { /* 忽略 */ }
            try { veh._flightDeckState = ""; } catch { /* 忽略 */ }

            e.Route.Clear();
            e.TargetZone = DeckOpsRole.None;
            e.TargetSection = "";
            e.CurrentZone = DeckOpsRole.None;
            // ★ **别把"升空之前那个位子"的功能带过来**（用户 2026-10-14："降落后直接开始原地加油且不读秒"）：
            //   `CurrentSpotFeatures` 是"到位那一刻"记下的、升空时又没清 ⇒ 落到回收点后它还是旧值
            //   （多半带 Fueling）⇒ 自动加油巡检以为这架停在加油位上，**在降落点原地开加**；
            //   而作业推进只在 `AtFueling/AtRearming` 相位跑 ⇒ 秒数**一直不动**。这里一并归零。
            e.CurrentSpotFeatures = DeckOpsFeature.None;
            e.Job = DeckOpsSpotJob.None;          // 降落收尾：之前那件作业作废，别挂着 `JobInProgress` 挡后面的令
            e.CurrentSection = task._recoveryPoint != null ? task._recoveryPoint._sectionName : "";
            e.JustLanded = false;
            e.LandedHold = true;
            e.ParkedOnRunway = true;      // 降落后没动的标记（复飞判据；派活时消去）
            e.LoadoutSelectable = false;
            e.HoldingNow = false;
            e.Phase = DeckOpsPhase.PostLanding;
            e.LockdownRemaining = Lockdown(e);
            e.LandedLowFuel = IsLowFuel(e);   // 低油着舰 → 加油到门限就提前解锁（用户 2026-10-13）
            e.NeedsAttention = true;        // 降落后移交 → 甲板图上闪烁提示（选中后停）

            FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 已着舰 → 就地停在 "
                + (string.IsNullOrEmpty(e.CurrentSection) ? "降落点" : e.CurrentSection)
                + " 待命（锁定 " + e.LockdownRemaining.ToString("0") + "s），等 mod 指令");
        }

        /// <summary>
        /// **这台梯被一架要着舰的飞机预定了 ⇒ 梯上停了飞机就回收进机库腾位**
        /// （用户 2026-10-14："改成着舰梯上停了飞机就回收"）。
        ///
        /// 不看它是"出库待放飞的"还是"着舰等下去的" —— **只要已经停在这台梯上（`OnElevator`）就回收**。
        /// 回收是**升降机级**的：`RecallToHangar` 会把该梯所有存放位的飞机一起随平台送下去，
        /// 所以找到一架就够了。
        /// </summary>
        public static bool ClearElevatorForLanding(FlightDeck deck, Elevator el)
        {
            try
            {
                if (deck == null || el == null) return false;
                var occ = DeckOpsElevatorMulti.OccupantsOf(deck, el);
                if (occ == null || occ.Count == 0) return false;

                DeckOpsAircraft victim = null;
                for (int i = 0; i < occ.Count; i++)
                {
                    var v = occ[i].Value;
                    DeckOpsAircraft e2;
                    if (v == null || !FlightDeckOpsRuntime.TryGet(v, out e2) || e2 == null) continue;
                    if (e2.Phase != DeckOpsPhase.OnElevator) continue;   // 人还没坐上去，别再下一道令
                    victim = e2; break;
                }
                if (victim == null) return false;

                FlightDeckOpsDebug.Info("FlightDeckOps: 有飞机要着舰 → 把 " + (el._sectionName ?? "?")
                    + " 上停着的 " + victim.DisplayName + " 回收进机库腾位");
                return RecallToHangar(victim);
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: ClearElevatorForLanding 异常: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 停在回收点待命的飞机被派走时调用：把原版回收点的占用还给原版
        /// （不还的话原版一直以为那儿有飞机，后面降落全挤到别的点上）。
        /// </summary>
        public static void ReleaseLandingHold(DeckOpsAircraft e)
        {
            if (e == null) return;
            // ⚠ **"降落后没动"的标记要无条件清**（放在 `LandedHold` 那道守卫之前）——
            //   否则"被派去过别处、又停回降落点"这类 `LandedHold == false` 的情况会漏消，
            //   那架就一直被当成"占着跑道"（用户 2026-10-11："指定点后消去"）。
            e.ParkedOnRunway = false;
            if (!e.LandedHold) return;
            e.LandedHold = false;
            try
            {
                var p = DeckOpsMove.ResolvePoint(e.Deck, e.CurrentSection) as RecoveryPoint;
                if (p != null)
                {
                    p.ReleaseObject(e.Vehicle);
                    p.Release(e.Vehicle);      // 清掉着舰时 Claim 的"停着飞机"标记
                    p._serviceState = FlightDeckPoint.ServiceState.Free;
                }
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: ReleaseLandingHold 异常（忽略）: " + ex.Message);
            }
            // ★ **被派走就彻底脱离原版降落链**（用户 2026-10-11："降落到甲板后，我或者自动程式发出移动指令，
            //   就去除原版这个降落的状态，把它变成出库到甲板上的状态"）：
            //   把那个停在 `ClearRunway` 的 `RecoveryTask` 换成出库态的 `LaunchTask`
            //   （状态 `TaxiToLaunchPoint`，仍由 mod 驱动、等指令）。这样它既**不再占着降落点**，
            //   以后派去起飞位时也能像出库的飞机一样正常起飞（见 `DeckOpsZones.EnsureVanillaLaunchTask`）。
            //
            // ⚠ **AI 回收机不换**（用户 2026-10-14："AI 飞机又没有回收到升降机里，之前成功"）：
            //   AI 着舰后是**开去升降机、再下机库**（`DeckOpsAi` 那条链），根本不会再起飞。
            //   一换 LaunchTask，原版起飞链就插一脚 —— 日志实证：那架**分到 Elevator4**、
            //   却在同一刻被 `[挂平台] → Elevator3`（降落那台梯）挂上平台，之后**再无任何动作日志**
            //   （没到推出点、没卡住告警、没回收）⇒ 就那么杵在甲板上。
            if (!e.AiRecycling)
            {
                try { DeckOpsZones.EnsureVanillaLaunchTask(e, null); }
                catch { /* 忽略 */ }
            }
            else
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: [AI] " + e.DisplayName
                    + " 回收途中（去升降机下机库）→ 不换原版起飞任务");
            }
        }

        /// <summary>
        /// 降落后的飞机**被派进一个位子**（整备/加油/存放）时调用（由 `DeckOpsZones.OnArrivedAtZone`
        /// 检查 `JustLanded`）—— 降落 CD 从这里开始结算（用户 2026-10-10："降落后 cd 是进入整备位后结算"）。
        ///
        /// ⚠ **不改相位**：飞机停在它被派来的那个位子上，作业（整备/加油）照常跑；
        ///   `LockdownRemaining > 0` 只是让 `CanAcceptOrders` 为假（这期间不能再下新指令）。
        /// </summary>
        public static void BeginPostLandingLockdown(DeckOpsAircraft e)
        {
            try
            {
                if (e == null) return;
                e.JustLanded = false;
                e.LockdownRemaining = Lockdown(e);
                e.LandedLowFuel = IsLowFuel(e);   // 同上
                FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 进入 "
                    + (string.IsNullOrEmpty(e.CurrentSection) ? "位置" : e.CurrentSection)
                    + "，降落锁定开始结算 " + e.LockdownRemaining.ToString("0") + "s");
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: BeginPostLandingLockdown 异常: " + ex);
            }
        }

        private static float Lockdown(DeckOpsAircraft e)
        {
            return Mathf.Max(0f, DeckOpsTuning.PostLandingLockdown(e != null ? e.Deck : null));
        }

        /// <summary>这架**现在**的油量是否低于起飞门限（`LaunchFuelThreshold`，默认 15%）。</summary>
        private static bool IsLowFuel(DeckOpsAircraft e)
        {
            try
            {
                if (e == null) return false;
                return DeckOpsZones.FuelFraction(e) < DeckOpsTuning.LaunchFuelThreshold(e.Deck);
            }
            catch { return false; }
        }

        // ------------------------------------------------------------------
        //  步骤6：升降机回收按钮
        // ------------------------------------------------------------------

        /// <summary>把停在升降机上的飞机回收进机库。返回是否受理。</summary>
        /// <summary>
        /// 回收指令是**升降机级**的：这台升降机上两个存放点的飞机一起随平台下降，
        /// 然后按"第 1 位 → 第 2 位"依次进机库（用 RecallDelay + 位次×错峰时间排队）。
        /// </summary>
        /// <summary>同一次回收里，位次之间的错峰秒数（第 1 位先进机库）。</summary>
        private const float SlotStagger = 3f;

        public static bool RecallToHangar(DeckOpsAircraft e)
        {
            try
            {
                if (e == null || e.Vehicle == null || e.Deck == null)
                {
                    FlightDeckOpsDebug.Warn("FlightDeckOps: " + DeckOpsUiText.T("MsgRejRecallNoUnit",
                        "回收被拒绝：未找到该飞机或甲板", "recall rejected: no such aircraft/deck"));
                    return false;
                }
                e.ParkedOnRunway = false;      // 要进机库了，不再算"停在跑道上"（复飞判据）
                if (e.Phase != DeckOpsPhase.OnElevator)
                {
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejRecallNotOnEl",
                        "${Name} 不在升降机上，无法回收", "${Name}: not on an elevator — cannot recall",
                        "Name", e.DisplayName));
                    return false;
                }

                var elevator = FindElevator(e);
                var occ = elevator != null ? DeckOpsElevatorMulti.OccupantsOf(e.Deck, elevator) : null;
                if (occ == null || occ.Count == 0) occ = new List<KeyValuePair<int, ObjectBase>>();
                if (occ.Count == 0)
                {
                    // 没登记（老存档/异常）→ 退化成本机单独回收
                    // （不再播折翼动画 —— 用户 2026-10-11："点击回收至机库后，飞机执行了一次回收机翼动画，删掉"）
                    DeckOpsElevatorOps.Attach(e.Vehicle, elevator);       // 同样要挂平台才能随它下降
                    try
                    {
                        var ac0 = e.Vehicle as Aircraft;
                        if (ac0 != null)
                        {
                            DeckOpsMove.ResyncCommand(ac0.Motioncontroller, e.Vehicle.transform);
                            DeckOpsMove.FreezeAttached(ac0.Motioncontroller);
                        }
                    }
                    catch { /* 忽略 */ }
                    DeckOpsElevatorOps.BeginEmbark(elevator, e.Vehicle, recovery: true);   // mod 操作升降机：下放平台 + 开舱门
                    e.Phase = DeckOpsPhase.Recalling;
                    e.RecallTimer = RecallDelay;
                    e.DeSpawnStarted = false;
                    return true;
                }

                // 整台一起下：折叠 + 挂到升降机平台（原版就是这么让它随动的）
                int queued = 0;
                ObjectBase firstQueued = null;
                foreach (var kv in occ)
                {
                    DeckOpsAircraft other;
                    if (!FlightDeckOpsRuntime.TryGet(kv.Value, out other) || other == null) continue;
                    if (other.Phase != DeckOpsPhase.OnElevator)
                    {
                        // ★ 位子被**预定**了、人还在路上（`MovingToZone` / `MovingToSlot`）：
                        //   不能现在就带走，但也**不能扔掉** —— 记下"到梯后自动回收"，
                        //   否则这架到梯后永远留在平台上，"回收两架只回一架"（用户 2026-10-17）。
                        if (kv.Value != null)
                        {
                            other.RecallOnArrivalSection = elevator != null ? (elevator._sectionName ?? "") : "";
                            FlightDeckOpsDebug.Diag("FlightDeckOps: 回收：升降机 "
                                + (elevator != null ? elevator._sectionName : "?") + " 第 " + (kv.Key + 1)
                                + " 位的 " + DeckOpsElevatorMulti.Name(kv.Value) + " 还在路上（相位 " + other.Phase
                                + "，目标 " + (string.IsNullOrEmpty(other.TargetSection) ? "-" : other.TargetSection)
                                + "）→ 记下：到位后自动回收");
                        }
                        continue;
                    }

                    // 不播折翼动画（用户 2026-10-11："飞机执行了一次回收机翼动画，删掉"）
                    DeckOpsElevatorOps.Attach(kv.Value, elevator);
                    try
                    {
                        var ac = kv.Value as Aircraft;
                        if (ac != null)
                        {
                            DeckOpsMove.ResyncCommand(ac.Motioncontroller, kv.Value.transform);
                            // ★ 挂上平台后**只冻结自主移动、不钉位置**：`holdPosition` 会把它按在旧目标点上，
                            //   平台下降时下不去（用户 2026-10-11 的"到不了出生位"就是这个）。
                            DeckOpsMove.FreezeAttached(ac.Motioncontroller);
                        }
                    }
                    catch (Exception ex) { FlightDeckOpsDebug.Diag("  回收重同步: " + ex.Message); }
                    other.Phase = DeckOpsPhase.Recalling;
                    other.RecallTimer = RecallDelay + kv.Key * SlotStagger;   // 第 1 位先，第 2 位晚一点
                    other.DeSpawnStarted = false;                             // 还没切进"滑回出生位"那一段
                    if (firstQueued == null) firstQueued = kv.Value;
                    queued++;
                }

                // 同一趟回收只下一次"下放+开门"（DeckOpsElevatorOps 内部对进行中的一轮是幂等的）
                // ⚠ **必须用真正排队的那一架当 rider**：`occ[0]` 可能还在路上（相位不是 OnElevator），
                //   拿它当 rider 会让升降机在"没接到人"的情况下也往下走。
                if (queued > 0) DeckOpsElevatorOps.BeginEmbark(elevator, firstQueued, recovery: true);

                FlightDeckOpsDebug.Info("FlightDeckOps: 升降机 " + (elevator != null ? elevator._sectionName : "?")
                    + " 回收指令：带 " + queued + " 架下降进机库（mod 操作：下放平台+开舱门）");
                return queued > 0;
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejOpEx", "${Op} 执行异常：", "${Op} failed:", "Op", "RecallToHangar") + ex);
                return false;
            }
        }

        /// <summary>
        /// 把飞机**自己开到**升降机的存放位（"从回收点规划到存放位"）。
        /// 路径 = 滑行图走到该升降机（升降机本身就是滑行图节点）+ 最后一段直插平台上的位子。
        /// </summary>
        public static bool SendToElevator(DeckOpsAircraft e, string elevatorSection)
        {
            try
            {
                if (e == null || e.Deck == null)
                {
                    FlightDeckOpsDebug.Warn("FlightDeckOps: " + DeckOpsUiText.T("MsgRejNoUnit",
                        "指令被拒绝：未找到该飞机或甲板", "rejected: no such aircraft/deck"));
                    return false;
                }
                // 玩家重新指定了升降机/目的地 → 之前那条"到梯后自动回收"的记号作废
                e.RecallOnArrivalSection = "";
                // ⚠ 和别的指令一样要过"能不能接指令"这道门（用户 2026-10-11："刚出库生成的飞机，电梯都还没上，
                //   我点转移到他就执行了"）—— 刚生成的飞机相位是 MovingToSlot，这里以前没查，所以能把它半路派走。
                if (!e.CanAcceptOrders)
                {
                    FlightDeckOpsDebug.Warn("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejBlocked",
                        "${Name} 指令被拒绝：${Why}", "${Name}: rejected — ${Why}",
                        "Name", e.DisplayName, "Why", e.OrderBlockReason));
                    return false;
                }

                // 面板"转移到某一位"会把目标写成 `Elevator2#2`（位号 1 起）——
                // 用户 2026-10-11："我使用转移到点位功能时，也能转移到指定点位"。
                int wantSlot = -1;
                if (!string.IsNullOrEmpty(elevatorSection))
                {
                    int hash = elevatorSection.IndexOf('#');
                    if (hash > 0)
                    {
                        int n;
                        if (int.TryParse(elevatorSection.Substring(hash + 1), out n) && n >= 1) wantSlot = n - 1;
                        elevatorSection = elevatorSection.Substring(0, hash);
                    }
                }

                // 没指定梯 → 用**当前存放位关联的那台**（编辑器里给存放位勾的 AssociatedElevators）
                if (string.IsNullOrEmpty(elevatorSection))
                {
                    if (DeckOpsRegistry.TryGet(e.Deck, out var prof) && prof != null
                        && !string.IsNullOrEmpty(e.CurrentSection)
                        && prof.SpotElevators.TryGetValue(e.CurrentSection, out var assoc) && assoc.Count > 0)
                    {
                        elevatorSection = assoc[0];
                        FlightDeckOpsDebug.Diag("FlightDeckOps: " + e.DisplayName + " 用 " + e.CurrentSection
                            + " 关联的升降机 " + elevatorSection);
                    }
                    else
                    {
                        var first = e.Deck._elevators != null ? e.Deck._elevators.FirstOrDefault() : null;
                        if (first == null) return false;
                        elevatorSection = first._sectionName;
                    }
                }
                var el = e.Deck._elevators != null
                    ? e.Deck._elevators.FirstOrDefault(x => x._sectionName == elevatorSection) : null;
                if (el == null)
                {
                    FlightDeckOpsDebug.Warn("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejNoElevator",
                        "${Name} 指令被拒绝：未找到可用升降机", "${Name}: rejected — elevator not found", "Name", e.DisplayName));
                    return false;
                }

                // ★ **与它互斥的点位被占用**时，升降机不能用（用户 2026-10-12："反之同理"）——
                //   两端对称：升降机被占 → 互斥点位不能用（见 `DeckOpsZones.BlockedByBusyElevator`）；
                //   互斥点位被占 → 升降机也不能用（这里）。空位时的停/行都算"占用"。
                // ★ 面板「开关升降机」：关掉的升降机不接收新派入（用户 2026-10-19）。
                if (!DeckOpsPointToggle.IsEnabled(e.Deck, el._sectionName))
                {
                    FlightDeckOpsDebug.Warn("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejElOff",
                        "${Name} 指令被拒绝：升降机 ${El} 已在面板中关闭",
                        "${Name}: rejected — elevator ${El} is switched off in the panel",
                        "Name", e.DisplayName, "El", el._sectionName));
                    return false;
                }
                var blkP = DeckOpsZones.BlockedBy(e.Deck, el._sectionName, e);
                if (blkP != null)
                {
                    string bs = !string.IsNullOrEmpty(blkP.CurrentSection) ? blkP.CurrentSection : blkP.TargetSection;
                    FlightDeckOpsDebug.Warn("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejElConflict",
                        "${Name} 指令被拒绝：升降机 ${El} 与 ${Other} 冲突，其上停有 ${Who}",
                        "${Name}: rejected — elevator ${El} conflicts with the mutually exclusive point ${Other} (occupied by ${Who})",
                        "Name", e.DisplayName, "El", el._sectionName, "Other", bs, "Who", blkP.DisplayName));
                    return false;
                }
                // ★ 原版互斥（舰 ini 的 BlocksLaunchPoints / BlocksRecoveryPoints / BlocksElevators）：
                //   与它互斥的点位上正有飞机在用 → 升降机也不能用（与起飞位/降落点同一口径）。
                string blkElV = DeckOpsZones.BlockedByVanilla(e.Deck, el._sectionName);
                if (!string.IsNullOrEmpty(blkElV))
                {
                    FlightDeckOpsDebug.Warn("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejElVanilla",
                        "${Name} 指令被拒绝：升降机 ${El} 与使用中的 ${Other} 互斥",
                        "${Name}: rejected — elevator ${El} conflicts with ${Other} which is in use",
                        "Name", e.DisplayName, "El", el._sectionName, "Other", blkElV));
                    return false;
                }

                int si; Vector3 spot;
                if (!DeckOpsElevatorMulti.TryAssign(e.Deck, el, e.Vehicle, out si, out spot, wantSlot))
                {
                    // 拒绝原因尽量说具体：白名单外的机型不能用双点 / 指定位被占 / 没空位
                    string elName = el._sectionName ?? DeckOpsUiText.T("ZnElevator", "升降机", "elevator");
                    string key, cn, en;
                    if (wantSlot >= 1 && !DeckOpsElevatorSlots.AllowsMultiSlot(e.Deck, el, e.Vehicle))
                    {
                        key = "MsgRejSlotType";
                        cn = "${Name} 指令被拒绝：${El} 第 ${N} 位不可停放该机型，请使用第 1 位";
                        en = "${Name}: rejected — ${El} slot ${N} does not accept this type (not in DeckOpsDoubleSlotTypes, or listed in DeckOpsNoDoubleSlotTypes); only slot 1 can be used";
                    }
                    else if (wantSlot >= 0)
                    {
                        key = "MsgRejSlotTaken";
                        cn = "${Name} 指令被拒绝：${El} 第 ${N} 位已被占用";
                        en = "${Name}: rejected — slot ${N} of ${El} is taken";
                    }
                    else
                    {
                        key = "MsgRejNoSlot";
                        cn = "${Name} 指令被拒绝：${El} 无空闲存放位";
                        en = "${Name}: rejected — no free parking slot on ${El}";
                    }
                    FlightDeckOpsDebug.Warn("FlightDeckOps: " + DeckOpsUiText.Fill(key, cn, en,
                        "Name", e.DisplayName, "El", elName, "N", (wantSlot + 1).ToString()));
                    return false;
                }
                // ★ 甲板→升降机这条链：停位用**甲板层**坐标。
                //   `spot`（TryAssign 给的槽位）是**平台在下位**那套坐标（机库层），飞机在甲板上开过去
                //   会从甲板"穿模"下去（用户 2026-10-10 报的）。照原版 `EmbarkElevator.onEnter`：
                //   平台未下放时 `ridePosition.y` 取甲板点的 y（`recoveryPoint._position.y`）——
                //   这里同样把 y 换成甲板层，飞机先开上**上位平台**，随后的"回收"才下放平台、随平台下去。
                Vector3 deckSpot = DeckSpotOnDeck(e.Deck, spot);

                // 已经**停在这台梯上**（第 1 位要换到第 2 位这种）：就地摆到新位子就行，
                // 不用规划路线 —— 否则从"电梯节点"到"电梯节点"会兜一圈（用户 2026-10-11）。
                if (e.Phase == DeckOpsPhase.OnElevator
                    && string.Equals(e.CurrentSection, elevatorSection, StringComparison.OrdinalIgnoreCase))
                {
                    e.ElevatorTargetSection = elevatorSection;
                    e.ElevatorSlot = si;
                    e.ElevatorSlotPos = deckSpot;
                    // ★ **先摘回舰本体再摆位**（用户 2026-10-11："点转移到已被占用的第二点时，
                    //   飞机会向后（升降机朝向的后面）瞬移"）：这架现在**挂在升降机平台上**，
                    //   而 `SeatOnSlot` 写的是**舰体本地**坐标 —— 直接写进平台坐标系就等于
                    //   把"舰体本地的目标点"当成"平台本地"，落地位置会整体偏一个平台原点
                    //   （偏的方向正好是升降机轴向，看着就是"往后跳一下"）。
                    //   和机库滑行段（`StartDisembark`）同一套：先 `Detach` 再摆，摆完 `Attach` 回去。
                    DeckOpsElevatorOps.Detach(e.Vehicle, e.Deck);
                    DeckOpsElevatorOps.SeatOnSlot(e.Vehicle, el, deckSpot, e.VehicleType);
                    DeckOpsElevatorOps.Attach(e.Vehicle, el);
                    try
                    {
                        var ac0 = e.Vehicle as Aircraft;
                        if (ac0 != null) DeckOpsMove.ResyncCommand(ac0.Motioncontroller, e.Vehicle.transform);
                    }
                    catch { /* 忽略 */ }
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 已在 " + elevatorSection
                        + " 上 → 就地换到第 " + (si + 1) + " 位");
                    return true;
                }

                e.ElevatorTargetSection = elevatorSection;
                e.ElevatorSlot = si;
                e.ElevatorSlotPos = deckSpot;
                e.SeatedOnElevator = false;      // 还在往存放位开 → 位子先占着，别被当成"已离开"

                var from = DeckOpsMove.CurrentPoint(e);
                if (from == null)
                { FlightDeckOpsDebug.Warn("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejNoCurPoint",
                    "${Name} 指令被拒绝：未找到当前位置", "${Name}: rejected — current point not found", "Name", e.DisplayName)); return false; }

                // 出发侧：停位配了推出点时，路由从推出点那个节点算（停位点常常没有出边）
                var fromDock = DeckOpsDock.Read(e.Deck, e.CurrentSection);
                var routeFrom = from;
                if (fromDock.Has)
                {
                    var anchor = DeckOpsMove.NodeAtPushOut(e.Deck, fromDock.PushOut);
                    if (anchor != null && !ReferenceEquals(anchor, from)) routeFrom = anchor;
                }

                var route = DeckOpsMove.BuildRoute(e.Deck, routeFrom, el);      // 走到升降机（原版滑行图的节点）
                if (route.Count == 0)
                { FlightDeckOpsDebug.Warn("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejNoRouteEl",
                    "${Name} 指令被拒绝：无可用滑行路线",
                    "${Name}: rejected — no taxi route (check TaxiPath connections)", "Name", e.DisplayName)); return false; }
                // ★ **降落区净空**（用户 2026-10-11）：有飞机正在降落时，别把路线开进那块降落区
                {
                    var lz = DeckOpsClearZone.RouteEnters(e.Deck, e, route);
                    if (lz != null)
                    { FlightDeckOpsDebug.Warn("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejHeading",
                        "${Name} 指令被拒绝：${Sec}${Why}", "${Name}: rejected — ${Sec}${Why}",
                        "Name", e.DisplayName, "Sec", elevatorSection, "Why", DeckOpsClearZone.Reason(lz))); return false; }
                }
                if (!ReferenceEquals(routeFrom, from) && (fromDock.PushOut - from._position).magnitude > 0.01f
                    && (route[0] - fromDock.PushOut).magnitude > 0.01f)
                {
                    route.Insert(0, fromDock.PushOut);
                }

                /* 到达侧：**升降机段写了推出点就走"到推出点 → 原地掉头 → 倒车进位"**
                 * （用户 2026-10-10："在甲板上转移到升降机的动画，也应该是倒车，为双点升降机写一个推出位，
                 *   与存放位相同的机制"）—— 与 AssignZone / AssignToSection 里那套完全同款。 */
                // ★ 优先用**这个存放位自己的推出位**（`DeckOpsPushOutN`，与 `DeckOpsSlotN` 一一对应）——
                //   双点梯的两位各有各的推出位（用户 2026-10-10）；没写才回退整梯的 `DeckOpsPushOutPosition`。
                Vector3 slotPush; float slotRot;
                bool hasSlotPush = DeckOpsDock.TryReadSlotPushOut(e.Deck, elevatorSection, si, deckSpot, out slotPush, out slotRot, e.Vehicle);
                var toDock = DeckOpsDock.Read(e.Deck, elevatorSection);
                e.DockActive = false; e.Docking = false; e.Turning = false; e.DockRotation = 0f;
                if ((hasSlotPush || toDock.Has) && route.Count > 0)
                {
                    e.DockSpot = deckSpot;                    // 停位 = 甲板层槽位
                    e.DockRotation = hasSlotPush ? slotRot : toDock.Rotation;
                    e.DockPushOut = hasSlotPush ? slotPush : toDock.PushOut;
                    e.DockActive = true;
                    route[route.Count - 1] = e.DockPushOut;
                    DeckOpsMove.TrimDuplicateTail(route);
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 目标 " + elevatorSection
                        + " 第 " + (si + 1) + " 位配了推出位（" + (hasSlotPush ? "DeckOpsPushOut" + (si + 1) : "整梯 DeckOpsPushOutPosition")
                        + "）→ 先开到推出位、掉头，再倒车进升降机（航向 " + e.DockRotation.ToString("0") + "°）");
                }
                else
                {
                    route.Add(deckSpot);                      // 没有推出位：直接开上平台（甲板层）
                }

                // ★ **不下放平台**：甲板→升降机这条链平台要保持**上位（甲板面）**，飞机直接开上去。
                //   `BeginEmbark`（下放平台 + 开舱门）是**出库链**的语义（飞机在机库层，得先下放平台）；
                //   在甲板这头调它，平台先降下去，飞机就成了"从甲板穿模到下面"。
                //   平台下放由**回收指令**（`RecallToHangar`）在飞机就位后触发，飞机已 `Attach` 到平台 → 随动下去。

                ReleaseLandingHold(e);      // 停在回收点待命时被派走 → 把回收点还给原版
                e.Route.Clear(); e.Route.AddRange(route);
                e.RouteIndex = 0;
                e.TargetZone = DeckOpsRole.Elevator;
                e.TargetSection = elevatorSection;
                e.Phase = DeckOpsPhase.MovingToZone;
                e.CurrentZone = DeckOpsRole.None;
                e.CurrentSection = "";
                e.HoldingNow = false;
                FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 开往 " + elevatorSection
                    + " 第 " + (si + 1) + " 位（回收前就位）");
                return true;
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejOpEx", "${Op} 执行异常：", "${Op} failed:", "Op", "SendToElevator") + ex);
                return false;
            }
        }

        /// <summary>
        /// 把"平台在下位"那套槽位坐标（机库层）**提到甲板层** —— 只换 y，x/z 不动（平台是垂直升降）。
        /// 甲板层 y 取自本舰的**降落点**（照原版 `EmbarkElevator.onEnter`：平台未下放时
        /// `ridePosition.y = _recoveryPoint._position.y`），没有降落点退回起飞位、再退回原值。
        /// </summary>
        public static Vector3 DeckSpotOnDeck(FlightDeck deck, Vector3 spot)
        {
            try
            {
                float y = float.NaN;
                if (deck != null && deck._recoveryPoints != null)
                    for (int i = 0; i < deck._recoveryPoints.Count; i++)
                        if (deck._recoveryPoints[i] != null) { y = deck._recoveryPoints[i]._position.y; break; }
                if (float.IsNaN(y) && deck != null && deck._launchPoints != null)
                    for (int i = 0; i < deck._launchPoints.Count; i++)
                        if (deck._launchPoints[i] != null) { y = deck._launchPoints[i]._position.y; break; }
                if (!float.IsNaN(y)) return new Vector3(spot.x, y, spot.z);
            }
            catch { /* 忽略 */ }
            return spot;
        }

        /// <summary>回收倒计时；到点销毁实体并把机号还给机库。</summary>
        public static void TickRecall(DeckOpsAircraft e, float dt)
        {
            if (e == null || e.Phase != DeckOpsPhase.Recalling) return;
            try
            {
                e.RecallTimer -= dt;

                var deck0 = e.Deck;
                var veh0 = e.Vehicle;
                if (veh0 == null) return;

                /* ★ 两段式（用户 2026-10-11："升降机下降动画完成后，应该依次将飞机滑回出生位再消失，参考原版"）：
                 *   ① 排队等平台下降到位（`RecallTimer` 递减到 0）；
                 *   ② 照原版 `DisembarkElevator`：摘回母舰 + 切甲板滑行物理 + 目标 = `Elevator._despawnPosition`
                 *      （没写 DespawnPosition 就等于 SpawnPosition，即"出生位"），**滑到了才销毁**；
                 *      这一段用同一个 `RecallTimer` 当兜底超时（滑不动也不会永远留着）。 */
                if (!e.DeSpawnStarted)
                {
                    if (e.RecallTimer > 0f) return;
                    var el0 = FindElevator(e);
                    // ★ **严格依次**（用户 2026-10-11："应该先进入一架，并且到位就消失，然后第二架再滑行"）：
                    //   本梯上只要还有别的飞机正在滑回出生位，就先等它**滑到位消失**，别一起下去 ——
                    //   同时滑会在机库里互相挡/撞，两架都卡死（日志实证：两架只错开 3 秒就双双开滑）。
                    if (el0 != null && AnyOtherDisembarking(e, el0)) return;
                    if (el0 != null && StartDisembark(e, el0))
                    {
                        e.DeSpawnStarted = true;
                        e.RecallTimer = DisembarkTimeout;
                        FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 平台已到位 → 滑回出生位 "
                            + "(x,z)=(" + el0._despawnPosition.x.ToString("0.###") + "," + el0._despawnPosition.z.ToString("0.###") + ")");
                        return;
                    }
                    // 拿不到梯（异常路径）→ 直接往下走销毁
                }
                else
                {
                    var el1 = FindElevator(e);
                    // 到位判据：**只看水平距离**（x/z，~1.5 m）。垂直方向不能算 —— 飞机滑行时机体与出生位
                    // 的 y 本来就有半个机身的高度差（日志里 0.138 vs 0.104），带着 y 比就永远判不到，
                    // 飞机到了点还会一路卡到兜底超时（用户 2026-10-11："回收至机库滑行仍然无法一次到点"）。
                    if (el1 != null && e.RecallTimer > 0f)
                    {
                        Vector3 dp = veh0.transform.localPosition - el1._despawnPosition;
                        float dh = Mathf.Sqrt(dp.x * dp.x + dp.z * dp.z);
                        if (dh > 0.022f) return;                // 还没滑到出生位（水平）
                    }
                }

                var deck = e.Deck;
                var veh = e.Vehicle;

                // 诊断（用户 2026-10-11："单架直接炸了"）：销毁前把位置/速度/平台状态记一行
                try
                {
                    var acD = veh as Aircraft;
                    var mcD = acD != null ? acD.Motioncontroller : null;
                    var elD = FindElevator(e);
                    FlightDeckOpsDebug.Diag("FlightDeckOps: [回收销毁] " + e.DisplayName
                        + " localPos=" + (veh != null ? veh.transform.localPosition.ToString("0.###") : "-")
                        + " 速度=" + (mcD != null ? Mathf.Abs(mcD.Velocity).ToString("0.#") : "-")
                        + " 平台下位=" + (elD != null ? elD._isLowered.ToString() : "-")
                        + " 有控制=" + (veh != null ? veh._hasControl.ToString() : "-"));
                }
                catch { /* 忽略 */ }

                // ★ **先退机上"没打出去"的弹药**（用户 2026-10-11 问："原版会回收没有打出的弹药吗"——
                //   会，原版在 `DeSpawn.onEnter` 里按机上剩余的按弹种计件数退）。mod 这里**自己**
                //   `destroyObject` 收尾，没走原版那条状态链，必须自己补这一步，否则整备扣的点数回不来。
                try { DeckOpsRearm.RefundUnfiredAmmo(veh, deck); } catch (Exception ex) { FlightDeckOpsDebug.Diag("  RefundUnfiredAmmo: " + ex.Message); }

                // 还机号回机库（**必须保证"回收几架就还几架"**，见 ReturnToHangar 的说明）
                try { ReturnToHangar(deck, veh); } catch (Exception ex) { FlightDeckOpsDebug.Diag("  ReturnToHangar: " + ex.Message); }

                // 销毁实体
                try { veh?.destroyObject(false, false, TacView.TCEvent.LeftArea); } catch (Exception ex) { FlightDeckOpsDebug.Diag("  destroyObject: " + ex.Message); }

                DeckOpsElevatorMulti.Release(veh);      // 释放升降机上的存放点
                FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 已回收至机库");

                // 这台梯上的飞机都进机库了 → mod 收尾：关舱门 + 升起平台（恢复待命）
                try
                {
                    var el = DeckOpsElevatorOps.Find(deck, e.CurrentSection);
                    if (el != null && DeckOpsElevatorMulti.OccupantsOf(deck, el).Count == 0)
                        DeckOpsElevatorOps.EndEmbark(el);
                }
                catch (Exception elx) { FlightDeckOpsDebug.Diag("FlightDeckOps: 回收收尾异常: " + elx.Message); }

                FlightDeckOpsRuntime.Forget(veh);
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: TickRecall 异常: " + ex);
            }
        }

        /// <summary>回收"滑回出生位"那一段的兜底超时（秒）—— 滑不动也不会永远留在机库里。</summary>
        private const float DisembarkTimeout = 30f;

        /// <summary>
        /// **把一架回收的飞机还回机库账目，并且保证"回收几架就还几架"**（用户 2026-10-17：
        /// "升降机在回收两架飞机时，返回机库的数量会少一架"）。
        ///
        /// 为什么不能只 `AddVehicle(...)`：原版这个入口在两种情况下会**静默返回 false**
        /// （它的 `logErrors` 还是默认 true 时也只会在原版日志里打一行）：
        ///   ① `AircraftCurrentlyOnBoard >= MaxAircraftOnBoard`（容量满）；
        ///   ② `_vehiclesOnBoard` 里找不到该机型 / 中队名对不上。
        /// 而 mod 的回收是**先销毁实体、再记账**——一旦返回 false，飞机就凭空消失了。
        ///
        /// 这里的口径：
        ///   · 先照原版入口 `AddVehicle(ini, squadron, 1)`；
        ///   · 成功 → 完事（原版顺带把 `AircraftCurrentlyOnBoard` 加回去）；
        ///   · 失败 → 把原因（容量满 / 机型不在编制 / 中队名不匹配）**打在日志里**，
        ///     然后按"机型 + 中队"把 `Numbers` 直接补回去（找不到中队就补到该机型第一个中队），
        ///     容量没满时也把 `AircraftCurrentlyOnBoard` 补一格 —— **账绝不能因为原版拒收就丢**。
        /// </summary>
        private static bool ReturnToHangar(FlightDeck deck, ObjectBase veh)
        {
            if (deck == null || veh == null || veh._obp == null) return false;
            string ini = veh._obp._objectIniName ?? "";
            string squadronName = veh._obp._objectVariantReference ?? "";

            int before = -1, after = -1;
            try { before = deck.TotalVehiclesOnBoard(); } catch { /* 忽略 */ }

            bool ok = false;
            try { ok = deck.AddVehicle(ini, squadronName, 1, false, false); }
            catch (Exception ex) { FlightDeckOpsDebug.Diag("FlightDeckOps: AddVehicle 异常（" + ini + " / " + squadronName + "）: " + ex.Message); }

            if (!ok)
            {
                // 诊断：到底是哪一条没过
                string why = "未知";
                try
                {
                    var list = deck._vehiclesOnBoard;
                    int vi = list != null ? list.FindIndex(x => x != null && x._fileName == ini) : -1;
                    if (vi < 0) why = "机型不在本舰编制";
                    else if (deck.AircraftCurrentlyOnBoard >= deck.MaxAircraftOnBoard)
                        why = "容量已满 " + deck.AircraftCurrentlyOnBoard + "/" + deck.MaxAircraftOnBoard;
                    else why = "中队名不匹配（" + squadronName + "）";
                }
                catch { /* 忽略 */ }

                // 兜底：实体已经销毁，库存必须补回来
                bool restored = false;
                try
                {
                    var list = deck._vehiclesOnBoard;
                    var vt = list != null ? list.FirstOrDefault(x => x != null && x._fileName == ini) : null;
                    if (vt != null)
                    {
                        Squadron sq = null;
                        if (vt.Squadrons != null)
                        {
                            sq = vt.Squadrons.FirstOrDefault(x => x != null
                                && string.Equals(x._name, squadronName, StringComparison.OrdinalIgnoreCase));
                            if (sq == null && vt.Squadrons.Count > 0) sq = vt.Squadrons[0];   // 名字对不上 → 记到第一个中队
                        }
                        if (sq != null) sq.Numbers++;
                        vt.Numbers++;
                        restored = true;
                        // 容量没满就顺带补一格（满了就不硬顶，但库存数已经补上）
                        try
                        {
                            if (deck.MaxAircraftOnBoard > 0 && deck.AircraftCurrentlyOnBoard < deck.MaxAircraftOnBoard)
                                deck.AircraftCurrentlyOnBoard = deck.AircraftCurrentlyOnBoard + 1;
                        }
                        catch { /* 忽略 */ }
                    }
                }
                catch (Exception ex) { FlightDeckOpsDebug.Diag("FlightDeckOps: 回收补账异常: " + ex.Message); }

                FlightDeckOpsDebug.Warn("FlightDeckOps: 回收还机库被原版拒绝（" + why + "，机型 " + ini
                    + " / 中队 " + squadronName + "）" + (restored ? "→ 已直接补回机库数量" : "→ 补账失败（机型不在编制）"));
            }

            try { after = deck.TotalVehiclesOnBoard(); } catch { /* 忽略 */ }
            FlightDeckOpsDebug.Diag("FlightDeckOps: [回收记账] " + (veh != null ? veh.getUIDAndName() : "?")
                + " 机型=" + ini + " 中队=" + squadronName
                + " AddVehicle=" + (ok ? "成功" : "失败")
                + " 机库存量 " + before + " → " + after);
            return ok || after > before;
        }

        /// <summary>本梯上还有别的飞机**正在滑回出生位**吗（用来把回收排成"一架滑完消失再来下一架"）。</summary>
        private static bool AnyOtherDisembarking(DeckOpsAircraft self, Elevator el)
        {
            try
            {
                var list = FlightDeckOpsRuntime.Snapshot();
                for (int i = 0; i < list.Count; i++)
                {
                    var o = list[i];
                    if (o == null || ReferenceEquals(o, self)) continue;
                    if (o.Phase != DeckOpsPhase.Recalling || !o.DeSpawnStarted) continue;
                    if (!string.Equals(o.CurrentSection, el._sectionName, StringComparison.OrdinalIgnoreCase)) continue;
                    return true;
                }
            }
            catch { /* 忽略 */ }
            return false;
        }

        /// <summary>
        /// 照原版 `DisembarkElevator.onEnter`：把飞机从平台上**摘回母舰**、切甲板滑行物理，
        /// 目标 = `Elevator._despawnPosition`（ini 没写 `DespawnPosition` 时它等于 `SpawnPosition`，即出生位）。
        /// </summary>
        private static bool StartDisembark(DeckOpsAircraft e, Elevator el)
        {
            try
            {
                var veh = e.Vehicle;
                var deck = e.Deck;
                if (veh == null || el == null || deck == null) return false;

                DeckOpsElevatorOps.Detach(veh, deck);          // 摘回舰本体（否则位移是在平台坐标系里算的）
                // ★ **滑进机库期间关掉碰撞**（用户 2026-10-11："回收滑行到门的位置会碰撞自毁，尝试回收滑行时不计入碰撞"）：
                //   机库里空间很窄，飞机贴着舱门/船体结构走，物理层一碰到就被游戏判成坠毁。
                //   原版进近时也这么干（`Approach.onEnter` → `DisableColliders`），这里照抄；反正马上就要销毁，不用恢复。
                try { veh.DisableColliders(); } catch { /* 忽略 */ }
                bool backwards = DespawnBehind(veh, el, deck);
                MotionController mc = null;
                var ac = veh as Aircraft;
                if (ac != null) mc = ac.SetTaxiPhysicsModel(deck, backwards, true);
                else if (veh is Helicopter h) mc = h.SetTaxiPhysicsModel(deck, backwards, true);
                // ★ **机库滑行段：避碰关掉**（用户 2026-10-11："在机库操作应该不启用避碰"）——
                //   这里飞机正贴着舱门/船体结构滑回出生位（上面刚 `DisableColliders`），
                //   再让避碰把速度压 0 就彻底走不动了。甲板段才需要避碰（见 `DeckOpsMove.ApplyTrafficSeparation`）。
                DeckOpsDock.SetTrafficSeparation(mc, false);
                if (mc == null) return false;

                // 高度检查：飞机应该已经**跟着平台降到机库层**了。差得远说明它没随平台下去
                // （挂平台失败 / 平台没降），那它滑向出生位时就会**穿过甲板**（用户看到"撞地面"）。
                try
                {
                    float dy = Mathf.Abs(veh.transform.localPosition.y - el._despawnPosition.y);
                    if (dy > 0.02f)
                        FlightDeckOpsDebug.Warn("FlightDeckOps: " + e.DisplayName + " 滑回出生位前高度不对：当前 y="
                            + veh.transform.localPosition.y.ToString("0.###") + " 目标 y="
                            + el._despawnPosition.y.ToString("0.###") + "（平台可能没把它带下去）");
                }
                catch { /* 忽略 */ }

                DeckOpsMove.ReleaseHold(mc);                   // 解开 Hold（那架飞机还钉在 holdPosition 上）
                DeckOpsDock.SetBackTaxi(mc, backwards);
                mc.CommandPosition = el._despawnPosition;
                // ⚠ 速度**要按方向取符号**：`SetBackTaxi(true)` 时物理层是按 -forward 走的，
                //   目标速度还给正的就会"反着冲"出去撞船（用户 2026-10-11："直接撞上了船体，是撞到地面的特效"）。
                float spd = DeckOpsDock.KtsToMs(deck._slowTaxiVelocity);
                mc.CommandVelocity = backwards ? -spd : spd;
                FlightDeckOpsDebug.Diag("FlightDeckOps: " + e.DisplayName + " 滑回出生位：backwards=" + backwards
                    + " 速度=" + mc.CommandVelocity.ToString("0.##") + " 目标=" + el._despawnPosition.ToString("0.###"));
                return true;
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: StartDisembark 异常: " + ex.Message);
                return false;
            }
        }

        /// <summary>原版 `DisembarkElevator.DespawnBehind`：出生位在机尾方向就倒着走。</summary>
        private static bool DespawnBehind(ObjectBase veh, Elevator el, FlightDeck deck)
        {
            try
            {
                Vector3 p = deck._baseObject.transform.TransformPoint(el._spawnPosition);
                return Vector3.Dot((p - veh.transform.position).normalized, veh.transform.forward) < 0f;
            }
            catch { return false; }
        }

        private static Elevator FindElevator(DeckOpsAircraft e)
        {
            try
            {
                var deck = e.Deck;
                if (deck == null || deck._elevators == null) return null;
                for (int i = 0; i < deck._elevators.Count; i++)
                {
                    var el = deck._elevators[i];
                    if (el != null && string.Equals(el._sectionName, e.CurrentSection, StringComparison.OrdinalIgnoreCase))
                        return el;
                }
                return deck._elevators.Count > 0 ? deck._elevators[0] : null;
            }
            catch { return null; }
        }
    }
}
