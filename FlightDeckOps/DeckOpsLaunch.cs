using System;
using System.Collections.Generic;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// 步骤1：机库 → 升降机 → 甲板。
    ///
    ///   · **空机出库**：原版 `getObjectToLaunch` 建飞机时是从集合里读挂载名
    ///     （`_vehiclesOnBoard[i].Loadouts[idx].Name`）。本 mod 在调用前后把那个下标的
    ///     Loadout 临时换成 `Empty`，建完立刻换回。Empty 是原版一等公民：LoadWeaponSystems
    ///     见 `_loadoutVariant=="Empty"` 会提前 return，**不建任何武器系统**（ObjectBaseLoader.cs:2148）。
    ///   · **出库油量**：原版出库满油（Aircraft.cs:617/668），这里按 cfg.SpawnFuelFraction
    ///     压到 25%（同步改 RangeInKm，否则 Aircraft.OnUpdate 会把 _currentFuelMass 重算回去）。
    ///   · **出库 CD**：把该舰 `_spawnInterval` 抬高到 cfg.SpawnCooldown（Gate 里做），
    ///     并在下单瞬间把 `_lastSpawnTime` 置为当前时刻 —— 原版 HandlePendingLaunchTask
    ///     要求 `missionElapsedTime - _lastSpawnTime >= _spawnInterval` 才生成，
    ///     于是"下单后 N 秒"才升上来。
    ///   · **升降机占用**：飞机升上来后停在升降机上等玩家指派，原版 LaunchTask 卡在
    ///     TaxiToLaunchPoint 状态不结束 → `Elevator._incomingObjects` 非空 → `Elevator.IsBusy`
    ///     为真 → 原版不会再往这台升降机派飞机（"升降机上有其他飞机时不生成并等待"）。
    /// </summary>
    [HarmonyPatch(typeof(FlightDeck), "getObjectToLaunch",
        new Type[] { typeof(int), typeof(int), typeof(int), typeof(int) })]
    internal static class DeckOpsLaunch_EmptyLoadoutPatch
    {
        /// <summary>
        /// **本次 `launchVehicle` 要不要"带着挂载出库"**（由 <see cref="DeckOpsLaunchScheduler"/> 在调用前置一次）。
        /// true = **不做 Empty 替换**：机库里整备好的飞机按它自己的挂载原样升上来（原版出库行为）。
        /// </summary>
        public static bool SpawnKeepLoadout;

        /// <summary>Prefix 换出去的东西，Postfix 原样换回来。</summary>
        private sealed class SwapState
        {
            public VehicleTypeOnBoard VehicleType;
            public int Index = -1;
            public Loadout Original;
            /// <summary>
            /// 这次用的是**合成的空机**（机型没有真正的 `Empty` 挂载）时，记下**照抄哪个变体的隐藏清单**。
            ///
            /// 为什么要：原版按**变体名**找 `[WeaponSystems] &lt;变体&gt;_SubModelsToHide=`（外层那两行，
            /// 见 `ObjectBaseLoader.cs` 的 `LoadWeaponSystems(obj, obp, ini)`）。我们合成的空机名字叫 `Empty`，
            /// 可**这些机型本来就没有 `Empty` 段** ⇒ 查到空 ⇒ **该藏的没藏**（用户 2026-10-14：
            /// "当没有 empty 时，加载的去掉武器的 default，SubModelsToHide 不对"——
            /// 附加机模里 `Default_SubModelsToHide` 有 46 处，而 `Empty_SubModelsToHide` 只有 21 处）。
            /// 所以 Postfix 里按**源变体**（拷谁就用谁，通常是 `Default`）再藏一遍。
            /// </summary>
            public string MirrorVariant = "";
        }

        [HarmonyPrefix]
        private static void Prefix(FlightDeck __instance, int __0 /*vehicleIndex*/, int __1 /*loadoutIndex*/,
                                   out SwapState __state)
        {
            __state = null;
            try
            {
                if (!DeckOpsRegistry.IsEnabled(__instance)) return;

                // 这一次出库归 mod 管：允许 Loader 给 Empty 变体补"停机 OECM 实例"（地图干扰锥要绑定它）。
                // 由 Postfix 无条件清掉。
                DeckOpsRearm.EcmStubSpawn = true;

                // 「带着挂载出库」（机库整备好的飞机原样升上来）→ 不替换
                if (SpawnKeepLoadout) return;

                var list = __instance._vehiclesOnBoard;
                if (list == null || __0 < 0 || __0 >= list.Count) return;

                var vt = list[__0];
                if (vt == null || vt._loadouts == null) return;
                if (__1 < 0 || __1 >= vt._loadouts.Count) return;

                int emptyIdx = FindEmptyLoadoutIndex(vt);
                if (emptyIdx == __1) return;   // 本来就是"空机"
                // 没有 Empty 挂载 → **合成一个"不携带武器"的空机**（用户 2026-10-14："没有 empty 挂载时，
                // 返回为不携带武器的 Default"）——以前这里会退回**真正的 Default**，那是**带武器**的。
                string mirror = "";
                Loadout empty = emptyIdx >= 0 ? vt._loadouts[emptyIdx] : MakeWeaponlessEmpty(vt, out mirror);
                if (empty == null)
                {
                    // 连合成都失败（读不到机型信息）⇒ 只能按原挂载出库，并把原因说出来
                    FlightDeckOpsDebug.Warn("FlightDeckOps: " + DeckOpsUiText.Fill("MsgNoEmptyLoadout",
                        "${Name} 无空机与默认挂载，按原挂载出库",
                        "${Name}: neither Empty nor Default loadout exists — launching with the current loadout",
                        "Name", vt._fileName));
                    return;
                }

                __state = new SwapState { VehicleType = vt, Index = __1, Original = vt._loadouts[__1], MirrorVariant = mirror };
                vt.Loadouts[__1] = empty;

                FlightDeckOpsDebug.Diag("FlightDeckOps: " + vt._fileName + " 出库挂载 " + __1
                    + " 临时换成空机（" + (empty.Name ?? "?") + "，原="
                    + (__state.Original != null ? __state.Original.Name : "?") + "）");
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: EmptyLoadout Prefix 异常: " + e);
                __state = null;
            }
        }

        [HarmonyPostfix]
        private static void Postfix(FlightDeck __instance, int __0 /*vehicleIndex*/, int __1 /*loadoutIndex*/,
                                    ObjectBase __result, SwapState __state)
        {
            DeckOpsRearm.EcmStubSpawn = false;      // 出库这一段结束（无论成败）

            // 先把换出去的原挂载还原，确保后面任何异常都不留脏数据。
            if (__state != null)
            {
                try
                {
                    if (__state.VehicleType != null && __state.VehicleType._loadouts != null
                        && __state.Index >= 0 && __state.Index < __state.VehicleType._loadouts.Count)
                    {
                        __state.VehicleType.Loadouts[__state.Index] = __state.Original;
                    }
                }
                catch (Exception e)
                {
                    FlightDeckOpsDebug.Warn("FlightDeckOps: EmptyLoadout 还原挂载失败: " + e);
                }
            }

            try
            {
                if (!DeckOpsRegistry.IsEnabled(__instance)) return;
                if (__result == null) return;

                var list = __instance._vehiclesOnBoard;
                var vt = (list != null && __0 >= 0 && __0 < list.Count) ? list[__0] : null;

                var entry = FlightDeckOpsRuntime.Track(__result, __instance);
                entry.VehicleType = vt;
                entry.Phase = DeckOpsPhase.Hangar;

                // 「带着挂载出库」：按飞机**实际装的那套**记账（不做空机替换、机翼不折）
                bool keep = SpawnKeepLoadout;
                string realName = "";
                if (keep && vt != null && vt._loadouts != null && __1 >= 0 && __1 < vt._loadouts.Count && vt._loadouts[__1] != null)
                    realName = vt._loadouts[__1].Name;
                if (keep && !string.IsNullOrEmpty(realName))
                {
                    entry.InstalledLoadoutName = realName;
                    entry.AmmoPaidLoadout = vt._loadouts[__1];
                    entry.AmmoReconciled = true;
                    entry.WingsFolded = false;              // 带挂载的飞机折不了翼
                }
                else
                {
                    entry.InstalledLoadoutName = "Empty";
                    entry.WingsFolded = true;
                }

                TakeSnapshot(entry, __result);
                // 空机出库：OECM 传感器实例保留（地图干扰锥要靠这具实例），但**停机**。
                // 见 `DeckOpsRearm.EnsureEcmStubs` —— 实例是在建模时补出来的，空机上不能真的干扰。
                if (!(keep && !string.IsNullOrEmpty(realName)))
                    DeckOpsRearm.SuspendOffensiveEcm(__result);
                ApplySpawnFuel(entry, __result, keep);

                // 记下"下订单时选的挂载"作为默认值（但出库默认还是空机）
                if (vt != null && vt._loadouts != null && __1 >= 0 && __1 < vt._loadouts.Count
                    && vt._loadouts[__1] != null)
                {
                    entry.PlannedLoadoutIndex = __1;
                    entry.PlannedLoadoutName = vt._loadouts[__1].Name;
                }

                // 顺便把"游戏认为这架挂的是什么"打出来 —— 用户报"应该是 Empty 挂载"时，这行就是铁证
                string actual = "?";
                try { actual = __result._obp != null ? __result._obp._loadoutVariant : "?"; } catch { }
                FlightDeckOpsDebug.Info("FlightDeckOps: " + (keep && !string.IsNullOrEmpty(realName) ? "带挂载出库 " : "空机出库 ") + entry.DisplayName
                    + "（计划挂载=" + (string.IsNullOrEmpty(entry.PlannedLoadoutName) ? "无" : entry.PlannedLoadoutName)
                    + "，实际 _loadoutVariant=" + actual + "）");

                // ★ **合成的空机要把"源变体"的子模型隐藏清单再补一遍**（用户 2026-10-14："当没有 empty 时，
                //   加载的去掉武器的 default，SubModelsToHide 不对"）：原版按**变体名**查
                //   `[WeaponSystems] <变体>_SubModelsToHide=`，我们给它的是 `Empty`，而这类机型**只有
                //   `Default_SubModelsToHide`**（附加机模 46 处 Default 对 21 处 Empty）⇒ 查到空、该藏的没藏。
                if (__state != null && !string.IsNullOrEmpty(__state.MirrorVariant) && __result != null)
                {
                    try
                    {
                        var obp2 = __result._obp;
                        var ini2 = DeckOpsIni.Resolve(obp2);
                        if (obp2 != null && ini2 != null)
                        {
                            string keepVariant = obp2._loadoutVariant;
                            obp2._loadoutVariant = __state.MirrorVariant;              // 骗原版那套查表按源变体走
                            DeckOpsRearm.HideSubModelsFromIni(ini2, obp2);
                            obp2._loadoutVariant = keepVariant;
                            FlightDeckOpsDebug.Diag("FlightDeckOps: " + entry.DisplayName
                                + " 合成空机：子模型隐藏清单照抄 " + __state.MirrorVariant);
                        }
                    }
                    catch (Exception ex2) { FlightDeckOpsDebug.Diag("FlightDeckOps: 合成空机的子模型隐藏失败: " + ex2.Message); }
                }
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: EmptyLoadout Postfix 异常: " + e);
            }
        }

        /// <summary>
        /// 出库油量：**机库整备单出库的（<paramref name="hangarPrepped"/>＝带挂载上来那条）直接满油**，
        /// 其余按 `cfg.SpawnFuelFraction` 压低（原版默认满油）。
        ///
        /// 用户 2026-10-13："机库内整备应该包括加油" —— 机库那条 整备＝挂载＋加油，
        /// 整备好出来的飞机是**能直接用的**；甲板图那颗快速出库（空机、25% 油）才需要在甲板加油区补油。
        /// （整备时长不变，还是只算挂载那部分 —— 用户同一条："只加满油，时间不变"。）
        /// </summary>
        private static void ApplySpawnFuel(DeckOpsAircraft entry, ObjectBase obj, bool hangarPrepped)
        {
            try
            {
                var cfg = FlightDeckOpsConfig.Loaded;
                float frac = hangarPrepped
                    ? 1f                                                                     // 机库整备：满油
                    : (cfg != null ? UnityEngine.Mathf.Clamp01(cfg.SpawnFuelFraction) : 0.25f);

                // **直升机也认**（用户 2026-10-11："直升机读取油量失败"）：统一走 `DeckOpsFuel` 的取值/写回
                //（写回时会把 `RangeInKm` 一起改 —— 原版 `OnUpdate` 每帧用 `RangeInKm` 反推 `_currentFuelMass`）。
                float cur, max;
                if (obj == null || !DeckOpsFuel.TryGet(obj, out cur, out max)) return;

                DeckOpsFuel.SetOil(obj, max * frac);

                FlightDeckOpsDebug.Diag("FlightDeckOps: " + entry.DisplayName
                    + (hangarPrepped ? " 机库整备出库：满油" : " 出库油量 " + frac.ToString("P0"))
                    + "（" + (max * frac).ToString("0") + "kg）");
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: ApplySpawnFuel 异常: " + e.Message);
            }
        }

        /// <summary>
        /// 出库那一刻取快照：Empty 藏了哪些模型、干净的 maxFuel/maxRange 是多少。
        /// 整备补挂载时要靠它回滚（详见 DeckOpsRearm）。
        /// </summary>
        private static void TakeSnapshot(DeckOpsAircraft entry, ObjectBase obj)
        {
            try
            {
                var obp = obj._obp;
                if (obp == null) return;

                entry.EmptyHiddenModels.Clear();
                if (obp._subModelsToHide != null) entry.EmptyHiddenModels.AddRange(obp._subModelsToHide);

                if (obj is Aircraft ac && ac.Ap != null)
                {
                    entry.SnapDefaultMaxFuel = ac.Ap._defaultMaxFuel;
                    entry.SnapDefaultMaxRangeInKm = ac.Ap._defaultMaxRangeInKm;
                }
                entry.SnapTaken = true;

                // 日志里的 maxFuel/maxRange：**用统一取值**打（直升机走 `_hp`）—— 以前直升机只会打成 0
                //（用户 2026-10-11："直升机读取油量失败"）；快照字段本身仍只对固定翼有意义（整备换挂载回滚）。
                float curS, maxS;
                DeckOpsFuel.TryGet(obj, out curS, out maxS);
                FlightDeckOpsDebug.Diag("FlightDeckOps: 快照 " + entry.DisplayName
                    + " 隐藏模型=" + entry.EmptyHiddenModels.Count
                    + " maxFuel=" + maxS.ToString("0.#")
                    + " maxRange=" + (entry.SnapDefaultMaxRangeInKm > 0.1f
                        ? entry.SnapDefaultMaxRangeInKm.ToString("0.#") : obj.RangeInKm.Value.ToString("0.#")));
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: TakeSnapshot 异常: " + e.Message);
            }
        }

        /// <summary>
        /// 找名为 `Empty` 的空机挂载下标；**没有就返回 -1**（调用方改用
        /// <see cref="MakeWeaponlessEmpty"/> 合成的"不携带武器"的空机）。
        /// </summary>
        internal static int FindEmptyLoadoutIndex(VehicleTypeOnBoard vt)
        {
            if (vt == null || vt._loadouts == null) return -1;
            for (int i = 0; i < vt._loadouts.Count; i++)
            {
                var l = vt._loadouts[i];
                if (l != null && string.Equals(l.Name, "Empty", StringComparison.OrdinalIgnoreCase)) return i;
            }
            return -1;
        }

        /// <summary>
        /// 机型**没有 `Empty` 挂载**时的兜底：合成一个"**不携带武器**的空机"（用户 2026-10-14：
        /// "没有 empty 挂载时，返回为不携带武器的 Default"——以前是退回**真正的 Default**，那是带武器的）。
        ///
        /// 做法：拷一份 `Default`（没有就先拿第一个挂载）**把名字改成 `Empty`** —— 原版
        /// `ObjectBaseLoader.LoadWeaponSystems` 见到 `_loadoutVariant == "Empty"` 就只做
        /// "藏子模型 + 记油耗/额外质量"、**一把武器都不生成**（`ObjectBaseLoader.cs:2148`），
        /// 所以哪怕 ini 里没有 `WeaponSystemNEmpty` 段，也能得到干净的空机。
        /// 拷贝而不是新建，是为了留住整备时长/弹药点数等账目字段。
        /// </summary>
        private static Loadout MakeWeaponlessEmpty(VehicleTypeOnBoard vt, out string mirrorVariant)
        {
            mirrorVariant = "";
            try
            {
                Loadout src = null;
                if (vt != null && vt._loadouts != null)
                {
                    for (int i = 0; i < vt._loadouts.Count && src == null; i++)
                    {
                        var l = vt._loadouts[i];
                        if (l != null && string.Equals(l.Name, "Default", StringComparison.OrdinalIgnoreCase)) src = l;
                    }
                    if (src == null && vt._loadouts.Count > 0) src = vt._loadouts[0];
                }
                var made = src != null ? new Loadout(src) : new Loadout("Empty");
                made.Name = "Empty";        // ★ 关键：名字决定原版走"不生成武器"那一支
                // 子模型的隐藏清单得按**拷来的那个变体**再藏一遍（这类机型没有 `Empty_SubModelsToHide`，
                // 只有 `Default_SubModelsToHide` —— 见 SwapState.MirrorVariant 的注释）
                mirrorVariant = src != null ? (src.Name ?? "") : "";
                FlightDeckOpsDebug.Diag("FlightDeckOps: " + (vt != null ? vt._fileName : "?")
                    + " 没有 Empty 挂载 → 合成空机（不携带武器，模板=" + (src != null ? src.Name : "新建")
                    + "，隐藏清单照抄=" + (mirrorVariant.Length > 0 ? mirrorVariant : "无") + "）");
                return made;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: 合成空机挂载失败: " + e.Message);
                return null;
            }
        }
    }

    /// <summary>
    /// **出库调度（mod 自己发机）**——用户 2026-10-10 定："飞机生成时间 mod 要接管"。
    ///
    /// 原版那条 `PendingLaunchTask → HandlePendingLaunchTask` 链，除了 `_spawnInterval` 之外还压着
    /// **整备准备时间（`Loadout._readyUpDuration × 架数`）/ 甲板位 / 地勤人数** 三道门（`FlightDeckTimingsMode`
    /// 非 Cheater 时才校验）。实战里第一架能拖十几分钟 —— 用户日志：`42:16` 下单、`57:22` 才出来，
    /// 跟 mod 的 30 s 出库 CD 完全不是一个节奏。
    ///
    /// 所以 mod 干脆自己发：
    ///   · `createLaunchTask` 时记下这一单，并**把原版那条 pending 任务作废**（`LaunchCount = 0` →
    ///     `IsFinished` 为真 → 原版自己收走它，不会再生一架）；
    ///   · 由本类 `Tick()` 按"下单 → `SpawnCooldown` 秒 → 第 1 架；同单内每 3 s 一架"发；
    ///   · 生成本身仍走原版唯一入口 `FlightDeck.launchVehicle(...)`，
    ///     后面的「空机出库 / 分位 / mod 驱动上梯」照旧由各自补丁接（`getObjectToLaunch`、`Spawn.onEnter`…）。
    /// 面板指定的升降机通过 <see cref="PreferredElevator"/> 传进来（原版那套"临时锁别的梯"就不用了）。
    /// </summary>
    internal static class DeckOpsLaunchScheduler
    {
        private const float IntraBatchGap = 3f;


        private sealed class Order
        {
            public FlightDeck Deck;
            public int VehicleIndex, LoadoutIndex, SquadronIndex, CallsignIndex;
            public int Left;                        // 这一单还剩几架没发
            public UnitFormation Formation;
            public LaunchTaskParameters Ltp;
            public bool MultipleLaunch;
            public double DueAt;                    // 下一架什么时候可以发（任务时间）
            public string PreferElevator = "";
            public bool KeepLoadout;                // 带挂载出库（机库整备好的飞机原样升上来）

            /// <summary>
            /// **AI 船专用**：这一单对应的**原版 pending 任务**（用户 2026-10-13）。
            /// AI 的派机计数看的是 `FlightDeck.FlightDeckTasks` 里 `_ltp._missionType` 匹配的条目
            /// （`AI.cs:1078/1149/1187/1303`）—— 我们若立刻把它作废（面板那条路），AI 会以为"还没下过单"、
            /// 每 10 s 再下一遍 ⇒ 一架变好几架。所以**把它钉在 `HandleAwaitSpawnTask`**
            /// （`launchAllowed=false`，见 `PendingLaunchTask.cs:99-101` 的转移条件），
            /// 让 AI 数得到它；等 mod 真把这架生成出来后再放行/收走，计数与架次就与"我们生成的那一架"一一对应。
            /// </summary>
            public PendingLaunchTask PinnedTask;

            /// <summary>
            /// **下单时算好的"分发表"**（用户 2026-10-13）：`段名 → 还欠几架`（"" = 没定、现场挑的那部分）。
            ///
            /// ⚠ 记的是**每台梯的额度**、不是"第几架去哪个梯"（用户当天澄清："我是让你让**多个升降机**能同时
            /// 出库，不是让你**一个升降机同时生成两架飞机**"）：一单里的飞机彼此等价，只要**哪台梯还有额度、
            /// 当下接得下、又没有别的飞机正往它滑**就先发它 ⇒ **多台梯可以并行**，
            /// 而同一台梯上仍是一架一架来（`RidersBoarding` 那道闸）。
            /// </summary>
            public readonly Dictionary<string, int> PlanQuota = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            /// <summary>键的稳定顺序（按梯声明顺序），`PickElevator` 按它扫。</summary>
            public readonly List<string> PlanOrder = new List<string>();
        }

        private static readonly List<Order> Orders = new List<Order>();

        /// <summary>面板下单前设一次：这一单优先用哪台升降机（段名）。</summary>
        public static string PreferredElevator = "";

        /// <summary>
        /// 面板下单前设一次：这一单**带着挂载出库**（机库里整备好的飞机原样升上来，不做空机替换）。
        /// 由 <see cref="Enqueue"/> 消费后自动清零。
        /// </summary>
        public static bool NextOrderKeepLoadout;

        /// <summary>
        /// 面板下单前设一次：这次 `createLaunchTask` 是面板发的「**整备**」单（`allowLaunch=false`）。
        /// 用来把"面板的整备单"和"原版 AI 的 `allowLaunch=false` 预备单"区分开
        /// （AI 的那些仍要截断）。由 <see cref="DeckOpsLaunch_CooldownPatch"/> 消费后清零。
        /// </summary>
        public static bool ModReadyOrder;

        /// <summary>
        /// 面板下单前设一次：这条「整备」单的**整备总时长（游戏秒，本机口径）**——
        /// 登记进 <see cref="DeckOpsPrepared"/>，倒计时由 mod 自己按游戏时间推进
        /// （原版那条 `HandleReadyUpTask` 在 Cheater / 测试工具下会被直接跳过，不能指望它计时）。
        /// </summary>
        public static float NextReadySeconds;

        /// <summary>
        /// 这次 `createLaunchTask` 是不是**我们自己**（面板）发起的。
        /// 用户 2026-10-10：**只有玩家在面板上下的单才执行空中行动**，原版那套自动排的（AI 的 CAP/巡逻等）
        /// 一律截断——见 `DeckOpsLaunch_CooldownPatch` 里的拦截 + 弹药回滚。
        /// </summary>
        public static bool ModOrder;

        /// <summary>
        /// 拦截一单"不是 mod 发起的"出库：把原版那条 pending 任务作废（原版就不会执行）
        /// 并把 `createLaunchTask` 已经扣掉的弹药/油料额度**补回来**。
        /// </summary>
        public static void CancelVanillaOrder(FlightDeck deck, PendingLaunchTask task, string why)
        {
            try
            {
                if (deck == null || task == null) return;
                int count = task.LaunchCount;
                task.LaunchCount = 0;                      // 作废 → IsFinished → 原版自己收走
                RefundAmmo(deck, task, count);
                FlightDeckOpsDebug.Info("FlightDeckOps: 已截断原版空中行动（" + why + "，"
                    + count + " 架，弹药已退回）—— 只有 mod 面板下单的才执行");
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: 截断原版出库异常: " + e.Message);
            }
        }

        private static void RefundAmmo(FlightDeck deck, PendingLaunchTask task, int count)
        {
            try
            {
                if (count <= 0) return;
                var vt = (deck._vehiclesOnBoard != null && task._vehicleIndex >= 0
                          && task._vehicleIndex < deck._vehiclesOnBoard.Count)
                       ? deck._vehiclesOnBoard[task._vehicleIndex] : null;
                var lo = (vt != null && vt._loadouts != null && task._loadoutIndex >= 0
                          && task._loadoutIndex < vt._loadouts.Count) ? vt._loadouts[task._loadoutIndex] : null;
                if (lo == null) return;
                deck._currentAmmo += lo._ammoPoints * count;
                var acc = deck._accountableAmmunition;
                if (acc != null && lo._accountableAmmunition != null)
                    foreach (var kv in lo._accountableAmmunition)
                        if (acc.ContainsKey(kv.Key)) acc[kv.Key] += kv.Value * count;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 退回弹药异常（忽略）: " + e.Message);
            }
        }

        public static void Enqueue(FlightDeck deck, PendingLaunchTask task, bool pinVanillaTask = false)
        {
            try
            {
                if (deck == null || task == null) return;
                float cd = deck._spawnInterval > 0.2f ? deck._spawnInterval : 0.5f;
                int count = Mathf.Max(1, task.LaunchCount);
                var ord = new Order
                {
                    Deck = deck,
                    VehicleIndex = task._vehicleIndex, LoadoutIndex = task._loadoutIndex,
                    SquadronIndex = task._squadronIndex, CallsignIndex = task._callsignIndex,
                    Left = count, Formation = task._formation, Ltp = task._ltp,
                    MultipleLaunch = task.multipleLaunch,
                    // AI 船（`pinVanillaTask`）：**不套 mod 的出库 CD** —— 节奏改成"原版那条单子在机库里
                    // 整备完就发"（机位/地勤/整备时长三条闸全由原版按 `DeckParkSlots`/`GroundCrewCount`/
                    // `_readyUpDuration` 把关，见 `Tick` 里的 `PrepDone`）。用户 2026-10-14：
                    // "把机库整备占用和地勤数读取原版的参数，并且下单后就在机库整备。
                    //   出库和前往起飞位则使用 mod 的。"
                    DueAt = GameTime.missionElapsedTime + (pinVanillaTask ? 0f : cd),
                    PreferElevator = PreferredElevator ?? "",
                    KeepLoadout = NextOrderKeepLoadout
                };
                Orders.Add(ord);
                PreferredElevator = "";
                NextOrderKeepLoadout = false;      // 单次有效
                if (pinVanillaTask)
                {
                    // AI 船：**不作废**原版那条 pending 任务，而是把它钉在 AwaitSpawn
                    // （`launchAllowed=false`）—— AI 的派机计数靠 `FlightDeckTasks` 里任务数，
                    // 一作废它就会不停重下单。等 mod 生成完这一架再放行收走（见 `Spawn`）。
                    ord.PinnedTask = task;
                    try { task.launchAllowed = false; } catch { /* 忽略 */ }
                }
                else
                {
                    task.LaunchCount = 0;      // ← 作废原版那条 pending 任务（原版就不会自己发机了）
                }
                BuildPlan(ord);
                FlightDeckOpsDebug.Info("FlightDeckOps: " + DeckOpsUiText.Fill("MsgOpQueued",
                    "出库由本系统调度：共 ${N} 架，第一架 ${T} 秒后，各升降机并行、同一升降机依次出库",
                    "launch scheduled by mod: ${N} aircraft, first in ${T}s (then parallel across elevators, one at a time per elevator)",
                    "N", count.ToString(), "T", cd.ToString("0.#")));
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejOrderEx",
                    "出库调度失败：${Msg}", "launch scheduling failed: ${Msg}", "Msg", e.Message));
            }
        }

        /// <summary>
        /// **从一条"整备好"的 pending 单子里划走 `count` 架，带挂载交给调度器**（用户 2026-10-12）。
        /// ⚠ **不动机库数量**：那几架在「整备」下单时就已经扣过了（见 <see cref="DeckOpsPrepared"/>）。
        /// </summary>
        public static void EnqueuePrepared(FlightDeck deck, PendingLaunchTask task, int count, string preferElevator)
        {
            if (DequeuePreparedOrder(deck, task, count, preferElevator))
                task.LaunchCount = Mathf.Max(0, task.LaunchCount - count);   // 划走这 count 架
        }

        /// <summary>
        /// **把这艘舰还在 mod 出库队列里的飞机登记进原版的特遣舰队状态表**（用户 2026-10-17）。
        ///
        /// 背景（反编译 `MissionDebriefViewModel.CalculateEndMissionData` / `ObjectBase.setDestroyedFlag`）：
        /// 原版结算时只数两样东西 —— 机库里 `VehicleTypeOnBoard.Numbers`，以及
        /// `FlightDeckTasks` 里的 `PendingLaunchTask.LaunchCount`。
        /// 而 mod 的出库调度在玩家舰上会**把那条 pending 任务作废**（`LaunchCount = 0`，见 `Enqueue`），
        /// 队列里的架次只存在 mod 的 `Orders` 里 ⇒ 关卡结束时它们**整批消失**：
        /// 存活结算少算、航母被击沉时也不计入损失（任务的飞机数量对不上）。
        ///
        /// 这里按原版同一入口 `Taskforce.RegisterNotLaunchedVehicle` 补回去：
        ///   · `useTmpList = true` → 关卡结束的"存活/未出动"状态表（`CalculateEndMissionData` 用）；
        ///   · `destroyed = true, useTmpList = false` → 航母被摧毁时的损失表（`setDestroyedFlag` 用）。
        ///
        /// ⚠ **AI 船的单子不补**（`Order.PinnedTask != null`）：那条原版 pending 任务没被作废，
        ///   原版自己就会数它，补了会重复。
        /// </summary>
        public static void RegisterOutstanding(FlightDeck deck, bool useTmpList, bool destroyed)
        {
            try
            {
                if (deck == null || deck._baseObject == null) return;
                var tf = deck._baseObject._taskforce;
                if (tf == null) return;
                var list = deck._vehiclesOnBoard;
                if (list == null || list.Count == 0) return;
                int added = 0;
                for (int i = 0; i < Orders.Count; i++)
                {
                    var o = Orders[i];
                    if (o == null || !ReferenceEquals(o.Deck, deck) || o.Left <= 0) continue;
                    if (o.PinnedTask != null) continue;                    // AI 单：原版 pending 任务还数着
                    if (o.VehicleIndex < 0 || o.VehicleIndex >= list.Count) continue;
                    var vt = list[o.VehicleIndex];
                    if (vt == null) continue;
                    tf.RegisterNotLaunchedVehicle(useTmpList, vt, o.Left, deck._baseObject.Nation.Value, destroyed);
                    added += o.Left;
                }
                if (added > 0)
                    FlightDeckOpsDebug.Info("FlightDeckOps: [结算] " + (destroyed ? "补登损失" : "补登未出动")
                        + " " + added + " 架（舰 "
                        + (deck._baseObject != null ? deck._baseObject.getUIDAndName() : "?") + "，出库队列）");
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: [结算] 登记出库队列异常: " + e.Message);
            }
        }

        /// <summary>把**这台特遣舰队**名下、有未出动单子的舰登记一遍（关卡结束时用；
        /// 已摧毁/失能的舰跳过，它们走 `setDestroyedFlag` 的 destroyed 分支）。</summary>
        public static void RegisterAllOutstanding(Taskforce tf)
        {
            if (tf == null) return;
            var decks = new List<FlightDeck>();
            for (int i = 0; i < Orders.Count; i++)
            {
                var o = Orders[i];
                if (o == null || o.Left <= 0 || o.Deck == null) continue;
                var ob = o.Deck._baseObject;
                if (ob == null || !ReferenceEquals(ob._taskforce, tf)) continue;
                if (decks.Contains(o.Deck)) continue;
                decks.Add(o.Deck);
            }
            for (int i = 0; i < decks.Count; i++)
            {
                var deck = decks[i];
                var ob = deck._baseObject;
                if (ob == null || ob.IsDestroyed || ob.Disabled) continue;   // 损失由 setDestroyedFlag 分支记
                RegisterOutstanding(deck, useTmpList: true, destroyed: false);
            }
        }

        /// <summary>
        /// 只**建单**（不动机库数量、也不动 <paramref name="proto"/> 的 LaunchCount —— 由调用方扣）。
        /// 用 <paramref name="proto"/> 的机型/中队/挂载/呼号/编队/参数 当模板。
        /// 返回值＝是否真的建了单。
        /// </summary>
        private static bool DequeuePreparedOrder(FlightDeck deck, PendingLaunchTask proto, int count, string preferElevator)
        {
            try
            {
                if (deck == null || proto == null || count <= 0) return false;
                float cd = deck._spawnInterval > 0.2f ? deck._spawnInterval : 0.5f;
                var ord = new Order
                {
                    Deck = deck,
                    VehicleIndex = proto._vehicleIndex, LoadoutIndex = proto._loadoutIndex,
                    SquadronIndex = proto._squadronIndex, CallsignIndex = proto._callsignIndex,
                    Left = count, Formation = proto._formation, Ltp = proto._ltp,
                    MultipleLaunch = count > 1,
                    DueAt = GameTime.missionElapsedTime + cd,
                    PreferElevator = preferElevator ?? "",
                    KeepLoadout = true                      // ★ 带着整备的挂载升上来
                };
                Orders.Add(ord);
                BuildPlan(ord);
                FlightDeckOpsDebug.Info("FlightDeckOps: " + DeckOpsUiText.Fill("MsgPreparedLaunch",
                    "带挂载出库 ${N} 架，机库已完成整备，不重复扣除数量",
                    "launching ${N} prepared aircraft with loadout (count already deducted)",
                    "N", count.ToString()));
                return true;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: 带挂载出库异常: " + e.Message);
                return false;
            }
        }

        /// <summary>
        /// 「出库」时**优先吃掉机库里整备好的单子**（带挂载、不重复扣数量），最多 <paramref name="need"/> 架。
        /// 返回实际吃掉几架；剩下的由调用方按原流程发空机。
        /// 匹配条件：同机型、同中队、是 mod 登记的整备单、还没翻"允许起飞"的牌。
        /// </summary>
        public static int LaunchPrepared(FlightDeck deck, int vehicleIndex, int squadronIndex, int need, string preferElevator)
        {
            int taken = 0;
            try
            {
                if (deck == null || need <= 0) return 0;
                var tasks = deck.FlightDeckTasks;
                if (tasks == null) return 0;
                var hits = new List<PendingLaunchTask>();
                for (int i = 0; i < tasks.Count; i++)
                {
                    var t = tasks[i] as PendingLaunchTask;
                    if (t == null || t.LaunchCount <= 0) continue;
                    if (!DeckOpsPrepared.IsPrepared(deck, t)) continue;
                    if (t.launchAllowed) continue;                 // 翻过牌的交给 ScanFlipped 收
                    // ★ **只发"整备已经做完"的**（用户 2026-10-12："一架整备好、一架还在整备时点出库，
                    //   会等待还在整备的飞机"）—— 读条没走完的那几架**不**并进这一单，留到下次出库。
                    //   整备进度看 **mod 自己的倒计时**（原版那条会被 Cheater/测试工具直接跳过）。
                    if (DeckOpsPrepared.Remaining(deck, t) > 0f) continue;
                    if (t._vehicleIndex != vehicleIndex || t._squadronIndex != squadronIndex) continue;
                    hits.Add(t);
                }
                // 先算这一趟总共要发几架
                int plan = 0;
                for (int i = 0; i < hits.Count && plan < need; i++)
                    plan += Mathf.Min(need - plan, Mathf.Max(0, hits[i].LaunchCount));
                if (plan <= 0) return 0;

                // ★ **同一套（机型/中队/挂载/呼号）就合成一单**（用户 2026-10-13 报："甲板图 4 架能两台梯
                //   各坐 2 架，机库版却一台只坐一架"）—— 甲板图那条本来就是一单多架，走调度器的"一架一架发"，
                //   升降机才会把后续架次并到同一台；机库版以前是"一条整备单建一单"，一次出 4 架变 4 张单，
                //   各单各自选梯 ⇒ 一台梯一架。合成一单后两条路行为一致。
                bool same = true;
                for (int i = 1; i < hits.Count; i++)
                    if (hits[i]._vehicleIndex != hits[0]._vehicleIndex || hits[i]._squadronIndex != hits[0]._squadronIndex
                        || hits[i]._loadoutIndex != hits[0]._loadoutIndex || hits[i]._callsignIndex != hits[0]._callsignIndex)
                    { same = false; break; }

                if (same)
                {
                    if (DequeuePreparedOrder(deck, hits[0], plan, preferElevator))
                    {
                        int left = plan;
                        for (int i = 0; i < hits.Count && left > 0; i++)
                        {
                            int k = Mathf.Min(left, Mathf.Max(0, hits[i].LaunchCount));
                            hits[i].LaunchCount = Mathf.Max(0, hits[i].LaunchCount - k);
                            left -= k;
                        }
                        taken = plan;
                    }
                }
                else
                {
                    // 挂载/呼号不一样 → 只能各建一单（这时本来也不该并到一台梯上）
                    for (int i = 0; i < hits.Count && taken < need; i++)
                    {
                        int k = Mathf.Min(need - taken, Mathf.Max(0, hits[i].LaunchCount));
                        if (k <= 0) continue;
                        if (!DequeuePreparedOrder(deck, hits[i], k, preferElevator)) continue;
                        hits[i].LaunchCount = Mathf.Max(0, hits[i].LaunchCount - k);
                        taken += k;
                    }
                }
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 优先发整备机异常: " + e.Message); }
            return taken;
        }

        /// <summary>
        /// 兜底：整备单在任务列表里被点了原版那颗 **「Launch」（允许起飞）** 按钮
        /// （`HandleAwaitSpawnTask.onEnter` 加的，走 `AllowLaunchFunc` → `launchAllowed=true`）时，
        /// 原版会去 `launchVehicle` 但被 mod 的补丁挡下（飞机会凭空消失）。
        /// 这里把这种单子**接过来**：整条交给调度器（带挂载），再把原版单子划空。
        /// </summary>
        private static void ScanFlippedPrepared()
        {
            try
            {
                // ⚠ 不能用 `FlightDeckOpsRuntime.Snapshot()` 反推甲板 —— 整备单可能下在任何飞机生成之前
                //   （那时快照是空的）。所以走"登记过整备单的甲板"这份名单。
                var decks = DeckOpsPrepared.PreparedDecks;
                if (decks == null || decks.Count == 0) return;
                for (int i = 0; i < decks.Count; i++)
                {
                    var deck = decks[i];
                    DeckOpsPrepared.Prune(deck);
                    var tasks = deck.FlightDeckTasks;
                    if (tasks == null) continue;
                    for (int j = tasks.Count - 1; j >= 0; j--)
                    {
                        var t = tasks[j] as PendingLaunchTask;
                        if (t == null || t.LaunchCount <= 0) continue;
                        if (!t.launchAllowed) continue;
                        if (!DeckOpsPrepared.IsPrepared(deck, t)) continue;
                        if (DeckOpsPrepared.Remaining(deck, t) > 0f) continue;   // 整备还没做完 → 先别发
                        EnqueuePrepared(deck, t, t.LaunchCount, "");
                    }
                }
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 整备单接管异常: " + e.Message); }
        }

        /// <summary>
        /// 两次**发机**之间的全局最小间隔（秒，任务时间）。为什么要它（用户 2026-10-13："可以稍微给一点点
        /// 间隔避免同时判定"）：机库进程表一次出库可能**同时**建出好几单（一条整备单建一单），
        /// 同一帧里逐单选梯时，上一架"目标是哪台梯"还没落定 ⇒ 几架会各挑各的（利用率上不去）。
        /// 隔开一点点，后一架就能看见前一架占的是哪台梯，从而**优先往同一台还有空位的梯上塞**。
        /// </summary>
        private const float GlobalSpawnGap = 0.5f;
        private static double _nextSpawnAt;

        /// <summary>每帧由 Driver 调：到点就发下一架（生成本身走原版 launchVehicle）。</summary>
        public static void Tick()
        {
            try { ScanFlippedPrepared(); } catch { /* 忽略 */ }
            if (Orders.Count == 0) return;
            if (GameTime.missionElapsedTime < _nextSpawnAt) return;    // 全局错开一点点（见 GlobalSpawnGap）
            for (int i = Orders.Count - 1; i >= 0; i--)
            {
                var o = Orders[i];
                try
                {
                    if (o.Deck == null || !DeckOpsRegistry.IsEnabled(o.Deck)) { Orders.RemoveAt(i); continue; }
                    // AI 船：原版 `PatrolZone` 那几处会自己把 `launchAllowed` 打开（预备 CAP 放行），
                    // 一打开这条被钉住的任务就会走完 `spawn` 那格、从 `FlightDeckTasks` 里消失 ⇒ AI 又重复下单。
                    // 所以在生成之前**每帧重新钉住**（生成时 `Spawn` 会自己放行）。
                    if (o.PinnedTask != null)
                    {
                        try { if (o.PinnedTask.launchAllowed) o.PinnedTask.launchAllowed = false; } catch { /* 忽略 */ }
                        // mod 自己计时过整备的单子：到点就发，不等原版状态机。
                        if (DeckOpsPrepared.IsPrepared(o.Deck, o.PinnedTask))
                        {
                            if (DeckOpsPrepared.Remaining(o.Deck, o.PinnedTask) > 0f) continue;
                        }
                        // AI 船：仍看原版"机位 → 地勤 → 整备"三道闸。
                        else if (!PrepDone(o.PinnedTask)) continue;
                    }
                    if (GameTime.missionElapsedTime < o.DueAt) continue;

                    var el = PickElevator(o);
                    if (el == null) continue;                      // 没有空闲存放位 → 等（下帧再试）

                    // ★ 还要确认"**这个机型**真能占到一位"（机型白名单 / 单双点互斥都算）。
                    //   只看 `FreeSlotCount`（槽空不空）不够 —— 否则发了机、`Spawn` 里 `TryAssign` 失败，
                    //   那架会被 `VanillaFallback` 交回原版、**摆在同一个生成点** → 几架重叠
                    //   （用户 2026-10-11："升降机没带着飞机走，而且三架飞机全重叠了"）。
                    try
                    {
                        string vtIni = "";
                        var vt = (o.Deck._vehiclesOnBoard != null && o.VehicleIndex >= 0
                                  && o.VehicleIndex < o.Deck._vehiclesOnBoard.Count)
                                 ? o.Deck._vehiclesOnBoard[o.VehicleIndex] : null;
                        if (vt != null) vtIni = vt._fileName;
                        if (!DeckOpsElevatorMulti.CanAssignFor(o.Deck, el, vtIni)) continue;
                    }
                    catch { /* 探测失败就照旧往下走 */ }

                    // **一台梯同一时刻只放一架在往位子上开**（用户 2026-10-13 澄清："我是让你让**多个升降机**
                    // 能同时出库，不是让你**一个升降机同时生成两架飞机**"）——
                    // 并行发生在**梯之间**（计划里排到另一台空闲梯的架次立刻发），
                    // 同一台梯上的第 2 架要等前一架停稳再来（`MoreRidersComing` 会让平台在下位等着它）。
                    if (RidersBoarding(o.Deck, el) >= 1) continue;

                    // 平台先下放、舱门先开（Spawn.onEnter 里也会调，幂等）
                    if (!DeckOpsElevatorOps.CanBoard(el)) { DeckOpsElevatorOps.BeginEmbark(el); continue; }

                    Spawn(o, el);
                    _nextSpawnAt = GameTime.missionElapsedTime + GlobalSpawnGap;   // 下一架隔开一点点再判
                    o.Left--;
                    // 分发表里扣掉这一架（用它那台梯的额度；"自动"那部分也扣，别让 ② 多算）
                    try
                    {
                        string k = el != null ? (el._sectionName ?? "") : "";
                        int q;
                        if (o.PlanQuota.TryGetValue(k, out q) && q > 0) o.PlanQuota[k] = q - 1;
                        else if (o.PlanQuota.TryGetValue("", out q) && q > 0) o.PlanQuota[""] = q - 1;
                    }
                    catch { /* 忽略 */ }
                    if (o.Left <= 0) Orders.RemoveAt(i);
                    else
                        // ★ **排队口径按"每台梯"而不是"每张单"**（用户 2026-10-13："我是让你让**多个升降机**
                        //   能同时出库，不是让你**一个升降机同时生成两架飞机**"）—— 发完一架只隔一点点就再试：
                        //   计划里下一架是**另一台空闲梯**的 → 立刻发出去（多台梯并行 ✔）；
                        //   还是**同一台梯**的 → 被上面 `RidersBoarding >= 1` 挡住，等前一架停稳再来 ✔。
                        o.DueAt = GameTime.missionElapsedTime + GlobalSpawnGap;
                }
                catch (Exception e)
                {
                    FlightDeckOpsDebug.Warn("FlightDeckOps: 出库调度异常（丢弃这一单）: " + e);
                    Orders.RemoveAt(i);
                }
            }
        }

        /// <summary>
        /// 还有没有"要来这台梯"的架次（升降机面板用它决定要不要留着平台等第二架）。
        /// mod 自己发机之后，原版那条 pending 任务已被作废，所以必须问这里，不能只看 `PendingLaunchTask`。
        ///
        /// ★ **还得"真分得到位置"才算要来**（用户 2026-10-11："当数量超过当前升降机的位数时，
        ///   无法生成第二架，所以升降机不上升因为有飞机没有上"）：一单 4 架、这台梯只能放 2 架
        ///   （或机型只能占 1 个位），剩下的架次在这台梯上**永远分不到位子**——
        ///   以前这里只看"单里还剩几架"，平台就一直等一架永远来不了的飞机 ⇒ **升降机永远不上升**。
        ///   现在：分不到位子的架次**不算"要来"**，平台关门升起；剩下的架次留在 mod 队列里
        ///   （`Tick` 每帧拿 `CanAssignFor` 试），等这台梯腾出空位再喂下一批。
        /// </summary>
        public static bool HasMoreFor(FlightDeck deck, Elevator el)
        {
            if (deck == null || el == null) return false;
            for (int i = 0; i < Orders.Count; i++)
            {
                var o = Orders[i];
                if (o == null || o.Deck != deck || o.Left <= 0) continue;
                if (!string.IsNullOrEmpty(o.PreferElevator)
                    && !string.Equals(o.PreferElevator, el._sectionName, StringComparison.OrdinalIgnoreCase)) continue;
                // ★ 有分发表时**只看这台梯自己还欠几架**（用户 2026-10-13）：别的梯的架次不会来这台梯，
                //   不然会出现"等一个永远不来的乘客"（平台在下位干等）。
                try
                {
                    int q;
                    if (o.PlanQuota.Count > 0
                        && o.PlanQuota.TryGetValue(el._sectionName ?? "", out q) && q <= 0) continue;
                }
                catch { /* 忽略 */ }
                if (!DeckOpsElevatorMulti.CanAssignFor(deck, el, AircraftIniOf(o))) continue;   // 这台梯接不下 → 别等
                return true;
            }
            return false;
        }

        /// <summary>
        /// AI 船的单子：原版那条 pending 任务**机库整备做完了吗**（状态机到了"等放行"那一格
        /// `HandleAwaitSpawnTask`）。机位（`DeckParkSlots`）、地勤（`GroundCrewCount`）、整备时长
        /// （`_readyUpDuration`，AI 还走 `ModifyDurationForAI` 的提前整备）三条闸**都是原版自己把关的**
        /// —— 用户 2026-10-14："把机库整备占用和地勤数读取原版的参数，并且下单后就在机库整备"。
        /// </summary>
        private static bool PrepDone(PendingLaunchTask t)
        {
            try
            {
                if (t == null) return true;
                var sm = t._stateMachine;
                return sm == null || sm.CurrentState is HandleAwaitSpawnTask;
            }
            catch { return true; }
        }

        /// <summary>这一单要的是哪个机型（判"这台梯接不接得下"要用它，见 `CanAssignFor`）。</summary>
        private static string AircraftIniOf(Order o)
        {
            try
            {
                var vt = (o != null && o.Deck != null && o.Deck._vehiclesOnBoard != null
                          && o.VehicleIndex >= 0 && o.VehicleIndex < o.Deck._vehiclesOnBoard.Count)
                         ? o.Deck._vehiclesOnBoard[o.VehicleIndex] : null;
                return vt != null ? vt._fileName : "";
            }
            catch { return ""; }
        }

        /// <summary>
        /// 本梯**已经在往自己的位子上开的**飞机有几架（`MovingToSlot` 且目标＝本梯）。
        /// `Tick` 用它限制"这一趟最多放几架同时滑过来"＝本梯的存放位数（见那里的说明）。
        /// </summary>
        private static int RidersBoarding(FlightDeck deck, Elevator el)
        {
            int n = 0;
            try
            {
                if (deck == null || el == null) return 0;
                var list = FlightDeckOpsRuntime.Snapshot();
                for (int i = 0; i < list.Count; i++)
                {
                    var a = list[i];
                    if (a == null || a.Deck != deck) continue;
                    if (a.Phase != DeckOpsPhase.MovingToSlot) continue;
                    if (string.Equals(a.ElevatorTargetSection, el._sectionName, StringComparison.OrdinalIgnoreCase)) n++;
                }
            }
            catch { /* 忽略 */ }
            return n;
        }

        /// <summary>
        /// **下单（点出库）那一刻就把"哪一架去哪个梯"算好**（用户 2026-10-13："由 mod 在下单出库时制作隐藏
        /// 分发表，这样等待时间过后就不用飞机自己挑"）。规则：
        ///   · 用户指定了梯 → 全用那台；
        ///   · 否则按**梯的顺序**依次填：每台按"这机型能占几个位"（`SlotLimitFor`：双点梯＝2、名单外/单点＝1）
        ///     填满再换下一台 ⇒ 4 架＝两台梯各 2 架；
        ///   · 梯不够/都接不了 → 剩下的留空（""）＝发机时现场再挑。
        /// 发机时若计划那台**当下接不了**（被占了/平台没就绪）也退回现场挑，**不硬等**。
        /// </summary>
        private static void BuildPlan(Order o)
        {
            try
            {
                if (o == null || o.Deck == null) return;
                o.PlanQuota.Clear();
                o.PlanOrder.Clear();
                if (o.Left <= 0) return;
                int left = o.Left;
                if (!string.IsNullOrEmpty(o.PreferElevator))
                {
                    o.PlanQuota[o.PreferElevator] = left; o.PlanOrder.Add(o.PreferElevator);
                    left = 0;
                }
                else
                {
                    var list = o.Deck._elevators;
                    string ini = AircraftIniOf(o);
                    if (list != null && list.Count > 0)
                        for (int i = 0; i < list.Count && left > 0; i++)
                        {
                            var el = list[i];
                            if (el == null || string.IsNullOrEmpty(el._sectionName)) continue;
                            if (!DeckOpsPointToggle.IsEnabled(o.Deck, el._sectionName)) continue;  // 面板关闭的梯不排
                            if (o.PlanQuota.ContainsKey(el._sectionName)) continue;
                            if (!DeckOpsElevatorMulti.CanAssignFor(o.Deck, el, ini)) continue;   // 这机型上不了这台梯
                            int take = Mathf.Min(left, DeckOpsElevatorMulti.SlotLimitFor(o.Deck, el, ini));
                            if (take <= 0) continue;
                            o.PlanQuota[el._sectionName] = take; o.PlanOrder.Add(el._sectionName);
                            left -= take;
                        }
                }
                if (left > 0) { o.PlanQuota[""] = left; o.PlanOrder.Add(""); }   // 梯不够 → 剩下的现场挑
                try
                {
                    var sb = new System.Text.StringBuilder();
                    for (int i = 0; i < o.PlanOrder.Count; i++)
                        sb.Append(i == 0 ? "" : ",").Append(string.IsNullOrEmpty(o.PlanOrder[i]) ? "(自动)" : o.PlanOrder[i])
                          .Append("×").Append(o.PlanQuota[o.PlanOrder[i]]);
                    FlightDeckOpsDebug.Diag("FlightDeckOps: 出库分发表 共 " + o.Left + " 架 → " + sb);
                }
                catch { /* 忽略 */ }
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 分发表异常: " + e.Message); }
        }

        /// <summary>按段名找梯。</summary>
        private static Elevator FindElevator(FlightDeck deck, string section)
        {
            try
            {
                var list = deck != null ? deck._elevators : null;
                if (list == null || string.IsNullOrEmpty(section)) return null;
                for (int i = 0; i < list.Count; i++)
                    if (list[i] != null && string.Equals(list[i]._sectionName, section, StringComparison.OrdinalIgnoreCase))
                        return list[i];
            }
            catch { /* 忽略 */ }
            return null;
        }

        private static Elevator PickElevator(Order o)
        {
            var list = o.Deck._elevators;
            if (list == null || list.Count == 0) return null;
            // ★ **面板指定了升降机就只认它**（用户 2026-10-11："我指定的升降机1两架，有一架从升降机2出来了"）——
            //   以前指定梯没空位时会**退回"随便挑一台有空位的"**，于是那架从别的梯冒出来。
            //   现在：指定梯没位就返回 null（＝这一单**等**，等它腾出来），绝不换梯。
            //
            // ★★ **"接下一趟"的门槛＝这台梯的机位一个都没被占用**（用户 2026-10-11：
            //   "修要升降机机位没被占用，而不是有空位（我需要全空了才接下一趟）"）——
            //   以前是 `FreeSlotCount > 0`（只要还剩一个空位就能接下一架），于是上一趟的飞机还停在平台上，
            //   下一趟就往上送。现在要求**全空**（`AllSlotsFree`）才开新一趟。
            //
            // ★★★ 但"全空"是**开新一趟（＝让平台下放去接）**的闸，**不是每一架**的闸
            //   （用户 2026-10-11 修："是让升降机只有在空位全部为空时才**下降**接飞机，
            //   而不是让升降机只有全部为空时才能**上飞机**（双点升降机在机库接上一架飞机就不接第二架了）"）。
            //   所以闸门统一走 `CanTakeAboard`：全空＝开新一趟；本趟还敞着口（平台在下位、门开着、
            //   正在等同梯后续机）＝只要**这个机型还分得到位子**就接着上。
            if (!string.IsNullOrEmpty(o.PreferElevator))
            {
                for (int i = 0; i < list.Count; i++)
                {
                    var el = list[i];
                    if (el != null && string.Equals(el._sectionName, o.PreferElevator, StringComparison.OrdinalIgnoreCase))
                        return CanTakeAboard(o.Deck, el, AircraftIniOf(o)) ? el : null;
                }
                return null;                                   // 连这台梯都没找到 → 等
            }
            string ini = AircraftIniOf(o);
            // ① **照下单时那张"每台梯还欠几架"的表发**（用户 2026-10-13）：飞机彼此等价，谁的额度没用完、
            //    当下接得下、又**没有别的飞机正往它滑**（同一台梯一架一架来）→ 就发它
            //    ⇒ **多台梯可以同时出库**（这正是用户要的"多个升降机能同时出库"）。
            try
            {
                for (int i = 0; i < o.PlanOrder.Count; i++)
                {
                    string key = o.PlanOrder[i];
                    int quota;
                    if (!o.PlanQuota.TryGetValue(key, out quota) || quota <= 0) continue;
                    if (string.IsNullOrEmpty(key)) continue;                 // "(自动)" 那部分交给 ②
                    var el = FindElevator(o.Deck, key);
                    if (el == null) continue;
                    if (RidersBoarding(o.Deck, el) >= 1) continue;            // 这台梯已经有飞机在滑 → 等它停稳
                    if (!CanTakeAboard(o.Deck, el, ini)) continue;            // 这台梯当下接不了 → 看下一台
                    return el;
                }
            }
            catch { /* 忽略 */ }

            // ② 现场挑：按序第一台能接的（分发表没覆盖到的架次走这里）
            for (int i = 0; i < list.Count; i++)
            {
                var el = list[i];
                if (el != null && CanTakeAboard(o.Deck, el, ini)) return el;
            }
            return null;
        }

        /// <summary>
        /// 这台梯现在能不能接这一架。两种情形之一即可（用户 2026-10-11）：
        ///   ① **开新一趟**：机位**全空** ⇒ 允许派一架让它**下放**去接（这就是"全空才下降"那道闸）；
        ///   ② **本趟还敞着口**：平台已下放到位、门还开着、这一趟没在收尾（`IsReceiving`），
        ///      且**这个机型还分得到位子**（白名单 / 单双点互斥都算，`CanAssignFor`）⇒ 接着上第 2 架。
        /// 情形 ② 是"双点升降机接第二架"的关键：第一架上位后机位不再全空，
        /// 若还按 ① 判就永远发不出第二架（用户报的那个 bug）。
        /// </summary>
        private static bool CanTakeAboard(FlightDeck deck, Elevator el, string aircraftIni)
        {
            // ★ 面板「开关升降机」关掉的梯不接收任何新出库/派入（用户 2026-10-19）。
            if (el != null && !DeckOpsPointToggle.IsEnabled(deck, el._sectionName)) return false;
            // ★ **AI 船**：有飞机要着舰、这台梯被它预定了 ⇒ **不允许生成**（用户 2026-10-14：
            //   "如果有飞机着舰时…并且不允许生成。注意！我说的是AI"）—— 否则新飞机正好挡住降落那架的升降机。
            //   玩家自己的船不做这条（玩家自己安排）。
            try
            {
                if (el != null && DeckOpsAi.IsAiDeck(deck)
                    && DeckOpsApproach.ReservedForLanding(deck, el._sectionName)) return false;
            }
            catch { /* 忽略 */ }

            if (AllSlotsFree(deck, el)) return true;                                  // ① 开新一趟
            // ② 本趟接着上：平台**已就绪**、或**正在为上机做准备**（下放中/开门中）——
            //    后者是用户 2026-10-13 报的那个问题：4 架一起出库时，第 2 架生成得太快，
            //    平台还没下放到位（`IsReceiving` 尚未成立）⇒ 以前它会被判"接不了"而**另挑一台梯**，
            //    结果一台梯只坐一架（E-2 那批就是同帧/相邻帧连发；F-18 那批隔了十几秒所以没事）。
            if ((DeckOpsElevatorOps.IsReceiving(el) || DeckOpsElevatorOps.Embarking(el))
                && DeckOpsElevatorMulti.CanAssignFor(deck, el, aircraftIni)) return true;
            return false;
        }

        /// <summary>
        /// 这台梯**一个占用都没有**（用户 2026-10-11："需要升降机机位没被占用…全空了才接下一趟"）。
        /// `FreeSlotCount` 在"梯上有主点模式的飞机"时会直接返回 0 ⇒ 这种情况也算**没空** ✔。
        /// </summary>
        private static bool AllSlotsFree(FlightDeck deck, Elevator el)
        {
            try
            {
                int slots = DeckOpsElevatorMulti.SlotCount(deck, el);
                if (slots <= 0) return false;
                return DeckOpsElevatorMulti.FreeSlotCount(deck, el) >= slots;
            }
            catch { return false; }
        }

        /// <summary>mod 自己发起的 `launchVehicle` 调用（唯一的放行牌，见 <see cref="DeckOpsLaunch_BlockVanillaSpawnPatch"/>）。</summary>
        public static bool Spawning;

        private static void Spawn(Order o, Elevator el)
        {
            var deck = o.Deck;
            var formation = o.Formation;                     // ref 参数：传副本，回写自己留着
            ObjectBase ob = null;
            Spawning = true;                                 // 放行牌：这次是我们自己发
            DeckOpsLaunch_EmptyLoadoutPatch.SpawnKeepLoadout = o.KeepLoadout;
            try
            {
                ob = deck.launchVehicle(el, o.VehicleIndex, o.LoadoutIndex, o.SquadronIndex, o.CallsignIndex,
                                        ref formation, o.MultipleLaunch, o.Ltp);
            }
            finally { Spawning = false; DeckOpsLaunch_EmptyLoadoutPatch.SpawnKeepLoadout = false; }
            o.Formation = formation;
            try { deck._lastSpawnTime = GameTime.missionElapsedTime; } catch { /* 忽略 */ }
            // AI 船：这一架已经真出来了 ⇒ **直接把那条被钉住的原版 pending 任务摘掉**
            // （`removeFlightDeckTask` 只是 `FlightDeckTasks.Remove`，**不退弹药/库存** —— 我们确实发了机）。
            //
            // ⚠ 不改成"放行让它自己走完最后一格"：那条路要 `HandlePendingLaunchTask.onUpdate` 找到
            //   可用升降机才 `LaunchCount--` 收尾，升降机正忙时任务会**一直挂在"等放行"那一格并占着机位**
            //   ⇒ 后面的 AI 单子拿不到机位就永远发不出去。直接摘掉 = 立刻释放机位 ✔。
            //   摘掉之后 AI 的派机计数会少一条，但飞机此刻已经存在（`AirStrike._attackAircraft` 里加了），
            //   与原版"生成即从任务表移除"的时序一致。
            if (o.PinnedTask != null)
            {
                try { if (o.Deck != null) o.Deck.removeFlightDeckTask(o.PinnedTask); } catch { /* 忽略 */ }
                o.PinnedTask = null;
            }
            FlightDeckOpsDebug.Info("FlightDeckOps: mod 调度出库"
                + (ob != null ? "：" + ob.getUIDAndName() : "（launchVehicle 返回 null）")
                + " → " + (el != null ? el._sectionName : "?")
                + "，本单还剩 " + Mathf.Max(0, o.Left - 1) + " 架");
        }
    }

    /// <summary>
    /// **彻底截断原版出库**（用户 2026-10-10："航母还是在执行空中行动 —— 请完全截断原版行为"）。
    ///
    /// `FlightDeck.launchVehicle` 是原版**唯一真正把飞机造出来摆到甲板上**的入口
    /// （`HandlePendingLaunchTask`、`createLaunchTask` 各条链最后都落到它）。
    /// 前两道闸门（拦 `createLaunchTask`、拦 `HandlePendingLaunchTask.onUpdate`）挡不住从**别的路径**
    /// 调进来的（AI / 巡逻任务 / 存档恢复…），所以这里做最后一道、也是最彻底的一道：
    /// **只有 mod 自己发起的调用放行**（`DeckOpsLaunchScheduler.Spawning`），其余一律返回 null。
    /// 降落/回收走 `createReturnTask` / `createRecoveryTask`，不经过这里，不受影响。
    /// </summary>
    [HarmonyPatch(typeof(FlightDeck), nameof(FlightDeck.launchVehicle))]
    internal static class DeckOpsLaunch_BlockVanillaSpawnPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(FlightDeck __instance, ref ObjectBase __result)
        {
            try
            {
                if (!DeckOpsRegistry.IsEnabled(__instance)) return true;   // 没启用 mod 的船照旧
                if (DeckOpsLaunchScheduler.Spawning) return true;          // mod 自己发的
                __result = null;
                FlightDeckOpsDebug.Info("FlightDeckOps: 截断原版出库 launchVehicle（非 mod 发起 → 忽略）");
                return false;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 截断 launchVehicle 异常（放行）: " + e.Message);
                return true;
            }
        }
    }

    /// <summary>
    /// 出库 CD / 调度入队：下单瞬间把 `_lastSpawnTime` 拨到现在，并把这一单交给
    /// <see cref="DeckOpsLaunchScheduler"/>（原版那条 pending 任务会被作废）。
    /// </summary>
    [HarmonyPatch(typeof(FlightDeck), nameof(FlightDeck.createLaunchTask))]
    internal static class DeckOpsLaunch_CooldownPatch
    {
        [HarmonyPostfix]
        private static void Postfix(FlightDeck __instance, PendingLaunchTask __result)
        {
            try
            {
                if (!DeckOpsRegistry.IsEnabled(__instance)) return;

                // ⚠ 2026-10-10 修：原来这里还要求 `profile.SpawnIntervalPatched` 为真，
                // 而那种情况只在"ini 里没写 SpawnInterval、由 mod 抬上去"时才成立；
                // ini 自己写了 `SpawnInterval=30` 时它恒为 false → 这条补丁不生效 →
                // `_lastSpawnTime` 仍是 -1000 → 原版一有单就**立刻生成**（用户报"没接管生成时间"）。
                // 现在只看"这艘船有没有节流值"，有就按下单时刻重新计时。
                __instance._lastSpawnTime = GameTime.missionElapsedTime;

                // 两个"单次有效"的标记先取走再判（无论哪条路都要清干净）
                bool modOrder = DeckOpsLaunchScheduler.ModOrder;
                bool modReady = DeckOpsLaunchScheduler.ModReadyOrder;
                float readySec = DeckOpsLaunchScheduler.NextReadySeconds;
                DeckOpsLaunchScheduler.ModOrder = false;
                DeckOpsLaunchScheduler.ModReadyOrder = false;
                DeckOpsLaunchScheduler.NextReadySeconds = 0f;

                if (__result == null)
                {
                    if (modReady) FlightDeckOpsDebug.Warn("FlightDeckOps: " + DeckOpsUiText.T("MsgRejReadyVanilla",
                        "整备单被游戏原生流程拒绝，可能弹药或容量不足", "ready-up order rejected by vanilla (ammo/capacity?)"));
                    return;
                }

                // ① 面板「出库」单 → 交给 mod 调度器（原版那条 pending 任务会被作废）
                if (modOrder) { DeckOpsLaunchScheduler.Enqueue(__instance, __result); return; }

                // ② 面板「整备」单（`allowLaunch=false`，用户 2026-10-12："整备=原版Ready（准备好待命，
                //    不升甲板）"）：放行给原版走准备流程（ReadyUp → AwaitSpawn 后停住），
                //    并登记成"已备好" —— 之后「出库」会优先把它带挂载发出去。
                //    ⚠ 必须用 `ModReadyOrder` 区分：**原版 AI 的 `allowLaunch=false` 预备单仍要截断**。
                if (modReady && !__result.launchAllowed)
                {
                    DeckOpsPrepared.Register(__instance, __result, readySec);
                    FlightDeckOpsDebug.Info("FlightDeckOps: 整备单已受理（准备好待命，不升甲板）—— "
                        + __result.LaunchCount + " 架，机型段=" + __result._vehicleIndex
                        + "，中队段=" + __result._squadronIndex
                        + "，整备时长 " + readySec.ToString("0") + "s（mod 自己按游戏时间计时）");
                    return;
                }

                // ③ **AI 船**（用户 2026-10-13："让 AI 也能操作 mod 改装的航母"）→ 不截断，
                //    把这条 AI 出的单**接进 mod 调度器**（保留 AI 自己选的挂载）。
                //    原版 AI 的派机最终都落在 `createLaunchTask`（`FlightDeck.cs:2211`），
                //    所以在这儿接住就覆盖了 CAP/拦截/打击/预警全部派机来源。
                if (DeckOpsAi.IsAiDeck(__instance))
                {
                    DeckOpsAi.RouteOrder(__instance, __result);
                    return;
                }

                // ④ 其余（玩家船上那些"不是 mod 面板发起"的，如 PatrolZone 的预备单）→ **截断**
                DeckOpsLaunchScheduler.CancelVanillaOrder(__instance, __result, "非 mod 面板发起");
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: 出库 CD Postfix 异常: " + e);
            }
        }
    }

    /// <summary>
    /// **同一单里的后续架次别等满出库 CD**（用户 2026-10-10 报"两架上梯卡住、升降机没动画"）。
    ///
    /// 30 s 的 CD 语义是"下单到**第一架**出来"，可原版每生成一架都会把 `_lastSpawnTime` 记成当前时刻
    /// （`HandlePendingLaunchTask.onUpdate` 里），于是同一单的第 2 架还要再等 30 s ——
    /// mod 那边"等第二架上齐再关门升起"就会让平台在下位干等半分钟，看着就是卡住 + 升降机不动。
    /// 这里：一单里还有没发完的（`LaunchCount &gt; 0`）→ 把下一架的等待压到 3 s。
    /// </summary>
    [HarmonyPatch(typeof(HandlePendingLaunchTask), nameof(HandlePendingLaunchTask.onUpdate))]
    internal static class DeckOpsLaunch_BatchSpacingPatch
    {
        private const float IntraBatchGap = 3f;

        /// <summary>一单的进度（用来分辨"第 1 架"和"同单后续架次"）。</summary>
        private sealed class Batch
        {
            public int LastCount = -1;
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PendingLaunchTask, Batch> Batches =
            new System.Runtime.CompilerServices.ConditionalWeakTable<PendingLaunchTask, Batch>();

        [HarmonyPostfix]
        private static void Postfix(HandlePendingLaunchTask __instance)
        {
            try
            {
                var task = FieldRef.Get<PendingLaunchTask>(__instance, "_launchTask");
                if (task == null) return;
                var deck = task._flightDeck;
                if (deck == null || !DeckOpsRegistry.IsEnabled(deck)) return;

                var b = Batches.GetOrCreateValue(task);
                if (b.LastCount < 0) b.LastCount = task.LaunchCount;

                // ⚠ 只有"这一帧刚生成了一架"才去压下一架的等待。
                //   上一版是"只要 LaunchCount>0 就每帧压" —— 于是下单那一刻（还没出第一架）就把倒计时清了，
                //   等于**把出库 CD 整个废掉**（用户 2026-10-10 报"仍然没有接管生成时间"）。
                if (task.LaunchCount < b.LastCount)
                {
                    b.LastCount = task.LaunchCount;
                    if (task.LaunchCount > 0 && deck._spawnInterval > IntraBatchGap)
                    {
                        deck._lastSpawnTime = GameTime.missionElapsedTime - deck._spawnInterval + IntraBatchGap;
                        FlightDeckOpsDebug.Info("FlightDeckOps: 同单还有 " + task.LaunchCount
                            + " 架，下一架 " + IntraBatchGap + "s 后出库");
                    }
                }
                else
                {
                    b.LastCount = task.LaunchCount;
                }
            }
            catch { /* 忽略：压不到就还按原版节流走 */ }
        }
    }

    /// <summary>
    /// **出库闸门：mod 的升降机存放位没空位就先不发下一架**。
    ///
    /// 原版 `HandlePendingLaunchTask` 只看 `Elevator.IsBusy`（＝ `_incomingObjects` + 平台上下位），
    /// 而 mod 在飞机停稳后就把 `_incomingObjects` 摘掉、平台也升上去了 —— 于是原版认为"梯空着"，
    /// 一单 `LaunchCount` 有几架就一路发几架，完全不管 mod 的位表。
    /// 位满时 `DeckOpsSpawnSlotPatch` 只能把多出来的交回原版流程，那架会跟已停稳的飞机**叠在同一个位子上**。
    /// 所以在派发口按 mod 的位表加一道闸门：没位子就等（玩家把飞机挪开/派去作业区后自动继续）。
    /// </summary>
    [HarmonyPatch(typeof(HandlePendingLaunchTask), nameof(HandlePendingLaunchTask.onUpdate))]
    internal static class DeckOpsLaunch_SlotGatePatch
    {
        [HarmonyPrefix]
        private static bool Prefix(HandlePendingLaunchTask __instance)
        {
            try
            {
                var deck = FieldRef.Get<FlightDeck>(__instance, "_flightDeck");
                if (deck == null || !DeckOpsRegistry.IsEnabled(deck)) return true;

                // **原版这条"执行空中行动"的链，mod 舰上一律截断**（用户 2026-10-10：
                // "生成飞机之后航母仍然执行空中行动"）。
                // mod 自己的出库走 `DeckOpsLaunchScheduler`（下单时就把对应 pending 任务作废了），
                // 所以**还能走到这里的 pending 任务一定是原版/ AI 自己排的** → 直接不发，并把弹药退回。
                var task = FieldRef.Get<PendingLaunchTask>(__instance, "_launchTask");
                if (task != null && task.LaunchCount > 0)
                    DeckOpsLaunchScheduler.CancelVanillaOrder(deck, task, "原版待出库链");
                return false;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: 出库闸门 Prefix 异常（放行）: " + e);
                return true;
            }
        }
    }

    /// <summary>
    /// **让 mod 的存放位表参与原版的"升降机忙不忙"判定**。
    ///
    /// 原版 `HandlePendingLaunchTask` 挑升降机时只看 `Elevator.IsBusy`
    /// （= `_incomingObjects` 非空 或 平台上下位对不上），压根不知道 mod 的 `DeckOpsSlotN`。
    /// 于是"这台梯两个位都停了飞机、但 `_incomingObjects` 已被 mod 摘空、平台也升上去了"
    /// 在原版眼里是**空闲**的 → 会继续往这台梯发飞机 → `TryAssign` 失败。
    ///
    /// 这里补上：**本梯没有空闲存放位时，对原版而言也算"忙"** —— 原版自己就会换一台有空位的梯，
    /// 全满就干脆不发（等玩家把飞机挪开），行为与原版"升降机上有飞机时不生成并等待"一致。
    /// </summary>
    [HarmonyPatch(typeof(Elevator), "get_IsBusy")]
    internal static class DeckOpsElevatorBusyPatch
    {
        [HarmonyPostfix]
        private static void Postfix(Elevator __instance, ref bool __result)
        {
            if (__result) return;
            try
            {
                var deck = __instance._flightDeck;
                if (deck == null || !DeckOpsRegistry.IsEnabled(deck)) return;
                if (DeckOpsElevatorMulti.FreeSlotCount(deck, __instance) == 0) __result = true;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: IsBusy Postfix 异常（忽略）: " + e);
            }
        }
    }

    /// <summary>
    /// 飞机升到甲板（TaxiToLaunchPoint.onEnter 触发）→ 转入"升降机待命"，从此由玩家指派。
    /// 同时确保机翼处于折叠状态（步骤6：升降机上必须折叠）。
    /// </summary>
    [HarmonyPatch(typeof(TaxiToLaunchPoint), nameof(TaxiToLaunchPoint.onEnter))]
    internal static class DeckOpsLaunch_ArriveOnDeckPatch
    {
        [HarmonyPostfix]
        private static void Postfix(TaxiToLaunchPoint __instance)
        {
            try
            {
                var task = __instance._flightDeckTask;
                if (task == null) return;
                var deck = task._flightDeck;
                if (!DeckOpsRegistry.IsEnabled(deck)) return;

                var veh = __instance._airVehicle;
                if (veh == null) return;
                if (!FlightDeckOpsRuntime.TryGet(veh, out var entry) || entry == null) return;

                // ⚠ **换任务（`EnsureVanillaLaunchTask`）也走 TaxiToLaunchPoint**（2026-10-16：
                //   降落被派活那条链：`lp == null` → 推 TaxiToLaunchPoint，见 `DeckOpsZones.ApplyLaunchSwap`）——
                //   这一格是"降落后转成甲板待机"，**不是**升到甲板。以前这里无条件当"升到甲板"处理：
                //   把相位改成 `OnElevator`、还把飞机**挂回升降机平台** ⇒ 滑行驱动按"停梯上"冻住它 ⇒
                //   **指定点位后飞机一动不动**（用户 2026-10-16："现在降落的飞机指定点位后不动"）。
                //   `AwaitingLaunchSwap` 只在换任务期间为真（`TickLaunchSwaps` 的 finally 里清），
                //   正好把这两种来源分开。
                if (entry.AwaitingLaunchSwap) return;

                // 只有出库链才在这里转待命（回收链不走 TaxiToLaunchPoint）
                if (!(task is LaunchTask)) return;

                entry.Phase = DeckOpsPhase.OnElevator;
                entry.VanillaFallback = false;      // 已落甲板，回 mod 管辖
                entry.CurrentZone = DeckOpsRole.Elevator;
                entry.CurrentSection = task._elevator != null ? task._elevator._sectionName : "";
                entry.WingsFolded = true;
                entry.HoldingNow = true;

                // 停稳后把这个升降机的占用交给 mod：从原版 _incomingObjects 里摘掉，
                // 这样 Elevator.IsBusy 变 false → 同一个升降机还能再发下一架（第 2 位）
                try {
                    var el = task._elevator;
                    if (el != null){
                        // ⚠ TaxiToLaunchPoint.onEnter 会把飞机挂回**船体**（原版要滑到起飞位去），
                        // 而本 mod 的飞机是停在升降机平台上的（随平台升降，多架同梯要一起下），
                        // 所以这里必须重新挂回平台。
                        if (DeckOpsElevatorMulti.TryGetSlot(veh, out _, out _))
                        {
                            DeckOpsElevatorOps.Attach(veh, el);
                            DeckOpsMove.ResyncCommand(__instance._motionController, veh.transform);
                        }
                        // 多存放点的升降机：顺便把原版 SingleVehicle 门也放开（否则第 2 架会被挡）
                        try {
                            if (DeckOpsElevatorMulti.SlotCount(deck, el) > 1 && el._vehicleLaunched)
                                el._vehicleLaunched = false;
                        } catch { }
                        if (el._incomingObjects.Remove(veh)){
                            FlightDeckOpsDebug.Diag("FlightDeckOps: " + entry.DisplayName + " 已停稳，摘出 "
                                + el._sectionName + "._incomingObjects（该梯可再收一架）");
                        }
                    }
                } catch (Exception e2) { FlightDeckOpsDebug.Diag("FlightDeckOps: 摘占用异常: " + e2.Message); }

                FlightDeckOpsDebug.Info("FlightDeckOps: " + entry.DisplayName + " 已升到甲板，停在升降机 "
                    + entry.CurrentSection + " 待命（折叠机翼）");
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: ArriveOnDeck Postfix 异常: " + e);
            }
        }
    }

    /// <summary>
    /// **起飞前完全由 mod 控制**（用户 2026-10-10 定："飞机生成后一直由 mod 完全控制，直到起飞再交还原版"）。
    ///
    /// `TaxiToLaunchPoint.onFixedUpdate` 是唯一一个"mod 的飞机也会待在里头"的 Taxi 状态（见
    /// `DeckOpsElevatorOps.OnArrivedAtSlot` 主动推状态那一段），它自己会：`TryGetLaunchPoint()` 占起飞位、
    /// `GetTaxiPath()` 规划去起飞位的路、直接写运动控制器 —— 在"甲板待命/开往作业区"期间这些都不该发生。
    /// 这里整段拦下，改由 mod 自己调 `DeckOpsMove.Tick`（和 `DeckOpsEmbarkDrivePatch` 一个套路）；
    /// 玩家下令起飞、mod 把它开到起飞位并置 `Phase = Launching` 之后才放行原版。
    /// </summary>
    [HarmonyPatch(typeof(TaxiToLaunchPoint), nameof(TaxiToLaunchPoint.onFixedUpdate))]
    internal static class DeckOpsHoldDrivePatch
    {
        [HarmonyPrefix]
        private static bool Prefix(TaxiToLaunchPoint __instance)
        {
            try
            {
                var task = __instance._flightDeckTask;
                var deck = task != null ? task._flightDeck : null;
                if (deck == null || !DeckOpsRegistry.IsEnabled(deck)) return true;
                var veh = __instance._airVehicle;
                if (veh == null) return true;
                if (!FlightDeckOpsRuntime.TryGet(veh, out var entry) || entry == null) return true;
                if (entry.Phase == DeckOpsPhase.Launching) return true;   // 已交还原版起飞链
                if (entry.VanillaFallback) return true;                  // 位满兜底：走原版单架流程

                DeckOpsMove.Tick(__instance, entry);                     // mod 自己驱动
                return false;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: 甲板待命驱动 Prefix 异常（放行）: " + e.Message);
                return true;
            }
        }
    }

    /// <summary>
    /// **别让原版自己去规划"前往起飞位"的路**（用户 2026-10-10："游戏里看起来它往大概 T1 或 L1 的位置走了，
    /// 然后回来兜了好几圈"）。
    ///
    /// `TaxiToLaunchPoint.onEnter`（mod 主动推状态时会跑，见 `DeckOpsElevatorOps.OnArrivedAtSlot`）里会调
    /// `GetTaxiPath()` —— 它把 `_waypoints` / `task._taxiRoute` 填成"从升降机前往起飞位"的那条路，
    /// 和 mod 自己的驱动抢方向 → 飞机往起飞位跑、并来回绕。
    /// 归 mod 管、且还没进 `Launching` 相位的飞机直接跳过这一步（mod 自己规划路线）。
    /// </summary>
    [HarmonyPatch(typeof(TaxiToLaunchPoint), "GetTaxiPath")]
    internal static class DeckOpsNoVanillaTaxiPathPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(TaxiToLaunchPoint __instance)
        {
            try
            {
                var task = __instance._flightDeckTask;
                var deck = task != null ? task._flightDeck : null;
                if (deck == null || !DeckOpsRegistry.IsEnabled(deck)) return true;
                var veh = __instance._airVehicle;
                if (veh == null) return true;
                if (!FlightDeckOpsRuntime.TryGet(veh, out var entry) || entry == null) return true;
                // 交还原版了（含"正在等换任务"那一帧）→ 让它自己算
                // ⚠ `AwaitingLaunchSwap` 也要放行（用户 2026-10-15："又崩了"）：换任务时
                //   `TaxiToLaunchPoint.onEnter` 会调本函数，那一帧相位还是 `MovingToLaunch`，
                //   若在这里给空路径，原版起飞链拿到空路径后续会出问题。
                if (entry.Phase == DeckOpsPhase.Launching || entry.AwaitingLaunchSwap) return true;
                return false;                                              // 归 mod 管 → 不给它规划去起飞位的路
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 拦 GetTaxiPath 异常（放行）: " + e.Message);
                return true;
            }
        }
    }

    /// <summary>
    /// **着舰停稳那一刻卡死的真凶**（用户 2026-10-11："着舰后游戏直接卡住，就在停住的时机之前"）：
    /// `ToPostLanding` 把飞机交给原版回收链（`SetStateByName("ClearRunway")`）→
    /// `ClearRunway.onEnter()` → `GetTaxiPath()` →
    /// `FlightDeck.FindValidRoutes(recoveryPoint, elevator)` —— 而 `FindValidRoutes` 是**穷举所有简单路径**的
    /// DFS（`FindRoutesRecursive` 只在**当前路线内**去重，既没有全局 visited 也没有记忆化），
    /// 甲板滑行图一密（本 mod 注入的 ini 是 **246 条滑行路 / 72 个停放点**）路径条数就**组合爆炸** ⇒
    /// 主线程再也回不来（＝"进程无响应"），沿途 `new List<TaxiPath>` 还把内存搅出 GC 抖动
    /// （`Player.log` 里那一串 `UnloadUnusedAssets`）。
    ///
    /// 处理：**不跳过 `GetTaxiPath()` 本身**（它还要 `SetTaxiPhysicsModel` 给 `_motionController`、
    /// 记 `_commandVelocity`，跳过会让 `onEnter` 末尾 NRE）—— 只在
    /// **"归 mod 管的飞机正在跑 `ClearRunway.GetTaxiPath`"** 这一瞬间，让 `FindValidRoutes` 直接返回**空表**：
    /// 调用方走 `list.Count == 0` 分支（原版自己会 `Debug.LogError("No valid taxi path!")`），
    /// 其余照旧。mod 的飞机本来就不用原版规划的路（`DeckOpsMove` 自己算，
    /// `DeckOpsHoldClearRunwayPatch` 还把 `ClearRunway.IsFinished` 钉成 false 冻住状态机）。
    /// </summary>
    [HarmonyPatch(typeof(ClearRunway), "GetTaxiPath")]
    internal static class DeckOpsNoVanillaClearRunwayPathPatch
    {
        /// <summary>"当前正在跑 mod 飞机的 `ClearRunway.GetTaxiPath`"（单线程，帧内即清）。</summary>
        internal static bool Suppress;

        [HarmonyPrefix]
        private static void Pre(ClearRunway __instance)
        {
            try
            {
                Suppress = false;
                var task = __instance._flightDeckTask;
                var deck = task != null ? task._flightDeck : null;
                if (deck == null || !DeckOpsRegistry.IsEnabled(deck)) return;
                var veh = __instance._airVehicle;
                if (veh == null) return;
                if (!FlightDeckOpsRuntime.TryGet(veh, out var entry) || entry == null) return;
                if (entry.VanillaFallback) return;
                Suppress = true;
            }
            catch { Suppress = false; }
        }

        [HarmonyPostfix]
        private static void Post() { Suppress = false; }
    }

    /// <summary>`FindValidRoutes` 的闸门：见 <see cref="DeckOpsNoVanillaClearRunwayPathPatch"/>。
    /// 只在 `Suppress` 那一瞬间生效，其它任何调用（AI 舰、原版飞机、别处）一个字节都不碰。</summary>
    [HarmonyPatch(typeof(FlightDeck), nameof(FlightDeck.FindValidRoutes))]
    internal static class DeckOpsFindValidRoutesGuard
    {
        [HarmonyPrefix]
        private static bool Prefix(FlightDeck __instance, ref List<List<TaxiPath>> __result)
        {
            // ① 老逻辑：`ClearRunway.GetTaxiPath` 那一瞬间
            if (DeckOpsNoVanillaClearRunwayPathPatch.Suppress)
            {
                __result = new List<List<TaxiPath>>();
                return false;
            }
            // ② ★ **本舰启用了 mod ⇒ 原版这套穷举一律不跑**（用户 2026-10-15 崩溃的真凶）：
            //    `TaxiToLaunchPoint.onEnter → GetTaxiPath → FindValidRoutes` 是**枚举所有简单路径**的 DFS
            //    （`FindRoutesRecursive` 只在当前路线内去重，没有全局 visited、没有记忆化），
            //    mod 注入的甲板图有 300+ 条滑行路 ⇒ 组合爆炸 ⇒ 直接把游戏**搞崩**（上次崩点就卡在
            //    `[换任务] c 已挂到甲板，推 TaxiToLaunchPoint` 之后）。
            //    mod 自己的路是 `DeckOpsMove.BuildRoute` 算的，原版这条**根本不需要**。
            //    返回空表 ⇒ 原版自己会打一行 `No valid taxi path!`（那是无害的噪音，飞机本来就已在位上）。
            if (DeckOpsRegistry.IsEnabled(__instance))
            {
                __result = new List<List<TaxiPath>>();
                return false;
            }
            return true;
        }
    }

    /// <summary>
    /// **吞掉原版那句 `No valid taxi path!`**（用户 2026-10-15："能不能不让原版弹那个弹窗"）。
    ///
    /// 它是**我们这个 mod 引起的噪音**：`DeckOpsFindValidRoutesGuard` 故意让原版的"枚举所有简单路径"
    /// 返回空表（那张图一密就组合爆炸、会崩），原版 `FlightDeck.GetTaxiPath` 拿不到路径就
    /// `Debug.LogError("No valid taxi path!")` —— **Unity 会把 LogError 弹到屏幕上**，
    /// 于是每次交还原版起飞都弹一次。
    ///
    /// 只吞**含这句**的那一条，别的 `LogError` 一个字节都不碰（真错误照旧弹/照旧进日志）。
    /// 拦的是 `UnityEngine.Debug.LogError(object)` 这个重载（原版就是用它打的）。
    /// </summary>
    [HarmonyPatch(typeof(UnityEngine.Debug), nameof(UnityEngine.Debug.LogError), new[] { typeof(object) })]
    internal static class DeckOpsSilenceNoTaxiPathPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(object message)
        {
            try
            {
                var s = message as string;
                if (!string.IsNullOrEmpty(s) && s.IndexOf("No valid taxi path", StringComparison.OrdinalIgnoreCase) >= 0)
                    return false;                       // 吞掉：这是 mod 自己的锅，别弹给玩家
            }
            catch { /* 判断失败就放行 */ }
            return true;
        }
    }

    /// <summary>
    /// **mod 管着的飞机，进了 `TaxiToLaunchPoint` 也别让原版留下"要前往起飞位"的尾巴**
    /// （用户 2026-10-10："我转移点位后他还是在尝试去起飞点"）。
    ///
    /// `onEnter` 里除了 `GetTaxiPath()`（已单独拦掉）还会：
    ///   · `aircraft.EngineStarted = true` —— 发动机一开，飞机自己的物理就开始往前顶（朝舰艏/弹射位）；
    ///   · 保留 `task._launchPoint` / `task._taxiRoute` 这些原版指向（别的原版状态可能拿来用）。
    /// 这些飞机归 mod 驱动，所以这里把发动机熄掉、把原版那份指向清干净；
    /// 玩家下令起飞、mod 把它开到起飞位置 `Launching` 之后就不再动它（原版 PreFlightAnim 会自己启动发动机）。
    /// </summary>
    [HarmonyPatch(typeof(TaxiToLaunchPoint), nameof(TaxiToLaunchPoint.onEnter))]
    internal static class DeckOpsNoVanillaLaunchDressingPatch
    {
        [HarmonyPostfix]
        private static void Postfix(TaxiToLaunchPoint __instance)
        {
            try
            {
                var task = __instance._flightDeckTask;
                var deck = task != null ? task._flightDeck : null;
                if (deck == null || !DeckOpsRegistry.IsEnabled(deck)) return;
                var veh = __instance._airVehicle;
                if (veh == null) return;
                if (!FlightDeckOpsRuntime.TryGet(veh, out var entry) || entry == null) return;
                if (entry.Phase == DeckOpsPhase.Launching) return;      // 交还原版了，别动

                var ac = veh as Aircraft;
                if (ac != null) ac.EngineStarted = false;
                DeckOpsMove.ClearVanillaLaunchState(__instance);
                FlightDeckOpsDebug.Diag("FlightDeckOps: " + entry.DisplayName
                    + " 进 TaxiToLaunchPoint 但归 mod 管 → 熄火 + 清掉原版前往起飞位的路线/指向");
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: onEnter 清理异常: " + e.Message);
            }
        }
    }

    /// <summary>
    /// **甲板待命期间不许这套状态机自己往下走**（用户 2026-10-09 报"两架到甲板后直接就依次起飞了"）。
    ///
    /// mod 的飞机停稳后会**主动**把状态推到 `TaxiToLaunchPoint`（这是为了让 mod 的滑行驱动一直有入口，
    /// 见 `DeckOpsElevatorOps.OnArrivedAtSlot`）。但那个状态的
    /// `IsFinished` 是 `_waypoints.Count == 0 && task._launchPoint != null`
    /// —— 而它 `onFixedUpdate` 第一件事就是 `TryGetLaunchPoint()` 占一个起飞位，
    /// 于是 `IsFinished` **立刻为真** → 状态机直接转到 `OffsetAtLaunchPoint` 起飞 ✗。
    ///
    /// 这里把闸门补上：飞机归 mod 管、且**还没进入 `Launching` 相位**（＝玩家还没下令去起飞位）时，
    /// `IsFinished` 恒为 false —— 飞机老实停在位子上等指令。
    /// 玩家下令后 mod 把它开到起飞位、置 `Phase = Launching`，这个补丁就放行，
    /// 原版继续走 `OffsetAtLaunchPoint → PreFlightAnim → PlaneTakeOff`（起飞数据全走原版）。
    /// </summary>
    [HarmonyPatch(typeof(TaxiToLaunchPoint), "get_IsFinished")]
    internal static class DeckOpsHoldOnDeckPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(TaxiToLaunchPoint __instance, ref bool __result)
        {
            try
            {
                var task = __instance._flightDeckTask;
                var deck = task != null ? task._flightDeck : null;
                if (deck == null || !DeckOpsRegistry.IsEnabled(deck)) return true;

                var veh = __instance._airVehicle;
                if (veh == null) return true;
                if (!FlightDeckOpsRuntime.TryGet(veh, out var entry) || entry == null) return true;

                if (entry.Phase == DeckOpsPhase.Launching) return true;   // 已交还原版 → 走原版判定
                __result = false;
                return false;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: 甲板待命闸门异常（放行）: " + e.Message);
                return true;
            }
        }
    }

    /// <summary>
    /// **起飞位放飞后的"释放状态"通知**（用户 2026-10-17："让起飞位放飞飞机后，报告一个状态，
    /// 收到这个状态会让对应的待位飞机前往起飞位"）。
    ///
    /// 原版所有起飞链（`PlaneTakeOff` / `STOLTakeOff` / `VTOLTakeOff` / `HelicopterTakeOff`）
    /// 在离舰那一刻都会调 `launchPoint.ReleaseObject(vehicle)` / `Release(vehicle)`。
    /// 这里 Postfix 收到"这个起飞位真的释放了" ⇒ 立刻把待位队列的 1 秒轮询闸门清零，
    /// **下一帧就重新挑位放行**（绑定这个起飞位的待位机会走 `AssignLaunchTo` 进入）。
    /// 不直接在这个调用栈里派机：那是原版状态机 onExit 内部，延后一帧最稳。
    /// </summary>
    [HarmonyPatch(typeof(FlightDeckPoint), nameof(FlightDeckPoint.ReleaseObject))]
    internal static class DeckOpsLaunchPointReleasedPatch
    {
        [HarmonyPostfix]
        private static void Postfix(FlightDeckPoint __instance)
        {
            try
            {
                var lp = __instance as LaunchPoint;
                if (lp == null || lp._flightDeck == null) return;
                if (!DeckOpsRegistry.IsEnabled(lp._flightDeck)) return;
                DeckOpsZones.OnLaunchPointReleased(lp._flightDeck, lp._sectionName);
            }
            catch { /* 忽略 */ }
        }
    }

    /// <summary>
    /// **关卡结束：把 mod 出库队列里的飞机补进原版状态表**（用户 2026-10-17）。
    ///
    /// 原版结算只数 `_vehiclesOnBoard.Numbers` 与 `PendingLaunchTask.LaunchCount`；mod 在玩家舰上把
    /// pending 任务作废了（`LaunchCount=0`），队列里的架次只存在 `DeckOpsLaunchScheduler.Orders`
    /// ⇒ 结算时整批丢失。这里在**原版合并状态表之前**按同一入口 `RegisterNotLaunchedVehicle` 补登记。
    ///
    /// ⚠ **不能直接 patch `MissionDebriefViewModel.CalculateEndMissionData`**（2026-10-17 实测：Unity 启动崩溃）：
    ///   Harmony 在解析该 UI 类型时触发了它的 **`.cctor`**，里面用 Noesis 注册 DependencyProperty，
    ///   而那时 Noesis/UI 还没初始化 ⇒ `Noesis_UIPropertyMetadata_Create` 原生崩溃（游戏根本起不来）。
    ///   改挂核心程序集里的 `Taskforce.AddSortedRegister`（它正是把状态表交给简报页的那一步），
    ///   既没有 UI 类型初始化问题，时机也完全等价（`CalculateEndMissionData` 之后、页面取数之前）。
    ///
    /// 只在**全新状态表**（`targetRegister` 为空）时补，避免重复打开简报把数量叠上去。
    /// </summary>
    [HarmonyPatch(typeof(Taskforce), nameof(Taskforce.AddSortedRegister))]
    internal static class DeckOpsDebriefOutstandingPatch
    {
        [HarmonyPrefix]
        private static void Prefix(Taskforce __instance, List<UnitRegister> targetRegister)
        {
            try
            {
                if (__instance == null || targetRegister == null || targetRegister.Count > 0) return;
                DeckOpsLaunchScheduler.RegisterAllOutstanding(__instance);
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: [结算] 补登出库队列异常: " + e.Message); }
        }
    }

    /// <summary>
    /// **航母被摧毁时，mod 出库队列里的飞机也要算损失**（用户 2026-10-17）。
    ///
    /// 原版 `ObjectBase.setDestroyedFlag` 会把机库 `Numbers` 与 pending 任务记成 destroyed；
    /// 但 mod 的队列任务被作废（`LaunchCount=0`）⇒ 那批飞机既不在 Numbers（下单时已扣）、
    /// 也不在 pending 里 ⇒ **损失表里凭空少一批**，特遣舰队花名册不会扣掉它们。
    /// </summary>
    [HarmonyPatch(typeof(ObjectBase), nameof(ObjectBase.setDestroyedFlag))]
    internal static class DeckOpsDestroyedOutstandingPatch
    {
        [HarmonyPostfix]
        private static void Postfix(ObjectBase __instance, bool __0 /* score */)
        {
            try
            {
                if (!__0 || __instance == null || __instance._obp == null) return;
                if (__instance._obp._unitRoles.Contains(ObjectBaseParameters.UnitRoles.Deco)
                    || __instance._obp._unitRoles.Contains(ObjectBaseParameters.UnitRoles.SeaMine)) return;
                var deck = __instance._obp._flightDeck;
                if (deck == null) return;
                if (!DeckOpsRegistry.IsEnabled(deck)) return;
                DeckOpsLaunchScheduler.RegisterOutstanding(deck, useTmpList: false, destroyed: true);
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: [结算] 登记摧毁航母的出库队列异常: " + e.Message); }
        }
    }

    /// <summary>
    /// **交还原版起飞时清零残余滑行速度**（用户 2026-11-14："还是会滑动"）。
    ///
    /// `Aircraft.SetTakeoffPhysicsModel` → `MotionController.init(旧模型)` 会复制旧滑行模型的
    /// `Velocity`；mod 交还时 `GroundTaxiPhysics` 可能还留着 1 节（0.514），
    /// 于是起飞位等待期间飞机一直慢慢前蹭。这里在 `PlaneTakeOff.onEnter` 之后清零。
    ///
    /// **暖机保持原版行为**（用户 2026-11-14："还是要暖机，之前应该有的吧"）——不碰 `_startTime`。
    /// </summary>
    [HarmonyPatch(typeof(PlaneTakeOff), nameof(PlaneTakeOff.onEnter))]
    internal static class DeckOpsLaunchPointStopPatch
    {
        [HarmonyPostfix]
        private static void Postfix(PlaneTakeOff __instance)
        {
            try
            {
                var task = __instance._flightDeckTask;
                if (task == null || task._flightDeck == null) return;
                if (!DeckOpsRegistry.IsEnabled(task._flightDeck)) return;
                if (!(task.Vehicle is Aircraft ac) || ac.Ap == null) return;
                try
                {
                    var mc = ac.Motioncontroller;
                    if (mc != null)
                    {
                        mc.Velocity = 0f;
                        mc.VelocityVector = Vector3.zero;
                        mc.LastVelocityVector = Vector3.zero;
                    }
                }
                catch { /* 忽略 */ }
                FlightDeckOpsDebug.Diag("FlightDeckOps: " + (ac.getUIDAndName() ?? "?")
                    + " 抵达起飞位 → 清零残余滑行速度（暖机保持原版）");
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 起飞位清零速度异常: " + e.Message); }
        }
    }
}
