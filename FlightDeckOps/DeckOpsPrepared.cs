using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// **机库里"整备中 / 整备好待命"的飞机登记表**（用户 2026-10-12）。
    ///
    /// 背景：原版是在**下单那一刻**就把机库数量扣掉的（`FlightDeckTask.CreatePendingLaunchTask`
    /// 里 `vehicle.Numbers -= ltp._launchCount`），`launchVehicle`/`getObjectToLaunch` 完全不碰数量。
    /// 所以「机库进程表」的**整备**（`createLaunchTask(..., allowLaunch:false)`）本来就和**出库**
    /// **共用同一份机库数量**；关键只在于"整备好的那条单子，出库时要**带着它自己的挂载**生成"。
    ///
    /// 做法：mod 面板发的「整备」单在这里登记下 `_uid` 与**本机剩余整备秒数**；「出库」时优先把
    /// "已经整备完"的单子按 <see cref="DeckOpsLaunchScheduler.EnqueuePrepared"/> 划给调度器
    /// （`KeepLoadout=true`），于是飞机**原版那样带着整备的挂载**升上来，而**不再重复扣数量**（整备时已扣）。
    ///
    /// ⚠ **整备计时由 mod 自己算**（用户 2026-10-12："机库面板整备直接不花时间了，需要让他按原版 ×1.2
    /// 的时间进行整备，整备计算用游戏时间"）：原版 `HandleReadyUpTask.onUpdate` 开头有一条
    /// `if (FlightDeckTimingsMode == Cheater || !DM_TestTools._allowAircraftReadyUpTime) { IsFinished = true; return; }`
    /// —— 会把整备**直接跳过**（甲板整备是 mod 自己计时，所以不受影响）。所以整备时长不能指望原版：
    /// 这里按 `GameTime.deltaTime`（**游戏时间**）自己倒数，倒计时也用这套值显示。
    /// </summary>
    internal static class DeckOpsPrepared
    {
        /// <summary>`_uid` → 剩余整备秒数（游戏时间；≤0 = 整备完成、待出库）。</summary>
        private static readonly ConditionalWeakTable<FlightDeck, Dictionary<Guid, float>> Sets =
            new ConditionalWeakTable<FlightDeck, Dictionary<Guid, float>>();

        /// <summary>登记过整备单的甲板（弱表不能枚举，另留一份强引用列表给巡检用）。</summary>
        private static readonly List<FlightDeck> Decks = new List<FlightDeck>();

        /// <summary>有整备单登记的甲板（巡检用；为空表示没有待处理的整备单）。</summary>
        public static IReadOnlyList<FlightDeck> PreparedDecks
        {
            get { PruneDecks(); return Decks; }
        }

        private static void PruneDecks()
        {
            for (int i = Decks.Count - 1; i >= 0; i--)
                if (Decks[i] == null) Decks.RemoveAt(i);
        }

        private static Dictionary<Guid, float> SetOf(FlightDeck deck)
        {
            if (deck == null) return null;
            Dictionary<Guid, float> s;
            if (!Sets.TryGetValue(deck, out s)) { s = new Dictionary<Guid, float>(); Sets.Add(deck, s); }
            return s;
        }

        /// <summary>登记一条「整备」单：<paramref name="seconds"/>＝本机整备总时长（游戏秒）。</summary>
        public static void Register(FlightDeck deck, PendingLaunchTask task, float seconds)
        {
            try
            {
                if (deck == null || task == null) return;
                SetOf(deck)[task._uid] = Math.Max(0f, seconds);
                if (!Decks.Contains(deck)) Decks.Add(deck);
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 整备登记异常: " + e.Message); }
        }

        /// <summary>这条单子是不是 mod 面板发的「整备」单。</summary>
        public static bool IsPrepared(FlightDeck deck, PendingLaunchTask task)
        {
            try
            {
                if (deck == null || task == null) return false;
                var s = SetOf(deck);
                return s != null && s.ContainsKey(task._uid);
            }
            catch { return false; }
        }

        /// <summary>这条整备单**还剩几秒整备完**（不是整备单 → 返回 0）。</summary>
        public static float Remaining(FlightDeck deck, PendingLaunchTask task)
        {
            try
            {
                if (deck == null || task == null) return 0f;
                var s = SetOf(deck);
                float v;
                if (s != null && s.TryGetValue(task._uid, out v)) return v;
            }
            catch { /* 忽略 */ }
            return 0f;
        }

        /// <summary>
        /// 推进所有整备单的倒计时（由 `FlightDeckOpsDriver` 每帧用 `GameTime.deltaTime` 调）。
        /// **必须用游戏时间**（用户 2026-10-12："整备计算用游戏时间"）——100 倍速下倒计时跟着倍速走。
        /// </summary>
        public static void Tick(float dt)
        {
            if (dt <= 0f) return;
            var decks = PreparedDecks;
            for (int d = 0; d < decks.Count; d++)
            {
                var deck = decks[d];
                var s = SetOf(deck);
                if (s == null || s.Count == 0) continue;
                var tasks = deck.FlightDeckTasks;
                if (tasks == null) continue;
                Allocate(deck);                                          // 先按"先到先得"分配地勤/机库位数
                for (int i = 0; i < tasks.Count; i++)
                {
                    var t = tasks[i] as PendingLaunchTask;
                    if (t == null || t.LaunchCount <= 0) continue;
                    float v;
                    if (!s.TryGetValue(t._uid, out v) || v <= 0f) continue;
                    // 照原版那套"先到先得"的闸门（`PendingLaunchTask.UpdateAssignedDeckSpots/UpdateAssignedGroundCrew`）：
                    // ① 先占到**够数的停放位**（`AssignedDeckSpots >= LaunchCount`）才能进下一档；
                    // ② 再有**至少 1 个地勤**才能开工。两者都用**我们自己算的分配**（见 `Allocate`）——
                    //    原版那两个字段在 Cheater 下恒 0，不能信。
                    if (SlotsOf(deck, t) < t.LaunchCount) continue;      // 还卡在等机位
                    if (CrewOf(deck, t) < 1) continue;                   // 还卡在等地勤
                    // ⚠ **和甲板整备一样：按游戏时间推进**（`dt` 就是 `GameTime.deltaTime`）。
                    //   时长本身＝"原版该挂载的整备时间 ×1.2 ×架数 ÷ 地勤"（`OrderReady` 里算好的），
                    //   地勤/机位只在**能不能开工**那道闸上起作用（见上面）。
                    //   ⚠ 历史：2026-10-13 曾经"乘时序倍率导致 Cheater 档一帧抹平"而去掉；2026-10-14 用户要求
                    //     "原版有整备时间设置（按档位折算比例），需要同时为玩家和 AI 应用这一选项" ⇒ 又加回来了，
                    //     **这是有意为之**：选 Cheater 就该瞬间完成，与原版 `HandleReadyUpTask` 一致。
                    // ★ **乘原版的"整备时间"档位倍率**（用户 2026-10-14："原版有整备时间设置（应该是按档位
                    //   折算比例），需要同时为玩家和 AI 应用这一选项"）：Cheater 档瞬间完成、Realistic 档原速。
                    //   地勤人数那一项**不乘**（时长里已经把"架数 ÷ 地勤"折进去了，见 `OrderReady`）。
                    s[t._uid] = Mathf.Max(0f, v - dt * DeckOpsTuning.TimingsMultiplier());
                }
            }
        }

        // ── 地勤 / 机库位数分配（照原版"先到先得"，自己算）────────────────────────────────
        /// <summary>`_uid` → `[0]`=分到的地勤人数、`[1]`=占用的机库位数。</summary>
        private static readonly ConditionalWeakTable<FlightDeck, Dictionary<Guid, int[]>> Alloc =
            new ConditionalWeakTable<FlightDeck, Dictionary<Guid, int[]>>();

        private static Dictionary<Guid, int[]> AllocOf(FlightDeck deck)
        {
            if (deck == null) return null;
            Dictionary<Guid, int[]> m;
            if (!Alloc.TryGetValue(deck, out m)) { m = new Dictionary<Guid, int[]>(); Alloc.Add(deck, m); }
            return m;
        }

        /// <summary>
        /// **照原版的"先到先得"给整备单分配地勤人数与机库位数**（用户 2026-10-13："机库整备应该占用地勤数量
        /// 与机库占用，查看原版"）。规则抄 `PendingLaunchTask.UpdateAssignedGroundCrew/UpdateAssignedDeckSpots`：
        ///   · 按 `FlightDeckTasks` 里的**下单顺序**逐单分配；
        ///   · 地勤：每单拿走 `min(LaunchCount, 剩余地勤)`，总数 ≤ `FlightDeck.GroundCrewCount`；
        ///   · 机库占用：同理，总数 ≤ `FlightDeck.DeckParkSlots`；
        ///   · 拿不满自己的 `LaunchCount` → 这单"等机位/等地勤"，不计时。
        /// **为什么自己算**：Cheater 时序下原版 `AssignedDeckParkSlots` 恒返回 0，
        /// `HandleAwaitSpawnTask.onEnter` 还会把 `AssignedGroundCrew` 清 0 —— 那两个字段都不可信。
        /// </summary>
        private static void Allocate(FlightDeck deck)
        {
            try
            {
                var map = AllocOf(deck);
                if (map == null) return;
                map.Clear();
                var tasks = deck.FlightDeckTasks;
                if (tasks == null) return;
                int crewLeft = Mathf.Max(0, deck.GroundCrewCount);
                int slotLeft = Mathf.Max(0, deck.DeckParkSlots);
                for (int i = 0; i < tasks.Count; i++)
                {
                    var t = tasks[i] as PendingLaunchTask;
                    if (t == null || t.LaunchCount <= 0) continue;
                    if (!IsPrepared(deck, t)) continue;                  // 只管 mod 的整备单
                    int c = Mathf.Min(t.LaunchCount, crewLeft);
                    int s = Mathf.Min(t.LaunchCount, slotLeft);
                    crewLeft -= c; slotLeft -= s;
                    map[t._uid] = new[] { c, s };
                }
            }
            catch { /* 忽略 */ }
        }

        /// <summary>这条整备单本帧分到的地勤人数（不是整备单 → 0）。</summary>
        public static int CrewOf(FlightDeck deck, PendingLaunchTask t)
        {
            int[] v;
            try { var m = AllocOf(deck); if (m != null && t != null && m.TryGetValue(t._uid, out v)) return v[0]; }
            catch { /* 忽略 */ }
            return 0;
        }

        /// <summary>这条整备单本帧占用的机库位数。</summary>
        public static int SlotsOf(FlightDeck deck, PendingLaunchTask t)
        {
            int[] v;
            try { var m = AllocOf(deck); if (m != null && t != null && m.TryGetValue(t._uid, out v)) return v[1]; }
            catch { /* 忽略 */ }
            return 0;
        }

        /// <summary>本舰**整备单占用的地勤总数 / 机库位数**（面板那两条进度条用）。</summary>
        public static void Usage(FlightDeck deck, out int crew, out int slots)
        {
            crew = 0; slots = 0;
            try
            {
                var m = AllocOf(deck);
                if (m == null) return;
                var rem = SetOf(deck);          // Guid → 剩余整备秒数（≤0 = 整备已完成）
                foreach (var kv in m)
                {
                    if (kv.Value == null) continue;
                    slots += kv.Value[1];       // **停放位**：只要那架还在机库里就占着
                    // ★ **地勤只在"整备进行中"占用**（用户 2026-10-15："飞机仅在机库内整备的时候占用地勤，
                    //   整备完成就不占用"）：整备一完成就把它那份地勤名额还回去 ——
                    //   否则整备好的那几架会一直吊着地勤，后面排队的单子永远卡在"等地勤"。
                    float r;
                    if (rem != null && rem.TryGetValue(kv.Key, out r) && r > 0f) crew += kv.Value[0];
                }
            }
            catch { /* 忽略 */ }
        }

        /// <summary>当前飞行甲板时序模式（读不到按 Realistic）。</summary>
        private static FlightDeckTimingsMode TimingsMode()
        {
            try { return Singleton<OptionsManager>.Instance.FlightDeckTimingsMode; }
            catch { return FlightDeckTimingsMode.Realistic; }
        }

        /// <summary>
        /// 这条整备单现在卡在哪一档（给面板显示用）：**0=整备中 / 1=等机位 / 2=等地勤 / -1=已完成或不是整备单**。
        /// 判据与原版 `HandleAwaitDeckSpaceTask` / `HandleAwaitGroundCrewTask` 一致。
        /// </summary>
        public static int WaitState(FlightDeck deck, PendingLaunchTask t, out int deckGot, out int deckNeed, out int crew)
        {
            deckGot = 0; deckNeed = 0; crew = 0;
            try
            {
                if (deck == null || t == null) return -1;
                deckNeed = Mathf.Max(1, t.LaunchCount);
                deckGot = SlotsOf(deck, t);                              // 用**我们自己算的分配**（原版那两个字段 Cheater 下恒 0）
                crew = CrewOf(deck, t);
                if (Remaining(deck, t) <= 0f) return -1;                 // 整备已完成
                if (deckGot < deckNeed) return 1;                        // 等机位
                if (crew < 1) return 2;                                  // 等地勤
                return 0;                                                // 正在整备
            }
            catch { return -1; }
        }

        /// <summary>
        /// 这艘船上还有没有**该机型/中队**的整备单没发出去（`squadronIndex &lt; 0` = 不限中队）。
        /// 面板的机型/中队下拉要用它：整备会把 `Numbers` 扣到 0，光看 `Numbers` 会让机型从下拉里消失。
        /// </summary>
        public static bool AnyPrepared(FlightDeck deck, int vehicleIndex, int squadronIndex)
        {
            try
            {
                if (deck == null) return false;
                var tasks = deck.FlightDeckTasks;
                if (tasks == null) return false;
                for (int i = 0; i < tasks.Count; i++)
                {
                    var t = tasks[i] as PendingLaunchTask;
                    if (t == null || t.LaunchCount <= 0) continue;
                    if (!IsPrepared(deck, t)) continue;
                    if (vehicleIndex >= 0 && t._vehicleIndex != vehicleIndex) continue;
                    if (squadronIndex >= 0 && t._squadronIndex != squadronIndex) continue;
                    return true;
                }
            }
            catch { /* 忽略 */ }
            return false;
        }

        /// <summary>该机型/中队当前**整备单上的**总架数（`squadronIndex &lt; 0` = 不限中队）。</summary>
        public static int CountPrepared(FlightDeck deck, int vehicleIndex, int squadronIndex)
        {
            int n = 0;
            try
            {
                if (deck == null) return 0;
                var tasks = deck.FlightDeckTasks;
                if (tasks == null) return 0;
                for (int i = 0; i < tasks.Count; i++)
                {
                    var t = tasks[i] as PendingLaunchTask;
                    if (t == null || t.LaunchCount <= 0) continue;
                    if (!IsPrepared(deck, t)) continue;
                    if (vehicleIndex >= 0 && t._vehicleIndex != vehicleIndex) continue;
                    if (squadronIndex >= 0 && t._squadronIndex != squadronIndex) continue;
                    n += t.LaunchCount;
                }
            }
            catch { /* 忽略 */ }
            return n;
        }

        /// <summary>清掉已经不存在的单子（任务列表里没了就顺手移除登记）。</summary>
        public static void Prune(FlightDeck deck)
        {
            try
            {
                if (deck == null) return;
                var s = SetOf(deck);
                if (s == null || s.Count == 0) return;
                var tasks = deck.FlightDeckTasks;
                if (tasks == null) { s.Clear(); return; }
                var alive = new HashSet<Guid>();
                for (int i = 0; i < tasks.Count; i++)
                {
                    var t = tasks[i] as PendingLaunchTask;
                    if (t != null) alive.Add(t._uid);
                }
                var keys = new List<Guid>(s.Keys);
                for (int i = 0; i < keys.Count; i++)
                    if (!alive.Contains(keys[i])) s.Remove(keys[i]);
            }
            catch { /* 忽略 */ }
        }
    }
}
