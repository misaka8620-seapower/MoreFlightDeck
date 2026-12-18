using System;
using System.Collections.Generic;
using SeaPower;
using SeapowerUI.ViewModels;
using UniRx;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// **航空管制**面板的飞行操作（用户 2026-10-13 需求）：
    ///   · 设置飞行高度 —— **原版**（直接用原版的 `ObjectAltitude` 菜单项，语义/文案/告警/语音全一致）；
    ///   · 设置速度 —— **原版**（`ObjectSpeed`，飞机走 `ConstantMach`）；
    ///   · 盘旋等待 —— 在飞机**前方 1 海里**生成一个**边长 1.5 海里**、高度＝飞机当前高度的正方形航点，
    ///     并用原版那套"**航点循环**"机制（最后一个点的 `_waypointsData` 放整条航线副本，
    ///     见 `PatrolZone.cs:381` / `GoToWaypointTask.cs:467-475`）让它一圈接一圈地飞，**不用 mod 每帧重发**；
    ///   · 指定路点 / 连续放置路点 —— **原版**做法：`RemoveWaypoints()` + `setWaypointTask(GeoPosition)`
    ///     （照 `UnitSelectedState.HandleUnit`，见其 line 426/432；连续放置＝不先清空、直接追加）。
    /// </summary>
    internal static class DeckOpsFlight
    {
        /// <summary>盘旋正方形：圆心在机头前方多远（海里）。</summary>
        private const float HoldAheadNm = 1f;
        /// <summary>盘旋正方形边长（海里）。用户 2026-10-14："将盘旋边长改为 3 海里"。</summary>
        private const float HoldSideNm = 3f;

        /* ──────────────────────────────────────────────────────────────
         *  右键菜单
         * ────────────────────────────────────────────────────────────── */

        /// <summary>组一份"飞行操作"菜单（高度 / 速度 / 盘旋等待 / 返回编队）。</summary>
        /// <param name="beforeCommand">
        /// **每一项真正执行前**先跑的钩子（用户 2026-10-14："应该我下指令才召回，而不是我右键就直接召回了"）
        /// —— 小队场景传"召回僚机"：右键只弹菜单，点哪一项才召回 + 执行。
        /// 有子菜单的项（高度/速度）会**递归到叶子项**，所以选高度、选速度同样先召回。
        /// </param>
        public static TrulyObservableCollection<ContextMenuItem> MenuItems(ObjectBase veh, Action beforeCommand = null)
        {
            var items = new TrulyObservableCollection<ContextMenuItem>();
            if (veh == null) return items;

            // ① 高度：**照原版 `ObjectAirVehicleAltitudeViewModel` 的构造** —— 档位来自机型 ini 的
            //    `_presetAltitudes`，**从高到低倒序**列出（原版就是 `Length-1 → 0`）。
            //    这些项本身就走原版 `setPresetHeight(idx, updateAltForWaypoints: true)`
            //    ⇒ **当前高度与后续路点一起改**（用户 2026-10-14："应为当前与后续路点同步参数"）。
            try
            {
                var alt = new TrulyObservableCollection<ContextMenuItem>();
                var ac = veh as Aircraft;
                var helo = veh as Helicopter;
                if (ac != null && ac.Ap != null && ac.Ap._presetAltitudes != null)
                {
                    for (int i = ac.Ap._presetAltitudes.Length - 1; i >= 0; i--) alt.Add(new ObjectAltitude(ac, i));
                }
                else if (helo != null && helo._hp != null && helo._hp._presetAltitudes != null)
                {
                    for (int i = helo._hp._presetAltitudes.Length - 1; i >= 0; i--) alt.Add(new ObjectAltitude(helo, i));
                }
                if (alt.Count > 0)
                    items.Add(new ContextMenuItem(DeckOpsUiText.T("AtcAltitude", "飞行高度", "Altitude"), alt, null));
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 高度菜单异常: " + e.Message); }

            // ② 速度：**照原版 `ObjectAircraftVelocity` 的构造** —— 只列 `_numberOfSpeedValues` 以内的档，
            //    **跳过第 0 档**（原版循环是 `n-1 → 1`），并且**倒序**（快 → 慢）；
            //    有 `_speedValueNames` 的走带下标的项、否则走枚举项；再带上"当前是这一档"的勾选
            //    （`_telegraph == i`）。项本身走原版 `SetSpeedCommand(ConstantMach)` + `UpdateAlignmentSpeeds`。
            try
            {
                var spd = new TrulyObservableCollection<ContextMenuItem>();
                var ac2 = veh as Aircraft;
                if (ac2 != null && ac2.Ap != null && ac2.Ap._speedValuesInMach != null)
                {
                    int n = ac2.Ap._numberOfSpeedValues;
                    if (n <= 0 || n > ac2.Ap._speedValuesInMach.Length) n = ac2.Ap._speedValuesInMach.Length;
                    for (int i = n - 1; i > 0; i--)
                    {
                        var isChecked = new ReactiveProperty<bool>(ac2._telegraph == i).ToReadOnlyReactiveProperty();
                        bool named = ac2.Ap._speedValueNames != null && i < ac2.Ap._speedValueNames.Length
                                     && !string.IsNullOrEmpty(ac2.Ap._speedValueNames[i]);
                        if (named) spd.Add(new ObjectSpeed(ac2, i, isChecked));
                        else spd.Add(new ObjectSpeed(ac2, (ObjectSpeed.SpeedSettingsAircraft)i, isChecked));
                    }
                }
                // （直升机原版走"节"档 telegraph，与固定翼的 Mach 档不是同一套 `ObjectSpeed`；
                //   本面板只给固定翼列速度档，直升机不给这一项。）
                if (spd.Count > 0)
                    items.Add(new ContextMenuItem(DeckOpsUiText.T("AtcSpeed", "速度", "Speed"), spd, null));
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 速度菜单异常: " + e.Message); }

            // ③ 盘旋等待 / 返回基地 / 返回编队 / 清除航线
            items.Add(new ContextMenuItem(
                DeckOpsUiText.T("AtcHold", "盘旋等待", "Hold pattern"),
                null, new DelegateCommand(_ => Hold(veh))));

            // ★「返回基地」（用户 2026-10-14）：原版右键 Orders 里那一项 ——
            //   `setOrder(Order.Type.ReturnToBase, homeBase, displayOrderText: true)`（`AI.cs:943-954` 同款）。
            items.Add(new ContextMenuItem(
                DeckOpsUiText.T("AtcRTB", "返回基地", "Return to base"),
                null, new DelegateCommand(_ => ReturnToBase(veh)),
                HasHomeBase(veh)));

            items.Add(new ContextMenuItem(
                DeckOpsUiText.T("AtcReturnForm", "返回编队", "Return to formation"),
                null, new DelegateCommand(_ => ReturnToFormation(veh)),
                IsInFormation(veh)));

            // ★「脱离编队」（用户 2026-10-14："速度被定死改不了"）：与「返回编队」互为逆操作 ——
            //   点了它就自己飞，编队不再接管这架的速度/位置（指定路点、改速度时也会自动这么做）。
            items.Add(new ContextMenuItem(
                DeckOpsUiText.T("AtcLeaveForm", "脱离编队", "Leave formation"),
                null, new DelegateCommand(_ => LeaveFormation(veh)),
                IsFollowingFormation(veh)));

            items.Add(new ContextMenuItem(
                DeckOpsUiText.T("AtcClearRoute", "清除航线", "Clear route"),
                null, new DelegateCommand(_ => { try { veh.RemoveWaypoints(); } catch { } })));

            WrapBeforeCommand(items, beforeCommand);
            return items;
        }

        /// <summary>
        /// 这架飞机**现在能不能接受飞行操作**（用户 2026-10-14："选择的飞机降落锁定后不能点操作"）。
        ///
        /// ⚠ **不能直接用 `CanAcceptOrders`**（用户 2026-10-14 报："已经升空的飞机我没法下达指令"）：
        /// 那个属性是给**甲板调度**用的，`IsParked` 之外（`Airborne`/`Approaching`/`Launching`）一律为假
        /// ⇒ 会把整块 ATC 飞行菜单（高度/速度/盘旋/返航/路点）全锁死。
        /// 所以分两摊：
        ///   · **在甲板上的** → 走甲板那套 `CanAcceptOrders`（降落锁定 / 作业中 ⇒ 不许点）；
        ///   · **已经升空的**（`Launching`/`Airborne`/`Approaching`）→ **一律放行** —— 甲板锁定与它无关。
        /// 非 mod 管的飞机（比如 AI 的）也一律放行。
        /// </summary>
        public static bool CanOperate(ObjectBase veh)
        {
            try
            {
                if (veh == null) return false;
                DeckOpsAircraft e;
                if (!FlightDeckOpsRuntime.TryGet(veh, out e) || e == null) return true;
                switch (e.Phase)
                {
                    case DeckOpsPhase.Hangar:
                    case DeckOpsPhase.MovingToSlot:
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
                        return e.CanAcceptOrders;      // 在甲板/机库里：按甲板那套门
                    default:
                        return true;                   // Launching / Airborne / Approaching：在飞，随便下
                }
            }
            catch { return true; }
        }

        /// <summary>不能操作时的原因（给状态栏用）。</summary>
        public static string BlockReason(ObjectBase veh)
        {
            try
            {
                if (CanOperate(veh)) return "";
                DeckOpsAircraft e;
                if (veh != null && FlightDeckOpsRuntime.TryGet(veh, out e) && e != null)
                    return e.OrderBlockReason;
            }
            catch { /* 忽略 */ }
            return "";
        }

        private static ReadOnlyReactiveProperty<bool> HasHomeBase(ObjectBase veh)
        {
            bool b = false;
            try { b = veh != null && veh._homeBase != null; } catch { }
            return new ReactiveProperty<bool>(b).ToReadOnlyReactiveProperty();
        }

        /// <summary>原版「返回基地」：`Order.ReturnToBase`（AI 那边也是这一句，`AI.cs:943-954`）。</summary>
        public static bool ReturnToBase(ObjectBase veh)
        {
            try
            {
                if (veh == null || veh._homeBase == null) return false;
                veh.setOrder(Order.Type.ReturnToBase, veh._homeBase, true);
                FlightDeckOpsDebug.Info("FlightDeckOps: " + Name(veh) + " 返回基地");
                return true;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: 返回基地失败: " + e.Message);
                return false;
            }
        }

        /// <summary>这架**正跟着编队**（"脱离编队"那一项据此启用）。</summary>
        private static ReadOnlyReactiveProperty<bool> IsFollowingFormation(ObjectBase veh)
        {
            bool b = false;
            try { b = veh != null && veh.Formation != null && veh.FollowingFormation; } catch { }
            return new ReactiveProperty<bool>(b).ToReadOnlyReactiveProperty();
        }

        private static ReadOnlyReactiveProperty<bool> IsInFormation(ObjectBase veh)
        {
            bool b = false;
            try { b = veh != null && veh.Formation != null; } catch { }
            return new ReactiveProperty<bool>(b).ToReadOnlyReactiveProperty();
        }

        /* ──────────────────────────────────────────────────────────────
         *  盘旋等待
         * ────────────────────────────────────────────────────────────── */

        /// <summary>
        /// 在飞机**前方 1 海里**摆一个**边长 1.5 海里**的正方形航线，拐角 4 个点，
        /// 高度＝飞机**当前高度**（用世界 y，和 `GeoPosition._height` 同一套单位）。
        /// 最后一个点挂上整条航线的副本 ⇒ 原版到达时会自动重排 ⇒ **无限循环**（与排队区同一机制）。
        /// </summary>
        public static bool Hold(ObjectBase veh)
        {
            try
            {
                if (veh == null || veh.transform == null) return false;
                var p = veh.transform.position;
                var fwd = veh.transform.forward; fwd.y = 0f;
                if (fwd.sqrMagnitude < 0.0001f) fwd = Vector3.forward;
                fwd.Normalize();
                var right = new Vector3(fwd.z, 0f, -fwd.x);          // 水平右

                float ahead = HoldAheadNm * DeckOpsAtcView.UnitsPerNm;
                float half = HoldSideNm * 0.5f * DeckOpsAtcView.UnitsPerNm;
                var c = p + fwd * ahead;
                var corners = new[]
                {
                    c + fwd * half - right * half,
                    c + fwd * half + right * half,
                    c - fwd * half + right * half,
                    c - fwd * half - right * half,
                };

                veh.RemoveWaypoints();
                for (int i = 0; i < corners.Length; i++)
                {
                    GeoPosition geo = Utils.worldPositionFromUnityToLongLat(corners[i], Globals._currentCenterTile);
                    geo._height = p.y;                                // 当前高度
                    veh.setWaypointTask(geo, "AtcHold" + i, WaypointData.WaypointHeightState.Number);
                }
                // ★ 原版那套"航点循环"（`PatrolZone.cs:381` 同样写法）：最后一个点带上整条航线副本
                var last = veh.GetLastWaypoint();
                if (last != null) last._waypointsData = veh.ExportWaypoints();

                FlightDeckOpsDebug.Info("FlightDeckOps: " + Name(veh) + " 盘旋等待（前方 1 nm 正方形，边长 1.5 nm）");
                return true;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: 盘旋等待失败: " + e.Message);
                return false;
            }
        }

        /* ──────────────────────────────────────────────────────────────
         *  路点
         * ────────────────────────────────────────────────────────────── */

        /// <summary>
        /// 指定路点（照原版 `UnitSelectedState`）：
        /// <paramref name="append"/>＝false → 先 `RemoveWaypoints()` 再排新点（＝原版"指定路点"）；
        /// true → 直接追加（＝原版按住 Shift 的"连续放置路点"）。
        /// </summary>
        public static bool AssignWaypoint(ObjectBase veh, GeoPosition geo, bool append)
        {
            try
            {
                if (veh == null) return false;
                // 高度照原版那把尺子：路点高度取**该机当前的期望高度**（`unitSelectedState` 也是这么取）
                try { geo._height = veh.DesiredAltitude.Value; } catch { /* 取不到就用调用方给的 */ }
                // ★ **自己飞就别让编队拽**（用户 2026-10-14："飞机莫名其妙设定一个最大速度，我修改还改不了"）：
                //   僚机还在编队里（`station.UnitActsIndependently == false`）时，编队逻辑每帧把它往站位上拉，
                //   玩家改的速度/航向立刻被覆盖 —— 看着就是"速度被定死、改不了"。
                //   原版也是这么做的：玩家改航速/单独下令时先 `Formation.MakeUnitActIndependently`
                //   （见 `InputHandler.cs:1788`、`InitScoutOrder.cs:63`）。
                LeaveFormation(veh);
                if (!append) veh.RemoveWaypoints();
                veh.setWaypointTask(geo);
                FlightDeckOpsDebug.Info("FlightDeckOps: " + Name(veh) + (append ? " 追加路点" : " 指定路点")
                    + " " + geo._latitude.ToString("0.###") + "," + geo._longitude.ToString("0.###"));
                return true;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: 指定路点失败: " + e.Message);
                return false;
            }
        }

        /* ──────────────────────────────────────────────────────────────
         *  返回编队
         * ────────────────────────────────────────────────────────────── */

        /// <summary>原版的「返回编队」（＝右键菜单里那一项，`UnitFormation.ReturnToFormation`）。</summary>
        public static bool ReturnToFormation(ObjectBase veh)
        {
            try
            {
                if (veh == null) return false;
                var f = veh.Formation;
                if (f == null) return false;
                f.ReturnToFormation(veh, true);
                FlightDeckOpsDebug.Info("FlightDeckOps: " + Name(veh) + " 返回编队");
                return true;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: 返回编队失败: " + e.Message);
                return false;
            }
        }

        /// <summary>
        /// **让这一架脱离编队、自己飞**（原版 `UnitFormation.MakeUnitActIndependently`）。
        ///
        /// 为什么需要（用户 2026-10-14："飞机会莫名其妙设定一个最大速度，我修改还改不了"）：
        /// `ReturnToFormation` 会把 `station.UnitActsIndependently` 置回 false，此后**编队逻辑接管**
        /// 这架的位置与速度（僚机追长机），玩家在速度菜单里改的值会被立刻压回去。
        /// 指定路点/改速度前先脱离，玩家才真的说了算。
        /// </summary>
        public static bool LeaveFormation(ObjectBase veh)
        {
            try
            {
                if (veh == null || veh.Formation == null) return false;
                if (!veh.FollowingFormation) return false;      // 本来就没跟着编队
                veh.Formation.MakeUnitActIndependently(veh);
                FlightDeckOpsDebug.Info("FlightDeckOps: " + Name(veh) + " 脱离编队（自己飞）");
                return true;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 脱离编队异常: " + e.Message);
                return false;
            }
        }

        /// <summary>
        /// 把菜单里**每一条可点的项**的命令包一层：执行前先跑 <paramref name="before"/>。
        /// 有子菜单的项（高度 / 速度）本身没有命令，递归进 <see cref="ContextMenuItem.Items"/> 处理叶子项。
        /// </summary>
        private static void WrapBeforeCommand(TrulyObservableCollection<ContextMenuItem> items, Action before)
        {
            if (items == null || before == null) return;
            try
            {
                for (int i = 0; i < items.Count; i++)
                {
                    var it = items[i];
                    if (it == null) continue;
                    if (it.Items != null && it.Items.Count > 0) { WrapBeforeCommand(it.Items, before); continue; }
                    var orig = it.Command;
                    if (orig == null) continue;
                    it.Command = new DelegateCommand(_ =>
                    {
                        try { before(); } catch { /* 召回失败不挡命令 */ }
                        try { orig.Execute(null); } catch { /* 原版项自己会打日志 */ }
                    });
                }
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 菜单命令包装异常: " + e.Message); }
        }

        private static string Name(ObjectBase ob)
        {
            try { return ob != null && ob.Name != null ? ob.Name.Value : "?"; }
            catch { return "?"; }
        }
    }
}
