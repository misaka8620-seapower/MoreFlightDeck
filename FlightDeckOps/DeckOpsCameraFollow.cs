using System;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// 「视线跟随」**开关**：开了就每帧让**相机的视线中心**朝向**当前选中的那架飞机**
    /// （**没选飞机＝等同关**）；关了立刻不再碰相机（玩家自己的镜头操作照旧）。
    /// 用户 2026-10-11："镜头跟随应该改成开关，开后始终朝向当前选择的飞机（没有选就等同于关），关就恢复"。
    ///
    /// 只改相机的**朝向**（位置、缩放、玩家输入都不碰）——
    /// 相当于"视线中心锁定在这架飞机上"，而**游戏选中的单位不变**。
    ///
    /// 为什么不能借用原版的 Follow 模式：`FollowCamera` 每帧读 `RenderPosition.SelectedObject`
    /// （`FollowCamera.cs:95/618`），而那个属性的 getter 读的就是 UI 用的 `DisplayedObject`
    /// —— 相机一跟随，游戏就认为"选中了这架飞机"，单位状态面板会跟着切走，我们植入的面板就消失了。
    /// </summary>
    internal static class DeckOpsCameraFollow
    {
        /// <summary>开关（面板上那个"视线跟随"勾选框）。</summary>
        public static bool Enabled;

        /// <summary>
        /// 面板注册进来的"当前选中单位"取法 —— 每帧**现取**（而不是把某一架钉死），
        /// 所以玩家在地图上换选一架，镜头就跟着换。返回 null（没选）＝这一帧不跟。
        /// </summary>
        public static Func<ObjectBase> SelectionProvider;

        public static void Clear() { Enabled = false; }

        /// <summary>上一次看到的"游戏当前选中单位"（用来发现**切换单位**）。</summary>
        private static ObjectBase _lastGameSel;
        private static bool _selInit;

        /// <summary>
        /// **切换单位时把视线跟随清掉**（用户 2026-10-13："在切换单位时，应该清理视线跟随功能"）。
        /// 判据＝游戏自己那个"当前选中单位"（`RenderPosition.getSelectedObject()`，也就是单位面板显示的那个）
        /// 发生了变化 —— 玩家换了单位还让镜头死盯着上一艘船的飞机显然不对。
        /// 关掉之后面板上那个勾选框会在下一次刷新时自动跟着取消（见 `DeckOpsPanelRoot.Refresh`）。
        /// </summary>
        private static void WatchUnitSwitch()
        {
            try
            {
                var rp = Singleton<RenderPosition>.Instance;
                var cur = rp != null ? rp.getSelectedObject() : null;
                if (!_selInit) { _selInit = true; _lastGameSel = cur; return; }
                if (ReferenceEquals(cur, _lastGameSel)) return;
                _lastGameSel = cur;
                if (Enabled)
                {
                    Clear();
                    FlightDeckOpsDebug.Info("FlightDeckOps: 切换了单位 → 已关闭视线跟随");
                }
            }
            catch { /* 忽略 */ }
        }

        /// <summary>每帧（由 `CameraManager.OnLateUpdate` 的 Postfix 调）。</summary>
        public static void Apply()
        {
            try
            {
                WatchUnitSwitch();                        // 先看有没有换单位（换了就顺手关掉）
                if (!Enabled) return;                     // 关：一个字都不改（这就是"恢复"）
                var t = Resolve();
                if (t == null || t.IsDestroyed) return;   // 没选飞机 ＝ 等同于关
                var cam = Camera.main;
                if (cam == null) return;
                Vector3 to = t.transform.position - cam.transform.position;
                if (to.sqrMagnitude < 1e-4f) return;
                cam.transform.rotation = Quaternion.LookRotation(to.normalized, Vector3.up);
            }
            catch { /* 忽略 */ }
        }

        private static ObjectBase Resolve()
        {
            var p = SelectionProvider;
            if (p == null) return null;
            try { return p(); } catch { return null; }
        }

        [HarmonyPatch(typeof(CameraManager), nameof(CameraManager.OnLateUpdate))]
        internal static class Patch
        {
            private static void Postfix() { Apply(); }
        }
    }
}
