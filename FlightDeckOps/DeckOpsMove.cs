using System;
using System.Collections.Generic;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// 滑行接管总入口。
    ///
    /// 原版 Taxi.onFixedUpdate 会自己消费 _waypoints 一路滑到目的地（出库链直奔起飞位、
    /// 回收链直奔升降机）。本 mod 在它之前插 Prefix，只要这架飞机归本 mod 管、且不处于
    /// "已交还原版起飞"的阶段，就**拦下原方法**，改由 mod 用同一套运动控制器
    /// （GroundTaxiPhysics，通过 MotionController 基类的公开成员）沿 mod 自己规划的
    /// Route 驱动飞机。
    ///
    /// 这样做的原因：玩家的指派（去加油区/整备区/存放区/起飞位）是运行时才决定的，
    /// 原版那条"下单时就写死的"滑行链无法表达。
    /// </summary>
    /// <summary>
    /// 归 mod 管的飞机、处在原版**降落链**的 `ClearRunway`（清跑道）时，把 `IsFinished` 钉成 false ——
    /// 状态机永远停在这一步，全程由 mod 驱动（`DeckOpsLanding.HandleTaxi` 的 ClearRunway 分支 + 各指派指令）。
    ///
    /// 为什么必须这么做：`Taxi.IsFinished => _waypoints.Count == 0`，而**清空 `_waypoints` 的路径不止一条**
    /// （mod 自己的 `ClearVanillaLaunchState`、原版的 Takeoff 状态等）。一旦为空，原版就把飞机推进
    /// `AlignAtElevator → EmbarkElevator`（升降机）—— 用户 2026-10-10 报的
    /// "点了前往整备位，还是会直接往升降机扯" 就是这条链。这里从判据上彻底堵死。
    /// </summary>
    [HarmonyPatch(typeof(Taxi), "get_IsFinished")]
    internal static class DeckOpsHoldClearRunwayPatch
    {
        /// <summary>诊断用：钉过的飞机（每架只报一次，免得每帧刷屏）。</summary>
        private static readonly System.Collections.Generic.HashSet<ObjectBase> Pinned =
            new System.Collections.Generic.HashSet<ObjectBase>();

        private static void Postfix(Taxi __instance, ref bool __result)
        {
            try
            {
                if (!__result) return;
                if (!(__instance is ClearRunway)) return;
                var task = __instance._flightDeckTask;
                if (task == null || !(task is RecoveryTask)) return;
                if (!DeckOpsRegistry.IsEnabled(task._flightDeck)) return;
                var veh = __instance._airVehicle;
                if (veh == null) return;
                if (!FlightDeckOpsRuntime.TryGet(veh, out var e) || e == null) return;
                __result = false;   // 停住：后续调度全归 mod
                // 诊断（用户 2026-10-11 卡死排查）：这一条**命中过没有**决定原版回收链会不会继续往下推进。
                if (Pinned.Add(veh))
                    FlightDeckOpsDebug.Diag("FlightDeckOps: [ClearRunway] 已把 " + e.DisplayName + " 的 IsFinished 钉成 false（停住，归 mod 调度）");
            }
            catch { /* 忽略 */ }
        }
    }

    [HarmonyPatch(typeof(Taxi), nameof(Taxi.onFixedUpdate))]
    internal static class DeckOpsTaxiPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(Taxi __instance)
        {
            try
            {
                var task = __instance._flightDeckTask;
                if (task == null) return true;

                var deck = task._flightDeck;
                if (!DeckOpsRegistry.IsEnabled(deck)) return true;

                var veh = __instance._airVehicle;
                if (veh == null) return true;
                if (!FlightDeckOpsRuntime.TryGet(veh, out var entry) || entry == null) return true;

                // 存放位满了 → 这架交回原版单架流程（不放行就会被钉死在生成点）
                if (entry.VanillaFallback) return true;

                // 机库→升降机这一段也归 mod 管：用户在 Spawn 那一刻就把它设成
                // `MovingToSlot` 并给了路线（见 DeckOpsSpawnSlotPatch），驱动入口在
                // `DeckOpsEmbarkDrivePatch`（原版 EmbarkElevator.onFixedUpdate 已被拦下）。
                // 这里只兜底：真碰上没分配过的 Hangar，Tick 会原地钉住，不会乱跑。

                // 降落/回收链有单独的接管逻辑（RecoveryTask）
                if (DeckOpsLanding.HandleTaxi(__instance, entry, task)) return false;

                // 出库链之外的任务不插手
                if (!(task is LaunchTask)) return true;

                // 已交还原版起飞流程 → 放行
                if (entry.Phase == DeckOpsPhase.Launching) return true;

                DeckOpsMove.Tick(__instance, entry);
                return false;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: Taxi Prefix 异常（放行本级）: " + e);
                return true;
            }
        }
    }

    /// <summary>
    /// **掐掉原版那条"每帧把子模型机头角往地面角收敛"的回路**（`Taxi.onUpdate`，`Taxi.cs:70-83`）。
    ///
    /// 为什么（用户 2026-10-14："倍速过高时，停机位飞机会因为计算问题在甲板上翻跟斗"）：
    /// 那条回路用 `GameTime.deltaTime` 做一步比例收敛 ——
    ///   `子体.RotateAround(pivot, right, pitchGain × Δ角 × GameTime.deltaTime)`
    /// 而 `GameTime.deltaTime = TC × Time.deltaTime / Time.timeScale`（`GameTime.cs:340`，
    /// `Time.timeScale` 被钳在 10）⇒ 它比 `fixedDeltaTime` **还大 10 倍**；增益默认 0.25，
    /// 一步的收敛系数是 `0.25 × dt`，`dt ≥ 8`（约 480 倍速）就**越界振荡 → 越转越猛** = 翻跟斗。
    /// 原版自己碰不到：它"有飞机在执行空中行动"时把倍速钳在 30。mod 把甲板阶段的钳速抬到 100 了
    /// （见 `DeckOpsAirOpsTuning`），所以这条回路才露出来。
    ///
    /// 做法：mod 管着的、**还在甲板上**的飞机直接跳过这条回路（甲板在舰体系里是平的，姿态由
    /// `Hold`/`LockHeading` 钉住）；**起飞/空中/进场**那几档照旧放行（那时是原版逻辑在用它）。
    /// 顺带把 `_flightDeckWaypointsCount` 那次赋值也跳过了 —— 那是给原版甲板 UI 看的计数，mod 面板不用它。
    /// </summary>
    [HarmonyPatch(typeof(Taxi), nameof(Taxi.onUpdate))]
    internal static class DeckOpsTaxiPitchLoopPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(Taxi __instance)
        {
            try
            {
                var veh = __instance != null ? __instance._airVehicle : null;
                if (veh == null) return true;
                DeckOpsAircraft e;
                if (!FlightDeckOpsRuntime.TryGet(veh, out e) || e == null) return true;
                if (e.Deck == null || !DeckOpsRegistry.IsEnabled(e.Deck)) return true;
                if (e.VanillaFallback) return true;                 // 交回原版单架流程的：别插手
                switch (e.Phase)
                {
                    case DeckOpsPhase.Launching:
                    case DeckOpsPhase.Airborne:
                    case DeckOpsPhase.Approaching:
                        return true;                                // 在飞/已交还原版：照旧
                }
                return false;                                       // 甲板上归 mod：跳过这条会发散的回路
            }
            catch { return true; }
        }
    }

    /// <summary>mod 自管的滑行驱动。</summary>
    internal static class DeckOpsMove
    {
        /// <summary>与 Taxi.finishThreshold 同值（原版私有常量）。</summary>
        private const float FinishThreshold = 0.07440469f;

        /// <summary>本地单位 → 米 的换算系数（原版到处在用）。</summary>
        public const float UnitToMeter = 67.200066f;

        /// <summary>每固定帧驱动一次。返回是否已接管（本 mod 恒 true）。</summary>
        public static void Tick(Taxi taxi, DeckOpsAircraft e)
        {
            // ★ **指派已受理、但平台还没升上甲板** → 只收指令，先不上路（用户 2026-10-13：
            //   "到升降机上停住后就能指派并滑行了，应该能指派，但是要等到升降机上升的甲板上才开始滑行"）。
            //   放在记账**之前**：这段"等电梯"不算一趟滑行 —— `TaxiOrigin`/`Trail` 留到真开动那一刻再记，
            //   否则出发点是**平台坐标系**里的数（那时还挂在平台上），"倒车回出发点"会算出乱七八糟的路线。
            if (IsTaxiPhase(e.Phase) && HeldOnElevator(taxi, e)) return;

            // 离开"起飞位待命"（被派去别处/回收）：把起飞位占位还回去（用户 2026-10-17）
            if (!string.IsNullOrEmpty(e.LaunchReadySection) && e.Phase != DeckOpsPhase.AtLaunchReady)
                DeckOpsZones.ReleaseLaunchReadyHold(e);

            // 「停止 / 倒车回出发点」的账（每帧；跟相位有关）：先记出发点，再看玩家挂的那两个标记。
            UpdateTripBookkeeping(e);
            if (IsTaxiPhase(e.Phase))
            {
                if (e.TaxiReversing) { ReverseStep(taxi, e); return; }   // 倒车回出发点
                if (e.TaxiPaused) { Hold(taxi, e); return; }             // 玩家按了「停止」
            }

            switch (e.Phase)
            {
                case DeckOpsPhase.MovingToZone:
                case DeckOpsPhase.MovingToLaunchHold:     // 去起飞待位点：与普通滑行同套驱动
                    // ★ **降落区净空（行进中也拦）**：有飞机正在降落时，别让别的飞机**开进**那块降落区
                    //   （用户 2026-10-11："我就是在最后进近的时候指派的路径，最后一架和降落的飞机撞一起了"）。
                    //   只在下指令那一刻判不够 —— 指令可能是**净空区武装之前**下的，或者这架本来就在区里
                    //   （那种要放它出来）。这里每帧看一眼"我接下来这一小段会不会进区"，会就先 `Hold` 住，
                    //   降落一结束自动放行（`Advance` 会 `ReleaseHold`）。
                    if (BlockedByLandingZone(taxi, e)) break;
                    // ★ **下一段滑行点被别人占着/预定** → 原地等它空出来（用户 2026-10-14）
                    if (BlockedByTraffic(taxi, e)) break;
                    // 目标是升降机（**甲板→升降机**这条链）：平台必须**在上位（甲板面）**才能开上去 ——
                    // ⚠ 这里**不能**用 `DeckOpsElevatorOps.CanBoard`：那是**出库链**的判据
                    //   （"平台已下位 + 舱门已开，可以从机库开上去"），语义正好相反；
                    //   共用会让飞机在用过一次的梯前被 `Hold` 钉死（用户 2026-10-11："动不了"）。
                    if (e.TargetZone == DeckOpsRole.Elevator)
                    {
                        var elv = DeckOpsElevatorOps.Find(e.Deck, e.ElevatorTargetSection);
                        if (elv != null && elv._isLowered)
                        {
                            // 平台还在下位（多半是上一轮回收刚跑完）→ 先收尾把它升回甲板面，再等
                            DeckOpsElevatorOps.EndEmbark(elv);
                            Hold(taxi, e);
                            break;
                        }
                    }
                    Advance(taxi, e);
                    break;

                case DeckOpsPhase.OnElevator:
                    // ★ **停在升降机上时不能用 `Hold`**（用户 2026-10-11："回收时跟着机库走的，但是出库不跟"）——
                    //   `Hold` 会把 `holdPosition = true`（**钉住位置**），平台升起时跟飞机拔河 ⇒ 飞机不随平台。
                    //   回收那条链用的是 `FreezeAttached`（只冻结自主移动、**不钉位置**）⇒ 随得好好的。
                    //   这里照它改：挂平台上就交给 `SetParent` 跟着走。
                    FreezeAttached(taxi != null ? taxi._motionController : null);
                    break;

                case DeckOpsPhase.AtFueling:
                case DeckOpsPhase.AtRearming:
                case DeckOpsPhase.AtParking:
                case DeckOpsPhase.AtLaunchHold:      // 停在起飞待位点等位子
                case DeckOpsPhase.AtLaunchReady:     // 停在起飞位待命，等「起飞」
                case DeckOpsPhase.PostLanding:
                    // 停在甲板分区点上：**锁住朝向**（见 SeatHeading 注释）+ 钉住速度
                    Hold(taxi, e);
                    break;

                case DeckOpsPhase.MovingToSlot:
                case DeckOpsPhase.MovingToLaunch:
                    if (BlockedByLandingZone(taxi, e)) break;      // 同上：降落区净空
                    if (BlockedByTraffic(taxi, e)) break;          // 同上：下一个点被占就等
                    Advance(taxi, e);
                    break;

                case DeckOpsPhase.Recalling:
                    // 回收分两段：
                    //  · 前半段（等平台下降到机库层）——飞机**挂在平台上**，要冻结自主移动，
                    //    但**绝不能 `Hold`**：`Hold` 会 `holdPosition = true` 把它按在旧目标点上，
                    //    平台下降时跟它拔河，飞机卡在甲板与机库之间下不去
                    //    （用户 2026-10-11："仍然无法到达点位后消失"，y 停在 0.139）。
                    //  · 后半段（`DeSpawnStarted` ＝"滑回出生位"）——由 `TickRecall` + 物理层自己驱动，
                    //    这里同样一个字都不要动，否则又会把刚解开的锁加回去。
                    if (!e.DeSpawnStarted) FreezeAttached(taxi != null ? taxi._motionController : null);
                    break;

                default:
                    // 停位/等待/作业中：钉住
                    Hold(taxi);
                    break;
            }
        }

        /// <summary>
        /// 这架现在是不是**在机库里作业** —— 出库那条"生成点 → 升降机存放位"（`MovingToSlot` 且还没摆上位）、
        /// 回收那条"滑回出生位"（`DeSpawnStarted`）、以及压根停着没派的（`Hangar`）。
        /// </summary>
        public static bool InHangarOps(DeckOpsAircraft e)
        {
            if (e == null) return false;
            if (e.DeSpawnStarted) return true;
            if (e.Phase == DeckOpsPhase.Hangar) return true;
            return e.Phase == DeckOpsPhase.MovingToSlot && !e.SeatedOnElevator;
        }

        /// <summary>
        /// 按"现在在哪"决定要不要开滑行避碰：**机库段一律关**，甲板段用原版那套
        /// （用户 2026-10-11："在机库操作应该不启用避碰" —— 库内窄，避碰会把飞机互相顶住走不动）。
        /// </summary>
        public static void ApplyTrafficSeparation(DeckOpsAircraft e, MotionController mc)
        {
            if (mc == null) return;
            // ★ **在推出位执行动作（原地掉头 / 倒车进位）时忽略避碰**（用户 2026-10-11：
            //   "在推出位执行动作的时候，忽略避碰"）：这几步是**精确摆位**（先掉头、再倒车进位），
            //   避碰会按"前方 ±45° 有车"把速度压 0 ⇒ 掉头/倒车永远走不完，卡在那儿
            //   （编辑器也提示过"推出点离停位太近容易卡住"）。进位停稳、再次开动时避碰自然回来。
            if (e != null && (e.Turning || e.Docking)) { DeckOpsDock.SetTrafficSeparation(mc, false); return; }
            if (InHangarOps(e)) DeckOpsDock.SetTrafficSeparation(mc, false);
            else DeckOpsDock.EnableTrafficSeparation(mc);
        }

        /// <summary>沿 Route 推进；到头则触发到达回调。</summary>
        private static void Advance(Taxi taxi, DeckOpsAircraft e)
        {
            try
            {
                taxi.CheckMotionControler();
                var mc = taxi._motionController;
                if (mc == null) return;
                ApplyTrafficSeparation(e, mc);

                // 母舰不在航向时原地等（照抄原版）
                if (taxi._flightDeckTask != null && taxi._flightDeckTask._flightDeck != null
                    && !taxi._flightDeckTask._flightDeck._baseObject.OnCourse
                    && !(taxi._airVehicle is Helicopter))
                {
                    mc.CommandVelocity = 0f;
                    return;
                }

                ReleaseHold(mc);

                // mod 自己驱动期间：每帧把原版那份"前往起飞位"的痕迹清掉（否则它还会往起飞位拽）
                ClearVanillaLaunchState(taxi);
                var ac = e.Vehicle as Aircraft;
                if (ac != null) ac.EngineStarted = false;                 // 发动机也别让它开着往前顶

                // 到了推出/回收点、正在**原地掉头**：钉住不动 + 每帧转一点，转到位再开始倒车
                if (e.Turning)
                {
                    TurnInPlace(taxi, e);
                    return;
                }

                e.SeatHeading = float.NaN;            // 开动了：不再锁朝向（要拐弯）
                e.SeatPitch = float.NaN;
                e.SeatRoll = float.NaN;
                // 从升降机平台上出发：先摘回母舰本体，否则位移是在平台坐标系里算的
                DeckOpsElevatorOps.Detach(e.Vehicle, taxi._flightDeckTask != null ? taxi._flightDeckTask._flightDeck : null);
                // ⚠ **腾位子必须放在 `Detach` 之后**：还挂在平台上时 `localPosition` 是**平台坐标系**的，
                //   拿它跟舰体系里的存放位比，**开动第一帧就算出好几米** → 位子立刻放掉 → 调度器马上
                //   下放平台去接下一架（用户 2026-10-11："升降机飞机刚一动，升降机就下去接第二架了"）。
                ReleaseSlotWhenDeparted(e);

                // 卡住看门狗（用户 2026-10-10 报"回来兜了好几圈"）：长时间没挪窝就丢掉当前航点，别无限转
                if (e.Vehicle != null)
                {
                    float moved = Vector3.Distance(e.Vehicle.transform.localPosition, e.MoveWatchPos);
                    if (moved < 0.0074f)                       // 半米（0.5 m ≈ 0.00744 单位）
                    {
                        e.StuckTime += GameTime.fixedDeltaTime;   // 用游戏时间（见 FlightDeckOpsDriver 里对倍速的说明）
                        if (e.StuckTime > 25f && e.Route.Count > 0)
                        {
                            FlightDeckOpsDebug.Warn("FlightDeckOps: " + e.DisplayName + " 卡住 "
                                + e.StuckTime.ToString("0") + "s，丢掉当前航点 ("
                                + e.Route[0].x.ToString("0.###") + "," + e.Route[0].z.ToString("0.###")
                                + ")，剩余 " + (e.Route.Count - 1) + " 段");
                            e.Route.RemoveAt(0);
                            e.StuckTime = 0f;
                            e.MoveWatchPos = e.Vehicle.transform.localPosition;
                            return;
                        }
                    }
                    else
                    {
                        e.StuckTime = 0f;
                        e.MoveWatchPos = e.Vehicle.transform.localPosition;
                    }
                }
                // Hold() 会把 CommandVelocity 清零，重新开动前补回档位速度（否则飞机永远不动）
                if (!e.Docking && Mathf.Abs(mc.CommandVelocity) < 0.05f)
                {
                    DeckOpsDock.SetDriveSpeed(mc, taxi._flightDeckTask != null ? taxi._flightDeckTask._flightDeck : null, taxi._isBackwards);
                }
                // ⚠ **自研避碰先停用**（用户 2026-10-11："飞机不跟着升降机走了，之前还正常"）——
                //   它在**上梯途中**会误判（前方别的飞机/自己判定为障碍）⇒ 每帧把速度压 0 ⇒ 飞机到不了位
                //   ⇒ 不挂平台 ⇒ 不随升降机升降。等把判据调准再启用（`TrafficHold` 保留，下面一行注掉了）。
                // TrafficHold(e, mc);

                // **到了推出/回收点就原地掉头**（按**距离**判定，不依赖"路线末点＝推出点"：
                // 路线可能因为滑行图/路点多出几段，那样末点判定就永远不触发 —— 用户 2026-10-10 报
                // "能不能直接让他到推出位后原地转向，像升降机那样"。升降机那套也是到点后原地转）
                if (e.DockActive && !e.Docking && !e.Turning && e.DockPushOut != Vector3.zero && e.Vehicle != null)
                {
                    float dToPush = Vector3.Distance(e.Vehicle.transform.localPosition, e.DockPushOut);
                    if (dToPush <= 0.6f * 0.0148809375f){     // 0.6 m 兜底（正常由上面到点触发）
                        e.Route.Clear();
                        StartBackIn(taxi, e);
                        return;
                    }
                }

                if (e.Route.Count == 0)
                {
                    if (e.DockActive && !e.Docking)
                    {
                        StartBackIn(taxi, e);      // 兜底：路线走完也在这里掉头
                        return;
                    }
                    Arrive(taxi, e);
                    return;
                }

                mc.CommandPosition = e.Route[0];

                if (e.Route.Count == 1)
                {
                    // 最后一个点：提前减速，进 1 米内判定到达
                    float dist = mc.PositionErrorMagnitude * UnitToMeter;
                    if (dist <= 1f)
                    {
                        MarkTrail(e, e.Route[0]);          // 「倒车回出发点」要原路退回 ⇒ 记下已走过的点
                        e.Route.Clear();
                        mc.CommandVelocity = 0f;
                        // ⚠ 目标配了推出点 → 这里是**到达推出点**，不是到达停位点：
                        // 必须先停车、再原地掉头、最后倒车进位（用户 2026-10-10："到推出点停下、再原地掉头"）。
                        // 以前这里直接 `Arrive()` → 掉头那一步永远不触发（`Advance` 里那条"路线空"分支是死代码）。
                        if (e.DockActive && !e.Docking && e.DockPushOut != Vector3.zero) StartBackIn(taxi, e);
                        else Arrive(taxi, e);
                    }
                }
                else if (mc.PositionErrorMagnitude <= FinishThreshold)
                {
                    MarkTrail(e, e.Route[0]);              // 同上：走过一个点就记进 Trail
                    e.Route.RemoveAt(0);
                    mc.CommandPosition = e.Route[0];
                }
            }
            catch (Exception e2)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: Advance 异常: " + e2);
                Hold(taxi);
            }
        }

        /// <summary>
        /// 到达"推出/回收点"后：**先原地掉头**（机头转到停位朝向），再倒车进位 —— 照抄原版的做法
        /// （原版降落后也是先开到升降机前、`MoveToRidePosition` 到点，再按 20°/s 把机头转到位）。
        ///
        /// 不先掉头、直接 `backTaxi` 倒着走的话，物理层会**边退边拧**（用户 2026-07-10 报
        /// "进整备位推出位时应该自动掉头"）。
        /// </summary>
        private static void StartBackIn(Taxi taxi, DeckOpsAircraft e)
        {
            try
            {
                var mc = taxi._motionController;
                if (mc == null) { Arrive(taxi, e); return; }
                e.Docking = true;
                e.DockAfterTurn = true;                 // 推出点流程：转完要倒车进位
                e.Turning = true;                       // 先转，转到位由 TurnInPlace 收尾再倒
                Hold(taxi, e);                          // 钉住（掉头前不许动）
                // **先停车**：把机体精确摆到推出点上（原版停升降机也是直接写 localPosition），
                // 再停 0.6 s 稳一下，然后才原地掉头（用户 2026-10-10：到推出点停下，然后再原地掉头）
                var veh0 = e.Vehicle;
                if (veh0 != null && e.DockPushOut != Vector3.zero)
                {
                    var lp = veh0.transform.localPosition;
                    veh0.transform.localPosition = new Vector3(e.DockPushOut.x, lp.y, e.DockPushOut.z);
                    if (mc != null) mc.CommandPosition = veh0.transform.localPosition;
                }
                e.TurnHold = 0.6f;
                FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 到达推出/回收点，停车 → 原地掉头（目标航向 "
                    + e.DockRotation.ToString("0") + "°）");
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: StartBackIn 异常: " + ex);
                e.Docking = false; e.DockActive = false; e.Turning = false;
                Arrive(taxi, e);
            }
        }

        /// <summary>
        /// 原地掉头（每帧转一点，20°/s，和原版 `EmbarkElevator` 同速）；转到 ±1° 内就算到位，
        /// 接着切倒退车进位那一段。
        /// </summary>
        private const float TurnRateDegPerSec = 20f;
        private const float TurnToleranceDeg = 1f;

        private static void TurnInPlace(Taxi taxi, DeckOpsAircraft e)
        {
            try
            {
                var veh = e.Vehicle;
                var mc = taxi != null ? taxi._motionController : null;
                if (mc != null)
                {
                    mc.CommandVelocity = 0f;
                    SetHoldPosition(mc, true);
                    SetAllowMovement(mc, false);        // 物理层别插手，这转是我们自己在转
                }
                if (veh == null) { e.Turning = false; Arrive(taxi, e); return; }

                // 先停稳（TurnHold 是停下→掉头之间那点停顿）
                if (e.TurnHold > 0f) { e.TurnHold -= GameTime.fixedDeltaTime; return; }

                float cur = veh.transform.localEulerAngles.y;
                float delta = Mathf.DeltaAngle(cur, e.DockRotation);
                if (Mathf.Abs(delta) > TurnToleranceDeg)
                {
                    // ⚠ **转向方向只在开始时定一次**：要掉头 180° 时 `DeltaAngle` 一直在 ±180 附近抖，
                    // 每帧按 sign(delta) 会左右来回翻 → 飞机原地转圈（用户 2026-10-10 报"回来兜了好几圈"）。
                    if (e.TurnDir == 0f) e.TurnDir = Mathf.Sign(delta);
                    float step = e.TurnDir * TurnRateDegPerSec * GameTime.fixedDeltaTime;
                    if (Mathf.Abs(step) > Mathf.Abs(delta)) step = delta;
                    veh.transform.localEulerAngles = new Vector3(veh.transform.localEulerAngles.x, cur + step,
                                                                 veh.transform.localEulerAngles.z);
                    return;
                }

                // 转到位 → 摆正
                veh.transform.localEulerAngles = new Vector3(veh.transform.localEulerAngles.x, e.DockRotation,
                                                             veh.transform.localEulerAngles.z);
                e.Turning = false;
                e.TurnDir = 0f;
                e.SeatHeading = e.DockRotation;        // 倒车段也别让物理层乱拧

                // ★ **只转向、不倒车**（起飞待位点）：转到位就停下待命
                if (!e.DockAfterTurn)
                {
                    if (mc != null)
                    {
                        mc.CommandVelocity = 0f;
                        mc.CommandPosition = veh.transform.localPosition;
                        SetAllowMovement(mc, true);
                        SetHoldPosition(mc, false);
                    }
                    e.DockAfterTurn = true;
                    DeckOpsZones.OnArrivedAtLaunchHold(taxi, e);
                    return;
                }

                if (mc != null)
                {
                    DeckOpsDock.SetBackTaxi(mc, true);
                    DeckOpsDock.SetDriveSpeed(mc, taxi._flightDeckTask != null ? taxi._flightDeckTask._flightDeck : null, true);
                    SetAllowMovement(mc, true);
                    SetHoldPosition(mc, false);
                    mc.CommandPosition = e.DockSpot;
                }
                e.Route.Clear();
                e.Route.Add(e.DockSpot);
                FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 掉头完成，开始倒车进位（"
                    + e.DockRotation.ToString("0") + "°）");
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: 原地掉头异常: " + ex.Message);
                e.Turning = false;
                Arrive(taxi, e);
            }
        }

        /// <summary>
        /// 到达后**贴正**：位置钉到停位点、机头对到停位朝向（有推出点的用 `DockRotation`）。
        ///
        /// 为什么需要：物理层是按"距离 ≤ 1 m 就算到"收的（`FinishThreshold`），加上倒车那段的残余速度，
        /// 停出来可能差几十厘米、机头也歪几度 —— 用户会直接看出"停放的不正确"（2026-10-10）。
        /// 原版停升降机也是这么做：`EmbarkElevator.MoveToRidePosition` 到位后**直接写 localPosition**。
        /// 朝向只在段里真的写了 `Rotation=` 时才动（否则别把机头掰到 0 度）。
        /// </summary>
        private static void SnapParked(Taxi taxi, DeckOpsAircraft e)
        {
            try
            {
                if (e == null || e.Vehicle == null || e.Deck == null) return;
                if (e.Phase == DeckOpsPhase.MovingToSlot) return;   // 上梯那趟由 SeatOnSlot 精确摆位，别抢
                Vector3 spot; float rot = float.NaN;

                if (e.DockActive && e.DockSpot != Vector3.zero){ spot = e.DockSpot; rot = e.DockRotation; }
                else
                {
                    var target = ResolvePoint(e.Deck, e.TargetSection);
                    if (target == null) return;
                    spot = target._position;
                    var d = DeckOpsDock.Read(e.Deck, e.TargetSection);
                    if (d.HasRotation) rot = d.Rotation;
                }

                var tr = e.Vehicle.transform;
                var old = tr.localPosition;
                tr.localPosition = new Vector3(spot.x, old.y, spot.z);
                if (!float.IsNaN(rot))
                {
                    var ea = tr.localEulerAngles;
                    tr.localEulerAngles = new Vector3(ea.x, rot, ea.z);
                    e.SeatHeading = rot;
                }
                if (taxi != null && taxi._motionController != null)
                {
                    taxi._motionController.CommandVelocity = 0f;
                    taxi._motionController.CommandPosition = tr.localPosition;
                }
                FlightDeckOpsDebug.Diag("FlightDeckOps: " + e.DisplayName + " 贴正到 "
                    + (string.IsNullOrEmpty(e.TargetSection) ? e.CurrentSection : e.TargetSection)
                    + "（" + spot.x.ToString("0.###") + "," + spot.z.ToString("0.###") + "）"
                    + (float.IsNaN(rot) ? "" : " 航向 " + rot.ToString("0") + "°"));
            }
            catch (Exception ex) { FlightDeckOpsDebug.Diag("FlightDeckOps: SnapParked 异常: " + ex.Message); }
        }

        /// <summary>到达目的地：按目标区切换阶段。</summary>
        private static void Arrive(Taxi taxi, DeckOpsAircraft e)
        {
            if (e.Docking)
            {
                // 倒车段结束：恢复前进档，免得之后开不动
                DeckOpsDock.SetBackTaxi(taxi._motionController, false);
                DeckOpsDock.SetDriveSpeed(taxi._motionController,
                    taxi._flightDeckTask != null ? taxi._flightDeckTask._flightDeck : null, false);
                e.Docking = false;
                e.DockActive = false;
            }
            e.Turning = false;      // 兜底：任何路径收尾都别把"掉头中"留着

            // ★ **起飞待位点：先原地转向，不瞬间贴正**（用户 2026-10-17："到达待位点应该像
            //   推出点一样转向而不是现在的瞬间到位"）。位置就停在驱动到的地方（路径末点＝待位点），
            //   有 `Rotation` 就按推出点那套 20°/s 转过去。
            if (e.Phase == DeckOpsPhase.MovingToLaunchHold)
            {
                ArriveAtLaunchHold(taxi, e);
                return;
            }

            SnapParked(taxi, e);    // **贴正**：位置对到停位点、机头对到停位朝向
            Hold(taxi);

            if (e.Phase == DeckOpsPhase.MovingToSlot)
            {
                DeckOpsElevatorOps.OnArrivedAtSlot(taxi, e);
                return;
            }

            if (e.Phase == DeckOpsPhase.MovingToLaunch)
            {
                DeckOpsZones.OnArrivedAtLaunch(taxi, taxi._flightDeckTask, e);
                return;
            }

            DeckOpsZones.OnArrivedAtZone(taxi, e);
        }

        /// <summary>
        /// 到**起飞待位点**：有 `Rotation` 就先原地转向（与推出点同速率 20°/s），转完再进入
        /// `AtLaunchHold`；没有 `Rotation` 就直接停住（不锁朝向）。
        /// </summary>
        private static void ArriveAtLaunchHold(Taxi taxi, DeckOpsAircraft e)
        {
            try
            {
                var d = DeckOpsDock.Read(e.Deck, e.TargetSection);
                if (d.HasRotation && e.Vehicle != null)
                {
                    float cur = e.Vehicle.transform.localEulerAngles.y;
                    if (Mathf.Abs(Mathf.DeltaAngle(cur, d.Rotation)) > TurnToleranceDeg)
                    {
                        e.DockRotation = d.Rotation;
                        e.Docking = false;
                        e.DockAfterTurn = false;        // 转完只停下，不倒车
                        e.Turning = true;
                        e.TurnDir = 0f;
                        e.TurnHold = 0.3f;
                        Hold(taxi, e);
                        FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 到待位点 "
                            + e.TargetSection + "，原地转向 " + d.Rotation.ToString("0") + "°");
                        return;
                    }
                }
                DeckOpsZones.OnArrivedAtLaunchHold(taxi, e);
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: ArriveAtLaunchHold 异常: " + ex.Message);
                DeckOpsZones.OnArrivedAtLaunchHold(taxi, e);
            }
        }

        /// <summary>
        /// 换了父节点（挂上/摘下升降机平台）之后，把物理层的目标点重设到"当前父坐标系下的原位"。
        ///
        /// 为什么必须做：`GroundTaxiPhysics` 的偏差是按 `transform.parent.TransformPoint(CommandPosition)`
        /// 算的 —— 换了父节点，同一个 `CommandPosition` 就指到别处去了，
        /// 于是 `YawError` 非零，物理层会在平台上把飞机**原地拧转**。
        /// </summary>
        public static void ResyncCommand(MotionController mc, Transform veh)
        {
            if (mc == null || veh == null) return;
            try
            {
                mc.CommandVelocity = 0f;
                mc.CommandPosition = veh.localPosition;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: ResyncCommand 异常: " + e.Message);
            }
        }

        /// <summary>
        /// 清掉原版留下的"前往起飞位"痕迹（mod 自己驱动期间）：`Task._taxiRoute` / `Task._launchPoint` / `Taxi._waypoints`。
        /// 不清的话原版某些状态（或残留的旧路线）还会把飞机往起飞位拽
        /// （用户 2026-10-10："我转移点位后他还是在尝试去起飞点"）。
        /// </summary>
        public static void ClearVanillaLaunchState(Taxi taxi)
        {
            try
            {
                if (taxi == null) return;
                var task = taxi._flightDeckTask;
                if (task != null)
                {
                    try { task._taxiRoute = null; } catch { }
                    try { task._launchPoint = null; } catch { }
                }
                // ⚠ **降落链（RecoveryTask）的 `_waypoints` 绝不能清**：`Taxi.IsFinished` 就是
                //   `_waypoints.Count == 0` —— 一清空，原版 `ClearRunway` 立刻判定"清跑道完毕"，
                //   状态机推进到 AlignAtElevator → EmbarkElevator，把飞机拽进升降机
                //   （用户 2026-10-10 报的"点了前往整备位，还是会直接往升降机扯"）。
                if (!(task is RecoveryTask) && taxi._waypoints != null && taxi._waypoints.Count > 0)
                    taxi._waypoints.Clear();
            }
            catch { /* 忽略 */ }
        }

        /// <summary>
        /// 把飞机钉在原地。
        ///
        /// ⚠ 光 `holdPosition` 只锁**速度**：`GroundTaxiPhysics.OnFixedUpdate` 里
        /// `YawError → YawRate → transform.RotateAround(...)` 那条**偏航链照样在跑**，
        /// 于是停在位子上的飞机会被物理层慢慢拧走（用户 2026-10-09 报"没有限制朝向"、
        /// 第一架第二架上梯后都自己转向船头）。
        /// 原版停位状态正是靠 `_allowMovement = false` 冻住的（`EmbarkElevator` 的
        /// `_stopMotionController` 分支），这里照抄；再由 <see cref="DeckOpsAircraft.SeatHeading"/>
        /// 每帧把绝对朝向按回去，双保险。
        /// </summary>
        /// <summary>
        /// 这架现在**能不能往前开**：接下来这段路会不会开进"要净空的降落区"。
        /// 会就 `Hold` 住（原地等，降落完自动放行）并返回 true。
        ///
        /// 用户 2026-10-11："我就是在最后进近的时候指派的路径，最后一架和降落的飞机撞一起了" ——
        /// 原来净空只在**下指令那一刻**判一次，指令早于净空武装、或者这架本来就在区边上，
        /// 都会照开不误 ⇒ 撞上正在降落的飞机。行进中每帧再判一次，把"开进去"这条路彻底堵上。
        /// </summary>
        private static bool BlockedByLandingZone(Taxi taxi, DeckOpsAircraft e)
        {
            try
            {
                if (e == null || e.Vehicle == null || e.Route == null) { e.LandingHoldLogged = false; return false; }
                if (e.RouteIndex >= e.Route.Count) { e.LandingHoldLogged = false; return false; }

                ScratchRoute.Clear();
                ScratchRoute.Add(e.Vehicle.transform.localPosition);        // 第一点＝我现在的位置（"我 → 下一航点"也要判）
                for (int i = e.RouteIndex; i < e.Route.Count; i++) ScratchRoute.Add(e.Route[i]);

                // `log:false` —— 这是**每帧**都跑的判定（打日志会把 log 刷到几 MB，用户 2026-10-13 报的）
                var zone = DeckOpsClearZone.RouteEnters(e.Deck, e, ScratchRoute, false, false);
                if (zone == null) { e.LandingHoldLogged = false; return false; }

                Hold(taxi, e);
                if (!e.LandingHoldLogged)
                {
                    e.LandingHoldLogged = true;
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 停止前进：接下来要穿过降落区 "
                        + zone.DisplayName + "（有飞机正在降落）→ 原地等它落完");
                }
                return true;
            }
            catch { return false; }
        }

        /// <summary>`BlockedByLandingZone` 用的复用小表（单线程）。</summary>
        private static readonly List<Vector3> ScratchRoute = new List<Vector3>();

        /* ──────────────────────────────────────────────────────────────────
         *  **滑行路线冲突等待**（用户 2026-10-14）：
         *  "当规划路径上的滑行点已经有飞机占用或准备去时，自动等待到不占用"。
         *
         *  ⚠ **只对"由 AI 操作的 mod 航母"生效**（用户 2026-10-14 明确："路径预测只影响由 AI 操作的
         *  mod 航母，不影响玩家"）—— 玩家自己的船照旧（玩家自己会让路，被这套闸门钉住反而更烦）。
         *  判据＝`DeckOpsAi.IsAiDeck(e.Deck)`（非玩家阵营 + cfg 允许 AI + 该舰启用了 mod）。
         *
         *  现成的材料：
         *    · `DeckOpsZones.SpotClaimedBy(deck, 段名, 我)` —— **停在那段的**与**正开过去那段的**
         *      都算占用（"已经过就不算"天然成立：飞机开过之后它的 `CurrentSection` 已经挪到下一个点）；
         *    · 寻路时已经会**绕开**被占的点（`DeckOpsZones.IsBlockedNow` 进了两条 Dijkstra 的 relax）——
         *      但那只管**下单那一刻**；本闸门管**行进中**别人把点占了/预定了的情况；
         *    · `Hold` / `ReleaseHold` —— 与"降落区净空"那道闸门同一套原语（原地停、让开后自动放行）。
         *
         *  ⚠ **死锁**：A 等 B 的点、B 等 A 的点 ⇒ 两台都不动。两条兜底：
         *    ① 对方**也在等**（`TrafficWaitTime > 0`）⇒ 我先走，别互相让；
         *    ② 等够 `TrafficWaitMax` 秒 ⇒ 放弃等待直接走（`Advance` 里还有 25 s 卡住看门狗）。
         * ────────────────────────────────────────────────────────────────── */
        private const float TrafficWaitMax = 15f;
        /// <summary>判定"路线上的这个点"落在哪一段上时，位置匹配的容差（世界单位；1 单位 ≈ 67 m）。</summary>
        private const float NodeMatchTol = 0.06f;

        private static bool WaitOnConflict()
        {
            try
            {
                var cfg = FlightDeckOpsConfig.Loaded;
                return cfg == null || cfg.WaitOnPathConflict;
            }
            catch { return true; }
        }

        /// <summary>这个位置是甲板上的哪一段（对不上返回 null；容差 `NodeMatchTol`）。</summary>
        public static string SectionAt(FlightDeck deck, Vector3 pos)
        {
            try
            {
                if (deck == null) return null;
                string best = null; float bestD = NodeMatchTol * NodeMatchTol;
                if (deck._elevators != null)
                    foreach (var p in deck._elevators) Consider(p, pos, ref best, ref bestD);
                if (deck._taxiPoints != null)
                    foreach (var p in deck._taxiPoints) Consider(p, pos, ref best, ref bestD);
                if (deck._launchPoints != null)
                    foreach (var p in deck._launchPoints) Consider(p, pos, ref best, ref bestD);
                if (deck._recoveryPoints != null)
                    foreach (var p in deck._recoveryPoints) Consider(p, pos, ref best, ref bestD);
                return best;
            }
            catch { return null; }
        }

        private static void Consider(FlightDeckPoint p, Vector3 pos, ref string best, ref float bestD)
        {
            if (p == null) return;
            float d = (p._position - pos).sqrMagnitude;
            if (d <= bestD) { bestD = d; best = p._sectionName; }
        }

        /// <summary>
        /// 我**正要开进去的那个点**被别人占着 / 被别人预定了吗？是就 `Hold` 住等它空出来并返回 true。
        /// `e.Route[0]` 就是当前目标点（`Advance` 用的就是它）。
        /// </summary>
        private static bool BlockedByTraffic(Taxi taxi, DeckOpsAircraft e)
        {
            try
            {
                if (!WaitOnConflict()) { ResetTrafficWait(e); return false; }
                if (e.Deck == null || !DeckOpsAi.IsAiDeck(e.Deck)) { ResetTrafficWait(e); return false; }  // 只对 AI 航母
                if (e == null || e.Vehicle == null || e.Route == null || e.Route.Count == 0) { ResetTrafficWait(e); return false; }
                if (e.Turning || e.TaxiPaused || e.TaxiReversing || e.Docking) { ResetTrafficWait(e); return false; }

                string next = SectionAt(e.Deck, e.Route[0]);
                if (string.IsNullOrEmpty(next)) { ResetTrafficWait(e); return false; }
                if (string.Equals(next, e.CurrentSection, StringComparison.OrdinalIgnoreCase))
                { ResetTrafficWait(e); return false; }                 // 我已经在这个点上了

                var who = DeckOpsZones.SpotClaimedBy(e.Deck, next, e);
                if (who == null) { ResetTrafficWait(e); return false; }

                // 兜底①：对方也在等 → 我先走（否则互相让死）
                if (who.TrafficWaitTime > 0f) { ResetTrafficWait(e); return false; }
                // 兜底②：等太久了 → 放弃等待直接走（还有卡住看门狗接着兜）
                if (e.TrafficWaitTime > TrafficWaitMax)
                {
                    if (e.TrafficWaitLogged)
                    {
                        e.TrafficWaitLogged = false;
                        FlightDeckOpsDebug.Warn("FlightDeckOps: " + e.DisplayName + " 等 " + next
                            + " 超过 " + TrafficWaitMax.ToString("0") + "s（" + who.DisplayName + " 一直占着）→ 不再等");
                    }
                    ResetTrafficWait(e);
                    return false;
                }

                e.TrafficWaitTime += GameTime.fixedDeltaTime;
                Hold(taxi, e);
                if (!e.TrafficWaitLogged)
                {
                    e.TrafficWaitLogged = true;
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 停在原地等 " + next
                        + "（" + who.DisplayName + " 占着/正开过去）");
                }
                return true;
            }
            catch { return false; }
        }

        private static void ResetTrafficWait(DeckOpsAircraft e)
        {
            if (e == null) return;
            e.TrafficWaitTime = 0f;
            e.TrafficWaitLogged = false;
        }

        public static void Hold(Taxi taxi) { Hold(taxi, null); }

        /// <summary>
        /// mod 自己的**滑行避碰**（原版那套已在 `DeckOpsDock.EnableTrafficSeparation` 里关掉）。
        /// 用户 2026-10-11 的两条要求：
        ///  · **忽略已经停在存放位/升降机上的飞机** —— 它们不会动，不该挡住过路的（原版会拦它们）；
        ///  · 安全距离取机型 `_obp._taxiInterval` 的 **五分之一**（原版太保守，机头老远就停下）。
        /// 命中（在前方 ±45°、距离 < 间距）就把目标速度压 0，等对方走开。
        /// </summary>
        private static void TrafficHold(DeckOpsAircraft e, MotionController mc)
        {
            try
            {
                if (e == null || e.Vehicle == null || mc == null) return;
                var ship = mc.transform.parent != null ? mc.transform.parent.GetComponent<ObjectBase>() : null;
                if (ship == null) return;

                float mine = 0f;
                try { mine = e.Vehicle._obp != null ? e.Vehicle._obp._taxiInterval : 0f; } catch { }
                var all = ship.GetComponentsInChildren<ObjectBase>();
                for (int i = 0; i < all.Length; i++)
                {
                    var o = all[i];
                    if (o == null || o == e.Vehicle || !o.IsAirUnit) continue;
                    // ① 已经停在存放位/升降机（或降落待命）的不算障碍
                    DeckOpsAircraft oe;
                    if (FlightDeckOpsRuntime.TryGet(o, out oe) && oe != null
                        && (oe.IsParked || oe.Phase == DeckOpsPhase.OnElevator || oe.Phase == DeckOpsPhase.Recalling)) continue;

                    float interval = mine;
                    try { if (o._obp != null && o._obp._taxiInterval > interval) interval = o._obp._taxiInterval; } catch { }
                    interval *= 0.5f;                                  // ② 距离缩到原来的二分之一（用户 2026-10-11）
                    float d = Vector3.Distance(mc.transform.position, o.transform.position);
                    if (d > interval) continue;
                    float off = Mathf.Abs(Utils.AngleOffAroundAxis(
                        o.transform.position - mc.transform.position,
                        DeckOpsDock.IsBackTaxi(mc) ? -mc.transform.forward : mc.transform.forward,
                        mc.transform.up));
                    if (off <= 45f) { mc.CommandVelocity = 0f; return; }   // 前方有车 → 停
                }
            }
            catch { /* 忽略 */ }
        }

        /// <summary>
        /// **飞机真的开出一段之后**，才把它在升降机上的存放位腾出来（用户 2026-10-11：多趟出库时
        /// "刚指定第一架的去向，升降机就开始下降了"）。
        ///
        /// 指派指令（`AssignZone`/`AssignToSection`/`AssignLaunch`/`AssignLaunchTo`）现在**不再立即释放** ——
        /// 位置一直占着，直到这架沿路线**真的开出平台**（离停放位 ≥ `ElevatorClearDistance`，默认 20 m）才 `Release`，
        /// 于是出库调度要等它让开才安排下一趟。没占位子的（不在升降机上）直接返回。
        /// </summary>
        private static void ReleaseSlotWhenDeparted(DeckOpsAircraft e)
        {
            try
            {
                if (e == null || e.Vehicle == null) return;
                // ⚠ **还没摆到存放位上就不许放位子**（用户 2026-10-11："他们重合在一个点上"）：
                //   生成点在机库、离存放位本来就有好几米，只看"离开停放位 4 m"会在**路线一开动**时
                //   就判成"已离开" ⇒ 位子当场放掉 ⇒ 下一架分到同一个点（叠在一起）+ 卡 25 s。
                if (!e.SeatedOnElevator) return;
                int si; Vector3 sp;
                if (!DeckOpsElevatorMulti.TryGetSlot(e.Vehicle, out si, out sp)) return;   // 没占升降机位 → 不用管
                // 距离要**开出到平台外**才算"离开"（用户 2026-10-11："升降机飞机刚一动，升降机就下去接
                // 第二架了"）：原来是 4 m —— 飞机长快 20 m，挪 4 m 时机身大半还在平台上，平台就下沉了。
                // 距离可调（cfg `ElevatorClearDistance`，米）。
                float clear = 20f;
                try { var cfg = FlightDeckOpsConfig.Loaded; if (cfg != null && cfg.ElevatorClearDistance > 0f) clear = cfg.ElevatorClearDistance; }
                catch { /* 忽略 */ }
                float d = (e.Vehicle.transform.localPosition - sp).magnitude * UnitToMeter;   // 本地单位 → 米
                if (d < clear) return;                       // 还在停放位/平台上 → 先占着
                DeckOpsElevatorMulti.Release(e.Vehicle);
                e.SeatedOnElevator = false;
                e.AwaitingElevatorRise = false;      // 离开平台了，"等平台升起"那笔账一起结掉
                e.AwaitingElevatorRiseTime = 0f;
                e.AwaitingElevatorSection = "";
                FlightDeckOpsDebug.Diag("FlightDeckOps: " + e.DisplayName + " 已离开升降机停放位 → 腾出位置");
            }
            catch { /* 忽略 */ }
        }

        /// <summary>
        /// **飞机还停在没升上甲板的升降机上 → 冻住、别开动**（返回 true 表示这一帧被拦下）。
        ///
        /// 用户 2026-10-13："到升降机上停住后就能指派并滑行了，应该能指派，但是要等到升降机上升的甲板上
        /// 才开始滑行。" —— 指派照收（`AssignZone`/`AssignToSection`/`AssignLaunch*` 该成功还是成功、
        /// 面板照显目标），但**驱动这一帧先不动**：平台还在下位/升降中时走 `FreezeAttached`
        /// （只冻结自主移动、**不钉位置**，照 `OnElevator` 那条的规矩），于是飞机继续随平台一起升；
        /// 平台一到甲板面（`DeckOpsElevatorOps.PlatformOnDeck`）就把锁存清掉、放它开走。
        ///
        /// ⚠ 用 `FreezeAttached` 而不是 `Hold`：`Hold` 会把 `holdPosition` 置真、跟升起的平台**拔河**
        ///   ⇒ 飞机不随平台（用户 2026-10-11 报过"出库时飞机不跟着升降机走"）。
        /// </summary>
        private static bool HeldOnElevator(Taxi taxi, DeckOpsAircraft e)
        {
            try
            {
                if (e == null || e.Vehicle == null) return false;

                if (e.AwaitingElevatorRise)
                {
                    // 还在等：每一帧看一眼平台到没到甲板面（或这架已经不在梯上了 → 直接放行）
                    Elevator latchedEl; int li; Vector3 lp;
                    if (!DeckOpsElevatorMulti.TryGetSlot(e.Vehicle, out latchedEl, out li, out lp)
                        || ElevatorReachable(latchedEl))
                    {
                        e.AwaitingElevatorRise = false;
                        e.AwaitingElevatorRiseTime = 0f;
                        FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName
                            + " 已受理的指令开始执行（" + (e.AwaitingElevatorSection ?? "") + " 平台已到甲板面）");
                        e.AwaitingElevatorSection = "";
                        return false;
                    }
                    // 兜底：等太久了（升降机停在"等后续同梯飞机"那一档上、那架一直没来 / 单被撤了）
                    // → 替它收尾（关门 + 升平台），别让板上这架冻在机库里。60 s 一次，不刷屏。
                    e.AwaitingElevatorRiseTime += GameTime.fixedDeltaTime;
                    if (e.AwaitingElevatorRiseTime > 60f)
                    {
                        e.AwaitingElevatorRiseTime = 0f;
                        FlightDeckOpsDebug.Warn("FlightDeckOps: " + e.DisplayName + " 已在 "
                            + (e.AwaitingElevatorSection ?? "升降机") + " 上等了 60s 平台还没升起 → 主动收尾升平台");
                        DeckOpsElevatorOps.EndEmbark(latchedEl);
                    }
                    FreezeAttached(taxi != null ? taxi._motionController : null);
                    return true;
                }

                if (!e.SeatedOnElevator) return false;                    // 还没摆上位 / 已离开 → 不拦
                Elevator el; int si; Vector3 sp;
                if (!DeckOpsElevatorMulti.TryGetSlot(e.Vehicle, out el, out si, out sp)) return false;
                if (ElevatorReachable(el)) return false;                   // 平台本来就在甲板面 → 直接走

                e.AwaitingElevatorRise = true;
                e.AwaitingElevatorRiseTime = 0f;
                e.AwaitingElevatorSection = el != null ? (el._sectionName ?? "") : "";
                FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 的指令已受理，等 "
                    + e.AwaitingElevatorSection + " 升上甲板后再滑行");
                FreezeAttached(taxi != null ? taxi._motionController : null);
                return true;
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: HeldOnElevator 异常（放行）: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 平台到了甲板面没有。没到、而且**这架还在等**（`AwaitingElevatorRise`）时，
        /// 顺手处理"平台在下位但没有任何操作在跑"的异常残留（本 mod 的操作半路没了）——
        /// 主动 `EndEmbark` 把它收尾升上去，否则这里会一直等下去。
        /// </summary>
        private static bool ElevatorReachable(Elevator el)
        {
            try
            {
                if (DeckOpsElevatorOps.PlatformOnDeck(el)) return true;
                if (el != null && el._isLowered && !DeckOpsElevatorOps.IsOperating(el))
                {
                    FlightDeckOpsDebug.Warn("FlightDeckOps: " + (el._sectionName ?? "升降机")
                        + " 平台停在下位、没有操作在跑 → 主动收尾升起（板上飞机在等）");
                    DeckOpsElevatorOps.EndEmbark(el);
                }
                return false;
            }
            catch { return true; }
        }

        public static void Hold(Taxi taxi, DeckOpsAircraft e)
        {
            try
            {
                if (taxi == null) return;
                var mc = taxi._motionController;
                if (mc == null) { taxi.CheckMotionControler(); mc = taxi._motionController; }   // 刚接管的飞机可能还没建过
                if (mc == null) return;
                ApplyTrafficSeparation(e, mc);             // 机库段关避碰（出库等平台下放就是在机库）
                mc.CommandVelocity = 0f;
                SetHoldPosition(mc, true);
                SetAllowMovement(mc, false);          // 冻住物理层（含偏航）
                // 甲板上的飞机要有原版的"地面仰角"（见 SettleGroundPitch）。这一步**先于**记姿态：
                // 记下来的是"补过仰角之后"的姿态，之后 LockHeading 按回去才不会把它抹平。
                if (e != null && e.Vehicle != null) SettleGroundPitch(e.Vehicle);

                // 第一次停住时把当前朝向钉下来（区里停位、倒车进位后都走这儿），
                // 之后每帧按回去；开动时（Advance）自动放开
                if (e != null && e.Vehicle != null && float.IsNaN(e.SeatHeading))
                {
                    var ea0 = e.Vehicle.transform.localEulerAngles;
                    e.SeatHeading = ea0.y;
                    e.SeatPitch = ea0.x;      // 停机姿态：连俯仰/横滚一起记下（高倍速兜底，见字段注释）
                    e.SeatRoll = ea0.z;
                }
                LockHeading(e);
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: Hold 异常: " + ex.Message);
            }
        }

        /// <summary>
        /// 记下"这个位置该锁的朝向"（度，舰体本地 Y）；之后 <see cref="Hold(Taxi, DeckOpsAircraft)"/>
        /// 每帧把它按回去。**不要**去设物理层的 `CommandHeading` —— 那个 setter 会切进 heading 模式
        /// （`useCommandPosition=false`），物理层会照着朝向往前开 100 单位。
        /// </summary>
        public static void LockHeadingTo(ObjectBase veh, float heading)
        {
            if (veh == null) return;
            try
            {
                DeckOpsAircraft e;
                if (FlightDeckOpsRuntime.TryGet(veh, out e) && e != null) e.SeatHeading = heading;
            }
            catch { /* 忽略 */ }
        }

        /// <summary>
        /// 给甲板上的飞机补上原版的**地面仰角**（用户 2026-10-13："甲板上停放的飞机应该有地面仰角"）。
        ///
        /// 原版是靠 `Taxi.onUpdate` 那条**每帧回路**把**子模型**绕机体 right 轴转到
        /// `_groundedPitchAngle`（机型 ini `GroundedPitchAngle`，默认 −5°，见 `AircraftLoader.cs:53`、
        /// `Taxi.GetGroundPitch()`）来实现的；mod 为了防高倍速下"停机位飞机翻跟斗"把那条回路掐了
        /// （`DeckOpsTaxiPitchLoopPatch`）⇒ 甲板上的飞机全变成完全水平。
        ///
        /// 这里**一次性**做同一个收敛（不留振荡的可能）：量出"机头相对甲板面的俯仰"再朝目标转过去。
        /// 两个分量都要算 —— root 的俯仰（升降机停放位 `DeckOpsElevatorOps.SeatOnSlot` 会把
        /// `_groundedPitchAngle` 写进 root）+ 子模型相对 root 的俯仰（原版那条回路写在这里），
        /// 否则"两者已各写一半"的飞机会被叠加成两倍。
        /// 已在目标角上 ⇒ 一步不动（**幂等**，可每帧调）。
        /// </summary>
        public static void SettleGroundPitch(ObjectBase obj)
        {
            try
            {
                if (obj == null) return;
                var t = obj.transform;
                var obp = obj._obp;
                if (t == null || obp == null || t.childCount == 0) return;
                // ⚠ **不要**对"停在升降机上"的飞机早退：`SeatOnSlot` 会把 `_groundedPitchAngle`
                //   写进 root，而子模型可能已经带着甲板上补的同一个角（总角就变成两倍 = 飞机翘成 −10°）。
                //   本函数按"**总角**＝目标"收敛，跑一遍正好把子模型那份抵消掉（幂等，不会来回抖）。

                float target = obj._groundedPitchAngle;
                float rootX = t.localEulerAngles.x;
                if (rootX > 180f) rootX -= 360f;
                float childRel = 0f;
                try { childRel = Utils.AngleOffAroundAxis(t.GetChild(0).forward, t.forward, t.right); }
                catch { childRel = 0f; }

                float delta = Mathf.DeltaAngle(rootX + childRel, target);
                if (Mathf.Abs(delta) < 0.2f) return;            // 已经在目标角上 → 什么都不做

                var pivot = t.TransformPoint(obp._onGroundPivot);
                for (int i = 0; i < t.childCount; i++)
                    t.GetChild(i).RotateAround(pivot, t.right, delta);
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: SettleGroundPitch 异常: " + ex.Message);
            }
        }

        /// <summary>把停位朝向按回去（飞机在位子上不许被拧）。</summary>
        private static void LockHeading(DeckOpsAircraft e)
        {
            if (e == null || e.Vehicle == null) return;
            if (float.IsNaN(e.SeatHeading)) return;
            try
            {
                var t = e.Vehicle.transform;
                if (t == null) return;
                var ea = t.localEulerAngles;
                // 三轴都按回停位姿态（各轴 0.3° 死区：小漂不动它，免得每帧写 transform 显得抖）
                float y = Mathf.Abs(Mathf.DeltaAngle(ea.y, e.SeatHeading)) > 0.3f ? e.SeatHeading : ea.y;
                float x = ea.x, z = ea.z;
                if (!float.IsNaN(e.SeatPitch) && Mathf.Abs(Mathf.DeltaAngle(ea.x, e.SeatPitch)) > 0.3f) x = e.SeatPitch;
                if (!float.IsNaN(e.SeatRoll) && Mathf.Abs(Mathf.DeltaAngle(ea.z, e.SeatRoll)) > 0.3f) z = e.SeatRoll;
                if (x != ea.x || y != ea.y || z != ea.z)
                    t.localEulerAngles = new Vector3(x, y, z);
            }
            catch { /* 忽略 */ }
        }

        /// <summary>放开拦停，允许原版/物理层再次驱动（交还起飞前必须调）。</summary>
        /// <summary>
        /// 只冻结"自主移动"，**不**钉位置（`holdPosition = false` + `_allowMovement = false`）。
        /// 挂到升降机平台上时用：`holdPosition = true` 会把飞机死死按在旧的 `CommandPosition` 上，
        /// 平台下降时它跟平台"拔河"、卡在甲板与机库之间下不去 —— 于是也永远到不了出生位
        /// （用户 2026-10-11："仍然无法到达点位后消失"，诊断日志 `当前 y=0.139 目标 y=0.104`）。
        /// </summary>
        public static void FreezeAttached(MotionController mc)
        {
            try
            {
                if (mc == null) return;
                mc.CommandVelocity = 0f;
                SetHoldPosition(mc, false);      // 关键：**别**钉位置，让 SetParent 跟着平台走
                SetAllowMovement(mc, false);     // 但它也别自己跑
            }
            catch { /* 忽略 */ }
        }

        public static void ReleaseHold(MotionController mc)
        {
            try
            {
                SetHoldPosition(mc, false);
                SetAllowMovement(mc, true);
            }
            catch { /* 忽略 */ }
        }

        /// <summary>holdPosition 只在 GroundTaxiPhysics（internal）上，只能反射。</summary>
        private static void SetHoldPosition(MotionController mc, bool value)
        {
            if (mc == null) return;
            if (mc.GetType().Name != "GroundTaxiPhysics") return;
            try
            {
                var f = AccessTools.Field(mc.GetType(), "holdPosition");
                if (f != null) f.SetValue(mc, value);
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: SetHoldPosition 异常: " + e.Message);
            }
        }

        /// <summary>`GroundTaxiPhysics._allowMovement`（internal 字段，反射）：false = 物理层完全不动它。</summary>
        private static void SetAllowMovement(MotionController mc, bool value)
        {
            if (mc == null) return;
            if (mc.GetType().Name != "GroundTaxiPhysics") return;
            try
            {
                var f = AccessTools.Field(mc.GetType(), "_allowMovement");
                if (f != null) f.SetValue(mc, value);
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: SetAllowMovement 异常: " + e.Message);
            }
        }

        // ------------------------------------------------------------------
        //  路径
        // ------------------------------------------------------------------

        /// <summary>
        /// 用原版路由在甲板上找一条 from → to 的滑行路，摊平成 mod 的 Route 点列。
        /// 与 TaxiToLaunchPoint.GetTaxiPath 同构：路径点的 _waypoints + 途经 TaxiPoint 的位置 + 终点位置。
        /// </summary>
        public static List<Vector3> BuildRoute(FlightDeck deck, FlightDeckPoint from, FlightDeckPoint to)
        {
            var route = new List<Vector3>();
            try
            {
                if (deck == null || from == null || to == null) return route;

                // ★★ **优先用 mod 自己的滑行图**（`DeckOpsTaxiGraph`）—— 直接从该舰 ini 原始文本建，
                //   不经原版那套"子坐标注入"。原因（用户 2026-10-11 排查，日志铁证）：原版那张图里
                //   `TaxiPath256/257/260/261` 这些"升降机推出位 → 起飞位"的**直连边整条不在**，
                //   而且多个子坐标端点**塌成了同一个节点** ⇒ Dijkstra 顺错边走 ⇒ 明明 20~30 m 的直连
                //   却绕成 113 m（"绕到 T37 再转回去"）。自建图段名即身份，不走原版那张被改坏的图。
                var cfgOwn = FlightDeckOpsConfig.Loaded;
                if (cfgOwn == null || cfgOwn.UseOwnTaxiGraph)
                {
                    var own = DeckOpsTaxiGraph.FindRoute(deck, from, to);
                    if (own != null && own.Count > 0) return own;
                }

                // ★ **只用自己算的"实际距离最短"路**（见 `ShortestTaxiRoute` 注释）：Dijkstra，
                //   有路必能找到、且按长度最短（编辑器里画得近的那条会被选中）。
                //   ⚠ **绝不能退回原版 `deck.FindTaxiRoute`** —— 它内部是 `FindValidRoutes`：
                //   `FindRoutesRecursive` 穷举**所有边不重复的路径**（没有全局 visited、没有记忆化），
                //   本 mod 注入的甲板是 **246 条滑行路 / 72 个停放点**，路径条数组合爆炸 ⇒ **主线程卡死**
                //   （用户 2026-10-11："着舰后游戏直接卡住" —— 就是 `ClearRunway.onEnter → GetTaxiPath`
                //   走到这里；这条退路是同一个雷，一并拆掉）。
                var paths = ShortestTaxiRoute(deck, from, to);
                if (paths == null || paths.Count == 0)
                {
                    FlightDeckOpsDebug.Diag("FlightDeckOps: 无滑行路线 " + from._sectionName + " -> " + to._sectionName);
                    return route;
                }

                foreach (var p in paths)
                {
                    // 路点照吃 —— 但只吃**编辑器写在 `DeckOpsWaypoints` 里**的那份：
                    // `DeckOpsIniInject.NormalizeWaypoints` 已经把段里的 `Waypoints` 换成它（没有就删掉），
                    // 所以原版经 `#!extend` 漏进来的拐点进不来，用户自己画的路点照旧生效。
                    if (p._waypoints != null) route.AddRange(p._waypoints);
                    if (p._to is TaxiPoint) route.Add(p._to._position);
                }
                // 终点位置只在"最后记的那个点不是它"时补 —— 否则末尾会出现重复点（原版路径的 _to 就是终点时）
                if (route.Count == 0 || (route[route.Count - 1] - to._position).sqrMagnitude > 1e-6f)
                    route.Add(to._position);

                // 记一条路线日志：出"走了奇怪的路/兜圈子"这类问题时，对着它比一比
                try
                {
                    var sb = new System.Text.StringBuilder();
                    for (int i = 0; i < route.Count; i++)
                        sb.Append(i == 0 ? "" : " → ").Append("(").Append(route[i].x.ToString("0.###"))
                          .Append(",").Append(route[i].z.ToString("0.###")).Append(")");
                    FlightDeckOpsDebug.Info("FlightDeckOps: 路线 " + from._sectionName + " → " + to._sectionName
                        + " 共 " + route.Count + " 点：" + sb.ToString());
                }
                catch { /* 忽略 */ }
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejOpEx", "${Op} 执行异常：", "${Op} failed:", "Op", "BuildRoute") + e);
            }
            return route;
        }

        /// <summary>
        /// 去掉路线末尾"和前一个点是同一个位置"的重复点。推出点常常正好落在某个滑行点上
        /// （003 型：TaxiPoint5 的推出点 = TaxiPoint10 的位置），把末点换成推出点后尾巴就重了一个。
        /// </summary>
        public static void TrimDuplicateTail(List<Vector3> route)
        {
            while (route != null && route.Count >= 2
                   && (route[route.Count - 1] - route[route.Count - 2]).sqrMagnitude < 1e-6f)
                route.RemoveAt(route.Count - 1);
        }

        /// <summary>
        /// 自己算一条**实际距离最短**的滑行路（Dijkstra，权重＝沿该边路点折线累加的长度）。
        ///
        /// ⚠ 以前这里是 **BFS 按"边数最少"** 选的 —— 边数少 ≠ 路短：绕远的一条边可能比走近的两条还长，
        /// 于是"明明画了更近的路线却绕远"（用户 2026-10-11）。改成按长度加权后，
        /// **编辑器里画得更近的那条会真的被选中**（`_waypoints` 里手画的路点也照吃，见 `BuildRoute`）。
        /// 原版 `FindTaxiRoute` 更不能用来参考：它是 DFS 返回"第一个凑出来的"，布局有环时还会走回头路。
        /// 算不出来返回 null。
        /// </summary>
        private static List<TaxiPath> ShortestTaxiRoute(FlightDeck deck, FlightDeckPoint from, FlightDeckPoint to)
        {
            if (deck == null || from == null || to == null || ReferenceEquals(from, to)) return null;
            var paths = deck._taxiPaths;
            if (paths == null || paths.Count == 0) return null;

            var best = new Dictionary<FlightDeckPoint, float>();     // 起点到该点的最短距离
            var prev = new Dictionary<FlightDeckPoint, TaxiPath>();
            var done = new HashSet<FlightDeckPoint>();
            var open = new List<FlightDeckPoint>();
            best[from] = 0f;
            open.Add(from);

            while (open.Count > 0)
            {
                // 取当前最近的那个（点位/路数都很少，线性扫足够）（点最多 ~80、边 ~250）
                int bi = 0;
                for (int i = 1; i < open.Count; i++)
                    if (best[open[i]] < best[open[bi]]) bi = i;
                var cur = open[bi];
                open.RemoveAt(bi);
                if (!done.Add(cur)) continue;                        // 已定型的跳过
                if (ReferenceEquals(cur, to)) break;

                float curD = best[cur];
                for (int i = 0; i < paths.Count; i++)
                {
                    var p = paths[i];
                    if (p == null || p._to == null || !SamePoint(p._from, cur)) continue;
                    // ★ **被挡住的滑行点不作为中转**（用户 2026-10-13："如果触发，在选择路径时跳过这个路点"）——
                    //   除非它本来就是本次终点（终点由调用方另行判定能不能进）。
                    if (!SamePoint(p._to, to)
                        && DeckOpsZones.IsBlockedNow(deck, p._to._sectionName)) continue;
                    float nd = curD + LegLength(p);
                    float old;
                    if (best.TryGetValue(p._to, out old) && nd >= old) continue;
                    best[p._to] = nd;
                    prev[p._to] = p;
                    if (!done.Contains(p._to)) open.Add(p._to);
                    // ⚠ 注：`best`/`prev`/`done`/`open` 都以**对象引用**为 key。
                    //   "两个不同段名却是同一个对象"的怪图（注入点位的毛病）会在这里出问题，
                    //   所以边匹配改用 `SamePoint`（引用或**段名**相同即算同一个点）——见其注释。
                }
            }
            if (!prev.ContainsKey(to)) return null;

            var rev = new List<TaxiPath>();
            for (var node = to; !ReferenceEquals(node, from); )
            {
                var p = prev[node];
                if (p == null) return null;
                rev.Add(p);
                node = p._from;
            }
            rev.Reverse();
            // 诊断（用户 2026-10-11："我看着有一架是绕到了 T37 再转回去的"）：把**选中的边序列 + 每段长度**
            // 打出来。这样"明明有直连边却绕远"这种事，一眼就能看出是没这条边、还是边长被算大了。
            try
            {
                var sb = new System.Text.StringBuilder();
                float tot = 0f;
                for (int i = 0; i < rev.Count; i++)
                {
                    float L = LegLength(rev[i]);
                    tot += L;
                    sb.Append(i == 0 ? "" : " → ").Append(rev[i]._sectionName)
                      .Append("(").Append((L * UnitToMeter).ToString("0.#")).Append("m)");
                }
                FlightDeckOpsDebug.Diag("FlightDeckOps: [路径] " + from._sectionName + " → " + to._sectionName
                    + " 共 " + rev.Count + " 段 / " + (tot * UnitToMeter).ToString("0.#") + " m：" + sb);

                // 再把这个起点的**所有出边**列出来（边名 → 目标名, 长度）——
                // "明明有直连边却绕远"时，一眼能看出**那条直连边在不在图里**（不在＝注入/解析丢了它；
                // 在却没被选＝边长算错了）。用户 2026-10-11 的 T37 绕路排查用。
                try
                {
                    var sb2 = new System.Text.StringBuilder();
                    int n2 = 0;
                    for (int i = 0; i < deck._taxiPaths.Count; i++)
                    {
                        var p = deck._taxiPaths[i];
                        if (p == null || !SamePoint(p._from, from)) continue;
                        sb2.Append(n2 == 0 ? "" : "、" ).Append(p._sectionName)
                           .Append("[").Append(p._from != null ? p._from._sectionName : "?")
                           .Append("→").Append(p._to != null ? p._to._sectionName : "?")
                           .Append("]")
                           .Append("(").Append((LegLength(p) * UnitToMeter).ToString("0.#")).Append("m)");
                        n2++;
                    }
                    FlightDeckOpsDebug.Diag("FlightDeckOps: [路径] " + from._sectionName + " 的出边共 " + n2 + " 条：" + sb2);

                    // 再点名检查几条"本该是直连"的边**在不在图里**（按段名找）——分辨"边被丢了"还是"边长算错"。
                    var sb3 = new System.Text.StringBuilder();
                    string[] probe = { "TaxiPath256", "TaxiPath257", "TaxiPath258", "TaxiPath259",
                                       "TaxiPath260", "TaxiPath261" };
                    for (int k = 0; k < probe.Length; k++)
                    {
                        bool found = false;
                        for (int i = 0; i < deck._taxiPaths.Count; i++)
                        {
                            var q = deck._taxiPaths[i];
                            if (q == null || !string.Equals(q._sectionName, probe[k], StringComparison.OrdinalIgnoreCase)) continue;
                            found = true;
                            sb3.Append(k == 0 ? "" : "、").Append(probe[k]).Append("[")
                               .Append(q._from != null ? q._from._sectionName : "?").Append("→")
                               .Append(q._to != null ? q._to._sectionName : "?").Append("]")
                               .Append("(").Append((LegLength(q) * UnitToMeter).ToString("0.#")).Append("m)");
                            break;
                        }
                        if (!found) sb3.Append(k == 0 ? "" : "、").Append(probe[k]).Append("[不在图里]");
                    }
                    FlightDeckOpsDebug.Diag("FlightDeckOps: [路径] 直连候选边：" + sb3);
                }
                catch { /* 忽略 */ }
            }
            catch { /* 忽略 */ }
            return rev;
        }

        /// <summary>
        /// 这两个 `FlightDeckPoint` 是不是**同一个点**：引用相同，**或者段名相同**。
        ///
        /// 为什么不能只比引用（用户 2026-10-11 的排查）：`DeckOpsIniInject` 会把"升降机推出位"这类
        /// **子坐标**合成成 `TaxiPointK` 再让原版建图，实测运行时有**多个不同子坐标塌成同一个对象**的毛病
        /// （日志里 `TaxiPoint44` 的"出边"里居然混进了 `TaxiPath142`（From=PushOut2）、`209`（From=PushOut1）
        /// 和 `98`（**To**=PushOutPosition）——它们本来都不是它的出边），于是 Dijkstra 会顺着**错的边**
        /// 走出去（表现为"绕到 T37 再转回去"）。**段名相同**是更可靠的等价判据（段名是它们唯一的身份）。
        /// </summary>
        private static bool SamePoint(FlightDeckPoint a, FlightDeckPoint b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            if (string.IsNullOrEmpty(a._sectionName) || string.IsNullOrEmpty(b._sectionName)) return false;
            return string.Equals(a._sectionName, b._sectionName, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>一条滑行边的**实际长度**：起点 → 各 `_waypoints`（编辑器里手画的拐点）→ 终点，折线累加。</summary>
        private static float LegLength(TaxiPath p)
        {
            try
            {
                float L = 0f;
                Vector3 a = p._from != null ? p._from._position : Vector3.zero;
                if (p._waypoints != null)
                    for (int i = 0; i < p._waypoints.Count; i++)
                    {
                        L += Vector3.Distance(a, p._waypoints[i]);
                        a = p._waypoints[i];
                    }
                if (p._to != null) L += Vector3.Distance(a, p._to._position);
                return L;
            }
            catch { return 0f; }
        }

        /// <summary>
        /// 找出"位置就在这个推出/回收点上"的滑行图节点。
        /// mod 会把 `X.DeckOpsPushOutPosition` 注册成真实滑行点（位置＝推出点）—— 从**停位点**出发时要用它当
        /// 路由起点：布局里常常只画了"推出点 → 停位点"这条入边（倒车进位那半条），停位点自己**没有出边**
        /// → 直接按停位点算路由必然"没有滑行路线"（用户 2026-10-10 的"前往起飞位被拒绝"就是这个）。
        /// </summary>
        public static FlightDeckPoint NodeAtPushOut(FlightDeck deck, Vector3 pushOut)
        {
            if (deck == null) return null;
            try
            {
                var list = deck._taxiPoints;
                if (list == null) return null;
                FlightDeckPoint best = null;
                float bestD = 0.3f * 0.0148809375f;            // 0.3 m 内算命中
                for (int i = 0; i < list.Count; i++)
                {
                    var p = list[i];
                    if (p == null) continue;
                    float d = Vector3.Distance(p._position, pushOut);
                    if (d < bestD){ bestD = d; best = p; }
                }
                return best;
            }
            catch { return null; }
        }

        /// <summary>按段名在甲板四类点位里找 FlightDeckPoint（Elevator 优先）。</summary>
        public static FlightDeckPoint ResolvePoint(FlightDeck deck, string sectionName)
        {
            if (deck == null || string.IsNullOrEmpty(sectionName)) return null;

            if (deck._elevators != null)
                foreach (var p in deck._elevators)
                    if (p != null && string.Equals(p._sectionName, sectionName, StringComparison.OrdinalIgnoreCase)) return p;

            if (deck._taxiPoints != null)
                foreach (var p in deck._taxiPoints)
                    if (p != null && string.Equals(p._sectionName, sectionName, StringComparison.OrdinalIgnoreCase)) return p;

            if (deck._launchPoints != null)
                foreach (var p in deck._launchPoints)
                    if (p != null && string.Equals(p._sectionName, sectionName, StringComparison.OrdinalIgnoreCase)) return p;

            if (deck._recoveryPoints != null)
                foreach (var p in deck._recoveryPoints)
                    if (p != null && string.Equals(p._sectionName, sectionName, StringComparison.OrdinalIgnoreCase)) return p;

            return null;
        }

        /// <summary>把飞机当前所在点（升降机/某区）解析成 FlightDeckPoint。</summary>
        public static FlightDeckPoint CurrentPoint(DeckOpsAircraft e)
        {
            if (e == null || e.Deck == null) return null;
            return ResolvePoint(e.Deck, e.CurrentSection);
        }

        /* ──────────────────── 停止 / 倒车回出发点（2026-10-13 用户："甲板上滑行的飞机能停止与倒车回出发点"）────────────────────
         * 语义：
         *   · **停止滑行** —— 就地钉住（`Hold`），**路线留着**；再按一次（按钮会变成「继续滑行」）接着走。
         *   · **倒车回出发点** —— 沿本趟**已经开过的点**（`Trail`）倒着退回去；退到位后把
         *     "在哪/什么相位/位子什么功能"的账**还原成出发那一刻**的样子，于是这架又像刚下达指令前那样
         *     停在那儿等命令（不还原的话，玩家再下指令会因为"找不到当前所在点"被拒）。
         *   · 出发点是**开动那一刻**的所在位置＋段名（`BeginTrip` 记），不是玩家点按钮的位置。
         */

        /// <summary>滑行相位（这三档表示"飞机正在甲板上开"）。</summary>
        public static bool IsTaxiPhase(DeckOpsPhase p)
        {
            return p == DeckOpsPhase.MovingToZone || p == DeckOpsPhase.MovingToLaunch
                || p == DeckOpsPhase.MovingToLaunchHold || p == DeckOpsPhase.MovingToSlot;
        }

        /// <summary>
        /// 每帧维护"出发点"这套账：
        ///  · 停着的时候记下"现在在哪"（`IdleSection/IdleZone/IdleFeatures`）—— 开动那一刻
        ///    `CurrentSection` 已经被指令清空，出发点的段名只能靠它；
        ///  · 相位**从"停着"变成"开动"** ⇒ `BeginTrip` 记出发点位置并清空 Trail。
        /// </summary>
        private static void UpdateTripBookkeeping(DeckOpsAircraft e)
        {
            try
            {
                if (e == null) return;
                if (IsTaxiPhase(e.Phase))
                {
                    if (!IsTaxiPhase(e.LastTickPhase)) BeginTrip(e);
                }
                else if (!string.IsNullOrEmpty(e.CurrentSection))
                {
                    e.IdleSection = e.CurrentSection;
                    e.IdleZone = e.CurrentZone;
                    e.IdleFeatures = e.CurrentSpotFeatures;
                }
                e.LastTickPhase = e.Phase;
            }
            catch { /* 忽略 */ }
        }

        /// <summary>新的一趟滑行：记出发点（位置 + 当时在哪）并清空 Trail。</summary>
        private static void BeginTrip(DeckOpsAircraft e)
        {
            try
            {
                var veh = e.Vehicle;
                e.TaxiOrigin = DeckLocalPosition(e);
                e.TaxiOriginSection = e.IdleSection;
                e.TaxiOriginZone = e.IdleZone;
                e.TaxiOriginFeatures = e.IdleFeatures;
                e.TaxiOriginPhase = e.LastTickPhase;      // 上一帧的相位＝出发前那个相位
                e.Trail.Clear();
                if (veh != null) e.Trail.Add(e.TaxiOrigin);
                try { e.TaxiLeaveTime = GameTime.missionElapsedTime; } catch { e.TaxiLeaveTime = 0.0; }   // 离开位置计时起算
                e.ReverseYLogged = false;
                e.TaxiPaused = false;
                e.TaxiReversing = false;
                e.StuckTime = 0f;
                e.MoveWatchPos = e.TaxiOrigin;
            }
            catch { /* 忽略 */ }
        }

        /// <summary>
        /// 飞机**在舰体系里**的位置（Route / Trail / 停放位那套坐标）。
        ///
        /// ⚠ `transform.localPosition` **只有在父级＝舰本体时才等于它**：飞机还挂在**升降机平台**上时
        /// （出库刚上位、以及"等平台升起"那段时间都在这状态）它是**平台系**的数，拿它当舰体系用
        /// 就是整体偏一个平台原点 —— `BeginTrip` 记出发点、"倒车回出发点"比距离就都会错。
        /// </summary>
        public static Vector3 DeckLocalPosition(DeckOpsAircraft e)
        {
            try
            {
                var veh = e != null ? e.Vehicle : null;
                if (veh == null) return Vector3.zero;
                var baseT = (e.Deck != null && e.Deck._baseObject != null) ? e.Deck._baseObject.transform : null;
                if (baseT != null && veh.transform.parent != baseT)
                    return baseT.InverseTransformPoint(veh.transform.position);
                return veh.transform.localPosition;
            }
            catch { return e != null && e.Vehicle != null ? e.Vehicle.transform.localPosition : Vector3.zero; }
        }

        /// <summary>把一个"已走过"的点记进 Trail（同一个点不重复记）。</summary>
        private static void MarkTrail(DeckOpsAircraft e, Vector3 p)
        {
            try
            {
                if (e == null) return;
                if (e.Trail.Count > 0
                    && (e.Trail[e.Trail.Count - 1] - p).magnitude * UnitToMeter < 0.5f) return;
                e.Trail.Add(p);
            }
            catch { /* 忽略 */ }
        }

        /// <summary>
        /// 「暂停」离开位置后要等多少**游戏秒**才给按（用户 2026-10-16：
        /// "为路点暂停功能加上离开位置后 2s 游戏时间才能暂停"，要求**按钮直接置灰**）。
        /// </summary>
        public const float PauseArmSeconds = 2f;

        /// <summary>离开当前位置（开动/按继续）到现在过了多少**游戏秒**（拿不到时间就当已满，别把按钮锁死）。</summary>
        private static float SinceLeaveOrigin(DeckOpsAircraft e)
        {
            try
            {
                if (e == null) return 0f;
                if (e.TaxiLeaveTime <= 0.0) return 999f;                       // 还没记过（老存档/刚接管）→ 放行
                return (float)(GameTime.missionElapsedTime - e.TaxiLeaveTime);
            }
            catch { return 999f; }
        }

        /// <summary>现在能不能下「暂停」（＝正在甲板上滑行、没在倒车、还没暂停、**且离开位置满 2 游戏秒**）。</summary>
        public static bool CanPause(DeckOpsAircraft e)
        {
            try
            {
                return e != null && IsTaxiPhase(e.Phase) && !e.TaxiReversing && !e.TaxiPaused
                       && SinceLeaveOrigin(e) >= PauseArmSeconds;
            }
            catch { return false; }
        }

        /// <summary>
        /// 现在能不能下「倒车回出发点」：用户 2026-10-13 定规矩 —— **只有在暂停状态**才给按
        /// （先「暂停」，再「倒车」；免得走着走着被误按）；**出发点被占了也不给按**。
        /// </summary>
        public static bool CanReturnToOrigin(DeckOpsAircraft e)
        {
            try { return string.IsNullOrEmpty(ReverseBlockReason(e)); } catch { return false; }
        }

        /// <summary>
        /// **现在为什么不能「倒车回出发点」**（能倒车就返回空串）。面板/右键菜单拿它做提示 ——
        /// 用户 2026-10-14："我怎么暂停和继续状态都没法点倒车回"：那条得先知道**卡在哪一条**上
        /// （没在滑行 / 没暂停 / 出发点被占 / 还没开出出发点），不然只看到一个灰按钮。
        /// </summary>
        public static string ReverseBlockReason(DeckOpsAircraft e)
        {
            try
            {
                if (e == null)
                    return DeckOpsUiText.T("MsgRejNoUnit", "指令被拒绝：未找到该飞机或甲板", "rejected: no such aircraft/deck");
                if (!IsTaxiPhase(e.Phase))
                    return DeckOpsUiText.Fill("MsgRejNotTaxiing", "${Name} 不在滑行中", "${Name}: not taxiing",
                        "Name", e.DisplayName);
                if (e.TaxiReversing)
                    return DeckOpsUiText.Fill("MsgRejReversing", "${Name} 正在倒车，请等它退到位",
                        "${Name}: reversing — wait until it stops", "Name", e.DisplayName);
                if (!e.TaxiPaused)
                    return DeckOpsUiText.Fill("MsgRejNotPaused", "${Name} 没有暂停", "${Name}: not paused",
                        "Name", e.DisplayName);
                var busy = OriginBusy(e);
                if (busy != null)
                    return DeckOpsUiText.Fill("MsgRejOriginBusy", "${Name} 出发点 ${Sec} 已被 ${Who} 占用，无法倒车",
                        "${Name}: the origin ${Sec} is occupied by ${Who} — cannot reverse",
                        "Name", e.DisplayName, "Sec", e.TaxiOriginSection, "Who", busy.DisplayName);
                if (InHangarOps(e))
                    return DeckOpsUiText.Fill("MsgRejInHangar", "${Name} 在机库作业中，无法倒车",
                        "${Name}: hangar ops in progress — cannot reverse", "Name", e.DisplayName);
                if (BuildReverseRoute(e).Count == 0)
                    return DeckOpsUiText.Fill("MsgRejNoTrail", "${Name} 还没离开出发点，无需倒车",
                        "${Name}: has not left the origin yet", "Name", e.DisplayName);
                return "";
            }
            catch { return ""; }
        }

        /// <summary>**暂停**：就地钉住，**路线留着**（按「继续」接着走）。</summary>
        public static bool Pause(DeckOpsAircraft e)
        {
            try
            {
                if (e == null)
                    return Reject("MsgRejNoUnit", "指令被拒绝：未找到该飞机或甲板", "rejected: no such aircraft/deck");
                if (!IsTaxiPhase(e.Phase))
                    return Reject("MsgRejNotTaxiing", "${Name} 不在滑行中", "${Name}: not taxiing", "Name", e.DisplayName);
                if (e.TaxiReversing)
                    return Reject("MsgRejReversing", "${Name} 正在倒车，请等它退到位", "${Name}: reversing — wait until it stops",
                                  "Name", e.DisplayName);
                if (e.TaxiPaused)
                    return Reject("MsgRejAlreadyPaused", "${Name} 已经暂停", "${Name}: already paused", "Name", e.DisplayName);
                // 刚离开位置不满 2 游戏秒不给停（面板按钮已经置灰，这里兜住键盘/自动那条路）
                if (SinceLeaveOrigin(e) < PauseArmSeconds)
                    return Reject("MsgRejJustLeft", "${Name} 刚离开位置，等 ${Sec}s 再暂停",
                                  "${Name}: just left — pause in ${Sec}s",
                                  "Name", e.DisplayName,
                                  "Sec", (PauseArmSeconds - SinceLeaveOrigin(e)).ToString("0.#"));
                e.TaxiPaused = true;
                e.StuckTime = 0f;
                FlightDeckOpsDebug.Info("FlightDeckOps: " + DeckOpsUiText.Fill("MsgPauseOn",
                    "${Name} 已暂停滑行，按「继续滑行」恢复", "${Name}: taxi paused — press Resume to continue",
                    "Name", e.DisplayName));
                return true;
            }
            catch (Exception ex)
            {
                return Reject("MsgRejOpEx", "${Op} 执行异常：", "${Op} failed:", "Op", "Pause") && false;
            }
        }

        /// <summary>**继续**：把「暂停」那趟接着走（路线还在）。</summary>
        public static bool Resume(DeckOpsAircraft e)
        {
            try
            {
                if (e == null)
                    return Reject("MsgRejNoUnit", "指令被拒绝：未找到该飞机或甲板", "rejected: no such aircraft/deck");
                if (!IsTaxiPhase(e.Phase))
                    return Reject("MsgRejNotTaxiing", "${Name} 不在滑行中", "${Name}: not taxiing", "Name", e.DisplayName);
                if (!e.TaxiPaused)
                    return Reject("MsgRejNotPaused", "${Name} 没有暂停", "${Name}: not paused", "Name", e.DisplayName);
                e.TaxiPaused = false;
                try { e.TaxiLeaveTime = GameTime.missionElapsedTime; } catch { /* 忽略 */ }   // 从暂停处重新起算"离开位置"
                e.StuckTime = 0f;
                FlightDeckOpsDebug.Info("FlightDeckOps: " + DeckOpsUiText.Fill("MsgResumeOn",
                    "${Name} 已继续滑行 → ${Sec}", "${Name}: taxi resumed → ${Sec}",
                    "Name", e.DisplayName, "Sec", TargetName(e)));
                return true;
            }
            catch (Exception ex)
            {
                return Reject("MsgRejOpEx", "${Op} 执行异常：", "${Op} failed:", "Op", "Resume") && false;
            }
        }

        /// <summary>
        /// **出发点现在被谁占着**（没被占返回 null）—— `SpotClaimedBy` 把"停在那段的"与"正开过去那段"的都算。
        /// 「倒车回出发点」用它把关：退回去会跟人撞上就直接拒（用户 2026-10-13）。
        /// </summary>
        private static DeckOpsAircraft OriginBusy(DeckOpsAircraft e)
        {
            try
            {
                if (e == null || string.IsNullOrEmpty(e.TaxiOriginSection)) return null;
                return DeckOpsZones.SpotClaimedBy(e.Deck, e.TaxiOriginSection, e);
            }
            catch { return null; }
        }

        /// <summary>「倒车回出发点」：沿本趟走过的点倒着退回出发点，退到位后还原"出发点那套账"。</summary>
        public static bool ReturnToOrigin(DeckOpsAircraft e)
        {
            try
            {
                if (e == null)
                    return Reject("MsgRejNoUnit", "指令被拒绝：未找到该飞机或甲板", "rejected: no such aircraft/deck");
                if (!IsTaxiPhase(e.Phase))
                    return Reject("MsgRejNotTaxiing", "${Name} 不在滑行中", "${Name}: not taxiing",
                                  "Name", e.DisplayName);
                if (e.TaxiReversing)
                    return Reject("MsgRejReversing", "${Name} 正在倒车，请等它退到位", "${Name}: reversing — wait until it stops",
                                  "Name", e.DisplayName);
                // ★ **出发点已经被别人占了 → 拒绝执行**（用户 2026-10-13）：退回去会撞上停在那儿/正开过来的那架
                var busyAtOrigin = OriginBusy(e);
                if (busyAtOrigin != null)
                    return Reject("MsgRejOriginBusy", "${Name} 出发点 ${Sec} 已被 ${Who} 占用，无法倒车",
                                                          "${Name}: the origin ${Sec} is occupied by ${Who} — cannot reverse",
                                  "Name", e.DisplayName, "Sec", e.TaxiOriginSection, "Who", busyAtOrigin.DisplayName);
                // 用户 2026-10-13：「倒车回出发点」**只有在暂停状态**才给按
                if (!e.TaxiPaused)
                    return Reject("MsgRejNotPaused", "${Name} 没有暂停", "${Name}: not paused", "Name", e.DisplayName);
                if (InHangarOps(e))
                    return Reject("MsgRejInHangar", "${Name} 在机库作业中，无法倒车", "${Name}: hangar ops in progress — cannot reverse",
                                  "Name", e.DisplayName);
                var legs = BuildReverseRoute(e);
                if (legs.Count == 0)
                    return Reject("MsgRejNoTrail", "${Name} 还没离开出发点，无需倒车", "${Name}: has not left the origin yet",
                                  "Name", e.DisplayName);
                e.Route.Clear();
                e.Route.AddRange(legs);
                e.TaxiPaused = false;
                e.TaxiReversing = true;
                e.ReverseLegTime = 0f;
                e.StuckTime = 0f;
                if (e.Vehicle != null) e.MoveWatchPos = e.Vehicle.transform.localPosition;
                FlightDeckOpsDebug.Info("FlightDeckOps: " + DeckOpsUiText.Fill("MsgBackOn",
                    "${Name} 正在倒车返回出发点（${N} 段）", "${Name}: reversing back to the origin (${N} legs)",
                    "Name", e.DisplayName, "N", legs.Count.ToString()));
                return true;
            }
            catch (Exception ex)
            {
                return Reject("MsgRejOpEx", "${Op} 执行异常：", "${Op} failed:", "Op", "ReturnToOrigin") && false;
            }
        }

        /// <summary>倒车要走的点：Trail 里**离当前位置最近的那些**，从近到远（最后一个是出发点）。</summary>
        private static List<Vector3> BuildReverseRoute(DeckOpsAircraft e)
        {
            var list = new List<Vector3>();
            try
            {
                if (e == null || e.Vehicle == null) return list;
                var here = DeckLocalPosition(e);       // 挂着平台时 localPosition 是平台系，这里要舰体系
                for (int i = e.Trail.Count - 1; i >= 0; i--)
                {
                    var p = e.Trail[i];
                    if ((p - here).magnitude * UnitToMeter < 1.5f) continue;      // 就在脚下，跳过
                    if (list.Count > 0 && (list[list.Count - 1] - p).magnitude * UnitToMeter < 0.5f) continue;
                    list.Add(p);
                }
            }
            catch { /* 忽略 */ }
            return list;
        }

        /// <summary>倒车那一段：挂倒挡、放开拦停，朝 `Route[0]` 退，退到就退下一个点。</summary>
        private static void ReverseStep(Taxi taxi, DeckOpsAircraft e)
        {
            try
            {
                var veh = e.Vehicle;
                if (taxi == null || veh == null) { FinishReverse(e); return; }
                taxi.CheckMotionControler();
                var mc = taxi._motionController;
                if (mc == null) { FinishReverse(e); return; }
                if (e.Route.Count == 0) { FinishReverse(e); return; }

                // 退路上要穿过**正在使用的降落区** ⇒ 就地在原地等（跟前进时同一套净空判据）
                if (BlockedByLandingZone(taxi, e)) return;

                // 倒车是**精确动作**：关掉避碰（否则前方有人就把速度压 0，永远退不回去）
                DeckOpsDock.SetTrafficSeparation(mc, false);
                ClearVanillaLaunchState(taxi);
                DeckOpsElevatorOps.Detach(veh, taxi._flightDeckTask != null ? taxi._flightDeckTask._flightDeck : null);

                DeckOpsDock.SetBackTaxi(mc, true);
                if (Mathf.Abs(mc.CommandVelocity) < 0.05f)
                    DeckOpsDock.SetDriveSpeed(mc, taxi._flightDeckTask != null ? taxi._flightDeckTask._flightDeck : null, true);
                SetAllowMovement(mc, true);
                SetHoldPosition(mc, false);
                mc.CommandPosition = e.Route[0];

                // ⚠ **到点判据不能太紧**（用户 2026-10-13："退到第一个转弯点就开始倒着车转圈圈，但是甲板图的线是对的"）——
                //   原来是 `距离 ≤ 1.5 m` 就换点：倒车时物理层是"**尾巴朝目标**"那套自驾，
                //   目标点落到机身底下（1.5 m ≈ 站到机腹里）后它收敛不了，就绕着那个点原地画圈。
                //   照**前进那条**的口径放宽（`Advance` 中间航点用 `FinishThreshold`≈5 m、最后一点 1 m）：
                //   中间段给 6 m、最后回到出发点那一小段给 2.5 m（停准一点，但也不至于追不上）。
                // ★★ **倒车全程把高度压回出发那一刻**（用户 2026-10-16："升降机上的仍然会抬高，甲板也会抬高，
                //   但是到位之后会瞬移下去"）—— 之前只在**到位**时压一次 ⇒ 途中一路抬高、到位"啪"一下掉下来。
                //   甲板是平的，出发时那个 Y 就是对的；**每帧**压住就既不会抬高、也不会有瞬移。
                //
                // ★ **出发点在升降机上时也要压**（用户 2026-10-17："倒车回升降机仍然浮空"，日志实测
                //   本机 Y 比出发点高 0.7 m）：以前只要 `TaxiOriginZone == Elevator` 就整个跳过 ——
                //   但倒车过程中 `DeckOpsElevatorOps.Detach` 已经把飞机**摘回舰体坐标系**
                //   （日志里父级就是舰体 root），此时它和甲板位完全一样，该按出发点 Y 压住。
                //   只有**真的还挂在平台下**（父级不是舰体）时才跳过 —— 那才是平台坐标系，不能乱写。
                if (!OnElevatorPlatform(veh, e.Deck))
                {
                    try
                    {
                        var lp0 = veh.transform.localPosition;
                        if (Mathf.Abs(lp0.y - e.TaxiOrigin.y) > 0.0005f)
                            veh.transform.localPosition = new Vector3(lp0.x, e.TaxiOrigin.y, lp0.z);
                    }
                    catch { /* 忽略 */ }
                }
                // 诊断（每次倒车只报一次）：万一还是抬，这一行直接说明是谁拽的（本机/出发点/目标点的 Y + 父级）。
                if (!e.ReverseYLogged)
                {
                    try
                    {
                        float dy = veh.transform.localPosition.y - e.TaxiOrigin.y;
                        if (Mathf.Abs(dy) > 0.010f)
                        {
                            e.ReverseYLogged = true;
                            FlightDeckOpsDebug.Warn("FlightDeckOps: " + e.DisplayName + " 倒车中高度异常：本机Y="
                                + veh.transform.localPosition.y.ToString("0.####") + " 出发点Y=" + e.TaxiOrigin.y.ToString("0.####")
                                + " 目标点Y=" + e.Route[0].y.ToString("0.####")
                                + " 父级=" + (veh.transform.parent != null ? veh.transform.parent.name : "-")
                                + "（差 " + (dy / 0.0148809375f).ToString("0.#") + " m）");
                        }
                    }
                    catch { /* 忽略 */ }
                }

                float arrive = (e.Route.Count == 1 ? 2.5f : 6f);
                float dist = (veh.transform.localPosition - e.Route[0]).magnitude * UnitToMeter;
                bool reached = dist <= arrive || mc.PositionErrorMagnitude * UnitToMeter <= arrive;

                // 兜底一：**已经退过这个点**也算到（越过判定）—— 看"我相对这个点、在不在下一段的前方"，
                // 免得宽半径下冲过头之后又倒回去找它。
                if (!reached && e.Route.Count > 1)
                {
                    var legDir = e.Route[1] - e.Route[0];
                    if (legDir.sqrMagnitude > 1e-8f
                        && Vector3.Dot(veh.transform.localPosition - e.Route[0], legDir) > 0f) reached = true;
                }
                // 兜底二：看门狗 —— 这一段磨太久了（多半又在绕圈）就别耗着，丢点走下一段
                if (!reached)
                {
                    e.ReverseLegTime += GameTime.fixedDeltaTime;
                    if (e.ReverseLegTime > 20f)
                    {
                        FlightDeckOpsDebug.Warn("FlightDeckOps: " + e.DisplayName + " 倒车在这一段磨了 "
                            + e.ReverseLegTime.ToString("0") + "s（距目标 " + dist.ToString("0.#")
                            + " m）→ 丢掉这个点继续退（剩余 " + (e.Route.Count - 1) + " 段）");
                        reached = true;
                    }
                }

                if (reached)
                {
                    e.ReverseLegTime = 0f;
                    e.Route.RemoveAt(0);
                    if (e.Route.Count == 0) FinishReverse(e);
                }
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: 倒车回出发点异常: " + ex.Message);
                FinishReverse(e);
            }
        }

        /// <summary>
        /// 退到出发点了：**把"在哪"的账还原成出发那一刻**（`TaxiOriginSection/Zone/Phase/Features`），
        /// 于是这架又像刚下达指令前那样停在出发点等命令（不还原的话，再下指令会因为
        /// `CurrentPoint` 解析不出来而被"未找到当前位置"拒掉）。
        /// </summary>
        /// <summary>
        /// 这架现在是不是**挂在升降机平台下**（父级不是母舰本体）。
        /// 倒车/滑行用的是舰体坐标；只有真挂在平台上时才不能按舰体 Y 去压高度
        /// （平台坐标系与舰体不同）。倒车途中被 `Detach` 回舰体后，就该按出发点 Y 压住。
        /// </summary>
        private static bool OnElevatorPlatform(ObjectBase veh, FlightDeck deck)
        {
            try
            {
                if (veh == null) return false;
                var baseT = deck != null && deck._baseObject != null ? deck._baseObject.transform : null;
                if (baseT == null) return false;
                return veh.transform.parent != null && veh.transform.parent != baseT;
            }
            catch { return false; }
        }

        private static void FinishReverse(DeckOpsAircraft e)
        {
            try
            {
                if (e == null) return;

                // ★★ **把"倒车模式"在物理层也关掉**（用户 2026-10-16："倒车回的飞机，下次指派时依旧倒车前进"）：
                //   `ReverseStep` 每帧都 `SetBackTaxi(mc, true)` ＋ 关掉避碰（倒车是精确动作），
                //   退回来了却只清了 `e.TaxiReversing` 这个**mod 侧**标记 ⇒ 物理层还停在"倒着开"，
                //   于**下一趟正常滑行**也会倒着走。这里两样都还原（避碰 / 倒车标志）。
                var mc = MotionOf(e.Vehicle);
                if (mc != null)
                {
                    try { DeckOpsDock.SetBackTaxi(mc, false); } catch { /* 忽略 */ }
                    try { DeckOpsDock.SetTrafficSeparation(mc, true); } catch { /* 忽略 */ }
                }

                // ★★ **出发点在升降机上 ⇒ 挂回平台**（用户 2026-10-16："倒车到点位之后，飞机坐标会变高"）：
                //   倒车过程中每帧 `DeckOpsElevatorOps.Detach`（把飞机从平台摘下来，免得被平台带着走），
                //   退回来不挂回去的话，飞机就留在**舰体坐标系**里 ⇒ 平台一动它不跟着、
                //   而且看着像"浮在平台上方"（坐标偏高）。挂回去并 `ResyncCommand` 对齐命令点。
                if (e.TaxiOriginZone == DeckOpsRole.Elevator && !string.IsNullOrEmpty(e.TaxiOriginSection))
                {
                    try
                    {
                        var el = DeckOpsElevatorOps.Find(e.Deck, e.TaxiOriginSection);
                        if (el != null && e.Vehicle != null)
                        {
                            DeckOpsElevatorOps.Attach(e.Vehicle, el);
                            ResyncCommand(mc, e.Vehicle.transform);
                        }
                    }
                    catch { /* 忽略 */ }
                }
                // ★ **甲板停机位那种（不挂平台）：把高度钉回出发那一刻**（用户 2026-10-16 实测"两种场合"都变高
                //   ⇒ 不只是平台挂载的问题）。只动 Y、X/Z 保持倒车后的实际位置；偏差超 ~13 cm 才动手，
                //   免得跟物理层每帧打架。（单位：1 m = 0.01488 u ⇒ 0.002 u ≈ 13 cm）
                else if (e.Vehicle != null && (e.TaxiOrigin.x != 0f || e.TaxiOrigin.y != 0f || e.TaxiOrigin.z != 0f))
                {
                    try
                    {
                        var lp = e.Vehicle.transform.localPosition;
                        if (Mathf.Abs(lp.y - e.TaxiOrigin.y) > 0.002f)
                            e.Vehicle.transform.localPosition = new Vector3(lp.x, e.TaxiOrigin.y, lp.z);
                    }
                    catch { /* 忽略 */ }
                }

                e.TaxiReversing = false;
                e.TaxiPaused = false;
                e.ReverseLegTime = 0f;
                e.Route.Clear();
                e.Trail.Clear();
                e.Turning = false; e.Docking = false; e.DockActive = false;
                e.TurnDir = 0f; e.TurnHold = 0f;
                e.SeatHeading = float.NaN;              // 让 Hold 按当前朝向钉住
                e.SeatPitch = float.NaN;
                e.SeatRoll = float.NaN;
                e.StuckTime = 0f;

                e.CurrentSection = e.TaxiOriginSection;
                e.CurrentZone = e.TaxiOriginZone;
                e.CurrentSpotFeatures = e.TaxiOriginFeatures;
                e.Phase = e.TaxiOriginPhase;
                e.LastTickPhase = e.Phase;
                e.TargetSection = "";
                e.TargetZone = DeckOpsRole.None;
                e.TargetSpotFeatures = DeckOpsFeature.None;
                e.ElevatorTargetSection = "";
                e.ElevatorSlot = -1;
                e.LoadoutSelectable = false;
                e.Job = DeckOpsSpotJob.None;

                FlightDeckOpsDebug.Info("FlightDeckOps: " + DeckOpsUiText.Fill("MsgBackDone",
                    "${Name} 已倒车回到出发点${Sec}", "${Name}: back at the origin${Sec}",
                    "Name", e.DisplayName,
                    "Sec", string.IsNullOrEmpty(e.CurrentSection) ? "" : " " + e.CurrentSection));
            }
            catch { /* 忽略 */ }
        }

        /// <summary>从飞机对象取那个物理运动控制器（`Aircraft`/`Helicopter` 各一个；取不到返回 null）。</summary>
        internal static MotionController MotionOf(ObjectBase ob)
        {
            try
            {
                if (ob is Aircraft a) return a.Motioncontroller;
                if (ob is Helicopter h) return h.Motioncontroller;
            }
            catch { /* 忽略 */ }
            return null;
        }

        /// <summary>这架在途的目标名字（只给状态栏/日志读，不刷错误日志）。</summary>
        private static string TargetName(DeckOpsAircraft e)
        {
            try
            {
                if (e == null) return "";
                if (!string.IsNullOrEmpty(e.TargetSection)) return e.TargetSection;
                return DeckOpsZones.ZoneName(e.TargetZone);
            }
            catch { return ""; }
        }

        /// <summary>拒绝一条指令：Warn 一句具体原因并返回 false（与 `DeckOpsZones.Reject` 同一套口径）。</summary>
        private static bool Reject(string key, string cn, string en, params string[] kv)
        {
            try { FlightDeckOpsDebug.Warn("FlightDeckOps: " + DeckOpsUiText.Fill(key, cn, en, kv)); }
            catch { /* 忽略 */ }
            return false;
        }

    }

    /// <summary>
    /// 存档时把"**正在滑行**"的飞机**退回出发点**（用户 2026-10-16："存档操作是否有标记？如果有，
    /// 请在存档时，将正在滑行的飞机记录返回到出发点"）。
    ///
    /// 为什么必须做（读档会乱跑的原因）：滑行是 mod 用**内存里的 Route** 驱动的，而原版那条
    /// `Taxi._waypoints` 早被 mod 清空（`DeckOpsMove.ClearVanillaLaunchState`）—— 存档里于是留下
    /// "一架路点为空的 Taxi"。读档后 mod 的表（`ConditionalWeakTable`）已丢、Taxi Prefix 只好放行原版，
    /// 原版一看 `Taxi.IsFinished => _waypoints.Count == 0` 就判"滑完了"，状态机顺着往下推
    /// （出库链直冲 `AlignAtElevator → EmbarkElevator`，正是 2026-10-10 报过的"还是会直接往升降机扯"）。
    ///
    /// 办法：**存档前**把这架飞机退回到它这趟滑行的出发点 —— `BeginTrip` 早把 `TaxiOrigin` /
    /// `TaxiOriginSection/Zone/Features/Phase` 记好了，直接拿来用；`SaveLoadManager.SaveGame` 是
    /// **同步**的（写盘完才返回），所以**写完立刻原样恢复** ⇒ 玩家看不到任何跳动、游戏里也毫无变化，
    /// 只有存档内容变成了"飞机停在出发点"。
    /// </summary>
    internal static class DeckOpsSaveRollback
    {
        private sealed class Item
        {
            public DeckOpsAircraft E;
            public Vector3 LocalPos;
            public Quaternion LocalRot;
            public DeckOpsPhase Phase;
            public string Section;
            public DeckOpsRole Zone;
            public DeckOpsFeature Features;
            public string TargetSection;
            public DeckOpsRole TargetZone;
        }

        private static readonly List<Item> Stash = new List<Item>();

        /// <summary>存档前：把滑行中的飞机退回出发点（其余飞机不动）。</summary>
        internal static void Rollback()
        {
            try
            {
                Stash.Clear();
                var list = FlightDeckOpsRuntime.Snapshot();
                for (int i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    if (e == null || e.Vehicle == null) continue;
                    if (!DeckOpsMove.IsTaxiPhase(e.Phase)) continue;      // 只有"正在滑行"的才退回
                    var t = e.Vehicle.transform;
                    if (t == null) continue;

                    Stash.Add(new Item
                    {
                        E = e,
                        LocalPos = t.localPosition,
                        LocalRot = t.localRotation,
                        Phase = e.Phase,
                        Section = e.CurrentSection,
                        Zone = e.CurrentZone,
                        Features = e.CurrentSpotFeatures,
                        TargetSection = e.TargetSection,
                        TargetZone = e.TargetZone,
                    });

                    t.localPosition = e.TaxiOrigin;                       // 舰体系局部坐标，与 Route/Trail 同一套
                    e.Phase = e.TaxiOriginPhase;                          // 相位退回"开动之前"
                    e.CurrentSection = e.TaxiOriginSection;
                    e.CurrentZone = e.TaxiOriginZone;
                    e.CurrentSpotFeatures = e.TaxiOriginFeatures;
                    e.TargetSection = "";
                    e.TargetZone = DeckOpsRole.None;

                    FlightDeckOpsDebug.Info("FlightDeckOps: 存档：把滑行中的 " + e.DisplayName + " 退回出发点（"
                        + (string.IsNullOrEmpty(e.TaxiOriginSection) ? "?" : e.TaxiOriginSection) + "）");
                }
            }
            catch (Exception ex) { FlightDeckOpsDebug.Warn("FlightDeckOps: 存档回退异常: " + ex.Message); }
        }

        /// <summary>存档写完：把刚才挪的东西**原样恢复**（游戏内无感）。</summary>
        internal static void Restore()
        {
            try
            {
                for (int i = 0; i < Stash.Count; i++)
                {
                    var it = Stash[i];
                    var e = it.E;
                    var t = (e != null && e.Vehicle != null) ? e.Vehicle.transform : null;
                    if (t == null) continue;
                    t.localPosition = it.LocalPos;
                    t.localRotation = it.LocalRot;
                    e.Phase = it.Phase;
                    e.CurrentSection = it.Section;
                    e.CurrentZone = it.Zone;
                    e.CurrentSpotFeatures = it.Features;
                    e.TargetSection = it.TargetSection;
                    e.TargetZone = it.TargetZone;
                }
            }
            catch (Exception ex) { FlightDeckOpsDebug.Warn("FlightDeckOps: 存档恢复异常: " + ex.Message); }
            finally { Stash.Clear(); }
        }
    }

    /// <summary>钩住原版的存档入口（同步方法，Prefix/Postfix 一前一后把飞机"退回去再放回来"）。</summary>
    [HarmonyPatch(typeof(SaveLoadManager), nameof(SaveLoadManager.SaveGame))]
    internal static class DeckOpsSaveRollbackPatch
    {
        [HarmonyPrefix]
        private static void Prefix() { DeckOpsSaveRollback.Rollback(); }

        [HarmonyPostfix]
        private static void Postfix() { DeckOpsSaveRollback.Restore(); }
    }
}
