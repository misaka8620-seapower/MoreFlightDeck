using System.Collections.Generic;
using SeaPower;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// **归 mod 管的飞机，在"不在飞"的阶段关掉物理碰撞网格**（用户 2026-10-11：
    /// "mod 能不能直接把碰撞关了，这样直接阻止接管的飞机被碰撞伤害？"）。
    ///
    /// ⚠ 只关 `_obp._meshCollidersParent`（Unity 物理碰撞用的那棵子树）—— **hitbox 留着**，
    ///   所以飞机**照样能被武器打中**。（原版 `ObjectBase.DisableColliders()` 会把 hitbox 一起关掉，
    ///   那就成了"无敌"，不是用户要的"只免碰撞伤害"。）
    ///
    /// 关的时机：`Phase != Launching && != Airborne` —— 机库/上梯/甲板滑行/各分区/降落全程，
    /// 这些阶段全由 mod 驱动，不该吃碰撞（甲板窄、贴着船体走，一碰就被判坠毁）。
    /// **交还原版起飞（`Launching`）那一刻立刻恢复**，之后空中该撞就撞、该被打就被打。
    ///
    /// 附带：原版"撞地形 / 撞水面"判定（`CheckAircraftOrHelicopterTerrainHit/WaterHit`）只在
    /// `transform.parent == null || IsDestroyed` 时才跑（见 `Aircraft.OnUpdate`）⇒ 只要飞机始终挂在舰上
    /// 就走不到那条；配合 `DeckOpsApproach` 里"Float/Rollout 强制 SetParent(舰)"，那条误伤链也一起堵上。
    /// </summary>
    internal static class DeckOpsColliders
    {
        /// <summary>每架当前被我们处理到哪一档：0=正常 / 1=只关碰撞网格 / 2=网格+hitbox 全关。</summary>
        private static readonly Dictionary<ObjectBase, int> Levels = new Dictionary<ObjectBase, int>();

        public static void Tick()
        {
            try
            {
                var cfg = FlightDeckOpsConfig.Loaded;
                if (cfg != null && !cfg.DisableCollidersWhileManaged) { RestoreAll(); return; }

                Prune();

                var list = FlightDeckOpsRuntime.Snapshot();
                for (int i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    if (e == null) continue;
                    var veh = e.Vehicle;
                    if (veh == null || veh.IsDestroyed) continue;

                    int want = WantLevel(e);
                    int cur;
                    if (!Levels.TryGetValue(veh, out cur)) cur = 0;
                    if (cur == want) continue;
                    Apply(veh, cur, want);
                    Levels[veh] = want;
                    if (want != 0)
                        FlightDeckOpsDebug.Diag("FlightDeckOps: " + e.DisplayName + " 碰撞档位 → " + want
                            + "（相位 " + e.Phase + (e.Phase == DeckOpsPhase.Approaching ? "/" + e.ApproachStage : "") + "）");
                }
            }
            catch { /* 忽略 */ }
        }

        /// <summary>
        /// 该关到哪一档：
        /// · **0（正常）**：已交还原版起飞 / 已升空 —— 该撞就撞、该被打就被打；
        /// · **1（只关碰撞网格）**：**还在空中进场**（返航/排队/进场航线/5 点短下滑）—— 保留 hitbox，
        ///   路上照样能被导弹打中，但不会"蹭到船体"被物理顶飞；
        /// · **2（网格 + hitbox 全关）**：**贴舰到甲板全程**（拉平/滑跑/就地待命/滑行/分区/上梯/回收）——
        ///   用户 2026-10-11："两架着舰的飞机在甲板上挨太近会撞毁"，甲板上一点碰撞都不该有
        ///   （甲板本来就窄，两架挨着停是常态）。
        /// </summary>
        private static int WantLevel(DeckOpsAircraft e)
        {
            // 已升空才恢复碰撞。起飞滑跑（Launching）阶段飞机还贴着甲板，
            // 大型机（P-42）在高倍速下会被甲板碰撞判坠毁 —— 这一档继续全关。
            if (e.Phase == DeckOpsPhase.Airborne) return 0;
            if (e.Phase == DeckOpsPhase.Launching) return 2;
            if (e.Phase == DeckOpsPhase.Approaching)
            {
                switch (e.ApproachStage)
                {
                    case DeckOpsApproachStage.Return:
                    case DeckOpsApproachStage.Holding:
                    case DeckOpsApproachStage.Glide:
                    case DeckOpsApproachStage.Final:
                        return 1;                       // 还在飞进来 → 只关网格
                }
            }
            return 2;                                   // 贴舰/甲板/机库 → 全关
        }

        /// <summary>把已销毁/已空的条目清掉（免得一直拿着引用）。</summary>
        private static void Prune()
        {
            if (Levels.Count == 0) return;
            var dead = new List<ObjectBase>();
            foreach (var kv in Levels)
                if (kv.Key == null || kv.Key.IsDestroyed) dead.Add(kv.Key);
            for (int i = 0; i < dead.Count; i++) Levels.Remove(dead[i]);
        }

        private static void RestoreAll()
        {
            foreach (var kv in Levels) { SetMeshColliders(kv.Key, true); SetHitboxes(kv.Key, true); }
            Levels.Clear();
        }

        private static void Apply(ObjectBase veh, int from, int to)
        {
            if (to == 0) { SetMeshColliders(veh, true); SetHitboxes(veh, true); return; }
            if (to == 2) { SetMeshColliders(veh, false); SetHitboxes(veh, false); return; }
            // to == 1：hitbox 恢复（若从 2 来），只关网格
            if (from == 2) SetHitboxes(veh, true);
            SetMeshColliders(veh, false);
        }

        private static void SetHitboxes(ObjectBase veh, bool on)
        {
            try
            {
                var obp = veh != null ? veh._obp : null;
                if (obp == null || obp._hitboxes == null) return;
                for (int i = 0; i < obp._hitboxes.Count; i++)
                {
                    var hb = obp._hitboxes[i];
                    if (hb == null || hb._go == null) continue;
                    if (hb._go.activeSelf != on) hb._go.SetActive(on);
                }
            }
            catch { /* 忽略 */ }
        }

        /// <summary>只切物理碰撞网格，**不动 hitbox**。</summary>
        private static void SetMeshColliders(ObjectBase veh, bool on)
        {
            try
            {
                var obp = veh != null ? veh._obp : null;
                if (obp == null || obp._meshCollidersParent == null) return;
                if (obp._meshCollidersParent.activeSelf != on) obp._meshCollidersParent.SetActive(on);
            }
            catch { /* 忽略 */ }
        }
    }
}
