using System;
using SeaPower;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// **让 AI（敌方/友方）航母也能走 mod 的甲板流程**（用户 2026-10-13）。
    ///
    /// 原版链路（逆向结论，都在 `Seapower/` 下）：
    ///   · AI 的派机决策集中在 `AI.HandleCarrierFunctions`（`AI.cs:839`，每 10 s 一次），
    ///     它往下调 `ObjectBase.FlightDeckLaunchUnit / FlightDeckLaunchCAP / FlightDeckLaunchInterceptor`
    ///     （`ObjectBase.cs:11475/11525/11717`）、`AirStrikeStates.Launch.LaunchAircraft`（`Launch.cs:30`）、
    ///     `PatrolZone.CreateBestCAPReserveTask`（`PatrolZone.cs:1318`）……
    ///     **它们最终全部落到同一个出库下单入口 `FlightDeck.createLaunchTask`（`FlightDeck.cs:2211`）** ——
    ///     和玩家 UI 走的是同一条，没有第二条 AI 专用实现。
    ///   · AI 飞机返航走 `Order.setOrder(ReturnToBase)` → `createReturnTask` → `ReturnTask` →
    ///     `HoldingPattern`（母舰放行）→ `Circuit` → `createRecoveryTask` → `RecoveryTask` → `DeSpawn`。
    ///     **这条链上没有任何"玩家/非玩家"分支**，所以 mod 只要接管 `createReturnTask` 那几个入口就行。
    ///   · 原版 AI **没有"停在甲板上加油挂弹"**的概念：着舰 → `DeSpawn`（退弹药、销毁对象、建 `CoolDownTask`）
    ///     → 冷却完 `AddVehicle` 回库存。所以 AI 的飞机**必须回到机库**，它的库存才会转起来。
    ///
    /// 本文件做两件事：
    ///   ① 把 AI 下的出库单**接进 mod 调度器**（原来那条会被 mod 直接截断）；
    ///   ② 把 AI 着舰后的飞机**自动走"前往升降机 → 回收至机库"**（＝补上原版 DeSpawn 那一圈）。
    /// </summary>
    internal static class DeckOpsAi
    {
        /// <summary>cfg 开关是否允许 AI 船走 mod 流程。</summary>
        public static bool Allowed()
        {
            try
            {
                var cfg = FlightDeckOpsConfig.Loaded;
                return cfg != null && cfg.AiCarriers;
            }
            catch { return false; }
        }

        /// <summary>这条船是不是"非玩家"的（AI 用）。`TfType.None` 不算。</summary>
        public static bool IsAiVessel(ObjectBase obj)
        {
            try
            {
                if (obj == null || obj._taskforce == null) return false;
                var side = obj._taskforce.Side;
                return side != Taskforce.TfType.Player && side != Taskforce.TfType.None;
            }
            catch { return false; }
        }

        /// <summary>
        /// 门禁用：这艘船该不该归 mod 管。玩家船照旧；**AI 船要 cfg 允许**。
        /// （逐舰仍然是"ini 里有 `[General] FlightDeckOps=` 词条"才进得来。）
        /// </summary>
        public static bool IsSupportedVessel(ObjectBase obj)
        {
            try
            {
                if (obj == null || obj._taskforce == null) return false;
                var side = obj._taskforce.Side;
                if (side == Taskforce.TfType.Player) return true;
                if (side == Taskforce.TfType.None) return false;
                return Allowed();
            }
            catch { return false; }
        }

        /// <summary>这条甲板是不是"归 mod 管的 AI 甲板"。</summary>
        public static bool IsAiDeck(FlightDeck deck)
        {
            try
            {
                return deck != null && deck._baseObject != null
                       && Allowed() && IsAiVessel(deck._baseObject)
                       && DeckOpsRegistry.IsEnabled(deck);
            }
            catch { return false; }
        }

        /// <summary>
        /// **AI 下的出库单接进 mod 调度器**（在 `DeckOpsLaunch_CooldownPatch` 的第 ③ 条里调）。
        ///
        /// 与面板下单的唯一区别：**带挂载**。AI 的飞机是去执行任务的（打击/CAP/拦截），
        /// 必须保留它自己选的挂载；而面板"甲板图顶栏出库"那条是**强制空机**。
        /// 其余（机型/中队/呼号/架数/`LaunchTaskParameters` 里的任务类型与巡逻区）都原样交给调度器，
        /// 生成时仍然走原版 `launchVehicle`，所以 AI 的任务指派不受影响。
        /// </summary>
        public static void RouteOrder(FlightDeck deck, PendingLaunchTask task)
        {
            try
            {
                if (deck == null || task == null) return;
                DeckOpsLaunchScheduler.NextOrderKeepLoadout = true;
                DeckOpsLaunchScheduler.Enqueue(deck, task, pinVanillaTask: true);
                FlightDeckOpsDebug.Info("FlightDeckOps: [AI] 出库单已接入本系统调度（"
                    + (deck._baseObject != null ? deck._baseObject.getUIDAndName() : "?")
                    + "，" + task.LaunchCount + " 架，带任务挂载）");
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: AI 出库单接入失败: " + e.Message);
            }
        }

        /// <summary>
        /// 每帧（由 `FlightDeckOpsDriver.Update` 调）：把 AI 船**着舰后停在甲板上的飞机**
        /// 自动转去升降机、到位后回收进机库 —— 补上原版 AI 的 `Despawn → CoolDown → AddVehicle` 那一圈，
        /// 否则 AI 的飞机永远停在甲板上、母舰库存再也拿不回来。
        /// </summary>
        public static void Tick(float dt)
        {
            try
            {
                if (!Allowed()) return;
                var list = FlightDeckOpsRuntime.Snapshot();
                for (int i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    if (e == null || e.Vehicle == null) continue;
                    if (!IsAiDeck(e.Deck)) continue;

                    float delay = Delay();

                    // ★ **已经着舰、正在回收链上**的：不管它现在是"刚落舰待命"还是"已经被派到某个位子上
                    //   停着"（比如旧版本被《自动清空着舰区》丢进存放位），**都要把它送去升降机**
                    //   （用户 2026-10-14："飞机降落后，无法前往对应升降机"——只认 PostLanding 的话，
                    //    一旦它离开那个相位，回收链就断了，飞机会永远停在甲板上）。
                    // ⚠ 判据**不看 `AiRecycling`**（它是这里才置的，旧档/旧版本的飞机可能是 false）——
                    //   直接看"停在甲板某个位子上没动"：AI 船上**没有任何流程会把要放飞的飞机派去停放位**
                    //   （出库那条是 机库→升降机→起飞位），所以"停着"的必然是**着舰回来的**。
                    bool parkedOnAiDeck = e.Phase == DeckOpsPhase.PostLanding
                                       || e.Phase == DeckOpsPhase.AtParking
                                       || e.Phase == DeckOpsPhase.AtFueling
                                       || e.Phase == DeckOpsPhase.AtRearming;

                    if (parkedOnAiDeck)
                    {
                        // AI 不吃玩家那种"降落后 120 s 不可操作"的锁定
                        e.LockdownRemaining = 0f;
                        e.AiRecycling = true;              // 这架是"收回来"的
                        e.AiHangarTimer += dt;
                        if (e.AiHangarTimer < delay) continue;
                        e.AiHangarTimer = 0f;
                        if (!DeckOpsZones.GoToElevator(e))
                        {
                            // 没有"还有空位"的升降机（口径见 `DeckOpsZones.FindFreeElevator`：按**本机型**
                            // 能占的空位算、且没被别人预定/正开过去）⇒ **把已经满的那些梯上的回收机
                            // 收进机库腾位**（用户 2026-10-14："升降机满就回收进机库"）。
                            if (!ClearRecycleElevator(e.Deck))
                            {
                                // 实在腾不出（满梯上停的是要放飞的、不是回收的）→ 等一下再试
                                FlightDeckOpsDebug.Diag("FlightDeckOps: [AI] " + e.DisplayName
                                    + " 着舰后暂时去不了升降机，稍后重试");
                            }
                        }
                    }
                    else if (e.Phase == DeckOpsPhase.OnElevator && e.SeatedOnElevator)
                    {
                        e.AiHangarTimer += dt;
                        if (e.AiRecycling)
                        {
                            // 着舰收回来的：到位再停够 → 回收进机库（＝原版 DeSpawn 那一圈）
                            if (e.AiHangarTimer < delay) continue;
                            e.AiHangarTimer = 0f;
                            DeckOpsLanding.RecallToHangar(e);
                        }
                        else
                        {
                            // ★ **出库上来的：没人会点"前往起飞位"** —— AI 的飞机必须在甲板上
                            //   自动被派往起飞位，否则它会永远停在升降机上
                            //   （玩家那条路是靠面板/右键菜单点 `DeckOpsZones.AssignLaunch`）。
                            if (e.AiHangarTimer < LaunchDelay) continue;
                            e.AiHangarTimer = 0f;
                            if (DeckOpsZones.AssignLaunch(e))
                                FlightDeckOpsDebug.Info("FlightDeckOps: [AI] " + e.DisplayName + " 已派往起飞位");
                            // 失败（没空闲起飞位 / 没路线）→ 过 LaunchDelay 秒再试
                        }
                    }
                    else if (e.AiRecycling && (e.Phase == DeckOpsPhase.MovingToZone
                                               || e.Phase == DeckOpsPhase.MovingToSlot))
                    {
                        // 正在开去升降机：**走太久就报一行**（用户 2026-10-14："AI 飞机又没有回收到升降机里，
                        // 之前成功" —— 那次日志里那架 10:00 分到位子后就再无任何行，看不出卡在哪）。
                        // 这行会把"目标 / 剩余路点 / 相位"一起打出来，下次一眼定位。
                        e.AiHangarTimer += dt;
                        if (e.AiHangarTimer > 60f)
                        {
                            e.AiHangarTimer = 0f;
                            FlightDeckOpsDebug.Warn("FlightDeckOps: [AI] " + e.DisplayName
                                + " 去升降机已走 60s 还没到位（相位 " + e.Phase + "，目标 "
                                + (string.IsNullOrEmpty(e.TargetSection) ? "?" : e.TargetSection)
                                + "，剩余路点 " + (e.Route != null ? e.Route.Count : 0) + "）");
                        }
                    }
                    else
                    {
                        e.AiHangarTimer = 0f;
                    }
                }
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: [AI] 循环异常: " + ex.Message);
            }
        }

        /// <summary>出库的飞机在升降机上停稳后，隔多久自动派往起飞位（秒）。</summary>
        private const float LaunchDelay = 3f;

        /// <summary>
        /// 升降机满了、外面还有着舰的飞机没处停 ⇒ **把某台梯上"全是回收机"的那些收进机库**，腾出空位。
        ///
        /// 只挑**每一位都是 `AiRecycling`（着舰收回来的）**的梯 —— 绝不碰"装着要放飞的飞机"的梯，
        /// 否则会把待起飞的架次白白收回机库。
        /// （回收本身是**升降机级**的：`RecallToHangar` 会把该梯所有存放位的飞机一起随平台送下去。）
        /// </summary>
        private static bool ClearRecycleElevator(FlightDeck deck)
        {
            try
            {
                if (deck == null || deck._elevators == null) return false;
                for (int i = 0; i < deck._elevators.Count; i++)
                {
                    var el = deck._elevators[i];
                    if (el == null) continue;
                    var occ = DeckOpsElevatorMulti.OccupantsOf(deck, el);
                    if (occ == null || occ.Count == 0) continue;

                    bool allRecycle = true;
                    DeckOpsAircraft first = null;
                    for (int k = 0; k < occ.Count; k++)
                    {
                        var v = occ[k].Value;
                        DeckOpsAircraft e2;
                        if (v == null || !FlightDeckOpsRuntime.TryGet(v, out e2) || e2 == null || !e2.AiRecycling)
                        { allRecycle = false; break; }
                        if (first == null) first = e2;
                    }
                    if (!allRecycle || first == null) continue;
                    if (first.Phase != DeckOpsPhase.OnElevator) continue;   // 人还没坐上去，别再下一道令

                    FlightDeckOpsDebug.Info("FlightDeckOps: [AI] 升降机满 → 把 " + (el._sectionName ?? "?")
                        + " 上的回收机收进机库腾位");
                    if (DeckOpsLanding.RecallToHangar(first)) return true;
                }
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: [AI] 腾升降机异常: " + ex.Message);
            }
            return false;
        }

        private static float Delay()
        {
            try
            {
                var cfg = FlightDeckOpsConfig.Loaded;
                if (cfg != null) return Math.Max(1f, cfg.AiHangarDelay);
            }
            catch { /* 忽略 */ }
            return 8f;
        }
    }
}
