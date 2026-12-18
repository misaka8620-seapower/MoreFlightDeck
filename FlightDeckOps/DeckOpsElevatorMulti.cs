using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// **一个升降机同时放两架（或多架）飞机**。
    ///
    /// 分工（用户 2026-10-08：升降机的调度/占用/站位全走 mod 逻辑）：
    ///   · **谁上哪个位**：本类登记（`Elevator → 位表 + 谁占了第几位`），ini 里每台升降机写
    ///     `DeckOpsSlot2/3…`（第 1 位就是原版 `RidePosition`，见 <see cref="DeckOpsElevatorSlots"/>）。
    ///   · **实体仍然由原版建**（`FlightDeck.launchVehicle` → `createAircraft` 是唯一入口，绕不过）。
    ///   · **从生成点到存放位这一程、以及升降机本身的操作，全部归 mod**
    ///     （见 <see cref="DeckOpsElevatorOps"/>）：
    ///       `Spawn.onEnter` Postfix    → 分位子 + `BeginEmbark`（mod 下放平台、开舱门）+ 记上路
    ///                                    + Phase 转 `MovingToSlot`；
    ///       每固定帧                    → `DeckOpsEmbarkDrivePatch` 用 `DeckOpsMove` 把它开到存放位；
    ///       `EmbarkElevator.onEnter`   → 只把这一趟的 `_ridePosition`/目标航点改成"自己的位置"
    ///                                    （它还要负责建出租车物理模型，不能整段拦掉）。
    ///   · **随升降机上下**：到达存放位后由 mod `SetParent(elevator._transform)`
    ///     （照原版做法），平台升降时飞机跟着走 —— 多架同梯时一起随动。
    ///   · **占用**：飞机一停到升降机上，本类就把它从 `elevator._incomingObjects` 里摘掉 ——
    ///     原版 `Elevator.IsBusy` 靠这个列表，摘掉后升降机对原版而言"空着"，
    ///     于是**下一架的待发任务（PendingLaunchTask）才能在同一台升降机上下单**（否则永远只发一架）。
    ///     之后由 mod 自己按 30s CD（`_spawnInterval`）控制节奏。
    ///   · **回收**：`DeckOpsLanding.RecallToHangar/TickRecall` 本就按架处理；
    ///     下降前会把机挂到 `elevator._transform` 上，两架一起随平台下去，然后按**第 1 位、第 2 位**顺序销毁。
    /// </summary>
    internal static class DeckOpsElevatorMulti
    {
        public sealed class ElevatorState
        {
            public readonly List<Vector3> Slots = new List<Vector3>();
            public readonly Dictionary<int, ObjectBase> Occupant = new Dictionary<int, ObjectBase>();
            public readonly Dictionary<ObjectBase, int> SlotOf = new Dictionary<ObjectBase, int>();
            /// <summary>本梯上**用主点（"单点"）**的那些飞机（＝不在双点白名单里的机型）。
            /// 单点与双点**互斥**：这台梯上有他们，就整梯算满、别人（含双点）都停不进来。</summary>
            public readonly HashSet<ObjectBase> MasterUsers = new HashSet<ObjectBase>();
        }

        /// <summary>这台升降机上现在停着谁（按位次从第 1 位到第 N 位）。</summary>
        public static List<KeyValuePair<int, ObjectBase>> OccupantsOf(FlightDeck deck, Elevator el)
        {
            var list = new List<KeyValuePair<int, ObjectBase>>();
            var st = StateOf(deck, el);
            if (st == null) return list;
            for (int i = 0; i < st.Slots.Count; i++)
            {
                ObjectBase occ;
                if (st.Occupant.TryGetValue(i, out occ) && occ != null) list.Add(new KeyValuePair<int, ObjectBase>(i, occ));
            }
            return list;
        }

        /// <summary>这架停在第几位（-1 = 不在任何升降机上）。</summary>
        public static int SlotIndexOf(ObjectBase veh)
        {
            int si; Vector3 pos;
            return TryGetSlot(veh, out si, out pos) ? si : -1;
        }

        private static readonly ConditionalWeakTable<Elevator, ElevatorState> Table =
            new ConditionalWeakTable<Elevator, ElevatorState>();

        /// <summary>取/建这台升降机的位表（懒初始化，读 ini）。</summary>
        public static ElevatorState StateOf(FlightDeck deck, Elevator el)
        {
            if (el == null) return null;
            ElevatorState st;
            if (Table.TryGetValue(el, out st)) return st;
            st = new ElevatorState();
            try { st.Slots.AddRange(DeckOpsElevatorSlots.Read(deck, el)); }
            catch { st.Slots.Add(el._position); }
            if (st.Slots.Count == 0) st.Slots.Add(el._position);
            Table.Add(el, st);
            return st;
        }

        /// <summary>这台升降机有几个位。</summary>
        public static int SlotCount(FlightDeck deck, Elevator el)
        {
            var st = StateOf(deck, el);
            return st != null ? st.Slots.Count : 1;
        }

        /// <summary>
        /// **探测**：这台梯现在有没有"某个机型（`aircraftIni`）能真正占到"的位子。
        /// 调度发机**之前**用它决定"现在能不能发"—— 只试不占。用户 2026-10-11（"升降机没带着飞机走，
        /// 而且三架飞机全重叠了"）：`FreeSlotCount` 只看"槽空不空"，**没算机型白名单/单双点互斥**，
        /// 调度以为还有位就发了机，而 `Spawn` 那边 `TryAssign` 失败 → `VanillaFallback` →
        /// 原版把几架全摆在**同一个生成点** → 重叠。
        /// </summary>
        /// <summary>
        /// 这个机型在这台梯上**最多能占几个存放位**：一般是梯的存放位数（`SlotCount`），
        /// 但若该梯写了 `DeckOpsDoubleSlotTypes`（双点白名单）/ `DeckOpsNoDoubleSlotTypes`（黑名单）
        /// 且这机型被挡在双点之外 → **只有 1 个（第 1 位）**；两张表都没写 → 不限制。
        /// （`CanAssignFor` 与"出库分发表" `DeckOpsLaunchScheduler.BuildPlan` 共用这一条；
        ///   判据统一走 `DeckOpsElevatorSlots.AllowsMultiSlotForType`，避免两处各写一份名单解析。）
        /// </summary>
        public static int SlotLimitFor(FlightDeck deck, Elevator el, string aircraftIni)
        {
            int slots = Mathf.Max(1, SlotCount(deck, el));
            try
            {
                // ⚠ **不要**在 `aircraftIni` 为空时直接返回全部槽位：那会和
                //   `AllowsMultiSlotForType` 的"认不出机型 ⇒ 有白名单就按名单外处理"相反
                //   ⇒ 该梯写着白名单、而调用方又拿不到机型名时，调度会多发一架，
                //   随后 `TryAssign` 失败退回原版流程 → 几架飞机重叠在同一生成点。
                if (el == null || string.IsNullOrEmpty(el._sectionName)) return slots;
                return DeckOpsElevatorSlots.AllowsMultiSlotForType(deck, el._sectionName, aircraftIni) ? slots : 1;
            }
            catch { return slots; }
        }

        public static bool CanAssignFor(FlightDeck deck, Elevator el, string aircraftIni)
        {
            try
            {
                var st = StateOf(deck, el);
                if (st == null || st.Slots.Count == 0) return false;
                // 单点/双点互斥：梯上已有"主点模式"的飞机 ⇒ 整梯对别人都不给
                if (st.MasterUsers.Count > 0) return false;

                int limit = SlotLimitFor(deck, el, aircraftIni);
                for (int i = 0; i < limit; i++)
                {
                    ObjectBase occ;
                    if (st.Occupant.TryGetValue(i, out occ) && occ != null) continue;
                    return true;
                }
                return false;
            }
            catch { return false; }
        }

        /// <summary>
        /// 给一架分配空位；false = 满员。slotIndex 从 0 开始（0 = 第 1 位）。
        /// <paramref name="wantSlot"/> ≥ 0 时**只要那一位**（面板"转移到某一位"用，用户 2026-10-11）。
        /// </summary>
        public static bool TryAssign(FlightDeck deck, Elevator el, ObjectBase veh, out int slotIndex, out Vector3 slotPos,
                                     int wantSlot = -1)
        {
            slotIndex = 0; slotPos = Vector3.zero;
            var st = StateOf(deck, el);
            if (st == null || veh == null) return false;

            // ★ 机型白名单（`[ElevatorN] DeckOpsDoubleSlotTypes=机型,机型`）：
            //   名单外的飞机只能用**主点（`RidePosition`）**这个"单点"，分配/改派都不能落到存放位上。
            bool allowsMulti = DeckOpsElevatorSlots.AllowsMultiSlot(deck, el, veh);
            int slotLimit = allowsMulti ? st.Slots.Count : 1;
            // 白名单外时第 0 位的**落点**必须换成 `RidePosition`：位表第 0 项是 `DeckOpsSlot1`，
            // 而用户那条舰上 `DeckOpsSlot1` 跟 `RidePosition` 是**两个不同的点** —— 名单外的飞机
            // 停到 `DeckOpsSlot1` 就是"不在白名单却占了双点的一号位"（用户 2026-10-11）。
            Func<int, Vector3> slotPosAt = i => (!allowsMulti && i == 0) ? el._position : st.Slots[i];

            // ★ **单点 / 双点互斥**（用户 2026-10-11："当主点有存放飞机时，需要填满这个升降机的空位数据（被占用），
            //   并且不允许双点停放（双点和单点状态互斥）"）：这台梯同一时刻只能是"单点模式"或"双点模式" ——
            //   · 梯上已经有**主点模式**的飞机（白名单外的机型）⇒ 整梯对别人就是**没有空位**；
            //   · 梯上已经有**存放位**上的飞机 ⇒ 主点也不算可用（主点和第 1 个存放位常常还是同一个点）。
            bool iAmMaster = !allowsMulti;
            bool otherMaster = false;
            foreach (var mu in st.MasterUsers) if (!ReferenceEquals(mu, veh)) { otherMaster = true; break; }
            if (otherMaster) return false;
            if (iAmMaster)
            {
                int others = 0;
                foreach (var sf in st.SlotOf) if (!ReferenceEquals(sf.Key, veh)) others++;
                if (others > 0) return false;
            }

            if (st.SlotOf.TryGetValue(veh, out slotIndex))
            {
                // 已经分过位子，而且**就是你要的那一位** → 什么都不用做
                if (wantSlot < 0 || wantSlot == slotIndex) { slotPos = slotPosAt(slotIndex); return true; }
                // ★ 指定了**另一位**（面板"转移到第 N 位"）：目标位被占就**拒绝**，空闲才改派。
                //   原来这里直接返回旧位 → `wantSlot` 被无视，飞机拿着旧位子又跑一趟（用户 2026-10-11：
                //   "我使用第一点的飞机，点被占用的第二点转移，他会出去兜一圈而没有被拒绝"）。
                if (wantSlot >= st.Slots.Count || wantSlot >= slotLimit) return false;
                ObjectBase occThere;
                if (st.Occupant.TryGetValue(wantSlot, out occThere) && occThere != null && occThere != veh)
                    return false;                                  // 指定位被占
                ObjectBase occOld;
                if (st.Occupant.TryGetValue(slotIndex, out occOld) && occOld == veh) st.Occupant.Remove(slotIndex);
                st.Occupant[wantSlot] = veh;
                st.SlotOf[veh] = wantSlot;
                slotIndex = wantSlot; slotPos = slotPosAt(wantSlot);
                FlightDeckOpsDebug.Diag("FlightDeckOps: " + Name(veh) + " 在 " + (el._sectionName ?? "升降机")
                    + " 上改派到第 " + (wantSlot + 1) + " 位");
                return true;
            }
            if (wantSlot >= 0)
            {
                if (wantSlot >= st.Slots.Count || wantSlot >= slotLimit) return false;
                ObjectBase occW;
                if (st.Occupant.TryGetValue(wantSlot, out occW) && occW != null && occW != veh) return false;   // 指定位被占
                st.Occupant[wantSlot] = veh;
                st.SlotOf[veh] = wantSlot;
                slotIndex = wantSlot; slotPos = slotPosAt(wantSlot);
                FlightDeckOpsDebug.Diag("FlightDeckOps: " + Name(veh) + " 分到 " + (el._sectionName ?? "升降机")
                    + " 第 " + (wantSlot + 1) + " 位（指定）");
                if (iAmMaster) st.MasterUsers.Add(veh);
                return true;
            }
            for (int i = 0; i < slotLimit; i++)      // 白名单外的机型 slotLimit=1 → 只分第 1 位（单点）
            {
                ObjectBase occ;
                if (st.Occupant.TryGetValue(i, out occ) && occ != null && occ != veh) continue;
                st.Occupant[i] = veh;
                st.SlotOf[veh] = i;
                slotIndex = i; slotPos = slotPosAt(i);
                FlightDeckOpsDebug.Diag("FlightDeckOps: " + Name(veh) + " 分到 " + (el._sectionName ?? "升降机")
                    + " 第 " + (i + 1) + " 位" + (iAmMaster ? "（主点/单点）" : ""));
                if (iAmMaster) st.MasterUsers.Add(veh);
                return true;
            }
            return false;
        }

        /// <summary>这架分到过位子吗。</summary>
        public static bool TryGetSlot(ObjectBase veh, out int slotIndex, out Vector3 slotPos)
        {
            Elevator el;
            return TryGetSlot(veh, out el, out slotIndex, out slotPos);
        }

        /// <summary>同上，顺便给出**是哪台升降机**（"等平台升起"那一步要用它查平台状态）。</summary>
        public static bool TryGetSlot(ObjectBase veh, out Elevator el, out int slotIndex, out Vector3 slotPos)
        {
            el = null; slotIndex = 0; slotPos = Vector3.zero;
            if (veh == null) return false;
            foreach (var kv in Snapshot())
            {
                int si;
                if (kv.Value.SlotOf.TryGetValue(veh, out si)){ el = kv.Key; slotIndex = si; slotPos = kv.Value.Slots[si]; return true; }
            }
            return false;
        }

        /// <summary>这架在升降机上吗（Key 值表快照）。</summary>
        private static List<KeyValuePair<Elevator, ElevatorState>> Snapshot()
        {
            var list = new List<KeyValuePair<Elevator, ElevatorState>>();
            foreach (var kv in Table) list.Add(kv);
            return list;
        }

        /// <summary>下机/进机库（或被回收）时释放位子。</summary>
        public static void Release(ObjectBase veh)
        {
            if (veh == null) return;
            try
            {
                foreach (var kv in Snapshot())
                {
                    int si;
                    if (!kv.Value.SlotOf.TryGetValue(veh, out si)) continue;
                    kv.Value.SlotOf.Remove(veh);
                    kv.Value.MasterUsers.Remove(veh);      // 单点/双点互斥的锁也要一起放掉
                    ObjectBase occ;
                    if (kv.Value.Occupant.TryGetValue(si, out occ) && occ == veh) kv.Value.Occupant.Remove(si);
                    FlightDeckOpsDebug.Diag("FlightDeckOps: " + Name(veh) + " 释放 " + (kv.Key._sectionName ?? "升降机")
                        + " 第 " + (si + 1) + " 位");
                }
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: Release 异常: " + e.Message); }
        }

        /// <summary>面板用：这台升降机现在几架/几位。</summary>
        public static string Describe(FlightDeck deck, Elevator el)
        {
            var st = StateOf(deck, el);
            if (st == null) return "?";
            int used = 0;
            foreach (var kv in st.Occupant) if (kv.Value != null) used++;
            return used + "/" + st.Slots.Count;
        }

        /// <summary>一台升降机还有几个空闲存放位（mod 位表口径）。</summary>
        public static int FreeSlotCount(FlightDeck deck, Elevator el)
        {
            if (el == null) return 0;
            int n = 0;
            try
            {
                var st = StateOf(deck, el);
                if (st == null) return 0;
                // 单点/双点互斥：梯上有"主点模式"的飞机 ⇒ 整梯**没有空位**（用户 2026-10-11：
                // "需要填满这个升降机的空位数据（被占用）"）
                if (st.MasterUsers.Count > 0) return 0;
                for (int i = 0; i < st.Slots.Count; i++)
                {
                    ObjectBase occ;
                    if (!st.Occupant.TryGetValue(i, out occ) || occ == null) n++;
                }
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: FreeSlotCount 异常: " + e.Message); }
            return n;
        }

        /// <summary>整条船还有几个空闲存放位（mod 位表口径）。出库派发前的闸门用。</summary>
        public static int FreeSlotCount(FlightDeck deck)
        {
            if (deck == null || deck._elevators == null) return 0;
            int n = 0;
            foreach (var el in deck._elevators)
            {
                if (el == null) continue;
                n += FreeSlotCount(deck, el);
            }
            return n;
        }

        internal static string Name(ObjectBase ob)
        {
            try { return ob == null ? "?" : ob.getUIDAndName(); } catch { return ob != null ? ob.name : "?"; }
        }
    }

    /* ────────────────────────── 出库：把机摆到自己的位上 ────────────────────────── */

    /// <summary>
    /// Spawn.onEnter 之后：**分存放位 + 启动 mod 自己的升降机操作**。
    ///
    /// 原版 Spawn 只把实体摆在统一的 `_spawnPosition`，然后由原版状态机
    /// （LowerElevator → OpenHangarDoors → EmbarkElevator…）把它弄上甲板。
    /// 本 mod 改成：
    ///   1. 原版照常建实体、摆在生成点（唯一入口，绕不过，也不碰）；
    ///   2. 这里给它分配一个**存放位**（第 1 位 = `RidePosition`，第 2 位起 = `DeckOpsSlotN`）；
    ///   3. `DeckOpsElevatorOps.BeginEmbark` 把平台**下放 + 开舱门**（mod 操作升降机）；
    ///   4. 记下"从生成点开到该存放位"的路线，Phase 转 `MovingToSlot`
    ///      —— 之后由 <see cref="DeckOpsEmbarkDrivePatch"/> 每固定帧驱动。
    /// </summary>
    [HarmonyPatch(typeof(Spawn), nameof(Spawn.onEnter))]
    internal static class DeckOpsSpawnSlotPatch
    {
        /// <summary>
        /// **不是真新生成 → 整套 `Spawn.onEnter` 一个字都别跑**（用户 2026-10-11："降落之后莫名其妙坠毁了"）。
        ///
        /// 原版 `Spawn.onEnter` 会 `Vehicle.setTaxiPositionAndRotation(_elevator._spawnPosition, …)`
        /// —— 把飞机**瞬移到机库生成点**。平时这只在"刚出库"时发生，没问题；
        /// 但 mod 在**降落之后被派活**时会 `new LaunchTask(...)`（换成出库态的任务），
        /// 而 `LaunchTask` 的构造器末尾就是 `_stateMachine.setState(spawn)` ⇒ 那一下 **`Spawn.onEnter` 会跑**
        /// ⇒ 把甲板上停着的飞机瞬移到机库生成点 ⇒ 位置突变 ⇒ **"莫名其妙坠毁"**。
        ///
        /// 判据：**相位已经不是 `Hangar`** ⇒ 这架早就是 mod 在管的（不是刚从机库生成出来的）⇒ 跳过。
        /// ⚠ **不能**用"在不在 mod 运行时表里"当判据 —— `DeckOpsLaunch_EmptyLoadoutPatch` 在
        /// `launchVehicle → getObjectToLaunch` 阶段就先 `Track` 了，真出库时它**已经在表里**，
        /// 用它当判据会把真出库的 `Spawn.onEnter` 也跳掉（用户 2026-10-11："下一架也出问题"：
        /// 飞机不摆位、`DeckOpsSpawnSlotPatch` 也不分配 ⇒ 相位停在 `Hangar` ⇒ 走"交回原版单架流程"卡死）。
        /// 真出库那一刻相位是默认的 `Hangar` ⇒ 放行 ✔；我们自己 `new LaunchTask` 换任务时，
        /// 飞机相位是 `PostLanding`/`AtParking`/… ⇒ 跳过 ✔。
        /// </summary>
        [HarmonyPrefix]
        private static bool Prefix(Spawn __instance)
        {
            try
            {
                var task = FieldRef.Get<FlightDeckTask>(__instance, "_flightDeckTask");
                if (task == null) return true;
                if (!(task is LaunchTask)) return true;
                var deck = task._flightDeck;
                var veh = task.Vehicle;
                // ⚠ 以前这里 `deck == null || veh == null` 是 return true（放行原版）——
                //    原版 `onEnter` 随后必在 `Vehicle.setParent(...)` / `_baseObject.transform`
                //    上 NRE，而飞机实体**已经在 getObjectToLaunch 建出来了** ⇒ 留在海上当孤儿
                //    （用户 2026-10-18："有飞机生成后在海面上爬"）。
                //    对象无效时直接跳过原版，交给下面的清理/调度兜底。
                if (deck == null) return false;
                if (!DeckOpsRegistry.IsEnabled(deck)) return true;
                if (veh == null)
                {
                    FlightDeckOpsDebug.Warn("FlightDeckOps: Spawn.onEnter 前飞机对象已销毁 → 跳过原版（避免 NRE 留下海上孤儿）");
                    return false;
                }
                if (deck._baseObject == null)
                {
                    FlightDeckOpsDebug.Warn("FlightDeckOps: Spawn.onEnter 前母舰对象已销毁 → 跳过原版并清理飞机");
                    try { UnityEngine.Object.Destroy(veh.gameObject); } catch { /* 忽略 */ }
                    return false;
                }
                if (FlightDeckOpsRuntime.TryGet(veh, out var already) && already != null
                    && already.Phase != DeckOpsPhase.Hangar)
                {
                    FlightDeckOpsDebug.Diag("FlightDeckOps: " + already.DisplayName
                        + " 不是新出库（相位 " + already.Phase + "）→ 跳过原版 Spawn.onEnter（免得被瞬移到机库生成点）");
                    return false;
                }
                return true;
            }
            catch { return true; }
        }

        /// <summary>
        /// 原版 `Spawn.onEnter` 抛异常时，飞机实体**已经被 `getObjectToLaunch` 建出来了**；
        /// 不清理就会留在海面上当孤儿（日志里出现过离舰 20 万米、相位还停在 Hangar）。
        /// 这里从母舰/升降机/运行时表摘掉并销毁，再把异常原样抛回（调度器丢弃这一单）。
        /// </summary>
        [HarmonyFinalizer]
        private static Exception Finalizer(Spawn __instance, Exception __exception)
        {
            if (__exception == null) return null;
            try
            {
                var task = FieldRef.Get<FlightDeckTask>(__instance, "_flightDeckTask");
                var veh = task?.Vehicle;
                var deck = task?._flightDeck;
                var el = task?._elevator;
                string vn = "null", dn = "null";
                try { if (veh != null) vn = veh.getUIDAndName(); } catch { /* 忽略 */ }
                try { if (deck != null && deck._baseObject != null) dn = deck._baseObject.getUIDAndName(); } catch { /* 忽略 */ }
                FlightDeckOpsDebug.Warn("FlightDeckOps: Spawn.onEnter 异常（" + __exception.GetType().Name
                    + "）veh=" + vn + " 母舰=" + dn + " → 清理半成品飞机");
                if (veh != null)
                {
                    try { deck?._baseObject?._childAircraft?.Remove(veh); } catch { /* 忽略 */ }
                    try { el?._incomingObjects?.Remove(veh); } catch { /* 忽略 */ }
                    // launchVehicle 在建 Spawn 之前已把升降机标成 Launching；半途失败必须放回 Free，
                    // 否则这台梯会一直被 IsBusy 卡住、后面所有出库一起停。
                    try { if (el != null) el._serviceState = FlightDeckPoint.ServiceState.Free; } catch { /* 忽略 */ }
                    try { FlightDeckOpsRuntime.Forget(veh); } catch { /* 忽略 */ }
                    try { UnityEngine.Object.Destroy(veh.gameObject); } catch { /* 忽略 */ }
                }
            }
            catch { /* 忽略 */ }
            return __exception;
        }

        [HarmonyPostfix]
        private static void Postfix(Spawn __instance)
        {
            try
            {
                var task = FieldRef.Get<FlightDeckTask>(__instance, "_flightDeckTask");
                if (task == null) return;
                if (!(task is LaunchTask)) return;              // 回收链不走这条
                var deck = task._flightDeck;
                var el = task._elevator;
                var veh = task.Vehicle;
                if (deck == null || el == null || veh == null) return;
                if (!DeckOpsRegistry.IsEnabled(deck)) return;
                // 老飞机走一遍 Spawn 状态（我们 `new LaunchTask` 换任务时）→ 不重新分配
                // （判据同上：真出库时相位是 `Hangar`，处理；其它相位 ⇒ 不是新出库）
                if (FlightDeckOpsRuntime.TryGet(veh, out var pre) && pre != null
                    && pre.Phase != DeckOpsPhase.Hangar) return;

                int si; Vector3 slot;
                if (!DeckOpsElevatorMulti.TryAssign(deck, el, veh, out si, out slot))
                {
                    // 位子满了（面板一次下单多架时会碰到）→ 这架**交回原版单架流程**。
                    // ⚠ 绝不能把它留在 `Hangar` 相位不管：mod 的驱动入口只认 `MovingToSlot`，
                    //    它会永久钉在生成点，同时原版 `_incomingObjects` 里还挂着它
                    //    → `Elevator.IsBusy` 永久为真 → **这台升降机之后所有出库一起卡死**。
                    if (!FlightDeckOpsRuntime.TryGet(veh, out var fb) || fb == null)
                        fb = FlightDeckOpsRuntime.Track(veh, deck);
                    fb.VanillaFallback = true;
                    fb.Phase = DeckOpsPhase.Hangar;
                    // 平台照样由 mod 下放（否则原版 Embark 会把飞机开到"平台在上位"的机库层坐标上，
                    // 一头扎进船体）；升起由 EmbarkElevator.onExit 的兜底补丁触发。
                    DeckOpsElevatorOps.BeginEmbark(el, veh);
                    // 出库/回收指令的**原因**（面板底边栏会取最后一条 Warn 当"被拒绝原因"）⇒ ini 化
                    FlightDeckOpsDebug.Warn("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejNoSlotVanilla",
                        "${Name} 无空闲存放位（${El} 已满），转由游戏原生单机流程处理",
                        "${Name}: no free parking slot (${El} full) — falling back to the vanilla single-aircraft flow",
                        "Name", DeckOpsElevatorMulti.Name(veh),
                        "El", el._sectionName ?? DeckOpsUiText.T("ZnElevator", "升降机", "elevator")));
                    return;
                }

                // 升降机操作归 mod：平台下放 + 开舱门（动画走完才允许上梯）
                DeckOpsElevatorOps.BeginEmbark(el, veh);

                if (!FlightDeckOpsRuntime.TryGet(veh, out var entry) || entry == null)
                    entry = FlightDeckOpsRuntime.Track(veh, deck);

                Vector3 ride = DeckOpsElevatorOps.RideWaypoint(el, task.VehicleType, slot);
                entry.ElevatorTargetSection = el._sectionName ?? "";
                entry.ElevatorSlot = si;
                entry.ElevatorSlotPos = slot;
                entry.SeatedOnElevator = false;      // 新分配：等真摆上位才算占住（见字段注释）
                entry.Route.Clear();
                entry.Route.Add(ride);
                entry.RouteIndex = 0;
                entry.DockActive = false;
                entry.Docking = false;
                entry.TargetZone = DeckOpsRole.Elevator;
                entry.TargetSection = entry.ElevatorTargetSection;
                entry.CurrentZone = DeckOpsRole.None;
                entry.CurrentSection = "";
                entry.Phase = DeckOpsPhase.MovingToSlot;
                entry.HoldingNow = false;

                FlightDeckOpsDebug.Info("FlightDeckOps: " + DeckOpsElevatorMulti.Name(veh)
                    + " 生成在 " + (el._sectionName ?? "升降机") + " 第 " + (si + 1)
                    + " 位，mod 驱动上梯（平台下放+开舱门）");
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: Spawn 位置 Postfix 异常: " + e.Message);
            }
        }
    }

    /// <summary>
    /// EmbarkElevator.onEnter 之后：把它这一趟的 `_ridePosition` / 目标航点改成**自己的存放位**。
    ///
    /// 位置算法完全照抄原版 `EmbarkElevator.onEnter`，只把 `_position` 换成该机的存放位：
    ///   航点   = 存放位 + rot·(机型甲板偏移 + (0,0,0.012))
    ///   停位   = 航点 − rot·GroundPivot   （原版的 `_ridePosition`）
    /// `onEnter` 本身不能拦：它要负责建出租车物理模型。
    /// </summary>
    [HarmonyPatch(typeof(EmbarkElevator), nameof(EmbarkElevator.onEnter))]
    internal static class DeckOpsEmbarkSlotPatch
    {
        [HarmonyPostfix]
        private static void Postfix(EmbarkElevator __instance)
        {
            try
            {
                var task = FieldRef.Get<FlightDeckTask>(__instance, "_flightDeckTask");
                if (task == null) return;
                var deck = task._flightDeck;
                var el = task._elevator;
                var veh = task.Vehicle;
                if (deck == null || el == null || veh == null) return;
                if (!DeckOpsRegistry.IsEnabled(deck)) return;

                int si; Vector3 slot;
                if (!DeckOpsElevatorMulti.TryGetSlot(veh, out si, out slot)) return;

                Vector3 ride = DeckOpsElevatorOps.RideWaypoint(el, task.VehicleType, slot);
                FieldRef.Set(__instance, "_ridePosition", DeckOpsElevatorOps.RideLocalPosition(el, veh, ride));
                // 目标航点也要一起改，否则物理层还是往原来的点走
                var wps = FieldRef.Get<List<Vector3>>(__instance, "_waypoints");
                if (wps != null && wps.Count > 0) wps[0] = ride;
                FlightDeckOpsDebug.Diag("FlightDeckOps: " + DeckOpsElevatorMulti.Name(veh)
                    + " 上梯目标 = " + (el._sectionName ?? "升降机") + " 第 " + (si + 1) + " 位");
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: Embark 位置 Postfix 异常: " + e.Message);
            }
        }
    }

    /// <summary>私有字段读写小工具（反射一次，缓存）。</summary>
    internal static class FieldRef
    {
        private static readonly Dictionary<string, FieldInfo> Cache = new Dictionary<string, FieldInfo>();

        public static T Get<T>(object obj, string name)
        {
            if (obj == null) return default(T);
            var f = Find(obj.GetType(), name);
            if (f == null) return default(T);
            object v = f.GetValue(obj);
            return v is T t ? t : default(T);
        }

        public static void Set<T>(object obj, string name, T value)
        {
            if (obj == null) return;
            var f = Find(obj.GetType(), name);
            if (f == null) return;
            f.SetValue(obj, value);
        }

        private static FieldInfo Find(Type t, string name)
        {
            string key = t.FullName + "." + name;
            FieldInfo f;
            if (Cache.TryGetValue(key, out f)) return f;
            Type cur = t;
            while (cur != null)
            {
                f = cur.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (f != null) break;
                cur = cur.BaseType;
            }
            Cache[key] = f;
            return f;
        }
    }
}
