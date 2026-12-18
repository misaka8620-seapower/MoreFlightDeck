using System;
using System.Collections.Generic;
using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// **降落区净空**：有飞机正在降落时，别让别的飞机把滑行路线开进那块"降落区"。
    ///
    /// 用户 2026-10-11："有没有可能，当有飞机降落时，拒绝所有路径会进入 Recovery 1 rollout 的
    /// 移动指令？（除了以降落点为起始点的）"
    ///
    /// 判据用的是**原版的甲板区**（`[FlightDeck] NumberOfDeckZones` + `[DeckZoneN]`，见 <see cref="DeckZone"/>）——
    /// 这套数据原版运行期**没有任何系统在读**（只有甲板布局编辑器在读写/烘焙，见 `DeckOpsProfile.DeckZones` 的注释），
    /// 正好拿来当"哪块地是降落区"的现成多边形：**正在降落的那架飞机的降落点落在哪个区里，
    /// 那个区就是这次要净空的区**（你这艘船上是 `[DeckZone4] Name=Recovery 1 rollout` 那块跑道），
    /// 不用写死任何名字。
    ///
    /// 例外（用户明确要的）：**路线起点/飞机本身就在这个区里** —— 刚落地的飞机本来就停在区里，
    /// 它开出去（含《自动清空着舰区》自动派走）不能挡，否则跑道永远清不掉。
    ///
    /// ⚠ 判定**只认 `Type=Runway`**：`Deck`（整舰甲板外轮廓）/ `NoPark`（舰体结构）/ `Parking`（停机区）
    /// 一律跳过（用户 2026-10-12，见 <see cref="IsLandingZone"/>）。
    /// </summary>
    internal static class DeckOpsClearZone
    {
        /// <summary>
        /// 判定用的净空半径（**舰体本地单位**；1 单位 ≈ 67.2 m ⇒ 0.03 ≈ 2 m）。
        /// 给滑行线本身的宽度留一点余量，免得擦着边就算"进去了"。
        /// </summary>
        private const float ClearRadius = 0.03f;

        /// <summary>
        /// **降落航线剩多少个点以内才锁红区**（用户 2026-10-16："有飞机在降落航线的 5 点以内、降落前才锁红区"）。
        /// 判据用 `ObjectBase.GetNumberOfWaypoints()`（主航线 → 最后进近一路递减）。
        /// </summary>
        internal const int LandingZoneArmWaypoints = 5;

        /// <summary>
        /// **复飞判据的高度窗口**（舰体本地单位）—— 判"区内有没有飞机"时，只认
        /// **离该降落点甲板面 ± 这个值**以内的飞机（1 单位 ≈ 67.2 m ⇒ 0.2 ≈ 13 m）。
        ///
        /// ★ 为什么必须卡：`DeckZone.ContainsOrNearXZ` **只看 XZ**，而**飞越甲板正上方**的飞机
        /// （下滑道最后进近、通场、绕圈）XZ 也正好压在区内 —— 不卡高度就会把它们判成"跑道被占"。
        /// 甲板上停着的飞机（含刚接地滑跑的）与甲板面只差几米（起落架高度），在窗口里；
        /// **机库层**（甲板下 15~25 m）和空中都在窗口外。实测若发现误判/漏判，
        /// 调这一个常量即可（日志 `[复飞判定]` 会把命中的 localY 打出来）。
        /// </summary>
        private const float AircraftBand = 0.2f;

        /// <summary>`RouteEnters` 用的临时表（单线程，复用免得每次分配）。</summary>
        private static readonly List<DeckZone> Scratch = new List<DeckZone>();

        /// <summary>
        /// 这个甲板区**参不参与"降落区"判定** —— **只认 `Runway`**。
        ///
        /// 用户 2026-10-12："让降落甲板区判定忽略 Type=Deck 和 Type=NoPark" → "只认 Runway"。所以
        ///   · `Deck`＝**整块甲板的外轮廓**（甲板布局编辑器烘焙出来的 `Deck outline`）——
        ///     它把整条船罩住，任何降落点都"落在它里面" ⇒ 一旦算进来就是**全舰净空**；
        ///   · `NoPark`＝**舰体结构/障碍物**（上层建筑、桅杆那类，编辑器的 `Structure`）——
        ///     本来就不是地面；
        ///   · `Parking`＝**停机区**（不是降落跑道）。
        /// ⇒ 三者全不算。数据**照旧全部读进 `DeckOpsProfile.DeckZones`**（其余类型不删），只是判定时跳过。
        /// </summary>
        private static bool IsLandingZone(DeckZone z)
        {
            return z != null && z.Type == DeckZoneType.Runway;
        }

        /// <summary>把这次要净空的甲板区收进 <paramref name="into"/>（没有就清空）。</summary>
        public static void Collect(FlightDeck deck, List<DeckZone> into)
        {
            if (into == null) return;
            into.Clear();
            try
            {
                var prof = DeckOpsRegistry.GetOrCreate(deck);
                if (prof == null || prof.DeckZones.Count == 0) return;

                var list = FlightDeckOpsRuntime.Snapshot();
                for (int i = 0; i < list.Count; i++)
                {
                    var o = list[i];
                    if (o == null) continue;
                    if (deck != null && o.Deck != null && !ReferenceEquals(o.Deck, deck)) continue;
                    if (o.Phase != DeckOpsPhase.Approaching) continue;
                    // ★ **只对固定翼生效**（用户 2026-10-11）：直升机是**垂直落**、落在自己的起降点上，
                    //   不该让弹射跑道 / 固定翼降落带整片净空 —— 自检暴露过：你这艘舰的
                    //   `RecoveryPoint2` 落在 `Cat 3 run` 区里、`RecoveryPoint3` 落在 `Recovery 1 rollout` 里，
                    //   直升机一落就会把那两片（固定翼的地盘）全锁住。
                    if (o.Vehicle is Helicopter) continue;
                    // ★ **用户 2026-10-16："把降落时的红区锁定改为有飞机在降落航线的 5 点以内、降落前才锁红区"**：
                    //   排队盘旋（Holding，还没进降落航线）**不算**"正在降落"；进了航线也要**剩 ≤5 个点**才武装，
                    //   免得跑道被锁太久。判据用剩余航点数（主航线 → 最后进近一路递减）。
                    int waypointsLeft = -1;
                    try { waypointsLeft = o.Vehicle.GetNumberOfWaypoints(); } catch { waypointsLeft = -1; }
                    if (waypointsLeft < 0 || waypointsLeft > LandingZoneArmWaypoints) continue;

                    // 净空**哪一片**：
                    //   · 已经锁定降落点 ⇒ 精确到那一片；
                    //   · 还没锁定（剩 5~2 个点这一段，`StartGlide` 还没跑）⇒ 用 mod 自己的选点逻辑
                    //     **预测**它会落哪一片，只锁那一片 —— ⚠ 以前这里图省事"把本舰所有 Runway 区都锁上"，
                    //     结果多锁了一片（用户 2026-10-16："选择的甲板区额外选了一个"）。
                    RecoveryPoint rp = null;
                    if (!string.IsNullOrEmpty(o.ApproachPointSection))
                        rp = DeckOpsMove.ResolvePoint(deck, o.ApproachPointSection) as RecoveryPoint;
                    if (rp == null)
                        rp = DeckOpsApproach.PredictRecoveryPoint(deck, o.Vehicle);
                    if (rp == null) continue;      // 预测不出来 → 这次不锁（宁可少锁一片，也别多锁）

                    for (int z = 0; z < prof.DeckZones.Count; z++)
                    {
                        var zone = prof.DeckZones[z];
                        if (zone == null) continue;
                        if (!IsLandingZone(zone)) continue;     // ★ 只认 Runway（Deck/NoPark/Parking 不算降落区）
                        if (rp != null && !zone.ContainsOrNearXZ(rp._position, ClearRadius)) continue;
                        if (!into.Contains(zone)) into.Add(zone);
                    }
                }
            }
            catch { /* 忽略：判不了就当没净空区，别把正常调度卡死 */ }
        }

        /// <summary>
        /// 这条滑行路线会不会**开进**要净空的降落区？会就返回那个区（否则 null）。
        /// 例外：**飞机本身或路线起点已经在区里** ⇒ 放行（刚落地的飞机要开出去）。
        /// </summary>
        public static DeckZone RouteEnters(FlightDeck deck, DeckOpsAircraft mover, List<Vector3> route,
                                           bool allowStartInZone = true, bool log = true)
        {
            // ★ **红区路线拦截暂时关闭**（用户 2026-10-17："将红区路经禁用……现在已经有复飞判定了，
            //   暂时不需要"）：cfg `BlockRoutesInLandingZone` 默认 0 ⇒ 这里一律放行。
            //   复飞判定（`ZoneOccupant` / 降落前的跑道占用检查）**不受影响**，照旧生效。
            try
            {
                var cfg = FlightDeckOpsConfig.Loaded;
                if (cfg == null || !cfg.BlockRoutesInLandingZone) return null;
            }
            catch { return null; }

            try
            {
                if (deck == null || route == null || route.Count == 0) return null;
                Collect(deck, Scratch);
                if (Scratch.Count == 0) return null;

                Vector3 cur = Vector3.zero;
                bool haveCur = false;
                try
                {
                    if (mover != null && mover.Vehicle != null)
                    { cur = mover.Vehicle.transform.localPosition; haveCur = true; }
                }
                catch { /* 忽略 */ }

                for (int z = 0; z < Scratch.Count; z++)
                {
                    var zone = Scratch[z];
                    if (zone == null) continue;
                    // ① 我人就在区里（刚落地/正停在里面）→ 这一趟是"要把跑道让出来"，放行；
                    //    ⚠ 但**不能就此 continue**：下面 ③ 还要**跳过"从区内出发"的那几段**，
                    //    否则"我 → 下一航点"这一小段（起点在区内）会被当成"穿过净空区"**永远拦停**
                    //    —— 那正是"落地后自动派了存放位却一动不动、后面飞机一遍遍复飞"的根因。
                    bool inZoneNow = haveCur && zone.ContainsOrNearXZ(cur, ClearRadius);
                    // ★ **"起点在区内"的判据要放宽到路线第一点**（用户 2026-10-17："被卡住降落点"）：
                    //   落地后自动派位的路线是"从当前位置 → 存放位"；飞机停在降落点边缘时，
                    //   `ContainsOrNearXZ(cur)` 可能判成**区外**，而第一个航点（降落点本身/推出点）在区内
                    //   ⇒ 下面 lead 从 0 开始，"当前位置 → 第一个航点"这一小段被当成**开进**净空区，
                    //   飞机永远不敢动；而它不动又占着跑道，下一架只能复飞 —— 死锁。
                    //   路线第一点本来就是"我出发的地方"，算作区内即可。
                    bool startsInside = inZoneNow
                        || (route.Count > 0 && zone.ContainsOrNearXZ(route[0], ClearRadius));
                    if (startsInside && log)
                        FlightDeckOpsDebug.Diag("FlightDeckOps: [降落区净空] 起飞点(" + zone.DisplayName
                            + ")：本机就在区内 → 放行（要把跑道让出来）");

                    // ② **目的地就在区里 → 直接拒**（用户 2026-10-11："我希望能直接拒绝进入甲板区的指令"）：
                    //    别管我从哪出发，往降落区里开/停在里面，一律不收。
                    if (route.Count >= 1 && zone.ContainsOrNearXZ(route[route.Count - 1], ClearRadius))
                    {
                        if (log) FlightDeckOpsDebug.Diag("FlightDeckOps: [降落区净空] 挡下：目的地就在 "
                            + zone.DisplayName + " 里");
                        return zone;
                    }
                    // ③ 逐段查：**先跳过开头那一段连续在区内的点**（含"开出去那一段"，它必然与区相交）。
                    //    之后的路段照查：出去再拐回来、或者绕进区里，一样被拒。
                    //    · 下指令时（`allowStartInZone=true`）：路线从"我当前点位"起步，可能本就在区里 ✔；
                    //    · 行进中（`false`）：路线第一点＝**我现在的位置** ⇒ 只要人在区里，同理要跳过 ✔
                    //      （旧代码这里**不跳**，于是人在区里的飞机永远被自己的第一段拦住 —— 见上）。
                    //    整条路线都落在区内（`lead == route.Count`）→ 不跳，交给目的地/分段照旧判。
                    int segFrom = 0;
                    if (startsInside)
                    {
                        int lead = 0;
                        while (lead < route.Count && zone.ContainsOrNearXZ(route[lead], ClearRadius)) lead++;
                        if (lead >= route.Count)
                        {
                            // ★ **整条剩余路线都在区内**：这架本来就在区里（刚落舰/还没开出去）。
                            //   挡着它只会死锁（它出不去 ⇒ 跑道清不出来 ⇒ 下一架一直复飞）。
                            if (log) FlightDeckOpsDebug.Diag("FlightDeckOps: [降落区净空] 起飞点("
                                + zone.DisplayName + ")：整条路线仍在区内 → 放行（本机已在区内，先让跑道）");
                            continue;                                        // 换下一个净空区
                        }
                        if (lead > 0) segFrom = lead;      // lead = 第一个在区外的点（跳过"开出去"那几段）
                    }
                    for (int i = segFrom; i + 1 < route.Count; i++)
                        if (zone.IntersectsSegmentXZ(route[i], route[i + 1], ClearRadius))
                        {
                            if (log) FlightDeckOpsDebug.Diag("FlightDeckOps: [降落区净空] 挡下：路线第 " + (i + 1)
                                + " 段穿过 " + zone.DisplayName);
                            return zone;
                        }
                }
                // 走完全部净空区都没穿过 → 明确记一行（方便判断"到底是没判、还是没穿过"）
                if (log) FlightDeckOpsDebug.Diag("FlightDeckOps: [降落区净空] 有 " + Scratch.Count
                    + " 个区要净空，但这条路线（" + route.Count + " 段）不穿过 → 放行");
            }
            catch { /* 忽略 */ }
            return null;
        }

        /// <summary>
        /// 这个点位落在哪个甲板区里（没有就 null）。**自检/诊断用**：扫一遍这台舰的全部甲板区。
        /// </summary>
        public static DeckZone ZoneOf(FlightDeck deck, Vector3 localPos)
        {
            try
            {
                var prof = DeckOpsRegistry.GetOrCreate(deck);
                if (prof == null || prof.DeckZones.Count == 0) return null;
                for (int i = 0; i < prof.DeckZones.Count; i++)
                {
                    var z = prof.DeckZones[i];
                    if (z == null || !IsLandingZone(z)) continue;   // ★ 同 Collect：只认 Runway
                    if (z.ContainsOrNearXZ(localPos, ClearRadius)) return z;
                }
            }
            catch { /* 忽略 */ }
            return null;
        }

        /// <summary>
        /// **复飞判据（坐标点版）**：这个甲板区里**停着/占着别的飞机**吗 ——
        /// 用户 2026-10-12："在降落时检测甲板区内是否有飞机（检查飞机的坐标点，不用算轮廓），
        /// 然后用这个来判断复飞"。
        ///
        /// 只拿飞机**一个坐标点**去问 <see cref="DeckZone.ContainsOrNearXZ"/>：
        /// 外形轮廓（翼展 / `FoldFactor`）一律不算，跟净空那套同一判据、同一容差。
        ///
        /// 三层过滤（缺一个就会误判）：
        /// ① **排除自己**：正在降落这架（滑跑时它自己就在区内）；
        /// ② **高度窗口** <see cref="AircraftBand"/>：挡掉**飞越甲板上空**的（XZ 也压在区内）
        ///    与**机库层**的（甲板下十几米）；<paramref name="deckY"/>＝该降落点（甲板面）的本地 y；
        /// ③ 相位 `Hangar`（订单已下、还没升上甲板）直接跳过。
        ///
        /// ⚠ 只看 mod 接管的飞机（<see cref="FlightDeckOpsRuntime.Snapshot"/>）—— 用户 2026-10-12 定的范围。
        /// </summary>
        /// <returns>占着区的那架的名字（没有就 null）。</returns>
        public static string ZoneOccupant(FlightDeck deck, DeckZone zone, float deckY, ObjectBase self)
        {
            try
            {
                if (deck == null || zone == null) return null;

                Transform shipT = null;
                try { if (deck._baseObject != null) shipT = deck._baseObject.transform; } catch { /* 忽略 */ }

                var list = FlightDeckOpsRuntime.Snapshot();
                for (int i = 0; i < list.Count; i++)
                {
                    var o = list[i];
                    if (o == null || o.Vehicle == null || o.Vehicle.IsDestroyed) continue;
                    if (ReferenceEquals(o.Vehicle, self)) continue;                     // ① 排除自己
                    if (!ReferenceEquals(o.Deck, deck)) continue;                       // 别的舰的不管
                    if (o.Phase == DeckOpsPhase.Hangar) continue;                       // ③ 还在机库里

                    Vector3 lp;
                    try
                    {
                        // ★ 统一到**舰体本地坐标**（`DeckZone.Points` 就是这个坐标系）：
                        //   甲板上的飞机是舰的子物体、下滑中的也常被 SetParent(舰)，
                        //   用 InverseTransformPoint 才不管它此刻挂在谁下面。
                        lp = shipT != null ? shipT.InverseTransformPoint(o.Vehicle.transform.position)
                                           : o.Vehicle.transform.localPosition;
                    }
                    catch { continue; }

                    if (Mathf.Abs(lp.y - deckY) > AircraftBand) continue;               // ② 高度窗口
                    if (!zone.ContainsOrNearXZ(lp, ClearRadius)) continue;              // 点落在区内？

                    FlightDeckOpsDebug.Diag("FlightDeckOps: [复飞判定] 甲板区内有点：" + o.DisplayName
                        + " local=(" + lp.x.ToString("0.##") + "," + lp.y.ToString("0.##") + ","
                        + lp.z.ToString("0.##") + ") 区=" + zone.DisplayName + "（点判据·不算轮廓）");
                    return o.DisplayName;
                }
            }
            catch { /* 忽略：判不了就当没占，别把降落卡死 */ }
            return null;
        }

        /// <summary>
        /// 启动**自检**：把每个降落点/起飞位拿去问一遍甲板区，把映射打出来
        /// （用户 2026-10-11："甲板区没有判定成功"——有这行就能一眼看出是"点没落在区里"还是别的环节）。
        /// </summary>
        public static void SelfTest(FlightDeck deck)
        {
            try
            {
                var prof = DeckOpsRegistry.GetOrCreate(deck);
                if (prof == null || prof.DeckZones.Count == 0) return;
                var parts = new List<string>();
                if (deck._recoveryPoints != null)
                    for (int i = 0; i < deck._recoveryPoints.Count; i++)
                    {
                        var rp = deck._recoveryPoints[i];
                        if (rp == null) continue;
                        var z = ZoneOf(deck, rp._position);
                        // 直升机专用的点标一下：它们**不参与净空**（上面 `Collect` 里跳过直升机）
                        string tag = "";
                        try
                        {
                            var t = rp._allowedTypes;
                            if (t != null && t.Count > 0 && t.Contains(VehicleType.Helicopter) && !t.Contains(VehicleType.Plane))
                                tag = "（直升机专用·不参与净空）";
                        }
                        catch { /* 忽略 */ }
                        parts.Add(rp._sectionName + " → " + (z != null ? z.DisplayName : "（不在任何甲板区里）") + tag);
                    }
                if (parts.Count > 0)
                    FlightDeckOpsDebug.Info("FlightDeckOps: [甲板区自检] 降落点 → 净空区：" + string.Join("；", parts.ToArray()));
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 甲板区自检异常（忽略）: " + e.Message);
            }
        }

        /// <summary>统一的一句拒因（面板/日志共用），是 ini 文案。</summary>
        public static string Reason(DeckZone zone)
        {
            string name = zone != null ? zone.DisplayName : "";
            return DeckOpsUiText.Fill("MsgLandingClear", "，航线将穿过降落区 ${Zone}，该区有飞机正在降落",
                                                           " — the route crosses landing zone ${Zone} (an aircraft is landing)",
                                      "Zone", name ?? "");
        }
    }
}
