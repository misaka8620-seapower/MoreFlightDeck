using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// **未提前准备机队时自动生成飞机**（用户 2026-12-11）。
    ///
    /// 背景：任务/战役里如果没给航母配 `[AirGroup]`（或变体的 `CustomAirGroup`），
    /// `FlightDeck._vehiclesOnBoard` 里各机型的 `Numbers` 全是 0 —— 甲板面板里一架飞机都调不出来。
    /// 本功能在这种"空机队"的**玩家航母**上兜底：
    ///   ① 按机型（战斗机 → 预警机 → 反潜机）给机库补 `AutoAirWingPerType` 架库存；
    ///   ② `AutoAirWingOnDeck=1` 时再直接把这些飞机摆到甲板停放位上
    ///      （走与"提前整备/初始停放"完全同一套 `DeckOpsReadyUp.SpawnAtFreeSpot`：
    ///       扣库存/弹药、挂状态机、折翼、关尾气，之后照常能加油/整备/起飞）。
    ///
    /// 只在这些前提下触发：
    ///   · 该舰启用了 mod、是**玩家舰**、总开关开着；
    ///   · 机队**完全为空**（`TotalVehiclesOnBoard()==0` 且没有任何 pending 任务）；
    ///   · 任务**没有**写"提前整备"（有就尊重任务自己的编制，见 `DeckOpsReadyUp.HasEntries`）；
    ///   · 不是读档（读档时飞机本来就在）。
    /// </summary>
    internal static class DeckOpsAutoAirWing
    {
        /// <summary>等甲板建好的舰（弱表不能枚举，另留强引用表）。</summary>
        private static readonly List<FlightDeck> Waiting = new List<FlightDeck>();
        private static readonly List<float> Since = new List<float>();

        /// <summary>登记过（只登记一次，免得 `LoadFromInI` 重入时重复排队）。</summary>
        private static readonly ConditionalWeakTable<FlightDeck, object> Seen =
            new ConditionalWeakTable<FlightDeck, object>();

        /// <summary>等甲板就绪的上限（秒）。</summary>
        private const float ReadyTimeout = 60f;

        /// <summary>由 `FlightDeck.LoadFromInI` 的 Postfix 调用（该舰启用 mod 时）。</summary>
        public static void Register(FlightDeck deck)
        {
            try
            {
                if (deck == null || deck._baseObject == null) return;
                if (!deck._baseObject.IsPlayerObject) return;
                if (Seen.TryGetValue(deck, out _)) return;
                Seen.Add(deck, new object());
                Waiting.Add(deck);
                Since.Add(Time.unscaledTime);
            }
            catch { /* 忽略 */ }
        }

        /// <summary>由 `FlightDeckOpsDriver` 每帧调用（排在 `<see cref="DeckOpsInitialParking.Tick"/>` 之前）。</summary>
        public static void Tick()
        {
            if (Waiting.Count == 0) return;
            for (int i = Waiting.Count - 1; i >= 0; i--)
            {
                var deck = Waiting[i];
                float t0 = i < Since.Count ? Since[i] : 0f;
                if (deck == null || deck._baseObject == null)
                {
                    Waiting.RemoveAt(i); if (i < Since.Count) Since.RemoveAt(i);
                    continue;
                }

                var cfg = FlightDeckOpsConfig.Loaded;
                if (cfg == null || !cfg.Enabled || !cfg.AutoAirWing)
                {
                    Waiting.RemoveAt(i); if (i < Since.Count) Since.RemoveAt(i);
                    continue;
                }

                // 等 2 秒：任务参数（[AirGroup]/提前整备）与甲板登记是同一帧的事
                if (Time.unscaledTime - t0 < 2f) continue;

                if (!Ready(deck))
                {
                    if (Time.unscaledTime - t0 > ReadyTimeout)
                    {
                        Waiting.RemoveAt(i); if (i < Since.Count) Since.RemoveAt(i);
                        FlightDeckOpsDebug.Diag("FlightDeckOps: [自动机队] 甲板 " + ReadyTimeout.ToString("0")
                            + " 秒内没就绪 → 放弃");
                    }
                    continue;
                }

                Waiting.RemoveAt(i); if (i < Since.Count) Since.RemoveAt(i);

                // 读档：飞机本来就在（或本来就没有），别凭空加一批
                if (SaveLoadManager.IsASaveFile) continue;

                // 任务自己写了"提前整备"就尊重任务编制（没库存时原版也是空机队，不硬补）
                if (DeckOpsReadyUp.HasEntries(deck))
                {
                    FlightDeckOpsDebug.Diag("FlightDeckOps: [自动机队] 该舰有提前整备 → 跳过自动机队");
                    continue;
                }

                // 机队不为空（机库/甲板/在飞/待出库都算）→ 不需要兜底
                if (HasAnyAircraft(deck)) continue;

                try { Apply(deck, cfg); }
                catch (Exception e) { FlightDeckOpsDebug.Warn("FlightDeckOps: [自动机队] 执行异常: " + e); }
            }
        }

        private static bool Ready(FlightDeck deck)
        {
            try
            {
                DeckOpsProfile prof;
                if (!DeckOpsRegistry.TryGet(deck, out prof) || prof == null) return false;
                if (!prof.HasAnyZone) return false;
                if (deck._vehiclesOnBoard == null || deck._vehiclesOnBoard.Count == 0) return false;
                return true;
            }
            catch { return false; }
        }

        /// <summary>这艘舰上一架飞机都没有（机库库存 + 在飞 + 待出库任务全空）。</summary>
        private static bool HasAnyAircraft(FlightDeck deck)
        {
            try
            {
                if (deck.TotalVehiclesOnBoard() > 0) return true;
                if (deck.TotalVehiclesInAir() > 0) return true;
                var tasks = deck.FlightDeckTasks;
                if (tasks != null)
                    for (int i = 0; i < tasks.Count; i++)
                    {
                        var t = tasks[i] as PendingLaunchTask;
                        if (t != null && t.LaunchCount > 0) return true;
                    }
                return false;
            }
            catch { return true; }     // 读不出来就当"有"，宁可不补
        }

        private static void Apply(FlightDeck deck, FlightDeckOpsConfig cfg)
        {
            int perType = Mathf.Clamp(cfg.AutoAirWingPerType, 1, 24);
            int capacity = Mathf.Max(0, deck.MaxAircraftOnBoard - deck.AircraftCurrentlyOnBoard);

            var plans = new List<Plan>();
            var types = CandidateTypes(deck);
            for (int i = 0; i < types.Count && capacity > 0; i++)
            {
                var vt = types[i];
                var sq = vt.Squadrons != null && vt.Squadrons.Count > 0 ? vt.Squadrons[0] : null;
                if (sq == null) continue;
                int n = Mathf.Min(perType, capacity);
                int before = vt.Numbers;
                bool ok;
                try { ok = deck.AddVehicle(vt._fileName, sq._name, n, sq.CrewSkill, false, true); }
                catch { ok = false; }
                if (!ok) continue;
                int added = Mathf.Max(0, vt.Numbers - before);        // AddVehicle 可能按容量截断
                if (added <= 0) continue;
                capacity -= added;
                plans.Add(new Plan { Vt = vt, Sq = sq, Count = added });
            }

            if (plans.Count == 0)
            {
                FlightDeckOpsDebug.Info("FlightDeckOps: [自动机队] 没有可补的机型（无中队/无挂载/容量已满）");
                return;
            }

            // 空机队时原版把弹药容量算成 0（`CheckForEmptyHangars` 按 Numbers 求和）——
            // 不补这一下，生成会卡在 `CanLaunchVehicle`（弹药不足）。
            EnsureAmmo(deck);
            try { deck.UpdateLoadoutsAvailability(); } catch { /* 忽略 */ }

            int onDeck = 0;
            if (cfg.AutoAirWingOnDeck)
            {
                var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < plans.Count; i++)
                {
                    var p = plans[i];
                    var loadout = PickLoadout(p.Vt);
                    if (loadout == null) continue;
                    UnitFormation formation = null;
                    int batch = 0;
                    int squadMax = HasRole(p.Vt, ObjectBaseParameters.UnitRoles.Fighter) ? 2 : 0;
                    for (int k = 0; k < p.Count; k++)
                    {
                        if (!DeckOpsReadyUp.SpawnAtFreeSpot(deck, p.Vt, loadout, p.Sq,
                                                           ref formation, ref batch, used, squadMax))
                            break;
                        onDeck++;
                    }
                }
            }

            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < plans.Count; i++)
            {
                if (i > 0) sb.Append("，");
                sb.Append(plans[i].Vt._fileName).Append(" ×").Append(plans[i].Count);
            }
            FlightDeckOpsDebug.Info("FlightDeckOps: [自动机队] 未准备机队 → 已补 " + sb
                + "（甲板 " + onDeck + " 架，其余在机库）（舰 "
                + (deck._baseObject != null ? deck._baseObject.getUIDAndName() : "?") + "）");
        }

        private struct Plan
        {
            public VehicleTypeOnBoard Vt;
            public Squadron Sq;
            public int Count;
        }

        /// <summary>
        /// 候选机型：按 **战斗机 → 预警机 → 反潜机** 排序（同级按 `_vehiclesOnBoard` 原顺序）；
        /// 三种角色一个都没有时，只拿第一个"有中队、有挂载"的机型兜底，避免把运输机/加油机也各补 4 架。
        /// </summary>
        private static List<VehicleTypeOnBoard> CandidateTypes(FlightDeck deck)
        {
            var roleList = new List<VehicleTypeOnBoard>();
            var fallback = new List<VehicleTypeOnBoard>();
            try
            {
                for (int i = 0; i < deck._vehiclesOnBoard.Count; i++)
                {
                    var vt = deck._vehiclesOnBoard[i];
                    if (vt == null || vt.Squadrons == null || vt.Squadrons.Count == 0) continue;
                    if (vt.Loadouts == null || vt.Loadouts.Count == 0) continue;
                    if (RoleRank(vt) < 3) roleList.Add(vt);
                    else if (fallback.Count == 0) fallback.Add(vt);
                }
                roleList.Sort((a, b) => RoleRank(a).CompareTo(RoleRank(b)));
            }
            catch { /* 忽略 */ }
            return roleList.Count > 0 ? roleList : fallback;
        }

        private static int RoleRank(VehicleTypeOnBoard vt)
        {
            if (HasRole(vt, ObjectBaseParameters.UnitRoles.Fighter)) return 0;
            if (HasRole(vt, ObjectBaseParameters.UnitRoles.AEW)) return 1;
            if (HasRole(vt, ObjectBaseParameters.UnitRoles.ASW)) return 2;
            return 3;
        }

        private static bool HasRole(VehicleTypeOnBoard vt, ObjectBaseParameters.UnitRoles role)
        {
            if (vt == null || vt._unitRoles == null) return false;
            for (int i = 0; i < vt._unitRoles.Count; i++)
                if (vt._unitRoles[i] == role) return true;
            return false;
        }

        private static readonly string[] FighterLoadouts = { "AirToAir", "AirToAirLongRange" };
        private static readonly string[] AewLoadouts = { "AEW" };
        private static readonly string[] AswLoadouts =
            { "ASW", "ASWKiller", "ASWHunter", "ASWHunterLight", "ASWLongRange", "ASWBomb" };

        /// <summary>按角色挑挂载；全都没有才退 `Default`，再没有就用第一个挂载（同初始停放）。</summary>
        private static Loadout PickLoadout(VehicleTypeOnBoard vt)
        {
            try
            {
                if (vt == null || vt.Loadouts == null || vt.Loadouts.Count == 0) return null;
                string[] wants;
                int rank = RoleRank(vt);
                if (rank == 1) wants = AewLoadouts;
                else if (rank == 2) wants = AswLoadouts;
                else wants = FighterLoadouts;

                for (int w = 0; w < wants.Length; w++)
                    for (int i = 0; i < vt.Loadouts.Count; i++)
                    {
                        var l = vt.Loadouts[i];
                        if (l != null && string.Equals(l.Name, wants[w], StringComparison.OrdinalIgnoreCase))
                            return l;
                    }
                for (int i = 0; i < vt.Loadouts.Count; i++)
                {
                    var l = vt.Loadouts[i];
                    if (l != null && string.Equals(l.Name, "Default", StringComparison.OrdinalIgnoreCase))
                        return l;
                }
                for (int i = 0; i < vt.Loadouts.Count; i++)
                    if (vt.Loadouts[i] != null) return vt.Loadouts[i];
            }
            catch { /* 忽略 */ }
            return null;
        }

        /// <summary>
        /// **空机队补弹药容量** —— 照抄原版 `FlightDeck.CheckForEmptyHangars` 的算法
        /// （只在 `_ammoCapacity==0 && 无问责弹药` 时才动，容量已经配好的舰不受影响）。
        ///
        /// 原版在 `LoadFlightDeckAirgroupAndAmmo` 末尾按 `Numbers` 求和算容量；空机队 ⇒ 容量 0。
        /// 我们是在那之后才补的飞机，所以必须自己把这笔账补上，否则 `CanLaunchVehicle` 永远 false。
        /// </summary>
        private static void EnsureAmmo(FlightDeck deck)
        {
            try
            {
                if (deck._ammoCapacity > 0f || deck._accountableAmmunitionCapacity.Count > 0) return;

                float capacity = 0f;
                var acctCap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < deck._vehiclesOnBoard.Count; i++)
                {
                    var vt = deck._vehiclesOnBoard[i];
                    if (vt == null || vt.Numbers < 1) continue;

                    float perPlane = 0f;
                    var acct = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    for (int k = 0; k < vt.Loadouts.Count; k++)
                    {
                        var lo = vt.Loadouts[k];
                        if (lo == null) continue;
                        float pts = lo._ammoPoints;
                        int mult = 1;
                        switch (lo.Name)
                        {
                            case "Default":
                            case "Ferry":
                            case "Empty":
                            case "AirToAir":
                            case "AirToAirLongRange":
                                pts *= 4f; break;
                            case "AirToAirIntercept":
                                pts *= 2f; break;
                            case "Strike":
                            case "StrikeLongRange":
                            case "StrikePrecision":
                                pts *= 2f; break;
                            case "CAS":
                            case "AntiArmor":
                                pts *= 4f; break;
                            case "ASW":
                            case "ASWHunter":
                            case "ASWKiller":
                                mult = 10; pts *= 8f; break;
                        }
                        if (pts > perPlane) perPlane = pts;
                        foreach (var kv in lo._accountableAmmunition)
                        {
                            int v = kv.Value * mult;
                            int old;
                            if (!acct.TryGetValue(kv.Key, out old) || v > old) acct[kv.Key] = v;
                        }
                    }

                    capacity += perPlane * vt.Numbers;
                    foreach (var kv in acct)
                    {
                        int v = kv.Value * vt.Numbers;
                        int old;
                        if (!acctCap.TryGetValue(kv.Key, out old) || v > old) acctCap[kv.Key] = v;
                    }
                }

                deck._ammoCapacity = capacity;
                deck._currentAmmo = capacity;
                foreach (var kv in acctCap)
                {
                    deck._accountableAmmunitionCapacity[kv.Key] = kv.Value;
                    deck._accountableAmmunition[kv.Key] = kv.Value;
                }
                FlightDeckOpsDebug.Info("FlightDeckOps: [自动机队] 空机队补弹药容量 = " + capacity.ToString("0")
                    + "，问责弹药 " + acctCap.Count + " 类");
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: [自动机队] 补弹药异常: " + e.Message);
            }
        }
    }
}
