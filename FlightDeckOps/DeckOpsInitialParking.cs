using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// **初始停放**（用户 2026-10-15）：在存放位段里声明"这里是初始停放位、停战斗机还是预警机"，
    /// 航母一生成就按声明从**机库**里取对应的飞机摆上去。
    ///
    /// 规则：
    ///   · 词条写在**存放位段**里（`[MoreTaxiPointN]` / `[TaxiPointN]`）：
    ///         `DeckOpsInitialSpot=Fighter`   —— 这里初始停一架**战斗机**
    ///         `DeckOpsInitialSpot=AEW`       —— 这里初始停一架**预警机**
    ///         `DeckOpsInitialSpot=ASW`       —— 这里初始停一架**反潜直升机**
    ///     （不写＝这个位子不参与初始停放；值大小写不敏感。）
    ///   · **只有任务没带"提前整备"飞机时才摆**（用户："如果没有提前整备飞机，就在航母机库内找…"）
    ///     —— 有提前整备就全听任务的（见 <see cref="DeckOpsReadyUp"/>）。
    ///   · 机型从该舰 `_vehiclesOnBoard` 里按角色挑：战斗机＝`UnitRoles.Fighter`、预警机＝`UnitRoles.AEW`、
    ///     反潜直升机＝`UnitRoles.ASW` **且机型是直升机**，
    ///     只在**机库里还有货**（`Numbers &gt; 0`）的机型里挑，货最多的优先；
    ///     **找不到对应机型 / 数量不够 ⇒ 这个点位跳过**（用户 2026-10-15）。
    ///   · 编队（用户 2026-10-15）：**战斗机每 2 架编一个小队**（`Vic` 队形，头一架当长机）；
    ///     **预警机 / 反潜直升机不编队**。
    ///   · 挂载：战斗机取 `AirToAir`、预警机取 `AEW`、反潜直升机**依次试**
    ///     `ASW → ASWKiller → ASWHunter → ASWHunterLight → ASWLongRange → ASWBomb`，
    ///     **全都没有才退 `Default`**（用户 2026-10-15 给的反潜查找顺序）；
    ///     `Default` 也没有就**兜底用该机型的第一个挂载** —— 有些 mod 机型只写了一个挂载
    ///     （`fr_e2c.ini` 就只写了 `AvailableLoadouts=Recon`，没有 AEW 也没有 Default，
    ///     不加这层兜底整条点位会被跳过，用户 2026-10-15 报的就是这个）。
    ///   · 摆放方式与提前整备**完全同一套**（`DeckOpsReadyUp.SpawnAt` → 直接生成在停放位上、
    ///     扣库存与弹药、挂原版状态机、折翼、地面仰角）。
    /// </summary>
    internal static class DeckOpsInitialParking
    {
        /// <summary>等甲板就绪的舰（弱表不能枚举，另留强引用表）。</summary>
        private static readonly List<FlightDeck> Waiting = new List<FlightDeck>();
        private static readonly ConditionalWeakTable<FlightDeck, object> Seen =
            new ConditionalWeakTable<FlightDeck, object>();
        private static readonly List<float> Since = new List<float>();

        /// <summary>就绪等待上限（秒）：甲板迟迟没建起来就放弃。</summary>
        private const float ReadyTimeout = 60f;

        /// <summary>由 `FlightDeck.LoadFromInI` 的 Postfix 调用（该舰启用 mod 时）——"航母生成时"。</summary>
        public static void Register(FlightDeck deck)
        {
            try
            {
                if (deck == null) return;
                // ★ **只管玩家舰**（用户 2026-10-15："AI 航母的提前整备，需要同原版一样存在机库里"）：
                //   AI 舰的"提前整备"在原版里只是写 `_aiPreparationData`（缩短后续整备时间），
                //   **不生成飞机、飞机留在机库**。mod 这套"开局直接摆到甲板上"是给**玩家舰**的口径，
                //   套到 AI 舰上就等于把它的库存飞机搬出机库 —— 与"照原版"不符。
                if (deck._baseObject == null || !deck._baseObject.IsPlayerObject) return;
                if (Seen.TryGetValue(deck, out _)) return;
                Seen.Add(deck, new object());
                Waiting.Add(deck);
                Since.Add(Time.unscaledTime);
            }
            catch { /* 忽略 */ }
        }

        /// <summary>由 <see cref="FlightDeckOpsDriver"/> 每帧调用。</summary>
        public static void Tick()
        {
            if (Waiting.Count == 0) return;
            for (int i = Waiting.Count - 1; i >= 0; i--)
            {
                var deck = Waiting[i];
                float t0 = i < Since.Count ? Since[i] : 0f;
                if (deck == null || deck._baseObject == null)
                { Waiting.RemoveAt(i); if (i < Since.Count) Since.RemoveAt(i); continue; }

                // 先等 2 秒再动手：任务参数（`SetAdditionalParameters` 里读的 `FlightDeck_ReadyUpTaskN`）
                // 与本舰登记是**同一帧**的事，早于它的 tick 会把"有提前整备"误判成"没有"。
                if (Time.unscaledTime - t0 < 2f) continue;

                if (!Ready(deck))
                {
                    if (Time.unscaledTime - t0 > ReadyTimeout)
                    {
                        Waiting.RemoveAt(i); if (i < Since.Count) Since.RemoveAt(i);
                        FlightDeckOpsDebug.Diag("FlightDeckOps: [初始停放] 甲板 " + ReadyTimeout.ToString("0")
                            + " 秒内没就绪 → 放弃");
                    }
                    continue;
                }
                Waiting.RemoveAt(i); if (i < Since.Count) Since.RemoveAt(i);
                try { Apply(deck); }
                catch (Exception e) { FlightDeckOpsDebug.Warn("FlightDeckOps: [初始停放] 执行异常: " + e); }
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

        private static void Apply(FlightDeck deck)
        {
            // 面板开关《开局按初始停放点摆机》（cfg `InitialParking`，2026-12-22）：关掉就不摆
            var cfg = FlightDeckOpsConfig.Loaded;
            if (cfg != null && (!cfg.Enabled || !cfg.InitialParking))
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: [初始停放] cfg 已关闭 InitialParking → 跳过");
                return;
            }

            // 读档恢复：飞机早就在了，别再摆一遍（否则一读档凭空多一批）
            if (SaveLoadManager.IsASaveFile) return;

            // ① **有提前整备就不摆初始停放**（用户 2026-10-15 的原话）
            if (DeckOpsReadyUp.HasEntries(deck))
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: [初始停放] 该舰有提前整备飞机 → 跳过初始停放");
                return;
            }

            // ② 收集声明了 `DeckOpsInitialSpot` 的存放位（按段名序号从小到大）
            var spots = InitialSpots(deck);
            if (spots.Count == 0) return;

            // ③ 逐位生成
            int done = 0, noPlane = 0, failed = 0;
            UnitFormation formation = null;      // 战斗机每 2 架一队；别的机型不编队
            for (int i = 0; i < spots.Count; i++)
            {
                var kind = spots[i].Value;
                string spot = spots[i].Key;

                // ★ **按顺序放位：这个位子不能放就跳过、继续看下一个**（用户 2026-10-15：
                //   "按路点顺序放位，如果下一个位与这一个位互斥、跳过下一个位"）。
                //   判据与"提前整备"那套一致（`DeckOpsReadyUp.NextUsableSpot`）：
                //   · 已经有飞机（停着/正要去）→ 跳过（叠飞机谁也受不了）；
                //   · 与**已经放上飞机的位子互斥**（`DeckOpsBlocks` 双向）→ 跳过；
                //   · 与**开着的**起飞位/降落位互斥 → 跳过。
                //   ⚠ 声明的位子是**写死**的，不像提前整备那样能顺延 —— 所以这里只跳过，
                //     不另找位子（用户给的语义就是"跳过下一个位"）。
                if (DeckOpsZones.SpotClaimedBy(deck, spot, null) != null)
                {
                    noPlane++;
                    FlightDeckOpsDebug.Diag("FlightDeckOps: [初始停放] " + spot + " 上已经有飞机 → 跳过");
                    continue;
                }
                // `DeckOpsForceSpot=1` 的位子**强制停放**：忽略互斥（与开着的起降位、别的点位都不算）
                if (!DeckOpsReadyUp.IsForceSpot(deck, spot))
                {
                    var clash = DeckOpsZones.BlockedBy(deck, spot, null);
                    if (clash != null)
                    {
                        noPlane++;
                        FlightDeckOpsDebug.Diag("FlightDeckOps: [初始停放] " + spot + " 与已停的 "
                            + clash.DisplayName + " 互斥 → 跳过（要硬放就给这个位子加 DeckOpsForceSpot=1）");
                        continue;
                    }
                    string openPt = DeckOpsZones.BlockedByOpenPoint(deck, spot);
                    if (!string.IsNullOrEmpty(openPt))
                    {
                        noPlane++;
                        FlightDeckOpsDebug.Diag("FlightDeckOps: [初始停放] " + spot + " 与开着的 "
                            + openPt + " 互斥 → 跳过（要硬放就给这个位子加 DeckOpsForceSpot=1）");
                        continue;
                    }
                }

                var vt = PickVehicle(deck, kind);
                if (vt == null)
                {
                    noPlane++;
                    FlightDeckOpsDebug.Diag("FlightDeckOps: [初始停放] " + spot + " 要"
                        + KindText(kind) + "，但机库里没有这种机型（或已无货）→ 跳过");
                    continue;
                }
                var wants = KindLoadouts(kind);
                var loadout = PickLoadout(vt, wants);
                if (loadout == null)
                {
                    noPlane++;
                    FlightDeckOpsDebug.Diag("FlightDeckOps: [初始停放] " + vt._fileName
                        + " 一个挂载都没有（" + string.Join(" / ", wants) + " 与 Default 都没有）→ 跳过 " + spot);
                    continue;
                }
                if (!IsWanted(wants, loadout.Name))
                    FlightDeckOpsDebug.Diag("FlightDeckOps: [初始停放] " + vt._fileName + " 没有 "
                        + string.Join(" / ", wants) + " 与 Default，兜底用它的挂载 " + loadout.Name + "（" + spot + "）");
                var squadron = vt.Squadrons != null && vt.Squadrons.Count > 0 ? vt.Squadrons[0] : null;
                // ★ **编队口径**（用户 2026-10-15）：**战斗机每 2 架一个小队**（长机 + 僚机）；
                //   **预警机 / 反潜直升机不编队**。
                //   ⚠ **不看位子在哪、允许混排**（用户 2026-10-15 补："不用看位置，允许混排，
                //   按战斗机+点位顺序即可"）—— 所以这里**不**因为中间插了预警机/直升机就把
                //   战斗机队断掉：编队只按"战斗机的出现顺序"凑，每满 2 架开新队。
                int squadMax = kind == SpotKind.Fighter ? 2 : 0;
                if (DeckOpsReadyUp.SpawnAt(deck, vt, loadout, spot, squadron, ref formation, squadMax)) done++;
                else failed++;
            }
            // ⚠ **初始停放不做"塞到升降机位"的兜底**：它的位子是**声明死**的（用户口径："跳过下一个位"），
            //   没摆成通常是互斥/没机型 —— 硬塞到梯位等于违背声明。升降机兜底只给**数量超出布板**的
            //   提前整备（见 `DeckOpsReadyUp.Apply` 的 ②-1.5）。

            FlightDeckOpsDebug.Info("FlightDeckOps: [初始停放] 完成 —— 摆上 " + done + " 架（声明 "
                + spots.Count + " 位，无机型 " + noPlane + "，生成失败 " + failed + "）（舰 "
                + (deck._baseObject != null ? deck._baseObject.getUIDAndName() : "?") + "）");
        }

        /// <summary>声明了初始停放的存放位：段名 → 是不是预警机（`Fighter` / `AEW`），按序号升序。</summary>
        /// <summary>初始停放位的类型。</summary>
        private enum SpotKind
        {
            Fighter,   // 战斗机（`UnitRoles.Fighter`）
            AEW,       // 预警机（`UnitRoles.AEW`）
            ASW,       // **反潜直升机**（`UnitRoles.ASW` + 必须是直升机）
        }

        private static string KindText(SpotKind k)
        {
            switch (k)
            {
                case SpotKind.AEW: return "预警机";
                case SpotKind.ASW: return "反潜直升机";
                default: return "战斗机";
            }
        }

        /// <summary>
        /// 这类飞机要用的挂载**候选名，按先后顺序**（都没有才退 `Default`）。
        ///
        /// `ASW` 这一档用户 2026-10-15 给了明确的查找顺序：
        /// `ASW → ASWKiller → ASWHunter → ASWHunterLight → ASWLongRange → ASWBomb`（各舰 ini 里的写法不一）。
        /// </summary>
        private static string[] KindLoadouts(SpotKind k)
        {
            switch (k)
            {
                case SpotKind.AEW: return AewLoadouts;
                case SpotKind.ASW: return AswLoadouts;
                default: return FighterLoadouts;
            }
        }

        private static readonly string[] FighterLoadouts = { "AirToAir" };
        private static readonly string[] AewLoadouts = { "AEW" };
        private static readonly string[] AswLoadouts =
            { "ASW", "ASWKiller", "ASWHunter", "ASWHunterLight", "ASWLongRange", "ASWBomb" };

        private static List<KeyValuePair<string, SpotKind>> InitialSpots(FlightDeck deck)
        {
            var list = new List<KeyValuePair<string, SpotKind>>();
            try
            {
                DeckOpsProfile prof;
                if (!DeckOpsRegistry.TryGet(deck, out prof) || prof == null) return list;
                var all = new List<string>();
                Collect(all, prof.ParkingPoints);
                Collect(all, prof.FuelingPoints);
                Collect(all, prof.RearmingPoints);
                all.Sort(CompareSection);

                var obp = deck._baseObject != null ? deck._baseObject._obp : null;
                var ini = obp != null ? DeckOpsIni.Resolve(obp) : null;
                if (ini == null) return list;

                for (int i = 0; i < all.Count; i++)
                {
                    string s = all[i];
                    if (string.IsNullOrEmpty(s)) continue;
                    // 段名可能写成 `[MoreTaxiPointN]`（未搬）或 `[TaxiPointN]`（搬过的运行时名）——两个都查
                    string raw = DeckOpsIni.ReadKey(ini, s, "DeckOpsInitialSpot", null);
                    if (string.IsNullOrEmpty(raw))
                    {
                        string alt = s.StartsWith("TaxiPoint", StringComparison.OrdinalIgnoreCase)
                            ? "More" + s : null;
                        if (alt != null) raw = DeckOpsIni.ReadKey(ini, alt, "DeckOpsInitialSpot", null);
                    }
                    if (string.IsNullOrEmpty(raw)) continue;
                    raw = raw.Trim();
                    SpotKind kind;
                    if (raw.Equals("Fighter", StringComparison.OrdinalIgnoreCase)
                        || raw.Equals("AirToAir", StringComparison.OrdinalIgnoreCase)) kind = SpotKind.Fighter;
                    else if (raw.Equals("AEW", StringComparison.OrdinalIgnoreCase)
                             || raw.Equals("AWACS", StringComparison.OrdinalIgnoreCase)) kind = SpotKind.AEW;
                    else if (raw.Equals("ASW", StringComparison.OrdinalIgnoreCase)
                             || raw.Equals("ASWH", StringComparison.OrdinalIgnoreCase)
                             || raw.Equals("HeloASW", StringComparison.OrdinalIgnoreCase)) kind = SpotKind.ASW;
                    else
                    {
                        FlightDeckOpsDebug.Diag("FlightDeckOps: [初始停放] " + s + " 的 DeckOpsInitialSpot="
                            + raw + " 认不出（只认 Fighter / AEW / ASW）→ 跳过");
                        continue;
                    }
                    list.Add(new KeyValuePair<string, SpotKind>(s, kind));
                }
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: [初始停放] 读词条异常: " + e.Message); }
            return list;
        }

        private static void Collect(List<string> dst, List<string> src)
        {
            if (src == null) return;
            for (int i = 0; i < src.Count; i++)
            {
                string s = src[i];
                if (string.IsNullOrEmpty(s)) continue;
                bool has = false;
                for (int k = 0; k < dst.Count; k++)
                    if (string.Equals(dst[k], s, StringComparison.OrdinalIgnoreCase)) { has = true; break; }
                if (!has) dst.Add(s);
            }
        }

        /// <summary>段名排序：尾部数字升序（没有数字的排最后）。</summary>
        private static int CompareSection(string a, string b)
        {
            int na = TailNumber(a), nb = TailNumber(b);
            if (na != nb) return na.CompareTo(nb);
            return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        }

        private static int TailNumber(string s)
        {
            if (string.IsNullOrEmpty(s)) return int.MaxValue;
            int i = s.Length;
            while (i > 0 && s[i - 1] >= '0' && s[i - 1] <= '9') i--;
            if (i == s.Length) return int.MaxValue;
            int n;
            return int.TryParse(s.Substring(i), out n) ? n : int.MaxValue;
        }

        /// <summary>
        /// 从机库里挑一台"角色对得上、还有货"的机型：战斗机＝`UnitRoles.Fighter`、预警机＝`UnitRoles.AEW`；
        /// 有多个就取**货最多**的那个。没有（或全没货）返回 null。
        /// </summary>
        private static VehicleTypeOnBoard PickVehicle(FlightDeck deck, SpotKind kind)
        {
            try
            {
                if (deck == null || deck._vehiclesOnBoard == null) return null;
                VehicleTypeOnBoard best = null;
                for (int i = 0; i < deck._vehiclesOnBoard.Count; i++)
                {
                    var vt = deck._vehiclesOnBoard[i];
                    if (vt == null || vt._unitRoles == null || vt.Numbers <= 0) continue;
                    bool match;
                    switch (kind)
                    {
                        case SpotKind.AEW:
                            match = HasRole(vt, ObjectBaseParameters.UnitRoles.AEW);
                            break;
                        case SpotKind.ASW:
                            // **反潜直升机**：角色带 ASW **且是直升机**（固定翼反潜机不占直升机位）
                            match = vt._type == VehicleType.Helicopter
                                 && HasRole(vt, ObjectBaseParameters.UnitRoles.ASW);
                            break;
                        default:
                            match = HasRole(vt, ObjectBaseParameters.UnitRoles.Fighter);
                            break;
                    }
                    if (!match) continue;
                    if (best == null || vt.Numbers > best.Numbers) best = vt;
                }
                return best;
            }
            catch { return null; }
        }

        /// <summary>这个挂载名在不在候选表里（不是 `Default` 也不是候选 ⇒ 就是兜底用的那个）。</summary>
        private static bool IsWanted(string[] wants, string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (string.Equals(name, "Default", StringComparison.OrdinalIgnoreCase)) return true;
            if (wants == null) return false;
            for (int i = 0; i < wants.Length; i++)
                if (string.Equals(wants[i], name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static bool HasRole(VehicleTypeOnBoard vt, ObjectBaseParameters.UnitRoles role)
        {
            if (vt == null || vt._unitRoles == null) return false;
            for (int i = 0; i < vt._unitRoles.Count; i++)
                if (vt._unitRoles[i] == role) return true;
            return false;
        }

        /// <summary>
        /// 按 <paramref name="wants"/> 的**先后顺序**找挂载（每一步大小写不敏感）；一个都没有才退 `Default`；
        /// 连 `Default` 都没有就**兜底用该机型的第一个挂载**。
        ///
        /// 兜底这一层是必要有的（用户 2026-10-15 报 "fr_e2c 没停到预警机位"）：
        /// 像 `fr_e2c.ini` 那样只写了 `AvailableLoadouts=Recon` 的 mod 机型，
        /// 表里既没有 `AEW` 也没有 `Default` —— 只按前两层找就会被当成"没挂载"整个点位跳过。
        /// 只有**连一个挂载都没有**（空表）才返回 null。
        /// </summary>
        private static Loadout PickLoadout(VehicleTypeOnBoard vt, string[] wants)
        {
            try
            {
                if (vt == null || vt.Loadouts == null || vt.Loadouts.Count == 0) return null;
                if (wants != null)
                    for (int w = 0; w < wants.Length; w++)
                    {
                        string want = wants[w];
                        if (string.IsNullOrEmpty(want)) continue;
                        for (int i = 0; i < vt.Loadouts.Count; i++)
                        {
                            var l = vt.Loadouts[i];
                            if (l == null || string.IsNullOrEmpty(l.Name)) continue;
                            if (string.Equals(l.Name, want, StringComparison.OrdinalIgnoreCase)) return l;
                        }
                    }
                for (int i = 0; i < vt.Loadouts.Count; i++)
                {
                    var l = vt.Loadouts[i];
                    if (l != null && string.Equals(l.Name, "Default", StringComparison.OrdinalIgnoreCase)) return l;
                }
                // 兜底：第一个能用的挂载（优先有名字的）
                for (int i = 0; i < vt.Loadouts.Count; i++)
                    if (vt.Loadouts[i] != null) return vt.Loadouts[i];
                return null;
            }
            catch { return null; }
        }
    }
}
