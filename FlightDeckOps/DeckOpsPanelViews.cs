using System;
using System.Collections.Generic;
using System.Linq;
using Noesis;
using SeaPower;
using UnityEngine;
using UniRx;
using NColor = Noesis.Color;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// **甲板进程表**右栏：当前甲板上 + 正在降落中的、归 mod 管的飞机的**上下滚动名单**。
    ///
    /// 用户 2026-10-12 规格："名单应该有两行，飞机类型、编队管理器名称在第一行，
    /// 当前挂载、正在做的事应该在第二行"。
    /// 每 0.25 s（由面板 Tick）重建一次；点一行就选中那架飞机。
    /// </summary>
    internal sealed class DeckOpsProgressList : StackPanel
    {
        private readonly FlightDeck _deck;
        private readonly Action<ObjectBase> _onSelect;

        private readonly Action<ObjectBase> _onContext;   // 右键名单里的一架 → 弹同一份右键菜单
        /// <summary>被收起的编队（点组头折叠/展开，像原版编队管理器那样）。</summary>
        /// <summary>
        /// **被展开**的编队（用户 2026-10-13："甲板进程表应该默认是折叠小队的"）——
        /// 反过来记"哪些展开了"，默认就都是收起的（点组头前面的 ▼/▶ 才展开）。
        /// </summary>
        private readonly HashSet<UnitFormation> _expanded = new HashSet<UnitFormation>();

        /// <summary>
        /// 两个**顶层分区**（用户 2026-10-13："甲板进程表的名单添加条目：甲板区、进近。正在降落的飞机
        /// 放在里面并默认折叠"）：`甲板区`（甲板上作业的）/ `进近`（正在降落的）。**默认都是收起的**。
        /// </summary>
        private bool _deckOpen, _approachOpen;

        /// <summary>航空管制的两个专属分区（排队区 / 降落航线），同样**默认收起**（用户 2026-10-14）。</summary>
        private bool _holdOpen, _apprOpen;
        /// <summary>当前选中的飞机（那一行背景画亮一点，给"选中指示"）。</summary>
        public ObjectBase Selected;
        /// <summary>**选中的整队**（点组头选中；组内所有飞机都高亮）—— 用户 2026-10-12。</summary>
        public UnitFormation SelectedFormation;
        /// <summary>左键点组头（选中整队）。参数＝组内飞机、编队。</summary>
        public Action<IReadOnlyList<ObjectBase>, UnitFormation> OnSquadClick;
        /// <summary>右键点组头（小队菜单：去起飞位 / 整备）。</summary>
        public Action<IReadOnlyList<ObjectBase>, UnitFormation> OnSquadContext;

        /// <summary>**航空管制**模式（用户 2026-10-13 第四个面板）：名单来源改成"本舰 18 nm 内的飞机"。</summary>
        private readonly bool _atc;
        /// <summary>ATC 模式下的名单来源（面板提供；返回本舰在范围内的所属飞机）。</summary>
        public Func<List<ObjectBase>> AtcSource;

        public DeckOpsProgressList(FlightDeck deck, Action<ObjectBase> onSelect, Action<ObjectBase> onContext,
                                   bool atc = false)
        {
            _deck = deck;
            _onSelect = onSelect;
            _onContext = onContext;
            _atc = atc;
            Orientation = Noesis.Orientation.Vertical;
        }

        /// <summary>
        /// 重建名单：**按编队分组**（用户 2026-10-12："改成像编队编辑器一样，能显示小队等"）。
        /// 组头 = 编队名 + `InFormationSummary`（如 "2 x J-15"），组内按**编队席位顺序**排（队长在最前）；
        /// 没编队的单机走最后。原版模型只有 `UnitFormation → Station` 两级、没有更细的"小队"，
        /// 所以这一层就是"小队"。
        /// </summary>
        public void Refresh()
        {
            try
            {
                Children.Clear();

                // ── **航空管制**模式：**排队区 / 降落航线**各自单独一个可折叠分区，
                //    其余在空中的按**小队**分组（用户 2026-10-14："右边栏排队区以及降落航线的飞机单独折叠"） ──
                if (_atc)
                {
                    var src = AtcSource != null ? AtcSource() : null;
                    var air = src != null ? new List<ObjectBase>(src) : new List<ObjectBase>();

                    var holding = new List<ObjectBase>();      // 排队区：返航后在等待航线上盘旋
                    var onRoute = new List<ObjectBase>();      // 降落航线：进场/最后进近
                    var cruise = new List<ObjectBase>();       // 其余（在空中的）
                    for (int i = 0; i < air.Count; i++)
                    {
                        var v = air[i];
                        if (v == null) continue;
                        DeckOpsAircraft e;
                        bool tracked = FlightDeckOpsRuntime.TryGet(v, out e) && e != null;
                        if (tracked && e.Phase == DeckOpsPhase.Approaching)
                        {
                            if (e.HoldingNow) holding.Add(v); else onRoute.Add(v);
                        }
                        else cruise.Add(v);
                    }

                    if (air.Count == 0)
                    {
                        Children.Add(new TextBlock
                        {
                            Text = DeckOpsUiText.T("AtcEmpty", "范围内无本舰飞机", "(no aircraft in range)"),
                            Foreground = DeckOpsPanelRoot.Brush(0xFF6F7C8A),
                            TextWrapping = TextWrapping.Wrap, LineHeight = 20f,
                        });
                        return;
                    }

                    Children.Add(SectionHeader(DeckOpsUiText.T("AtcHolding", "排队区", "Holding"),
                                               holding.Count, _holdOpen,
                                               () => { _holdOpen = !_holdOpen; Refresh(); }));
                    if (_holdOpen) for (int i = 0; i < holding.Count; i++) Children.Add(Row(holding[i], true, null));

                    Children.Add(SectionHeader(DeckOpsUiText.T("AtcApproachRte", "降落航线", "Approach"),
                                               onRoute.Count, _apprOpen,
                                               () => { _apprOpen = !_apprOpen; Refresh(); }));
                    if (_apprOpen) for (int i = 0; i < onRoute.Count; i++) Children.Add(Row(onRoute[i], true, null));

                    AddGroups(cruise, null);
                    return;
                }

                var list = FlightDeckOpsRuntime.Snapshot();

                // **分两摊**：正在降落的（`Approaching`）进「进近」，其余甲板上作业的进「甲板区」
                var deckAircraft = new List<DeckOpsAircraft>();
                var approach = new List<DeckOpsAircraft>();
                for (int i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    if (e == null || e.Vehicle == null || ReferenceEquals(e.Deck, null)) continue;
                    if (!ReferenceEquals(e.Deck, _deck)) continue;
                    // "当前甲板上 + 正在降落中"：排除已经飞走的、也排除还在机库里还没上来的
                    if (e.Phase == DeckOpsPhase.Airborne || e.Phase == DeckOpsPhase.Hangar) continue;
                    if (e.Phase == DeckOpsPhase.Approaching) approach.Add(e);
                    else deckAircraft.Add(e);
                }

                int n = 0;
                // ── 顶层条目 ①：**甲板区**（默认折叠）—— 展开后才是按**编队/小队**分组的名单 ──
                Children.Add(SectionHeader(DeckOpsUiText.T("SectionDeck", "甲板区", "Deck"),
                                           deckAircraft.Count, _deckOpen,
                                           () => { _deckOpen = !_deckOpen; Refresh(); }));
                n++;
                if (_deckOpen) n += AddFormationGroups(deckAircraft);

                // ── 顶层条目 ②：**进近**（默认折叠）—— 正在降落的飞机 ──
                Children.Add(SectionHeader(DeckOpsUiText.T("SectionApproach", "进近", "Approach"),
                                           approach.Count, _approachOpen,
                                           () => { _approachOpen = !_approachOpen; Refresh(); }));
                n++;
                if (_approachOpen)
                    for (int i = 0; i < approach.Count; i++) { Children.Add(Row(approach[i].Vehicle, true, approach[i])); n++; }

                if (deckAircraft.Count + approach.Count == 0)
                    Children.Add(new TextBlock
                    {
                        Text = DeckOpsUiText.T("ProgEmpty", "甲板上无受控飞机", "(no deck-ops aircraft on deck)"),
                        Foreground = DeckOpsPanelRoot.Brush(0xFF6F7C8A),
                        TextWrapping = TextWrapping.Wrap,
                        LineHeight = 20f,
                    });
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 进程名单刷新异常: " + e.Message);
            }
        }

        /// <summary>**顶层分区头**（▶/▼ + 名字 + (数量)），点整行收起/展开。</summary>
        private Border SectionHeader(string label, int count, bool open, Action toggle)
        {
            var b = new Border
            {
                Child = new TextBlock
                {
                    Text = (open ? "▼ " : "▶ ") + label + " (" + count + ")",
                    Foreground = DeckOpsPanelRoot.Brush(0xFFE8EEF5),
                    TextWrapping = TextWrapping.Wrap, LineHeight = 20f,
                },
                Background = DeckOpsPanelRoot.Brush(0xFF16202B),
                BorderBrush = DeckOpsPanelRoot.Brush(0xFF3A4C60),
                BorderThickness = new Thickness(0f, 0f, 0f, 1f),
                Padding = new Thickness(4f, 4f, 4f, 4f),
                Margin = new Thickness(0f, 0f, 0f, 2f),
            };
            b.MouseLeftButtonUp += (s, ev) => { if (toggle != null) toggle(); };
            return b;
        }

        /// <summary>
        /// 「甲板区」展开后：**按编队/小队分组**列（每组默认收起，点组头 ▼/▶ 展开）。
        /// 返回值＝这一批加了几行（含组头）。
        /// </summary>
        private int AddFormationGroups(List<DeckOpsAircraft> list)
        {
            // 甲板名单：把 mod 的登记（`DeckOpsAircraft`）挂在一张表上，交给通用的分组器
            var map = new Dictionary<ObjectBase, DeckOpsAircraft>();
            var vehs = new List<ObjectBase>();
            for (int i = 0; i < list.Count; i++)
            {
                var e = list[i];
                if (e == null || e.Vehicle == null) continue;
                vehs.Add(e.Vehicle);
                map[e.Vehicle] = e;
            }
            return AddGroups(vehs, map);
        }

        /// <summary>
        /// **按编队/小队分组**渲染名单（甲板进程表与航空管制共用）。
        /// <paramref name="entities"/> 为空时（ATC 模式：名单里可能有非 mod 管的飞机）行内只显示高度/速度。
        /// </summary>
        private int AddGroups(List<ObjectBase> list, Dictionary<ObjectBase, DeckOpsAircraft> entities)
        {
            int n = 0;
            var order = new List<UnitFormation>();
            var byForm = new Dictionary<UnitFormation, List<ObjectBase>>();
            var loose = new List<ObjectBase>();
            for (int i = 0; i < list.Count; i++)
            {
                var v = list[i];
                if (v == null) continue;
                UnitFormation f = null;
                try { f = v.Formation; } catch { }
                if (f == null) { loose.Add(v); continue; }
                List<ObjectBase> l;
                if (!byForm.TryGetValue(f, out l)) { l = new List<ObjectBase>(); byForm[f] = l; order.Add(f); }
                l.Add(v);
            }
            for (int g = 0; g < order.Count; g++)
            {
                var f = order[g];
                var members = byForm[f];
                members.Sort((a, b) => StationIndex(f, a).CompareTo(StationIndex(f, b)));
                bool collapsed = !_expanded.Contains(f);      // 默认收起（用户 2026-10-13）
                Children.Add(FormationHeader(f, members, collapsed));
                n++;
                if (collapsed) continue;                       // 收起 → 不列组内飞机
                for (int i = 0; i < members.Count; i++) { Children.Add(Row(members[i], true, EntOf(entities, members[i]))); n++; }
            }
            for (int i = 0; i < loose.Count; i++) { Children.Add(Row(loose[i], true, EntOf(entities, loose[i]))); n++; }
            return n;
        }

        private static DeckOpsAircraft EntOf(Dictionary<ObjectBase, DeckOpsAircraft> map, ObjectBase v)
        {
            DeckOpsAircraft e;
            if (map != null && v != null && map.TryGetValue(v, out e)) return e;
            return null;
        }

        /// <summary>编队席位序号（拿不到就给一个大数，排到组尾）。</summary>
        private static int StationIndex(UnitFormation f, ObjectBase v)
        {
            try
            {
                if (f == null || v == null) return 9999;
                int i = f.GetStationIndex(v);
                return i < 0 ? 9999 : i;
            }
            catch { return 9999; }
        }

        /// <summary>
        /// 组头：**▼/▶ 点一下收起/展开**（像原版编队管理器）；**点组头其它地方＝选中整队**
        /// （组内所有飞机高亮）；**右键组头＝小队菜单**（去起飞位 / 整备）—— 用户 2026-10-12。
        /// </summary>
        private Border FormationHeader(UnitFormation f, List<ObjectBase> members, bool collapsed)
        {
            string name = "?";
            string sum = "";
            try { name = f.Name; } catch { }
            try { sum = f.InFormationSummary; } catch { }
            if (string.IsNullOrEmpty(sum)) sum = "×" + (members != null ? members.Count : 0);

            var vehs = new List<ObjectBase>();
            if (members != null)
                for (int i = 0; i < members.Count; i++)
                    if (members[i] != null) vehs.Add(members[i]);

            bool sel = ReferenceEquals(f, SelectedFormation);

            var sp = new StackPanel { Orientation = Noesis.Orientation.Horizontal };
            // 箭头单独挂在**自己的 Border** 上（有背景才吃得到点击），点它才是折叠/展开
            var arrow = new Border
            {
                Background = DeckOpsPanelRoot.Brush(0xFF1A2430),
                Padding = new Thickness(2f, 0f, 2f, 0f),
                Child = new TextBlock { Text = collapsed ? "▶" : "▼", Foreground = DeckOpsPanelRoot.Brush(0xFF8A97A6) },
            };
            arrow.MouseLeftButtonUp += (s, e) =>
            {
                if (_expanded.Contains(f)) _expanded.Remove(f); else _expanded.Add(f);
                e.Handled = true;                  // 别冒泡到组头（不然会顺手"选中整队"）
                Refresh();
            };
            sp.Children.Add(arrow);
            sp.Children.Add(new TextBlock { Text = "▌", Foreground = DeckOpsPanelRoot.Brush(0xFF5AA2FF), Margin = new Thickness(2f, 0f, 4f, 0f) });
            sp.Children.Add(new TextBlock { Text = name, Foreground = DeckOpsPanelRoot.Brush(0xFFFFD24A), TextWrapping = TextWrapping.Wrap, LineHeight = 20f });
            sp.Children.Add(new TextBlock { Text = "　" + sum, Foreground = DeckOpsPanelRoot.Brush(0xFF8A97A6), TextWrapping = TextWrapping.Wrap, LineHeight = 20f });

            var b = new Border
            {
                Child = sp,
                Background = DeckOpsPanelRoot.Brush(sel ? 0xFF33475E : 0xFF1A2430),
                BorderBrush = DeckOpsPanelRoot.Brush(sel ? 0xFF7FB4FF : 0xFF2C3E52),
                BorderThickness = new Thickness(0f, 0f, 0f, 1f),
                Padding = new Thickness(4f, 4f, 4f, 4f),
                Margin = new Thickness(0f, 2f, 0f, 0f),
            };
            b.MouseLeftButtonUp += (s, e) =>
            {
                SelectedFormation = f;                 // 整队选中 → 组内全高亮
                var cb = OnSquadClick;
                if (cb != null) cb(vehs, f);
                Refresh();
            };
            b.MouseRightButtonUp += (s, e) =>
            {
                var cb = OnSquadContext;
                if (cb != null) cb(vehs, f);
            };
            return b;
        }

        /// <summary>
        /// 一行飞机：第一行＝本机名号 + 机型；第二行＝**甲板名单**显示"挂载 + 正在做的事"，
        /// **航空管制名单**（`e == null`，可能不是 mod 管的飞机）显示"高度 + 速度"。
        /// </summary>
        private Border Row(ObjectBase veh, bool indented, DeckOpsAircraft e)
        {
            if (veh == null) return new Border();
            string type = TypeNameOf(veh, e);
            string unit = "";
            try { if (veh.Name != null) unit = veh.Name.Value; } catch { }
            if (string.IsNullOrEmpty(unit))
            {
                try { unit = veh.getUIDAndName(); } catch { unit = "?"; }
            }

            string line2Text;
            if (e != null)
            {
                string load = string.IsNullOrEmpty(e.InstalledLoadoutName)
                            ? DeckOpsUiText.T("StEmpty", "空机", "empty") : DeckOpsUiText.Loadout(e.InstalledLoadoutName);
                // 「正在做的事」：**复飞中**优先显示"复飞"（用户 2026-10-13），否则就是相位 + 段名。
                string doing = DeckOpsStatus.IsGoAround(veh)
                             ? DeckOpsUiText.T("GoAround", "复飞", "Go around")
                             : DeckOpsPanelRoot.PhaseOf(e);
                line2Text = DeckOpsUiText.Fill("ProgLoadout", "挂载 ${L}　${Doing}", "loadout ${L}　${Doing}",
                                               "L", load, "Doing", doing);
            }
            else line2Text = AltSpeedText(veh);

            // 第一行：**飞机自己的名号**（`CalculateAirUnitNames` 编出来的 "J-15-1" 这种）+ 机型
            var line1 = new TextBlock
            {
                Text = unit + "　" + type,
                Foreground = DeckOpsPanelRoot.Brush(0xFFE8EEF5),
                TextWrapping = TextWrapping.Wrap, LineHeight = 20f,
            };
            var line2 = new TextBlock
            {
                Text = line2Text,
                Foreground = DeckOpsPanelRoot.Brush(0xFF9BD0FF),
                TextWrapping = TextWrapping.Wrap, LineHeight = 20f,
                Margin = new Thickness(0f, 1f, 0f, 0f),
            };
            var sp = new StackPanel { Orientation = Noesis.Orientation.Vertical };
            sp.Children.Add(line1);
            sp.Children.Add(line2);

            // **选中指示**：当前选中的那一架，或**被选中整队里的每一架**，背景都画亮一点（用户 2026-10-12）
            bool isSel = ReferenceEquals(veh, Selected);
            if (!isSel && SelectedFormation != null)
            {
                try { isSel = ReferenceEquals(veh.Formation, SelectedFormation); } catch { }
            }

            var b = new Border
            {
                Child = sp,
                Background = DeckOpsPanelRoot.Brush(isSel ? 0xFF2E4257 : 0xFF121A23),
                BorderBrush = DeckOpsPanelRoot.Brush(isSel ? 0xFF5AA2FF : 0xFF243244),
                BorderThickness = new Thickness(0f, 0f, 0f, 1f),
                Padding = new Thickness(4f, 4f, 4f, 4f),
                Margin = new Thickness(indented ? 10f : 0f, 0f, 0f, 2f),
                Focusable = false,
            };
            b.MouseLeftButtonUp += (s, ev) => { SelectedFormation = null; if (_onSelect != null) _onSelect(veh); };
            // 右键名单里的一架 → **同一份右键菜单**（用户 2026-10-12）
            b.MouseRightButtonUp += (s, ev) => { if (_onContext != null) _onContext(veh); };
            return b;
        }

        /// <summary>机型显示名（给面板其它地方复用：小队状态栏）。</summary>
        internal static string TypeTextOf(FlightDeck deck, ObjectBase veh)
        {
            try
            {
                if (veh == null) return "?";
                DeckOpsAircraft e;
                if (FlightDeckOpsRuntime.TryGet(veh, out e) && e != null && e.VehicleType != null
                    && !string.IsNullOrEmpty(e.VehicleType.DisplayName))
                    return e.VehicleType.DisplayName;
                string ini = veh._obp != null ? veh._obp._objectIniName : "";
                var vt = deck != null ? deck.GetVehicleByName(ini) : null;
                if (vt != null && !string.IsNullOrEmpty(vt.DisplayName)) return vt.DisplayName;
                string shortName = veh._obp != null ? veh._obp._shortName : "";
                if (!string.IsNullOrEmpty(shortName) && shortName != "MISSING") return shortName;
                string fullName = veh._obp != null ? veh._obp._objectName : "";
                if (!string.IsNullOrEmpty(fullName)) return fullName;
                return ini;
            }
            catch { return "?"; }
        }

        /// <summary>机型显示名：mod 登记的优先，否则按机型 ini 名去舰上查表。</summary>
        private string TypeNameOf(ObjectBase veh, DeckOpsAircraft e)
        {
            try
            {
                if (e != null && e.VehicleType != null && !string.IsNullOrEmpty(e.VehicleType.DisplayName))
                    return e.VehicleType.DisplayName;
                if (e != null && !string.IsNullOrEmpty(e.DisplayName)) return e.DisplayName;
                string ini = veh._obp != null ? veh._obp._objectIniName : "";
                var vt = _deck != null ? _deck.GetVehicleByName(ini) : null;
                if (vt != null && !string.IsNullOrEmpty(vt.DisplayName)) return vt.DisplayName;
                string shortName = veh._obp != null ? veh._obp._shortName : "";
                if (!string.IsNullOrEmpty(shortName) && shortName != "MISSING") return shortName;
                string fullName = veh._obp != null ? veh._obp._objectName : "";
                if (!string.IsNullOrEmpty(fullName)) return fullName;
                return ini;
            }
            catch { return "?"; }
        }

        /// <summary>
        /// 空中飞机的读数：**高度（ft）** 与 **速度档（Mach）/ 速度（kn）**。
        /// 用户 2026-10-14："当前单架飞机显示的 ft 和速度没有空格需要区分" ⇒ 两段之间用
        /// 明确的分隔符（` · `），且各自带单位，不再靠一个空格硬拼。
        /// </summary>
        private static string AltSpeedText(ObjectBase veh)
        {
            string alt = "";
            try { alt = DeckOpsUiText.Fill("AtcAlt", "${A} ft", "${A} ft", "A", (veh.DesiredAltitude.Value * 220.47266f).ToString("0")); }
            catch { }

            string spd = "";
            try
            {
                var ac = veh as Aircraft;
                if (ac != null && ac.Ap != null && ac.Ap._speedValuesInMach != null && ac.Ap._speedValuesInMach.Length > 0)
                {
                    int i = Mathf.Clamp(ac._telegraph, 0, ac.Ap._speedValuesInMach.Length - 1);
                    spd = DeckOpsUiText.Fill("AtcMach", "M${M}", "M${M}", "M", ac.Ap._speedValuesInMach[i].ToString("0.##"));
                }
                else
                {
                    var sc = veh.SpeedCommand != null && veh.SpeedCommand.HasValue ? veh.SpeedCommand.Value : null;
                    if (sc != null)
                    {
                        float kn = sc.GetDemandedSpeedInKnots(veh);
                        if (!float.IsNaN(kn) && kn > 0f)
                            spd = DeckOpsUiText.Fill("AtcSpd", "${V} kn", "${V} kn", "V", kn.ToString("0"));
                    }
                }
            }
            catch { }

            if (alt.Length == 0) return spd;
            if (spd.Length == 0) return alt;
            return alt + DeckOpsUiText.T("AtcSep", " · ", " · ") + spd;
        }
    }

    /// <summary>
    /// **机库进程表**顶栏 —— 移植原版飞行甲板页面的上一条（用户 2026-10-12：
    /// "把顶部的那条替换成原版那条"）：容量/甲板占用/地勤三条进度条 + 机型/中队/分配 + 挂载/呼号
    /// + 升降机（mod 加的）+ **整备（Ready，不出库）** / **出库**。
    ///
    /// 逻辑全走 mod 自己的数据与下单接口（<see cref="DeckOpsDeckPanel"/> 里那几个 internal 静态量）——
    /// 不直接绑原版 `FlightDeckViewModel`，免得两个视图抢同一个 VM。
    /// </summary>
    internal sealed class DeckOpsHangarBar : StackPanel
    {
        private readonly FlightDeck _deck;
        private readonly ComboBox _veh = new ComboBox(), _sq = new ComboBox(), _el = new ComboBox(),
                                 _cnt = new ComboBox(), _lo = new ComboBox(), _cs = new ComboBox();
        private readonly ProgressBar _capBar = new ProgressBar(), _deckBar = new ProgressBar(), _crewBar = new ProgressBar();
        private readonly TextBlock _capTxt = new TextBlock(), _deckTxt = new TextBlock(), _crewTxt = new TextBlock();
        private readonly TextBlock _status = new TextBlock();

        private readonly List<string> _vehItems = new List<string>(), _sqItems = new List<string>(),
                                      _elItems = new List<string>(), _cntItems = new List<string>(),
                                      _csItems = new List<string>();
        private readonly List<DeckOpsLoadoutChoice> _loItems = new List<DeckOpsLoadoutChoice>();
        private List<int> _vehKeys = new List<int>(), _sqKeys = new List<int>();
        private List<string> _loKeys = new List<string>();
        private bool _syncing;
        /// <summary>数量下拉当前的上限（＝剩余机库占用空位；用户 2026-10-12）。</summary>
        private int _cap = 1;

        private static void Col(Grid g, GridUnitType t, float v = 1f)
        {
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(v, t) });
        }
        private static void Put(Grid g, FrameworkElement el, int col)
        {
            Grid.SetColumn(el, col);
            g.Children.Add(el);
        }

        public DeckOpsHangarBar(FlightDeck deck)
        {
            _deck = deck;
            Orientation = Noesis.Orientation.Vertical;

            for (int i = 1; i <= 8; i++) _cntItems.Add(i.ToString());
            _cnt.ItemsSource = new List<string>(_cntItems);

            /* ── 容量 / **机库占用** / 地勤（原版那三条进度条） ── */
            var cap = new StackPanel { Orientation = Noesis.Orientation.Horizontal, Margin = new Thickness(0f, 2f, 0f, 0f) };
            cap.Children.Add(CapGroup(DeckOpsUiText.T("HangarCapacity", "容量", "Capacity"), _capBar, _capTxt));
            cap.Children.Add(CapGroup(DeckOpsUiText.T("HangarDeck", "机库占用", "Hangar use"), _deckBar, _deckTxt));
            cap.Children.Add(CapGroup(DeckOpsUiText.T("HangarCrew", "地勤", "Crew"), _crewBar, _crewTxt));
            Children.Add(cap);

            /* ── 机型 / 中队 / 数量 / 全 / 升降机 ──
             * ⚠ 用 Grid 的 `*` 列，不用"StackPanel + 固定宽度"：面板一窄，固定宽度的整行会**溢出**，
             *   末尾那颗「全」和升降机下拉就被裁掉（用户 2026-10-12："全什么什么的按钮显示不完全"）。
             *   中队列取 `1.33*` ＝比机型列**宽三分之一**（用户要求）。 */
            var row1 = new Grid { Margin = new Thickness(0f, 4f, 0f, 0f) };
            Col(row1, GridUnitType.Auto);        // 0 类型标签
            Col(row1, GridUnitType.Star);        // 1 机型
            Col(row1, GridUnitType.Auto);        // 2 中队标签
            Col(row1, GridUnitType.Star, 1.33f); // 3 中队（比机型宽 1/3）
            Col(row1, GridUnitType.Auto);        // 4 数量标签
            Col(row1, GridUnitType.Auto);        // 5 数量下拉
            Col(row1, GridUnitType.Auto);        // 6 全
            Put(row1, Label(DeckOpsUiText.T("Type", "类型", "Type")), 0);
            Put(row1, _veh, 1);
            Put(row1, Label(DeckOpsUiText.T("Squadron", "中队", "Squadron")), 2);
            Put(row1, _sq, 3);
            Put(row1, Label(DeckOpsUiText.T("Count", "数量", "Count")), 4);
            Put(row1, _cnt, 5);
            // 「全队」＝把**数量**设成当前中队的全部剩余飞机数（照原版 `AssignAll` / ALL 按钮）
            var all = new Button { Content = DeckOpsUiText.T("All", "全队", "ALL"), Width = 52f, Height = 30f, Margin = new Thickness(4f, 0f, 6f, 0f), Focusable = false, IsTabStop = false };
            all.Click += (s, e) =>
            {
                try
                {
                    var sqq = CurrentSquadron();
                    if (sqq != null) DeckOpsDeckPanel.Ui(_deck).Assign = Mathf.Clamp(sqq.Numbers, 1, _cap);
                }
                catch { /* 忽略 */ }
                Refresh();
            };
            Put(row1, all, 6);
            Children.Add(row1);

            /* ── 挂载 / 呼号 / **升降机（只跟出库有关）** / **机库内整备** / **整备后出库** ──
             * 用户 2026-10-12："机库进程表的出库应该加上升降机选择" —— 升降机下拉挪到**这一行、紧挨出库**，
             * 一眼看出"这颗按钮用哪台梯"（整备不用梯）。 */
            var row2 = new Grid { Margin = new Thickness(0f, 4f, 0f, 2f) };
            Col(row2, GridUnitType.Auto);          // 0 挂载标签
            Col(row2, GridUnitType.Star, 2);       // 1 挂载
            Col(row2, GridUnitType.Auto);          // 2 呼号标签
            Col(row2, GridUnitType.Star);          // 3 呼号
            Col(row2, GridUnitType.Auto);          // 4 升降机标签
            Col(row2, GridUnitType.Star);          // 5 升降机
            Col(row2, GridUnitType.Auto);          // 6 机库内整备
            Col(row2, GridUnitType.Auto);          // 7 整备后出库
            Put(row2, Label(DeckOpsUiText.T("Loadout", "挂载", "Loadout")), 0);
            // 挂载下拉：显示"名字 (还能装几套)" + 悬浮详情（照原版）
            DeckOpsPanelRoot.SetupLoadoutCombo(_lo);
            Put(row2, _lo, 1);
            Put(row2, Label(DeckOpsUiText.T("Callsign", "呼号", "Callsign")), 2);
            Put(row2, _cs, 3);
            Put(row2, Label(DeckOpsUiText.T("Elevator", "升降机", "Elevator")), 4);
            Put(row2, _el, 5);

            var ready = new Button { Content = DeckOpsUiText.T("ReadyUp", "机库内整备", "Ready in hangar"), Height = 30f, Margin = new Thickness(8f, 0f, 6f, 0f), Focusable = false, IsTabStop = false };
            ready.Click += (s, e) =>
            {
                string msg = DeckOpsDeckPanel.OrderReady(_deck);
                if (_status != null) _status.Text = msg ?? "";
                Refresh();
            };
            Put(row2, ready, 6);

            // ⚠ 用**独立键** `LaunchOrderArmed`：`LaunchOrder` 是甲板图顶栏那颗"出库"（强制空机）的键，
            //   共用的话一改文案两条按钮都会变。
            var launch = new Button { Content = DeckOpsUiText.T("LaunchOrderArmed", "整备后出库", "Launch prepared"), Height = 30f, Focusable = false, IsTabStop = false };
            launch.Click += (s, e) =>
            {
                // ★ 机库面板的出库＝**原版行为：带着选中挂载**（用户 2026-10-12）。
                string msg = DeckOpsDeckPanel.RunLaunchOrder(_deck, true);
                if (_status != null) _status.Text = msg ?? "";
                Refresh();
            };
            Put(row2, launch, 7);
            Children.Add(row2);

            _status.Foreground = DeckOpsPanelRoot.Brush(0xFFB8E986);
            _status.TextWrapping = TextWrapping.Wrap;
            _status.LineHeight = 20f;
            Children.Add(_status);

            // 下拉事件：写回 DeckOpsDeckPanel 的静态量
            _veh.SelectionChanged += (s, e) => { if (_syncing) return; int i = _veh.SelectedIndex; if (i >= 0 && i < _vehKeys.Count) DeckOpsDeckPanel.SetType(_deck, _vehKeys[i]); Refresh(); };
            _sq.SelectionChanged += (s, e) => { if (_syncing) return; int i = _sq.SelectedIndex; if (i >= 0 && i < _sqKeys.Count) DeckOpsDeckPanel.SetSquadron(_deck, _sqKeys[i]); Refresh(); };
            // 升降机下拉第 0 项是「自动选择」⇒ 模型下标 = 下拉下标 − 1
            _el.SelectionChanged += (s, e) => { if (_syncing) return; DeckOpsDeckPanel.Ui(_deck).ElevIdx = _el.SelectedIndex - 1; Refresh(); };
            _cnt.SelectionChanged += (s, e) => { if (_syncing) return; if (_cnt.SelectedIndex >= 0) DeckOpsDeckPanel.Ui(_deck).Assign = _cnt.SelectedIndex + 1; Refresh(); };
            _lo.SelectionChanged += (s, e) => { if (_syncing) return; int i = _lo.SelectedIndex; if (i >= 0 && i < _loKeys.Count) DeckOpsDeckPanel.Ui(_deck).LoadoutName = _loKeys[i]; };
            _cs.SelectionChanged += (s, e) => { if (_syncing) return; DeckOpsDeckPanel.Ui(_deck).CallsignIdx = _cs.SelectedIndex; };

            // 宽度交给 Grid 的 `*` 列；**数量下拉固定 60，与甲板图顶栏那颗一致**（用户要求）
            _cnt.Width = 60f;
            _veh.Height = _sq.Height = _cnt.Height = _el.Height = _lo.Height = _cs.Height = 30f;
            _veh.Margin = new Thickness(2f, 0f, 8f, 0f);
            _sq.Margin = new Thickness(2f, 0f, 8f, 0f);
            _el.Margin = new Thickness(2f, 0f, 0f, 0f);
            _lo.Margin = new Thickness(2f, 0f, 8f, 0f);
            _cs.Margin = new Thickness(2f, 0f, 0f, 0f);

            Refresh();
        }

        public void Refresh()
        {
            try
            {
                var vehItems = DeckOpsDeckPanel.VehicleItems(_deck, out _vehKeys);
                var sqItems = DeckOpsDeckPanel.SquadronItems(_deck, out _sqKeys);
                var loItems = DeckOpsDeckPanel.LoadoutChoices(_deck, out _loKeys);
                var csItems = DeckOpsDeckPanel.CallsignItems(_deck);
                Sync(_veh, vehItems, _vehKeys.IndexOf(DeckOpsDeckPanel.Ui(_deck).TypeIdx), _vehItems);
                Sync(_sq, sqItems, _sqKeys.IndexOf(DeckOpsDeckPanel.Ui(_deck).SquadIdx), _sqItems);
                Sync(_el, DeckOpsDeckPanel.ElevatorItems(_deck), DeckOpsDeckPanel.Ui(_deck).ElevIdx + 1, _elItems);

                // ★ 数量下拉上限 = **min(机型剩余, 中队剩余) + 已整备好的**，再**受剩余机库占用空位限制**
                //   （用户 2026-10-12："两个地方选择飞机数量都应该加上这种飞机的数量、中队飞机剩余数量的
                //   最小判定，机库整备加上机库占用剩余位数"）。
                // 已占用的机库位＝原版求和 与 "整备单占的那份" 取大（Cheater 下原版那个求和恒 0）
                int usedCrewNow, usedSlotsNow;
                DeckOpsPrepared.Usage(_deck, out usedCrewNow, out usedSlotsNow);
                int free = Mathf.Max(0, _deck.DeckParkSlots - Mathf.Max(_deck.AssignedDeckParkSlots, usedSlotsNow));
                int preparedCnt = DeckOpsPrepared.CountPrepared(_deck, DeckOpsDeckPanel.Ui(_deck).TypeIdx, DeckOpsDeckPanel.Ui(_deck).SquadIdx);
                int avail = DeckOpsDeckPanel.AvailableCount(_deck, DeckOpsDeckPanel.Ui(_deck).TypeIdx, DeckOpsDeckPanel.Ui(_deck).SquadIdx);
                // ★ **上限直接绑"机库占用的剩余位数"**（用户 2026-10-13："机库进程表能够选择的最大飞机数量
                //   应该也与机库占用的剩余数量绑定"）—— 不再像之前那样把"已整备好的架数"加回 free 里
                //   （那会让可选项超过实际空位）。`free` 已经算上了**整备单自己占的那份**（见上）。
                _cap = Mathf.Clamp(Mathf.Min(avail, free), 1, 8);
                if (_cntItems.Count != _cap)
                {
                    _cntItems.Clear();
                    for (int i = 1; i <= _cap; i++) _cntItems.Add(i.ToString());
                    _cnt.ItemsSource = new List<string>(_cntItems);
                }
                if (DeckOpsDeckPanel.Ui(_deck).Assign > _cap) DeckOpsDeckPanel.Ui(_deck).Assign = _cap;
                Sync(_cnt, _cntItems, DeckOpsDeckPanel.Ui(_deck).Assign - 1, null);
                _syncing = true;
                try { DeckOpsPanelRoot.SyncChoices(_lo, loItems, _loKeys.IndexOf(DeckOpsDeckPanel.Ui(_deck).LoadoutName), _loItems); }
                finally { _syncing = false; }
                Sync(_cs, csItems, DeckOpsDeckPanel.Ui(_deck).CallsignIdx, _csItems);

                // ★ **把夹取后的选择写回模型下标**（用户 2026-10-12 报的 bug：下拉显示的项与内部下标对不上）——
                //   `Sync` 只把下拉夹到合法位置，**没写回** `TypeIndex`/`SquadronIndex`；
                //   被过滤掉的机型/中队会让内部下标停在"没飞机"的那个上，面板看着有飞机、点整备却被拒。
                int typeBefore = DeckOpsDeckPanel.Ui(_deck).TypeIdx;
                if (_vehKeys.Count > 0)
                    DeckOpsDeckPanel.SetType(_deck, _vehKeys[Mathf.Clamp(_veh.SelectedIndex < 0 ? 0 : _veh.SelectedIndex, 0, _vehKeys.Count - 1)]);
                // 机型变了 → `_sqKeys` 是按旧机型算的，这一轮先别写中队（下一轮 Refresh 会正确同步）
                if (_sqKeys.Count > 0 && DeckOpsDeckPanel.Ui(_deck).TypeIdx == typeBefore)
                    DeckOpsDeckPanel.SetSquadron(_deck, _sqKeys[Mathf.Clamp(_sq.SelectedIndex < 0 ? 0 : _sq.SelectedIndex, 0, _sqKeys.Count - 1)]);

                // 容量 / 机库占用 / 地勤 —— **机库占用与地勤算上"整备单占用的那份"**
                // （用户 2026-10-13："机库整备应该占用地勤数量与机库占用"）：原版那两个求和字段在 Cheater 下
                // 恒为 0（`AssignedDeckParkSlots` 直接 return 0、AwaitSpawn 时把 AssignedGroundCrew 清 0），
                // 所以这里取**两者较大值**（我们自己算的那份见 `DeckOpsPrepared.Usage`）。
                int usedCrew, usedSlots;
                DeckOpsPrepared.Usage(_deck, out usedCrew, out usedSlots);
                // 容量读数用"机库剩余架数"（各机型 `Numbers` 之和）——见 `DeckOpsVanillaPanel.HangarStock`
                SetBar(_capBar, _capTxt, DeckOpsVanillaPanel.HangarStock(_deck), _deck.MaxAircraftOnBoard);
                SetBar(_deckBar, _deckTxt, Mathf.Max(_deck.AssignedDeckParkSlots, usedSlots), _deck.DeckParkSlots);
                // ⚠ 地勤这条**只用我们自己算的**（用户 2026-10-15："整备完成就不占地勤"）——
                //   原版的 `AssignedGroundCrew` 会把已经整备完的单子也算进去，取 Max 就会显示成"还被占着"。
                SetBar(_crewBar, _crewTxt, usedCrew, _deck.GroundCrewCount);
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 机库栏刷新异常: " + e.Message);
            }
        }

        private static void SetBar(ProgressBar bar, TextBlock txt, double cur, double max)
        {
            try
            {
                bar.Minimum = 0f; bar.Maximum = (float)Math.Max(1.0, max); bar.Value = Mathf.Clamp((float)cur, 0f, (float)max);
                txt.Text = ((int)Math.Round(cur)) + " / " + ((int)Math.Round(max));
            }
            catch { /* 忽略 */ }
        }

        private static StackPanel CapGroup(string label, ProgressBar bar, TextBlock txt)
        {
            var sp = new StackPanel { Orientation = Noesis.Orientation.Horizontal, Margin = new Thickness(0f, 0f, 16f, 0f) };
            sp.Children.Add(new TextBlock { Text = label, Foreground = DeckOpsPanelRoot.Brush(0xFF8A97A6), Margin = new Thickness(0f, 4f, 6f, 0f) });
            bar.Width = 120f; bar.Height = 12f; bar.Margin = new Thickness(0f, 4f, 6f, 0f);
            sp.Children.Add(bar);
            txt.Foreground = DeckOpsPanelRoot.Brush(0xFFE8EEF5); txt.Margin = new Thickness(0f, 3f, 0f, 0f);
            sp.Children.Add(txt);
            return sp;
        }

        private static TextBlock Label(string t)
        {
            return new TextBlock { Text = t, Foreground = DeckOpsPanelRoot.Brush(0xFF8A97A6), Margin = new Thickness(0f, 3f, 4f, 0f) };
        }

        private VehicleTypeOnBoard CurrentType()
        {
            var list = _deck != null ? _deck._vehiclesOnBoard : null;
            if (list == null || list.Count == 0) return null;
            int i = Mathf.Clamp(DeckOpsDeckPanel.Ui(_deck).TypeIdx, 0, list.Count - 1);
            return list[i];
        }

        private Squadron CurrentSquadron()
        {
            var vt = CurrentType();
            if (vt == null || vt.Squadrons == null || vt.Squadrons.Count == 0) return null;
            return vt.Squadrons[Mathf.Clamp(DeckOpsDeckPanel.Ui(_deck).SquadIdx, 0, vt.Squadrons.Count - 1)];
        }

        /// <summary>内容变了才换 ItemsSource；选择变了才改 SelectedIndex（与顶层那个 SyncCombo 同规矩）。</summary>
        private void Sync(ComboBox combo, List<string> items, int index, List<string> cache)
        {
            _syncing = true;
            try
            {
                if (cache != null)
                {
                    bool same = cache.Count == items.Count;
                    if (same)
                        for (int i = 0; i < items.Count; i++) if (cache[i] != items[i]) { same = false; break; }
                    if (!same) { cache.Clear(); cache.AddRange(items); combo.ItemsSource = new List<string>(cache); }
                }
                if (items.Count > 0)
                {
                    int want = Mathf.Clamp(index < 0 ? 0 : index, 0, items.Count - 1);
                    if (combo.SelectedIndex != want) combo.SelectedIndex = want;
                }
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 机库下拉刷新异常: " + e.Message); }
            finally { _syncing = false; }
        }
    }

    /// <summary>
    /// **机库进程表**右栏：原版飞行甲板页下方那份**任务名单**（`FlightDeck.FlightDeckTasks`）。
    /// 用户 2026-10-12："右边栏显示原版下方的名单（需要为它换行否则显示不完全）"。
    /// 每行给出 机型×数量 / 中队 / 任务名 / 剩余信息，并把该任务自带的命令（如"中止"）画成小按钮。
    /// </summary>
    internal sealed class DeckOpsTaskList : StackPanel
    {
        private readonly FlightDeck _deck;

        public DeckOpsTaskList(FlightDeck deck)
        {
            _deck = deck;
            Orientation = Noesis.Orientation.Vertical;
        }

        public void Refresh()
        {
            try
            {
                Children.Clear();
                var tasks = _deck != null ? _deck.FlightDeckTasks : null;
                int n = 0;
                if (tasks != null)
                    for (int i = 0; i < tasks.Count; i++)
                    {
                        var t = tasks[i] as PendingLaunchTask;
                        if (t == null || t.LaunchCount <= 0) continue;
                        // ★ **只列"机库内整备中 / 整备结束待命"的飞机**（用户 2026-10-12）——
                        //   也就是 mod 登记过的那几条「整备单」（`DeckOpsPrepared`）。
                        if (!DeckOpsPrepared.IsPrepared(_deck, t)) continue;
                        Children.Add(Row(t));
                        n++;
                    }
                if (n == 0)
                    Children.Add(new TextBlock
                    {
                        Text = DeckOpsUiText.T("TaskEmpty", "机库内暂无整备中的飞机", "(nothing being readied in the hangar)"),
                        Foreground = DeckOpsPanelRoot.Brush(0xFF6F7C8A),
                        TextWrapping = TextWrapping.Wrap, LineHeight = 20f,
                    });
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 机库任务名单刷新异常: " + e.Message);
            }
        }

        private Border Row(PendingLaunchTask t)
        {
            var sp = new StackPanel { Orientation = Noesis.Orientation.Vertical };
            string head = (t.AircraftType ?? "?") + (string.IsNullOrEmpty(t.Squadron) ? "" : "　" + t.Squadron)
                        + "　×" + t.LaunchCount;
            sp.Children.Add(new TextBlock
            {
                Text = head, Foreground = DeckOpsPanelRoot.Brush(0xFFE8EEF5),
                TextWrapping = TextWrapping.Wrap, LineHeight = 20f,
            });

            // 整备内容：显示**挂载**。
            string loadoutName = "?";
            try
            {
                var vt = (_deck != null && _deck._vehiclesOnBoard != null
                          && t._vehicleIndex >= 0 && t._vehicleIndex < _deck._vehiclesOnBoard.Count)
                         ? _deck._vehiclesOnBoard[t._vehicleIndex] : null;
                var lo = (vt != null && vt._loadouts != null
                          && t._loadoutIndex >= 0 && t._loadoutIndex < vt._loadouts.Count)
                         ? vt._loadouts[t._loadoutIndex] : null;
                if (lo != null && !string.IsNullOrEmpty(lo.Name)) loadoutName = lo.Name;
            }
            catch { /* 忽略 */ }
            string detail = DeckOpsUiText.Fill("HgLoadout", "挂载：${L}", "loadout: ${L}",
                                               "L", DeckOpsUiText.Loadout(loadoutName));
            sp.Children.Add(new TextBlock
            {
                Text = detail, Foreground = DeckOpsPanelRoot.Brush(0xFF9BD0FF),
                TextWrapping = TextWrapping.Wrap, LineHeight = 18f,
            });

            // 整备进度看 **mod 自己的倒计时**（用户 2026-10-12："按原版 ×1.2 的时间整备、用游戏时间、
            // 倒计时按飞行甲板那套显示"）—— 原版那条 `HandleReadyUpTask` 在 Cheater / 测试工具开关下
            // 会被直接判完成，不能用来显示进度。倒计时格式与甲板整备面板一致（mm:ss）。
            float left = DeckOpsPrepared.Remaining(_deck, t);
            int dGot, dNeed, crew;
            int wait = DeckOpsPrepared.WaitState(_deck, t, out dGot, out dNeed, out crew);
            string line; uint col;
            if (wait < 0)
            {
                line = DeckOpsUiText.T("HgSvcReady", "整备完成，待出库", "ready — awaiting launch");
                col = 0xFFB8E986;
            }
            else if (wait == 1)
            {
                // 照原版：先要占到够数的停放位（`AssignedDeckSpots >= LaunchCount`）
                line = DeckOpsUiText.Fill("HgAwaitDeck", "等待机位 ${A}/${B}", "waiting for deck space (${A}/${B})",
                                          "A", dGot.ToString(), "B", dNeed.ToString());
                col = 0xFFFFB347;
            }
            else if (wait == 2)
            {
                // 再有至少 1 个地勤才开工
                line = DeckOpsUiText.T("HgAwaitCrew", "等待地勤", "waiting for ground crew");
                col = 0xFFFFB347;
            }
            else
            {
                // 整备中：倒计时（和甲板整备一样按游戏时间平推）+ 当前分到的地勤人数
                line = DeckOpsUiText.Fill("HgSvcIng", "机库内整备中，还剩 ${T}，地勤 ${C}",
                                          "readying in hangar, ${T} left (crew ${C})",
                                          "T", DeckOpsPanelRoot.Mmss(left), "C", Mathf.Max(1, crew).ToString());
                col = 0xFF9BD0FF;
            }
            sp.Children.Add(new TextBlock
            {
                Text = line,
                Foreground = DeckOpsPanelRoot.Brush(col),
                TextWrapping = TextWrapping.Wrap, LineHeight = 20f,
            });

            // 任务自带的命令按钮（原版的"中止"等）
            try
            {
                var cmds = t.Commands;
                if (cmds != null && cmds.Count > 0)
                {
                    var br = new StackPanel { Orientation = Noesis.Orientation.Horizontal, Margin = new Thickness(0f, 2f, 0f, 0f) };
                    for (int i = 0; i < cmds.Count; i++)
                    {
                        var cmd = cmds[i];
                        if (cmd == null) continue;
                        string lab = cmd.Label != null ? cmd.Label.ToString() : "?";
                        // 原版那颗「Launch」（`Windows/Launch`，中文是"起飞"）在**机库进程表**里统一叫「出库」
                        // （用户 2026-10-12："机库进程表，起飞应该改为出库"）
                        try
                        {
                            string vanLaunch = Singleton<LanguageResourceHandler>.Instance.getText("Windows", "Launch");
                            if (!string.IsNullOrEmpty(vanLaunch) && string.Equals(lab, vanLaunch, StringComparison.Ordinal))
                                lab = DeckOpsUiText.T("LaunchOrder", "出库", "Launch");
                        }
                        catch { /* 忽略 */ }
                        var b = new Button { Content = lab, Height = 26f, Margin = new Thickness(0f, 0f, 4f, 0f), Focusable = false, IsTabStop = false };
                        var c = cmd.Command;
                        b.Click += (s, e) => { try { if (c != null) c.Execute(null); } catch { /* 忽略 */ } Refresh(); };
                        br.Children.Add(b);
                    }
                    sp.Children.Add(br);
                }
            }
            catch { /* 忽略 */ }

            return new Border
            {
                Child = sp,
                Background = DeckOpsPanelRoot.Brush(0xFF121A23),
                BorderBrush = DeckOpsPanelRoot.Brush(0xFF243244),
                BorderThickness = new Thickness(0f, 0f, 0f, 1f),
                Padding = new Thickness(4f, 4f, 4f, 4f),
                Margin = new Thickness(0f, 0f, 0f, 2f),
            };
        }
    }

    /// <summary>
    /// 挂载下拉的一项 —— **照原版 `FlightDeckContentView.xaml` 那套**（用户 2026-10-13：
    /// "选择挂载的地方，应该像原版一样，给出剩余弹药点数能够起多少套配置，并且当我鼠标悬浮在某个挂载上时，
    /// 应该显示原版的这个挂载的表"）：
    ///   · 下拉里显示 **`本地化名 (还能装几套)`**（`(N)` 来自 `Loadout.Available`，原版
    ///     `FlightDeck.UpdateLoadoutsAvailability()` 按**剩余弹药点数**算的）；
    ///   · **悬浮**显示详情（弹药清单 ×数量 / 整备时长 / 作战半径）——就是原版那个 ToolTip。
    /// 用法：`ComboBox.DisplayMemberPath = "Display"` + `ItemContainerStyle` 的 `ToolTip` 绑 `Tip`
    /// （见 <see cref="DeckOpsPanelRoot.SetupLoadoutCombo"/>）。
    /// </summary>
    internal sealed class DeckOpsLoadoutChoice
    {
        // ⚠ 必须是**属性**，不能是字段：`DisplayMemberPath="Display"` 与 `{Binding ...}`
        //   都要求 CLR 属性（WPF/Noesis 的绑定不看字段）。
        public string Key { get; set; } = "";       // 内部名（"" = 默认挂载）
        public string Display { get; set; } = "";   // "空空 (3)"

        /* ── 悬浮详情的**数据**：照原版 `FlightDeckView.xaml` 那条 `ItemContainerStyle` 的 ToolTip，
         *    由 XAML 里的模板去渲染（见 `DeckOpsVanillaPanel.SetupLoadoutCombo`）。
         *    **弹药清单直接取原版 `Loadout.DisplayAmounts`** —— 原版那套已经按
         *    `LoadoutSummary.IsSummaryHiddenAmmunition` 把箔条/干扰弹这类"汇总里不显示"的滤掉了，
         *    弹药名也交给原版的 `AmmunitionNameConverter`（＝按 `language_<lang>/ammunition_names` 查表），
         *    所以**译文/过滤/版式都跟原版一致**（用户 2026-10-14："不稳定、没翻译、箔条没忽略、ui 和原版有差"）。 ── */
        public List<Tuple<string, int>> TipRows { get; set; } = new List<Tuple<string, int>>();
        /// <summary>要不要显示"作战半径"那一行（＝ `Loadout.HasCombatRadius`）。</summary>
        public bool HasRadius { get; set; }
        public string RadiusText { get; set; } = "";
        public override string ToString() { return Display; }

        /// <summary>`Loadout.Available` ＝ **按剩余弹药点数还能装几套**。</summary>
        public static int AvailableOf(Loadout lo)
        {
            try { if (lo != null && lo.Available != null) return Mathf.Max(0, lo.Available.Value); } catch { /* 忽略 */ }
            return 0;
        }

        public static string NameOf(string key, Loadout lo)
        {
            if (string.IsNullOrEmpty(key)) return DeckOpsUiText.T("LoadoutDefaultItem", "默认挂载", "(default loadout)");
            string nm = (lo != null && !string.IsNullOrEmpty(lo.Name)) ? lo.Name : key;
            return DeckOpsUiText.Loadout(nm);
        }

        public static DeckOpsLoadoutChoice Make(string key, Loadout lo)
        {
            var c = new DeckOpsLoadoutChoice { Key = key ?? "" };
            c.Display = NameOf(c.Key, lo) + " (" + AvailableOf(lo) + ")";
            // 悬浮详情的数据：**直接用原版那套**（弹药清单 `DisplayAmounts` 已滤掉箔条这类，
            // 名字交给原版的 `AmmunitionNameConverter` 渲染；作战半径用 `CombatRadiusText`）。
            try
            {
                if (lo != null)
                {
                    var rows = lo.DisplayAmounts;                 // 原版过滤过的清单
                    if (rows != null) c.TipRows = rows;
                }
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 取挂载弹药清单失败: " + e.Message); }
            try
            {
                if (lo != null && lo.HasCombatRadius)
                {
                    c.HasRadius = true;
                    c.RadiusText = lo.CombatRadiusText ?? "";
                }
            }
            catch { /* 忽略 */ }
            return c;
        }

        /// <summary>
        /// **悬浮详情写成多行文本**（给**右键菜单**用 —— 原版那条右键菜单项的 `ToolTip` 只吃字符串，
        /// 装不下面板下拉那种 ListBox 富内容，所以按同一份数据拼成文本）。
        /// 口径与面板下拉的悬浮**完全一致**：`TipRows`（原版滤过的弹药清单，名字走原版转换器）
        /// ＋ `HasRadius` 时的"作战半径"行（标签走游戏自己的 `ui.ini:CombatRadius`）。
        /// </summary>
        public static string TipText(DeckOpsLoadoutChoice c)
        {
            if (c == null) return "";
            var sb = new System.Text.StringBuilder();
            try
            {
                if (c.TipRows != null)
                    for (int i = 0; i < c.TipRows.Count; i++)
                    {
                        var r = c.TipRows[i];
                        if (r == null) continue;
                        if (sb.Length > 0) sb.Append('\n');
                        sb.Append(AmmoText(r.Item1)).Append(" x ").Append(r.Item2);
                    }
                if (c.HasRadius && !string.IsNullOrEmpty(c.RadiusText))
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(RadiusLabel()).Append(" ").Append(c.RadiusText);
                }
            }
            catch { /* 忽略 */ }
            return sb.ToString();
        }

        /// <summary>原版那个 `AmmunitionNameConverter` 的实例（从资源字典里取；取不到就退回查表）。</summary>
        private static Noesis.IValueConverter _ammoConv;
        private static bool _ammoConvTried;

        /// <summary>
        /// 弹药的本地化名：**优先走原版转换器**（它才按 `language_&lt;lang&gt;/ammunition_names` 查表、
        /// 拆逗号、套 NATO 名处理）—— 与面板下拉悬浮是同一个名字来源。
        /// </summary>
        private static string AmmoText(string key)
        {
            try
            {
                if (!_ammoConvTried)
                {
                    _ammoConvTried = true;
                    try
                    {
                        var mgv = SeapowerUI.MainGameView.Instance;
                        var canvas = mgv != null ? mgv.ContextMenuCanvas : null;
                        if (canvas != null) _ammoConv = canvas.FindResource("AmmunitionNameConverter") as Noesis.IValueConverter;
                    }
                    catch { /* 忽略：退回查表 */ }
                }
                if (_ammoConv != null)
                {
                    var o = _ammoConv.Convert(key, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture);
                    string s = o as string;
                    if (!string.IsNullOrEmpty(s)) return s;
                }
            }
            catch { /* 忽略 */ }
            try
            {
                var lh = Singleton<LanguageResourceHandler>.Instance;
                if (lh != null)
                {
                    string s = lh.getText("AmmunitionNames", key, false, false);
                    if (!string.IsNullOrEmpty(s) && !string.Equals(s, "UNINITIALISED", StringComparison.Ordinal)) return s;
                }
            }
            catch { /* 忽略 */ }
            return key;
        }

        /// <summary>"作战半径"那个标签：用游戏自己的 `ui.ini:CombatRadius`（各语言都有），查不到才用 mod 的兜底。</summary>
        private static string RadiusLabel()
        {
            try
            {
                var lh = Singleton<LanguageResourceHandler>.Instance;
                var dict = lh != null ? lh.LanguageDictionary : null;
                if (dict != null)
                {
                    string s = dict["CombatRadius"];
                    if (!string.IsNullOrEmpty(s)) return s;
                }
            }
            catch { /* 忽略 */ }
            return DeckOpsUiText.T("TipRadius", "作战半径：", "Combat radius: ");
        }
    }

    /// <summary>
    /// **原版右键 UI 形式的菜单**（用户 2026-10-12："右键点击飞机，应该有原版右键 ui 形式的菜单"）。
    ///
    /// 直接复用**原版那套** Noesis `ContextMenu` + `ContextMenuItem` 数据模型，挂到
    /// `MainGameView.Instance.ContextMenuCanvas.ContextMenu`（原版右键单位就是往它塞 ItemsSource 再 IsOpen），
    /// 于是外观/交互跟原版右键单位完全一致（样式键 `ContextMenuItem` 由全局资源字典提供）。
    ///
    /// 菜单项：转移到… / 加油 / 整备挂载（子菜单选挂载） / 去起飞位 —— 不满足条件的项**变灰**。
    /// </summary>
    internal static class DeckOpsVanillaContextMenu
    {
        /// <summary>
        /// 把菜单挂到原版容器上；成功返回 true（失败只是不弹菜单，不影响选中）。
        ///
        /// ★ 显示规则（用户 2026-10-13："前往…等功能应该提供给右键飞机的菜单。右键菜单加油、整备等应该
        ///   目标点具有对应功能才显示而不是变黑"）：
        ///   · **位置/目标功能相关的项**（加油 / 整备挂载 / 回收至机库）—— 位子没有那项功能就**根本不加进来**
        ///     （原版 `ContextMenuItem` 没有 Visibility，只有 `IsEnabled`；想"不显示"只能不 Add）；
        ///   · **动作类**（转移 / 前往起飞位 / 前往整备位 / 前往加油位 / 前往升降机 / 停止滑行 / 倒车回出发点）
        ///     —— 与在哪无关，**常显**，用 `IsEnabled`（忙碌中/不适用时变灰）。
        /// </summary>
        public static bool Show(DeckOpsAircraft ent,
                                Action moveTo, Action fuel, Action<string> rearm, Action launch, Action recall,
                                Action elevator = null, Action goRearm = null, Action goFuel = null,
                                Action pause = null, Action resume = null, Action back = null)
        {
            try
            {
                if (ent == null || ent.Vehicle == null) return false;

                bool canOrder = ent.CanAcceptOrders;
                bool fitsFuel = ((ent.CurrentSpotFeatures & DeckOpsFeature.Fueling) != 0)
                             || ((ent.TargetSpotFeatures & DeckOpsFeature.Fueling) != 0);
                bool fitsRearm = ((ent.CurrentSpotFeatures & DeckOpsFeature.Rearming) != 0)
                              || ((ent.TargetSpotFeatures & DeckOpsFeature.Rearming) != 0);
                bool rearmBlocked = DeckOpsPanelRoot.ServiceBlockerOf(ent) != null;

                var items = new TrulyObservableCollection<SeapowerUI.ViewModels.ContextMenuItem>();

                items.Add(new SeapowerUI.ViewModels.ContextMenuItem(
                    DeckOpsUiText.T("MoveTo", "转移至…", "Move to…"),
                    null, new DelegateCommand(_ => { if (moveTo != null) moveTo(); })));

                /* ── 「前往…」这一族（与甲板图右栏那几颗按钮同一件事）──
                 * 已在起飞代办队列里的飞机：这一项变成「取消起飞代办」（用户 2026-10-17）。 */
                bool waitingLaunch = DeckOpsZones.IsWaitingForLaunch(ent);
                bool readyOnLp = ent.Phase == DeckOpsPhase.AtLaunchReady;
                items.Add(new SeapowerUI.ViewModels.ContextMenuItem(
                    readyOnLp ? DeckOpsUiText.T("LaunchNow", "起飞", "Launch now")
                              : waitingLaunch ? DeckOpsUiText.T("CancelLaunch", "取消起飞代办", "Cancel launch queue")
                                              : DeckOpsUiText.T("Launch", "前往起飞位", "To launch point"),
                    null, new DelegateCommand(_ =>
                    {
                        if (readyOnLp) DeckOpsZones.LaunchFromLaunchPoint(ent);
                        else if (waitingLaunch) DeckOpsZones.CancelLaunchWait(ent);
                        else if (launch != null) launch();
                    }),
                    new ReactiveProperty<bool>(canOrder || waitingLaunch || readyOnLp).ToReadOnlyReactiveProperty()));

                items.Add(new SeapowerUI.ViewModels.ContextMenuItem(
                    DeckOpsUiText.T("GoRearmSpot", "前往整备位", "To rearm spot"),
                    null, new DelegateCommand(_ => { if (goRearm != null) goRearm(); }),
                    new ReactiveProperty<bool>(canOrder).ToReadOnlyReactiveProperty()));

                items.Add(new SeapowerUI.ViewModels.ContextMenuItem(
                    DeckOpsUiText.T("GoFuelSpot", "前往加油位", "To fuel spot"),
                    null, new DelegateCommand(_ => { if (goFuel != null) goFuel(); }),
                    new ReactiveProperty<bool>(canOrder).ToReadOnlyReactiveProperty()));

                // 「前往升降机」（用户 2026-10-13）：与面板那颗同一件事 —— 自动挑最近的可用升降机
                items.Add(new SeapowerUI.ViewModels.ContextMenuItem(
                    DeckOpsUiText.T("GoElevSpot", "前往升降机", "To elevator"),
                    null, new DelegateCommand(_ => { if (elevator != null) elevator(); }),
                    new ReactiveProperty<bool>(canOrder).ToReadOnlyReactiveProperty()));

                /* ── 「滑行」子菜单：暂停 / 继续 / 停止 / 倒车回出发点（用户 2026-10-13）。
                 *  · **暂停**＝就地钉住、路线留着（能继续）；**停止**＝停在原地并把目标点清掉（这趟作废，
                 *    之后可以重新指定目标点）；**倒车回出发点**＝沿原路倒着退回出发位。
                 *  · 只在**正在甲板滑行**时才挂这个子菜单（机库那趟不算）。 ── */
                if (DeckOpsMove.IsTaxiPhase(ent.Phase) && !DeckOpsMove.InHangarOps(ent))
                {
                    /* 可按的规矩（用户 2026-10-13）：暂停＝滑行中；继续＝仅暂停时；
                     * 倒车回出发点＝仅暂停时、且出发点没被别人占。 */
                    var taxi = new TrulyObservableCollection<SeapowerUI.ViewModels.ContextMenuItem>();
                    taxi.Add(new SeapowerUI.ViewModels.ContextMenuItem(
                        DeckOpsUiText.T("MenuPause", "暂停", "Pause"),
                        null, new DelegateCommand(_ => { if (pause != null) pause(); }),
                        new ReactiveProperty<bool>(DeckOpsMove.CanPause(ent)).ToReadOnlyReactiveProperty()));
                    taxi.Add(new SeapowerUI.ViewModels.ContextMenuItem(
                        DeckOpsUiText.T("MenuResume", "继续", "Resume"),
                        null, new DelegateCommand(_ => { if (resume != null) resume(); }),
                        new ReactiveProperty<bool>(ent.TaxiPaused).ToReadOnlyReactiveProperty()));
                    // 「倒车回出发点」：**灰掉时把原因挂在悬浮提示上**（用户 2026-10-14："我怎么暂停和
                    // 继续状态都没法点倒车回" —— 得让它说出来卡在哪一条：没滑行 / 没暂停 / 出发点被占 / 还没开出出发点）
                    string backWhy = DeckOpsMove.ReverseBlockReason(ent);
                    taxi.Add(new SeapowerUI.ViewModels.ContextMenuItem(
                        DeckOpsUiText.T("MenuBack", "倒车回出发点", "Back to origin"),
                        null, new DelegateCommand(_ => { if (back != null) back(); }),
                        new ReactiveProperty<bool>(backWhy.Length == 0).ToReadOnlyReactiveProperty(),
                        null, backWhy.Length == 0 ? null : backWhy));
                    items.Add(new SeapowerUI.ViewModels.ContextMenuItem(
                        DeckOpsUiText.T("MenuTaxi", "滑行", "Taxi"), taxi, null));
                }

                /* ── 就地作业类：**位子/目标有这项功能才显示**（没有就不加，别摆个灰的）── */
                if (fitsFuel)
                    items.Add(new SeapowerUI.ViewModels.ContextMenuItem(
                        DeckOpsUiText.T("Fuel", "加油", "Refuel"),
                        null, new DelegateCommand(_ => { if (fuel != null) fuel(); }),
                        new ReactiveProperty<bool>(canOrder).ToReadOnlyReactiveProperty()));

                // 整备挂载 → 子菜单（每个挂载一项）。**和甲板图右栏那个下拉同一份数据**
                // （`DeckOpsVanillaPanel.LoadoutChoices`）⇒ 显示名、"还能装几套"、悬浮弹药清单都一致。
                var sub = new TrulyObservableCollection<SeapowerUI.ViewModels.ContextMenuItem>();
                try
                {
                    List<string> keys;
                    var choices = DeckOpsPanelRoot.LoadoutChoices(ent, out keys);
                    for (int i = 0; i < choices.Count; i++)
                    {
                        string k = choices[i].Key;
                        sub.Add(new SeapowerUI.ViewModels.ContextMenuItem(
                            choices[i].Display, null, new DelegateCommand(_ => { if (rearm != null) rearm(k); }),
                            null, null, DeckOpsLoadoutChoice.TipText(choices[i])));
                    }
                }
                catch { /* 忽略 */ }
                if (fitsRearm && sub.Count > 0)
                    items.Add(new SeapowerUI.ViewModels.ContextMenuItem(
                        DeckOpsUiText.T("Rearm", "整备挂载", "Rearm loadout"),
                        sub, null,
                        new ReactiveProperty<bool>(canOrder && !rearmBlocked).ToReadOnlyReactiveProperty()));

                // 回收进机库（用户 2026-10-12）：人在升降机位上、或正要去 —— 才有这一项
                if ((ent.CurrentZone == DeckOpsRole.Elevator) || (ent.TargetZone == DeckOpsRole.Elevator))
                    items.Add(new SeapowerUI.ViewModels.ContextMenuItem(
                        DeckOpsUiText.T("Recall", "回收至机库", "Recall to hangar"),
                        null, new DelegateCommand(_ => { if (recall != null) recall(); }),
                        new ReactiveProperty<bool>(canOrder).ToReadOnlyReactiveProperty()));

                var mgv = SeapowerUI.MainGameView.Instance;
                var canvas = mgv != null ? mgv.ContextMenuCanvas : null;
                if (canvas == null) return false;
                canvas.ContextMenu.ItemsSource = items;
                canvas.ContextMenu.IsOpen = true;
                return true;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 原版右键菜单异常: " + e.Message);
                return false;
            }
        }

        /// <summary>
        /// **右键起飞位/降落位**时弹的菜单（用户 2026-10-12："右键起飞、降落位时应该显示开关起飞位"）。
        /// 就一项：切换这个点位的开/关（与甲板图右栏那颗「开关起降位」同一套逻辑）。
        /// </summary>
        public static bool ShowPointToggle(string section, Action toggle)
        {
            var one = new List<KeyValuePair<string, Action>>
            {
                new KeyValuePair<string, Action>(
                    DeckOpsUiText.T("ToggleLaunch", "起降位开关", "Toggle launch/recovery") + DeckOpsUiText.Paren(section),
                    toggle)
            };
            return ShowPointToggles(one);
        }

        /// <summary>
        /// **重叠点位的多条目菜单**：每个命中点位一条「起降位开关（段名）」。
        /// 用户 2026-10-19：起飞位 L3 与降落位 R2 叠在一起时，右键要能分别开关两个。
        /// </summary>
        public static bool ShowPointToggles(List<KeyValuePair<string, Action>> entries)
        {
            try
            {
                if (entries == null || entries.Count == 0) return false;
                var items = new TrulyObservableCollection<SeapowerUI.ViewModels.ContextMenuItem>();
                for (int i = 0; i < entries.Count; i++)
                {
                    var action = entries[i].Value;
                    items.Add(new SeapowerUI.ViewModels.ContextMenuItem(
                        entries[i].Key, null,
                        new DelegateCommand(_ => { if (action != null) action(); })));
                }

                var mgv = SeapowerUI.MainGameView.Instance;
                var canvas = mgv != null ? mgv.ContextMenuCanvas : null;
                if (canvas == null) return false;
                canvas.ContextMenu.ItemsSource = items;
                canvas.ContextMenu.IsOpen = true;
                return true;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 点位右键菜单异常: " + e.Message);
                return false;
            }
        }

        /// <summary>
        /// **航空管制**里的"飞行操作"菜单（用户 2026-10-13）：高度（原版）/ 速度（原版）/
        /// 盘旋等待 / 返回编队 / 清除航线 —— 组好后挂到原版右键容器上。
        /// </summary>
        public static bool ShowFlight(ObjectBase veh, Action beforeCommand = null)
        {
            try
            {
                if (veh == null) return false;
                var items = DeckOpsFlight.MenuItems(veh, beforeCommand);
                if (items == null || items.Count == 0) return false;

                var mgv = SeapowerUI.MainGameView.Instance;
                var canvas = mgv != null ? mgv.ContextMenuCanvas : null;
                if (canvas == null) return false;
                canvas.ContextMenu.ItemsSource = items;
                canvas.ContextMenu.IsOpen = true;
                return true;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 飞行操作菜单异常: " + e.Message);
                return false;
            }
        }

        /// <summary>
        /// **右键小队（编队组头）**的菜单（用户 2026-10-12）：去起飞位 / 整备。
        /// 两项都是"对小队里每一架下同一道令"，逐架按各自的既定条件校验（不满足的会被拒）。
        /// </summary>
        /// <param name="rearmAll">整备（参数＝挂载内部名，"" = 默认挂载）。</param>
        /// <param name="loadouts">小队挂载清单（**和单机右键、甲板图右栏那个下拉同一份数据**）。
        /// 传了就把「整备」变成**挂载子菜单**（用户 2026-10-14："甲板进程表右边栏对小队的右键指令，
        /// 整备没有下拉条"）。</param>
        public static bool ShowSquad(string squadName, Action launchAll, Action<string> rearmAll,
                                     Action goRearmAll = null, Action goFuelAll = null, Action goElevAll = null,
                                     List<DeckOpsLoadoutChoice> loadouts = null)
        {
            try
            {
                var items = new TrulyObservableCollection<SeapowerUI.ViewModels.ContextMenuItem>();
                items.Add(new SeapowerUI.ViewModels.ContextMenuItem(
                    DeckOpsUiText.T("Launch", "前往起飞位", "Launch"),
                    null, new DelegateCommand(_ => { if (launchAll != null) launchAll(); })));
                // 「去整备位 / 去加油位」（用户 2026-10-13）：与单机那颗一样，给队里每架**自动找最近的可用点**
                items.Add(new SeapowerUI.ViewModels.ContextMenuItem(
                    DeckOpsUiText.T("GoRearmSpot", "前往整备位", "To rearm spot"),
                    null, new DelegateCommand(_ => { if (goRearmAll != null) goRearmAll(); })));
                items.Add(new SeapowerUI.ViewModels.ContextMenuItem(
                    DeckOpsUiText.T("GoFuelSpot", "前往加油位", "To fuel spot"),
                    null, new DelegateCommand(_ => { if (goFuelAll != null) goFuelAll(); })));
                items.Add(new SeapowerUI.ViewModels.ContextMenuItem(
                    DeckOpsUiText.T("GoElevSpot", "前往升降机", "To elevator"),
                    null, new DelegateCommand(_ => { if (goElevAll != null) goElevAll(); })));
                // ★ 「整备」＝**挂载子菜单**（与单机右键那一项同构）：每个挂载一项，
                //   显示名/"还能装几套"、悬浮弹药清单（`DeckOpsLoadoutChoice.TipText`）都一致。
                if (loadouts != null && loadouts.Count > 0)
                {
                    var rearmSub = new TrulyObservableCollection<SeapowerUI.ViewModels.ContextMenuItem>();
                    for (int i = 0; i < loadouts.Count; i++)
                    {
                        string k = loadouts[i].Key;
                        rearmSub.Add(new SeapowerUI.ViewModels.ContextMenuItem(
                            loadouts[i].Display, null,
                            new DelegateCommand(_ => { if (rearmAll != null) rearmAll(k); }),
                            null, null, DeckOpsLoadoutChoice.TipText(loadouts[i])));
                    }
                    items.Add(new SeapowerUI.ViewModels.ContextMenuItem(
                        DeckOpsUiText.T("Rearm", "整备", "Rearm"), rearmSub, null));
                }
                else
                {
                    // 拿不到挂载清单（比如队里没有 mod 管的飞机）→ 退回旧的一颗按钮（用面板当前选中的挂载）
                    items.Add(new SeapowerUI.ViewModels.ContextMenuItem(
                        DeckOpsUiText.T("Rearm", "整备", "Rearm"),
                        null, new DelegateCommand(_ => { if (rearmAll != null) rearmAll(""); })));
                }

                var mgv = SeapowerUI.MainGameView.Instance;
                var canvas = mgv != null ? mgv.ContextMenuCanvas : null;
                if (canvas == null) return false;
                canvas.ContextMenu.ItemsSource = items;
                canvas.ContextMenu.IsOpen = true;
                return true;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 小队右键菜单异常: " + e.Message);
                return false;
            }
        }
    }
}
