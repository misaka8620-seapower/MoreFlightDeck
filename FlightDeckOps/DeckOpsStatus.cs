using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using SeaPower;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// **底栏那格"状态："**（用户 2026-10-11："飞机单位本身就有一个状态栏在下边栏里，
    /// 能不能让飞机在甲板上时显示为甲板调度？"）。
    ///
    /// 底栏那格绑的是 `ObjectBaseViewModel.ObjectOrders`：`OrderFeedbackText`（临时反馈，5 s 后自清）
    /// 非空就用它，否则用 `ObjectBase.CurrentOrderText`。
    /// 而 `CurrentOrderText` **只有飞机的 AI 状态在"进状态"那一刻写一次**
    /// （`AircraftStates.Default.onEnter` 等都是 `xxx.onEnter` 里赋值）——
    /// 在甲板上时状态机走 `AircraftStates.Default` 的 `!_isInFlight` 分支，写的是 `[Status] Default`，
    /// 而原版 `[Status]` 段**根本没有 `Default=` 这条** ⇒ 那一格在甲板上时是空的。
    ///
    /// 这里每帧把**归 mod 管、又还在甲板上**的那几架改写成"甲板调度"。
    ///
    /// ── 判据（为什么不只用相位、也不只用 `_isInFlight`）──
    /// · `_isInFlight` **不能单独信**：它表示"在飞"，可 mod 接管降落时为了照抄原版
    ///   `HoldingPattern.TryGetRecoveryPoint`，会在下滑途中把它设成 false（`SetLandingLock`），
    ///   着舰停稳后又设回 true（`ClearLandingLock`）—— 停着的飞机未必是 false。
    /// · 相位 `DeckOpsPhase` 才是 mod 自己知道得最准的东西 ⇒ **以相位为主**：
    ///   只要不是"天上了"（`Airborne`）、也不是"返航进场"（`Approaching`），就是甲板作业。
    /// · 唯一要额外防的是**起飞交还原版那一段**（`Launching`）：那时原版 AI 已经/正要
    ///   自己写飞行状态文字，我们若继续压就会把它盖掉、而且原版不会重写 ⇒ 底栏一直挂着"甲板调度"。
    ///   所以 `Launching` 且**已经离地**（`_isInFlight == true`）就收手。
    ///   时序上这是安全的：原版 AI 能写飞行文字，前提就是 `_isInFlight` 已经为真
    ///   ⇒ 我们那帧读到的必然也是真 ⇒ 不会再写。
    /// </summary>
    internal static class DeckOpsStatus
    {
        // ------------------------------------------------------------------
        //  「复飞」提示（用户 2026-10-12）：复飞后在底栏"状态："显示"复飞"，**按游戏时间**持续 20 秒。
        //
        //  为什么不用原版 `ObjectBase.ShowOrderFeedback`：它内部是 `Observable.Timer`（UniRx 的调度器，
        //  **不走 `Time.timeScale`**）⇒ 那是真实时间 20 秒。100 倍速下复飞实际只飞一两秒真机时间，
        //  字却还挂 18 秒；1 倍速下反倒可能飞机还在复飞圈上、字先没了。所以这里自己按
        //  **`GameTime.missionElapsedTime`**（= 倍速放大后的游戏时间，暂停时不走）计时。
        //
        //  写的仍然是原版那条**临时反馈**通道 `OrderFeedbackText` —— 底栏那格
        //  （`ObjectBaseViewModel.ObjectOrders`，`ObjectBaseViewModel.cs:151`）里它非空就压过
        //  `CurrentOrderText`；到点我们自己写回 `""`，那一格就自动回落到原版文字（复飞期间飞机是
        //  `Approaching` 相位，`DeckOpsStatus.Tick` 本来就跳过它，两边不打架）。
        // ------------------------------------------------------------------

        private const double GoAroundSeconds = 20.0;

        /// <summary>飞机 → 提示到期时刻（`GameTime.missionElapsedTime`）。</summary>
        private static readonly Dictionary<ObjectBase, double> GoAroundUntil =
            new Dictionary<ObjectBase, double>();

        /// <summary>**复飞时调**：底栏显示"复飞"，按游戏时间持续 20 秒（期间再调一次＝重新计时）。</summary>
        public static void ShowGoAround(ObjectBase veh)
        {
            if (veh == null) return;
            try
            {
                GoAroundUntil[veh] = GameTime.missionElapsedTime + GoAroundSeconds;
                veh.OrderFeedbackText.Value = GoAroundText();
            }
            catch { /* 忽略：文字显示失败不影响复飞本身 */ }
        }

        private static string GoAroundText()
        {
            return DeckOpsUiText.T("GoAround", "复飞", "Go around");
        }

        /// <summary>
        /// 这架现在是否处在"复飞"提示窗口里（用户 2026-10-13："将复飞状态也写进甲板进程表"）——
        /// 甲板进程表那一行拿它把"正在做的事"显示成"复飞"。
        /// </summary>
        public static bool IsGoAround(ObjectBase veh)
        {
            try
            {
                if (veh == null) return false;
                double until;
                if (!GoAroundUntil.TryGetValue(veh, out until)) return false;
                return GameTime.missionElapsedTime < until;
            }
            catch { return false; }
        }

        /// <summary>推进所有"复飞"提示：窗口内每帧压一次，到期（或飞机没了）清掉并移除条目。</summary>
        private static void TickGoAround()
        {
            if (GoAroundUntil.Count == 0) return;
            string txt = GoAroundText();
            double now = GameTime.missionElapsedTime;
            List<ObjectBase> done = null;
            foreach (var kv in GoAroundUntil)
            {
                var veh = kv.Key;
                bool gone = veh == null || veh.IsDestroyed;
                if (!gone && now < kv.Value)
                {
                    // 跟"甲板调度"同一套做法：每帧压一次 —— 这 20 秒里谁写了别的字都会被盖回来
                    try { if (veh.OrderFeedbackText.Value != txt) veh.OrderFeedbackText.Value = txt; }
                    catch { /* 忽略 */ }
                    continue;
                }
                if (done == null) done = new List<ObjectBase>();
                done.Add(veh);
                // 清的时候只在"当前还是我们写的那句"才动 —— 免得把别人刚写的反馈抹掉
                if (!gone)
                {
                    try
                    {
                        if (string.Equals(veh.OrderFeedbackText.Value, txt, StringComparison.Ordinal))
                            veh.OrderFeedbackText.Value = "";
                    }
                    catch { /* 忽略 */ }
                }
            }
            if (done != null)
                for (int i = 0; i < done.Count; i++) GoAroundUntil.Remove(done[i]);
        }

        /// <summary>
        /// **「返航飞机无可用降落点」告警**（用户 2026-10-15）：排队区里有飞机、但一个降落点都抢不到时，
        /// 在**命令提示栏**（底栏那格 `OrderFeedbackText`，选中该舰时显示）写这句话，
        /// 同时甲板图把**降落甲板区画成闪烁的红**（见 `DeckOpsVanillaPanel.DrawClearZones`）——
        /// **纯提示，不参与路径阻挡**（那边的净空判定一行没动）。
        ///
        /// 计时同"复飞"：按游戏时间；排队区的飞机每 5 s 会重试一次抢位，每次都刷新窗口，
        /// 所以只要还抢不到，这句话就一直亮着；抢到或不再排队，窗口自然过期消失。
        /// </summary>
        private const double NoRecoverySeconds = 8.0;

        private static readonly Dictionary<FlightDeck, double> NoRecoveryUntil =
            new Dictionary<FlightDeck, double>();

        /// <summary>**抢不到降落点时调**（`DeckOpsApproach.StartGlide` 返回 false 那条路）。</summary>
        public static void ShowNoRecoveryPoint(FlightDeck deck)
        {
            if (deck == null) return;
            try
            {
                NoRecoveryUntil[deck] = GameTime.missionElapsedTime + NoRecoverySeconds;
                var ship = deck._baseObject;
                if (ship != null)
                {
                    string txt = NoRecoveryText();
                    if (ship.OrderFeedbackText.Value != txt) ship.OrderFeedbackText.Value = txt;
                }
            }
            catch { /* 忽略：文字显示失败不影响降落流程 */ }
        }

        /// <summary>这条告警现在有效吗（甲板图拿它决定要不要闪烁红区）。</summary>
        public static bool IsNoRecoveryPoint(FlightDeck deck)
        {
            try
            {
                if (deck == null) return false;
                double until;
                if (!NoRecoveryUntil.TryGetValue(deck, out until)) return false;
                return GameTime.missionElapsedTime < until;
            }
            catch { return false; }
        }

        private static string NoRecoveryText()
        {
            return DeckOpsUiText.T("NoRecoveryPoint", "返航飞机无可用降落点",
                                   "No recovery point available for returning aircraft");
        }

        // ------------------------------------------------------------------
        //  「因为降落区被占用而复飞」→ 对应甲板区闪红 10 秒（用户 2026-10-17）
        // ------------------------------------------------------------------

        /// <summary>闪烁时长（**游戏时间**秒）。</summary>
        private const double ZoneFlashSeconds = 10.0;

        /// <summary>甲板 → （甲板区 → 闪烁截止时刻）。用弱表，甲板销毁自动回收。</summary>
        private static readonly ConditionalWeakTable<FlightDeck, Dictionary<DeckZone, double>> ZoneFlash =
            new ConditionalWeakTable<FlightDeck, Dictionary<DeckZone, double>>();

        /// <summary>
        /// **"降落点已关闭、仍有飞机试图降落 → 复飞"时调**（`DeckOpsApproach.TickFinal`）。
        /// 让甲板图把**对应那个红区**闪烁 10 秒（纯提示，不参与任何阻挡/判定）。
        /// 正常的"跑道被占 → 复飞"不闪；平时降落的红区是静态标记。
        /// </summary>
        public static void ShowLandingZoneOccupied(FlightDeck deck, DeckZone zone)
        {
            if (deck == null || zone == null) return;
            try
            {
                var d = ZoneFlash.GetOrCreateValue(deck);
                d[zone] = GameTime.missionElapsedTime + ZoneFlashSeconds;
                FlightDeckOpsDebug.Info("FlightDeckOps: [复飞] " + zone.DisplayName
                    + " 降落点已关闭但仍有飞机尝试降落 → 甲板图红区闪烁 " + ZoneFlashSeconds.ToString("0") + " 秒");
            }
            catch { /* 忽略：提示失败不影响复飞 */ }
        }

        /// <summary>收集这台舰上**正在闪烁**的甲板区（甲板图绘制用；顺手清理过期项）。</summary>
        public static void CollectFlashingZones(FlightDeck deck, List<DeckZone> into)
        {
            if (deck == null || into == null) return;
            try
            {
                Dictionary<DeckZone, double> d;
                if (!ZoneFlash.TryGetValue(deck, out d) || d == null || d.Count == 0) return;
                double now = GameTime.missionElapsedTime;
                List<DeckZone> expired = null;
                foreach (var kv in d)
                {
                    if (kv.Key == null || now >= kv.Value)
                    {
                        if (expired == null) expired = new List<DeckZone>();
                        expired.Add(kv.Key);
                        continue;
                    }
                    into.Add(kv.Key);
                }
                if (expired != null)
                    for (int i = 0; i < expired.Count; i++) d.Remove(expired[i]);
            }
            catch { /* 忽略 */ }
        }

        /// <summary>
        /// **排队区有飞机、且"对应类型"的降落点全部被关** → 持续闪烁那些被关点的甲板区
        /// （用户 2026-10-17："不是各闪 10 秒；只要有飞机排队 + 对应类型的降落点都关闭，
        /// 就一直闪到打开或者没飞机排队为止"）。
        ///
        /// 与 <see cref="ShowLandingZoneOccupied"/> 的 10 秒窗口不同：这一条**按帧现算**，
        /// 不靠时间窗 —— 条件一直在就一直在闪，条件消失（打开降落点 / 排队清空）下一帧就停。
        /// </summary>
        public static void CollectQueueFlashes(FlightDeck deck, List<DeckZone> into)
        {
            if (deck == null || into == null || deck._recoveryPoints == null) return;
            try
            {
                bool fixedWing = false, vtol = false, helo = false;
                var list = FlightDeckOpsRuntime.Snapshot();
                for (int i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    if (e == null || e.Vehicle == null || !ReferenceEquals(e.Deck, deck)) continue;
                    if (e.Phase != DeckOpsPhase.Approaching) continue;
                    if (e.ApproachStage != DeckOpsApproachStage.Holding) continue;   // 只看排队区
                    if (e.Vehicle is Helicopter) { helo = true; continue; }
                    var ac = e.Vehicle as Aircraft;
                    if (ac != null && ac.Ap != null && ac.Ap._isVTOL) vtol = true;
                    else fixedWing = true;
                }
                if (fixedWing) CollectClosedZonesForType(deck, VehicleType.Plane, into);
                if (vtol) CollectClosedZonesForType(deck, VehicleType.VTOL, into);
                if (helo) CollectClosedZonesForType(deck, VehicleType.Helicopter, into);
            }
            catch { /* 忽略：提示失败不影响降落 */ }
        }

        /// <summary>某个机型能用的降落点**全部被关**时，把它们所在的甲板区加进闪烁表。</summary>
        private static void CollectClosedZonesForType(FlightDeck deck, VehicleType vt, List<DeckZone> into)
        {
            bool anyOfType = false, anyOpen = false;
            List<RecoveryPoint> closed = null;
            for (int i = 0; i < deck._recoveryPoints.Count; i++)
            {
                var rp = deck._recoveryPoints[i];
                if (rp == null || !rp.IsAllowed(vt)) continue;
                anyOfType = true;
                if (DeckOpsPointToggle.IsEnabled(deck, rp._sectionName)) { anyOpen = true; break; }
                if (closed == null) closed = new List<RecoveryPoint>();
                closed.Add(rp);
            }
            if (!anyOfType || anyOpen || closed == null) return;
            for (int i = 0; i < closed.Count; i++)
            {
                var z = DeckOpsClearZone.ZoneOf(deck, closed[i]._position);
                if (z != null && !into.Contains(z)) into.Add(z);
            }
        }

        /// <summary>推进"无可用降落点"告警：窗口内每帧压一次，到期清掉（只在还是我们写的那句时清）。</summary>
        private static void TickNoRecovery()
        {
            if (NoRecoveryUntil.Count == 0) return;
            string txt = NoRecoveryText();
            double now = GameTime.missionElapsedTime;
            List<FlightDeck> done = null;
            foreach (var kv in NoRecoveryUntil)
            {
                var deck = kv.Key;
                var ship = deck != null ? deck._baseObject : null;
                bool gone = ship == null;
                if (!gone && now < kv.Value)
                {
                    try { if (ship.OrderFeedbackText.Value != txt) ship.OrderFeedbackText.Value = txt; }
                    catch { /* 忽略 */ }
                    continue;
                }
                if (done == null) done = new List<FlightDeck>();
                done.Add(deck);
                if (!gone)
                {
                    try
                    {
                        if (string.Equals(ship.OrderFeedbackText.Value, txt, StringComparison.Ordinal))
                            ship.OrderFeedbackText.Value = "";
                    }
                    catch { /* 忽略 */ }
                }
            }
            if (done != null)
                for (int i = 0; i < done.Count; i++) NoRecoveryUntil.Remove(done[i]);
        }

        public static void Tick()
        {
            try { TickGoAround(); } catch { /* 忽略 */ }
            try { TickNoRecovery(); } catch { /* 忽略 */ }

            try
            {
                var list = FlightDeckOpsRuntime.Snapshot();
                for (int i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    if (e == null) continue;
                    var veh = e.Vehicle;
                    if (veh == null || veh.IsDestroyed) continue;

                    // 在天上（已升空 / 返航进场）：文字归原版那套（"返回基地"之类）
                    if (e.Phase == DeckOpsPhase.Airborne || e.Phase == DeckOpsPhase.Approaching) continue;

                    // 起飞交还原版、且已经离地：让原版 AI 自己的文字赢
                    // ★ **起飞阶段由 mod 写"起飞"**（用户 2026-10-15："起飞后一小段时间底栏还是
                    //   显示甲板调度，能不能换成起飞" → 随后确认："**原版没有起飞**，需要你改"）。
                    //   原版起飞链（`TaxiToLaunchPoint/OffsetAtLaunchPoint/PreFlightAnim/PlaneTakeOff`）
                    //   **从头到尾不写** `OrderFeedbackText`，所以那格要么挂着 mod 的"甲板调度"、
                    //   要么空着 —— 只能我们自己写。
                    //   口径：还在 `Launching`（已交还原版、还没脱离甲板管理）就写"起飞"；
                    //   到 `Airborne`/`Approaching` 由上面的分支放行给原版。
                    if (e.Phase == DeckOpsPhase.Launching)
                    {
                        // ⚠ **写的必须是同一个格子**（用户 2026-10-15："应该和之前交还原版的甲板调度
                        //   一样的时间"）："甲板调度"压在 `CurrentOrderText` 上，而 `OrderFeedbackText`
                        //   是**底栏那条临时反馈**（"复飞"那套用的）—— 写错字段的话，
                        //   底栏那格会一直挂着 `CurrentOrderText` 里的"甲板调度"，"起飞"压根看不见。
                        var to = veh.CurrentOrderText;
                        if (to != null)
                        {
                            string txt = TakingOffText();
                            if (!string.Equals(to.Value, txt, StringComparison.Ordinal)) to.Value = txt;
                        }
                        continue;
                    }

                    var t = veh.CurrentOrderText;
                    if (t == null) continue;
                    string want = Text();
                    if (!string.Equals(t.Value, want, StringComparison.Ordinal)) t.Value = want;
                }
            }
            catch { /* 忽略 */ }
        }

        private static bool IsFlying(ObjectBase veh)
        {
            try
            {
                var a = veh as Aircraft;
                if (a != null) return a._isInFlight;
                var h = veh as Helicopter;
                if (h != null) return h._isInFlight;
            }
            catch { /* 忽略 */ }
            return true;    // 认不出来就当"在飞"，别乱写
        }

        private static string Text()
        {
            return DeckOpsUiText.T("DeckDispatch", "甲板调度", "Deck Ops");
        }

        /// <summary>起飞阶段底栏那格的字（原版起飞链不写这格，只能我们自己写 —— 用户 2026-10-15）。</summary>
        private static string TakingOffText()
        {
            return DeckOpsUiText.T("TakingOff", "起飞", "Taking off");
        }
    }
}
