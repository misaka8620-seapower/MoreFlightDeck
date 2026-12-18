using System;
using System.Collections.Generic;
using SeaPower;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// 机翼折叠/展开。
    ///
    /// 规则（2026-10-08 用户改定：**只看区域/阶段，不看挂载**）：
    ///   · **只有整备作业期间必须展开**（在整备区、且正在换挂载 —— `MustExtend`）；
    ///   · 其余一律**允许折叠**：加油位允许折（挂满弹也允许）、存放区允许折、
    ///     刚落地、升降机待命、滑行途中都允许；**挂完弹之后也允许折**（整备一完成就不再强制展开）；
    ///   · 升降机上一律折叠（步骤6，仍由调用方触发）。
    ///   旧配置项 `FoldableLoadouts` / `AllowGunOnlyFold` 已不再参与判定（保留解析只为兼容旧 cfg）。
    ///
    /// 动画走原版通用代码动画系统：ObjectBase.PlayCodeAnim("Wings_Fold"/"Wings_Extend")，
    /// 动画名由机型 ini 的动画库定义（如 animations_plan_j15.ini 里的 Animation5/6）。
    /// </summary>
    internal static class DeckOpsWings
    {
        public const string AnimFold = "Wings_Fold";
        public const string AnimExtend = "Wings_Extend";

        /// <summary>
        /// 是否**必须**保持展开：只有**玩家已经下了整备令、而这轮整备还没做完**才算。
        ///
        /// 用户 2026-10-10："只有在点整备时才展开机翼，进整备位不展开" ——
        /// 所以判据从"停在带整备功能的位置上"收紧成"`Job == Service`"（下过整备令且作业未收尾）；
        /// 单纯停在整备位、还没下令的飞机保持它当前的机翼状态（通常是折叠），可以自由折叠。
        /// 整备完成（`LoadoutApplied`）后 Job 会被清回 None → 自动恢复可折叠。
        /// </summary>
        public static bool MustExtend(DeckOpsAircraft e)
        {
            if (e == null) return false;
            if (e.Vehicle is Helicopter) return false;     // 直升机（旋翼）保持折叠到起飞位，不参与本规则
            if (e.LoadoutApplied) return false;      // 整备完成 → 允许折叠（"挂完弹也允许折叠"）
            if (!ModelHasParentedHardpoint(e.Vehicle)) return false;   // 机型硬点不挂机翼 → 整备不用展翼
            return e.Job == DeckOpsSpotJob.Service;  // 只有"玩家点了整备"才必须展开
        }

        /// <summary>
        /// 玩家 2026-10-12："整备时只有挂点有父级的才展开机翼"。
        ///
        /// 判据按**机型**：该机型 ini 的 `[WeaponSystemN]`（硬点）段里有没有 `Station&lt;j&gt;Parent=`
        /// —— 有就说明武器是挂在**带父级的节点**（机翼 `wing_l/wing_r` 那种，折叠时跟着动）上，
        /// 整备/换挂载必须展翼；没有（全是机身挂点）就不展。
        /// 按机型 ini 名缓存（扫一遍所有段，别每帧扫）。
        /// </summary>
        public static bool ModelHasParentedHardpoint(ObjectBase obj)
        {
            try
            {
                var obp = obj != null ? obj._obp : null;
                if (obp == null) return true;                       // 认不出 → 保守：照旧展翼
                string key = obp._objectIniName ?? "";
                bool cached;
                if (!string.IsNullOrEmpty(key) && HardpointParentCache.TryGetValue(key, out cached)) return cached;

                bool has = true;                                    // 读不到 ini 时保守取 true（维持旧行为）
                var ini = DeckOpsIni.Resolve(obp);
                if (ini == null) { /* 保守 */ }
                else
                {
                    has = false;
                    var secs = ini.getNamesOfAllSections();
                    if (secs != null)
                        for (int i = 0; i < secs.Count && !has; i++)
                        {
                            string s = secs[i];
                            if (string.IsNullOrEmpty(s)) continue;
                            // 只看武器系统段（硬点段 `[WeaponSystem1]`；挂载变体段 `[WeaponSystem1AirToAir]` 也算）
                            if (s.IndexOf("WeaponSystem", StringComparison.OrdinalIgnoreCase) < 0) continue;
                            var keys = ini.GetAllKeysOfSection(s);
                            if (keys == null) continue;
                            for (int k = 0; k < keys.Count; k++)
                            {
                                string kk = keys[k];
                                if (!string.IsNullOrEmpty(kk) && kk.EndsWith("Parent", StringComparison.OrdinalIgnoreCase))
                                { has = true; break; }
                            }
                        }
                }
                if (!string.IsNullOrEmpty(key)) HardpointParentCache[key] = has;
                FlightDeckOpsDebug.Diag("FlightDeckOps: 机型 " + key + " 硬点带父级（挂机翼）=" + has);
                return has;
            }
            catch { return true; }
        }

        private static readonly Dictionary<string, bool> HardpointParentCache =
            new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// **整备开始时的展翼**：机型硬点不挂机翼的（见 <see cref="ModelHasParentedHardpoint"/>）就**不展**
        /// —— 展了也没意义，还平白占地方/看着不对。
        ///
        /// ★ 顺手把"这次整备**展过翼**没有"记到 `e.WingsExtendedForService` 上（用户 2026-10-13：
        ///   "整备完成后，仅有需要折叠的飞机（在整备开始时就判定了）需要执行回收机翼动画"）——
        ///   整备完成那一刻不再无条件折翼，只折**开始时就判定要展（＝有可折的机翼）**的那些。
        /// </summary>
        public static bool ExtendForService(DeckOpsAircraft e)
        {
            try
            {
                if (e == null || e.Vehicle == null) return false;

                // ★ **作弊档（整备 0 秒）：展也不展、折也不折，机翼保持原样**
                //   （用户 2026-10-14："开始整备和结束整备，都是折翼的，那 0 秒直接不播放动画不就好了"）。
                //   0 秒的整备在同一帧里就会走到"完成 → 折翼"，展开动画根本来不及看见，
                //   而且这一展一折纯属白忙 —— 直接把标记置假，完成分支自然就不会折了。
                if (DeckOpsTuning.InstantServicing())
                {
                    e.WingsExtendedForService = false;
                    FlightDeckOpsDebug.Diag("FlightDeckOps: " + e.DisplayName + " 作弊档（整备 0 秒）→ 不展翼、也不折翼");
                    return false;
                }

                if (!ModelHasParentedHardpoint(e.Vehicle))
                {
                    e.WingsExtendedForService = false;      // 没展 ⇒ 完成时也不折
                    FlightDeckOpsDebug.Diag("FlightDeckOps: " + e.DisplayName + " 机型硬点无父级（不挂机翼）→ 整备不展翼");
                    return false;
                }
                bool ok = ExtendWings(e);
                e.WingsExtendedForService = ok;             // 展了 ⇒ 完成时要收回（折叠动画）
                return ok;
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: ExtendForService 异常: " + ex.Message);
                return false;
            }
        }

        /// <summary>是否允许折翼：除"整备作业中"外一律允许。</summary>
        public static bool CanFold(DeckOpsAircraft e)
        {
            try
            {
                if (e == null) return false;
                return !MustExtend(e);
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: CanFold 异常: " + ex.Message);
            }
            return false;
        }

        /// <summary>"仅机炮"：有炮、且所有大威力挂载位全空。</summary>
        public static bool IsGunOnly(ObjectBase.LoadoutCapabilities c)
        {
            return c._hasGun
                && !c.HasAAM && !c.HasAGM && !c.CanStrike
                && !c._hasASWTorpedoes && !c._hasASuWTorpedoes
                && !c._hasSonobuoys && !c._hasRockets
                && !c._hasBombs && !c._hasCluster
                && !c._hasARM && !c._hasAShM && !c._hasASWMissiles;
        }

        /// <summary>折叠机翼（先查条件）。返回是否真的折了。</summary>
        public static bool FoldWings(DeckOpsAircraft e)
        {
            try
            {
                if (e == null || e.Vehicle == null) return false;
                if (!CanFold(e))
                {
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 在整备位且整备未完成 → 必须保持展翼，不折");
                    return false;
                }
                if (!HasAnim(e.Vehicle, AnimFold))
                {
                    e.WingsFolded = true;   // 该机型没有折翼动画，仅记录状态
                    return true;
                }

                e.Vehicle.PlayCodeAnim(AnimFold);
                e.WingsFolded = true;
                FlightDeckOpsDebug.Diag("FlightDeckOps: " + e.DisplayName + " 折叠机翼");
                return true;
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: FoldWings 异常: " + ex);
                return false;
            }
        }

        /// <summary>
        /// **瞬间**把机翼摆成折叠 / 展开（**不播动画**）——用户 2026-10-15：
        /// "生成的飞机你应该直接设置为折翼，而不是让他播放动画"（提前整备/初始停放直接生成的飞机，
        /// 一上甲板就播一段折翼动画很出戏）。
        ///
        /// 做法走原版 `ObjectBase.SetCodeAnim(key, logErrors, setOpen)`：
        /// `setOpen: true` 取该动画的**末帧**（`ObjectCodeAnimation.setOpenState()`），
        /// 而 `Wings_Fold` 的第 0 帧是展开、末帧才是折好 ⇒ 折叠就把 setOpen 传 true。
        /// （同一个口径：`SetCodeAnim("Gear_Retract")` 取第 0 帧＝放下，就是 mod 里在用的那个。）
        /// </summary>
        public static bool SetWingsFoldedImmediate(ObjectBase obj, bool folded)
        {
            try
            {
                if (obj == null || obj._obp == null) return false;
                if (!HasAnim(obj, folded ? AnimFold : AnimExtend)) return false;
                obj.SetCodeAnim(folded ? AnimFold : AnimExtend, false, true);   // 末帧＝目标姿态
                return true;
            }
            catch { return false; }
        }

        /// <summary>展开机翼。</summary>
        public static bool ExtendWings(DeckOpsAircraft e)
        {
            try
            {
                if (e == null || e.Vehicle == null) return false;
                if (!HasAnim(e.Vehicle, AnimExtend))
                {
                    e.WingsFolded = false;
                    return true;
                }

                e.Vehicle.PlayCodeAnim(AnimExtend);
                e.WingsFolded = false;
                FlightDeckOpsDebug.Diag("FlightDeckOps: " + e.DisplayName + " 展开机翼");
                return true;
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: ExtendWings 异常: " + ex);
                return false;
            }
        }

        private static bool HasAnim(ObjectBase obj, string key)
        {
            try
            {
                return obj._obp != null && obj._obp._codeAnimations != null
                       && obj._obp._codeAnimations.ContainsKey(key);
            }
            catch { return false; }
        }
    }
}
