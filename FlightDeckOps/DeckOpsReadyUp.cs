using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// **任务预设的"提前整备"飞机 → 开局直接摆到甲板停放位**（用户 2026-10-14）。
    ///
    /// 原版链路（反编译实证）：
    ///   任务 ini 的航母段写
    ///     `FlightDeck_ReadyUpTasks=N`
    ///     `FlightDeck_ReadyUpTask{i}=机型ini,中队,挂载名,数量,readyUp时间`
    ///   → `SceneCreator.SetAdditionalParameters`（`SceneCreator.cs:4780`）逐条调
    ///     `FlightDeck.LoadPreparationTask`（`FlightDeck.cs:3103`）
    ///   → **玩家舰**走 `createLaunchTask(..., allowLaunch:false, readyUpTime)`：
    ///     飞机**只在机库里排队整备**，等玩家点"出动"才生成实体；
    ///     （**AI 舰**只写 `_aiPreparationData`，用来缩短后续整备时间，不生成任务。）
    ///
    /// 本 mod 的口径（用户 2026-10-14）：
    ///   · 任务带了提前整备飞机 ⇒ **关掉舰 ini 指定的起飞位/降落位**
    ///     （词条 `DeckOpsReadyUpClosePoints`，不写默认 `LaunchPoint1,RecoveryPoint1`）；
    ///   · 这些飞机**开局就摆在甲板停放位上**（实体、带任务指定的挂载），
    ///     按**可用停放位从小到大**的顺序挑位（`TaxiPoint1 &lt; TaxiPoint2 &lt; …`），
    ///     每个位子都过一遍"现在可用吗"（被占了 / 被别的点挡住 / 与开着的起降位互斥的都不算）；
    ///   · 甲板停放位放满 ⇒ 剩下的走**机库占位**（照原版建 `PendingLaunchTask`，占 `DeckParkSlots`）；
    ///   · 机库存放位也不够 ⇒ **退回机库库存**（不建任务、不扣数量，留在 `Numbers` 里等以后出库）。
    ///
    /// 只管**玩家舰**：AI 舰的 `_aiPreparationData` 是原版另一套语义（只改整备时长），照旧不动。
    /// </summary>
    internal static class DeckOpsReadyUp
    {
        /// <summary>一条提前整备单（`FlightDeck_ReadyUpTaskN` 的一段）。</summary>
        public sealed class Entry
        {
            public string VehicleIni = "";
            public string Squadron = "";
            public string Loadout = "";
            public int Count;
            public float ReadyUpTime;
        }

        /// <summary>一台舰的提前整备计划（任务加载时攒，甲板就绪后一次性执行）。</summary>
        private sealed class Plan
        {
            public readonly List<Entry> Entries = new List<Entry>();
            public bool Done;
            public float FirstSeen;      // `Time.unscaledTime`，超时兜底用
            public string Section = "";  // 首次看到的单位 section（日志用）
        }

        private static readonly ConditionalWeakTable<FlightDeck, Plan> Plans =
            new ConditionalWeakTable<FlightDeck, Plan>();

        /// <summary>等着执行的舰（弱表不能枚举，另留强引用表）。</summary>
        private static readonly List<FlightDeck> Waiting = new List<FlightDeck>();

        /// <summary>刚摆上去的飞机：**连续几帧把它按住**，免得模型异步加载完把 transform 冲掉。</summary>
        private sealed class Pin
        {
            public ObjectBase Vehicle;
            public Vector3 Position;
            public float Heading;
            public float Until;          // `Time.unscaledTime`
        }

        private static readonly List<Pin> Pins = new List<Pin>();

        /// <summary>就绪等待上限（游戏外秒）：甲板迟迟没建起来（不是 mod 舰 / 加载失败）就放弃。</summary>
        private const float ReadyTimeout = 60f;

        // ------------------------------------------------------------------
        //  ① 任务加载时：把"提前整备单"揽下来
        // ------------------------------------------------------------------

        /// <summary>
        /// 由 `FlightDeck.LoadPreparationTask` 的 Prefix 调用。
        /// 返回 **true = 本 mod 接管这一条**（原版不要再建机库整备任务）。
        /// </summary>
        public static bool Capture(FlightDeck deck, IniHandler ini, string section, string key)
        {
            try
            {
                if (deck == null || deck._baseObject == null) return false;
                if (!deck._baseObject.IsPlayerObject) return false;         // AI 舰照原版（_aiPreparationData）
                // 存档恢复（`SaveLoadManager.cs:485` 也调这个函数）：飞机早就在了，照原版恢复任务即可，
                // 别再摆一遍（否则一读档就凭空多出一批飞机）。
                if (SaveLoadManager.IsASaveFile) return false;
                if (!DeckOpsRegistry.IsEnabled(deck)) return false;         // 没启用 mod 的舰照原版
                if (ini == null || string.IsNullOrEmpty(section) || string.IsNullOrEmpty(key)) return false;

                string raw = ini.readValue(section, key, "");
                if (string.IsNullOrEmpty(raw)) return false;
                var parts = raw.Split(',');
                if (parts.Length < 4) return false;

                string vehicleIni = parts[0].Trim();
                string squadronRef = parts[1].Trim();
                string loadoutName = parts[2].Trim();
                int count;
                if (!int.TryParse(parts[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out count)
                    || count < 1) return false;
                float readyUp = 0f;
                if (parts.Length > 4)
                    float.TryParse(parts[4].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out readyUp);

                var vt = FindVehicle(deck, vehicleIni);
                if (vt == null) return false;        // 机型对不上：交还原版（它会打警告并跳过）
                if (FindLoadout(vt, loadoutName) == null) return false;

                var plan = PlanOf(deck);
                if (plan.Done) return true;          // 已经摆完了（重复调用）→ 仍然接管
                plan.Entries.Add(new Entry
                {
                    VehicleIni = vehicleIni,
                    Squadron = squadronRef,
                    Loadout = loadoutName,
                    Count = count,
                    ReadyUpTime = readyUp,
                });
                if (string.IsNullOrEmpty(plan.Section)) plan.Section = section;
                FlightDeckOpsDebug.Info("FlightDeckOps: [提前整备] 记下 " + vehicleIni + " ×" + count
                    + "，挂载=" + loadoutName + "，中队=" + squadronRef
                    + "（原版 readyUp=" + readyUp.ToString("0") + "s）—— 等甲板就绪后直接摆上甲板");
                return true;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: ReadyUp.Capture 异常（交还原版）: " + e.Message);
                return false;
            }
        }

        /// <summary>
        /// 这台舰有没有"提前整备单"（任务里写了 `FlightDeck_ReadyUpTaskN` 且被本 mod 接下了）。
        /// 给"初始停放"用：**有提前整备就不摆初始停放**（用户 2026-10-15）。
        /// </summary>
        public static bool HasEntries(FlightDeck deck)
        {
            try
            {
                Plan p;
                return deck != null && Plans.TryGetValue(deck, out p) && p != null && p.Entries.Count > 0;
            }
            catch { return false; }
        }

        /// <summary>
        /// **甲板存放位满了以后的兜底**：把这架直接摆在**升降机的空存放位**上
        /// （用户 2026-10-15："开局生成情况下，当可用存放位满，但仍有提前整备的飞机时，
        /// 允许停在升降机存放位上"）。
        ///
        /// 摆出来的状态与"出库后停在梯上待命"**完全一致**（`OnElevator` 相位、飞机挂到平台随平台升降、
        /// 位次登记在 `ElevatorSlot/SlotPos`）——所以之后照样能被派去加油/整备/起飞。
        /// 没有能接这机型、且还有空位的升降机时返回 false（调用方接着走"机库占位/回库存"）。
        /// </summary>
        public static bool ParkOnElevator(FlightDeck deck, VehicleTypeOnBoard vt, Loadout loadout, Squadron squadron)
        {
            try
            {
                if (deck == null || vt == null || loadout == null) return false;

                // ① 先生成实体：挑梯要用**飞机自己的**参数（`_isLarge`/`_isVeryLarge`/roles）判支持与否，
                //    这些在机型对象上不全，实例上才准。
                UnitFormation f = null;
                int b = 0;
                var ob = SpawnAircraft(deck, vt, loadout, squadron, 0, ref f, ref b, 0);   // 0 = 不编队
                if (ob == null) return false;

                // ② 挑一台"接得下 + 还有空存放位"的梯
                var el = PickElevatorWithFreeSlot(deck, ob);
                if (el == null)
                {
                    try { UnityEngine.Object.Destroy(ob.gameObject); } catch { /* 忽略 */ }
                    return false;
                }

                // ③ 占一个位次（拿位次下标与落点）
                int si; Vector3 spot;
                if (!DeckOpsElevatorMulti.TryAssign(deck, el, ob, out si, out spot))
                {
                    try { UnityEngine.Object.Destroy(ob.gameObject); } catch { /* 忽略 */ }
                    return false;
                }
                // ★ **必须换算成"甲板层"坐标**（用户 2026-10-15："生成在升降机的提前整备飞机，
                //   位置在升降机没升起来的地方"）：位表里的落点是**机库层**（平台在下位那套），
                //   而甲板上的飞机应该摆在**上位平台**上 —— 照 `OnArrivedAtZone` 的 Elevator 分支：
                //   `DeckSpotOnDeck` 把 y 抬到甲板面高度。
                Vector3 deckSpot = DeckOpsLanding.DeckSpotOnDeck(deck, spot);

                // ④ 登记成"停在升降机上"（照 `DeckOpsElevatorOps.OnArrivedAtSlot` 的下半段）
                var e = FlightDeckOpsRuntime.Track(ob, deck);
                if (e != null)
                {
                    e.VehicleType = vt;
                    e.CurrentSection = el._sectionName;
                    e.CurrentZone = DeckOpsRole.Elevator;
                    e.TargetSection = "";
                    e.TargetZone = DeckOpsRole.None;
                    e.Phase = DeckOpsPhase.OnElevator;
                    e.JustLanded = false;
                    e.LandedHold = false;
                    e.ParkedOnRunway = false;
                    e.LockdownRemaining = 0f;
                    e.InstalledLoadoutName = loadout.Name;
                    e.LoadoutApplied = true;
                    // 创建时已经 `SubAmmo` 扣过这套的点数 ⇒ 记账口径要与之一致，
                    // 否则之后整备（尤其"同挂载补弹"）会再扣一整套（用户 2026-10-18）。
                    e.AmmoPaidLoadout = loadout;
                    e.AmmoReconciled = true;
                    e.ElevatorTargetSection = el._sectionName;
                    e.ElevatorSlot = si;
                    e.ElevatorSlotPos = deckSpot;
                    e.SeatedOnElevator = true;
                    try { e.LoadoutIndex = vt.Loadouts.IndexOf(loadout); } catch { /* 忽略 */ }
                }

                // ⑤ 摆到位次上并挂到平台（朝向/地面仰角由 `SeatOnSlot` 自己收）
                DeckOpsElevatorOps.SeatOnSlot(ob, el, deckSpot, vt);
                DeckOpsElevatorOps.Attach(ob, el);
                try
                {
                    var ac0 = ob as Aircraft;
                    if (ac0 != null) DeckOpsMove.ResyncCommand(ac0.Motioncontroller, ob.transform);
                }
                catch { /* 忽略 */ }

                // ★ **机库记账**（用户 2026-10-17）：已经摆到升降机位上了 ⇒ 立刻扣；
                //   后面的状态机/姿态步骤再出问题也不会漏账。
                SubNumbers(vt, squadron);
                SubAmmo(deck, loadout);

                // ⑥ 状态机 + 停机姿态（与摆在甲板上那套完全一样）
                AttachHoldingStateMachine(e);
                if (e != null) { e.WingsFolded = true; DeckOpsWings.SetWingsFoldedImmediate(ob, true); }
                try { ob.SetCodeAnim("Canopy_Extend", false, true); } catch { /* 忽略 */ }

                FlightDeckOpsDebug.Info("FlightDeckOps: [提前整备] " + vt._fileName + " 甲板位已满 → 摆到升降机 "
                    + el._sectionName + " 第 " + (si + 1) + " 位（挂载 " + loadout.Name + "）");
                return true;
            }
            catch (Exception e2)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: [提前整备] ParkOnElevator 异常: " + e2.Message);
                return false;
            }
        }

        /// <summary>
        /// **停机态关掉"冒烟"类粒子**：按对象名兜一遍（smoke / dust / exhaust / heat / fume）——
        /// 因为尾气之外，模型 prefab 常自带"地面扬尘 / 热浪 / APU 排气"这些**不归 `_exhaustObject` 管**的粒子，
        /// 只关尾气的话它们在停机位上照冒（用户 2026-10-15："还是有黄烟，有没有可能是地面滑行烟"）。
        /// 只停烟类，不动翼尖涡那些气动效果。
        /// </summary>
        /// <summary>一条被我们关掉渲染的"冒烟拖尾" + **关之前它本来是不是开着的**。</summary>
        private sealed class MutedTrail
        {
            public TrailRenderer Tr;
            public bool WasEnabled;
        }

        /// <summary>被我们关掉渲染的"冒烟拖尾"（飞机离开甲板时**按原状态恢复**）。
        /// ⚠ 只记 `TrailRenderer` —— 我们**只动渲染开关**，不隐藏任何对象（隐藏会让原版起飞时炸）。</summary>
        private static readonly ConditionalWeakTable<ObjectBase, List<MutedTrail>> MutedTrails =
            new ConditionalWeakTable<ObjectBase, List<MutedTrail>>();

        /// <summary>
        /// 关掉"冒烟"效果（幂等；`quiet`＝已经在静音表里的就别再打日志）。
        ///
        /// ⚠ **只关渲染开关，绝不动对象**（用户 2026-10-15："起飞飞机直接崩溃"）：
        /// 上一版把 `<机型>_smokeemitter(Clone)` 整个 `SetActive(false)` 了 —— 那个对象里除了拖尾，
        /// 还挂着原版起飞流程要访问的东西（引擎音源/挂点之类），对象一禁用，起飞时就炸。
        /// 现在**最小动作**：只把名字像烟的对象（含子层级）里的 **`TrailRenderer.enabled = false`**
        /// —— 那才是玩家看到的"黄烟"（`eng_1`/`eng_2` 两条发动机排气拖尾），
        /// 对象本身、粒子、父级一律不动。
        /// </summary>
        private static void StopSmokingParticles(ObjectBase ob, bool quiet = false)
        {
            try
            {
                if (ob == null) return;
                var all = ob.GetComponentsInChildren<Transform>(true);
                if (all == null) return;
                List<MutedTrail> muted;
                bool known = MutedTrails.TryGetValue(ob, out muted) && muted != null;

                for (int i = 0; i < all.Length; i++)
                {
                    var t = all[i];
                    if (t == null || t.gameObject == null) continue;
                    string n = t.name ?? "";
                    if (n.IndexOf("smoke", StringComparison.OrdinalIgnoreCase) < 0
                        && n.IndexOf("dust", StringComparison.OrdinalIgnoreCase) < 0
                        && n.IndexOf("exhaust", StringComparison.OrdinalIgnoreCase) < 0
                        && n.IndexOf("fume", StringComparison.OrdinalIgnoreCase) < 0) continue;

                    var trs = t.GetComponentsInChildren<TrailRenderer>(true);
                    if (trs == null || trs.Length == 0) continue;
                    for (int k = 0; k < trs.Length; k++)
                    {
                        var tr = trs[k];
                        if (tr == null) continue;

                        // ★ **每条只记一次，并且记下"关之前开没开"**（用户 2026-10-17：
                        //   "起飞后的黄烟太浓了"）：以前恢复时一律 `enabled = true`，
                        //   把**机枪炮口烟**（`.../usn_m61_burst(Clone)/smoketrail`，原版只在开火时开）
                        //   也永久点亮了 —— 飞机一飞，枪口位置就拖一条常亮的黄烟。
                        if (muted == null) muted = new List<MutedTrail>();
                        bool recorded = false;
                        for (int m = 0; m < muted.Count; m++)
                            if (muted[m] != null && ReferenceEquals(muted[m].Tr, tr)) { recorded = true; break; }
                        if (!recorded)
                        {
                            bool wasEnabled = false;
                            try { wasEnabled = tr.enabled; } catch { /* 忽略 */ }
                            muted.Add(new MutedTrail { Tr = tr, WasEnabled = wasEnabled });
                            if (!quiet)
                                FlightDeckOpsDebug.Info("FlightDeckOps: [提前整备] 关掉冒烟拖尾 "
                                    + n + "/" + tr.name + "（属于 " + ob.getUIDAndName()
                                    + "，原本 " + (wasEnabled ? "开着" : "关着") + "）");
                        }

                        try { tr.Clear(); } catch { /* 忽略 */ }
                        try { if (tr.enabled) tr.enabled = false; } catch { /* 忽略 */ }
                    }
                }
                if (!known && muted != null) MutedTrails.Add(ob, muted);
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: StopSmokingParticles 异常: " + e.Message); }
        }

        /// <summary>每架每粒子名只报一次（"仍在播放的粒子"诊断用）。</summary>
        private static readonly ConditionalWeakTable<ObjectBase, HashSet<string>> ReportedParticles =
            new ConditionalWeakTable<ObjectBase, HashSet<string>>();

        private static float _nextParticleSweep;

        /// <summary>
        /// **周期性巡检**（每 2 s，由 <see cref="Tick"/> 调）——解决"刚跑的那一局还有烟"：
        ///   ① **再按一遍**：只要飞机还在甲板上（停放/加油/整备/待命/滑行），冒烟粒子一冒出来就被按回去
        ///      （生成时按一次不够：原版或别的地方可能过一会儿又把它 `Play` 起来）；
        ///   ② **把真凶报出来**：把"名字不在我们名单里、却正在播放"的粒子每架每名只报一次
        ///      —— 下次日志里就有它的层级路径，能直接定位。
        /// </summary>
        /// <summary>**整舰粒子普查**（诊断用；用户 2026-10-15："在甲板上停着的时候就在冒烟"）。
        /// 只报"正在播放"的，每一条路径只报一次 —— 拿到结果就知道是谁在冒。
        /// 低频（5 s 一次）且**只在这段排查期开着**，找到原因后可以摘掉。</summary>
        private static readonly HashSet<string> ReportedShipParticles = new HashSet<string>();
        private static float _nextShipParticleScan;

        private static void ScanShipParticles()
        {
            try
            {
                if (Time.unscaledTime < _nextShipParticleScan) return;
                _nextShipParticleScan = Time.unscaledTime + 5f;

                // 出现在流程里的飞机 → 收集它们的甲板（去重）
                var list = FlightDeckOpsRuntime.Snapshot();
                var decks = new List<FlightDeck>();
                for (int i = 0; i < list.Count; i++)
                {
                    var d = list[i] != null ? list[i].Deck : null;
                    if (d == null || d._baseObject == null) continue;
                    bool has = false;
                    for (int k = 0; k < decks.Count; k++) if (ReferenceEquals(decks[k], d)) { has = true; break; }
                    if (!has) decks.Add(d);
                }

                for (int i = 0; i < decks.Count; i++)
                {
                    var root = decks[i]._baseObject.transform;
                    string who = decks[i]._baseObject != null ? decks[i]._baseObject.getUIDAndName() : "?";
                    var pss = decks[i]._baseObject.GetComponentsInChildren<ParticleSystem>(true);
                    if (pss != null)
                        for (int k = 0; k < pss.Length; k++)
                        {
                            var ps = pss[k];
                            if (ps == null || !ps.isPlaying || ps.transform == null) continue;
                            string path = ParticlePath(ps.transform, root);
                            if (!ReportedShipParticles.Add(path)) continue;      // 每条路径只报一次
                            FlightDeckOpsDebug.Info("FlightDeckOps: [诊断·舰] " + who
                                + " 甲板范围内正在播放的粒子：" + path);
                        }

                    // ★ 粒子之外最可能的两种"看着像烟"的东西（用户 2026-10-15："停着就在冒"）：
                    //   ① `TrailRenderer`（拖尾）—— 不是粒子系统，上面那轮扫不到；只看 enabled 且确实有顶点的那种。
                    //   ② 名字里带 smoke/dust/fume 的普通 GameObject（静态网格/贴图做的烟）——看不到粒子系统也能冒。
                    var trails = decks[i]._baseObject.GetComponentsInChildren<TrailRenderer>(true);
                    if (trails != null)
                        for (int k = 0; k < trails.Length; k++)
                        {
                            var tr = trails[k];
                            if (tr == null || !tr.enabled || tr.positionCount <= 0 || tr.transform == null) continue;
                            string path = "Trail:" + ParticlePath(tr.transform, root);
                            if (!ReportedShipParticles.Add(path)) continue;
                            FlightDeckOpsDebug.Info("FlightDeckOps: [诊断·舰] " + who + " 拖尾：" + path);
                        }
                    var trans = decks[i]._baseObject.GetComponentsInChildren<Transform>(true);
                    if (trans != null)
                        for (int k = 0; k < trans.Length; k++)
                        {
                            var t = trans[k];
                            if (t == null || t.gameObject == null || !t.gameObject.activeInHierarchy) continue;
                            string n = t.name ?? "";
                            if (n.IndexOf("smoke", StringComparison.OrdinalIgnoreCase) < 0
                                && n.IndexOf("dust", StringComparison.OrdinalIgnoreCase) < 0
                                && n.IndexOf("fume", StringComparison.OrdinalIgnoreCase) < 0) continue;
                            string path = "Obj:" + ParticlePath(t, root);
                            if (!ReportedShipParticles.Add(path)) continue;
                            FlightDeckOpsDebug.Info("FlightDeckOps: [诊断·舰] " + who + " 名字像烟的对象："
                                + path + "（有粒子系统=" + (t.GetComponent<ParticleSystem>() != null) + "）");
                        }
                }
            }
            catch { /* 忽略 */ }
        }

        /// <summary>
        /// **全场景粒子普查**（用户 2026-10-15："能不能直接查全局使用的粒子效果？"）——
        /// 把整个场景里**所有正在播放的 `ParticleSystem`** 都报出来（不只是本舰），带
        /// **从顶层根对象算起的完整路径** + 世界坐标 + 离本舰多远，每条只报一次。
        ///
        /// 为什么要全局：前面按"舰体 → 子层级"扫，只能覆盖挂在船下的东西；
        /// 万一是别的单位/别的父级（或运行时被挂到别处）在冒，就永远扫不到。
        /// 低频（10 s）+ 总量上限（200 条），诊断用完可以摘掉。
        /// </summary>
        private static readonly HashSet<string> ReportedGlobalParticles = new HashSet<string>();
        private static float _nextGlobalScan;
        private const int GlobalScanMax = 200;
        private static int _globalScanCount;

        private static void ScanAllParticles()
        {
            try
            {
                if (Time.unscaledTime < _nextGlobalScan) return;
                _nextGlobalScan = Time.unscaledTime + 10f;
                if (_globalScanCount >= GlobalScanMax) return;

                // 参照点：随便找一艘 mod 舰（记"离本舰多远"，方便一眼认出甲板上的东西）
                Vector3 anchor = Vector3.zero;
                bool hasAnchor = false;
                try
                {
                    var list = FlightDeckOpsRuntime.Snapshot();
                    for (int i = 0; i < list.Count; i++)
                    {
                        var d = list[i] != null ? list[i].Deck : null;
                        if (d != null && d._baseObject != null)
                        { anchor = d._baseObject.transform.position; hasAnchor = true; break; }
                    }
                }
                catch { /* 忽略 */ }

                var all = UnityEngine.Object.FindObjectsOfType<ParticleSystem>();
                if (all == null) return;
                for (int i = 0; i < all.Length && _globalScanCount < GlobalScanMax; i++)
                {
                    var ps = all[i];
                    if (ps == null || !ps.isPlaying || ps.transform == null) continue;
                    string path = RootPath(ps.transform);
                    if (!ReportedGlobalParticles.Add(path)) continue;
                    float dist = hasAnchor ? Vector3.Distance(ps.transform.position, anchor) * 67.2f : -1f;
                    _globalScanCount++;
                    FlightDeckOpsDebug.Info("FlightDeckOps: [诊断·全局] 正在播放：" + path
                        + (hasAnchor ? "（离本舰 " + dist.ToString("0") + " m）" : ""));
                }
            }
            catch { /* 忽略 */ }
        }

        /// <summary>从**最顶层根对象**算起的完整路径（限 20 层）。</summary>
        private static string RootPath(Transform t)
        {
            try
            {
                string path = t.name;
                int guard = 0;
                var p = t.parent;
                while (p != null && guard++ < 20) { path = p.name + "/" + path; p = p.parent; }
                return path;
            }
            catch { return t != null ? t.name : "?"; }
        }

        /// <summary>从舰体根算起的相对路径（限 12 层，够定位到"哪架/哪个系统"）。</summary>
        private static string ParticlePath(Transform t, Transform root)
        {
            string path = t.name;
            try
            {
                int guard = 0;
                var p = t.parent;
                while (p != null && p != root && guard++ < 12)
                {
                    path = p.name + "/" + path;
                    p = p.parent;
                }
            }
            catch { /* 忽略 */ }
            return path;
        }

        /// <summary>每架下次允许"全层级扫描"的时刻（普通巡检**不扫层级**，见下）。</summary>
        private sealed class ScanClock { public float Next; }

        private static readonly ConditionalWeakTable<ObjectBase, ScanClock> NextFullScan =
            new ConditionalWeakTable<ObjectBase, ScanClock>();

        /// <summary>全层级复核的间隔（秒）——只用来"万一后来又冒出别的粒子"。</summary>
        private const float FullScanInterval = 30f;

        /// <summary>
        /// **周期性巡检（每 2 s）**：解决"刚跑的那一局还有烟"。
        ///
        /// ⚠ **性能**（用户 2026-10-15："这样不会卡吗"）：这一趟**绝不做全层级扫描** ——
        ///   `GetComponentsInChildren&lt;ParticleSystem&gt;` 是遍历整棵模型树 + 分配数组，
        ///   几十架飞机每 2 秒来一轮就是几十次全扫，帧时间会抖。
        ///   所以：
        ///     · 已经有静音缓存的飞机 → **只遍历缓存里那几个粒子对象**（`Stop` + `SetActive(false)`，
        ///       常数级、零分配）；这就是绝大多数飞机走的路径；
        ///     · 只有**首次见到**的飞机（还没缓存）才扫一次层级、建立缓存；
        ///     · 另外每架**每 30 秒**允许再全扫一次做复核（万一后来才冒出别的粒子）。
        /// </summary>
        private static void SweepParticles()
        {
            try
            {
                if (Time.unscaledTime < _nextParticleSweep) return;
                _nextParticleSweep = Time.unscaledTime + 2f;
                var list = FlightDeckOpsRuntime.Snapshot();
                for (int i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    var veh = e != null ? e.Vehicle : null;
                    if (veh == null || veh.IsDestroyed) continue;
                    if (!OnDeckPhase(e.Phase)) continue;            // 只管还在甲板上的

                    List<MutedTrail> muted;
                    bool haveCache = MutedTrails.TryGetValue(veh, out muted) && muted != null;
                    if (haveCache)
                    {
                        // ① 缓存快路径：只把记下的那几条拖尾的渲染开关按掉（属性赋值，零分配）
                        for (int k = muted.Count - 1; k >= 0; k--)
                        {
                            var rec = muted[k];
                            if (rec == null || rec.Tr == null) { muted.RemoveAt(k); continue; }
                            try { if (rec.Tr.enabled) rec.Tr.enabled = false; } catch { /* 忽略 */ }
                        }
                        // ② 复核：每 30 s 才允许再全扫一次
                        var t = NextFullScan.GetOrCreateValue(veh);
                        if (Time.unscaledTime >= t.Next)
                        {
                            t.Next = Time.unscaledTime + FullScanInterval;
                            StopSmokingParticles(veh, quiet: true);
                            ReportActiveParticles(veh, e.DisplayName);
                        }
                    }
                    else
                    {
                        // ③ 首次见到：扫一次层级、建立缓存 + 报"漏网"的粒子
                        StopSmokingParticles(veh, quiet: true);
                        ReportActiveParticles(veh, e.DisplayName);
                        NextFullScan.GetOrCreateValue(veh).Next = Time.unscaledTime + FullScanInterval;
                    }
                }
            }
            catch { /* 忽略 */ }
        }

        /// <summary>把这架身上"正在播放、且不在静音表里"的粒子报一次（每架每名只报一次）。</summary>
        private static void ReportActiveParticles(ObjectBase ob, string who)
        {
            try
            {
                var pss = ob.GetComponentsInChildren<ParticleSystem>(true);
                if (pss == null) return;
                var seen = ReportedParticles.GetOrCreateValue(ob);
                for (int i = 0; i < pss.Length; i++)
                {
                    var ps = pss[i];
                    if (ps == null || !ps.isPlaying) continue;
                    string n = ps.gameObject != null ? (ps.gameObject.name ?? "?") : "?";
                    if (n.IndexOf("smoke", StringComparison.OrdinalIgnoreCase) >= 0
                        || n.IndexOf("dust", StringComparison.OrdinalIgnoreCase) >= 0
                        || n.IndexOf("exhaust", StringComparison.OrdinalIgnoreCase) >= 0
                        || n.IndexOf("heat", StringComparison.OrdinalIgnoreCase) >= 0
                        || n.IndexOf("fume", StringComparison.OrdinalIgnoreCase) >= 0) continue;   // 我们按过的那类，忽略
                    if (seen.Contains(n)) continue;
                    seen.Add(n);
                    string path = n;
                    try
                    {
                        var t = ps.transform; int guard = 0;
                        while (t != null && t != ob.transform && guard++ < 8)
                        {
                            path = (t.parent != null ? t.parent.name : "?") + "/" + path;
                            t = t.parent;
                        }
                    }
                    catch { /* 忽略 */ }
                    FlightDeckOpsDebug.Info("FlightDeckOps: [诊断] " + who + " 甲板上仍在播放的粒子：" + path);
                }
            }
            catch { /* 忽略 */ }
        }

        /// <summary>
        /// **飞机离开甲板时把当初按掉的粒子恢复回去**（每帧由 <see cref="Tick"/> 调）。
        ///
        /// 为什么要这一步：按掉用的是 `SetActive(false)`，而原版只会给 `_exhaustObject` 重新 `SetActive(true)`
        /// —— `smoketrail` 这类它压根不管 ⇒ 不恢复的话那架飞机**起飞后滑行烟也永远不亮了**。
        /// 口径：还在甲板上（停放 / 加油 / 整备 / 升降机待命 / 滑行途中）就一直静音；
        /// 到 `Launching`（交还原版起飞）/`Airborne`/`Approaching` 就原样亮回来。
        /// </summary>
        private static void RestoreParticlesWhenLeavingDeck()
        {
            if (MutedTrails == null) return;
            var list = FlightDeckOpsRuntime.Snapshot();
            for (int i = 0; i < list.Count; i++)
            {
                var e = list[i];
                var veh = e != null ? e.Vehicle : null;
                if (veh == null || veh.IsDestroyed) continue;
                List<MutedTrail> muted;
                if (!MutedTrails.TryGetValue(veh, out muted) || muted == null || muted.Count == 0) continue;
                if (OnDeckPhase(e.Phase)) continue;                 // 还在甲板上 → 继续静音
                int on = 0, off = 0;
                for (int k = 0; k < muted.Count; k++)
                {
                    var rec = muted[k];
                    var tr = rec != null ? rec.Tr : null;
                    if (tr == null) continue;

                    // ★ **一律按"关之前它本来是不是开着的"恢复**，发动机尾气也不例外。
                    //
                    // 为什么不能再"尾气一律点亮"（用户 2026-10-18："原版自己生成的 J-15T 完全没有黄烟，
                    // 甲板的 15T 起飞全是黄烟"）：有些机型（J-15T 这类附加机模）的尾气 TrailRenderer
                    // 在**预制体里就是关着的**，原版从来不点它 ⇒ 原版生成的同型机一点烟都没有。
                    // 我们按名字把它当"尾气"强行点亮，就凭空多出一条浓黄烟。
                    // 同理**不要 resetTimer()**：原版起飞的飞机尾迹宽度早就是满的，
                    // 我们重置渐入反而让"起飞头几秒"和原版不一样（用户 2026-10-18："尾迹根本不一样"）。
                    bool target = rec.WasEnabled;
                    try
                    {
                        if (tr.enabled != target) tr.enabled = target;
                        if (target) on++; else off++;
                    }
                    catch { /* 忽略 */ }
                }
                muted.Clear();
                MutedTrails.Remove(veh);
                FlightDeckOpsDebug.Diag("FlightDeckOps: " + e.DisplayName + " 离开甲板 → 恢复冒烟拖尾（恢复原状态：点亮 "
                    + on + " 条，保持熄灭 " + off + " 条）");
            }
        }

        /// <summary>这个相位算不算"还在甲板上"（含滑行/待命；这些时候粒子继续静音）。</summary>
        private static bool OnDeckPhase(DeckOpsPhase p)
        {
            switch (p)
            {
                case DeckOpsPhase.Hangar:
                case DeckOpsPhase.OnElevator:
                case DeckOpsPhase.MovingToZone:
                case DeckOpsPhase.AtFueling:
                case DeckOpsPhase.AtRearming:
                case DeckOpsPhase.AtParking:
                case DeckOpsPhase.MovingToLaunch:
                case DeckOpsPhase.MovingToLaunchHold:
                case DeckOpsPhase.AtLaunchHold:
                case DeckOpsPhase.AtLaunchReady:
                case DeckOpsPhase.PostLanding:
                case DeckOpsPhase.Recalling:
                case DeckOpsPhase.MovingToSlot:
                    return true;
                default:
                    return false;      // Launching / Airborne / Approaching
            }
        }

        /// <summary>
        /// **冒烟诊断（对照用）**：把这架身上"含 smoke/dust/exhaust"字样的粒子的**完整层级路径**、
        /// 是否在播、以及**引擎/尾气对象的状态**打一行出来。
        ///
        /// 回答用户 2026-10-15 的问题："**在地上的时候为什么不播放？**" ——
        /// 生成路径与"从升降机上来的"那批在**同一张甲板**上表现不同，光靠读代码定不了，
        /// 得把两边的现场对着看：`smoketrail` 挂在谁下面（是不是 `_exhaustObject` 的子对象）、
        /// 生成/到位那一刻 `_exhaustObject.activeSelf`、`EngineStarted` 各是什么。
        /// </summary>
        public static void LogSmokeDiagnosis(ObjectBase ob, string tag)
        {
            try
            {
                if (ob == null) return;
                var ac = ob as Aircraft;
                string tail = " 尾气对象=" + (ac != null && ac.Ap != null && ac.Ap._exhaustObject != null
                                              ? (ac.Ap._exhaustObject.activeSelf ? "active" : "inactive") : "无")
                            + " EngineStarted=" + (ac != null ? ac.EngineStarted.ToString() : "-");
                var pss = ob.GetComponentsInChildren<ParticleSystem>(true);
                if (pss == null || pss.Length == 0)
                {
                    FlightDeckOpsDebug.Info("FlightDeckOps: [诊断·烟] " + tag + " " + ob.getUIDAndName()
                        + " 身上一个粒子都没有" + tail);
                    return;
                }
                for (int i = 0; i < pss.Length; i++)
                {
                    var ps = pss[i];
                    if (ps == null || ps.gameObject == null) continue;
                    string n = ps.gameObject.name ?? "";
                    if (n.IndexOf("smoke", StringComparison.OrdinalIgnoreCase) < 0
                        && n.IndexOf("dust", StringComparison.OrdinalIgnoreCase) < 0
                        && n.IndexOf("exhaust", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    string path = n;
                    try
                    {
                        var t = ps.transform; int guard = 0;
                        while (t != null && t != ob.transform && guard++ < 10)
                        {
                            path = (t.parent != null ? t.parent.name : "?") + "/" + path;
                            t = t.parent;
                        }
                    }
                    catch { /* 忽略 */ }
                    FlightDeckOpsDebug.Info("FlightDeckOps: [诊断·烟] " + tag + " " + ob.getUIDAndName()
                        + " 粒子=" + path
                        + " 在播=" + ps.isPlaying
                        + " 自身active=" + ps.gameObject.activeSelf
                        + " 父级active=" + (ps.transform.parent != null ? ps.transform.parent.gameObject.activeInHierarchy.ToString() : "?")
                        + tail);
                }
            }
            catch { /* 忽略 */ }
        }

        /// <summary>
        /// 诊断（用户 2026-10-15 反复报"还是有黄烟"）：把这架身上**所有正在播放的粒子**连层级路径打出来
        /// —— 下次日志里一看就知道冒的是哪个对象（是尾气、扬尘，还是别的）。
        /// </summary>
        private static void LogActiveParticles(ObjectBase ob)
        {
            try
            {
                if (ob == null) return;
                var pss = ob.GetComponentsInChildren<ParticleSystem>(true);
                if (pss == null) return;
                for (int i = 0; i < pss.Length; i++)
                {
                    var ps = pss[i];
                    if (ps == null || !ps.isPlaying) continue;
                    string path = ps.gameObject.name ?? "?";
                    try
                    {
                        var t = ps.transform;
                        int guard = 0;
                        while (t != null && t != ob.transform && guard++ < 8)
                        {
                            path = (t.parent != null ? t.parent.name : "?") + "/" + path;
                            t = t.parent;
                        }
                    }
                    catch { /* 忽略 */ }
                    FlightDeckOpsDebug.Info("FlightDeckOps: [诊断] " + ob.getUIDAndName()
                        + " 仍在播放的粒子：" + path);
                }
            }
            catch { /* 忽略 */ }
        }

        /// <summary>找一台"接得下这架、且还有空存放位"的升降机（没有返回 null）。</summary>
        private static Elevator PickElevatorWithFreeSlot(FlightDeck deck, ObjectBase ob)
        {
            try
            {
                if (deck == null || deck._elevators == null || ob == null) return null;
                string ini = ob._obp != null ? ob._obp._objectIniName : "";
                var roles = ob._obp != null ? ob._obp._unitRoles : null;
                var ac = ob as Aircraft;
                bool isLarge = ac != null && ac.Ap._isLarge;
                bool isVeryLarge = ac != null && ac.Ap._isVeryLarge;
                for (int i = 0; i < deck._elevators.Count; i++)
                {
                    var el = deck._elevators[i];
                    if (el == null || string.IsNullOrEmpty(el._sectionName)) continue;
                    if (DeckOpsElevatorMulti.FreeSlotCount(deck, el) <= 0) continue;
                    if (!el.CheckSupport(ini, roles, isLarge, isVeryLarge)) continue;
                    return el;
                }
            }
            catch { /* 忽略 */ }
            return null;
        }

        /// <summary>
        /// 这个位子是不是声明了**强制停放**（`DeckOpsForceSpot=1`，写在存放位段里，编辑器可勾）——
        /// 提前整备 / 初始停放的飞机**忽略互斥**硬停上去（用户 2026-10-15："功能加上强制允许
        /// 提前整备飞机停放，并且要求能在编辑器设置"）。
        ///
        /// 忽略的是**互斥类**判据（与开着的起飞位/降落位互斥、与别的已停点位互斥、被挡住出路），
        /// **"这个位子上已经有飞机"仍然会跳过** —— 那是物理占位，硬放就是两架叠一起。
        /// </summary>
        public static bool IsForceSpot(FlightDeck deck, string section)
        {
            try
            {
                if (deck == null || string.IsNullOrEmpty(section)) return false;
                var obp = deck._baseObject != null ? deck._baseObject._obp : null;
                var ini = obp != null ? DeckOpsIni.Resolve(obp) : null;
                if (ini == null) return false;
                string raw = DeckOpsIni.ReadKey(ini, section, "DeckOpsForceSpot", null);
                if (string.IsNullOrEmpty(raw))
                {
                    // 编辑器可能把键写在 `[MoreTaxiPointN]` 里（还没被搬成运行时段名）
                    string alt = section.StartsWith("TaxiPoint", StringComparison.OrdinalIgnoreCase) ? "More" + section : null;
                    if (alt != null) raw = DeckOpsIni.ReadKey(ini, alt, "DeckOpsForceSpot", null);
                }
                raw = raw == null ? "" : raw.Trim();
                return raw == "1" || raw.Equals("true", StringComparison.OrdinalIgnoreCase)
                    || raw.Equals("on", StringComparison.OrdinalIgnoreCase) || raw.Equals("yes", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// <summary>
        /// 直接在某个停放位上生成一架（带指定挂载）—— 给"初始停放"复用同一套生成/摆位/登记。
        /// 不组队（单架一个批次）。
        /// </summary>
        /// <param name="squadMax">
        /// 这几架**每队最多几架**：`4`＝原版口径（提前整备用）；`2`＝用户 2026-10-15 给初始停放战斗机定的
        /// "每 2 架一个小队"；**`≤0`＝这一架不编队**（预警机 / 反潜直升机不组队）。
        /// </param>
        public static bool SpawnAt(FlightDeck deck, VehicleTypeOnBoard vt, Loadout loadout, string spot,
                                   Squadron squadron, ref UnitFormation formation, int squadMax)
        {
            int b = 0;
            return CreateOnDeck(deck, vt, loadout, spot, squadron, 0, ref formation, ref b, squadMax);
        }

        /// <summary>
        /// **自动机队**（2026-12-11）用：按序号找第一个能停的甲板停放位，直接生成一架。
        /// 判据与"提前整备/初始停放"完全同一套（<see cref="NextUsableSpot"/>），
        /// <paramref name="used"/> 由调用方跨多架共享，避免同一格叠飞机。
        /// 生成时会照常扣机库数量与弹药。
        /// </summary>
        public static bool SpawnAtFreeSpot(FlightDeck deck, VehicleTypeOnBoard vt, Loadout loadout,
                                           Squadron squadron, ref UnitFormation formation, ref int batchNo,
                                           HashSet<string> used, int squadMax)
        {
            try
            {
                if (deck == null || vt == null || loadout == null) return false;
                if (used == null) used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string spot = NextUsableSpot(deck, ParkingSpots(deck), used);
                if (spot == null) return false;
                return CreateOnDeck(deck, vt, loadout, spot, squadron, 0, ref formation, ref batchNo, squadMax);
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: [自动机队] SpawnAtFreeSpot 异常: " + e.Message);
                return false;
            }
        }

        private static Plan PlanOf(FlightDeck deck)
        {
            Plan p;
            if (Plans.TryGetValue(deck, out p)) return p;
            p = new Plan { FirstSeen = Time.unscaledTime };
            Plans.Add(deck, p);
            Waiting.Add(deck);
            return p;
        }

        // ------------------------------------------------------------------
        //  ② 每帧：等甲板就绪 → 一次性摆放
        // ------------------------------------------------------------------

        /// <summary>由 <see cref="FlightDeckOpsDriver"/> 每帧调用。</summary>
        public static void Tick()
        {
            TickPins();
            // 离开甲板的飞机：把当初按掉的冒烟粒子亮回去（否则那架的滑行烟永远不亮）
            try { RestoreParticlesWhenLeavingDeck(); } catch { /* 忽略 */ }
            // 甲板上的飞机：每 2 s 再按一遍冒烟粒子 + 把"漏网"的粒子报出来
            try { SweepParticles(); } catch { /* 忽略 */ }
            // 诊断：整舰范围（含非 mod 飞机/挂载/设备）谁在冒烟 —— 每 5 s 一次
            try { ScanShipParticles(); } catch { /* 忽略 */ }
            // 诊断：**全场景**正在播放的粒子（不限本舰）—— 每 10 s 一次，最多 200 条
            try { ScanAllParticles(); } catch { /* 忽略 */ }
            if (Waiting.Count == 0) return;
            for (int i = Waiting.Count - 1; i >= 0; i--)
            {
                var deck = Waiting[i];
                if (deck == null || deck._baseObject == null) { Waiting.RemoveAt(i); continue; }
                Plan plan;
                if (!Plans.TryGetValue(deck, out plan) || plan == null || plan.Done || plan.Entries.Count == 0)
                { Waiting.RemoveAt(i); continue; }

                if (!DeckReady(deck))
                {
                    if (Time.unscaledTime - plan.FirstSeen > ReadyTimeout)
                    {
                        plan.Done = true;
                        Waiting.RemoveAt(i);
                        FlightDeckOpsDebug.Warn("FlightDeckOps: [提前整备] 甲板 " + ReadyTimeout.ToString("0")
                            + " 秒内没就绪 → 放弃（这单交还原版语义：飞机留在机库）");
                    }
                    continue;
                }
                Waiting.RemoveAt(i);
                try { Apply(deck, plan); }
                catch (Exception e) { FlightDeckOpsDebug.Warn("FlightDeckOps: [提前整备] 执行异常: " + e); }
            }
        }

        /// <summary>甲板建好了没有：分区表读过（`HasAnyZone`）+ 机型编制已加载。</summary>
        private static bool DeckReady(FlightDeck deck)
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

        /// <summary>
        /// 真正执行：关起降位 → 甲板停放位（从小到大）→ 机库占位 → 退回库存。
        /// </summary>
        private static void Apply(FlightDeck deck, Plan plan)
        {
            plan.Done = true;

            // ① **关掉舰 ini 指定的起飞位/降落位**（默认 L1 / R1）
            var close = ClosePointList(deck);
            if (close.Count > 0)
            {
                for (int i = 0; i < close.Count; i++)
                    DeckOpsPointToggle.SetEnabled(deck, close[i], false);
                FlightDeckOpsDebug.Info("FlightDeckOps: [提前整备] 已关闭起降位：" + string.Join("，", close.ToArray()));
            }

            // ② 甲板停放位（从小到大）
            var spots = ParkingSpots(deck);
            var usedSpots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);     // 本次摆放已经不能用的
            var placedSpots = new List<string>();                                      // 本次已经放了飞机的
            int hangarLeft = FreeHangarSpots(deck);
            int onDeck = 0, inHangar = 0, inStock = 0;

            for (int i = 0; i < plan.Entries.Count; i++)
            {
                var en = plan.Entries[i];
                var vt = FindVehicle(deck, en.VehicleIni);
                if (vt == null) { inStock += en.Count; continue; }
                var loadout = FindLoadout(vt, en.Loadout);
                if (loadout == null) { inStock += en.Count; continue; }
                var squadron = FindSquadron(vt, en.Squadron);

                int rest = en.Count;

                // ②-1 甲板停放位：按序找到第一个"现在可用"的位子
                //      ★ **一个批次编成小队**（用户 2026-10-14）：照原版 `launchVehicle` 的口径，
                //        每 4 架一队（`Vic` 队形），头一架当长机；中队与呼号按任务里写的那条。
                UnitFormation formation = null;
                int callsignIndex = squadron != null && squadron.Callsigns != null && squadron.Callsigns.Count > 0 ? 0 : 0;
                int batchNo = 0;
                while (rest > 0)
                {
                    string spot = NextUsableSpot(deck, spots, usedSpots);
                    if (spot == null) break;
                    if (!CreateOnDeck(deck, vt, loadout, spot, squadron, callsignIndex, ref formation, ref batchNo))
                    {
                        FlightDeckOpsDebug.Warn("FlightDeckOps: [提前整备] " + en.VehicleIni
                            + " 生成失败（停放位 " + spot + "）→ 剩下 " + rest + " 架转机库");
                        break;
                    }
                    placedSpots.Add(spot);
                    onDeck++;
                    rest--;
                }

                // ★ ②-1.5 **甲板位满了 → 停到升降机的空存放位**（用户 2026-10-15："开局生成情况下，
                //   当可用存放位满，但仍有提前整备的飞机时，允许停在升降机存放位上"）。
                while (rest > 0)
                {
                    if (!ParkOnElevator(deck, vt, loadout, squadron)) break;
                    onDeck++;
                    rest--;
                }

                // ②-2 机库占位（照原版建整备任务，占 `DeckParkSlots`）
                if (rest > 0 && hangarLeft > 0 && squadron != null)
                {
                    int n = Mathf.Min(rest, hangarLeft);
                    if (CreateHangarTask(deck, vt, loadout, squadron, n, en.ReadyUpTime))
                    { inHangar += n; hangarLeft -= n; rest -= n; }
                }

                // ②-3 剩下的**退回机库库存**（不建任务、不扣数量）
                if (rest > 0) inStock += rest;
            }

            FlightDeckOpsDebug.Info("FlightDeckOps: [提前整备] 完成 —— 甲板 " + onDeck
                + " 架，机库占位 " + inHangar + " 架，回库存 " + inStock + " 架（舰 "
                + (deck._baseObject != null ? deck._baseObject.getUIDAndName() : "?") + "）"
                + (placedSpots.Count > 0 ? "；落位：" + string.Join("、", placedSpots.ToArray()) : ""));
            // 诊断：候选里**没被用上**的位子及原因（用户 2026-10-14："中间会有留空" —— 一行看清谁被跳过）
            try
            {
                var skipped = new List<string>();
                for (int i = 0; i < spots.Count; i++)
                {
                    string s = spots[i];
                    if (string.IsNullOrEmpty(s)) continue;
                    bool used = false;
                    for (int k = 0; k < placedSpots.Count; k++)
                        if (string.Equals(placedSpots[k], s, StringComparison.OrdinalIgnoreCase)) { used = true; break; }
                    if (!used) skipped.Add(s + "(" + SpotSkipReason(deck, s) + ")");
                }
                if (skipped.Count > 0)
                    FlightDeckOpsDebug.Info("FlightDeckOps: [提前整备] 候选停放位共 " + spots.Count
                        + " 个，其中没用上 " + skipped.Count + " 个：" + string.Join("、", skipped.ToArray()));
            }
            catch { /* 忽略 */ }
        }

        /// <summary>舰 ini 里"提前整备要关的起飞位/降落位"（`DeckOpsReadyUpClosePoints`），不写用 L1/R1。</summary>
        private static List<string> ClosePointList(FlightDeck deck)
        {
            var list = new List<string>();
            try
            {
                string def = "LaunchPoint1,RecoveryPoint1";
                string raw = def;
                var obp = deck._baseObject != null ? deck._baseObject._obp : null;
                var ini = obp != null ? DeckOpsIni.Resolve(obp) : null;
                if (ini != null)
                {
                    raw = DeckOpsIni.ReadKey(ini, "MoreFlightDeck", "DeckOpsReadyUpClosePoints", null)
                       ?? DeckOpsIni.ReadKey(ini, "FlightDeck", "DeckOpsReadyUpClosePoints", def);
                }
                if (string.IsNullOrEmpty(raw)) return list;      // 显式留空 = 不关任何一个
                var parts = raw.Split(',');
                for (int i = 0; i < parts.Length; i++)
                {
                    string s = parts[i] != null ? parts[i].Trim() : "";
                    if (s.Length > 0) list.Add(s);
                }
            }
            catch { /* 忽略 */ }
            return list;
        }

        /// <summary>甲板停放位清单：该舰所有分区点（存放/加油/整备），按段名尾号**从小到大**。</summary>
        private static List<string> ParkingSpots(FlightDeck deck)
        {
            var set = new List<string>();
            try
            {
                DeckOpsProfile prof;
                if (!DeckOpsRegistry.TryGet(deck, out prof) || prof == null) return set;
                AddRange(set, prof.ParkingPoints);
                AddRange(set, prof.FuelingPoints);
                AddRange(set, prof.RearmingPoints);
                set.Sort(CompareSection);
            }
            catch { /* 忽略 */ }
            return set;
        }

        private static void AddRange(List<string> dst, List<string> src)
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

        /// <summary>段名排序：取尾部的数字比大小（没有数字的排最后），数字相同按名字。</summary>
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
        /// 按**序号从小到大**找第一个"现在能放"的停放位。
        ///
        /// 判据（用户 2026-10-14 两轮反馈）：
        ///   · **不能套 `SpotUsable`**（"全生成在了第一点"）：那是"派工/滑行"的严格判据
        ///     （还要看会不会撞开着的起飞位/降落位、关联升降机忙不忙），本舰大半停放位都过不了它
        ///     ⇒ 每架都只能挑到**同一个**"唯一可用"的点，全叠在一起。
        ///   · **也不能把"单向阻挡"当成"不能同时停"**（"中间会有留空，并不是按照序号排的"）：
        ///     `DeckOpsBlockedBy=`（单向）的语义是**"停着没事，只是移动时它得让路"**
        ///     —— 本舰里 `TaxiPoint10.DeckOpsBlockedBy=TaxiPoint9` 这类写了一大堆，
        ///     拿它当门槛，9 号一停飞机 10 号就永久跳过 ⇒ 甲板中间空一格。
        ///     真正"不能同时停"的只有**双向互斥** `DeckOpsBlocks=`（`DeckOpsZones.BlockedBy`）。
        /// </summary>
        private static string NextUsableSpot(FlightDeck deck, List<string> spots, HashSet<string> used)
        {
            for (int i = 0; i < spots.Count; i++)
            {
                string s = spots[i];
                if (string.IsNullOrEmpty(s) || used.Contains(s)) continue;
                if (DeckOpsZones.SpotClaimedBy(deck, s, null) != null) { used.Add(s); continue; }   // 已有飞机（停着/正要去）
                // ★ **强制停放位**（`DeckOpsForceSpot=1`）：跳过下面那些互斥类判据，硬停在这儿
                if (IsForceSpot(deck, s)) { used.Add(s); return s; }
                if (DeckOpsZones.BlockedBy(deck, s, null) != null) { used.Add(s); continue; }       // 与已放飞机的位子**互斥**
                // ★ **与"开着的"起飞位/降落位互斥的位子不能停**（用户 2026-10-14："P20~P23 是和 L2 互斥的，
                //   L2 并没有关闭，也停了"）——判据看**那个起降位的开关**（`DeckOpsPointToggle`）：
                //   开着就占着（跟有没有飞机无关），关掉的就不算数。
                //   想让这些位子能用，就在词条 `DeckOpsReadyUpClosePoints` 里把那台起飞位也关掉。
                if (!string.IsNullOrEmpty(DeckOpsZones.BlockedByOpenPoint(deck, s))) { used.Add(s); continue; }
                used.Add(s);
                return s;
            }
            return null;
        }

        /// <summary>诊断用：这个位子为什么没被用（`Apply` 末尾把没用的位子摊出来）。</summary>
        private static string SpotSkipReason(FlightDeck deck, string s)
        {
            try
            {
                if (DeckOpsZones.SpotClaimedBy(deck, s, null) != null) return "已被占";
                if (DeckOpsZones.BlockedBy(deck, s, null) != null) return "与已停的位子互斥";
                string op = DeckOpsZones.BlockedByOpenPoint(deck, s);
                if (!string.IsNullOrEmpty(op)) return "与开着的 " + op + " 互斥";
            }
            catch { /* 忽略 */ }
            return "没用上";
        }

        /// <summary>机库还剩几个存放位（`DeckParkSlots` 减掉已建整备任务占的）。</summary>
        private static int FreeHangarSpots(FlightDeck deck)
        {
            try
            {
                int total = deck.DeckParkSlots;
                if (total <= 0) return 0;
                int used = 0;
                var tasks = deck.FlightDeckTasks;
                if (tasks != null)
                    for (int i = 0; i < tasks.Count; i++)
                    {
                        var t = tasks[i] as PendingLaunchTask;
                        if (t == null) continue;
                        used += Mathf.Max(t.AssignedDeckSpots, t.LaunchCount);
                    }
                return Mathf.Max(0, total - used);
            }
            catch { return 0; }
        }

        // ------------------------------------------------------------------
        //  ③ 生成 / 摆位 / 登记
        // ------------------------------------------------------------------

        /// <summary>
        /// 生成一架飞机**直接摆在停放位**上（不走升降机、不走出库流程）。
        /// 生成方式照抄原版 `FlightDeck.getObjectToLaunch`（`FlightDeck.cs:2120`）里那两行
        /// `ObjectsManager.createAircraft/createHelicopter`，但**不建原版 LaunchTask**、
        /// **不占电梯** —— 因为这架是"已经整备好停在甲板上"的。
        /// </summary>
        private static bool CreateOnDeck(FlightDeck deck, VehicleTypeOnBoard vt, Loadout loadout, string spot,
                                         Squadron squadron, int callsignIndex,
                                         ref UnitFormation formation, ref int batchNo, int squadMax = 4)
        {
            try
            {
                // 弹药够不够（照原版 `createLaunchTask` 的门槛）—— 不够就别凭空造一架出来
                if (!deck.CanLaunchVehicle(loadout, 1))
                {
                    FlightDeckOpsDebug.Warn("FlightDeckOps: [提前整备] 弹药不足，无法生成 " + (vt != null ? vt._fileName : "?")
                        + "（挂载 " + (loadout != null ? loadout.Name : "?") + "）");
                    return false;
                }

                var ob = SpawnAircraft(deck, vt, loadout, squadron, callsignIndex, ref formation, ref batchNo, squadMax);
                if (ob == null) return false;

                // 摆位：位置用该点位在**舰体系**里的坐标；朝向优先用它的"推出点"朝向
                var pt = DeckOpsMove.ResolvePoint(deck, spot);
                Vector3 pos = pt != null ? pt._position : Vector3.zero;
                float heading = SpotHeading(deck, spot);

                Vector3 lp = Place(ob, deck, pos, heading);
                Pins.Add(new Pin { Vehicle = ob, Position = lp, Heading = heading, Until = Time.unscaledTime + 2f });

                // ★ **机库记账**：实体已经生成、已经摆到甲板上了 ⇒ 立刻扣（用户 2026-10-17）。
                //   以前放在函数最末尾，后面任何一步（状态机/折翼/舱盖）抛异常都会把扣账跳过，
                //   飞机却实实在在停在甲板上。`SubAmmo` 同理。
                SubNumbers(vt, squadron);
                SubAmmo(deck, loadout);
                // 物理层的"命令位置"也要同步到这个点，否则 mod 的 `DeckOpsMove.Tick` 一接管就
                // 按旧命令把它拽走（照 `SeatOnSlot` 的做法）。
                try
                {
                    var ac0 = ob as Aircraft;
                    if (ac0 != null) DeckOpsMove.ResyncCommand(ac0.Motioncontroller, ob.transform);
                }
                catch { /* 忽略 */ }

                // 登记成 mod 的飞机（面板 / 派工 / 占用判定都用它）
                var e = FlightDeckOpsRuntime.Track(ob, deck);
                if (e != null)
                {
                    e.VehicleType = vt;
                    e.CurrentSection = spot;
                    e.CurrentZone = DeckOpsRegistry.RoleOf(deck, spot);
                    e.CurrentSpotFeatures = DeckOpsRegistry.FeatureOf(deck, spot);
                    e.TargetSection = "";
                    e.TargetZone = DeckOpsRole.None;
                    e.Phase = PhaseOf(e.CurrentZone);
                    e.JustLanded = false;
                    e.LandedHold = false;
                    e.ParkedOnRunway = false;
                    e.LockdownRemaining = 0f;
                    e.SeatHeading = heading;
                    e.InstalledLoadoutName = loadout != null ? loadout.Name : "";
                    e.LoadoutApplied = true;            // 已经带着挂载摆上来了，不用再整备
                    // 创建时 `SubAmmo` 已经扣过这套 ⇒ 记账口径对齐（避免同挂载补弹/换装再扣一整套）
                    e.AmmoPaidLoadout = loadout;
                    e.AmmoReconciled = true;
                    try { if (loadout != null) e.LoadoutIndex = vt.Loadouts.IndexOf(loadout); } catch { /* 忽略 */ }
                }

                // ★ **姿态收尾**（用户 2026-10-14："有没有考虑飞机地面仰角等因素"）：
                //   · `LockHeadingTo` 记下"这个位子该锁的朝向"，之后 mod 的 `Hold()` 每帧按回去
                //     （不设物理层的 `CommandHeading`，那会切进 heading 模式让飞机往前开）；
                //   · `SettleGroundPitch` 按"总角＝机型的地面仰角"一次性收敛（原版那条每帧回路已被
                //     mod 掐掉，甲板上不补这一下飞机是全平的）。
                DeckOpsMove.LockHeadingTo(ob, heading);
                DeckOpsMove.SettleGroundPitch(ob);

                // ★ **给它挂一个原版状态机**：mod 的甲板滑行驱动（`DeckOpsMove.Tick`）**只在原版 `Taxi`
                //   状态机的 Prefix 里跑** —— 飞机没有状态机，之后派它去加油位/起飞位就一动不动。
                //
                //   ⚠ **不能挂出库态的 `LaunchTask`**（用户 2026-10-15："生成在甲板的飞机状态不对——
                //   能把从升降机拉上来的飞机停在生成飞机的停机位上，并且生成的飞机说是在升降机上"）：
                //   `EnsureVanillaLaunchTask` 建的是 `LaunchTask` + `_elevator = 某台梯`，那是**出库链**的状态，
                //   飞机（和别处的调度）都会当成"在升降机上、要出库"⇒ 停机位没被占住、状态也显示成升降机。
                //   改挂**降落收尾那一套**（`RecoveryTask` 推到 `ClearRunway`）—— 那正是"就地停在甲板上待命"
                //   的状态（`DeckOpsLanding.HandleTaxi` 对 `Phase == AtParking` 直接交给 `DeckOpsMove.Tick`），
                //   与降落后停在降落点的那批飞机完全同构。
                AttachHoldingStateMachine(e);

                // ★ **停机态折叠机翼**：**直接置成折好，不播动画**（用户 2026-10-15）：刚生成的飞机
                //   要是播一遍十几帧的折翼动画，画面里就是"凭空冒出来再折一下"。
                //   ⚠ **必须放在换任务之后**：换任务时原版状态机的 `onEnter` 会摆一遍滑行姿态
                //   （`Canopy_Retract` / **`Wings_Extend`** / `Gear_Retract`）—— 早折会被它**展开回去**。
                //   没有折翼动画的机型只记状态（与 `FoldWings` 的兜底一致）。
                if (e != null)
                {
                    e.WingsFolded = true;
                    DeckOpsWings.SetWingsFoldedImmediate(ob, true);
                }

                // ★ **座舱盖摆成"开"**（用户 2026-10-15："应该是舱盖开，因为起飞会触发舱盖关闭动画"）：
                //   上一句换任务时原版 `SetCodeAnimsForTaxi()` 已经把舱盖**关上**了（`Canopy_Retract`），
                //   甲板停机态不该是关着的 —— 摆回"开"，以后起飞时那一下 `Canopy_Retract` 才是真有变化。
                //   `Canopy_Extend` 的**末帧**＝开（原版 `ClearRunway.onExit` 就是用这个动画开舱盖的）；
                //   没有这个动画的机型静默跳过。
                try { ob.SetCodeAnim("Canopy_Extend", false, true); } catch { /* 忽略 */ }

                FlightDeckOpsDebug.Info("FlightDeckOps: [提前整备] " + vt._fileName + " 摆到 " + spot
                    + "（航向 " + heading.ToString("0") + "°，挂载 " + (loadout != null ? loadout.Name : "?") + "）");
                return true;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: [提前整备] CreateOnDeck 异常: " + e.Message);
                return false;
            }
        }

        private static DeckOpsPhase PhaseOf(DeckOpsRole zone)
        {
            switch (zone)
            {
                case DeckOpsRole.Fueling: return DeckOpsPhase.AtFueling;
                case DeckOpsRole.Rearming: return DeckOpsPhase.AtRearming;
                default: return DeckOpsPhase.AtParking;
            }
        }

        /// <summary>
        /// 把飞机摆到舰体系里的某个点（父级挂回舰本体）。
        ///
        /// ⚠ **要扣掉"地面枢轴"**（用户 2026-10-14 反馈："飞机的坐标还和甲板重叠"）：
        /// ini 里 `[TaxiPointN] Position=` 是**飞机的接地点**，而 `transform.localPosition` 是机身原点，
        /// 两者差一个 `_obp._onGroundPivot` —— 原版摆位就是这么扣的
        /// （`DeckOpsElevatorOps.RideLocalPosition`：`waypoint - rot * pivot`），不扣就整机埋进甲板。
        /// </summary>
        private static Vector3 Place(ObjectBase ob, FlightDeck deck, Vector3 localPos, float heading)
        {
            Vector3 lp = localPos;
            try
            {
                var baseT = deck._baseObject != null ? deck._baseObject.transform : null;
                if (baseT != null && ob.transform.parent != baseT) ob.transform.SetParent(baseT, true);
                Vector3 pivot = ob._obp != null ? ob._obp._onGroundPivot : Vector3.zero;
                lp = localPos - Quaternion.Euler(0f, heading, 0f) * pivot;
                ob.transform.localPosition = lp;
                var ea = ob.transform.localEulerAngles;
                // ⚠ **别在这里写 `_groundedPitchAngle`**：地面仰角是"root 俯仰 + 子模型相对俯仰"的**总和**，
                //   原版靠 `Taxi.onUpdate` 每帧回路把**子模型**转过去（那条回路已被 mod 掐掉，
                //   见 `DeckOpsTaxiPitchLoopPatch`）—— 在这儿只写 root 会和子模型那份**叠成两倍**。
                //   统一交给 `SettleGroundPitch` 按"总角＝目标"收敛。
                ob.transform.localEulerAngles = new Vector3(0f, heading, ea.z);
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: [提前整备] Place 异常: " + e.Message); }
            return lp;
        }

        /// <summary>异步模型加载完可能把 transform 冲掉 ⇒ 头几帧盯住它。</summary>
        private static void TickPins()
        {
            if (Pins.Count == 0) return;
            float now = Time.unscaledTime;
            for (int i = Pins.Count - 1; i >= 0; i--)
            {
                var p = Pins[i];
                if (p == null || p.Vehicle == null || p.Vehicle.IsDestroyed || now > p.Until) { Pins.RemoveAt(i); continue; }
                try
                {
                    var t = p.Vehicle.transform;
                    if (t.localPosition != p.Position) t.localPosition = p.Position;
                }
                catch { Pins.RemoveAt(i); }
            }
        }

        /// <summary>
        /// 生成飞机实体（照抄 `FlightDeck.getObjectToLaunch` 的两行创建 + 必要的收尾），
        /// 但不建原版 LaunchTask、不占电梯。
        /// </summary>
        private static ObjectBase SpawnAircraft(FlightDeck deck, VehicleTypeOnBoard vt, Loadout loadout,
                                                Squadron squadron, int callsignIndex,
                                                ref UnitFormation formation, ref int batchNo, int squadMax = 4)
        {
            try
            {
                var om = Singleton<ObjectsManager>.Instance;
                var sc = Singleton<SceneCreator>.Instance;
                if (om == null || sc == null || vt == null || loadout == null) return null;
                if (squadron == null && vt.Squadrons != null && vt.Squadrons.Count > 0) squadron = vt.Squadrons[0];
                // 这一次生成归 mod 管：允许 Loader 给 Empty 变体补"停机 OECM 实例"
                // （地图干扰锥必须在飞机第一次进绘图板之前就能挑到实例；由 finally 清掉）。
                DeckOpsRearm.EcmStubSpawn = true;
                // 照原版 `getObjectToLaunch`：`_spawnRandom` 的中队一律按 "Random" 建
                string squadronName = squadron != null ? (squadron._spawnRandom ? "Random" : squadron._name) : "";
                var geo = sc.GeoCenterPosition;
                var parent = deck._baseObject._obp != null ? deck._baseObject._obp._rootGameObject : null;
                // 机号：原版用 `FlightDeck._launchedCount`（private），这里拿"本舰已有机数"当单调编号即可
                // （只用于命名/最小地图符号，不参与逻辑）。
                int number = 0;
                try { number = deck._baseObject._childAircraft != null ? deck._baseObject._childAircraft.Count : 0; }
                catch { /* 忽略 */ }

                ObjectBase ob;
                if (vt._type == VehicleType.Helicopter)
                {
                    ob = om.createHelicopter(squadronName, loadout.Name, deck._baseObject, parent, vt._fileName,
                        number, geo, geo, Vector3.zero, deck._baseObject._taskforce,
                        "", enableColliders: false, loadAsync: true);
                    var h = ob as Helicopter;
                    if (h != null)
                    {
                        try { h._helicopterAnimation.setAnimsForTakeoff(); } catch { }
                        h._isInFlight = false;
                    }
                }
                else
                {
                    ob = om.createAircraft(squadronName, loadout.Name, deck._baseObject, parent, vt._fileName,
                        number, geo, geo, Vector3.zero, deck._baseObject._taskforce,
                        createMinimapSymbol: false, loadWeaponSystems: true, "", enableColliders: false, loadAsync: true);
                    var a = ob as Aircraft;
                    if (a != null)
                    {
                        a._isInFlight = false;
                        try { a.SetSpeedCommand(new TelegraphSpeed(ob, 0)); } catch { }
                        // ★ **熄火**（用户 2026-10-15："有些飞机有地面行走黄烟，但是从升降机拉上来的没有，
                        //   生成的有"）：那团黄烟就是**引擎尾气**（`Ap._exhaustObject`），
                        //   `createAircraft` 出来的飞机默认是点着引擎的 ⇒ 停机位上一直冒烟。
                        //   出库那批本来就被 mod 熄着火（`DeckOpsNoVanillaLaunchDressingPatch`），
                        //   这里用原版的 `ImmediateStopEngines()` 对齐：关尾气 + 螺旋桨摆回静止 + 停引擎音。
                        //   （直升机没有这套尾气，`Helicopter` 上也没有这个方法。）
                        //   ⚠ **三道都要按**（用户 2026-10-15："A-6 和 E-2 都还有烟"）：
                        //   ① `ImmediateStopEngines()` 只关**当下**的尾气/引擎，而 `Aircraft.StartEnginesOnFlightDeck`
                        //      是**每帧**看着 `EngineStarted` 这个标志来的 —— 标志还是 true，下一帧引擎又被点着；
                        //   ② 更要命的是 `ImmediateStopEngines()` **自己**先动 `_propsIdle/_propsInFlight` 那两串，
                        //      任何一串为空就 NRE、**根本走不到关尾气那一步**（我们外面 try 住了，但尾气还亮着）。
                        //      所以**直接先把 `_exhaustObject` 关掉**，不看别人的脸色。
                        try
                        {
                            if (a.Ap != null && a.Ap._exhaustObject != null) a.Ap._exhaustObject.SetActive(false);
                        }
                        catch { /* 忽略 */ }
                        try { a.EngineStarted = false; } catch { /* 忽略 */ }
                        try { a.ImmediateStopEngines(); } catch { /* 忽略 */ }
                    }
                }
                if (ob == null) return null;

                // 空机：OECM 传感器实例留着（地图干扰锥绑定），但停机 —— 没挂吊舱不能干扰。
                try
                {
                    if (loadout != null && string.Equals(loadout.Name, "Empty", StringComparison.OrdinalIgnoreCase))
                        DeckOpsRearm.SuspendOffensiveEcm(ob);
                }
                catch { /* 忽略 */ }

                ob._correctAltitudeOnSpawn = false;
                try { if (deck._baseObject._childAircraft != null) deck._baseObject._childAircraft.Add(ob); } catch { }

                // ★ **把"冒烟"类粒子一律按掉**（用户 2026-10-15："还是有黄烟，有没有可能是地面滑行烟"）：
                //   除了 `Ap._exhaustObject`（引擎尾气），模型 prefab 里还可能自带别的烟雾粒子
                //   （地面滑行扬尘 / 热浪 / APU 排气…），那些**不归 `_exhaustObject` 管**，所以只关尾气看不见效果。
                //   这里按**名字**兜一遍（smoke / dust / exhaust / heat / fume），停掉并隐藏。
                //   ⚠ 只动"烟"类，不动 `_wingVortex` / `_tipVortex` 那些空中气动效果（起飞后照样正常）。
                LogSmokeDiagnosis(ob, "生成前");     // ★ 必须在关之前打（关了就看不到原始状态了）
                StopSmokingParticles(ob);
                LogActiveParticles(ob);

                // ★ **呼号**（照原版 `getObjectToLaunch`，`FlightDeck.cs:2175` 那段）：只有玩家阵营 +
                //   中队有自定义呼号时才编呼号，并把名字改成"呼号 + 序号"。
                try
                {
                    if (squadron != null && deck._baseObject._taskforce != null
                        && ReferenceEquals(deck._baseObject._taskforce, Globals._playerTaskforce)
                        && squadron._hasNonDefaultCallsign)
                    {
                        ob._obp._callsignIndex = callsignIndex + 1;
                        ob._obp._callsignNumber = deck._baseObject._taskforce.GetCallsignNumber(ob, SquadronIndexOf(vt, squadron), callsignIndex);
                        string nm = (squadron.Callsigns != null && squadron.Callsigns.Count > callsignIndex
                                     ? squadron.Callsigns[callsignIndex] : "")
                                    + " " + ob._obp._callsignNumber;
                        nm = nm.Trim();
                        if (nm.Length > 0)
                        {
                            ob.Name.Value = nm;
                            ob._obp._objectName = nm;
                            ob._obp._shortName = nm;
                        }
                    }
                }
                catch (Exception ec) { FlightDeckOpsDebug.Diag("FlightDeckOps: [提前整备] 编呼号异常: " + ec.Message); }

                // ★ **编成小队**（照原版 `launchVehicle` 的 `multipleLaunch` 分支，`FlightDeck.cs:2093`）：
                //   `squadMax` 架一队（`Vic`），头一架当长机、满了再开一队。
                //   `squadMax ≤ 0` ＝ **这一架不编队**（用户 2026-10-15：初始停放的预警机/直升机不分配小队）。
                try
                {
                    if (squadMax <= 0) return ob;
                    var ac = ob as Aircraft;
                    if (ac != null)
                    {
                        int filled = 0;
                        if (formation != null && formation.Stations != null)
                            for (int i = 0; i < formation.Stations.Count; i++)
                            {
                                var st = formation.Stations[i];
                                if (st != null && st.UnitObject != null) filled++;
                            }
                        if (formation == null || filled >= squadMax)
                        {
                            string fname = Singleton<LanguageResourceHandler>.Instance
                                .getText("Formation", "FormationName")
                                .Replace("${Callsign}", ob.DisplayNameShort);
                            var fp = new UnitFormationParameters(ob._type == ObjectBase.ObjectType.Aircraft)
                            {
                                _name = fname,
                                _leaderObject = ob,
                            };
                            fp._pattern = UnitFormation.FormationPattern.Vic;
                            formation = new UnitFormation(fp);
                            ac.setTelegraph(2);
                            formation._checkIfFormationAssembled = true;
                            batchNo++;
                            FlightDeckOpsDebug.Info("FlightDeckOps: [提前整备] 新小队 " + fname
                                + "（长机 " + ob.getUIDAndName() + "）");
                        }
                        else
                        {
                            formation.AddUnit(ob);
                            ac.setTelegraph(3);
                        }
                    }
                }
                catch (Exception ef) { FlightDeckOpsDebug.Diag("FlightDeckOps: [提前整备] 编队异常: " + ef.Message); }

                return ob;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: [提前整备] SpawnAircraft 异常: " + e.Message);
                return null;
            }
            finally
            {
                DeckOpsRearm.EcmStubSpawn = false;      // 只在这一次 createAircraft 期间允许补 OECM 实例
            }
        }

        /// <summary>
        /// 给"直接停在甲板分区位上"的飞机挂一个原版状态机：**`RecoveryTask` + 推到 `ClearRunway`**
        /// —— 与 `DeckOpsApproach.ToPostLanding`（降落后就地停在降落点）用的是**同一套**。
        ///
        /// 为什么不用出库态的 `LaunchTask`：那套带着"梯 + 起飞位"的指向，飞机与调度都会当它还在出库链上
        /// （用户 2026-10-15 报的"停机位没占住 / 说它在升降机上"）。
        /// 这一套的状态是"落地待命"：`DeckOpsLanding.HandleTaxi` 看到 `Phase` 属于
        /// `AtParking / PostLanding / MovingToZone …` 就直接 `DeckOpsMove.Tick` 接管，
        /// 谁也不会去动它的停机位登记。
        ///
        /// ⚠ 建任务时 `Approach.onEnter` 会被 mod 的 `SkipVanillaPatch` 跳过（这架归 mod 管）；
        ///   `ClearRunway.onEnter` 会播折翼/收襟翼——紧接着的折翼那一步会把姿态按下，画面里看不出来。
        /// </summary>
        private static void AttachHoldingStateMachine(DeckOpsAircraft e)
        {
            try
            {
                var deck = e != null ? e.Deck : null;
                var obj = e != null ? e.Vehicle : null;
                if (deck == null || obj == null) return;
                var rp = deck._recoveryPoints != null && deck._recoveryPoints.Count > 0 ? deck._recoveryPoints[0] : null;
                var el = deck._elevators != null && deck._elevators.Count > 0 ? deck._elevators[0] : null;
                if (rp == null || el == null) return;

                bool old = DeckOpsApproach.AllowCreate;
                DeckOpsApproach.AllowCreate = true;
                try
                {
                    var task = new RecoveryTask(deck, obj, rp, el);
                    deck.addFlightDeckTask(task, false);
                    try { task._stateMachine.SetStateByName("ClearRunway"); }
                    catch (Exception ex) { FlightDeckOpsDebug.Diag("FlightDeckOps: [提前整备] 推到 ClearRunway 失败: " + ex.Message); }
                    // 诊断（用户 2026-10-15："有架飞机从 P16 直接向 T46 开，并没有连路径"）：
                    // 这行在＝走的是**甲板待命**那套；要是日志里出现的是
                    // "交还原版前换任务：RecoveryTask → LaunchTask（… 梯 …）"、"停在升降机待命"，
                    // 说明飞机被当成出库链上的了（旧版口径），路径会从升降机端点起算。
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName
                        + " 挂甲板待命状态机（RecoveryTask/ClearRunway，不走出库链）");
                }
                finally { DeckOpsApproach.AllowCreate = old; }
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: [提前整备] 挂待命状态机异常: " + ex.Message);
            }
        }

        /// <summary>
        /// 扣这一架的弹药（照抄原版 `createLaunchTask` 的扣法）—— 我们绕过了它，就得自己扣，
        /// 否则提前整备的飞机等于"白送弹药"。
        /// </summary>
        private static void SubAmmo(FlightDeck deck, Loadout loadout)
        {
            try
            {
                if (deck == null || loadout == null) return;
                deck._currentAmmo -= loadout._ammoPoints;
                var acc = loadout._accountableAmmunition;
                if (acc != null && deck._accountableAmmunition != null)
                    foreach (var kv in acc)
                    {
                        int cur;
                        if (deck._accountableAmmunition.TryGetValue(kv.Key, out cur))
                            deck._accountableAmmunition[kv.Key] = cur - kv.Value;
                    }
                deck.UpdateLoadoutsAvailability();
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: [提前整备] 扣弹药异常: " + e.Message); }
        }

        /// <summary>
        /// 把这一架从机库库存里扣掉（原版出库是 `vehicle.Numbers -= count`，这里逐架扣）。
        ///
        /// ★ 用户 2026-10-17："预设飞机没有从机库有的飞机里扣" —— 两个坑都在这里：
        ///   ① 以前固定扣 `Squadrons[0]`，而任务预设指定的是**某个中队**（`FindSquadron`），
        ///      编号不是 0 时，界面上那个中队的人数**一点没变**（只有 `vt.Numbers` 掉了）；
        ///   ② 调用点在 `CreateOnDeck` 的**最末尾**，前面 `AttachHoldingStateMachine` /
        ///      折翼 / 摆姿态任何一步抛异常都会**跳过扣账**，飞机却已经在甲板上了。
        ///   现在按**实际中队**扣，并且改由调用方在"实体已生成、已摆上位"后立刻调。
        /// </summary>
        private static void SubNumbers(VehicleTypeOnBoard vt, Squadron squadron)
        {
            try
            {
                if (vt == null) return;
                if (vt.Numbers > 0) vt.Numbers--;
                bool done = false;
                if (squadron != null && squadron.Numbers > 0) { squadron.Numbers--; done = true; }
                if (!done && vt.Squadrons != null)
                {
                    // 没给中队（或给的中队已经 0 了）→ 扣第一个还有货的中队
                    for (int i = 0; i < vt.Squadrons.Count; i++)
                    {
                        var sq = vt.Squadrons[i];
                        if (sq != null && sq.Numbers > 0) { sq.Numbers--; done = true; break; }
                    }
                }
                FlightDeckOpsDebug.Diag("FlightDeckOps: [提前整备] 库存扣除 " + vt._fileName
                    + "：机型剩 " + vt.Numbers + "，中队剩 "
                    + (squadron != null ? squadron.Numbers.ToString() : "?"));
            }
            catch { /* 忽略 */ }
        }

        /// <summary>剩下的放机库占位：照原版 `LoadPreparationTask` 的尾段建一条"整备中"任务。</summary>
        private static bool CreateHangarTask(FlightDeck deck, VehicleTypeOnBoard vt, Loadout loadout,
                                             Squadron squadron, int count, float readyUpTime)
        {
            try
            {
                if (count < 1 || squadron == null) return false;
                int vi = deck._vehiclesOnBoard.IndexOf(vt);
                int li = vt.Loadouts.IndexOf(loadout);
                int si = vt.Squadrons.IndexOf(squadron);
                if (vi < 0 || li < 0 || si < 0) return false;

                // ★ **先自己判弹药**（用户 2026-10-15："进入场景之前弹了提示，不知道为什么"）：
                //   `createLaunchTask` 遇到弹药不够会走原版那条 `RaiseAlert("UnableToLaunchNoAmmo")`
                //   —— 任务加载时弹一个"无法起飞"的提示框。先判一遍就能静悄悄地跳过。
                if (!deck.CanLaunchVehicle(loadout, count))
                {
                    FlightDeckOpsDebug.Diag("FlightDeckOps: [提前整备] 弹药不足，" + vt._fileName + " ×" + count
                        + " 不放机库占位 → 退回库存");
                    return false;
                }

                string callsign = squadron.Callsigns != null && squadron.Callsigns.Count > 0 ? squadron.Callsigns[0] : "";
                var ltp = new LaunchTaskParameters
                {
                    _vehicleIndex = vi,
                    _loadoutIndex = li,
                    _squadronIndex = si,
                    _callsignIndex = 0,
                    _launchCount = count,
                };
                var task = deck.createLaunchTask(vt, loadout, squadron, callsign, ltp, allowLaunch: false, readyUpTime);
                if (task == null)
                {
                    FlightDeckOpsDebug.Diag("FlightDeckOps: [提前整备] " + vt._fileName + " ×" + count
                        + " 建机库整备任务被拒（弹药/数量不足）→ 退回库存");
                    return false;
                }
                FlightDeckOpsDebug.Info("FlightDeckOps: [提前整备] " + vt._fileName + " ×" + count
                    + " 放机库占位（整备 " + readyUpTime.ToString("0") + "s，挂载 " + loadout.Name + "）");
                return true;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: [提前整备] CreateHangarTask 异常: " + e.Message);
                return false;
            }
        }

        // ------------------------------------------------------------------
        //  ④ 查表工具
        // ------------------------------------------------------------------

        /// <summary>
        /// 这个停放位的**停放朝向**：优先用推出点那套算出来的朝向（`DeckOpsDock.Read`，它要该点写过
        /// `DeckOpsPushOutPosition` 才给），否则直接读段里的 `Rotation`；都没有就朝舰艏（0°）。
        /// </summary>
        private static float SpotHeading(FlightDeck deck, string spot)
        {
            try
            {
                var dk = DeckOpsDock.Read(deck, spot);
                if (dk.HasRotation) return dk.Rotation;
                var obp = deck._baseObject != null ? deck._baseObject._obp : null;
                var ini = obp != null ? DeckOpsIni.Resolve(obp) : null;
                string raw = DeckOpsIni.ReadKey(ini, spot, "Rotation", null);
                float h;
                if (!string.IsNullOrEmpty(raw)
                    && float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out h)) return h;
            }
            catch { /* 忽略 */ }
            return 0f;
        }

        /// <summary>中队在机型里的下标（编呼号用）。</summary>
        private static int SquadronIndexOf(VehicleTypeOnBoard vt, Squadron squadron)
        {
            try
            {
                if (vt != null && vt.Squadrons != null && squadron != null) return vt.Squadrons.IndexOf(squadron);
            }
            catch { /* 忽略 */ }
            return 0;
        }

        private static VehicleTypeOnBoard FindVehicle(FlightDeck deck, string iniName)
        {
            try
            {
                if (deck == null || deck._vehiclesOnBoard == null || string.IsNullOrEmpty(iniName)) return null;
                for (int i = 0; i < deck._vehiclesOnBoard.Count; i++)
                {
                    var vt = deck._vehiclesOnBoard[i];
                    if (vt != null && string.Equals(vt._fileName, iniName, StringComparison.OrdinalIgnoreCase)) return vt;
                }
            }
            catch { /* 忽略 */ }
            return null;
        }

        private static Loadout FindLoadout(VehicleTypeOnBoard vt, string name)
        {
            try
            {
                if (vt == null || vt.Loadouts == null || string.IsNullOrEmpty(name)) return null;
                for (int i = 0; i < vt.Loadouts.Count; i++)
                {
                    var l = vt.Loadouts[i];
                    if (l != null && string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase)) return l;
                }
            }
            catch { /* 忽略 */ }
            return null;
        }

        /// <summary>找中队；任务里写 `Default`/`N/A`/空 或找不到 ⇒ 用第一个中队。</summary>
        private static Squadron FindSquadron(VehicleTypeOnBoard vt, string name)
        {
            try
            {
                if (vt == null || vt.Squadrons == null || vt.Squadrons.Count == 0) return null;
                if (!string.IsNullOrEmpty(name))
                    for (int i = 0; i < vt.Squadrons.Count; i++)
                    {
                        var s = vt.Squadrons[i];
                        if (s != null && string.Equals(s._name, name, StringComparison.OrdinalIgnoreCase)) return s;
                    }
                return vt.Squadrons[0];
            }
            catch { return null; }
        }
    }

    /// <summary>
    /// 任务加载时拦下"提前整备单"（`FlightDeck_ReadyUpTaskN`）—— 由 mod 摆上甲板，
    /// 不再让原版把它排进机库整备队列。
    /// </summary>
    [HarmonyPatch(typeof(FlightDeck), nameof(FlightDeck.LoadPreparationTask))]
    internal static class DeckOpsReadyUpPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(FlightDeck __instance, IniHandler ini, string sectionName, string keyName)
        {
            try { return !DeckOpsReadyUp.Capture(__instance, ini, sectionName, keyName); }
            catch { return true; }
        }
    }
}
