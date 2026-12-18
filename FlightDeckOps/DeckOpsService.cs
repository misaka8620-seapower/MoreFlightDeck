using System;
using SeaPower;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// 整备区（步骤2）：必须展翼且不能收回，改变当前挂载。
    ///
    /// 整备时长：
    ///   · 一般情况 = 目标挂载的 ReadyUpTime × cfg.RearmTimeFactor（默认 55%）
    ///   · 起始状态或目标状态为 Empty 时 = ReadyUpTime × cfg.RearmTimeFactorEmpty（默认 30%）
    /// 其中 ReadyUpTime 来自机型 ini（`[WeaponSystemN&lt;挂载名&gt;] ReadyUpTime=`，单位分钟，
    /// 原版加载时 ×60 存进 Loadout._readyUpDuration，这里直接用秒）。
    ///
    /// 计时结束 → DeckOpsRearm.Apply 就地换挂载（不销毁重建飞机）。
    /// </summary>
    internal static class DeckOpsService
    {
        /// <summary>每帧推进整备。</summary>
        public static void Tick(DeckOpsAircraft e, float dt)
        {
            try
            {
                if (e == null) return;
                if (e.LoadoutApplied) return;

                var target = DeckOpsRearm.ResolveLoadout(e);
                if (target == null) return;   // 玩家还没在面板里选挂载 → 原地等

                // 目标 == 当前装配 → **只有弹药是满的**才"无需整备"
                //
                // ⚠ **只有"这轮还没开始计时"才能这么短路**（用户 2026-10-15："时间没有生效，还是直接显示整备完成"）：
                //   整备到 50% 时 `Apply` 已经把挂载换上，`InstalledLoadoutName` 就等于 target 了 ——
                //   若不看计时状态直接短路，下一帧就判"无需整备⇒完成"，把剩下一半时间整个跳掉。
                //
                // ★ 用户 2026-10-18："需要能够整备与当前相同的挂载，能否按回收的弹药点数之比折算整备时间？"
                //   ⇒ 同挂载但**打掉了一部分弹**时不能短路，按缺额比例做一轮补弹整备（见 `PrepareTopUp`）。
                if (e.ServiceDuration <= 0f && e.ServiceElapsed <= 0f && SameLoadout(e.InstalledLoadoutName, target.Name))
                {
                    DeckOpsRearm.PrepareTopUp(e, target);
                    if (e.TopUpFraction <= 0.001f)
                    {
                        e.LoadoutApplied = true;
                        e.ServiceDuration = 0f;
                        e.ServiceElapsed = 0f;
                        e.TopUpPoints = 0f;
                        e.TopUpAccountable = null;
                        e.Job = DeckOpsSpotJob.None;   // ★ 这轮作业立刻收尾，否则 MustExtend 会一直为真（不许折翼）
                        return;
                    }
                }

                // ★ **整备互斥**（用户 2026-10-11：`DeckOpsBlocks`/`DeckOpsBlockedBy` 的对方**正在整备**时，
                //   这边不能开始整备）—— 首次进入时查一次，被挡就原地等（日志只打一次）。
                if (e.ServiceDuration <= 0f && e.ServiceElapsed <= 0f)
                {
                    var busy = DeckOpsZones.ServicingBlocker(e.Deck, e.CurrentSection, e);
                    if (busy != null)
                    {
                        if (!e.ServiceBlockedLogged)
                        {
                            e.ServiceBlockedLogged = true;
                            FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 暂不能整备："
                                + busy.DisplayName + " 正在整备（整备互斥）");
                        }
                        return;
                    }
                    e.ServiceBlockedLogged = false;
                }

                // ★ **弹药够不够**（用户 2026-10-11："挂载应该和原版一样从弹药库扣除点数
                //   **并计算能起多少**"）：口径照原版 `CanLaunchVehicle`，按"净变化"算
                //   （换装会先退掉账上那套）。不够就先不开工 —— 原地等，等别的飞机回收/
                //   换成空机把点数退回来，下一帧自己就开始了。
                if (e.ServiceDuration <= 0f && e.ServiceElapsed <= 0f)
                {
                    string lack;
                    if (!DeckOpsRearm.CanAfford(e, e.Deck, target, out lack))
                    {
                        if (!e.AmmoBlockedLogged)
                        {
                            e.AmmoBlockedLogged = true;
                            FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 暂时装不了 "
                                + target.Name + "：" + lack + "（等点数退回来）");
                        }
                        return;
                    }
                    e.AmmoBlockedLogged = false;
                }

                // 首次进入：算总时长
                if (e.ServiceDuration <= 0f && e.ServiceElapsed <= 0f)
                {
                    e.ServiceDuration = ComputeDuration(e, target);
                    e.ServicingLoadoutName = target.Name;
                    // 整备开始 → 展开（直升机保持折叠到起飞位）；**机型硬点不挂机翼的（无父级）就不展**
                    if (!(e.Vehicle is Helicopter)) DeckOpsWings.ExtendForService(e);
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 开始整备 → " + target.Name
                        + "（" + (string.IsNullOrEmpty(e.InstalledLoadoutName) ? "空" : e.InstalledLoadoutName)
                        + " → " + target.Name + "，时长 " + e.ServiceDuration.ToString("0.#") + "s）");
                }

                // ★ 倒计时按**原版"整备时间"档位倍率**推进（用户 2026-10-14）：Cheater 档瞬间完成、
                //   Realistic 档原速 —— 与原版 `HandleReadyUpTask` 同一套口径（见 `DeckOpsTuning.TimingsMultiplier`）。
                e.ServiceElapsed += dt * DeckOpsTuning.TimingsMultiplier();

                // ★ **50% 处先就地换挂载**（用户 2026-10-11："试试在整备进度到50%的时候就切换弹药"）——
                //   ⚠ 但**换挂载 ≠ 整备完成**（用户 2026-10-15："整备时间一半就切换挂载，还要继续钉在位置上
                //   等时间过完"）：这一下只负责把弹挂上，飞机照样被整备占着（`JobInProgress` / `MustExtend`
                //   看的都是 `LoadoutApplied`，此时还是 false），要等倒计时**走完**才算完、才折翼。
                float switchAt = e.ServiceDuration * 0.5f;
                if (e.ServiceElapsed >= switchAt && !e.LoadoutSwapped)
                {
                    bool swapped = DeckOpsRearm.Apply(e, e.Deck);
                    e.LoadoutSwapped = swapped;
                    if (!swapped) { e.ServiceElapsed = 0f; return; }   // 失败则下帧重试
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 挂载已换（整备进度 50%）："
                        + e.InstalledLoadoutName + "，剩余 "
                        + Math.Max(0f, e.ServiceDuration - e.ServiceElapsed).ToString("0") + "s");
                }

                // 时间没走完 → 继续钉在整备位
                if (e.ServiceElapsed < e.ServiceDuration) return;

                e.LoadoutApplied = true;       // ← 到这里才算"整备完成"
                e.TopUpPoints = 0f;            // 补弹账已结（同挂载补弹比例也清零）
                e.TopUpFraction = 0f;
                e.TopUpAccountable = null;
                {
                    // ★ **整备完挂载后折叠机翼**（用户 2026-10-11："整备完挂载后，要折叠机翼"）：
                    // 整备期间机翼是展开的（换挂载需要），挂完就收回"折叠待命"状态 ——
                    // 这也是原版甲板上的常态（起飞前才由原版 PreFlightAnim 再展开）。
                    //
                    // ⚠ 只折**这次整备开始时判定"要展（＝有可折的机翼）"**的那些（用户 2026-10-13：
                    //   "整备完成后，仅有需要折叠的飞机（在整备开始时就判定了）需要执行回收机翼动画"）——
                    //   开始就没展的（机型硬点无父级、直升机）完成时也不该放折翼动画。
                    bool folded = false;
                    if (e.WingsExtendedForService) folded = DeckOpsWings.FoldWings(e);
                    else FlightDeckOpsDebug.Diag("FlightDeckOps: " + e.DisplayName
                        + " 整备开始时未展翼（无需折叠机翼）→ 完成时不放折翼动画");
                    e.WingsExtendedForService = false;
                    e.Job = DeckOpsSpotJob.None;   // 这轮作业结束，清标记（好让玩家接着下令做另一件）
                    // 计时残值清零：进度改由 `LoadoutApplied` 直接给 100%，也不再有"还剩 N 秒"
                    e.ServiceElapsed = 0f;
                    e.ServiceDuration = 0f;
                    e.NeedsAttention = true;       // 甲板图上闪烁提示（选中后停）
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 整备完成（挂载 "
                        + e.InstalledLoadoutName + "）" + (folded ? "，已折叠机翼" : ""));
                }
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: Service.Tick 异常: " + ex);
            }
        }

        /// <summary>玩家在面板里改了挂载选择时调用：重置计时，重新整备。</summary>
        public static void OnLoadoutChosen(DeckOpsAircraft e)
        {
            try
            {
                if (e == null) return;
                e.LoadoutApplied = false;
                e.LoadoutSwapped = false;
                e.ServiceElapsed = 0f;
                e.ServiceDuration = 0f;
                e.ServicingLoadoutName = "";
                // 玩家重新选了挂载 → 旧的补弹账作废（下一轮 `PrepareTopUp` 重新算）
                e.TopUpPoints = 0f;
                e.TopUpFraction = 0f;
                e.TopUpAccountable = null;
                // 展翼只在"玩家真的下了整备令"时发生（Job==Service）—— 光改挂载选择不展
                // （用户 2026-10-10："只有在点整备时才展开机翼，进整备位不展开"）。
                if (!(e.Vehicle is Helicopter) && e.Job == DeckOpsSpotJob.Service)
                    DeckOpsWings.ExtendForService(e);
                FlightDeckOpsDebug.Diag("FlightDeckOps: OnLoadoutChosen " + e.DisplayName + " -> " + e.LoadoutName);
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: OnLoadoutChosen 异常: " + ex);
            }
        }

        /// <summary>按"首末状态是否含 Empty"选系数。</summary>
        private static float ComputeDuration(DeckOpsAircraft e, Loadout target)
        {
            var cfg = FlightDeckOpsConfig.Loaded;
            float baseSec = Math.Max(0f, target._readyUpDuration);

            bool emptyInvolved = IsEmpty(e.InstalledLoadoutName) || IsEmpty(target.Name);
            float factor = emptyInvolved
                ? DeckOpsTuning.RearmTimeFactorEmpty(e.Deck)
                : DeckOpsTuning.RearmTimeFactor(e.Deck);
            float scale = cfg != null ? Math.Max(0f, cfg.ServiceTimeScale) : 1f;

            // ★ **同挂载补弹按缺额比例折时间**（用户 2026-10-18）：
            //   例如 8 枚弹打掉 3 枚（按点数算缺 37.5%）⇒ 只做 37.5% 的整备时间。
            //   换挂载时 `TopUpFraction` 是 0，但这里按 `same` 门控，仍然是整套时间。
            float ratio = SameLoadout(e.InstalledLoadoutName, target.Name)
                        ? (float)Math.Max(0.0, Math.Min(1.0, e.TopUpFraction))
                        : 1f;

            return baseSec * Math.Max(0f, factor) * scale * ratio;
        }

        private static bool IsEmpty(string name)
        {
            return string.IsNullOrEmpty(name) || string.Equals(name, "Empty", StringComparison.OrdinalIgnoreCase);
        }

        private static bool SameLoadout(string a, string b)
        {
            if (string.IsNullOrEmpty(a) && string.IsNullOrEmpty(b)) return true;
            return string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);
        }
    }
}
