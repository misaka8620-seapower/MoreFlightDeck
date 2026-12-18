using System;
using System.Linq;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// 区调度：玩家把飞机派到加油区 / 整备区 / 仅存放区 / 起飞位，以及到区后的作业启动。
    ///
    /// 四个可停靠的"家"（步骤2）：
    ///   升降机（OnElevator，飞机刚升上来）→ 加油区 / 整备区 / 仅存放区，四者**两两可互转**。
    ///   整备区与加油区同时也能当存放位用（停着不动即可）。
    ///
    /// 起飞（步骤3）：油量 ≥ cfg.LaunchFuelThreshold 才能派往起飞位；
    ///   到点后把控制权交还**原版** LaunchTask 的 TaxiToLaunchPoint → OffsetAtLaunchPoint
    ///   → PreFlightAnim → PlaneTakeOff（弹射/滑跑数据全部走原版）。
    /// </summary>
    internal static class DeckOpsZones
    {
        /// <summary>
        /// **最近一次成功指令附带的说明**（面板把它接在"已下达 X"后面显示）。
        /// 目前只有一种：「当前点位已经是${Zone}（就地开工）」—— 见 `AssignZone` 里"已经停在带这项功能的
        /// 位置上"那条（用户 2026-10-13 要求给这个提示）。
        /// </summary>
        public static string LastNote = "";
        private static readonly List<DeckOpsAircraft> Scratch = new List<DeckOpsAircraft>();

        /// <summary>当前剩余油量比例（0..1）。**直升机也认**（走 `DeckOpsFuel.TryGet` 的统一取值）。</summary>
        public static float FuelFraction(DeckOpsAircraft e)
        {
            try { return e != null ? DeckOpsFuel.Fraction(e.Vehicle) : 0f; }
            catch { return 0f; }
        }

        // ------------------------------------------------------------------
        //  玩家指令
        // ------------------------------------------------------------------

        /// <summary>派往某个作业区（**允许"就地开工"**：已经停在该功能的位子上就直接开工）。返回是否成功受理。</summary>
        public static bool AssignZone(DeckOpsAircraft e, DeckOpsRole role) { return AssignZone(e, role, true); }

        /// <summary>「去加油位」：已经停在带加油功能的位子上 → **拒绝**（用户 2026-10-13）。</summary>
        public static bool GoToFueling(DeckOpsAircraft e) { return AssignZone(e, DeckOpsRole.Fueling, false); }

        /// <summary>「去整备位」：已经停在带整备功能的位子上 → **拒绝**（用户 2026-10-13）。</summary>
        public static bool GoToRearming(DeckOpsAircraft e) { return AssignZone(e, DeckOpsRole.Rearming, false); }

        /// <summary>
        /// 「去升降机」（用户 2026-10-13）：**自动挑一台最近的可用升降机**（还有本机型能占的空存放位、
        /// 没被互斥点位挡着、也没被"正在进场降落的那架"预定），再走 `SendToElevator` 那条链
        /// （分配位次 → 规划滑行路线 → 开上平台就位）。人在升降机上 → 拒绝（与「去…位」同一套语义）。
        ///
        /// ⚠ 不复用 `AssignZone`：那条走的是"停机位 + 作业"那套（到位后按 `TargetZone` 开工），
        ///   而升降机的到位要**登记位次 + 挂到平台上**（`OnArrivedAtZone` 的 Elevator 分支读
        ///   `ElevatorTargetSection`/`ElevatorSlot`，那两个字段只有 `SendToElevator` 会写）。
        /// </summary>
        public static bool GoToElevator(DeckOpsAircraft e)
        {
            try
            {
                LastNote = "";
                if (e == null || e.Deck == null)
                    return Reject("MsgRejNoUnit", "指令被拒绝：未找到该飞机或甲板", "rejected: no such aircraft/deck");
                if (!e.CanAcceptOrders)
                    return Reject("MsgRejBlocked", "${Name} 指令被拒绝：${Why}", "${Name}: rejected — ${Why}",
                                  "Name", e.DisplayName, "Why", e.OrderBlockReason);
                // 已经在升降机上 → 拒绝并说明（照「去整备位/去加油位」那两颗：想做"回收"请用「回收进机库」）
                if (e.Phase == DeckOpsPhase.OnElevator || e.CurrentZone == DeckOpsRole.Elevator)
                    return Reject("MsgAlreadyHere", "${Name} 已在${Zone}（${Sec}），无需移动",
                        "${Name} already at ${Zone} (${Sec}) — no move needed",
                        "Name", e.DisplayName, "Zone", ZoneName(DeckOpsRole.Elevator),
                        "Sec", string.IsNullOrEmpty(e.CurrentSection)
                               ? DeckOpsUiText.T("MsgHere", "当前位置", "current spot") : e.CurrentSection);

                string section = FindFreeElevator(e.Deck, e);
                if (string.IsNullOrEmpty(section))
                {
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejNoFree",
                        "${Name} 无空闲${Zone}，指令已忽略", "${Name}: no free ${Zone} — order ignored",
                        "Name", e.DisplayName, "Zone", ZoneName(DeckOpsRole.Elevator)));
                    return false;
                }
                return DeckOpsLanding.SendToElevator(e, section);
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejOpEx", "${Op} 执行异常：", "${Op} failed:", "Op", "GoToElevator") + ex);
                return false;
            }
        }

        /// <summary>
        /// 派往某个作业区。返回是否成功受理。
        /// <paramref name="allowInPlace"/>：**已经停在一个带这项功能的位子上**时怎么办 ——
        ///   true（「加油」/「整备」两颗按钮）＝**就地开工**；false（「去加油位」/「去整备位」两颗）
        ///   ＝**拒绝并说明"已经在${Zone}，无需移动"**（用户 2026-10-13："如果当前就在对应位置上，应该拒绝并说明原因"）。
        /// </summary>
        public static bool AssignZone(DeckOpsAircraft e, DeckOpsRole role, bool allowInPlace)
        {
            try
            {
                LastNote = "";
                if (e == null || e.Deck == null) return Reject("MsgRejNoUnit", "指令被拒绝：未找到该飞机或甲板", "rejected: no such aircraft/deck");
                if (!e.CanAcceptOrders)
                    return Reject("MsgRejBlocked", "${Name} 指令被拒绝：${Why}", "${Name}: rejected — ${Why}",
                                  "Name", e.DisplayName, "Why", e.OrderBlockReason);
                if (role != DeckOpsRole.Fueling && role != DeckOpsRole.Rearming && role != DeckOpsRole.Parking)
                    return Reject("MsgRejNoTarget", "指令被拒绝：目标区域类型不符", "rejected: wrong target zone kind");

                // 已经停在一个**带这项功能**的位子上 → 就地开始作业，不算被拒。
                // 判定用**位子的功能位标**，不是 `CurrentZone`：一个位子可以同时是 存放+加油+整备，
                // 而 CurrentZone 只记着"来的时候那件事"—— 用户 2026-10-10 报的
                // "人在加油/整备点、整备完再点加油，仍提示目标就是当前点位" 就是这里只比了 CurrentZone。
                if (e.IsParked && SpotSupports(e, role))
                {
                    // ★ **「去…位」这两颗：已经在对应位子上 → 直接拒 + 说明原因**（用户 2026-10-13："如果
                    //   当前就在对应位置上，应该拒绝并说明原因"）。以前这条会**静默就地开工**（返回成功），
                    //   玩家看到"已下达前往整备位"却什么都没动，以为是新派了一趟。
                    //   想做那件事请用「加油」/「整备」那两颗（`allowInPlace` 那条路）。
                    if (!allowInPlace)
                        return Reject("MsgAlreadyHere", "${Name} 已在${Zone}（${Sec}），无需移动",
                            "${Name} already at ${Zone} (${Sec}) — no move needed",
                            "Name", e.DisplayName, "Zone", ZoneName(role),
                            "Sec", string.IsNullOrEmpty(e.CurrentSection)
                                   ? DeckOpsUiText.T("MsgHere", "当前位置", "current spot") : e.CurrentSection);

                    // —— 以下是「加油」/「整备」这两颗按钮走的"就地开工" ——
                    if (role == DeckOpsRole.Fueling) { e.Job = DeckOpsSpotJob.Fuel; DeckOpsFuel.Begin(e); return true; }
                    if (role == DeckOpsRole.Rearming)
                    {
                        // ★ **整备互斥在这一步就拒**（用户 2026-10-11："整备互斥的机位，我确实看到没有整备时间
                        //   在走了，但是底下的命令显示的成功，机翼也展开了"）：
                        //   互斥原来只在 `DeckOpsService.Tick` 里**静默**挡着 —— 命令照样返回成功、
                        //   `OnLoadoutChosen` 还把**机翼展开了**（它按 `Job == Service` 判断要不要展翼，
                        //   而 `Job` 是在这行之后才设的）。先查互斥，被挡就**当场拒**：
                        //   `Job` 不动、机翼不动，面板显示"整备被拒绝 → …：X 正在整备（整备互斥）"。
                        var busySvc = ServicingBlocker(e.Deck, e.CurrentSection, e);
                        if (busySvc != null)
                        {
                            // " 正在整备（整备互斥），等它挂完再来" 用 `Fill` 拆开（${Who} 要插在中间）
                            FlightDeckOpsDebug.Warn("FlightDeckOps: " + e.DisplayName
                                + DeckOpsUiText.Fill("MsgSvcBusy", "${Who} 正在整备，待其完成后重试",
                                                     "${Who} is servicing (exclusive) — wait until it finishes",
                                                     "Who", busySvc.DisplayName));
                            return false;
                        }
                        // ★ 弹药不够也**当场拒**（同上：别"命令成功、其实装不上"）——口径照
                        //   原版 `CanLaunchVehicle`，按"净变化"算（换装会先退掉账上那套）。
                        string lack;
                        var wantLo = DeckOpsRearm.ResolveLoadout(e);
                        if (!DeckOpsRearm.CanAfford(e, e.Deck, wantLo, out lack))
                        {
                            FlightDeckOpsDebug.Warn("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejAmmo",
                                "${Name} 指令被拒绝：${Why}${Tail}", "${Name}: rejected — ${Why}${Tail}",
                                "Name", e.DisplayName, "Why", lack,
                                "Tail", DeckOpsUiText.T("MsgAmmoShort", "，无法换装该挂载", " — cannot fit this loadout")));
                            return false;
                        }
                        e.Job = DeckOpsSpotJob.Service; DeckOpsService.OnLoadoutChosen(e); return true;
                    }
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejAlready",
                        "${Name} 已在 ${Sec}，无需移动", "${Name}: already at ${Sec} — no move needed",
                        "Name", e.DisplayName, "Sec", e.CurrentSection));
                    return true;
                }

                string section = FindFreeSpot(e.Deck, role, e);
                if (string.IsNullOrEmpty(section))
                {
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejNoFree",
                        "${Name} 无空闲${Zone}，指令已忽略", "${Name}: no free ${Zone} — order ignored",
                        "Name", e.DisplayName, "Zone", ZoneName(role)));
                    return false;
                }

                var from = DeckOpsMove.CurrentPoint(e);
                var to = DeckOpsMove.ResolvePoint(e.Deck, section);
                if (from == null || to == null)
                {
                    return Reject("MsgRejNoPoints", "${Name} 未找到起讫点：${From} → ${To}",
                        "${Name}: start/end point not found (${From} -> ${To})",
                        "Name", e.DisplayName, "From", e.CurrentSection, "To", section);
                }
                // 目标就是脚下这个点 —— 只要能做这件事，就**就地开始**，不再当"被拒绝"。
                // 用户 2026-10-10 报"同位置加油仍然被拒绝"：FindFreeSpot 排除了自己之后，
                // 挑中的往往还是脚下这一点（唯一的加油位）→ from==to → 旧代码直接 Warn 拒绝。
                if (ReferenceEquals(from, to))
                {
                    if (role == DeckOpsRole.Fueling) { e.Job = DeckOpsSpotJob.Fuel; DeckOpsFuel.Begin(e); return true; }
                    if (role == DeckOpsRole.Rearming) { e.Job = DeckOpsSpotJob.Service; DeckOpsService.OnLoadoutChosen(e); return true; }
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejAlready",
                        "${Name} 已在 ${Sec}，无需移动", "${Name}: already at ${Sec} — no move needed",
                        "Name", e.DisplayName,
                        "Sec", string.IsNullOrEmpty(e.CurrentSection) ? DeckOpsUiText.T("MsgHere", "当前位置", "current spot") : e.CurrentSection));
                    return true;
                }
                // **互斥点位**（`DeckOpsBlocks=` 显式声明，像原版 `BlocksLaunchPoints` 那样）：被占就拒
                // 注：`DeckOpsBlocks` 是**整备互斥**（用户 2026-10-11："是一个正在整备时，另一个位置不能**开始整备**，
                // 不是不能**进**"）—— 它**不挡进入**，只在 `DeckOpsService.Tick` 里挡"开始整备"，所以这里不查。
                // ★ 与**起飞位/降落位**互斥时看**那个点位的开关**（开着就占着，跟有没有飞机无关）
                string blkOpen = BlockedByOpenPoint(e.Deck, section);
                if (!string.IsNullOrEmpty(blkOpen))
                { return Reject("MsgRejOpenPoint", "${Name} 指令被拒绝：${Sec} 与启用中的位置 ${Other} 相互冲突",
                      "${Name}: rejected — ${Sec} conflicts with the OPEN point ${Other} (switch that point off to use this one)",
                      "Name", e.DisplayName, "Sec", section, "Other", blkOpen); }
                // ★ **升降机正被使用**时（含"停在升降机上"），与它互斥的点位不能用（用户 2026-10-12）
                string blkEl = BlockedByBusyElevator(e.Deck, section);
                if (!string.IsNullOrEmpty(blkEl))
                { return Reject("MsgRejBusyElev", "${Name} 指令被拒绝：${Sec} 与使用中的升降机 ${Other} 相互冲突",
                      "${Name}: rejected — ${Sec} conflicts with elevator ${Other} while in use (wait until it is clear)",
                      "Name", e.DisplayName, "Sec", section, "Other", blkEl); }
                // **单向排斥**（`DeckOpsBlockedBy=`）：被挡路的点上有飞机 ⇒ 进不去（目标）／出不来（当前位子）
                var rbT = RouteBlockedBy(e.Deck, section, e);
                if (rbT != null)
                { return Reject("MsgRejBlockedBy", "${Name} 指令被拒绝：${Sec} 被 ${Other} 阻挡",
                      "${Name}: rejected — ${Sec} is blocked by ${Other} (DeckOpsBlockedBy) — wait until it clears",
                      "Name", e.DisplayName, "Sec", section, "Other", rbT.DisplayName); }
                var rbF = RouteBlockedBy(e.Deck, e.CurrentSection, e);
                if (rbF != null)
                { return Reject("MsgRejBlockedOut", "${Name} 指令被拒绝：当前位置 ${Sec} 被 ${Other} 阻挡，无法驶出",
                      "${Name}: rejected — current spot ${Sec} is blocked by ${Other} (DeckOpsBlockedBy) — cannot get out",
                      "Name", e.DisplayName, "Sec", e.CurrentSection, "Other", rbF.DisplayName); }

                // 出发侧：停位配了推出点时，**路由从推出点那个节点算**（停位点常常没有出边）
                var fromDock = DeckOpsDock.Read(e.Deck, e.CurrentSection);
                var routeFrom = from;
                if (fromDock.Has)
                {
                    var anchor = DeckOpsMove.NodeAtPushOut(e.Deck, fromDock.PushOut);
                    if (anchor != null && !ReferenceEquals(anchor, from)) routeFrom = anchor;
                }
                var route = DeckOpsMove.BuildRoute(e.Deck, routeFrom, to);
                if (route.Count == 0)
                {
                    return Reject("MsgRejNoRouteZone", "${Name} 到${Zone}（${Sec}）无可用滑行路线，请检查该位置配置",
                        "${Name}: no taxi route to ${Zone} (${Sec}) — check TaxiPath",
                        "Name", e.DisplayName, "Zone", ZoneName(role), "Sec", section);
                }
                // ★ **降落区净空**（用户 2026-10-11）：有飞机正在降落时，别把路线开进那块降落区
                {
                    var lz = DeckOpsClearZone.RouteEnters(e.Deck, e, route);
                    if (lz != null)
                        return Reject("MsgRejHeading", "${Name} 指令被拒绝：${Sec}${Why}",
                            "${Name}: rejected — ${Sec}${Why}",
                            "Name", e.DisplayName, "Sec", section, "Why", DeckOpsClearZone.Reason(lz));
                }
                if (!ReferenceEquals(routeFrom, from) && (fromDock.PushOut - from._position).magnitude > 0.01f
                    && (route[0] - fromDock.PushOut).magnitude > 0.01f)
                {
                    route.Insert(0, fromDock.PushOut);
                    FlightDeckOpsDebug.Diag("FlightDeckOps: " + e.DisplayName + " 从 " + e.CurrentSection
                        + " 先正向滑到推出/回收点");
                }

                /* 到达侧：目标分区点配了推出点 → 路线终点改到推出点，到了再倒车进位 */
                var toDock = DeckOpsDock.Read(e.Deck, section);
                e.DockActive = false; e.Docking = false; e.DockRotation = 0f;
                if (toDock.Has)
                {
                    e.DockSpot = toDock.Spot;
                    e.DockRotation = toDock.Rotation;
                    e.DockPushOut = toDock.PushOut;
                    e.DockActive = true;
                    if (route.Count > 0) route[route.Count - 1] = toDock.PushOut;
                    DeckOpsMove.TrimDuplicateTail(route);
                    FlightDeckOpsDebug.Diag("FlightDeckOps: " + e.DisplayName + " 目标 " + section
                        + " 配了推出点，将倒车进位（航向 " + toDock.Rotation.ToString("0") + "°）");
                }

                e.Route.Clear();
                e.Route.AddRange(route);
                e.RouteIndex = 0;
                DeckOpsLanding.ReleaseLandingHold(e);
                e.TargetZone = role;
                e.TargetSection = section;
                e.TargetSpotFeatures = DeckOpsRegistry.FeatureOf(e.Deck, section);   // 位子功能（可组合）
                // 记下这趟要做哪件（加油/整备互斥；也是"是否必须展翼"的判据，见 DeckOpsWings.MustExtend）
                e.Job = role == DeckOpsRole.Fueling ? DeckOpsSpotJob.Fuel
                       : role == DeckOpsRole.Rearming ? DeckOpsSpotJob.Service
                       : DeckOpsSpotJob.None;
                e.Phase = DeckOpsPhase.MovingToZone;
                e.CurrentZone = DeckOpsRole.None;
                e.CurrentSection = "";
                e.LoadoutSelectable = (e.TargetSpotFeatures & DeckOpsFeature.Rearming) != 0;   // 目标位能整备 → 在途即可选挂载
                e.HoldingNow = false;

                FlightDeckOpsDebug.Info("FlightDeckOps: " + DeckOpsUiText.Fill("MsgOpDispatchZone",
                    "${Name} 派往${Zone}（${Sec}），经 ${N} 个路径点", "${Name}: heading to ${Zone} (${Sec}), ${N} waypoints",
                    "Name", e.DisplayName, "Zone", ZoneName(role), "Sec", section, "N", route.Count.ToString()));
                return true;
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejOpEx", "${Op} 执行异常：", "${Op} failed:", "Op", "AssignZone") + ex);
                return false;
            }
        }

        /// <summary>去**指定段名**的分区点（存放位/加油位/整备位都行，按该点的功能位标判定）。</summary>
        /// <summary>飞机现在停的这个位子带不带这项功能（位子功能是位标，可以同时是 存放+加油+整备）。</summary>
        private static bool SpotSupports(DeckOpsAircraft e, DeckOpsRole role)
        {
            if (e == null || string.IsNullOrEmpty(e.CurrentSection)) return false;
            var f = DeckOpsRegistry.FeatureOf(e.Deck, e.CurrentSection);
            switch (role)
            {
                case DeckOpsRole.Fueling: return (f & DeckOpsFeature.Fueling) != 0;
                case DeckOpsRole.Rearming: return (f & DeckOpsFeature.Rearming) != 0;
                case DeckOpsRole.Parking: return (f & DeckOpsFeature.Parking) != 0;
                default: return false;
            }
        }

        /// <summary>
        /// 这个位子是不是被**"开着的"起飞位/降落位**挡着（用户 2026-10-11："当有存放位与起飞位互斥时，以**起飞位开关**状态为准，
        /// 起飞位为**开**则位置用不了"；2026-10-11 补："为降落位也加上起飞位那种开关，处理互斥与起飞位一样"）。
        /// 查 `DeckOpsBlocks` / `DeckOpsBlockedBy` 里提到的段名，凡是**起飞位或降落位且当前是"开"**的，就返回它的段名；
        /// 没有就返回 ""。注意这是**开关状态**说了算，跟那个点位上有没有飞机无关。
        /// </summary>
        public static string BlockedByOpenPoint(FlightDeck deck, string section)
        {
            if (string.IsNullOrEmpty(section)) return "";
            try
            {
                var prof = DeckOpsRegistry.GetOrCreate(deck);
                if (prof == null) return "";
                var mine = prof.BlocksOf(section);
                for (int i = 0; i < mine.Count; i++)
                    if (IsOpenPoint(deck, mine[i])) return mine[i];
                var dep = prof.BlockedByOf(section);
                for (int i = 0; i < dep.Count; i++)
                    if (IsOpenPoint(deck, dep[i])) return dep[i];
                // ★ **反向**：某起飞位段里声明了与 `section` 互斥、而且那个起飞位"开着" ⇒ 也算占位
                //   （用户 2026-10-12：互斥词条也写在 `[LaunchPointN]` 段一侧）
                foreach (var kv in prof.Blocks)
                {
                    if (kv.Key == null || string.Equals(kv.Key, section, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!IsOpenPoint(deck, kv.Key)) continue;
                    var names = kv.Value;
                    if (names == null) continue;
                    for (int i = 0; i < names.Count; i++)
                        if (string.Equals(names[i], section, StringComparison.OrdinalIgnoreCase)) return kv.Key;
                }
            }
            catch { /* 忽略 */ }
            return "";
        }

        /// <summary>
        /// **整备互斥**（用户 2026-10-11："当互斥对象在整备时，自身不能开始整备"）：
        /// 与 <paramref name="section"/> 互斥的点位（`DeckOpsBlocks` 双向 / `DeckOpsBlockedBy` 单向）上，
        /// 如果有飞机**正停在那儿并且正在整备**，就返回那架飞机（自己这边先别开工）。
        /// </summary>
        public static DeckOpsAircraft ServicingBlocker(FlightDeck deck, string section, DeckOpsAircraft self)
        {
            if (string.IsNullOrEmpty(section)) return null;
            try
            {
                var prof = DeckOpsRegistry.GetOrCreate(deck);
                if (prof == null) return null;
                var deps = new List<string>();
                // ① **整备互斥**（`DeckOpsServiceBlocks=`，用户 2026-10-16 拆出来的独立参数）：
                //    只挡"能不能开始整备"，**不挡**提前整备/初始停放摆机、不挡降落、不挡进出位。
                deps.AddRange(prof.ServiceBlocksOf(section));
                // ② 兼容旧数据：2026-10-11 那批"整备互斥"是写在 `DeckOpsBlocks`/`DeckOpsBlockedBy` 里的
                //    （那时两个概念共用一个键），老舰 ini 照旧生效，别一夜失效。
                deps.AddRange(prof.BlocksOf(section));
                deps.AddRange(prof.BlockedByOf(section));
                if (deps.Count == 0) return null;
                var list = FlightDeckOpsRuntime.Snapshot();
                for (int i = 0; i < list.Count; i++)
                {
                    var o = list[i];
                    if (o == null || ReferenceEquals(o, self)) continue;
                    if (deck != null && o.Deck != null && !ReferenceEquals(o.Deck, deck)) continue;
                    if (string.IsNullOrEmpty(o.CurrentSection)) continue;        // 只看"真的停在那儿"的
                    bool dep = false;
                    for (int k = 0; k < deps.Count; k++)
                        if (string.Equals(deps[k], o.CurrentSection, StringComparison.OrdinalIgnoreCase)) { dep = true; break; }
                    // ★ **双向**（和占用互斥 `BlockedBy` 一个规矩）：对面那段只写了它自己那边也算
                    //   —— 否则"我列了它、它没列我"时，它那边可以照常开工，等于半个互斥（用户 2026-10-16
                    //   把整备互斥拆成独立键时一并补上）。
                    if (!dep)
                    {
                        var theirs = prof.ServiceBlocksOf(o.CurrentSection);
                        for (int k = 0; k < theirs.Count; k++)
                            if (string.Equals(theirs[k], section, StringComparison.OrdinalIgnoreCase)) { dep = true; break; }
                    }
                    if (!dep) continue;
                    // ★ 「正在整备」的判据**不能只看相位**（用户 2026-10-11："一个已经开始整备了，
                    //   另一个还能整备新的挂载"）：`Phase` 记的是"这架是**按哪件事派进来**的"
                    //   （见 `OnArrivedAtZone`，按 `CurrentZone` 定），而就地改令时 `AssignZone`
                    //   **只改 `Job`、不动 `Phase`** —— 在"存放+加油+整备"这种合并位子上，
                    //   按加油派进来的飞机（`Phase == AtFueling`）就地改点整备后，相位一直还是
                    //   `AtFueling`，用 `Phase == AtRearming` 判就**漏掉它** ⇒ 互斥形同虚设。
                    //
                    // ★★ 但**只看 `Job` 也不行**：用户 2026-10-11："**加油是允许的，只是不能整备挂载**" ——
                    //   互斥只挡整备这一件事，`Job == Fuel`（在给这架加油，`EffectiveJob` 也是 Fuel）
                    //   绝不能算"在整备"，否则会把对方的加油一起挡掉。
                    //
                    // 判据＝**这架此刻确实在做"整备"这件事**，而且这一轮还没挂完（`!LoadoutApplied`，
                    //   挂完挂载＝50% 就算完，跟面板"整备完成"同步）：
                    //     · `Job == Service`  —— 玩家点过整备（含"等你在上面选挂载"那段，与面板一致）；
                    //     · 或 `EffectiveJob == Service && ServiceDuration > 0` —— 相位推导的整备、计时已在跑。
                    if (o.LoadoutApplied) continue;
                    bool doingService = o.Job == DeckOpsSpotJob.Service
                                        || (o.EffectiveJob == DeckOpsSpotJob.Service && o.ServiceDuration > 0f);
                    if (doingService) return o;
                }
            }
            catch { /* 忽略 */ }
            return null;
        }

        /// <summary>
        /// 与 <paramref name="section"/> 互斥、而且**正被使用**的**升降机**段名（没有就返回 ""）。
        ///
        /// 用户 2026-10-12："加上升降机与其他点位互斥标记，升降机被使用时，不能使用另一个，
        /// 包括在升降机停机，反之同理" —— 升降机的"使用"＝那台梯上**停着**飞机、或**已有飞机正要去**
        /// （`SpotClaimedBy`；mod 把飞机停在升降机上时 `CurrentSection` 写的就是升降机段名，
        /// 见 `DeckOpsElevatorOps`），**跟那台梯是不是在动无关**。
        ///
        /// 只认**升降机**这一侧：普通的"点位↔点位"互斥仍按旧规矩（`DeckOpsBlocks` 只挡"开始整备"、
        /// 不挡进入），免得改动别的舰既有布局的行为。
        /// </summary>
        public static string BlockedByBusyElevator(FlightDeck deck, string section)
        {
            if (string.IsNullOrEmpty(section) || deck == null) return "";
            try
            {
                var prof = DeckOpsRegistry.GetOrCreate(deck);
                if (prof == null) return "";
                var deps = new List<string>();
                deps.AddRange(prof.BlocksOf(section));
                deps.AddRange(prof.BlockedByOf(section));
                for (int i = 0; i < deps.Count; i++)
                {
                    string dep = deps[i];
                    if (string.IsNullOrEmpty(dep)) continue;
                    if (!IsElevatorSection(deck, dep)) continue;          // 只看升降机那一侧
                    if (SpotClaimedBy(deck, dep, null) != null) return dep;
                }
            }
            catch { /* 忽略 */ }
            return "";
        }

        /// <summary>这个段名是不是本舰的升降机。</summary>
        private static bool IsElevatorSection(FlightDeck deck, string section)
        {
            try
            {
                if (deck == null || deck._elevators == null || string.IsNullOrEmpty(section)) return false;
                for (int i = 0; i < deck._elevators.Count; i++)
                {
                    var el = deck._elevators[i];
                    if (el != null && string.Equals(el._sectionName, section, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            catch { /* 忽略 */ }
            return false;
        }

        /// <summary>这个段名是不是**开着的起飞位 / 降落位**（开着的 ⇒ 占位）。</summary>
        private static bool IsOpenPoint(FlightDeck deck, string section)
        {
            try
            {
                if (deck == null || string.IsNullOrEmpty(section)) return false;
                // 起飞位
                if (deck._launchPoints != null)
                    for (int i = 0; i < deck._launchPoints.Count; i++)
                    {
                        var lp = deck._launchPoints[i];
                        if (lp == null || string.IsNullOrEmpty(lp._sectionName)) continue;
                        if (!string.Equals(lp._sectionName, section, StringComparison.OrdinalIgnoreCase)) continue;
                        return DeckOpsPointToggle.IsEnabled(deck, section);
                    }
                // 降落位（用户 2026-10-11："为降落位也加上起飞位那种开关，处理互斥与起飞位一样"）
                if (deck._recoveryPoints != null)
                    for (int i = 0; i < deck._recoveryPoints.Count; i++)
                    {
                        var rp = deck._recoveryPoints[i];
                        if (rp == null || string.IsNullOrEmpty(rp._sectionName)) continue;
                        if (!string.Equals(rp._sectionName, section, StringComparison.OrdinalIgnoreCase)) continue;
                        return DeckOpsPointToggle.IsEnabled(deck, section);
                    }
            }
            catch { /* 忽略 */ }
            return false;
        }

        /// <summary>
        /// **互斥点位**（用户 2026-10-11："我就是要让停机位能设置与什么互斥，像原版的起飞位3和降落点1互斥一样"）：
        /// 段里用 `DeckOpsBlocks=LaunchPoint3,RecoveryPoint1,…` **显式**声明"我和这些点位不能同时占用"
        /// （写法照原版的 `BlocksLaunchPoints` 那套，但 mod 这边是**双向**的：任意一端被占，另一端也不可用）。
        ///
        /// 返回"和 `section` 互斥、而且**已经被别人占着**"的那个位子上的人；没有就返回 null。
        /// </summary>
        public static DeckOpsAircraft BlockedBy(FlightDeck deck, string section, DeckOpsAircraft self)
        {
            if (string.IsNullOrEmpty(section)) return null;
            try
            {
                var prof = DeckOpsRegistry.GetOrCreate(deck);
                if (prof == null) return null;
                var mine = prof.BlocksOf(section);                     // 我挡住谁
                var list = FlightDeckOpsRuntime.Snapshot();
                for (int i = 0; i < list.Count; i++)
                {
                    var o = list[i];
                    if (o == null || ReferenceEquals(o, self)) continue;
                    if (deck != null && o.Deck != null && !ReferenceEquals(o.Deck, deck)) continue;
                    if (LeftDeck(o.Vehicle)) continue;                  // 已升空条目不参与甲板互斥
                    string os = !string.IsNullOrEmpty(o.CurrentSection) ? o.CurrentSection : o.TargetSection;
                    if (string.IsNullOrEmpty(os)) continue;
                    // ① 我挡住了它 / ② 它挡住了我 —— 只要它被占着就互斥
                    bool clash = (mine != null && mine.Contains(os))
                              || prof.BlocksOf(os).Contains(section);
                    if (clash) return o;
                }
            }
            catch { /* 忽略 */ }
            return null;
        }

        /// <summary>
        /// **原版互斥**（舰 ini 的 `BlocksLaunchPoints` / `BlocksRecoveryPoints` / `BlocksElevators`；
        /// 例：本舰 `[RecoveryPoint1] BlocksLaunchPoints=1,2,3,4,5,6,7`）里，与本点位互斥的位子
        /// **被占用**（停着 / 正要去）时返回那个段名。
        ///
        /// 与 <see cref="BlockedBy"/>（mod 自己的 `DeckOpsBlocks=` 词条）是**两套数据**：
        /// 开关起降位（`DeckOpsVanillaPanel.TogglePoint`）之前只查了后者 ⇒
        /// "与降落点互斥的起飞位/降落点上停着飞机，降落点照样打得开"（用户 2026-10-14：
        /// "降落点有被互斥的位被占用，应该也和起飞位一样无法打开"）。
        /// </summary>
        public static string BlockedByVanilla(FlightDeck deck, string section)
        {
            if (deck == null || string.IsNullOrEmpty(section)) return "";
            try
            {
                var me = DeckOpsMove.ResolvePoint(deck, section);
                if (me == null) return "";

                // ① **我挡住的点位被占** ⇒ 我不能开（原版 `IsBlockedByPoint` 的自检方向）
                string s = BusyOf(deck, me._blockedLaunchPoints);
                if (!string.IsNullOrEmpty(s)) return s;
                s = BusyOf(deck, me._blockedRecoveryPoints);
                if (!string.IsNullOrEmpty(s)) return s;
                s = BusyOf(deck, me._blockedElevators);
                if (!string.IsNullOrEmpty(s)) return s;

                // ② **挡住我的点位**（声明写在对方段里）被占 ⇒ 我也不能开
                return WhoBlocksMe(deck, section);
            }
            catch { return ""; }
        }

        /// <summary>这堆点位里第一个"被占用"的段名（没被占返回 ""）。</summary>
        private static string BusyOf(FlightDeck deck, IEnumerable<FlightDeckPoint> set)
        {
            if (set == null) return "";
            foreach (var q in set)
            {
                if (q == null || string.IsNullOrEmpty(q._sectionName)) continue;
                if (SpotClaimedBy(deck, q._sectionName, null) != null) return q._sectionName;
            }
            return "";
        }

        /// <summary>在本舰所有起飞位/降落点/升降机里，找"声明挡住 <paramref name="section"/> 且自己被占"的那一个。</summary>
        private static string WhoBlocksMe(FlightDeck deck, string section)
        {
            if (deck._recoveryPoints != null)
                foreach (var p in deck._recoveryPoints)
                {
                    if (p == null) continue;
                    if (!HasSection(p._blockedLaunchPoints, section) && !HasSection(p._blockedRecoveryPoints, section)
                        && !HasSection(p._blockedElevators, section)) continue;
                    if (SpotClaimedBy(deck, p._sectionName, null) != null) return p._sectionName;
                }
            if (deck._launchPoints != null)
                foreach (var p in deck._launchPoints)
                {
                    if (p == null) continue;
                    if (!HasSection(p._blockedLaunchPoints, section) && !HasSection(p._blockedRecoveryPoints, section)
                        && !HasSection(p._blockedElevators, section)) continue;
                    if (SpotClaimedBy(deck, p._sectionName, null) != null) return p._sectionName;
                }
            if (deck._elevators != null)
                foreach (var p in deck._elevators)
                {
                    if (p == null) continue;
                    if (!HasSection(p._blockedLaunchPoints, section) && !HasSection(p._blockedRecoveryPoints, section)
                        && !HasSection(p._blockedElevators, section)) continue;
                    if (SpotClaimedBy(deck, p._sectionName, null) != null) return p._sectionName;
                }
            return "";
        }

        private static bool HasSection(IEnumerable<FlightDeckPoint> set, string section)
        {
            if (set == null || string.IsNullOrEmpty(section)) return false;
            foreach (var q in set)
                if (q != null && string.Equals(q._sectionName, section, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>
        /// **单向排斥**（用户 2026-10-11："比如 P1 被 P2 挡住了路线，但是并没有重叠，所以 P1 要在 P2 为空时，
        /// 才能移动这个位置上的飞机，并且在 P2 为空时，这个点才能被指定为目标"）：
        /// `section` 段里写了 `DeckOpsBlockedBy=…` 的话，**只要那些点里有一个正被飞机占着**，
        /// 这个位子就"被堵死" —— 停在上面的飞机不能动，别人也不能把它当目标。
        /// 返回那个占着路的飞机（没人占路返回 null）。
        /// </summary>
        /// <summary>挡路快照的缓存（避免寻路时每条边都重算一遍）。</summary>
        private static HashSet<string> _blkNow;
        private static FlightDeck _blkDeck;
        private static float _blkAt;

        /// <summary>
        /// 这个段名**现在**是不是被别的飞机挡着（`DeckOpsBlockedBy` 单向排斥，口径同 `RouteBlockedBy`）——
        /// **路线规划用它把该路点绕开**（用户 2026-10-13："为滑行点添加被某点挡住功能（同存放位）。
        /// 如果触发，在选择路径时跳过这个路点"）。
        /// 结果按 0.2 s 缓存（一次 `BuildRoute` 会对上百条边问一遍，逐条重算太浪费）。
        /// </summary>
        public static bool IsBlockedNow(FlightDeck deck, string section)
        {
            try
            {
                if (deck == null || string.IsNullOrEmpty(section)) return false;
                if (!ReferenceEquals(_blkDeck, deck) || Time.unscaledTime - _blkAt > 0.2f)
                {
                    var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var prof = DeckOpsRegistry.GetOrCreate(deck);
                    if (prof != null)
                        foreach (var kv in prof.BlockedBy)
                            if (!string.IsNullOrEmpty(kv.Key) && RouteBlockedBy(deck, kv.Key, null) != null)
                                set.Add(kv.Key);
                    _blkNow = set; _blkDeck = deck; _blkAt = Time.unscaledTime;
                }
                return _blkNow != null && _blkNow.Contains(section);
            }
            catch { return false; }
        }

        public static DeckOpsAircraft RouteBlockedBy(FlightDeck deck, string section, DeckOpsAircraft self)
        {
            if (string.IsNullOrEmpty(section)) return null;
            try
            {
                var prof = DeckOpsRegistry.GetOrCreate(deck);
                if (prof == null) return null;
                var deps = prof.BlockedByOf(section);
                if (deps == null || deps.Count == 0) return null;
                for (int i = 0; i < deps.Count; i++)
                {
                    string dep = deps[i];
                    if (string.IsNullOrEmpty(dep)) continue;
                    // "这个点在用" = **停在那儿**或者**已经有飞机正要去**（`SpotClaimedBy` 两种都算）——
                    // 用户 2026-10-11："我也需要有飞机去 P2 时就锁定 P1"（先收紧成只看 `CurrentSection`，
                    // 随即撤回）。
                    var o = SpotClaimedBy(deck, dep, self);
                    if (o != null) return o;
                }
            }
            catch { /* 忽略 */ }
            return null;
        }

        /// <summary>
        /// 这个分区点现在**能不能被派进飞机**（自动脚本的"可用"判据）。
        /// ＝把派活那条路（`AssignToSection`）会拒的条件全算成"被占用"：已被别的飞机占/预定、
        /// 与**开着的**起飞/降落位或**正被使用的升降机**互斥、被 `DeckOpsBlockedBy` 挡住出路。
        /// 用户 2026-10-12："存放位如果因为互斥、被挡住等原因，也应该被自动脚本视为被占用"。
        /// </summary>
        public static bool SpotUsable(FlightDeck deck, string section, DeckOpsAircraft self)
        {
            if (string.IsNullOrEmpty(section)) return false;
            try
            {
                if (SpotClaimedBy(deck, section, self) != null) return false;
                if (!string.IsNullOrEmpty(BlockedByOpenPoint(deck, section))) return false;
                if (!string.IsNullOrEmpty(BlockedByBusyElevator(deck, section))) return false;
                if (RouteBlockedBy(deck, section, self) != null) return false;
            }
            catch { return false; }
            return true;
        }

        /// <summary>
        /// 这个位子是否已经被**别的飞机**占着 —— 停在那儿（CurrentSection），
        /// **或者目标就是它、还在路上**（TargetSection）。
        /// 用户 2026-10-10："应该为存放位加入已占用，当有飞机的目标为这个位时，应该拒绝其他飞机对这个点的指令。"
        /// 没人占返回 null。
        /// </summary>
        public static DeckOpsAircraft SpotClaimedBy(FlightDeck deck, string section, DeckOpsAircraft self)
        {
            if (string.IsNullOrEmpty(section)) return null;
            var list = FlightDeckOpsRuntime.Snapshot();
            for (int i = 0; i < list.Count; i++)
            {
                var o = list[i];
                if (o == null || ReferenceEquals(o, self)) continue;
                if (deck != null && o.Deck != null && !ReferenceEquals(o.Deck, deck)) continue;
                // ★ 已经升空/销毁的条目不算占位（用户 2026-10-19："一直点起飞一直飞不了，
                //   显示占用"）：起飞流程被接手/拆任务后，条目的 CurrentSection 可能残留
                //   在起飞位上，但飞机早就不在甲板了。
                if (LeftDeck(o.Vehicle)) continue;
                if (string.Equals(o.CurrentSection, section, StringComparison.OrdinalIgnoreCase)) return o;
                if (string.Equals(o.TargetSection, section, StringComparison.OrdinalIgnoreCase)) return o;
            }
            return null;
        }

        /// <summary>
        /// 飞机是否已经**离开甲板**（升空且不再挂在甲板/升降机下），或者已销毁。
        /// 这类占用者不能再挡着起飞位/降落位的占位判定。
        /// </summary>
        internal static bool LeftDeck(ObjectBase o)
        {
            if (o == null || o.IsDestroyed) return true;
            try
            {
                // 正在进近/降落的飞机虽然已经在空中，但仍然**占用降落点**
                // （`_incomingObjects` 本身就是"我要落在这个点"的登记）——不能清。
                if (o.isLanding) return false;
                if (o.transform.parent != null) return false;     // 仍挂在甲板/升降机下
                if (o is Aircraft a) return a._isInFlight;
                if (o is Helicopter h) return h._isInFlight;
            }
            catch { }
            return false;
        }

        /// <summary>
        /// **清理起飞位上的失效占用**（用户 2026-10-19："一直点起飞一直飞不了，显示占用"）。
        ///
        /// `LaunchPoint.IsOccupied`（原版 `Claim/Release`）和 `_incomingObjects`（`IsBusy`）
        /// 都靠原版甲板任务 Release/Remove。mod 接管起飞、拆掉原版任务之后，这些登记可能
        /// 永远不清 ⇒ 起飞位永久"被占用"，`PickLaunchPointCandidates` 一个都选不出来。
        /// 这里剔除**已销毁 / 已升空**的占用者。
        /// </summary>
        internal static void SanitizeLaunchPoint(LaunchPoint lp)
        {
            if (lp == null) return;
            SanitizePoint(lp);
            try
            {
                // 与我互斥的点（舰 ini 的 BlocksLaunchPoints / BlocksElevators / BlocksRecoveryPoints）
                // 里若只剩已升空的残留登记，`IsBlockedByPoint` 也会让起飞位永久不可用。
                if (lp._blockedElevators != null)
                    foreach (var p in lp._blockedElevators) SanitizePoint(p);
                if (lp._blockedLaunchPoints != null)
                    foreach (var p in lp._blockedLaunchPoints) SanitizePoint(p);
                if (lp._blockedRecoveryPoints != null)
                    foreach (var p in lp._blockedRecoveryPoints) SanitizePoint(p);
            }
            catch { /* 忽略 */ }
        }

        /// <summary>飞机是否**真的在空中**（不看 `isLanding`；mod 接管的飞机都会置 true）。</summary>
        private static bool Airborne(ObjectBase o)
        {
            if (o == null || o.IsDestroyed) return false;
            try
            {
                if (o.transform.parent != null) return false;
                if (o is Aircraft a) return a._isInFlight;
                if (o is Helicopter h) return h._isInFlight;
            }
            catch { }
            return false;
        }

        /// <summary>
        /// 起飞位的**宽松互斥**判定（用户 2026-10-19："仍然起飞不了……显示被占用"）。
        ///
        /// 原版 `IsBlockedByPoint` 只看互斥点的 `IsBusy`（`_incomingObjects.Count > 0`），
        /// 而 mod 在飞机刚拿到降落位/梯时就把它登记为 incoming，**排队区/进近全程都占着**。
        /// 本舰 `RecoveryPoint1` 与所有起飞位互斥 ⇒ 只要降落点有飞机在飞（通常排好几架），
        /// 起飞位就全部被锁死，直到它着舰。
        ///
        /// 宽松口径：互斥点上的 incoming **如果全是"还在空中、且尚未进入最后进近/滑跑"的
        /// mod 飞机**，视为只是 mod 自己的排队预约，不算封锁；真停在地面/甲板上、
        /// 或已经到最后进近/拉平/滑跑，仍照原版封锁。
        /// </summary>
        internal static bool IsBlockedByPointLenientLaunch(LaunchPoint lp)
        {
            if (lp == null) return true;
            try
            {
                return BlockedBusy(lp._blockedLaunchPoints)
                    || BlockedBusy(lp._blockedRecoveryPoints)
                    || BlockedBusy(lp._blockedElevators);
            }
            catch { return lp.IsBlockedByPoint; }
        }

        private static bool BlockedBusy(IEnumerable<FlightDeckPoint> points)
        {
            if (points == null) return false;
            foreach (var p in points)
            {
                if (p == null || !p.IsBusy) continue;
                if (!OnlyAirborneQueueReservation(p)) return true;
            }
            return false;
        }

        /// <summary>该点的忙是否**只**由"还在空中排队/进近、尚未到最后进近"的 mod 飞机造成。</summary>
        private static bool OnlyAirborneQueueReservation(FlightDeckPoint p)
        {
            var list = p != null ? p._incomingObjects : null;
            if (list == null || list.Count == 0) return false;
            for (int i = 0; i < list.Count; i++)
            {
                ObjectBase o = list[i];
                if (o == null || o.IsDestroyed) return false;     // 脏引用 → 保守，算忙
                if (!Airborne(o)) return false;                    // 地面/甲板上 → 真占用
                DeckOpsAircraft e;
                if (FlightDeckOpsRuntime.TryGet(o, out e) && e != null)
                {
                    // 已经在最后进近/拉平/滑跑：真实降落占用，照原版封锁。
                    if (e.ApproachStage == DeckOpsApproachStage.Final
                        || e.ApproachStage == DeckOpsApproachStage.Float
                        || e.ApproachStage == DeckOpsApproachStage.Rollout
                        || e.ApproachStage == DeckOpsApproachStage.HeloLand)
                        return false;
                }
            }
            return true;
        }

        /// <summary>剔除某个甲板点位上"已经离开甲板"的占用登记（起飞位/降落位/升降机通用）。</summary>
        internal static void SanitizePoint(FlightDeckPoint p)
        {
            if (p == null) return;
            try
            {
                if (p.OccupyingObject != null && LeftDeck(p.OccupyingObject))
                {
                    FlightDeckOpsDebug.Diag("FlightDeckOps: " + p._sectionName
                        + " 的占用者已离开/销毁 → 自动释放");
                    p.OccupyingObject = null;
                    p.IsOccupied = false;
                }

                if (p._incomingObjects != null && p._incomingObjects.Count > 0)
                {
                    int before = p._incomingObjects.Count;
                    for (int i = p._incomingObjects.Count - 1; i >= 0; i--)
                    {
                        if (LeftDeck(p._incomingObjects[i])) p._incomingObjects.RemoveAt(i);
                    }
                    if (p._incomingObjects.Count != before)
                        FlightDeckOpsDebug.Diag("FlightDeckOps: " + p._sectionName
                            + " 清理 " + (before - p._incomingObjects.Count) + " 个已离开的占用登记");
                    if (p._incomingObjects.Count == 0)
                    {
                        p._serviceState = FlightDeckPoint.ServiceState.Free;
                        if (p.OccupyingObject == null) p.IsOccupied = false;
                    }
                }
                if (p.OccupyingObject == null) p.IsOccupied = false;
            }
            catch { /* 忽略 */ }
        }

        public static bool AssignSpotTo(DeckOpsAircraft e, string section)
        {
            // 目标是升降机存放位 → 走"开到升降机"那条（要占位次、要让 mod 下放平台）
            if (e != null && e.Deck != null && DeckOpsElevatorOps.Find(e.Deck, section) != null)
                return DeckOpsLanding.SendToElevator(e, section);
            return AssignToSection(e, section, DeckOpsRole.None);
        }

        /// <summary>去指定段名的起飞位。</summary>
        public static bool AssignLaunchTo(DeckOpsAircraft e, string section)
        {
            try
            {
                if (e == null || e.Deck == null || string.IsNullOrEmpty(section))
                    return Reject("MsgRejNoSection", "指令被拒绝：缺少飞机、甲板或目标名称", "rejected: no aircraft/deck/target section");
                if (!e.CanAcceptOrders)
                    return Reject("MsgRejBlocked", "${Name} 指令被拒绝：${Why}", "${Name}: rejected — ${Why}",
                                  "Name", e.DisplayName, "Why", e.OrderBlockReason);
                var lp = e.Deck._launchPoints != null ? e.Deck._launchPoints.FirstOrDefault(x => x._sectionName == section) : null;
                if (lp != null) SanitizeLaunchPoint(lp);
                if (lp == null)
                    return Reject("MsgRejNoLp", "${Name} 指令被拒绝：未找到起飞位 ${Sec}", "${Name}: rejected — launch point ${Sec} not found",
                                  "Name", e.DisplayName, "Sec", section);
                if (!DeckOpsPointToggle.IsEnabled(e.Deck, section))
                    return Reject("MsgRejLpOff", "${Name} 指令被拒绝：起飞位 ${Sec} 已在面板中关闭",
                                  "${Name}: rejected — launch point ${Sec} is switched off in the panel",
                                  "Name", e.DisplayName, "Sec", section);
                // ★ **机型限制**（照原版 `Elevator.getLaunchPoint` / `FlightDeckPoint.IsAllowed`）：
                //   用户 2026-10-11："直升机起降点是否没有做占用？" —— 查下来这条"点地图指定起飞位"的路
                //   连 `_allowedTypes` 都没查 ⇒ 固定翼能被派到**直升机专用**起飞位（`AllowedType=Helicopter`
                //   的 LaunchPoint4~7），反之亦然。空表＝不限制（原版语义）。
                if (e.VehicleType != null && lp._allowedTypes != null && lp._allowedTypes.Count > 0
                    && !lp._allowedTypes.Contains(e.VehicleType._type))
                {
                    return Reject("MsgWrongType", "${Name} 指令被拒绝：${Sec} 不接受该机型",
                        "${Name}: rejected — ${Sec} does not accept this aircraft type",
                        "Name", e.DisplayName, "Sec", section);
                }
                // ★ **占用**（同一问题）：和「快捷去起飞位」（`PickLaunchPointCandidates`）用**同一套判据**——
                //   原版的 `IsOccupied`（`Claim/Release`）/ `IsBusy`（`_incomingObjects` 非空）/
                //   `IsBlockedByPoint`（原版 `BlocksLaunchPoints`、`BlocksRecoveryPoints` 那些互斥点在用）。
                //   以前这条路一条都没查 ⇒ 已经停着/正在起飞的起飞位还能再派一架过去。
                if (lp.IsOccupied || lp.IsBusy || IsBlockedByPointLenientLaunch(lp))
                {
                    // 诊断（用户 2026-10-19："一直点起飞一直飞不了，显示占用"）：
                    // 面板只显示一句笼统的"被占用"，这里把三个判据和一个占用者写进日志。
                    string occName = "?";
                    try { occName = lp.OccupyingObject != null ? lp.OccupyingObject.getUIDAndName() : "-"; } catch { }
                    FlightDeckOpsDebug.Diag("FlightDeckOps: [起飞位占用] " + section
                        + " occupied=" + lp.IsOccupied + " 占用者=" + occName
                        + " busy=" + lp.IsBusy + " incoming=" + (lp._incomingObjects != null ? lp._incomingObjects.Count : -1)
                        + " blockedByPoint=" + lp.IsBlockedByPoint);
                    return Reject("MsgPointBusy", "${Name} 指令被拒绝：${Sec} 已被占用或与其他位置冲突",
                        "${Name}: rejected — ${Sec} is already occupied, or blocked by a mutually exclusive point",
                        "Name", e.DisplayName, "Sec", section);
                }
                // 注：`DeckOpsBlocks` 只做**整备互斥**（挡"开始整备"，不挡进入）—— 起飞位这里不查它。
                // ★ **与它互斥的升降机正被使用**时，起飞位也不能用（用户 2026-10-12："反之同理"）
                string blkElLp = BlockedByBusyElevator(e.Deck, section);
                if (!string.IsNullOrEmpty(blkElLp))
                    return Reject("MsgRejLpBusyElev", "${Name} 指令被拒绝：起飞位 ${Sec} 与使用中的升降机 ${Other} 相互冲突",
                        "${Name}: rejected — launch point ${Sec} conflicts with elevator ${Other} while in use",
                        "Name", e.DisplayName, "Sec", section, "Other", blkElLp);
                var rbLp = RouteBlockedBy(e.Deck, section, e);
                if (rbLp != null)
                    return Reject("MsgRejLpBlockedBy", "${Name} 指令被拒绝：起飞位 ${Sec} 被 ${Other} 阻挡",
                        "${Name}: rejected — launch point ${Sec} is blocked by ${Other} (DeckOpsBlockedBy)",
                        "Name", e.DisplayName, "Sec", section, "Other", rbLp.DisplayName);
                var rbCur = RouteBlockedBy(e.Deck, e.CurrentSection, e);
                if (rbCur != null)
                    return Reject("MsgRejBlockedOut", "${Name} 指令被拒绝：当前位置 ${Sec} 被 ${Other} 阻挡，无法驶出",
                        "${Name}: rejected — current spot ${Sec} is blocked by ${Other} (DeckOpsBlockedBy) — cannot get out",
                        "Name", e.DisplayName, "Sec", e.CurrentSection, "Other", rbCur.DisplayName);
                // 同一原则：起飞位也有人预定着就别往里塞
                var lpClaim = SpotClaimedBy(e.Deck, section, e);
                if (lpClaim != null)
                    return Reject("MsgRejClaimed", "${Name} 指令被拒绝：${Sec} 已被 ${Who} 占用，状态 ${Phase}",
                        "${Name}: rejected — ${Sec} is already claimed by ${Who} (${Phase})",
                        "Name", e.DisplayName, "Sec", section, "Who", lpClaim.DisplayName, "Phase", DeckOpsPanelRoot.PhaseName(lpClaim.Phase));
                var from = DeckOpsMove.CurrentPoint(e);
                if (from == null)
                    return Reject("MsgRejNoCurPoint", "${Name} 指令被拒绝：未找到当前位置", "${Name}: rejected — current point not found",
                                  "Name", e.DisplayName);
                var route = DeckOpsMove.BuildRoute(e.Deck, from, lp);
                if (route.Count == 0)
                    return Reject("MsgRejNoRouteLp", "${Name} 指令被拒绝：到起飞位 ${Sec} 无可用滑行路线",
                        "${Name}: rejected — no taxi route to launch point ${Sec} (does that point have an inbound edge?)",
                        "Name", e.DisplayName, "Sec", section);
                // ★ **降落区净空**（用户 2026-10-11）：有飞机正在降落时，别把路线开进那块降落区
                {
                    var lz = DeckOpsClearZone.RouteEnters(e.Deck, e, route);
                    if (lz != null)
                        return Reject("MsgRejHeading", "${Name} 指令被拒绝：${Sec}${Why}",
                            "${Name}: rejected — ${Sec}${Why}",
                            "Name", e.DisplayName, "Sec", section, "Why", DeckOpsClearZone.Reason(lz));
                }
                DeckOpsLanding.ReleaseLandingHold(e);
                // （升降机存放位**延后**释放：等飞机真的开出一段，见 DeckOpsMove.ReleaseSlotWhenDeparted）
                e.DockActive = false; e.Docking = false;
                e.ElevatorTargetSection = ""; e.ElevatorSlot = -1;
                e.Route.Clear(); e.Route.AddRange(route);
                e.RouteIndex = 0;
                e.TargetZone = DeckOpsRole.None;
                e.TargetSection = section;
                e.Phase = DeckOpsPhase.MovingToLaunch;
                e.CurrentZone = DeckOpsRole.None;
                e.CurrentSection = "";
                e.LoadoutSelectable = false;
                FlightDeckOpsDebug.Info("FlightDeckOps: " + DeckOpsUiText.Fill("MsgOpDispatchLpTo",
                    "${Name} 派往指定起飞位 ${Sec}", "${Name}: heading to launch point ${Sec}",
                    "Name", e.DisplayName, "Sec", section));
                return true;
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejOpEx", "${Op} 执行异常：", "${Op} failed:", "Op", "AssignLaunchTo") + ex);
                return false;
            }
        }

        /// <summary>语义包装：去加油（找有空位的加油位）。</summary>
        public static bool AssignFueling(DeckOpsAircraft e)
        {
            return AssignZone(e, DeckOpsRole.Fueling);
        }

        /// <summary>语义包装：去整备（并可顺手指定挂载名，空串=默认）。</summary>
        public static bool AssignRearming(DeckOpsAircraft e, string loadoutName)
        {
            try
            {
                if (e != null && e.VehicleType != null && e.VehicleType.Loadouts != null && e.VehicleType.Loadouts.Count > 0
                    && !string.IsNullOrEmpty(loadoutName))
                {
                    int idx = -1;
                    for (int i = 0; i < e.VehicleType.Loadouts.Count; i++)
                    {
                        var l = e.VehicleType.Loadouts[i];
                        if (l != null && string.Equals(l.Name, loadoutName, StringComparison.OrdinalIgnoreCase)){ idx = i; break; }
                    }
                    if (idx < 0 && loadoutName.Equals("Empty", StringComparison.OrdinalIgnoreCase))
                    {
                        for (int i = 0; i < e.VehicleType.Loadouts.Count; i++)
                            if (e.VehicleType.Loadouts[i] != null && e.VehicleType.Loadouts[i].Name.IndexOf("empty", StringComparison.OrdinalIgnoreCase) >= 0){ idx = i; break; }
                    }
                    if (idx >= 0){ e.LoadoutIndex = idx; e.LoadoutName = e.VehicleType.Loadouts[idx].Name; DeckOpsService.OnLoadoutChosen(e); }
                }
            }
            catch (Exception ex) { FlightDeckOpsDebug.Diag("FlightDeckOps: AssignRearming 选挂载异常: " + ex.Message); }
            return AssignZone(e, DeckOpsRole.Rearming);
        }

        /// <summary>把"去某个段名的分区点"抽出来，AssignZone / AssignSpotTo 共用。</summary>
        private static bool AssignToSection(DeckOpsAircraft e, string section, DeckOpsRole role)
        {
            try
            {
                if (e == null || e.Deck == null || string.IsNullOrEmpty(section))
                    return Reject("MsgRejNoSection", "指令被拒绝：缺少飞机、甲板或目标名称", "rejected: no aircraft/deck/target section");
                // 玩家改派了别的目的地 → 之前那条"到梯后自动回收"的记号作废
                e.RecallOnArrivalSection = "";
                if (!e.CanAcceptOrders)
                    return Reject("MsgRejBlocked", "${Name} 指令被拒绝：${Why}", "${Name}: rejected — ${Why}",
                                  "Name", e.DisplayName, "Why", e.OrderBlockReason);
                // 位子已经被别的飞机占着/已被别人预定 → 拒（用户 2026-10-10：存放位要算"已占用"）
                var claim = SpotClaimedBy(e.Deck, section, e);
                if (claim != null)
                    return Reject("MsgRejClaimed", "${Name} 指令被拒绝：${Sec} 已被 ${Who} 占用，状态 ${Phase}",
                        "${Name}: rejected — ${Sec} is already claimed by ${Who} (${Phase})",
                        "Name", e.DisplayName, "Sec", section, "Who", claim.DisplayName, "Phase", DeckOpsPanelRoot.PhaseName(claim.Phase));
                var from = DeckOpsMove.CurrentPoint(e);
                var to = DeckOpsMove.ResolvePoint(e.Deck, section);
                if (from == null || to == null)
                    return Reject("MsgRejNoPoints", "${Name} 未找到起讫点：${From} → ${To}",
                        "${Name}: start/end point not found (${From} -> ${To})",
                        "Name", e.DisplayName, "From", e.CurrentSection, "To", section);
                // 目标就是脚下这个点 —— 只要能做这件事，就**就地开始**，不再当"被拒绝"。
                // 用户 2026-10-10 报"同位置加油仍然被拒绝"：FindFreeSpot 排除了自己之后，
                // 挑中的往往还是脚下这一点（唯一的加油位）→ from==to → 旧代码直接 Warn 拒绝。
                if (ReferenceEquals(from, to))
                {
                    if (role == DeckOpsRole.Fueling) { e.Job = DeckOpsSpotJob.Fuel; DeckOpsFuel.Begin(e); return true; }
                    if (role == DeckOpsRole.Rearming) { e.Job = DeckOpsSpotJob.Service; DeckOpsService.OnLoadoutChosen(e); return true; }
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejAlready",
                        "${Name} 已在 ${Sec}，无需移动", "${Name}: already at ${Sec} — no move needed",
                        "Name", e.DisplayName,
                        "Sec", string.IsNullOrEmpty(e.CurrentSection) ? DeckOpsUiText.T("MsgHere", "当前位置", "current spot") : e.CurrentSection));
                    return true;
                }
                // **互斥点位**（`DeckOpsBlocks=` 显式声明，像原版 `BlocksLaunchPoints` 那样）：被占就拒
                // 注：`DeckOpsBlocks` 是**整备互斥**（用户 2026-10-11："是一个正在整备时，另一个位置不能**开始整备**，
                // 不是不能**进**"）—— 它**不挡进入**，只在 `DeckOpsService.Tick` 里挡"开始整备"，所以这里不查。
                // ★ 与**起飞位/降落位**互斥时看**那个点位的开关**（开着就占着，跟有没有飞机无关）
                string blkOpen = BlockedByOpenPoint(e.Deck, section);
                if (!string.IsNullOrEmpty(blkOpen))
                { return Reject("MsgRejOpenPoint", "${Name} 指令被拒绝：${Sec} 与启用中的位置 ${Other} 相互冲突",
                      "${Name}: rejected — ${Sec} conflicts with the OPEN point ${Other} (switch that point off to use this one)",
                      "Name", e.DisplayName, "Sec", section, "Other", blkOpen); }
                // ★ **升降机正被使用**时（含"停在升降机上"），与它互斥的点位不能用（用户 2026-10-12）
                string blkEl = BlockedByBusyElevator(e.Deck, section);
                if (!string.IsNullOrEmpty(blkEl))
                { return Reject("MsgRejBusyElev", "${Name} 指令被拒绝：${Sec} 与使用中的升降机 ${Other} 相互冲突",
                      "${Name}: rejected — ${Sec} conflicts with elevator ${Other} while in use (wait until it is clear)",
                      "Name", e.DisplayName, "Sec", section, "Other", blkEl); }
                // **单向排斥**（`DeckOpsBlockedBy=`）：被挡路的点上有飞机 ⇒ 进不去（目标）／出不来（当前位子）
                var rbT = RouteBlockedBy(e.Deck, section, e);
                if (rbT != null)
                { return Reject("MsgRejBlockedBy", "${Name} 指令被拒绝：${Sec} 被 ${Other} 阻挡",
                      "${Name}: rejected — ${Sec} is blocked by ${Other} (DeckOpsBlockedBy) — wait until it clears",
                      "Name", e.DisplayName, "Sec", section, "Other", rbT.DisplayName); }
                var rbF = RouteBlockedBy(e.Deck, e.CurrentSection, e);
                if (rbF != null)
                { return Reject("MsgRejBlockedOut", "${Name} 指令被拒绝：当前位置 ${Sec} 被 ${Other} 阻挡，无法驶出",
                      "${Name}: rejected — current spot ${Sec} is blocked by ${Other} (DeckOpsBlockedBy) — cannot get out",
                      "Name", e.DisplayName, "Sec", e.CurrentSection, "Other", rbF.DisplayName); }
                // 出发侧：停位配了推出点时，**路由从推出点那个节点算**（停位点常常没有出边）
                var fromDock = DeckOpsDock.Read(e.Deck, e.CurrentSection);
                var routeFrom = from;
                if (fromDock.Has)
                {
                    var anchor = DeckOpsMove.NodeAtPushOut(e.Deck, fromDock.PushOut);
                    if (anchor != null && !ReferenceEquals(anchor, from)) routeFrom = anchor;
                }
                var route = DeckOpsMove.BuildRoute(e.Deck, routeFrom, to);
                if (route.Count == 0)
                    return Reject("MsgRejNoRouteTo", "${Name} 指令被拒绝：到 ${Sec} 无可用滑行路线",
                        "${Name}: rejected — no taxi route to ${Sec} (does that point have an inbound edge?)",
                        "Name", e.DisplayName, "Sec", section);
                // ★ **降落区净空**（用户 2026-10-11）：有飞机正在降落时，别把路线开进那块降落区
                {
                    var lz = DeckOpsClearZone.RouteEnters(e.Deck, e, route);
                    if (lz != null)
                        return Reject("MsgRejHeading", "${Name} 指令被拒绝：${Sec}${Why}",
                            "${Name}: rejected — ${Sec}${Why}",
                            "Name", e.DisplayName, "Sec", section, "Why", DeckOpsClearZone.Reason(lz));
                }
                if (!ReferenceEquals(routeFrom, from) && (fromDock.PushOut - from._position).magnitude > 0.01f
                    && (route[0] - fromDock.PushOut).magnitude > 0.01f)
                {
                    route.Insert(0, fromDock.PushOut);
                    FlightDeckOpsDebug.Diag("FlightDeckOps: " + e.DisplayName + " 从 " + e.CurrentSection
                        + " 先正向滑到推出/回收点");
                }

                /* 到达侧：**目标配了推出点就走"掉头 + 倒车进位"** ——
                 * 这一段原来只写在 `AssignZone` 里，面板的"转移至…"和 `AssignSpotTo` 走的 `AssignToSection`
                 * 漏了它，于是飞机会**正着开进整备位**（用户 2026-10-10 报）。 */
                var toDock = DeckOpsDock.Read(e.Deck, section);
                e.DockActive = false; e.Docking = false; e.Turning = false; e.DockRotation = 0f;
                if (toDock.Has && route.Count > 0)
                {
                    e.DockSpot = toDock.Spot;
                    e.DockRotation = toDock.Rotation;
                    e.DockPushOut = toDock.PushOut;
                    e.DockActive = true;
                    route[route.Count - 1] = toDock.PushOut;
                    DeckOpsMove.TrimDuplicateTail(route);
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + DeckOpsUiText.Fill("MsgOpDockReverse",
                        "${Name} 目标 ${Sec} 设有推出点，先至推出点掉头，再倒车进位，航向 ${Deg}°",
                        "${Name}: target ${Sec} has a push-out point — drive there, turn around, then back into the spot (heading ${Deg}°)",
                        "Name", e.DisplayName, "Sec", section, "Deg", toDock.Rotation.ToString("0")));
                }

                DeckOpsLanding.ReleaseLandingHold(e);
                // （同上：延后释放）
                e.ElevatorTargetSection = ""; e.ElevatorSlot = -1;
                e.Route.Clear(); e.Route.AddRange(route);
                e.RouteIndex = 0;
                // 面板"转移至…某点位"走的就是这里（role 传 None）→ 按该点的功能位标现推主角色，
                // 否则到位后 OnArrivedAtZone 的 switch 一个 case 都命中不了，飞机就一直卡在 MovingToZone。
                e.TargetZone = role != DeckOpsRole.None ? role : DeckOpsRegistry.RoleOf(e.Deck, section);
                e.TargetSection = section;
                e.TargetSpotFeatures = DeckOpsRegistry.FeatureOf(e.Deck, section);
                // 记下到那儿要做哪件（加油/整备互斥，见 TickJobs）
                e.Job = role == DeckOpsRole.Fueling ? DeckOpsSpotJob.Fuel
                       : role == DeckOpsRole.Rearming ? DeckOpsSpotJob.Service
                       : DeckOpsSpotJob.None;
                e.Phase = DeckOpsPhase.MovingToZone;
                e.CurrentZone = DeckOpsRole.None;
                e.CurrentSection = "";
                e.LoadoutSelectable = (e.TargetSpotFeatures & DeckOpsFeature.Rearming) != 0;
                e.HoldingNow = false;
                FlightDeckOpsDebug.Info("FlightDeckOps: " + DeckOpsUiText.Fill("MsgOpDispatchSec",
                    "${Name} 派往 ${Sec}，功能：${Ft}", "${Name}: heading to ${Sec} (${Ft})",
                    "Name", e.DisplayName, "Sec", section, "Ft", DeckOpsProfile.FeatureText(e.TargetSpotFeatures)));
                return true;
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejOpEx", "${Op} 执行异常：", "${Op} failed:", "Op", "AssignToSection") + ex);
                return false;
            }
        }

        /// <summary>派往起飞位（步骤3）。油量不足则拒绝。</summary>
        public static bool AssignLaunch(DeckOpsAircraft e)
        {
            try
            {
                LastNote = "";
                if (e == null || e.Deck == null) return Reject("MsgRejNoUnit", "指令被拒绝：未找到该飞机或甲板", "rejected: no such aircraft/deck");
                // 玩家改派去起飞位 → 之前那条"到梯后自动回收"的记号作废
                e.RecallOnArrivalSection = "";
                if (!e.CanAcceptOrders)
                    return Reject("MsgRejBlocked", "${Name} 指令被拒绝：${Why}", "${Name}: rejected — ${Why}",
                                  "Name", e.DisplayName, "Why", e.OrderBlockReason);

                float frac = FuelFraction(e);
                float need = DeckOpsTuning.LaunchFuelThreshold(e.Deck);
                if (frac < need)
                {
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejFuelLow",
                        "${Name} 油量 ${P} 低于起飞门限 ${Need}，不派往起飞位",
                        "${Name}: fuel ${P} is below the launch threshold ${Need} — will not send to a launch point",
                        "Name", e.DisplayName, "P", frac.ToString("P0"), "Need", need.ToString("P0")));
                    return false;
                }

                var cands = PickLaunchPointCandidates(e);
                if (cands.Count == 0)
                {
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejNoFreeLp",
                        "${Name} 无空闲起飞位", "${Name}: no free launch point", "Name", e.DisplayName));
                    // ★ **先去待位点排队**（用户 2026-10-17）：起飞位都满了、这艘舰又配了待位点
                    //   （`DeckOpsLaunchHold=1` + `DeckOpsHoldForLaunchPoints=`）⇒ 滑过去等，
                    //   前机起飞后由 `TickLaunchQueue` 自动把它送进绑定的起飞位。
                    if (SendToLaunchHold(e))
                    {
                        LastNote = DeckOpsUiText.T("NoteHoldingLaunch",
                            "（起飞位已满，先去待位点排队）",
                            "(launch points busy — taxiing to a hold spot)");
                        return true;
                    }
                    // ★ **转待办**（用户 2026-10-14）：没配待位点（或待位点也满了）的那几架
                    //   不该就这么算了 —— 记进「等起飞位」队列，之后**一有空位就自己过去**。
                    //   状态栏也带一句说明（`LastNote` 由 `SquadOrder` 取第一条显示）。
                    QueueLaunchLater(e);
                    LastNote = DeckOpsUiText.T("NoteQueuedLaunch",
                        "（起飞位不够，转入待办）",
                        "(not enough launch points — queued)");
                    return false;
                }

                var from = DeckOpsMove.CurrentPoint(e);
                if (from == null)
                    return Reject("MsgRejNoCurPoint", "${Name} 指令被拒绝：未找到当前位置", "${Name}: rejected — current point not found",
                                  "Name", e.DisplayName);

                // 出发侧：停位配了推出点时，**路由从推出点那个节点算**（停位点常常没有出边）
                var fromDock2 = DeckOpsDock.Read(e.Deck, e.CurrentSection);
                var routeFrom = from;
                if (fromDock2.Has)
                {
                    var anchor = DeckOpsMove.NodeAtPushOut(e.Deck, fromDock2.PushOut);
                    if (anchor != null && !ReferenceEquals(anchor, from)) routeFrom = anchor;
                }

                // 用户 2026-10-11："快捷前往起飞位应该选择**最近的**而不是按顺序" ——
                // 挑法：在所有**有滑行路线**的空闲起飞位里，选**滑行路线总长最短**的那个。
                // ⚠ 用**路线长度**而不是直线距离：直线近不等于好走（可能得绕），而且这样**不需要**任何
                //   "本梯关联哪几个起飞位"的白名单 —— 上一版按 `AssociatedLaunchPoints` 硬过滤，
                //   把你这艘舰上"两台梯共用"的位（`[LaunchPoint2] TaxiPath=Elevator1LaunchPoint2,Elevator2LaunchPoint2`，
                //   但 `Elevator2 AssociatedLaunchPoints=3,6,7` 里没写 2）挡掉了 ⇒ 用户 2026-10-11：
                //   "E2 没法去 L1 和 L2"。现在只看"走得到 + 最近"。
                LaunchPoint lp = null;
                List<Vector3> route = null;
                float bestLen = float.MaxValue;
                for (int i = 0; i < cands.Count; i++)
                {
                    var r = DeckOpsMove.BuildRoute(e.Deck, routeFrom, cands[i]);
                    if (r.Count == 0)
                    {
                        FlightDeckOpsDebug.Diag("FlightDeckOps: " + e.DisplayName + " 到起飞位("
                            + cands[i]._sectionName + ") 没有滑行路线，试下一个");
                        continue;
                    }
                    // ★ **降落区净空**（用户 2026-10-11）：这条路线要穿过降落区就**换下一个位**（不是整体拒）
                    if (DeckOpsClearZone.RouteEnters(e.Deck, e, r) != null)
                    {
                        FlightDeckOpsDebug.Diag("FlightDeckOps: " + e.DisplayName + " 到起飞位("
                            + cands[i]._sectionName + ") 的路线要穿过降落区，试下一个");
                        continue;
                    }
                    float len = RouteLength(MeasureFrom(e, routeFrom), r);
                    if (len < bestLen) { bestLen = len; lp = cands[i]; route = r; }
                }
                if (lp == null)
                {
                    FlightDeckOpsDebug.Warn("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejNoReachLp",
                        "${Name} 无可抵达的起飞位：${N} 个空闲位均无可用滑行路线",
                        "${Name}: no reachable launch point (${N} free, none has a taxi route — check TaxiPath)",
                        "Name", e.DisplayName, "N", cands.Count.ToString()));
                    // 有空位但都走不过去：同样先去待位点排队（待位点本身可能是通的）
                    if (SendToLaunchHold(e))
                    {
                        LastNote = DeckOpsUiText.T("NoteHoldingLaunch",
                            "（起飞位已满，先去待位点排队）",
                            "(launch points busy — taxiing to a hold spot)");
                        return true;
                    }
                    return false;
                }
                if (!ReferenceEquals(routeFrom, from) && (fromDock2.PushOut - from._position).magnitude > 0.01f
                    && (route[0] - fromDock2.PushOut).magnitude > 0.01f)
                {
                    route.Insert(0, fromDock2.PushOut);
                }

                e.DockActive = false; e.Docking = false;

                e.Route.Clear();
                e.Route.AddRange(route);
                DeckOpsLanding.ReleaseLandingHold(e);
                // （同上：延后释放）
                e.TargetZone = DeckOpsRole.None;
                e.TargetSection = lp._sectionName;
                e.Phase = DeckOpsPhase.MovingToLaunch;
                e.CurrentZone = DeckOpsRole.None;
                e.CurrentSection = "";
                e.LoadoutSelectable = false;

                FlightDeckOpsDebug.Info("FlightDeckOps: " + DeckOpsUiText.Fill("MsgOpDispatchLp",
                    "${Name} 派往起飞位 ${Sec}（滑行路线最短，${D} m）",
                    "${Name}: heading to launch point ${Sec} (shortest taxi, ${D} m)",
                    "Name", e.DisplayName, "Sec", lp._sectionName,
                    "D", (bestLen * DeckOpsMove.UnitToMeter).ToString("0.#")));
                return true;
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejOpEx", "${Op} 执行异常：", "${Op} failed:", "Op", "AssignLaunch") + ex);
                return false;
            }
        }

        // ------------------------------------------------------------------
        //  「等起飞位」待办队列（用户 2026-10-14）
        // ------------------------------------------------------------------

        /// <summary>队列里的一架：记下**登记时的相位** —— 相位一变（被派去别处/已经起飞）就撤单。</summary>
        private sealed class LaunchWait
        {
            public DeckOpsAircraft Aircraft;
            public DeckOpsPhase PhaseAtQueue;
            /// <summary>非空 = 已派往/停在**起飞待位点**（段名 `TaxiPointN`）。</summary>
            public string HoldSection = "";
            /// <summary>该待位点绑定的起飞位段名（进入待位点后只等这些位子）。</summary>
            public List<string> LaunchSections;
        }

        private static readonly ConditionalWeakTable<FlightDeck, List<LaunchWait>> LaunchQueue =
            new ConditionalWeakTable<FlightDeck, List<LaunchWait>>();

        /// <summary>有待办的舰（弱表不能枚举）。</summary>
        private static readonly List<FlightDeck> LaunchQueueDecks = new List<FlightDeck>();

        private static float _nextLaunchQueueCheck;

        /// <summary>
        /// 把一架"下达了起飞命令、但此刻没有空闲起飞位"的飞机记进待办。
        /// 之后只要它自己没被派去做别的事（相位没变），**一有空闲起飞位就自动派过去**；
        /// 舰上配了起飞待位点的话，会先被派到待位点去等（见 <see cref="SendToLaunchHold"/>）。
        /// </summary>
        public static void QueueLaunchLater(DeckOpsAircraft e)
        {
            try
            {
                if (e == null || e.Deck == null) return;
                var q = LaunchQueue.GetOrCreateValue(e.Deck);
                for (int i = 0; i < q.Count; i++)
                    if (q[i] != null && ReferenceEquals(q[i].Aircraft, e)) return;      // 已在队列里
                q.Add(new LaunchWait { Aircraft = e, PhaseAtQueue = e.Phase });
                if (!LaunchQueueDecks.Contains(e.Deck)) LaunchQueueDecks.Add(e.Deck);
                FlightDeckOpsDebug.Info("FlightDeckOps: [等起飞位] " + e.DisplayName
                    + " 转入待办（当前无空闲起飞位，有空位自动前往）");
            }
            catch { /* 忽略 */ }
        }

        // ------------------------------------------------------------------
        //  起飞待位点（用户 2026-10-17）
        // ------------------------------------------------------------------

        /// <summary>
        /// 为一架"没有空闲起飞位"的飞机挑一个可用的**起飞待位点**并派过去。
        /// 待位点由 ini 声明（`[TaxiPointN] DeckOpsLaunchHold=1` + `DeckOpsHoldForLaunchPoints=1,2`），
        /// 里面写的是它服务的起飞位；到位后由 <see cref="TickLaunchQueue"/> 等绑定的位子空出来再进入。
        ///
        /// 返回 true = 已经派往待位点（并登记进等待队列）。
        /// </summary>
        private static bool SendToLaunchHold(DeckOpsAircraft e)
        {
            try
            {
                if (e == null || e.Deck == null) return false;
                DeckOpsProfile prof;
                if (!DeckOpsRegistry.TryGet(e.Deck, out prof) || prof == null || prof.LaunchHolds.Count == 0)
                    return false;
                var from = DeckOpsMove.CurrentPoint(e);
                if (from == null) return false;

                // 出发侧：停位配了推出点时，路由从推出点那个节点算（与 AssignLaunch 同）
                var fromDock = DeckOpsDock.Read(e.Deck, e.CurrentSection);
                var routeFrom = from;
                if (fromDock.Has)
                {
                    var anchor = DeckOpsMove.NodeAtPushOut(e.Deck, fromDock.PushOut);
                    if (anchor != null && !ReferenceEquals(anchor, from)) routeFrom = anchor;
                }

                string bestHold = null;
                List<string> bestLaunches = null;
                List<Vector3> bestRoute = null;
                float bestLen = float.MaxValue;
                foreach (var kv in prof.LaunchHolds)
                {
                    string hold = kv.Key;
                    var launches = kv.Value;
                    if (string.IsNullOrEmpty(hold) || launches == null || launches.Count == 0) continue;
                    // 绑定的起飞位至少有一个存在且没被面板关掉，这个待位点才有意义
                    bool anyUsable = false;
                    for (int i = 0; i < launches.Count; i++)
                    {
                        var lpx = ResolveLaunchPoint(e.Deck, launches[i]);
                        if (lpx != null && DeckOpsPointToggle.IsEnabled(e.Deck, lpx._sectionName)
                            && !lpx.IsBlockedByPoint)
                        { anyUsable = true; break; }
                    }
                    if (!anyUsable) continue;
                    if (!LaunchHoldFree(e.Deck, hold, e)) continue;
                    var pt = DeckOpsMove.ResolvePoint(e.Deck, hold);
                    if (pt == null) continue;
                    var route = DeckOpsMove.BuildRoute(e.Deck, routeFrom, pt);
                    if (route.Count == 0) continue;
                    if (DeckOpsClearZone.RouteEnters(e.Deck, e, route) != null) continue;
                    float len = RouteLength(MeasureFrom(e, routeFrom), route);
                    if (len < bestLen)
                    { bestLen = len; bestHold = hold; bestLaunches = launches; bestRoute = route; }
                }
                if (bestHold == null) return false;

                if (!ReferenceEquals(routeFrom, from) && (fromDock.PushOut - from._position).magnitude > 0.01f
                    && (bestRoute[0] - fromDock.PushOut).magnitude > 0.01f)
                    bestRoute.Insert(0, fromDock.PushOut);

                DeckOpsLanding.ReleaseLandingHold(e);
                e.DockActive = false; e.Docking = false; e.Turning = false;
                e.ElevatorTargetSection = ""; e.ElevatorSlot = -1;
                e.Route.Clear(); e.Route.AddRange(bestRoute);
                e.RouteIndex = 0;
                e.TargetZone = DeckOpsRole.None;
                e.TargetSection = bestHold;
                e.TargetSpotFeatures = DeckOpsFeature.None;
                e.Phase = DeckOpsPhase.MovingToLaunchHold;
                e.CurrentZone = DeckOpsRole.None;
                e.CurrentSection = "";
                e.LoadoutSelectable = false;
                e.HoldingNow = false;

                RegisterLaunchHoldWait(e, bestHold, bestLaunches);
                FlightDeckOpsDebug.Info("FlightDeckOps: " + DeckOpsUiText.Fill("MsgOpDispatchHold",
                    "${Name} 起飞位已满 → 先去待位点 ${Sec} 排队（等 ${Lps}）",
                    "${Name}: launch points busy — taxiing to hold spot ${Sec} (waiting for ${Lps})",
                    "Name", e.DisplayName, "Sec", bestHold,
                    "Lps", string.Join("/", bestLaunches.ToArray())));
                return true;
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: SendToLaunchHold 异常: " + ex.Message);
                return false;
            }
        }

        /// <summary>登记/更新"这架在等起飞位（含已去待位点）"这条记录。</summary>
        private static void RegisterLaunchHoldWait(DeckOpsAircraft e, string hold, List<string> launches)
        {
            var q = LaunchQueue.GetOrCreateValue(e.Deck);
            LaunchWait w = null;
            for (int i = 0; i < q.Count; i++)
                if (q[i] != null && ReferenceEquals(q[i].Aircraft, e)) { w = q[i]; break; }
            if (w == null)
            {
                w = new LaunchWait { Aircraft = e, PhaseAtQueue = e.Phase };
                q.Add(w);
            }
            w.HoldSection = hold;
            w.LaunchSections = launches;
            if (!LaunchQueueDecks.Contains(e.Deck)) LaunchQueueDecks.Add(e.Deck);
        }

        /// <summary>待位点现在空着吗（没人停着、也没人正要去）。</summary>
        private static bool LaunchHoldFree(FlightDeck deck, string section, DeckOpsAircraft self)
        {
            if (deck == null || string.IsNullOrEmpty(section)) return false;
            if (DeckOpsMove.ResolvePoint(deck, section) == null) return false;
            if (SpotClaimedBy(deck, section, self) != null) return false;
            if (BlockedBy(deck, section, self) != null) return false;   // 待位点自己的 DeckOpsBlocks
            // 共享绑定起飞位的互斥：绑定的起飞位全被降落点等互斥点挡住时，待位点也不能用
            if (BoundLaunchPointsBlocked(deck, section)) return false;
            return true;
        }

        /// <summary>这个待位点绑定的起飞位是不是**全部**被互斥点挡住（例如降落点开着）。</summary>
        private static bool BoundLaunchPointsBlocked(FlightDeck deck, string holdSection)
        {
            try
            {
                DeckOpsProfile prof;
                if (!DeckOpsRegistry.TryGet(deck, out prof) || prof == null) return false;
                List<string> launches;
                if (!prof.LaunchHolds.TryGetValue(holdSection, out launches)
                    || launches == null || launches.Count == 0) return false;

                bool anyUsable = false;
                for (int i = 0; i < launches.Count; i++)
                {
                    string s = launches[i];
                    var lp = ResolveLaunchPoint(deck, s);
                    if (lp == null) continue;
                    if (!DeckOpsPointToggle.IsEnabled(deck, s)) continue;
                    if (lp.IsBlockedByPoint) continue;
                    anyUsable = true;
                    break;
                }
                return !anyUsable;
            }
            catch { return false; }
        }

        /// <summary>按段名找起飞位（`LaunchPointN`）。</summary>
        private static LaunchPoint ResolveLaunchPoint(FlightDeck deck, string section)
        {
            if (deck == null || deck._launchPoints == null || string.IsNullOrEmpty(section)) return null;
            for (int i = 0; i < deck._launchPoints.Count; i++)
            {
                var lp = deck._launchPoints[i];
                if (lp != null && string.Equals(lp._sectionName, section, StringComparison.OrdinalIgnoreCase))
                    return lp;
            }
            return null;
        }

        /// <summary>
        /// 飞机离开"起飞位待命"（被派去别处/回收/玩家改指令）时，**把起飞位占位还回去**。
        /// `OnArrivedAtLaunch` 在待命分支里往 `_incomingObjects` 加过这架；不释放的话原版会一直认为
        /// 这个起飞位停着人（`IsBusy`），后面的飞机再也选不到它。
        /// </summary>
        public static void ReleaseLaunchReadyHold(DeckOpsAircraft e)
        {
            try
            {
                if (e == null) return;
                string sec = e.LaunchReadySection;
                e.LaunchReadySection = "";
                e.LaunchTaxi = null;
                e.LaunchTask = null;
                if (string.IsNullOrEmpty(sec) || e.Deck == null) return;
                var lp = ResolveLaunchPoint(e.Deck, sec);
                if (lp == null) return;
                try { lp.ReleaseObject(e.Vehicle); } catch { /* 忽略 */ }
                try
                {
                    if (lp._incomingObjects != null && lp._incomingObjects.Count == 0)
                        lp._serviceState = FlightDeckPoint.ServiceState.Free;
                }
                catch { /* 忽略 */ }
            }
            catch { /* 忽略 */ }
        }

        /// <summary>起飞位现在能派过去吗（与 <see cref="PickLaunchPointCandidates"/> 同一套判据）。</summary>
        private static bool LaunchPointUsable(FlightDeck deck, LaunchPoint lp, DeckOpsAircraft e)
        {
            if (deck == null || lp == null) return false;
            SanitizeLaunchPoint(lp);
            if (lp.IsOccupied || lp.IsBusy || IsBlockedByPointLenientLaunch(lp)) return false;
            if (!DeckOpsPointToggle.IsEnabled(deck, lp._sectionName)) return false;
            if (BlockedBy(deck, lp._sectionName, e) != null) return false;
            if (SpotClaimedBy(deck, lp._sectionName, e) != null) return false;
            if (e.VehicleType != null && lp._allowedTypes != null && lp._allowedTypes.Count > 0
                && !lp._allowedTypes.Contains(e.VehicleType._type)) return false;
            return true;
        }

        /// <summary>滑到待位点了：停稳、切 `AtLaunchHold`，等绑定的起飞位空出来。</summary>
        public static void OnArrivedAtLaunchHold(Taxi taxi, DeckOpsAircraft e)
        {
            try
            {
                if (e == null) return;
                e.CurrentZone = DeckOpsRole.None;
                e.CurrentSection = e.TargetSection;
                e.CurrentSpotFeatures = DeckOpsFeature.None;
                e.TargetZone = DeckOpsRole.None;
                e.TargetSection = "";
                e.Phase = DeckOpsPhase.AtLaunchHold;
                e.HoldingNow = true;
                FlightDeckOpsDebug.Info("FlightDeckOps: " + DeckOpsUiText.Fill("MsgArrivedHold",
                    "${Name} 已到待位点 ${Sec}，等起飞位空出",
                    "${Name}: at launch hold spot ${Sec} — waiting for a launch point",
                    "Name", e.DisplayName, "Sec", e.CurrentSection));
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: OnArrivedAtLaunchHold 异常: " + ex.Message);
            }
        }

        /// <summary>
        /// 这架是不是**在起飞代办队列里**（原地等 / 正去待位点 / 停在待位点等起飞位）。
        /// 面板的「前往起飞位」按钮据此变成「取消起飞代办」（用户 2026-10-17）。
        /// </summary>
        public static bool IsWaitingForLaunch(DeckOpsAircraft e)
        {
            try
            {
                if (e == null || e.Deck == null) return false;
                List<LaunchWait> q;
                if (!LaunchQueue.TryGetValue(e.Deck, out q) || q == null) return false;
                for (int i = 0; i < q.Count; i++)
                    if (q[i] != null && ReferenceEquals(q[i].Aircraft, e)) return true;
            }
            catch { /* 忽略 */ }
            return false;
        }

        /// <summary>
        /// **取消起飞代办**（用户 2026-10-17：面板那个按钮"替换点击后的前往起飞位"）。
        /// 只是把这条等待记录从队列里摘掉：
        ///   · 原地待办的 → 继续待在原地；
        ///   · 正去待位点的 → 仍会滑到待位点停住，但不会再自动进入起飞位；
        ///   · 已停在待位点的 → 留在待位点待命。
        /// 之后玩家可以重新下「前往起飞位」或别的指令。
        /// </summary>
        public static bool CancelLaunchWait(DeckOpsAircraft e)
        {
            try
            {
                if (e == null || e.Deck == null)
                    return Reject("MsgRejNoUnit", "指令被拒绝：未找到该飞机或甲板", "rejected: no such aircraft/deck");
                List<LaunchWait> q;
                bool removed = false;
                if (LaunchQueue.TryGetValue(e.Deck, out q) && q != null)
                {
                    for (int i = 0; i < q.Count; i++)
                    {
                        if (q[i] != null && ReferenceEquals(q[i].Aircraft, e))
                        { q.RemoveAt(i); removed = true; break; }
                    }
                }
                if (!removed)
                    return Reject("MsgRejNotQueued", "${Name} 不在起飞代办队列里",
                        "${Name}: not in the launch queue", "Name", e.DisplayName);

                LastNote = DeckOpsUiText.T("NoteLaunchCanceled",
                    "已取消起飞代办（留在原处待命）",
                    "launch queue canceled (holding in place)");
                FlightDeckOpsDebug.Info("FlightDeckOps: [等起飞位] " + e.DisplayName + " 取消起飞代办");
                return true;
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: CancelLaunchWait 异常: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// **起飞位放飞（原版释放）状态回调** —— 由 `DeckOpsLaunchPointReleasedPatch` 在
        /// `FlightDeckPoint.ReleaseObject` 的 Postfix 里调用。
        ///
        /// 用户 2026-10-17："让起飞位放飞飞机后报告一个状态，收到这个状态就让对应的待位飞机前往起飞位"。
        /// 这里做两件事：
        ///   · 若确实有绑定这个起飞位的待位机在等 → 打一行状态日志；
        ///   · 把 `TickLaunchQueue` 的 1 秒节流清零 ⇒ 下一帧就重新挑位放行（不用干等最多 1 秒）。
        /// 真正的派机仍在 `TickLaunchQueue` 里做（安全时机，不在原版状态机 onExit 内部动飞机）。
        /// </summary>
        public static void OnLaunchPointReleased(FlightDeck deck, string section)
        {
            try
            {
                if (deck == null || string.IsNullOrEmpty(section)) return;
                if (!DeckOpsRegistry.IsEnabled(deck)) return;
                List<LaunchWait> q;
                if (!LaunchQueue.TryGetValue(deck, out q) || q == null) return;
                bool waiting = false;
                for (int i = 0; i < q.Count; i++)
                {
                    var w = q[i];
                    var e = w != null ? w.Aircraft : null;
                    if (e == null || string.IsNullOrEmpty(w.HoldSection)) continue;
                    if (e.Phase != DeckOpsPhase.AtLaunchHold && e.Phase != DeckOpsPhase.MovingToLaunchHold)
                        continue;
                    var list = w.LaunchSections;
                    if (list == null) continue;
                    for (int k = 0; k < list.Count; k++)
                        if (string.Equals(list[k], section, StringComparison.OrdinalIgnoreCase)) { waiting = true; break; }
                    if (waiting) break;
                }
                if (!waiting) return;
                FlightDeckOpsDebug.Info("FlightDeckOps: [起飞位] " + section
                    + " 已放飞释放 → 立即放行待位机");
                _nextLaunchQueueCheck = 0f;          // 下一帧就查（不用等每秒轮询）
            }
            catch { /* 忽略 */ }
        }

        /// <summary>
        /// 《到达起飞位自动起飞》的**周期巡检**（用户 2026-10-17："自动起飞应该加上已经在位置上的飞机，
        /// 每 5 秒游戏时间，以及到位时读取一次"）。
        ///
        /// 到位那一刻已经由 `OnArrivedAtLaunch` 立即读一次 cfg；这里补的是"**已经停在起飞位待命**"的飞机：
        /// 比如到达时开关是关的、之后玩家把它打开了，或者读档/切场景后留下的待命机。
        /// 每 5 秒**游戏时间**（`GameTime.deltaTime`，倍速无关）扫一次，开着就依次放飞。
        /// </summary>
        public static void TickAutoLaunch(float dt)
        {
            try
            {
                var cfg = FlightDeckOpsConfig.Loaded;
                if (cfg == null || !cfg.AutoLaunchOnArrival) { _autoLaunchScanAccum = 0f; return; }
                if (dt > 0f) _autoLaunchScanAccum += dt;
                if (_autoLaunchScanAccum < AutoLaunchScanInterval) return;
                _autoLaunchScanAccum = 0f;

                var list = FlightDeckOpsRuntime.Snapshot();
                for (int i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    if (e == null || e.Vehicle == null || e.Vehicle.IsDestroyed) continue;
                    if (e.Phase != DeckOpsPhase.AtLaunchReady) continue;          // 只认"已经在起飞位上"的
                    if (e.Deck == null || !DeckOpsRegistry.IsEnabled(e.Deck)) continue;
                    if (LaunchFromLaunchPoint(e))
                        FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName
                            + " 已在起飞位待命 → 周期巡检自动起飞");
                }
            }
            catch { /* 忽略 */ }
        }

        /// <summary>自动起飞巡检的累计器（**游戏时间**）与间隔。</summary>
        private static float _autoLaunchScanAccum;
        private const float AutoLaunchScanInterval = 5f;

        /// <summary>由 <see cref="FlightDeckOpsDriver"/> 调用：每秒查一次待办，有空位就发车。</summary>
        public static void TickLaunchQueue(float dt)
        {
            if (LaunchQueueDecks.Count == 0) return;
            if (Time.unscaledTime < _nextLaunchQueueCheck) return;
            _nextLaunchQueueCheck = Time.unscaledTime + 1f;

            for (int d = LaunchQueueDecks.Count - 1; d >= 0; d--)
            {
                var deck = LaunchQueueDecks[d];
                if (deck == null) { LaunchQueueDecks.RemoveAt(d); continue; }
                List<LaunchWait> q;
                if (!LaunchQueue.TryGetValue(deck, out q) || q == null || q.Count == 0)
                { LaunchQueueDecks.RemoveAt(d); continue; }

                // **正序**（先来先走）：待位点放行时，最早排队的先进入起飞位
                for (int i = 0; i < q.Count; i++)
                {
                    var w = q[i];
                    var e = w != null ? w.Aircraft : null;
                    if (e == null || e.Vehicle == null || e.Vehicle.IsDestroyed)
                    { q.RemoveAt(i); i--; continue; }

                    // ── 已派往待位点 ──
                    if (!string.IsNullOrEmpty(w.HoldSection))
                    {
                        // 还在滑过去的路上：等它到
                        if (e.Phase == DeckOpsPhase.MovingToLaunchHold) continue;
                        // 被派去做别的事了 / 已经起飞 → 撤单
                        if (e.Phase != DeckOpsPhase.AtLaunchHold) { q.RemoveAt(i); i--; continue; }
                        if (w.LaunchSections == null || w.LaunchSections.Count == 0)
                        { q.RemoveAt(i); i--; continue; }

                        var fromHold = DeckOpsMove.CurrentPoint(e);
                        LaunchPoint target = null;
                        for (int k = 0; k < w.LaunchSections.Count; k++)
                        {
                            var lpx = ResolveLaunchPoint(deck, w.LaunchSections[k]);
                            if (lpx == null || !LaunchPointUsable(deck, lpx, e)) continue;
                            // 先确认从待位点走得到（走不到就别每秒喊一次拒）
                            if (fromHold == null || DeckOpsMove.BuildRoute(deck, fromHold, lpx).Count == 0) continue;
                            target = lpx; break;
                        }
                        if (target == null) continue;                       // 绑定的起飞位还占着 → 继续等
                        if (AssignLaunchTo(e, target._sectionName))
                        {
                            q.RemoveAt(i); i--;
                            FlightDeckOpsDebug.Info("FlightDeckOps: [待位点] " + e.DisplayName
                                + " 起飞位 " + target._sectionName + " 空出 → 进入起飞位");
                        }
                        // 失败（刚好被抢/路线问题）：留在队列里，下一秒再试
                        continue;
                    }

                    // ── 还在原地等（没去待位点）──
                    if (e.Phase != w.PhaseAtQueue) { q.RemoveAt(i); i--; continue; }
                    if (!e.CanAcceptOrders) continue;                                  // 正在忙 → 再等等
                    if (FuelFraction(e) < DeckOpsTuning.LaunchFuelThreshold(deck))
                    { q.RemoveAt(i); i--; continue; }                                  // 油不够 = 没戏，撤单
                    if (PickLaunchPointCandidates(e).Count == 0)
                    {
                        // 没空位：配了待位点就先去排队（`SendToLaunchHold` 内部会更新这条记录）
                        SendToLaunchHold(e);
                        continue;
                    }
                    if (AssignLaunch(e))
                    {
                        q.RemoveAt(i); i--;
                        FlightDeckOpsDebug.Info("FlightDeckOps: [等起飞位] " + e.DisplayName + " 有空位了 → 已派往起飞位");
                    }
                    else { q.RemoveAt(i); i--; }
                }
            }
        }

        // ------------------------------------------------------------------
        //  到达
        // ------------------------------------------------------------------

        public static void OnArrivedAtZone(Taxi taxi, DeckOpsAircraft e)
        {
            try
            {
                e.CurrentZone = e.TargetZone;
                e.CurrentSpotFeatures = e.TargetSpotFeatures != DeckOpsFeature.None
                    ? e.TargetSpotFeatures
                    : DeckOpsRegistry.FeatureOf(e.Deck, e.CurrentSection);   // 位子功能位标
                e.CurrentSection = e.TargetSection;
                e.TargetZone = DeckOpsRole.None;
                e.TargetSection = "";
                e.HoldingNow = true;

                // 加油位/整备位本质都是"停机位"，DeckOpsRole 只是功能标注 →
                // 折翼只看**这个位子的功能**：加油位允许折（挂满弹也允许），
                // 整备位只有**玩家真的下了整备令**之后才必须展开（整备一完成即可再折，见 DeckOpsWings.MustExtend）。
                // 直升机仍与固定翼相同：只有到起飞位才展翼（见 OnArrivedAtLaunch）。

                switch (e.CurrentZone)
                {
                    case DeckOpsRole.Fueling:
                        e.Phase = DeckOpsPhase.AtFueling;
                        // 不强制展翼：停这里可以保持折叠（原规则"加油区必须展翼"已作废）
                        // ★ **到点就自动加油**可由面板勾选关掉（用户 2026-10-13："到达加油位自动加油"）——
                        //   关掉后只是停在这儿，要玩家在面板按「加油」才加。
                        try
                        {
                            var cfgF = FlightDeckOpsConfig.Loaded;
                            if (cfgF == null || cfgF.AutoRefuelOnArrival) DeckOpsFuel.Begin(e);
                        }
                        catch { DeckOpsFuel.Begin(e); }
                        break;

                    case DeckOpsRole.Rearming:
                        e.Phase = DeckOpsPhase.AtRearming;
                        // ★ 到位**不展翼**（用户 2026-10-10："只有在点整备时才展开机翼，进整备位不展开"）——
                        //   展翼只发生在"下了整备令"那一刻：`OnLoadoutChosen` / `Service.Tick` 首次计时。
                        e.LoadoutSelectable = (e.CurrentSpotFeatures & DeckOpsFeature.Rearming) != 0;
                        e.LoadoutApplied = false;
                        e.LoadoutSwapped = false;
                        e.ServiceElapsed = 0f;
                        e.ServiceDuration = 0f;
                        break;

                    case DeckOpsRole.Parking:
                        e.Phase = DeckOpsPhase.AtParking;     // 存放区：允许折翼
                        break;

                    case DeckOpsRole.Elevator:
                        // 开到升降机存放位了：登记位次 + 挂到平台上（照原版带飞机的方式）
                        e.Phase = DeckOpsPhase.OnElevator;
                        try
                        {
                            var el = e.Deck._elevators != null
                                ? e.Deck._elevators.FirstOrDefault(x => x._sectionName == e.ElevatorTargetSection)
                                : null;
                            if (el != null)
                            {
                                int si; Vector3 spot;
                                if (DeckOpsElevatorMulti.TryAssign(e.Deck, el, e.Vehicle, out si, out spot))
                                {
                                    // ★ 停位用**甲板层**坐标：飞机是开上**上位平台**的，
                                    //   被瞬移到"平台在下位"那套机库层坐标就是"穿模"（用户 2026-10-10 报）。
                                    Vector3 deckSpot = DeckOpsLanding.DeckSpotOnDeck(e.Deck,
                                        e.ElevatorSlotPos != Vector3.zero ? e.ElevatorSlotPos : spot);
                                    e.ElevatorSlot = si; e.ElevatorSlotPos = deckSpot;
                                    e.SeatedOnElevator = true;                                              // 就地摆上位了
                                    DeckOpsElevatorOps.SeatOnSlot(e.Vehicle, el, deckSpot, e.VehicleType);   // 摆正坐姿
                                    DeckOpsElevatorOps.Attach(e.Vehicle, el);
                                    if (taxi != null) DeckOpsMove.ResyncCommand(taxi._motionController, e.Vehicle.transform);
                                }
                                try { el._incomingObjects.Remove(e.Vehicle); } catch { }
                                // ⚠ **不再 EndEmbark**：甲板这头平台本来就该在**上位**，没有 embark 要收尾；
                                //   调它会播一次"升平台"（平台已在上位，纯多余）。平台下放留给"回收"指令
                                //   （`RecallToHangar` → `BeginEmbark(recovery:true)`），届时飞机已挂到平台上、随之下去。
                            }
                        }
                        catch (Exception ex) { FlightDeckOpsDebug.Diag("FlightDeckOps: 到位挂平台异常: " + ex.Message); }
                        break;
                }

                // ★ **回收指令下达时还在路上的那架**：到梯就位后自动接着回收
                //   （见 `DeckOpsAircraft.RecallOnArrivalSection` / `RecallToHangar`）。
                //   只认"同一台梯"：玩家中途改派别的目的地时，`AssignToSection`/`SendToElevator` 会把这个记号清掉。
                if (e.CurrentZone == DeckOpsRole.Elevator
                    && !string.IsNullOrEmpty(e.RecallOnArrivalSection)
                    && string.Equals(e.RecallOnArrivalSection, e.CurrentSection, StringComparison.OrdinalIgnoreCase))
                {
                    e.RecallOnArrivalSection = "";
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 到梯就位 → 接着执行之前下的回收指令");
                    DeckOpsLanding.RecallToHangar(e);
                }
                else if (!string.IsNullOrEmpty(e.RecallOnArrivalSection))
                {
                    // 到的不是当初那台梯（改派/绕路）→ 记号作废
                    e.RecallOnArrivalSection = "";
                }

                // 刚降落的飞机：到位即进入降落后锁定（步骤5）
                if (e.JustLanded)
                {
                    DeckOpsLanding.BeginPostLandingLockdown(e);
                }

                FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 停靠" + ZoneName(e.CurrentZone)
                    + "(" + e.CurrentSection + "，位置功能：" + DeckOpsProfile.FeatureText(e.CurrentSpotFeatures) + ")");
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: OnArrivedAtZone 异常: " + ex);
            }
        }

        /// <summary>滑到起飞位了：把控制权交还**原版** TaxiToLaunchPoint 之后的整条起飞链。</summary>
        public static void OnArrivedAtLaunch(Taxi taxi, FlightDeckTask task, DeckOpsAircraft e)
        {
            try
            {
                if (task == null)
                {
                    FlightDeckOpsDebug.Warn("FlightDeckOps: " + e.DisplayName + " 到起飞位但未找到 LaunchTask");
                    return;
                }

                var lp = DeckOpsMove.ResolvePoint(e.Deck, e.TargetSection) as LaunchPoint;
                if (lp == null)
                {
                    FlightDeckOpsDebug.Warn("FlightDeckOps: " + e.DisplayName + " 起飞位解析失败: " + e.TargetSection);
                    return;
                }

                // 照抄 TaxiToLaunchPoint.TryGetLaunchPoint 的占位动作，但不重新规划路径
                task._launchPoint = lp;
                lp._lastAssigned = GameTime.missionElapsedTime;
                if (e.Deck._baseObject is Vessel)
                {
                    if (!lp._incomingObjects.Contains(e.Vehicle)) lp._incomingObjects.Add(e.Vehicle);
                    lp._serviceState = FlightDeckPoint.ServiceState.Launching;
                }

                // ★ **到达起飞位自动起飞**（用户 2026-10-17，默认开）：关掉时**停在起飞位待命**
                //   （`AtLaunchReady`），等玩家在面板/右键菜单按「起飞」再交还原版（`LaunchFromLaunchPoint`）。
                bool auto = true;
                try { var cfg = FlightDeckOpsConfig.Loaded; auto = cfg == null || cfg.AutoLaunchOnArrival; }
                catch { /* 忽略 */ }

                if (!auto)
                {
                    e.LaunchTaxi = taxi;
                    e.LaunchTask = task;
                    e.CurrentZone = DeckOpsRole.None;
                    e.CurrentSection = lp._sectionName;     // 占着这个起飞位（`SpotClaimedBy` 会挡住别人）
                    e.CurrentSpotFeatures = DeckOpsFeature.None;
                    e.TargetZone = DeckOpsRole.None;
                    e.TargetSection = "";
                    e.Phase = DeckOpsPhase.AtLaunchReady;
                    e.HoldingNow = true;
                    e.LaunchReadySection = lp._sectionName;
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 抵达起飞位 "
                        + lp._sectionName + "，停住待命（自动起飞已关，按「起飞」放飞）");
                    return;
                }

                HandOverToVanilla(e, taxi, task, lp);
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: OnArrivedAtLaunch 异常: " + ex);
            }
        }

        /// <summary>
        /// **把飞机交还原版起飞链**（自动起飞、或玩家按「起飞」时走这里）。
        ///
        /// ★ 交还原版起飞前，先把任务换成"原版起飞链"（用户 2026-10-11："有架飞机在起飞位无法起飞"）。
        ///   降落后移交（`ToPostLanding`）给飞机挂的是 **`RecoveryTask`**（停在 `ClearRunway`、被
        ///   `DeckOpsHoldClearRunwayPatch` 钉住）。交还时清空 `_waypoints` 之后，原版推进的是**降落链**：
        ///   `DeckOpsLanding.HandleTaxi` 一看 `taxi is ClearRunway` 就 `DetachFromRecovery` ⇒ 把它拉回
        ///   `PostLanding`（而且还一直占着降落点，把后面的飞机全堵在排队区）。
        ///   出库的飞机没这问题 —— 它们挂的本来就是 `LaunchTask`。详见 `EnsureVanillaLaunchTask`。
        /// </summary>
        /// <summary>
        /// 交还原版起飞后卡在 `OffsetAtLaunchPoint` 的兜底：重新贴正到起飞位 + 再推一次状态。
        /// 原版 `IsFinished` 要 `_waypoints.Count==0 && |YawError|<0.5°`；姿态差一点就永远不动。
        /// </summary>
        private static bool RecoverStuckLaunch(DeckOpsAircraft e)
        {
            try
            {
                var deck = e.Deck;
                var veh = e.Vehicle;
                if (deck == null || veh == null) return false;

                LaunchTask lt = null;
                if (deck.FlightDeckTasks != null)
                    foreach (var t in deck.FlightDeckTasks)
                    {
                        if (t is LaunchTask c && c.Vehicle != null && ReferenceEquals(c.Vehicle, veh))
                        { lt = c; break; }
                    }
                if (lt == null)
                {
                    FlightDeckOpsDebug.Warn("FlightDeckOps: " + e.DisplayName + " 起飞卡住，但找不到 LaunchTask");
                    return false;
                }

                LaunchPoint lp = lt._launchPoint;
                if (lp == null && !string.IsNullOrEmpty(e.LastLaunchPointSection))
                    lp = ResolveLaunchPoint(deck, e.LastLaunchPointSection);
                if (lp == null)
                {
                    FlightDeckOpsDebug.Warn("FlightDeckOps: " + e.DisplayName + " 起飞卡住，但找不到起飞位");
                    return false;
                }

                lt._launchPoint = lp;
                try { var el = ElevatorFor(deck, lp, e); if (el != null) lt._elevator = el; } catch { /* 忽略 */ }
                // 直接贴正到起飞位（位置/航向），让原版的 YawError 收敛
                try { veh.setTaxiPositionAndRotation(lp._position, lp._rotation); } catch { /* 忽略 */ }
                try
                {
                    var ac = veh as Aircraft;
                    if (ac?.Motioncontroller != null)
                        DeckOpsMove.ResyncCommand(ac.Motioncontroller, veh.transform);
                }
                catch { /* 忽略 */ }
                try { lt._stateMachine.SetStateByName("OffsetAtLaunchPoint"); }
                catch (Exception ex)
                {
                    FlightDeckOpsDebug.Warn("FlightDeckOps: " + e.DisplayName
                        + " 重新推进 OffsetAtLaunchPoint 失败: " + ex.Message);
                    return false;
                }

                FlightDeckOpsDebug.Warn("FlightDeckOps: " + e.DisplayName + " 在起飞位 "
                    + (lp._sectionName ?? "?") + " 卡住 12s → 已重新贴正并推进 OffsetAtLaunchPoint");
                return true;
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: RecoverStuckLaunch 异常: " + ex.Message);
                return false;
            }
        }

        private static void HandOverToVanilla(DeckOpsAircraft e, Taxi taxi, FlightDeckTask task, LaunchPoint lp)
        {
            try
            {
                // ★ **交还原版起飞前，先把任务换成"原版起飞链"**（用户 2026-10-11："有架飞机在起飞位无法起飞"）。
                EnsureVanillaLaunchTask(e, lp);

                // 清空 waypoint：TaxiToLaunchPoint.IsFinished 要求 (_waypoints.Count==0 && _launchPoint!=null)
                if (taxi != null && taxi._waypoints != null) taxi._waypoints.Clear();
                if (taxi != null && taxi._motionController != null)
                {
                    taxi._motionController.CommandVelocity = 0f;
                    DeckOpsMove.ReleaseHold(taxi._motionController);   // 解除拦停，交还原版起飞链
                }

                // 直升机不再由 mod 展翼（2026-10-10：机翼时机全归原版 —— 原版
                // `TaxiToLaunchPoint.onEnter` / `Spawn.onEnter` 的 `SetCodeAnimsForTaxi` 已经展过）。

                e.CurrentSection = "";
                e.TargetSection = "";
                e.Phase = DeckOpsPhase.Launching;   // 从此放行原版链
                e.LaunchElapsed = 0f;               // "起飞"显示计时从这一刻起算（见 LaunchingMaxSeconds）
                e.LaunchTaxi = null;
                e.LaunchTask = null;
                e.LaunchReadySection = "";
                e.LastLaunchPointSection = lp != null ? (lp._sectionName ?? "") : "";

                FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 抵达起飞位 "
                    + lp._sectionName + "，交还原版起飞流程");
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: HandOverToVanilla 异常: " + ex);
            }
        }

        /// <summary>
        /// **放飞停在起飞位待命的飞机**（用户 2026-10-17：「起飞」按钮/右键项）。
        /// 只有 `AtLaunchReady` 相位能用 —— 交还原版后相位变 `Launching`，原版链自己起飞。
        /// </summary>
        public static bool LaunchFromLaunchPoint(DeckOpsAircraft e)
        {
            try
            {
                if (e == null || e.Deck == null)
                    return Reject("MsgRejNoUnit", "指令被拒绝：未找到该飞机或甲板", "rejected: no such aircraft/deck");
                if (e.Phase != DeckOpsPhase.AtLaunchReady)
                    return Reject("MsgRejNotOnLp", "${Name} 不在起飞位待命（当前 ${Ph}）",
                        "${Name}: not holding on a launch point (${Ph})",
                        "Name", e.DisplayName, "Ph", DeckOpsPanelRoot.PhaseName(e.Phase));
                var lp = ResolveLaunchPoint(e.Deck, e.CurrentSection);
                if (lp == null)
                    return Reject("MsgRejNoLp", "${Name} 指令被拒绝：未找到起飞位 ${Sec}",
                        "${Name}: rejected — launch point ${Sec} not found",
                        "Name", e.DisplayName, "Sec", e.CurrentSection);

                var taxi = e.LaunchTaxi;
                var task = e.LaunchTask;
                if (task == null && taxi != null) task = taxi._flightDeckTask;      // 兜底
                if (task == null && e.Deck.FlightDeckTasks != null)                 // 再兜底：按载机反查
                {
                    for (int i = 0; i < e.Deck.FlightDeckTasks.Count; i++)
                    {
                        var t = e.Deck.FlightDeckTasks[i];
                        if (t != null && ReferenceEquals(t.Vehicle, e.Vehicle)) { task = t; break; }
                    }
                }
                if (task == null)
                    return Reject("MsgRejNoTask", "${Name} 指令被拒绝：找不到原版甲板任务",
                        "${Name}: rejected — vanilla deck task not found", "Name", e.DisplayName);

                task._launchPoint = lp;
                HandOverToVanilla(e, taxi, task, lp);
                return true;
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: LaunchFromLaunchPoint 异常: " + ex);
                return false;
            }
        }

        /// <summary>
        /// **交还原版起飞前，确保飞机挂的是"原版起飞链"的任务**（`LaunchTask`）。
        ///
        /// 为什么要这一步（用户 2026-10-11："有架飞机在起飞位无法起飞"）：
        /// 出库的飞机挂的是 `LaunchTask`（状态机停在 `TaxiToLaunchPoint`，靠 mod 两个 hold 补丁钉住），
        /// 交还时清空 `_waypoints` → 原版直接推进到 `OffsetAtLaunchPoint → PreFlightAnim → PlaneTakeOff` ✔。
        /// 而**降落后移交**（`ToPostLanding`）给飞机挂的是 **`RecoveryTask`**（停在 `ClearRunway`）——
        /// 清空 waypoints 后原版推进的是**降落链**：`DeckOpsLanding.HandleTaxi` 一看到 `taxi is ClearRunway`
        /// 就 `DetachFromRecovery`，把飞机**拉回 `PostLanding`**（就地停在降落点）⇒ 起飞位上永远不起飞；
        /// 而且它还一直占着那个降落点（用户那艘舰只有 `RecoveryPoint1` 收固定翼）⇒ 后面的飞机全堵在排队区。
        ///
        /// 做法：新建一个 `LaunchTask`（状态直接设 `TaxiToLaunchPoint`，跳过 Spawn/升降机那一串），
        /// `_launchPoint` 指向**我们刚派它去的那个位**（不让原版再挑），并补上原版 `TryGetLaunchPoint()`
        /// 里那几步登记；最后把旧的 `RecoveryTask` 摘掉（否则它每帧还在 tick，会把飞机拖去升降机回收）。
        /// </summary>
        /// <summary>
        /// **换任务要排队到下一帧做**（用户 2026-10-15：**"一到起飞位就崩"**）。
        ///
        /// 原版堆栈：
        /// <code>
        /// InvalidOperationException: Collection was modified; enumeration operation may not execute.
        ///   at System.Collections.Generic.List`1+Enumerator[T].MoveNextRare ()
        ///   at SeaPower.FlightDeck.OnFixedUpdate ()
        /// </summary>
        /// 原因：`EnsureVanillaLaunchTask` 会在 **`Taxi.onFixedUpdate` 的 Prefix** 里被调
        /// （飞机贴正到起飞位那一刻、`DeckOpsMove.Tick` 驱动到位处理），也就是说它跑在
        /// **原版 `FlightDeck.OnFixedUpdate` 的调用链内** —— 这时 `addFlightDeckTask` /
        /// `removeFlightDeckTask` 动的正是原版此刻正在遍历的那张任务表 ⇒ 必抛。
        /// ⇒ 这里只**登记**，真正的换任务交给 `FlightDeckOpsDriver.Update`（`TickLaunchSwaps`）
        ///   在帧循环的安全时机执行（延后一帧对逻辑没有影响）。
        /// </summary>
        private static readonly List<KeyValuePair<DeckOpsAircraft, LaunchPoint>> PendingLaunchSwap =
            new List<KeyValuePair<DeckOpsAircraft, LaunchPoint>>();

        /// <summary>把"要换成原版起飞任务"这件事登记下来（真正的替换在 <see cref="TickLaunchSwaps"/>）。</summary>
        public static void EnsureVanillaLaunchTask(DeckOpsAircraft e, LaunchPoint lp)
        {
            if (e == null || e.Vehicle == null) return;
            for (int i = 0; i < PendingLaunchSwap.Count; i++)
                if (ReferenceEquals(PendingLaunchSwap[i].Key, e)) return;      // 同一架只排一次
            PendingLaunchSwap.Add(new KeyValuePair<DeckOpsAircraft, LaunchPoint>(e, lp));
            // ★ **在换任务之前不许 `HandleTaxi` 把它摘出回收链**：那一帧里任务还是
            //   `RecoveryTask` + `ClearRunway`，`DeckOpsLanding.HandleTaxi` 会把飞机当成"降落收尾"
            //   拉回 `PostLanding`（用户 2026-10-15："到了起飞位又不起飞了"）。
            e.AwaitingLaunchSwap = true;
        }

        /// <summary>由 `FlightDeckOpsDriver.Update` 每帧调用：真正执行排队的换任务。</summary>
        public static void TickLaunchSwaps()
        {
            if (PendingLaunchSwap.Count == 0) return;
            var todo = new List<KeyValuePair<DeckOpsAircraft, LaunchPoint>>(PendingLaunchSwap);
            PendingLaunchSwap.Clear();
            for (int i = 0; i < todo.Count; i++)
            {
                var e = todo[i].Key;
                // 打点（用户 2026-10-15："又崩了"——日志停在起飞那一下，看不出死在哪一步）
                FlightDeckOpsDebug.Diag("FlightDeckOps: [换任务] 开始 " + (e != null ? e.DisplayName : "?")
                    + "（起飞位 " + (todo[i].Value != null ? todo[i].Value._sectionName : "未定") + "）");
                try { ApplyLaunchSwap(e, todo[i].Value); }
                catch (Exception ex) { FlightDeckOpsDebug.Warn("FlightDeckOps: 换原版起飞任务异常: " + ex.Message); }
                finally { if (e != null) e.AwaitingLaunchSwap = false; }   // 换完（或失败）就解除"别摘链"的临时锁
                FlightDeckOpsDebug.Diag("FlightDeckOps: [换任务] 完成 " + (e != null ? e.DisplayName : "?"));
            }
        }

        private static void ApplyLaunchSwap(DeckOpsAircraft e, LaunchPoint lp)
        {
            try
            {
                var deck = e.Deck;
                var veh = e.Vehicle;
                if (deck == null || veh == null || e.VehicleType == null) return;

                var tasks = deck.FlightDeckTasks;
                var kill = new List<RecoveryTask>();
                LaunchTask live = null;
                if (tasks != null)
                    foreach (var t in tasks)
                    {
                        if (t == null || !ReferenceEquals(t.Vehicle, veh)) continue;
                        var found = t as LaunchTask;
                        if (found != null) live = found;                 // 已经是起飞链
                        else { var rt = t as RecoveryTask; if (rt != null) kill.Add(rt); }
                    }
                if (live != null)
                {
                    // 已经是 LaunchTask（出库链，或降落后被 `EnsureVanillaLaunchTask(e, null)` 转成的
                    // "甲板待机"态），状态机停在 **`TaxiToLaunchPoint`**。
                    //
                    // ★★ **交还起飞时必须把它推进到 `OffsetAtLaunchPoint`**（用户 2026-10-17：
                    //   "降落后的飞机重新起飞后，除非我操作，否则一直卡在起飞状态不动"）：
                    //   以前这里只在梯不一致时改 `_elevator` 就 return，状态机留在 `TaxiToLaunchPoint`；
                    //   原版从那一格往下是 "关舱门 → 升梯" 那套**出库链**，对"已经在起飞位上"的飞机
                    //   条件永远凑不齐 ⇒ `Launching` 一直卡到 `LaunchingMaxSeconds` 超时。
                    //   `OffsetAtLaunchPoint` 才是"已经在起飞位、对准 → PreFlightAnim → 起飞"那一格。
                    if (lp != null)
                    {
                        var el2 = ElevatorFor(deck, lp, e);
                        if (el2 != null) live._elevator = el2;
                        live._launchPoint = lp;                    // **无条件**：不依赖梯是否变化
                        try { live._stateMachine.SetStateByName("OffsetAtLaunchPoint"); }
                        catch (Exception ex) { FlightDeckOpsDebug.Warn("FlightDeckOps: 推进 OffsetAtLaunchPoint 失败: " + ex.Message); }
                        FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 起飞位 " + lp._sectionName
                            + " → 状态推进 OffsetAtLaunchPoint（已在起飞位，交还原版）");
                    }
                    return;
                }

                var el = ElevatorFor(deck, lp, e);
                if (el == null)
                {
                    FlightDeckOpsDebug.Warn("FlightDeckOps: " + e.DisplayName + " 交还起飞失败：未找到可用升降机");
                    return;
                }

                var ltp = new LaunchTaskParameters();
                try { if (deck._vehiclesOnBoard != null) ltp._vehicleIndex = deck._vehiclesOnBoard.IndexOf(e.VehicleType); }
                catch { /* 忽略 */ }
                ltp._loadoutIndex = e.LoadoutIndex;
                ltp._launchCount = 1;

                // 细分打点（用户 2026-10-15："又崩了"，而且崩在"开始"与"完成"之间）——
                // 下次日志里最后一行就能指到**具体哪一步**。
                FlightDeckOpsDebug.Diag("FlightDeckOps: [换任务] a 建 LaunchTask 前");
                var lt = new LaunchTask(deck, e.VehicleType, veh, el, ltp);
                FlightDeckOpsDebug.Diag("FlightDeckOps: [换任务] b LaunchTask 已建，挂到甲板");
                lt._launchPoint = lp;                        // 知道目标位就先用它（`lp == null` 时留给原版自己挑）
                deck.addFlightDeckTask(lt, false);
                FlightDeckOpsDebug.Diag("FlightDeckOps: [换任务] c 已挂到甲板，推 "
                    + (lp != null ? "OffsetAtLaunchPoint" : "TaxiToLaunchPoint"));
                // ★ **推到"在起飞位就位"那一格，不是 `TaxiToLaunchPoint`**（用户 2026-10-15："又不起飞了"）：
                //   `TaxiToLaunchPoint` 在原版 `LaunchTask` 里的语义是"**从升降机滑向起飞位**"，
                //   它的后续转移接的是"关舱门 / 降梯 / …"那一套 ⇒ 我们的飞机（**已经被 mod 开到起飞位上**了）
                //   一旦进这个状态，原版会按"从梯出发"那条链往下跑，结果又滑回升降机
                //   （日志实证：三架 F-14A 跑到 Elevator2/4/3 上待着）。
                //   `OffsetAtLaunchPoint` 才是"已经在起飞位上、对准"的那一格 —— 后面接
                //   `PreFlightAnim → PlaneTakeOff`，真起飞。
                //   顺带：这个状态不调 `GetTaxiPath`，原版那套**穷举寻路**也就不会跑
                //   （那就是上一版崩溃的地方），一举两得。
                // ★★ **推到哪一格，看有没有"目标起飞位"**（用户 2026-10-16："降落的飞机，指定目标点之后，
                //    会不受控制滑动并 NRE"）：
                //    · `lp != null`（飞机已开到起飞位、要交还起飞）→ `OffsetAtLaunchPoint`：后面接
                //      `PreFlightAnim → PlaneTakeOff`，且它不调 `GetTaxiPath`（原版穷举寻路不会跑）。
                //    · `lp == null`（降落后刚被派活／只是转成"甲板待机"）→ **`TaxiToLaunchPoint`**：
                //      这才是"由 mod 钉住、等指令"的那一格（`DeckOpsHoldDrivePatch` 接管 onFixedUpdate、
                //      `DeckOpsHoldOnDeckPatch` 让它 `IsFinished == false`）。也正是
                //      `DeckOpsLanding.ReleaseLandingHold` 当初写下的意图："换成出库态的 LaunchTask
                //      （状态 `TaxiToLaunchPoint`，仍由 mod 驱动、等指令）"。
                //
                // ⚠ 旧代码**一律**推 `OffsetAtLaunchPoint`，而它 `onEnter` 第一行就是
                //   `float num = _flightDeckTask._launchPoint._rotation;`（反编译 `OffsetAtLaunchPoint.cs:38`）
                //   ⇒ `_launchPoint == null` 时**直接 NRE**，后面的 `_waypoints.Clear()` / `CommandVelocity` /
                //   `CommandPosition` **一行都没执行** ⇒ 这架飞机被原版与 mod 两边抢着驱动 ⇒
                //   "不受控制地滑动 + 一直刷 NRE"。日志实证：`[WARN] 推进 OffsetAtLaunchPoint 失败:
                //   Object reference not set to an instance of an object`，之后 34 秒一直 `MovingToZone 区=None`。
                var entryState = lp != null ? "OffsetAtLaunchPoint" : "TaxiToLaunchPoint";
                try { lt._stateMachine.SetStateByName(entryState); }
                catch (Exception ex) { FlightDeckOpsDebug.Warn("FlightDeckOps: 推进 " + entryState + " 失败: " + ex.Message); }
                FlightDeckOpsDebug.Diag("FlightDeckOps: [换任务] d 已推进 " + entryState);

                // ⚠ 原版 `TaxiToLaunchPoint.onEnter` 会 `SetCodeAnimsForTaxi()`（**瞬间**把起落架/座舱盖/机翼
                //   摆成滑行姿态：起落架放下、舱盖关、机翼展开 —— 它取的是 `Gear_Retract` 的**第 0 帧＝放下**）。
                //   用户 2026-10-11："我降落后，一指派位置他就直接播放收起落架动画"（＝不要这个）。
                //   所以：**刚落下来的**（起落架还是放下的，`DeckGearRetracted == false`）换完任务就把起落架
                //   **瞬间复位成放下**，视觉上不打断"降落姿态"；出库的飞机本来就是收着的、也不会走这一支。
                if (!e.DeckGearRetracted)
                {
                    // ⚠ ① **不播动画**（用 `SetCodeAnim` 瞬间置位，不用 `PlayCodeAnim`）；
                    //   ② **姿态键要写 `Gear_Retract`**：动画 ini 里 `[Left_Gear_Retract]` 的
                    //   **Time1（第 0 帧）= 起落架放下**（旋转 0），最后一帧才是收起 ——
                    //   所以 `SetCodeAnim("Gear_Retract")`（取第 0 帧）＝**放下**，
                    //   而 `SetCodeAnim("Gear_Extend")`（取第 0 帧）反而是**收起**。
                    //   之前用 `PlayCodeAnim("Gear_Extend")` 会播一遍"展开起落架"动画
                    //   （用户 2026-10-12："落地后做了一个展开起落架的动画"）。
                    try { if (veh != null) veh.SetCodeAnim("Gear_Retract"); } catch { /* 忽略 */ }
                }

                // 原版 `TryGetLaunchPoint()` 里那几步登记，我们跳过它就得自己补
                // （`lp == null`＝还没定起飞位，这几步不适用；旧代码在这里也是 NRE，只是被 catch 吞了）
                if (lp != null)
                try
                {
                    if (lp._incomingObjects != null && !lp._incomingObjects.Contains(veh)) lp._incomingObjects.Add(veh);
                    lp._serviceState = FlightDeckPoint.ServiceState.Launching;
                    lp._lastAssigned = GameTime.missionElapsedTime;
                }
                catch { /* 忽略 */ }

                FlightDeckOpsDebug.Diag("FlightDeckOps: [换任务] e 拆旧任务（" + kill.Count + " 个）");
                for (int i = 0; i < kill.Count; i++)
                { try { deck.removeFlightDeckTask(kill[i]); } catch { /* 忽略 */ } }
                FlightDeckOpsDebug.Diag("FlightDeckOps: [换任务] f 旧任务已拆");

                FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 交还原版前换任务：RecoveryTask → "
                    + "LaunchTask（" + entryState + "，"
                    + (lp != null ? "起飞位 " + lp._sectionName : "起飞位未定（甲板待机，等指令）")
                    + "，梯 " + (el != null ? el._sectionName : "?") + "）");
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: EnsureVanillaLaunchTask 异常: " + ex.Message);
            }
        }

        /// <summary>
        /// 交还原版起飞时，`LaunchTask` 要挂哪台升降机：
        /// 先按 `Elevator._launchPoints` 反查"**这个起飞位归哪台梯**"（注意这是**给位子找梯**，
        /// 与"给飞机挑起飞位"是两回事，用户 2026-10-11 只要求后者不读关联），
        /// 查不到就退回飞机自己记录的那台梯，再不行用第一台。
        /// </summary>
        private static Elevator ElevatorFor(FlightDeck deck, LaunchPoint lp, DeckOpsAircraft e)
        {
            try
            {
                if (deck != null && deck._elevators != null && lp != null && !string.IsNullOrEmpty(lp._sectionName))
                {
                    int idx = -1;
                    if (lp._sectionName.StartsWith("LaunchPoint", StringComparison.OrdinalIgnoreCase))
                        int.TryParse(lp._sectionName.Substring("LaunchPoint".Length), out idx);
                    if (idx > 0)
                        for (int i = 0; i < deck._elevators.Count; i++)
                        {
                            var el = deck._elevators[i];
                            if (el != null && el._launchPoints != null && el._launchPoints.Contains(idx)) return el;
                        }
                }
            }
            catch { /* 忽略 */ }

            var own = DeckOpsElevatorOps.Find(deck, e != null ? e.ApproachElevatorSection : null);
            if (own != null) return own;
            try { if (deck != null && deck._elevators != null && deck._elevators.Count > 0) return deck._elevators[0]; }
            catch { /* 忽略 */ }
            return null;
        }

        // ------------------------------------------------------------------
        //  每帧作业
        // ------------------------------------------------------------------

        /// <summary>由 Driver 每帧调，推进加油/整备/锁定/回收。</summary>
        public static void TickJobs(float dt)
        {
            try
            {
                // ⚠ **必须拷一份再遍历**：`Snapshot()` 返回的就是运行时那张 `Active` 表本身，
                //   而 `TickRecall` 收尾时会 `Forget()`（从表里 Remove）——
                //   直接在原表上 for 会把被删项**后面那一架跳过这一帧**（两架同梯回收时刚好会踩到）。
                var list = new List<DeckOpsAircraft>(FlightDeckOpsRuntime.Snapshot());
                for (int i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    if (e == null) continue;

                    // 降落后锁定倒计时（步骤5）
                    if (e.LockdownRemaining > 0f)
                    {
                        // ★ **低油着舰：加油到"起飞门限"以上就立刻解除锁定**（用户 2026-10-13："当最低油量着舰后，
                        //   仍然被降落锁定。应该在加油高于 15% 后清除锁定状态"）—— 不满门限本来也派不出去，
                        //   没必要再让玩家干等那 120s。落舰时油就 ≥ 门限的**不**置这个标记（照走正常锁定）。
                        if (e.LandedLowFuel && FuelFraction(e) >= DeckOpsTuning.LaunchFuelThreshold(e.Deck))
                        {
                            e.LandedLowFuel = false;
                            e.LockdownRemaining = 0f;
                            if (e.Phase == DeckOpsPhase.PostLanding) e.Phase = DeckOpsPhase.AtParking;
                            FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName
                                + " 油量已到起飞门限（" + (FuelFraction(e) * 100f).ToString("0") + "%），降落锁定提前解除");
                        }
                        else
                        {
                            e.LockdownRemaining -= dt;
                            if (e.LockdownRemaining <= 0f)
                            {
                                e.LockdownRemaining = 0f;
                                if (e.Phase == DeckOpsPhase.PostLanding) e.Phase = DeckOpsPhase.AtParking;
                                FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 降落后锁定结束，可再次调度");
                            }
                        }
                    }

                    // 起飞交还原版后：等原版 LaunchTask 走完（_flightDeckState 被清空）即视为已升空
                    if (e.Phase == DeckOpsPhase.Launching && e.Vehicle != null)
                    {
                        e.LaunchElapsed += dt;
                        string fdState = e.Vehicle._flightDeckState ?? "";
                        bool vanillaDone = string.IsNullOrEmpty(fdState);
                        bool inFlight = false;
                        try
                        {
                            if (e.Vehicle is Aircraft acNow) inFlight = acNow._isInFlight;
                            else if (e.Vehicle is Helicopter hNow) inFlight = hNow._isInFlight;
                        }
                        catch { /* 忽略 */ }

                        // ★ 诊断：交还原版后每 3 游戏秒打一条状态快照，判断到底卡在哪个原版状态
                        //   （用户 2026-11-14："到了起飞位，停不稳"）。排查完可删。
                        {
                            int diagBucket = (int)(e.LaunchElapsed / 3f);
                            if (diagBucket != e.LaunchDiagBucket)
                            {
                                e.LaunchDiagBucket = diagBucket;
                                string mcText = "";
                                try
                                {
                                    MotionController mc = null;
                                    if (e.Vehicle is Aircraft acD) mc = acD.Motioncontroller;
                                    else if (e.Vehicle is Helicopter hD) mc = hD.Motioncontroller;
                                    if (mc != null)
                                        mcText = " v=" + mc.Velocity.ToString("0.000")
                                               + " cmdV=" + mc.CommandVelocity.ToString("0.000")
                                               + " yawErr=" + mc.YawError.ToString("0.00")
                                               + " thrust=" + mc.ThrustForce.ToString("0")
                                               + " cmdHeading=" + mc.CommandHeading.ToString("0.0");
                                }
                                catch { /* 忽略 */ }
                                FlightDeckOpsDebug.Info("FlightDeckOps: [起飞诊断] " + e.DisplayName
                                    + " t=" + e.LaunchElapsed.ToString("0.0") + "s state=" + fdState
                                    + " y=" + e.Vehicle.transform.localPosition.y.ToString("0.000")
                                    + " inFlight=" + inFlight + mcText);
                            }
                        }

                        // ★ **起飞位卡住看门狗**（用户 2026-10-18："AI 甲板调度的航母，
                        //   有时候会在起飞位卡飞机不起飞"）。
                        //   原版 `OffsetAtLaunchPoint.IsFinished` 要求 `|YawError| < 0.5°`；
                        //   交还时姿态没对准，原版会一直等，飞机就停在起飞位。
                        //   12 游戏秒还没走 → 重新贴正到起飞位并再推进一次状态。
                        if (!vanillaDone && !inFlight && e.LaunchElapsed > 12f)
                        {
                            bool recovered = false;
                            if (fdState == "OffsetAtLaunchPoint")
                                recovered = RecoverStuckLaunch(e);
                            else if (fdState == "PreFlightAnim" && e.LaunchElapsed > 25f)
                            {
                                // 起飞前动画一直不结束 → 强制清标志，让原版进 PlaneTakeOff
                                try { e.Vehicle._playingCodeAnims = false; } catch { /* 忽略 */ }
                                FlightDeckOpsDebug.Warn("FlightDeckOps: " + e.DisplayName
                                    + " 起飞前动画卡住 25s → 强制结束动画状态");
                                recovered = true;
                            }
                            if (recovered) e.LaunchElapsed = 0f;
                        }

                        // ★ **"起飞"最多显示 `LaunchingMaxSeconds` 秒**（用户 2026-10-16："起飞需要设定
                        //   最大显示时间，大致和 log 第一次起飞后切换时间相等"）——日志实测"交还原版 → 已升空"
                        //   约 48–50 s；原版万一一直不清 `_flightDeckState`（卡弹射/甲板阻塞），
                        //   面板会永远显示"起飞"、这架也一直挂在本舰甲板名单里。
                        float maxSec = DeckOpsTuning.LaunchingMaxSeconds(e.Deck);
                        bool timedOut = maxSec > 0f && e.LaunchElapsed >= maxSec;
                        bool stillOnDeck = !inFlight;
                        if (timedOut && !vanillaDone && stillOnDeck)
                        {
                            // 到上限了人还在甲板上：**不能**改成"已升空"，否则这架会变成
                            // 没人管的幽灵（物理上还在起飞位）。保持 Launching，让看门狗继续
                            // 每 12 s 重试一次（日志会打出来）。
                            FlightDeckOpsDebug.Warn("FlightDeckOps: " + e.DisplayName
                                + " 起飞超过 " + maxSec.ToString("0") + " s 仍在甲板（状态 "
                                + (string.IsNullOrEmpty(fdState) ? "?" : fdState) + "）→ 继续重试，不标记已升空");
                            e.LaunchElapsed = 0f;
                        }
                        else if (vanillaDone || timedOut)
                        {
                            e.Phase = DeckOpsPhase.Airborne;
                            e.CurrentSection = "";
                            e.CurrentZone = DeckOpsRole.None;
                            e.CurrentSpotFeatures = DeckOpsFeature.None;   // 同上：别把甲板上那个位子的功能带上天
                            e.Job = DeckOpsSpotJob.None;
                            FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + (vanillaDone
                                ? " 已升空，脱离甲板管理"
                                : (" 起飞状态已到上限 " + maxSec.ToString("0") + " s（原版没清甲板状态）→ 按已升空收尾")));
                        }
                    }

                    // **加油与整备互斥：同一时刻只做一件**（用户 2026-10-10：
                    // "加油和整备虽然在同一个位置，但是不应该同时进行 —— 整备只影响挂载，加油只影响机内油量"）。
                    // 做哪件由玩家下的令决定（`e.Job`）；没明确下过令才按相位推：
                    // 整备位就跑整备、加油位就跑加油。
                    // ⚠ **只要停着就按 `e.Job` 推进作业**（不再限定相位正好是 `AtFueling/AtRearming`）——
                    //   以前别的相位下（比如刚着舰的 `PostLanding`）已经开工的作业**秒数根本不动、
                    //   也永远做不完**（用户 2026-10-14："降落后直接开始原地加油且不读秒"）。
                    //   能不能推还是看这个位子支不支持那项作业（`canFuel`/`canServ`）。
                    if (e.IsParked)
                    {
                        bool canFuel = (e.CurrentSpotFeatures & DeckOpsFeature.Fueling) != 0;
                        bool canServ = (e.CurrentSpotFeatures & DeckOpsFeature.Rearming) != 0;
                        var job = e.Job;
                        if (job == DeckOpsSpotJob.None)
                            job = e.Phase == DeckOpsPhase.AtRearming ? DeckOpsSpotJob.Service
                                : e.Phase == DeckOpsPhase.AtFueling  ? DeckOpsSpotJob.Fuel
                                : DeckOpsSpotJob.None;
                        if (job == DeckOpsSpotJob.Service && canServ) DeckOpsService.Tick(e, dt);
                        else if (job == DeckOpsSpotJob.Fuel && canFuel) DeckOpsFuel.Tick(e, dt);
                    }
                    switch (e.Phase)
                    {
                        case DeckOpsPhase.Recalling:
                            DeckOpsLanding.TickRecall(e, dt);
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: TickJobs 异常: " + ex);
            }
        }

        // ------------------------------------------------------------------
        //  辅助
        // ------------------------------------------------------------------

        /// <summary>在某区里找一个没被别的飞机占用的点。</summary>
        public static string FindFreeSpot(FlightDeck deck, DeckOpsRole role, DeckOpsAircraft self)
        {
            if (!DeckOpsRegistry.TryGet(deck, out var profile) || profile == null) return null;
            var points = profile.PointsOf(role);
            if (points == null || points.Count == 0) return null;

            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = FlightDeckOpsRuntime.Snapshot();
            for (int i = 0; i < list.Count; i++)
            {
                var o = list[i];
                if (o == null || ReferenceEquals(o, self)) continue;
                if (o.Deck != null && !ReferenceEquals(o.Deck, deck)) continue;
                if (!string.IsNullOrEmpty(o.CurrentSection)) used.Add(o.CurrentSection);
                if (!string.IsNullOrEmpty(o.TargetSection)) used.Add(o.TargetSection);
            }

            // ★ **挑"最近"的那个空闲位子**（用户 2026-10-13："前往整备位不应该是找最近的整备位吗，
            //   路径看起来是 33、34、35 更近"）—— 以前是"声明顺序里**第一个**空闲的"，跟远近无关。
            //   口径与"挑起飞位"一致：**按滑行路线总长**取最短；没路线的先放着，
            //   全都没路线时才退化成**直线距离**（不然可能挑一个根本开不过去的）。
            var from = DeckOpsMove.CurrentPoint(self);
            string best = null, bestNoRoute = null;
            float bestLen = float.MaxValue, bestNoRouteD = float.MaxValue;
            for (int i = 0; i < points.Count; i++)
            {
                string sec = points[i];
                if (string.IsNullOrEmpty(sec) || used.Contains(sec)) continue;
                // ★ **必须是"现在真能用"的位子**（用户 2026-10-13："前往整备位和前往加油位也应该从可用中寻找"）——
                //   口径与自动派位（`TryAutoClearLandingArea`）完全一致 `SpotUsable`：没被别人占/预定、
                //   没被**开着的**起降位或**正被使用**的升降机互斥、也没被单向排斥挡住。
                //   以前只查"有没有人占"，挑出来的位子 `AssignToSection` 还会再拒一次
                //   （"指令被拒绝：${Sec} 与开着的点位互斥"）—— 明明别处有空位却白跑一趟。
                //   注：**"整备+加油"一体的点同时进 `RearmingPoints` 与 `FuelingPoints`**，
                //   所以两种"去…位"都能把它们当候选（`PointsOf` 就是按功能位标分的那两张表）。
                if (!SpotUsable(deck, sec, self)) continue;
                var to = DeckOpsMove.ResolvePoint(deck, sec);
                if (to == null) continue;
                if (from != null)
                {
                    var r = DeckOpsMove.BuildRoute(deck, from, to);
                    if (r != null && r.Count > 0)
                    {
                        float len = RouteLength(MeasureFrom(self, from), r);
                        if (len < bestLen) { bestLen = len; best = sec; }
                        continue;
                    }
                }
                float d = from != null ? Vector3.Distance(MeasureFrom(self, from), to._position) : 0f;
                if (d < bestNoRouteD) { bestNoRouteD = d; bestNoRoute = sec; }
            }
            return best ?? bestNoRoute;
        }

        /// <summary>
        /// 挑一台**最近又真能用**的升降机给这架飞机（`GoToElevator` 用）；一台都没有 → null。
        ///
        /// "能用"＝① 上面还有**这个机型**能占的空存放位（`CanAssignFor`：只试不占，含双点白名单）；
        /// ② 没被与它互斥的点位挡着（那个点上停着人 —— `SendToElevator` 同一套判据）；
        /// ③ 没被"正在进场降落的那架"预定（`ReservedForLanding`，抢了它降落就没梯可下）；
        /// ④ 没有别的飞机**正开过去**（`SpotClaimedBy` 看 `CurrentSection`/`TargetSection`）。
        /// "最近"＝与「去整备位/去加油位」同一口径：**滑行路线总长**，量长度从飞机**实际停稳的位置**起算
        /// （`MeasureFrom`）；都没有路线时才退化成直线距离。
        /// </summary>
        /// <summary>
        /// 这台升降机现在**有没有飞机在用它**（停在上面 / 正开过去 / 被进近预定）。
        /// 面板「开关升降机」要关闭它时先查这个，正在用的时候不许关（否则那架卡死在梯上）。
        /// </summary>
        internal static bool ElevatorInUse(FlightDeck deck, Elevator el)
        {
            if (el == null) return false;
            try
            {
                if (el.IsBusy || el.OccupyingObject != null) return true;
                if (DeckOpsApproach.ReservedForLanding(deck, el._sectionName)) return true;
                var list = FlightDeckOpsRuntime.Snapshot();
                for (int i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    if (e == null || e.Vehicle == null || e.Vehicle.IsDestroyed) continue;
                    if (deck != null && e.Deck != null && !ReferenceEquals(e.Deck, deck)) continue;
                    if (string.Equals(e.CurrentSection, el._sectionName, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(e.TargetSection, el._sectionName, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch { /* 忽略 */ }
            return false;
        }

        public static string FindFreeElevator(FlightDeck deck, DeckOpsAircraft self)
        {
            try
            {
                if (deck == null || deck._elevators == null || deck._elevators.Count == 0) return null;
                string iniName = "";
                try { iniName = self != null && self.Vehicle != null && self.Vehicle._obp != null ? (self.Vehicle._obp._objectIniName ?? "") : ""; }
                catch { iniName = ""; }

                var from = DeckOpsMove.CurrentPoint(self);
                string best = null, bestNoRoute = null;
                float bestLen = float.MaxValue, bestNoRouteD = float.MaxValue;
                for (int i = 0; i < deck._elevators.Count; i++)
                {
                    var el = deck._elevators[i];
                    if (el == null || string.IsNullOrEmpty(el._sectionName)) continue;
                    if (!DeckOpsPointToggle.IsEnabled(deck, el._sectionName)) continue;        // 面板「开关升降机」关掉的不用
                    if (!DeckOpsElevatorMulti.CanAssignFor(deck, el, iniName)) continue;      // 没有本机型能占的空位
                    if (BlockedBy(deck, el._sectionName, self) != null) continue;             // 互斥点位上停着人
                    if (!string.IsNullOrEmpty(BlockedByVanilla(deck, el._sectionName))) continue;  // 原版互斥点忙
                    if (DeckOpsApproach.ReservedForLanding(deck, el._sectionName)) continue;  // 已被降落预定
                    if (SpotClaimedBy(deck, el._sectionName, self) != null) continue;         // 已有别机正开过去

                    if (from != null)
                    {
                        var r = DeckOpsMove.BuildRoute(deck, from, el);
                        if (r != null && r.Count > 0)
                        {
                            float len = RouteLength(MeasureFrom(self, from), r);
                            if (len < bestLen) { bestLen = len; best = el._sectionName; }
                            continue;
                        }
                    }
                    float d = from != null ? Vector3.Distance(MeasureFrom(self, from), el._position) : 0f;
                    if (d < bestNoRouteD) { bestNoRouteD = d; bestNoRoute = el._sectionName; }
                }
                return best ?? bestNoRoute;
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: FindFreeElevator 异常: " + ex.Message);
                return null;
            }
        }

        /// <summary>列出可用的起飞位（原版 Elevator.getLaunchPoint 的判定项），按"最久没用过"升序。</summary>
        /// <summary>
        /// 量路线长度时的**起点**：优先用**飞机实际停稳的位置**（用户 2026-10-13："降落后的路径距离计算
        /// 应该从停稳的位置算，而不是降落点的坐标"）。
        /// 飞机是滑跑到某处才停的，跟降落点的坐标不是一回事 —— 拿点位坐标量出来的距离是偏的，
        /// "挑最近"的位子就会挑错。拿不到实际位置（没有实体）才退回节点坐标。
        /// </summary>
        private static Vector3 MeasureFrom(DeckOpsAircraft e, FlightDeckPoint node)
        {
            try
            {
                if (e != null && e.Vehicle != null) return e.Vehicle.transform.localPosition;
            }
            catch { /* 忽略 */ }
            return node != null ? node._position : Vector3.zero;
        }

        /// <summary>一段路线的折线总长（本地单位）：起点 → 各点累加。</summary>
        private static float RouteLength(Vector3 start, List<Vector3> route)
        {
            try
            {
                float L = 0f;
                Vector3 a = start;
                for (int i = 0; i < route.Count; i++) { L += Vector3.Distance(a, route[i]); a = route[i]; }
                return L;
            }
            catch { return float.MaxValue; }
        }

        /// <summary>`LaunchPoint3` → 3（`Elevator._launchPoints` 里存的就是这个编号）；认不出来给 -1。</summary>
        private static int LaunchPointIndex(string section)
        {
            try
            {
                if (string.IsNullOrEmpty(section)) return -1;
                int i = section.Length - 1;
                while (i >= 0 && char.IsDigit(section[i])) i--;
                if (i == section.Length - 1) return -1;
                int v;
                return int.TryParse(section.Substring(i + 1), out v) ? v : -1;
            }
            catch { return -1; }
        }

        /// <summary>
        /// 这个起飞位是不是**被某架正在待位/滑往待位点的飞机预留着**（它绑定的起飞位）。
        /// "原地待办"的飞机选位时要避开 —— **待位优先于待办**（用户 2026-10-17）。
        /// </summary>
        private static bool ReservedForLaunchHold(FlightDeck deck, string lpSection, DeckOpsAircraft self)
        {
            try
            {
                if (deck == null || string.IsNullOrEmpty(lpSection)) return false;
                List<LaunchWait> q;
                if (!LaunchQueue.TryGetValue(deck, out q) || q == null) return false;
                for (int i = 0; i < q.Count; i++)
                {
                    var w = q[i];
                    var h = w != null ? w.Aircraft : null;
                    if (h == null || h.Vehicle == null || h.Vehicle.IsDestroyed) continue;
                    if (ReferenceEquals(h, self)) continue;                       // 自己等自己不算
                    if (LeftDeck(h.Vehicle)) continue;                            // 已升空：预留作废
                    if (string.IsNullOrEmpty(w.HoldSection)) continue;
                    if (h.Phase != DeckOpsPhase.MovingToLaunchHold && h.Phase != DeckOpsPhase.AtLaunchHold
                        && h.Phase != DeckOpsPhase.MovingToLaunch && h.Phase != DeckOpsPhase.AtLaunchReady)
                        continue;
                    var list = w.LaunchSections;
                    if (list == null) continue;
                    for (int k = 0; k < list.Count; k++)
                        if (string.Equals(list[k], lpSection, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            catch { /* 忽略 */ }
            return false;
        }

        private static List<LaunchPoint> PickLaunchPointCandidates(DeckOpsAircraft e)
        {
            var list = new List<LaunchPoint>();
            try
            {
                var deck = e.Deck;
                if (deck == null || deck._launchPoints == null) return list;

                // ⚠ **不读"关联"**（用户 2026-10-11："mod不读取关联"）：像 `Elevator.AssociatedLaunchPoints`
                //   那种表在 mod 布局里常和实际情况对不上（该舰 `[LaunchPoint2] TaxiPath=Elevator1LaunchPoint2,
                //   Elevator2LaunchPoint2` 明明是两台梯共用，`Elevator2 AssociatedLaunchPoints=3,6,7` 却没写 2
                //   ⇒ 按它过滤就会"E2 没法去 L1/L2"）。**挑位只在 `AssignLaunch` 里按"有没有路线 + 路线最短"来**。
                for (int i = 0; i < deck._launchPoints.Count; i++)
                {
                    var lp = deck._launchPoints[i];
                    if (lp == null) continue;
                    SanitizeLaunchPoint(lp);      // 先踢掉已离开的占用者（否则起飞位会永久"被占用"）
                    if (lp.IsOccupied || lp.IsBusy || IsBlockedByPointLenientLaunch(lp)) continue;
                    if (!DeckOpsPointToggle.IsEnabled(deck, lp._sectionName)) continue;   // 面板「开关起飞位」关掉的不可用
                    // ★ **待位优先**（用户 2026-10-17）：这个位子正被某架**在待位点排队**的飞机等着，
                    //   就不能给"原地待办"的飞机抢走。待位机放行后（`TickLaunchQueue`）自然解除预留。
                    if (ReservedForLaunchHold(deck, lp._sectionName, e)) continue;
                    if (BlockedBy(deck, lp._sectionName, e) != null) continue;             // 与已占用的位子互斥（DeckOpsBlocks）
                    if (SpotClaimedBy(deck, lp._sectionName, e) != null) continue;   // 已被别的飞机预定
                    // 机型匹配（照抄 Elevator.getLaunchPoint 的判定项）
                    if (e.VehicleType != null && lp._allowedTypes != null && lp._allowedTypes.Count > 0
                        && !lp._allowedTypes.Contains(e.VehicleType._type)) continue;
                    list.Add(lp);
                }
                list.Sort((a, b) => a._lastAssigned.CompareTo(b._lastAssigned));
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: PickLaunchPointCandidates 异常: " + ex.Message);
            }
            return list;
        }

        /// <summary>区域名（嵌进下面那些**会显示在面板状态栏**的消息里 ⇒ 也要 ini 化）。</summary>
        public static string ZoneName(DeckOpsRole role)
        {
            switch (role)
            {
                case DeckOpsRole.Fueling: return DeckOpsUiText.T("ZnFuel", "加油区", "fuel zone");
                case DeckOpsRole.Rearming: return DeckOpsUiText.T("ZnRearm", "整备区", "rearm zone");
                case DeckOpsRole.Parking: return DeckOpsUiText.T("ZnParking", "存放区", "parking zone");
                case DeckOpsRole.Elevator: return DeckOpsUiText.T("ZnElevator", "升降机", "elevator");
                default: return DeckOpsUiText.T("ZnNone", "无", "none");
            }
        }

        /// <summary>
        /// **拒绝一条指令**：Warn 一句具体原因并返回 false。
        ///
        /// ★ 为什么必须 ini 化：原版面板的命令按钮按下后，会把 `FlightDeckOpsDebug.LastWarn/LastInfo`
        /// （去掉 "FlightDeckOps: " 前缀）**直接贴到面板状态栏**（`DeckOpsVanillaPanel.RunCmd` /
        /// 出库按钮）⇒ 这些 Warn 正文是**界面上看得见的字**，不是纯日志。
        /// </summary>
        private static bool Reject(string key, string cn, string en, params string[] kv)
        {
            try { FlightDeckOpsDebug.Warn("FlightDeckOps: " + DeckOpsUiText.Fill(key, cn, en, kv)); }
            catch { /* 忽略 */ }
            return false;
        }
    }
}

namespace FlightDeckOpsMod
{
    /// <summary>
    /// **起飞位 / 降落位**的**开 / 关**状态（面板「开关起飞位」「开关降落位」按钮切换；用户 2026-10-11）。
    /// **运行时状态、不落盘**（读档/重开就回到全开）。
    ///
    /// 两类点位共用一张表（按段名区分，段名不冲突），作用对称：
    ///   · **关掉**的点位不能再被派机/选中——起飞位见 `AssignLaunch` / `AssignLaunchTo`，
    ///     降落位见 `DeckOpsApproach.PickRecoveryPoint`（降落航线挑降落位时跳过关闭的）；
    ///   · **开着**的点位与**互斥点位**冲突 —— 与它互斥的存放位/停机位会被拒（`DeckOpsZones.BlockedByOpenPoint`）。
    /// </summary>
    internal static class DeckOpsPointToggle
    {
        private static readonly ConditionalWeakTable<FlightDeck, HashSet<string>> Off =
            new ConditionalWeakTable<FlightDeck, HashSet<string>>();

        /// <summary>清空这艘船的所有"关"登记（重新按 ini 的默认状态初始化前先调）。</summary>
        public static void ResetAll(FlightDeck deck)
        {
            if (deck == null) return;
            try
            {
                HashSet<string> set;
                if (Off.TryGetValue(deck, out set)) set.Clear();
            }
            catch { /* 忽略 */ }
        }

        /// <summary>这个点位（起飞位/降落位）是"开"的吗（没登记过 = 开）。</summary>
        public static bool IsEnabled(FlightDeck deck, string section)
        {
            if (deck == null || string.IsNullOrEmpty(section)) return true;
            HashSet<string> set;
            if (!Off.TryGetValue(deck, out set)) return true;
            return !set.Contains(section);
        }

        /// <summary>直接把某个点位设成开/关（不看当前状态）。给"任务带提前整备飞机 → 自动关起降位"用。</summary>
        public static void SetEnabled(FlightDeck deck, string section, bool on)
        {
            if (deck == null || string.IsNullOrEmpty(section)) return;
            try
            {
                var set = Off.GetOrCreateValue(deck);
                if (on) set.Remove(section);
                else set.Add(section);
            }
            catch { /* 忽略 */ }
        }

        /// <summary>切换开/关，返回**切换后**是否处于"开"。</summary>
        public static bool Toggle(FlightDeck deck, string section)
        {
            if (deck == null || string.IsNullOrEmpty(section)) return true;
            try
            {
                var set = Off.GetOrCreateValue(deck);
                if (set.Contains(section)) { set.Remove(section); return true; }
                set.Add(section);
                return false;
            }
            catch { return true; }
        }
    }
}
