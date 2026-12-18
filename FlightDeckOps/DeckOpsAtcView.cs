using System;
using System.Collections.Generic;
using Noesis;
using SeaPower;
using UnityEngine;
using NColor = Noesis.Color;
using NRect  = Noesis.Rect;
using NPoint = Noesis.Point;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// **航空管制**面板的态势图（第四个面板的主视图，用户 2026-10-13 需求）：
    ///
    ///   · 以**本舰（航母）为中心**，画本舰所属、在显示范围内的飞机；
    ///   · **上北下南**（世界方位），无旋转 —— 映射见 <see cref="ToScreen"/>；
    ///   · 细同心圆 + 8 向辐射参考线（透明白），圈距＝**左右显示范围的五分之一**；
    ///   · 航母＝**绿色长方形箭头**（按本舰航向摆）；
    ///   · 显示每架（或折叠编队的**长机**）的**原版路点航线**：非选中**灰**、选中**绿**；
    ///   · **编队折叠**：长机 0.5 海里内的同编队飞机合成一个标记，点击选中**长机**；
    ///   · 左键选中；右键＝飞行操作菜单；**Ctrl+右键**＝指定路点、**Shift+右键**＝连续放置路点。
    ///
    /// 几何全部用 Noesis 的 `DrawingContext` 画（与 `DeckOpsMapView` 同一套写法）；
    /// 文字标签（圈距 nm / 折叠数量）走子控件，位置在 <see cref="Tick"/> 里算好。
    /// </summary>
    internal sealed class DeckOpsAtcView : Canvas
    {
        /// <summary>"海里 → 世界单位"（原版口径，见 `DeckOpsApproach` 下滑道那段）。</summary>
        public const float UnitsPerNm = 27.559496f;

        /// <summary>编队折叠判据：长机 0.5 海里以内的同编队飞机合并成一个标记。</summary>
        private const float FoldNm = 0.5f;

        /// <summary>可切换的**左右显示范围**档位（± 海里）。用户 2026-10-14 改成 15 / 25 / 45。</summary>
        public static readonly float[] Ranges = { 15f, 25f, 45f };

        private readonly FlightDeck _deck;

        /* ── 布局（每帧算一次，绘制与命中测试共用） ── */
        private sealed class Blip
        {
            public ObjectBase Leader;                 // 折叠时＝长机；命令/选中都作用在它身上
            public List<ObjectBase> Members = new List<ObjectBase>();   // 这一标记代表哪几架（含长机）
            public int Count = 1;                     // 折叠了几架
            public Vector3 World;                     // 绘制位置（折叠＝长机位置）
            public Vector2 Screen;
            public float HeadingDeg;                  // 屏幕角（0°＝正上＝北，顺时针）——朝向线用
            public bool Helo;
            public bool Selected;                     // 本机选中，或所在小队被选中
            public bool InSquad;
        }

        private readonly List<Blip> _blips = new List<Blip>();
        private float _k = 1f;                        // 像素 / 世界单位
        private float _cx, _cy;                       // 中心的屏幕坐标
        private float _halfPx;                        // 左右显示范围对应的像素（= 内框半宽）
        private Vector3 _carrier;                     // 本舰世界位置
        private bool _laid;

        /* ── 文字标签（子控件，避免在 OnRender 里改可视树） ── */
        private readonly List<TextBlock> _pool = new List<TextBlock>();
        private int _poolUsed;

        /* ── 面板接线 ── */
        public ObjectBase Selected;                   // 面板同步进来的当前选中
        public UnitFormation SelectedSquad;           // 小队高亮（与甲板进程表同一套语义）
        public Action<ObjectBase> OnPick;             // 左键选中（折叠标记给长机）
        public Action<ObjectBase> OnContext;          // 右键 → 面板弹飞行操作菜单
        public Action<string> OnStatus;               // 状态栏提示
        /// <summary>Ctrl/Shift+右键指定路点（append=false 时先清空航线，＝原版"指定路点"；true＝连续放置）。</summary>
        public Action<GeoPosition, bool> OnWaypoint;

        /// <summary>
        /// 当前左右显示范围（± 海里）。默认给最大档 **15**——名单收的是 18 海里内的飞机，
        /// 默认这档才"一眼看全"（档位按钮在图框左上角，可随时切 2/5/10）。
        /// </summary>
        public float RangeNm = 15f;

        private NColor _bg = NColor.FromArgb(255, 8, 14, 20);

        public DeckOpsAtcView(FlightDeck deck)
        {
            _deck = deck;
            MouseLeftButtonUp += OnLeftUp;
            MouseRightButtonDown += OnRightDown;
            // 档位切换控件搬到**面板底栏**（用户 2026-10-14："ATC 页面应该没有重渲染底图等按钮，
            // 改为左右切换显示距离档位"）—— 见 `DeckOpsPanelRoot` 的 ATC 底栏那一行。
        }

        /* ══════════════════════════════════════════════════════════════════
         *  布局
         * ══════════════════════════════════════════════════════════════════ */

        protected override Size MeasureOverride(Size availableSize)
        {
            float w = float.IsInfinity(availableSize.Width) ? 480f : availableSize.Width;
            float h = float.IsInfinity(availableSize.Height) ? 320f : availableSize.Height;
            return new Size(w, h);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            Size s = base.ArrangeOverride(finalSize);
            try
            {
                // 层里的绘制不会被控件边界自动裁掉 → 显式挂 Clip（同 `DeckOpsMapView`）
                Clip = new RectangleGeometry { Rect = new NRect(0f, 0f, finalSize.Width, finalSize.Height) };
            }
            catch { /* 忽略 */ }
            return s;
        }

        /// <summary>世界 → 屏幕。**上北下南**：屏幕 x = 东（世界 +X），屏幕 y 向下 = 南（世界 −Z）。</summary>
        public Vector2 ToScreen(Vector3 world)
        {
            return new Vector2(_cx + (world.x - _carrier.x) * _k, _cy - (world.z - _carrier.z) * _k);
        }

        /// <summary>屏幕 → 世界（y 取本舰高度：航点高度由原版的"高度模式"另定，这里只要水平位置）。</summary>
        public Vector3 ToWorld(float sx, float sy)
        {
            if (_k <= 0.0001f) return _carrier;
            return new Vector3(_carrier.x + (sx - _cx) / _k, _carrier.y, _carrier.z - (sy - _cy) / _k);
        }

        /// <summary>世界航向（度，0＝北、顺时针）→ 屏幕角（弧度，0＝上、顺时针）。</summary>
        private static float ScreenAngle(Vector3 forward)
        {
            float deg = Mathf.Atan2(forward.x, forward.z) * Mathf.Rad2Deg;
            return deg * Mathf.Deg2Rad;
        }

        /// <summary>布局节流（10 Hz 就够顺，别每帧重建 blip 与标签）。</summary>
        private float _nextLayout;

        /// <summary>算出本帧的布局（中心、比例、blip 列表）。面板每帧调（内部节流到 10 Hz）。</summary>
        public void Tick()
        {
            try
            {
                if (Time.unscaledTime < _nextLayout) return;
                _nextLayout = Time.unscaledTime + 0.1f;

                float w = ActualWidth, h = ActualHeight;
                if (w <= 1f || h <= 1f) { _laid = false; return; }

                var ship = _deck != null ? _deck._baseObject : null;
                if (ship == null || ship.transform == null) { _laid = false; return; }
                _carrier = ship.transform.position;

                float pad = 18f;
                _cx = w * 0.5f; _cy = h * 0.5f;
                _halfPx = Mathf.Max(10f, Mathf.Min(w, h) * 0.5f - pad);
                // 比例由**左右显示范围**定（用户要求）；圆/纵向都用同一个 k ⇒ 同心圆是真圆
                float halfWorld = Mathf.Max(0.001f, RangeNm * UnitsPerNm);
                _k = _halfPx / halfWorld;

                BuildBlips(ship);
                _laid = true;
                UpdateLabels();
                InvalidateVisual();
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 航空管制布局异常: " + e.Message);
                _laid = false;
            }
        }

        /// <summary>
        /// 本舰所属、**且现在在飞的**飞机（原版权威列表 `ObjectBase._childAircraft`）。
        /// 停在甲板上的（起飞前、降落后）在这里就滤掉 —— ATC 只管空中的飞机。
        /// </summary>
        private List<ObjectBase> OwnAircraft(ObjectBase ship)
        {
            var list = new List<ObjectBase>();
            try
            {
                var src = ship != null ? ship._childAircraft : null;
                if (src == null) return list;
                for (int i = 0; i < src.Count; i++)
                {
                    var a = src[i];
                    if (a == null || a.transform == null) continue;
                    try { if (a.IsDestroyed) continue; } catch { }
                    if (OnDeck(a)) continue;                 // 甲板上的不显示（用户 2026-10-14）
                    list.Add(a);
                }
            }
            catch { /* 忽略 */ }
            return list;
        }

        /// <summary>
        /// 这架现在是不是"**还在甲板上**"（起飞前 / 降落后）—— ATC 图与右栏名单都不显示这类飞机
        /// （用户 2026-10-14："在甲板的飞机（起飞前、降落后）不显示在 ATC 页面"）。
        /// 归 mod 管的看相位；没登记的（比如 AI 的飞机）按**高度**判（1 个世界单位 ≈ 67 m，
        /// 贴着甲板就是与本舰同一个高度）。
        /// </summary>
        public static bool OnDeck(ObjectBase veh, Vector3 carrierPos)
        {
            try
            {
                if (veh == null || veh.transform == null) return true;
                DeckOpsAircraft e;
                if (FlightDeckOpsRuntime.TryGet(veh, out e) && e != null)
                {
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
                            return true;
                    }
                    return false;                              // Launching / Airborne / Approaching：在飞
                }
                return (veh.transform.position.y - carrierPos.y) < 0.5f;
            }
            catch { return false; }
        }

        private static Vector3 XZ(Vector3 v) { return new Vector3(v.x, 0f, v.z); }

        /// <summary>建 blip：范围过滤 → 编队折叠（长机 0.5 nm 内合并）→ 排序（选中的最后画）。</summary>
        private void BuildBlips(ObjectBase ship)
        {
            _blips.Clear();
            var all = OwnAircraft(ship);
            float maxU = RangeNm * UnitsPerNm;

            // 范围过滤（水平距离）
            var inRange = new List<ObjectBase>();
            for (int i = 0; i < all.Count; i++)
            {
                if (XZ(all[i].transform.position - _carrier).magnitude <= maxU) inRange.Add(all[i]);
            }

            // 按编队分组
            var byForm = new Dictionary<UnitFormation, List<ObjectBase>>();
            var loose = new List<ObjectBase>();
            for (int i = 0; i < inRange.Count; i++)
            {
                UnitFormation f = null;
                try { f = inRange[i].Formation; } catch { }
                if (f == null) { loose.Add(inRange[i]); continue; }
                List<ObjectBase> l;
                if (!byForm.TryGetValue(f, out l)) { l = new List<ObjectBase>(); byForm[f] = l; }
                l.Add(inRange[i]);
            }

            float foldU = FoldNm * UnitsPerNm;
            foreach (var kv in byForm)
            {
                var f = kv.Key;
                var members = kv.Value;
                ObjectBase leader = null;
                try
                {
                    var st = f.LeaderStation;
                    if (st != null) leader = st.UnitObject;
                }
                catch { }
                if (leader == null)
                {
                    for (int i = 0; i < members.Count; i++) { if (members[i].IsFormationLeader) { leader = members[i]; break; } }
                }
                if (leader == null) leader = members[0];

                var leaderPos = leader.transform.position;
                var folded = new List<ObjectBase>();
                var separate = new List<ObjectBase>();
                for (int i = 0; i < members.Count; i++)
                {
                    if (ReferenceEquals(members[i], leader)) continue;
                    if (XZ(members[i].transform.position - leaderPos).magnitude <= foldU) folded.Add(members[i]);
                    else separate.Add(members[i]);
                }
                AddBlip(leader, folded, maxU);
                for (int i = 0; i < separate.Count; i++) AddBlip(separate[i], null, maxU);
            }
            for (int i = 0; i < loose.Count; i++) AddBlip(loose[i], null, maxU);

            // 选中的画在最后（压在最上层）
            _blips.Sort((a, b) => (a.Selected ? 1 : 0).CompareTo(b.Selected ? 1 : 0));
        }

        private void AddBlip(ObjectBase leader, List<ObjectBase> folded, float maxU)
        {
            if (leader == null || leader.transform == null) return;
            var pos = leader.transform.position;
            if (XZ(pos - _carrier).magnitude > maxU)
            {
                // **长机出了显示范围**：被它折进来的僚机**各自单画**（它们可能还在范围内）。
                // 否则它们会跟着长机一起从图上消失，而右栏（18 nm 名单）里明明还有它们。
                if (folded != null)
                    for (int i = 0; i < folded.Count; i++) AddBlip(folded[i], null, maxU);
                return;
            }

            var members = new List<ObjectBase>();
            members.Add(leader);
            if (folded != null) members.AddRange(folded);

            var b = new Blip
            {
                Leader = leader,
                Members = members,
                Count = members.Count,
                World = pos,
                Screen = ToScreen(pos),
                HeadingDeg = ScreenAngle(leader.transform.forward) * Mathf.Rad2Deg,
                Helo = leader is Helicopter,
            };
            // 选中判定按**标记里的每一架**算：这样"从名单里选中一架被折叠的僚机"时，
            // 那个折叠标记同样会亮起来（只按长机判的话它不亮）。
            b.Selected = ContainsSelected(members);
            b.InSquad = IsSquadMembers(members);
            if (b.InSquad) b.Selected = true;
            _blips.Add(b);
        }

        private bool ContainsSelected(List<ObjectBase> members)
        {
            if (Selected == null || members == null) return false;
            for (int i = 0; i < members.Count; i++) if (ReferenceEquals(members[i], Selected)) return true;
            return false;
        }

        private bool IsSquadMembers(List<ObjectBase> members)
        {
            if (SelectedSquad == null || members == null) return false;
            for (int i = 0; i < members.Count; i++) if (IsInSquad(members[i], SelectedSquad)) return true;
            return false;
        }

        private static bool IsInSquad(ObjectBase ob, UnitFormation f)
        {
            try { return ob != null && f != null && ReferenceEquals(ob.Formation, f); }
            catch { return false; }
        }

        /* ══════════════════════════════════════════════════════════════════
         *  绘制
         * ══════════════════════════════════════════════════════════════════ */

        protected override void OnRender(DrawingContext ctx)
        {
            base.OnRender(ctx);
            float w = ActualWidth, h = ActualHeight;
            if (w <= 1f || h <= 1f) return;

            ctx.DrawRectangle(new SolidColorBrush(_bg), null, new NRect(0f, 0f, w, h));
            if (!_laid) return;

            DrawGrid(ctx);
            DrawRoutes(ctx);
            DrawCarrier(ctx);
            for (int i = 0; i < _blips.Count; i++) DrawBlip(ctx, _blips[i]);
        }

        /// <summary>细同心圆 + 8 向辐射线。圈距＝左右显示范围的 1/5（用户要求"单位随比例尺变化"）。</summary>
        private void DrawGrid(DrawingContext ctx)
        {
            uint grid = 0x38FFFFFF;                                   // 透明白
            var pen = new Pen { Brush = new SolidColorBrush(ColorOf(grid)), Thickness = 1f };
            var dim = new Pen { Brush = new SolidColorBrush(ColorOf(0x20FFFFFFu)), Thickness = 1f };

            for (int i = 1; i <= 5; i++)
            {
                float r = _halfPx * i / 5f;
                bool outer = i == 5;
                ctx.DrawEllipse(null, outer ? pen : dim, new NPoint(_cx, _cy), r, r);
            }
            // 8 向（N/NE/E/…），长度 = 显示范围
            for (int i = 0; i < 8; i++)
            {
                float a = i * 45f * Mathf.Deg2Rad;
                float dx = Mathf.Sin(a) * _halfPx, dy = -Mathf.Cos(a) * _halfPx;
                ctx.DrawLine(i % 2 == 0 ? pen : dim,
                             new NPoint(_cx, _cy), new NPoint(_cx + dx, _cy + dy));
            }
            // 正北标记
            var northPen = new Pen { Brush = new SolidColorBrush(ColorOf(0xCC9FE8FFu)), Thickness = 1.4f };
            ctx.DrawLine(northPen, new NPoint(_cx, _cy), new NPoint(_cx, _cy - _halfPx));
        }

        /// <summary>原版路点航线：非选中灰、选中绿（用户要求）。折叠标记只画长机的。</summary>
        private void DrawRoutes(DrawingContext ctx)
        {
            for (int i = 0; i < _blips.Count; i++)
            {
                var b = _blips[i];
                var pts = new List<Vector2>();
                pts.Add(b.Screen);
                try
                {
                    int n = b.Leader.GetNumberOfWaypoints();
                    for (int k = 1; k <= n; k++)
                    {
                        var wp = b.Leader.GetWaypoint(k);
                        if (wp == null) continue;
                        Vector3 world = wp.WaypointPosition.ToUnity();
                        pts.Add(ToScreen(world));
                    }
                }
                catch { /* 读不到航点就不画 */ }
                if (pts.Count < 2) continue;

                // 选中的航线也是**半透明**的（用户 2026-10-14："选中的飞机航线也改为透明"），
                // 只是比未选中的亮一些、粗一点；底色是深色背景，所以箭头/标记仍压得住。
                uint col = b.Selected ? 0x8C4CE04Cu : 0x7096A2AEu;
                var pen = new Pen { Brush = new SolidColorBrush(ColorOf(col)), Thickness = b.Selected ? 1.8f : 1.2f };
                var sg = new StreamGeometry();
                using (StreamGeometryContext c = sg.Open())
                {
                    c.BeginFigure(new NPoint(pts[0].x, pts[0].y), false, false);
                    for (int k = 1; k < pts.Count; k++) c.LineTo(new NPoint(pts[k].x, pts[k].y), false, false);
                }
                ctx.DrawGeometry(null, pen, sg);
            }
        }

        /// <summary>
        /// 航母标记：**船型箭头**（用户 2026-10-14："将船的标识改为船型箭头"；
        /// 形状口径："一个长方形加一个尖尖的头"）——**前半是尖头、后半是等宽长方形**的舰体符号，
        /// 按本舰航向摆，绿色。之前那版画的是"尖艏 + 收窄舯部 + 开艉槽"的写实舰体外轮廓，太碎，
        /// 远看不像符号 —— 现在按用户口径简化成**两段**：矩形 + 尖头。
        /// </summary>
        private void DrawCarrier(DrawingContext ctx)
        {
            var ship = _deck != null ? _deck._baseObject : null;
            if (ship == null || ship.transform == null) return;
            var fwd = ship.transform.forward;
            float a = ScreenAngle(fwd);
            float ux = Mathf.Sin(a), uy = -Mathf.Cos(a);              // 前（艏）
            float rx = -uy, ry = ux;                                  // 右（右舷）

            // 舰体轮廓：(沿艏艉方向的前后, 半宽)，单位＝半长的倍数。
            // 6 个点：艏尖 → 右肩 → 右后 → 左后 → 左肩 → 回艏尖。`0.32` 是尖头与矩形的分界（尖头约占 1/3）。
            const float L = 16f;
            float[] f = { 1.00f, 0.32f, -1.00f, -1.00f, 0.32f, 1.00f };
            float[] w = { 0.00f, 0.50f, 0.50f, 0.50f, 0.50f, 0.00f };

            var pen = new Pen { Brush = new SolidColorBrush(ColorOf(0xFF06120Au)), Thickness = 1.2f };
            var fill = new SolidColorBrush(ColorOf(0xE03CDC64u));

            var sg = new StreamGeometry();
            using (StreamGeometryContext c = sg.Open())
            {
                bool first = true;
                int half = f.Length / 2;                  // 0..2 右舷（艏尖→右肩→右后），3..5 左舷（左后→左肩→回艏尖）
                for (int i = 0; i < f.Length; i++)
                {
                    // ⚠ **左舷那一半要把半宽取负** —— 之前漏了，12 个点全画在同一侧 ⇒ 多边形零面积 ⇒ 图标看不见
                    float side = i < half ? 1f : -1f;
                    float px = _cx + ux * (f[i] * L) + rx * (w[i] * L) * side;
                    float py = _cy + uy * (f[i] * L) + ry * (w[i] * L) * side;
                    if (first) { c.BeginFigure(new NPoint(px, py), true, true); first = false; }
                    else c.LineTo(new NPoint(px, py), false, false);
                }
            }
            ctx.DrawGeometry(fill, pen, sg);
        }

        private void DrawBlip(DrawingContext ctx, Blip b)
        {
            float r = b.Count > 1 ? 7f : 6f;
            uint col = b.Selected ? 0xFF3CDC64u : 0xFF9AA6B2u;
            uint stroke = b.Selected ? 0xFF000000u : 0xFF10161Eu;

            Noesis.Geometry g;
            if (b.Helo)
                g = new EllipseGeometry { Center = new NPoint(b.Screen.x, b.Screen.y), RadiusX = r, RadiusY = r };
            else
                g = new RectangleGeometry { Rect = new NRect(b.Screen.x - r, b.Screen.y - r, r * 2f, r * 2f) };
            ctx.DrawGeometry(new SolidColorBrush(ColorOf((col & 0x00FFFFFFu) | 0x60000000u)),
                             new Pen { Brush = new SolidColorBrush(ColorOf(stroke)), Thickness = 1.6f }, g);

            // 朝向线
            float a = b.HeadingDeg * Mathf.Deg2Rad;
            ctx.DrawLine(new Pen { Brush = new SolidColorBrush(ColorOf((col & 0x00FFFFFFu) | 0xC0000000u)), Thickness = 1.6f },
                         new NPoint(b.Screen.x, b.Screen.y),
                         new NPoint(b.Screen.x + Mathf.Sin(a) * 14f, b.Screen.y - Mathf.Cos(a) * 14f));

            // 折叠标记：外圈再套一个方框，表示"这里有好几架"
            if (b.Count > 1)
                ctx.DrawRectangle(null, new Pen { Brush = new SolidColorBrush(ColorOf(0xFFFFFFFFu)), Thickness = 1.2f },
                                  new NRect(b.Screen.x - r - 4f, b.Screen.y - r - 4f, (r + 4f) * 2f, (r + 4f) * 2f));
        }

        /* ══════════════════════════════════════════════════════════════════
         *  文字标签（子控件）
         * ══════════════════════════════════════════════════════════════════ */

        private TextBlock Label(int idx, uint argb)
        {
            while (_pool.Count <= idx)
            {
                var t = new TextBlock { IsHitTestVisible = false, FontSize = 11f, LineHeight = 15f };
                _pool.Add(t);
                Children.Add(t);
            }
            var tb = _pool[idx];
            tb.Foreground = new SolidColorBrush(ColorOf(argb));
            tb.Visibility = Visibility.Visible;
            return tb;
        }

        private void UpdateLabels()
        {
            _poolUsed = 0;
            // ① 折叠数量（如 "×3"）—— 写在标记右上角
            for (int i = 0; i < _blips.Count; i++)
            {
                var b = _blips[i];
                if (b.Count <= 1) continue;
                var t = Label(_poolUsed++, 0xFFE8EEF5);
                t.Text = "×" + b.Count;
                Canvas.SetLeft(t, b.Screen.x + 10f);
                Canvas.SetTop(t, b.Screen.y - 20f);
            }
            // ①b 选中目标的标签（名字；折叠时带 ×数量）
            for (int i = 0; i < _blips.Count; i++)
            {
                var b = _blips[i];
                if (!b.Selected) continue;
                var t = Label(_poolUsed++, 0xFF7CF59Cu);
                string nm = "";
                try { nm = b.Leader.Name != null ? b.Leader.Name.Value : ""; } catch { }
                t.Text = nm + (b.Count > 1 ? " ×" + b.Count : "");
                Canvas.SetLeft(t, b.Screen.x + 10f);
                Canvas.SetTop(t, b.Screen.y + 4f);
            }

            // ② 圈距读数（放在正北那条线上，随比例尺变）
            float stepNm = RangeNm / 5f;
            for (int i = 5; i >= 1; i -= 2)
            {
                var t = Label(_poolUsed++, 0x889FE8FF);
                t.Text = (stepNm * i).ToString("0.#") + " nm";
                Canvas.SetLeft(t, _cx + 4f);
                Canvas.SetTop(t, _cy - _halfPx * i / 5f + 1f);
            }
            for (int i = _poolUsed; i < _pool.Count; i++) _pool[i].Visibility = Visibility.Collapsed;
        }

        private static NColor ColorOf(uint argb)
        {
            return NColor.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
        }

        /* ══════════════════════════════════════════════════════════════════
         *  鼠标
         * ══════════════════════════════════════════════════════════════════ */

        private Blip HitTest(float x, float y)
        {
            for (int i = _blips.Count - 1; i >= 0; i--)
            {
                var q = _blips[i].Screen;
                if (Mathf.Abs(q.x - x) <= 12f && Mathf.Abs(q.y - y) <= 12f) return _blips[i];
            }
            return null;
        }

        private void OnLeftUp(object s, MouseButtonEventArgs e)
        {
            try
            {
                if (!_laid) return;
                var p = e.GetPosition(this);
                var b = HitTest(p.X, p.Y);
                if (b != null)
                {
                    var cb = OnPick;
                    if (cb != null) cb(b.Leader);
                }
                e.Handled = true;
            }
            catch (Exception ex) { FlightDeckOpsDebug.Diag("FlightDeckOps: 航空管制点击异常: " + ex.Message); }
        }

        private void OnRightDown(object s, MouseButtonEventArgs e)
        {
            try
            {
                if (!_laid) return;
                var p = e.GetPosition(this);

                // **Ctrl / Shift + 右键 = 指定路点 / 连续放置路点**（作用在"当前选中"那架上）
                bool ctrl = false, shift = false;
                try
                {
                    ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
                    shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
                }
                catch { /* 输入不可用时按"无修饰键"处理 */ }

                // 先看有没有点在某个标记上（点在标记上＝先切换选中，再执行命令）
                var hit = HitTest(p.X, p.Y);
                if (hit != null && !ctrl && !shift)
                {
                    var pick = OnPick;
                    if (pick != null) pick(hit.Leader);
                }

                if (ctrl || shift)
                {
                    var sel = Selected != null ? Selected : (hit != null ? hit.Leader : null);
                    if (sel == null)
                    {
                        Status(DeckOpsUiText.T("AtcNeedSel", "请先选中一架飞机", "Select an aircraft first"));
                    }
                    else
                    {
                        var world = ToWorld(p.X, p.Y);
                        GeoPosition geo;
                        try { geo = Utils.worldPositionFromUnityToLongLat(world, Globals._currentCenterTile); }
                        catch { geo = default(GeoPosition); }
                        geo._height = 0f;                     // 高度交给原版的"高度模式"
                        var cb = OnWaypoint;
                        if (cb != null) cb(geo, shift);
                    }
                }
                else
                {
                    var sel = Selected != null ? Selected : (hit != null ? hit.Leader : null);
                    if (sel == null)
                    {
                        Status(DeckOpsUiText.T("AtcNeedSel", "请先选中一架飞机", "Select an aircraft first"));
                    }
                    else
                    {
                        var cb = OnContext;
                        if (cb != null) cb(sel);
                    }
                }
                e.Handled = true;
            }
            catch (Exception ex) { FlightDeckOpsDebug.Diag("FlightDeckOps: 航空管制右键异常: " + ex.Message); }
        }

        private void Status(string s)
        {
            var cb = OnStatus;
            if (cb != null) cb(s);
        }

        /* ── 供面板使用的小工具 ── */

        /// <summary>
        /// 这架现在是不是"**还在甲板上**"（起飞前 / 降落后）—— ATC 图与名单都不显示这类飞机
        /// （用户 2026-10-14："在甲板的飞机（起飞前、降落后）不显示在 ATC 页面"）。
        /// 归 mod 管的看相位；没登记的（比如 AI 的飞机）按**高度**判（1 个世界单位 ≈ 67 m，
        /// 贴着甲板就是与本舰同一个高度）。
        /// </summary>
        public bool OnDeck(ObjectBase veh) { return OnDeck(veh, _carrier); }

        /// <summary>档位：左/右切换（面板底栏那两颗箭头用）。`dir` = ±1。</summary>
        public void StepRange(int dir)
        {
            int i = 0;
            for (int k = 0; k < Ranges.Length; k++) if (Mathf.Abs(Ranges[k] - RangeNm) < 0.01f) i = k;
            i = (i + (dir >= 0 ? 1 : -1) + Ranges.Length) % Ranges.Length;
            RangeNm = Ranges[i];
            _nextLayout = 0f;
            Tick();                                        // 立刻按新档位重算
        }

        /// <summary>当前档位的显示文字（面板底栏用）。</summary>
        public string RangeLabel() { return "±" + RangeNm.ToString("0.#") + " nm"; }
    }
}
