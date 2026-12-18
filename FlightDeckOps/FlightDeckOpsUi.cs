using System;
using System.Collections.Generic;
using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// 甲板作业管理面板（**Alt+F11**，可在 flightdeckops.cfg 里改 TogglePanel）。
    ///
    /// 这里就是玩家"指派飞机"的地方：
    ///   · 升降机待命的飞机 → 去加油区 / 整备区 / 仅存放区；
    ///   · 整备区里选挂载（含 Empty，可任意互转）；
    ///   · 加油区里改加油流量；
    ///   · 油量 ≥ 15% 的飞机 → 派往起飞位；
    ///   · 升降机上的飞机 → 回收进机库。
    ///
    /// 文字默认中文；cfg 里 ChineseUi=0 切英文。
    /// </summary>
    internal static class FlightDeckOpsUi
    {
        private static Rect _win = new Rect(340f, 110f, 520f, 560f);
        private static Vector2 _scroll;
        private static readonly Dictionary<DeckOpsAircraft, string> _fuelRateEdit = new Dictionary<DeckOpsAircraft, string>();
        private static bool _showFlag = true;
        private static string _shipFilter = "";
        private static Vector2 _shipScroll;

        private static bool Cn => FlightDeckOpsConfig.Loaded == null || FlightDeckOpsConfig.Loaded.ChineseUi;

        private static string T(string cn, string en) => Cn ? cn : en;

        public static void Draw(ref bool show)
        {
            _win = GUI.Window(0x7D0F, _win, DrawWindow, T("飞行甲板作业", "Flight Deck Ops"));
            show = _showFlag;
        }

        private static void DrawWindow(int id)
        {
            var cfg = FlightDeckOpsConfig.Loaded;

            GUILayout.BeginVertical();

            GUILayout.Label(T("触发器：舰船 ini [FlightDeck] DeckOps=1 才生效",
                              "Trigger: only vessels with [FlightDeck] DeckOps=1 are affected"));

            if (cfg != null)
            {
                GUILayout.BeginHorizontal();
                cfg.Enabled = GUILayout.Toggle(cfg.Enabled, T(" mod 总开关", " master switch"));
                if (GUILayout.Button(T("中文", "EN"), GUILayout.Width(50f)))
                {
                    cfg.ChineseUi = !cfg.ChineseUi;
                }
                GUILayout.EndHorizontal();
            }

            GUILayout.Space(4f);

            // 底图快照：**mod 自己渲染**场景里的舰船俯视图（不依赖游戏内甲板布局编辑器）
            GUILayout.Label(T("—— 甲板俯视快照（浏览器编辑器当底图用）——",
                              "—— Deck top view snapshot ——"));
            DeckOpsSnapshotExport.AutoRefreshIfStale();
            GUILayout.BeginHorizontal();
            _shipFilter = GUILayout.TextField(_shipFilter ?? "", GUILayout.Width(150f));
            if (GUILayout.Button(T("刷新单位", "Refresh"), GUILayout.Width(80f)))
            {
                DeckOpsSnapshotExport.Refresh();
            }
            if (GUILayout.Button(T("渲染并导出", "Render & export"), GUILayout.Width(120f)))
            {
                DeckOpsSnapshotExport.TryExport();
            }
            GUILayout.EndHorizontal();

            var ships = FilteredShips();
            if (ships.Count == 0)
            {
                GUILayout.Label(T("（列表空：先进入一个含舰船/飞机的场景，再点“刷新单位”。✈ = 飞机，导出的图带枢轴标记，可单独导进编辑器当参考图）",
                                  "(empty — load a scenario with ships/aircraft, then Refresh. ✈ = aircraft: the image gets a pivot marker and can be imported into the editor as a reference)"));
            }
            _shipScroll = GUILayout.BeginScrollView(_shipScroll, GUILayout.Height(96f));
            for (int i = 0; i < ships.Count; i++)
            {
                var ob = ships[i];
                bool sel = ReferenceEquals(ob, DeckOpsSnapshotExport.Selected);
                if (GUILayout.Button((sel ? "▶ " : "    ") + DeckOpsTopView.Label(ob)))
                {
                    DeckOpsSnapshotExport.Select(ob);
                }
            }
            GUILayout.EndScrollView();

            if (!string.IsNullOrEmpty(DeckOpsSnapshotExport.LastMessage))
            {
                GUILayout.Label(DeckOpsSnapshotExport.LastMessage);
            }

            GUILayout.Space(4f);
            GUILayout.Label(T("—— 受管飞机 ——", "—— Managed aircraft ——"));

            var list = FlightDeckOpsRuntime.Snapshot();
            if (list.Count == 0)
            {
                GUILayout.Label(T("（当前没有飞机在流程里）", "(no aircraft in the flow)"));
            }

            _scroll = GUILayout.BeginScrollView(_scroll, GUILayout.Height(470f));
            for (int i = 0; i < list.Count; i++)
            {
                DrawEntry(list[i]);
            }
            GUILayout.EndScrollView();

            GUILayout.Space(4f);
            if (GUILayout.Button(T("关闭", "Close"))) _showFlag = false;

            GUILayout.EndVertical();
            GUI.DragWindow(new Rect(0f, 0f, _win.width, 22f));
        }

        /// <summary>按过滤词筛出要显示的舰船（空 = 全部）。</summary>
        private static List<ObjectBase> FilteredShips()
        {
            var all = DeckOpsSnapshotExport.Ships;
            string f = (_shipFilter ?? "").Trim();
            if (f.Length == 0) return all;
            var outList = new List<ObjectBase>();
            for (int i = 0; i < all.Count; i++)
            {
                var ob = all[i];
                if (ob != null && DeckOpsTopView.Label(ob).IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    outList.Add(ob);
                }
            }
            return outList;
        }

        private static void DrawEntry(DeckOpsAircraft e)
        {
            if (e == null || e.Vehicle == null) return;

            GUILayout.BeginVertical(GUI.skin.box);

            // 标题：名称 [阶段] 位置
            string where = "";
            if (e.CurrentSection != null && e.CurrentSection.StartsWith("Elevator", StringComparison.OrdinalIgnoreCase))
            {
                int si = DeckOpsElevatorMulti.SlotIndexOf(e.Vehicle);
                if (si >= 0) where += T(" 位" + (si + 1), " slot" + (si + 1));
            }
            if (!string.IsNullOrEmpty(e.CurrentSection))
            {
                where = "  @" + e.CurrentSection;
                var ft = e.CurrentSpotFeatures;
                if (ft != DeckOpsFeature.None) where += "[" + DeckOpsProfile.FeatureText(ft) + "]";
            }
            GUILayout.Label(e.DisplayName + where + "   [" + PhaseText(e.Phase) + "]");

            // 机型 / 挂载 / 油量
            string kind = (e.Vehicle is Helicopter) ? T("直升机", "rotary") : T("固定翼", "fixed-wing");
            string installed = string.IsNullOrEmpty(e.InstalledLoadoutName) ? T("空", "empty") : e.InstalledLoadoutName;
            GUILayout.Label(kind + T("  挂载:", "  loadout: ") + installed
                + T("  油量:", "  fuel: ") + DeckOpsZones.FuelFraction(e).ToString("P0")
                + T("  翼:", "  wings: ") + (e.WingsFolded ? T("折叠", "folded") : T("展开", "extended")));

            // 进度条
            if (cfg_showProgress() && (e.ServiceDuration > 0f || e.FuelDuration > 0f))
            {
                float p = e.Phase == DeckOpsPhase.AtFueling ? e.FuelProgress : e.ServiceProgress;
                if (p > 0f && p < 1f)
                {
                    Rect r = GUILayoutUtility.GetRect(10f, 16f, GUILayout.ExpandWidth(true));
                    GUI.Box(r, "");
                    GUI.Box(new Rect(r.x, r.y, r.width * p, r.height), p.ToString("P0"));
                }
            }

            // 降落后锁定
            if (e.LockdownRemaining > 0f)
            {
                GUILayout.Label(T("降落后不可操作，剩 ", "Post-landing lockdown, ") + e.LockdownRemaining.ToString("0") + "s");
            }

            // 整备区选挂载（含 Empty）
            if (e.Phase == DeckOpsPhase.AtRearming || e.Phase == DeckOpsPhase.MovingToZone && e.TargetZone == DeckOpsRole.Rearming)
            {
                DrawLoadoutPicker(e);
            }

            // 加油区流量
            if (e.Phase == DeckOpsPhase.AtFueling)
            {
                DrawFuelRate(e);
            }

            // 指令按钮
            GUILayout.BeginHorizontal();
            bool canOrder = e.CanAcceptOrders;

            GUI.enabled = canOrder && e.CurrentZone != DeckOpsRole.Fueling;
            if (GUILayout.Button(T("加油区", "Fuel"), GUILayout.Width(70f))) DeckOpsZones.AssignZone(e, DeckOpsRole.Fueling);

            GUI.enabled = canOrder && e.CurrentZone != DeckOpsRole.Rearming;
            if (GUILayout.Button(T("整备区", "Rearm"), GUILayout.Width(70f))) DeckOpsZones.AssignZone(e, DeckOpsRole.Rearming);

            GUI.enabled = canOrder && e.CurrentZone != DeckOpsRole.Parking;
            if (GUILayout.Button(T("存放区", "Park"), GUILayout.Width(70f))) DeckOpsZones.AssignZone(e, DeckOpsRole.Parking);

            GUI.enabled = canOrder;
            float need = DeckOpsTuning.LaunchFuelThreshold(e.Deck);
            bool enoughFuel = DeckOpsZones.FuelFraction(e) >= need;
            if (GUILayout.Button(enoughFuel ? T("起飞位", "Launch") : T("油量不足", "Low fuel"), GUILayout.Width(80f)))
            {
                Deal_AssignLaunch(e);
            }

            // 升降机回收 / 机翼
            GUI.enabled = e.Phase == DeckOpsPhase.OnElevator;
            if (GUILayout.Button(T("回收", "Recall"), GUILayout.Width(60f))) DeckOpsLanding.RecallToHangar(e);

            GUI.enabled = true;
            GUILayout.EndHorizontal();

            GUILayout.EndVertical();
        }

        private static void DrawLoadoutPicker(DeckOpsAircraft e)
        {
            GUILayout.Label(T("选择挂载（含空挂）：", "Select loadout (incl. Empty):"));
            var vt = e.VehicleType;
            if (vt == null || vt._loadouts == null || vt._loadouts.Count == 0)
            {
                GUILayout.Label(T("（该机型无可用挂载表）", "(no loadout table)"));
                return;
            }

            int cur = Mathf.Clamp(e.LoadoutIndex, 0, vt._loadouts.Count - 1);
            GUILayout.BeginHorizontal();
            int now = (int)GUILayout.HorizontalSlider(cur, 0f, vt._loadouts.Count - 1, GUILayout.Width(220f));
            if (now != cur) SetLoadout(e, now);

            var l = vt._loadouts[Mathf.Clamp(now, 0, vt._loadouts.Count - 1)];
            string nm = l != null ? (string.IsNullOrEmpty(l.DisplayName) ? l.Name : l.DisplayName) : ("#" + now);
            GUILayout.Label(" " + nm);
            GUILayout.EndHorizontal();

            if (e.Phase == DeckOpsPhase.AtRearming && e.ServiceDuration > 0f)
            {
                GUILayout.Label(T("整备中…", "Servicing…") + " " + e.ServiceProgress.ToString("P0"));
            }
        }

        private static void DrawFuelRate(DeckOpsAircraft e)
        {
            if (!_fuelRateEdit.TryGetValue(e, out string txt))
            {
                txt = DeckOpsFuel.EffectiveRate(e).ToString("0");
                _fuelRateEdit[e] = txt;
            }

            // 本舰自己的流量（来自舰船 ini 的 FuelRate；没写才回退到 cfg）—— 让"逐舰定义"看得见
            float shipRate = DeckOpsTuning.FuelRate(e.Deck);
            string srcKey = "FuelRate=" + shipRate.ToString("0");
            bool fromIni = DeckOpsTuning.FuelRateFromIni(e.Deck);
            GUILayout.Label(T("本舰 " + srcKey + " kg/s", "ship " + srcKey + " kg/s")
                + (fromIni ? T("（舰船 ini 逐舰定义）", " (per-ship, from ini)")
                           : T("（cfg 全局回退）", " (global cfg fallback)")));

            GUILayout.BeginHorizontal();
            GUILayout.Label(T("加油流量 kg/s:", "Fuel rate kg/s:"), GUILayout.Width(120f));
            string nt = GUILayout.TextField(txt, GUILayout.Width(80f));
            if (nt != txt)
            {
                _fuelRateEdit[e] = nt;
                if (float.TryParse(nt, out float v) && v >= 0f)
                {
                    e.FuelRateOverride = v;
                    DeckOpsFuel.OnRateChanged(e);
                }
            }
            GUILayout.Label(T(" 剩余 ", " eta ") + Mathf.Max(0f, e.FuelDuration - e.FuelElapsed).ToString("0") + "s");
            GUILayout.EndHorizontal();
        }

        private static void SetLoadout(DeckOpsAircraft e, int idx)
        {
            e.LoadoutIndex = idx;
            try
            {
                var vt = e.VehicleType;
                e.LoadoutName = (vt != null && vt._loadouts != null
                                 && idx >= 0 && idx < vt._loadouts.Count && vt._loadouts[idx] != null)
                    ? vt._loadouts[idx].Name : "";
            }
            catch { e.LoadoutName = ""; }

            FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 选定挂载 -> " + e.LoadoutName + " (idx=" + idx + ")");
            DeckOpsService.OnLoadoutChosen(e);
        }

        /// <summary>起飞位：油量不足时给一句提示（按钮本身不做二次确认）。</summary>
        private static void Deal_AssignLaunch(DeckOpsAircraft e)
        {
            if (!DeckOpsZones.AssignLaunch(e))
            {
                float need = DeckOpsTuning.LaunchFuelThreshold(e.Deck);
                FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 无法派往起飞位（油量需 ≥ "
                    + need.ToString("P0") + "）");
            }
        }

        private static bool cfg_showProgress()
        {
            var cfg = FlightDeckOpsConfig.Loaded;
            return cfg == null || cfg.ShowProgressInPanel;
        }

        private static string PhaseText(DeckOpsPhase p)
        {
            switch (p)
            {
                case DeckOpsPhase.Hangar: return T("机库中", "in hangar");
                case DeckOpsPhase.MovingToSlot: return T("上梯中", "to elevator slot");
                case DeckOpsPhase.OnElevator: return T("升降机待命", "on elevator");
                case DeckOpsPhase.MovingToZone: return T("前往作业区", "to zone");
                case DeckOpsPhase.AtFueling: return T("加油中", "fueling");
                case DeckOpsPhase.AtRearming: return T("整备中", "rearming");
                case DeckOpsPhase.AtParking: return T("停放中", "parked");
                case DeckOpsPhase.MovingToLaunch: return T("前往起飞位", "to launch");
                case DeckOpsPhase.MovingToLaunchHold: return T("前往待位点", "to hold spot");
                case DeckOpsPhase.AtLaunchHold: return T("在待位点排队", "holding for launch");
                case DeckOpsPhase.AtLaunchReady: return T("起飞位待命", "ready on launch point");
                case DeckOpsPhase.Launching: return T("起飞流程", "launching");
                case DeckOpsPhase.Airborne: return T("已升空", "airborne");
                case DeckOpsPhase.PostLanding: return T("降落后锁定", "post-landing lock");
                case DeckOpsPhase.Recalling: return T("回收中", "recalling");
                default: return p.ToString();
            }
        }
    }
}
