using System.Collections.Generic;
using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// **停机位被占用时，禁用指定的舰船武器系统**（用户 2026-10-12：
    /// "能为停机位标记被占用时，禁用某个武器系统，比如 WeaponSystem1"）。
    ///
    /// 词条写在该停机位的段里：`DeckOpsDisableWeapons=WeaponSystem1,WeaponSystem2`（舰船 ini 的
    /// `[WeaponSystemN]` 段名）。判据＝**停着或正要去**（`DeckOpsZones.SpotClaimedBy`，与"占用"同一套）：
    ///   · 占用 → 这些系统 `_isOffline = true`；
    ///   · 空出 → `_isOffline = false`。
    /// 是**双向同步**（不是"只恢复自己关过的"）：`_isOffline` 会随存档落盘，若"占用中存档 → 读档"，
    /// 只恢复自己关过的会让武器**永久锁死**；而作者把系统列进本词条，本身就是"这位置占着才关"的声明。
    /// ⚠ 同一艘船若还用原版 Trigger 的 Enable/Disable Weapon Systems 控同一批系统，两边会互相覆盖。
    ///
    /// 为什么用 `_isOffline`：它就是原版"禁用武器系统"的开关（`Trigger` 的
    /// Enable/Disable Weapon Systems 也是设它），且被 AI 选武器（`ObjectBase.IsOperableMount` /
    /// `WeaponSelector` / `AI`）、CIWS/火炮/发射器更新、UI 状态一并认。
    /// </summary>
    internal static class DeckOpsWeaponLock
    {
        /// <summary>挂了本 mod 的甲板（在 Gate 补丁里登记）。</summary>
        private static readonly List<FlightDeck> Decks = new List<FlightDeck>();
        private static float _next;

        public static void Register(FlightDeck deck)
        {
            try
            {
                if (deck == null) return;
                for (int i = 0; i < Decks.Count; i++) if (ReferenceEquals(Decks[i], deck)) return;
                Decks.Add(deck);
            }
            catch { /* 忽略 */ }
        }

        /// <summary>低频巡检（0.25 s 一次就够：占用变化不需要帧级实时）。</summary>
        public static void Tick()
        {
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 0.25f;
            for (int i = Decks.Count - 1; i >= 0; i--)
            {
                var deck = Decks[i];
                if (deck == null) { Decks.RemoveAt(i); continue; }
                try { ApplyDeck(deck); }
                catch { /* 忽略单舰异常 */ }
            }
        }

        private static void ApplyDeck(FlightDeck deck)
        {
            DeckOpsProfile prof;
            if (!DeckOpsRegistry.TryGet(deck, out prof) || prof == null) return;
            if (prof.DisableWeapons == null || prof.DisableWeapons.Count == 0) return;

            var ship = deck._baseObject;
            if (ship == null || ship._obp == null) return;

            // mod 被关掉 / 该舰没启用 → 全部恢复（别把武器一直锁着）
            bool enabled = DeckOpsRegistry.IsEnabled(deck);

            foreach (var kv in prof.DisableWeapons)
            {
                bool occ = enabled && DeckOpsZones.SpotClaimedBy(deck, kv.Key, null) != null;
                var names = kv.Value;
                for (int i = 0; i < names.Count; i++)
                {
                    var ws = FindWeapon(ship, names[i]);
                    if (ws == null) continue;
                    if (occ) { if (!ws._isOffline) ws._isOffline = true; }
                    else     { if (ws._isOffline)  ws._isOffline = false; }
                }
            }
        }

        /// <summary>按 ini 段名（`WeaponSystemN`）在舰船的武器系统里找一个。</summary>
        private static WeaponSystem FindWeapon(ObjectBase ship, string section)
        {
            try
            {
                if (string.IsNullOrEmpty(section) || ship._obp == null || ship._obp._systems == null) return null;
                var systems = ship._obp._systems;
                for (int i = 0; i < systems.Count; i++)
                {
                    var ws = systems[i] as WeaponSystem;
                    if (ws != null && string.Equals(ws._sectionName, section, System.StringComparison.OrdinalIgnoreCase))
                        return ws;
                }
            }
            catch { /* 忽略 */ }
            return null;
        }
    }
}
