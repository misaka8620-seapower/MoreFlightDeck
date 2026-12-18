using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Linq;
using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// **可视化飞行甲板调度面板**（替代原先那个纯列表面板）。
    ///
    /// 按用户 2026-10-09 的规格：
    ///   · 沿用原版出库 UI 的两项选择：**飞机类型 + 中队**（去掉了"选挂载"——挂载稍后用"整备"指令改）；
    ///     出库调用照抄原版 `FlightDeckTestUI` 的配方：
    ///         var ltp = new LaunchTaskParameters(); ltp._launchCount = n;
    ///         deck.createLaunchTask(vehicleTypeOnBoard, loadout, squadron, callsign, ltp);
    ///     （挂载位随便给一个，mod 的出库本来就强制空机，见 `DeckOpsLaunch_EmptyLoadoutPatch`）
    ///   · **不自动选梯**：面板上手动挑一台升降机；下单前把**其它梯**临时标成占用，
    ///     让原版 `HandlePendingLaunchTask` 只能挑到我们要的那台，发完再放开。
    ///   · 可视化：横着显示航母底图（mod 之前导出的 `snapshot/deck_snapshot*.png`，
    ///     带 `deck_snapshot.json` 的解析映射），标注**主要点位**：升降机 / 起飞位 / 降落点 / 存放位
    ///     （**不画路点与滑行路径**），并标出甲板上每架飞机。
    ///   · **右键飞机** → 菜单下达下一步指令：转移到某点位（再点目标点）/ 整备(选挂载) / 加油 / 去起飞位 / 回收入库。
    /// </summary>
    internal static class DeckOpsDeckPanel
    {
        private static Rect _win = new Rect(160f, 70f, 980f, 660f);
        private static bool _visible = true;
        /// <summary>
        /// 面板上"机型 / 中队 / 呼号 / 升降机 / 数量 / 挂载"的选择 —— **一舰一份**（用户 2026-10-13：
        /// "同时有两架 mod 航母，mod 功能是否会冲突" → "也改成一舰一份"）。
        /// 以前这几项是**全局静态**的 ⇒ 两艘航母的面板**互相覆盖**（最要命的是 `LoadoutName`：
        /// 它是"机库出库 / 整备用哪套挂载"的依据，A 船选的挂载会带到 B 船）。
        /// </summary>
        internal sealed class UiSel
        {
            public int TypeIdx, SquadIdx, CallsignIdx, ElevIdx = -1, Assign = 1;   // ElevIdx: -1 = 自动选择
            public string LoadoutName = "";
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<FlightDeck, UiSel> UiTable =
            new System.Runtime.CompilerServices.ConditionalWeakTable<FlightDeck, UiSel>();

        /// <summary>本舰的面板选择（**一舰一份**；没有就建）。</summary>
        internal static UiSel Ui(FlightDeck deck)
        {
            if (deck == null) return null;
            UiSel u;
            if (!UiTable.TryGetValue(deck, out u)) { u = new UiSel(); UiTable.Add(deck, u); }
            return u;
        }

        // 右键菜单
        private static ObjectBase _menuTarget;
        private static Vector2 _menuAt;
        private static bool _pickTarget;          // "转移至…"待选目标点
        private static string _status = "";

        // 底图（横置后的）
        private static DeckMeta _deck;
        private static Texture2D _deckTex;
        private static ObjectBase _deckShip;      // 底图是哪艘船的（换船要重渲）
        private static bool _deckBusy;            // 正在渲染，防重入
        private static string _deckNote = "";
        private static bool _flipX;               // 横置方向反了就在面板上翻一下
        private static float _zoom = 1f;
        private static Vector2 _pan;
        private static Rect _viewRect;

        private const int MaxTexSide = 1600;

        // 软边圆角方块（点位/位点/飞机标记用，减轻硬边锯齿）
        private static Texture2D _softSq;

        private static Texture2D SoftMarker()
        {
            if (_softSq != null) return _softSq;
            const int N = 32;
            _softSq = new Texture2D(N, N, TextureFormat.RGBA32, false);
            _softSq.wrapMode = TextureWrapMode.Clamp;
            _softSq.filterMode = FilterMode.Bilinear;
            float half = (N - 1) * 0.5f;
            float r = N * 0.22f;
            for (int y = 0; y < N; y++)
                for (int x = 0; x < N; x++)
                {
                    float dx = Mathf.Abs(x - half) - (half - r);
                    float dy = Mathf.Abs(y - half) - (half - r);
                    float d = Mathf.Sqrt(Mathf.Max(dx, 0f) * Mathf.Max(dx, 0f) +
                                         Mathf.Max(dy, 0f) * Mathf.Max(dy, 0f))
                              + Mathf.Min(Mathf.Max(dx, dy), 0f) - r;
                    float a = Mathf.Clamp01(0.5f - d);
                    _softSq.SetPixel(x, y, new Color(1f, 1f, 1f, a));
                }
            _softSq.Apply();
            return _softSq;
        }

        // ---- Alt+F11 面板（用户 2026-10-11："给 Alt+F11 那个的功能删了，除非不能删，只保留生成编辑器用图的按钮"）----
        // 现在这里**只剩**"甲板俯视快照 → 刷新单位 / 渲染并导出"（给浏览器版甲板编辑器当底图用）。
        // 原来的调度/调试窗口（`DrawWindow`：机型/中队/升降机选择、出库、顶视图渲染、横置翻转…）不再调用，
        // 代码留着以防要回退。
        private static Rect _snapWin = new Rect(200f, 80f, 560f, 420f);
        private static string _snapFilter = "";
        private static Vector2 _snapScroll;

        public static void Draw(ref bool show)
        {
            if (!show) return;
            try
            {
                _snapWin = GUI.Window(0x7D11, _snapWin, DrawSnapshotWindow, "甲板俯视快照（导出给编辑器当底图）");
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: 快照面板异常: " + e);
            }
        }

        private static void DrawSnapshotWindow(int id)
        {
            try
            {
                GUILayout.BeginVertical();
                DeckOpsSnapshotExport.AutoRefreshIfStale();
                GUILayout.BeginHorizontal();
                _snapFilter = GUILayout.TextField(_snapFilter ?? "", GUILayout.Width(180f));
                if (GUILayout.Button("刷新单位", GUILayout.Width(80f))) DeckOpsSnapshotExport.Refresh();
                if (GUILayout.Button("渲染并导出", GUILayout.Width(110f))) DeckOpsSnapshotExport.TryExport();
                GUILayout.EndHorizontal();

                var ships = DeckOpsSnapshotExport.Ships;
                _snapScroll = GUILayout.BeginScrollView(_snapScroll, GUILayout.Height(280f));
                if (ships != null)
                    for (int i = 0; i < ships.Count; i++)
                    {
                        var ob = ships[i];
                        if (ob == null) continue;
                        string label = DeckOpsTopView.Label(ob);
                        if (!string.IsNullOrEmpty(_snapFilter)
                            && label.IndexOf(_snapFilter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                        bool sel = ReferenceEquals(ob, DeckOpsSnapshotExport.Selected);
                        if (GUILayout.Button((sel ? "▶ " : "    ") + label)) DeckOpsSnapshotExport.Select(ob);
                    }
                GUILayout.EndScrollView();

                if (!string.IsNullOrEmpty(DeckOpsSnapshotExport.LastMessage))
                    GUILayout.Label(DeckOpsSnapshotExport.LastMessage);
                GUILayout.EndVertical();
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: 快照面板绘制异常: " + e);
            }
            GUI.DragWindow(new Rect(0f, 0f, _snapWin.width, 20f));
        }

        private static FlightDeck _deckCache; private static float _deckCacheAt;
        private static FlightDeck Deck()
        {
            if (_deckCache != null && Time.realtimeSinceStartup - _deckCacheAt < 1f) return _deckCache;
            try
            {
                var units = DeckOpsSnapshotExport.Ships;
                for (int i = 0; i < units.Count; i++)
                {
                    var ob = units[i];
                    if (ob == null || ob._obp == null) continue;
                    var d = ob._obp._flightDeck;
                    if (d != null && DeckOpsRegistry.IsEnabled(d)) return CacheDeck(d);
                }
                // **只认启用了 mod 的船**（[General] FlightDeckOps=1 + 总开关）——不做任何兜底
            }
            catch { }
            return null;
        }

        private static FlightDeck CacheDeck(FlightDeck d){ _deckCache = d; _deckCacheAt = Time.realtimeSinceStartup; return d; }

        private static void DrawWindow(int id)
        {
            var deck = Deck();
            if (deck == null)
            {
                var cfg = FlightDeckOpsConfig.Loaded;
                GUILayout.Label((cfg != null && !cfg.Enabled)
                    ? "本面板只在**启用 mod 的舰船**上生效：现在 mod 总开关是关的（旧面板里打开）"
                    : "本面板只在**启用 mod 的舰船**上生效：当前没有舰船在 [General] 里写 FlightDeckOps=1");
                GUILayout.Label("（加载含该舰的场景，或改舰船 ini 后重新装载）");
                GUI.DragWindow(new Rect(0f, 0f, 10000f, 22f));
                return;
            }

            GUILayout.BeginVertical();

            /* ── 出库条：类型 / 中队 / 升降机 ── */
            GUILayout.Label("舰船：" + (deck._baseObject != null ? deck._baseObject.getUIDAndName() : "?") + "（已启用 mod）");
            GUILayout.BeginHorizontal();
            GUILayout.Label("类型", GUILayout.Width(30f));
            if (GUILayout.Button("◀", GUILayout.Width(24f))) CycleType(deck, -1);
            GUILayout.Box(VehicleText(deck), GUILayout.Width(170f));
            if (GUILayout.Button("▶", GUILayout.Width(24f))) CycleType(deck, +1);

            GUILayout.Space(8f);
            GUILayout.Label("中队", GUILayout.Width(30f));
            if (GUILayout.Button("◀", GUILayout.Width(24f))) CycleSquadron(deck, -1);
            GUILayout.Box(SquadronText(deck), GUILayout.Width(150f));
            if (GUILayout.Button("▶", GUILayout.Width(24f))) CycleSquadron(deck, +1);

            GUILayout.Space(8f);
            GUILayout.Label("升降机", GUILayout.Width(44f));
            if (GUILayout.Button("◀", GUILayout.Width(24f))) CycleElevator(deck, -1);
            GUILayout.Box(ElevatorText(deck), GUILayout.Width(120f));
            if (GUILayout.Button("▶", GUILayout.Width(24f))) CycleElevator(deck, +1);

            GUILayout.Space(8f);
            if (GUILayout.Button("出库", GUILayout.Width(60f))) OrderLaunch(deck, false);   // 旧调试面板：按空机出库
            GUILayout.Label("数量", GUILayout.Width(30f));
            string n = GUILayout.TextField(Ui(deck).Assign.ToString(CultureInfo.InvariantCulture), GUILayout.Width(30f));
            int parsed;
            if (int.TryParse(n, out parsed)) Ui(deck).Assign = Mathf.Clamp(parsed, 1, 8);

            GUILayout.FlexibleSpace();
            if (GUILayout.Button(_zoom > 1.01f ? "缩放 100%" : "缩放 " + (_zoom * 100f).ToString("0") + "%", GUILayout.Width(110f)))
            { _zoom = _zoom > 1.01f ? 1f : 1.6f; }
            if (GUILayout.Button("横置翻转", GUILayout.Width(80f))) _flipX = !_flipX;
            if (GUILayout.Button("重渲染底图", GUILayout.Width(90f))) { _deckShip = null; _deckNote = ""; }
            if (GUILayout.Button("旧面板", GUILayout.Width(60f))) { _showOldPanel = !_showOldPanel; }
            if (GUILayout.Button("关闭", GUILayout.Width(50f))) _visible = false;
            GUILayout.EndHorizontal();

            if (!string.IsNullOrEmpty(_status)) GUILayout.Label(_status);
            if (!string.IsNullOrEmpty(_deckNote)) GUILayout.Label(_deckNote);

            GUILayout.EndVertical();

            /* ── 甲板视图 ── */
            if (_lockedElevators.Count > 0 && Time.realtimeSinceStartup > _lockUntil) UnlockElevators();
            var view = new Rect(8f, 60f, _win.width - 16f, _win.height - 70f);
            _viewRect = view;
            GUI.Box(view, "");
            DrawDeck(deck, view);
            DrawContextMenu(deck);

            GUI.DragWindow(new Rect(0f, 0f, 10000f, 22f));
        }

        /// <summary>旧面板（分区/飞机列表那套）还留着，按钮随时切回来。</summary>
        internal static bool _showOldPanel;

        public static void DrawOld(){ if (_showOldPanel) FlightDeckOpsUi.Draw(ref _showOldPanel); }

        /* ────────────────────────── 底图 ────────────────────────── */

        private sealed class DeckMeta { public int size; public float centerX, centerZ, worldHalf; }

        /// <summary>
        /// 底图＝**现场渲染这艘船**（`DeckOpsTopView.Render`），不再读磁盘上那份
        /// `snapshot/deck_snapshot*.png` —— 那份是"某一次导出的图"，摊多艘时文件还只是随机取一个，
        /// 于是面板底图经常是别的船的（用户 2026-10-09 报"货不对板"）。
        /// 每艘船只渲一次（切船会重渲）；渲染很重，点"重渲染底图"才会再来一次。
        /// </summary>
        private static void EnsureDeckTexture(FlightDeck deck)
        {
            var ship = deck != null ? deck._baseObject : null;
            if (ship == null) return;
            if (_deckTex != null && _deckShip == ship) return;      // 这艘船的底图已经渲好了
            if (_deckBusy) return;
            _deckBusy = true;
            try
            {
                var shot = DeckOpsTopView.Render(ship);
                if (shot == null || shot.Texture == null){ _deckNote = "底图渲染失败：未获取到贴图"; return; }
                if (_deckTex != null) UnityEngine.Object.Destroy(_deckTex);
                _deck = new DeckMeta
                {
                    size = shot.Texture.width,
                    centerX = shot.Center.x, centerZ = shot.Center.y, worldHalf = shot.Half
                };
                _deckTex = RotateCW(shot.Texture);                   // 长轴转成横向
                _deckShip = ship;
                _deckNote = "底图：现场渲染 " + DeckOpsTopView.Label(ship)
                          + (string.IsNullOrEmpty(shot.Note) ? "" : "（" + shot.Note + "）");
                UnityEngine.Object.Destroy(shot.Texture);
            }
            catch (Exception e)
            {
                _deckNote = "底图渲染失败: " + e.Message;
            }
            finally { _deckBusy = false; }
        }

        /// <summary>顺时针旋转 90°（把竖着的航母底图变成横着）——实现在 DeckOpsTexUtil，两个面板共用。</summary>
        private static Texture2D RotateCW(Texture2D src)
        {
            return DeckOpsTexUtil.RotateCW(src);
        }

        /* ────────────────────────── 甲板绘制 ────────────────────────── */

        /// <summary>甲板本地坐标 → 视图内像素。</summary>
        private static bool WorldToView(FlightDeck deck, Vector3 local, out Vector2 p)
        {
            p = Vector2.zero;
            if (_deckTex == null) return false;
            // 横置后：图的横轴 = 舰体 z，纵轴 = 舰体 x
            float spanZ, z0, spanX, x0;
            if (_deck != null)
            {
                z0 = _deck.centerZ - _deck.worldHalf; spanZ = 2f * _deck.worldHalf;
                x0 = _deck.centerX - _deck.worldHalf; spanX = 2f * _deck.worldHalf;
            }
            else
            {
                var b = DeckBounds(deck);
                z0 = b.x; spanZ = Mathf.Max(b.z - b.x, 0.001f);
                x0 = b.y; spanX = Mathf.Max(b.w - b.y, 0.001f);
                float pad = Mathf.Max(spanZ, spanX) * 0.08f;
                z0 -= pad; spanZ += pad * 2f; x0 -= pad; spanX += pad * 2f;
            }
            float u = (local.z - z0) / Mathf.Max(spanZ, 1e-6f);      // 0..1 横
            float v = (local.x - x0) / Mathf.Max(spanX, 1e-6f);      // 0..1 纵
            if (_flipX) u = 1f - u;
            // 底图在世界上是**正方形**（正交相机 aspect=1）→ 等比映射到视图中央的正方形，
            // 否则视图宽高比一变图就上下压扁（用户 2026-10-09 报"比例不对，上下被压缩"）。
            float side = Mathf.Min(_viewRect.width, _viewRect.height);
            float ox = (_viewRect.width - side) * 0.5f, oy = (_viewRect.height - side) * 0.5f;
            p = new Vector2(_viewRect.x + ox + u * side, _viewRect.y + oy + v * side);
            // 缩放/平移（以视图中心为锚）
            p = (p - _viewRect.center) * _zoom + _viewRect.center + _pan;
            return true;
        }

        /// <summary>底图（正方形区域）在视图里的位置：等比缩放 + 缩放/平移（和 WorldToView 同一套）。</summary>
        private static Rect DeckRect(Rect v)
        {
            float side = Mathf.Min(v.width, v.height);
            var r = new Rect(v.x + (v.width - side) * 0.5f, v.y + (v.height - side) * 0.5f, side, side);
            return new Rect(v.center.x + (r.x - v.center.x) * _zoom + _pan.x,
                            v.center.y + (r.y - v.center.y) * _zoom + _pan.y,
                            side * _zoom, side * _zoom);
        }

        /// <summary>没有 json 时用点位包围盒兜底。</summary>
        private static Vector4 DeckBounds(FlightDeck deck)
        {
            float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
            try
            {
                foreach (var p in deck._launchPoints) { minX = Mathf.Min(minX, p._position.x); maxX = Mathf.Max(maxX, p._position.x); minZ = Mathf.Min(minZ, p._position.z); maxZ = Mathf.Max(maxZ, p._position.z); }
                foreach (var p in deck._recoveryPoints) { minX = Mathf.Min(minX, p._position.x); maxX = Mathf.Max(maxX, p._position.x); minZ = Mathf.Min(minZ, p._position.z); maxZ = Mathf.Max(maxZ, p._position.z); }
                foreach (var p in deck._elevators) { minX = Mathf.Min(minX, p._position.x); maxX = Mathf.Max(maxX, p._position.x); minZ = Mathf.Min(minZ, p._position.z); maxZ = Mathf.Max(maxZ, p._position.z); }
            }
            catch { }
            if (minX > maxX) return new Vector4(-1f, -1f, 1f, 1f);
            return new Vector4(minZ, minX, maxZ, maxX);      // x=zmin y=xmin z=zmax w=xmax
        }

        private static void DrawDeck(FlightDeck deck, Rect view)
        {
            EnsureDeckTexture(deck);
            var ship = deck._baseObject;
            var shipT = ship != null ? ship.transform : null;

            if (_deckTex != null)
            {
                GUI.color = new Color(1f, 1f, 1f, 0.85f);
                GUI.DrawTexture(DeckRect(view), _deckTex, ScaleMode.StretchToFill, true);
                GUI.color = Color.white;
            }

            // 主要点位（不画路点/路径）
            DrawPoints(deck, "升降机", deck._elevators, new Color(1f, 0.82f, 0.29f), view, shipT);
            DrawPoints(deck, "起飞", deck._launchPoints, new Color(0.35f, 0.64f, 1f), view, shipT);
            DrawPoints(deck, "降落", deck._recoveryPoints, new Color(0.88f, 0.4f, 0.88f), view, shipT);
            DrawZoneSpots(deck, view, shipT);

            // 甲板上的飞机
            DrawAircraft(deck, view, shipT);
        }

        private static void DrawPoints<T>(FlightDeck deck, string tag, IEnumerable<T> pts, Color col, Rect view, Transform shipT) where T : FlightDeckPoint
        {
            if (pts == null) return;
            foreach (var p in pts)
            {
                if (p == null) continue;
                Vector2 q;
                if (!WorldToView(deck, p._position, out q)) continue;
                var r = new Rect(view.x + q.x - 5f, view.y + q.y - 5f, 10f, 10f);
                if (!view.Contains(r.center)) continue;
                // 面板关掉的点位（起飞位/降落位/升降机）画成灰色并标「关」。
                bool on = DeckOpsPointToggle.IsEnabled(deck, p._sectionName);
                var old = GUI.color;
                GUI.color = on ? col : new Color(0.45f, 0.45f, 0.45f);
                GUI.DrawTexture(r, SoftMarker());
                GUI.color = old;
                GUI.Label(new Rect(r.x + 8f, r.y - 6f, 120f, 18f),
                    tag + p._sectionName.Replace(tag, "")
                    + (on ? "" : DeckOpsUiText.T("OffMark", "（关）", " (off)")));
            }
        }

        private static void DrawZoneSpots(FlightDeck deck, Rect view, Transform shipT)
        {
            var prof = deck != null ? DeckOpsRegistry.GetOrCreate(deck) : null;
            if (prof == null) return;
            foreach (var kv in prof.Features)
            {
                var pt = deck._taxiPoints != null ? deck._taxiPoints.FirstOrDefault(x => x._sectionName == kv.Key) : null;
                if (pt == null) continue;
                Vector2 q;
                if (!WorldToView(deck, pt._position, out q)) continue;
                var f = kv.Value;
                Color col = ((f & DeckOpsFeature.Rearming) != 0) ? new Color(0.27f, 0.78f, 0.91f)
                          : ((f & DeckOpsFeature.Fueling) != 0) ? new Color(1f, 0.7f, 0.28f)
                          : new Color(0.39f, 0.73f, 0.44f);
                var r = new Rect(view.x + q.x - 4f, view.y + q.y - 4f, 8f, 8f);
                var old = GUI.color; GUI.color = col;
                GUI.DrawTexture(r, SoftMarker());
                GUI.color = old;
                GUI.Label(new Rect(r.x + 7f, r.y - 6f, 120f, 18f), "位" + kv.Key.Replace("TaxiPoint", "") + " " + DeckOpsProfile.FeatureText(f));
            }
        }

        private static void DrawAircraft(FlightDeck deck, Rect view, Transform shipT)
        {
            var list = FlightDeckOpsRuntime.Snapshot();
            for (int i = 0; i < list.Count; i++)
            {
                var e = list[i];
                if (e == null || e.Vehicle == null || e.Deck != deck) continue;
                // 只画还在甲板上的（飞走的投影过来是杂散标记）
                if (e.Phase == DeckOpsPhase.Airborne || e.Phase == DeckOpsPhase.Approaching) continue;
                Vector3 local;
                try { local = shipT.InverseTransformPoint(e.Vehicle.transform.position); } catch { continue; }
                Vector2 q;
                if (!WorldToView(deck, local, out q)) continue;
                var center = new Vector2(view.x + q.x, view.y + q.y);
                var r = new Rect(center.x - 9f, center.y - 9f, 18f, 18f);
                var old = GUI.color;
                GUI.color = (e.Vehicle is Helicopter) ? new Color(0.5f, 0.88f, 0.5f) : new Color(1f, 0.45f, 0.35f);
                GUI.DrawTexture(r, SoftMarker());
                GUI.color = old;
                GUI.Label(new Rect(r.x + 10f, r.y - 6f, 160f, 18f), e.DisplayName + " [" + PhaseText(e) + "]");

                if (Event.current.type == EventType.MouseDown && Event.current.button == 1 && r.Contains(Event.current.mousePosition))
                {
                    _menuTarget = e.Vehicle;
                    _menuAt = Event.current.mousePosition;
                    _pickTarget = false;
                    Event.current.Use();
                }
            }
        }

        private static string PhaseText(DeckOpsAircraft e)
        {
            try { return e.CurrentSection == "" ? e.Phase.ToString() : e.Phase + "@" + e.CurrentSection; }
            catch { return "?"; }
        }

        /* ────────────────────────── 右键菜单 ────────────────────────── */

        private static void DrawContextMenu(FlightDeck deck)
        {
            if (_menuTarget == null)
            {
                if (_pickTarget && Event.current.type == EventType.MouseDown && Event.current.button == 0)
                {
                    // 点目标点：最近的已标注点位
                    var hit = NearestSpot(deck, Event.current.mousePosition);
                    if (hit != null)
                    {
                        DeckOpsAircraft e;
                        if (FlightDeckOpsRuntime.TryGet(_menuTarget, out e) && e != null)
                        {
                            string kind = hit.Item1;
                            string sec = hit.Item2;
                            bool ok = false;
                            if (kind == "Launch") ok = DeckOpsZones.AssignLaunchTo(e, sec);
                            else if (kind == "Elevator") ok = DeckOpsLanding.SendToElevator(e, sec);
                            else ok = DeckOpsZones.AssignSpotTo(e, sec);
                            _status = ok ? "已下达 → " + sec : "指令被拒绝（" + sec + "）";
                        }
                        _pickTarget = false;
                        Event.current.Use();
                    }
                }
                return;
            }

            var rect = new Rect(_menuAt.x, _menuAt.y, 190f, 0f);
            var items = new List<KeyValuePair<string, Action>>();
            var target = _menuTarget;
            DeckOpsAircraft ent;
            FlightDeckOpsRuntime.TryGet(target, out ent);

            items.Add(new KeyValuePair<string, Action>("转移至…（点目标位置）", () => { _pickTarget = true; _status = "点一个点位作为目的地"; _menuTarget = target; }));
            if (ent != null)
            {
                items.Add(new KeyValuePair<string, Action>("前往起飞位", () => { _status = DeckOpsZones.AssignLaunch(ent) ? "已下达起飞位" : "起飞位指令被拒绝"; }));
                items.Add(new KeyValuePair<string, Action>("加油", () => { _status = DeckOpsZones.AssignFueling(ent) ? "已下达加油" : "加油指令被拒绝"; }));
                if (ent.VehicleType != null && ent.VehicleType.Loadouts != null && ent.VehicleType.Loadouts.Count > 0)
                {
                    items.Add(new KeyValuePair<string, Action>("整备 → 空机", () => { DeckOpsZones.AssignRearming(ent, "Empty"); _status = "已下达整备（空机）"; }));
                    items.Add(new KeyValuePair<string, Action>("整备 → 默认挂载", () => { DeckOpsZones.AssignRearming(ent, ""); _status = "已下达整备（默认）"; }));
                }
                items.Add(new KeyValuePair<string, Action>("回收至机库", () => { _status = DeckOpsLanding.RecallToHangar(ent) ? "已下达回收" : "回收被拒绝（不在升降机上）"; }));
            }
            items.Add(new KeyValuePair<string, Action>("取消", () => { }));

            rect.height = items.Count * 22f + 6f;
            GUI.Box(rect, "");
            for (int i = 0; i < items.Count; i++)
            {
                if (GUI.Button(new Rect(rect.x + 3f, rect.y + 3f + i * 22f, rect.width - 6f, 20f), items[i].Key))
                {
                    var act = items[i].Value;
                    bool keepPick = items[i].Key.StartsWith("转移到");
                    _menuTarget = null;
                    if (!keepPick) _pickTarget = false;
                    act();
                }
            }
            if (Event.current.type == EventType.MouseDown && !rect.Contains(Event.current.mousePosition)) _menuTarget = null;
        }

        /// <summary>离点击位置最近的"已标注点位"：返回 (种类, 段名)。</summary>
        private static Tuple<string, string> NearestSpot(FlightDeck deck, Vector2 mouse)
        {
            string bestKind = null, bestSec = null;
            float bestD = 18f * 18f;
            var shipT = deck._baseObject != null ? deck._baseObject.transform : null;
            Action<string, FlightDeckPoint> tryHit = (kind, p) =>
            {
                if (p == null) return;
                Vector2 q;
                if (!WorldToView(deck, p._position, out q)) return;
                float dx = (_viewRect.x + q.x) - mouse.x, dy = (_viewRect.y + q.y) - mouse.y;
                float d = dx * dx + dy * dy;
                if (d < bestD){ bestD = d; bestKind = kind; bestSec = p._sectionName; }
            };
            try
            {
                foreach (var p in deck._elevators) tryHit("Elevator", p);
                foreach (var p in deck._launchPoints) tryHit("Launch", p);
                foreach (var p in deck._recoveryPoints) tryHit("Recovery", p);
                var prof = DeckOpsRegistry.GetOrCreate(deck);
                if (prof != null && deck._taxiPoints != null)
                    foreach (var tp in deck._taxiPoints) if (prof.Features.ContainsKey(tp._sectionName)) tryHit("Spot", tp);
            }
            catch { }
            return bestKind == null ? null : new Tuple<string, string>(bestKind, bestSec);
        }

        /* ────────────────────────── 出库（手动选梯）────────────────────────── */

        /* ── 给"下拉菜单版"面板用的读写口（植入原版面板那个界面）—— **一舰一份**（见 `UiSel`/`Ui(deck)`）── */

        /// <summary>改机型：顺带把中队/呼号回到第一个（原来由属性 setter 做的）。</summary>
        internal static void SetType(FlightDeck d, int v)
        {
            var u = Ui(d); if (u == null) return;
            u.TypeIdx = Mathf.Max(0, v); u.SquadIdx = 0; u.CallsignIdx = 0;
        }

        /// <summary>改中队：呼号回到第一个。</summary>
        internal static void SetSquadron(FlightDeck d, int v)
        {
            var u = Ui(d); if (u == null) return;
            u.SquadIdx = Mathf.Max(0, v); u.CallsignIdx = 0;
        }

        /// <summary>
        /// 机型下拉项（"歼-15 ×4" 这样）。**只列还有飞机的**（`Numbers &gt; 0`）——
        /// 用户 2026-10-10："中队选择栏里，需要只显示这个航母有的中队"（机型同理，空的全列出来没意义）。
        /// <paramref name="keys"/> 给出每项对应的**原列表下标**（下拉位置 ≠ 模型下标）。
        /// </summary>
        internal static List<string> VehicleItems(FlightDeck deck, out List<int> keys)
        {
            var outList = new List<string>();
            keys = new List<int>();
            var list = deck != null ? deck._vehiclesOnBoard : null;
            if (list == null) return outList;
            for (int i = 0; i < list.Count; i++)
            {
                var vt = list[i];
                if (vt == null) continue;
                // 这艘船没有的机型不列；**但有整备单的也要列**（整备已把 Numbers 扣到 0 了）
                if (vt.Numbers <= 0 && !DeckOpsPrepared.AnyPrepared(deck, i, -1)) continue;
                outList.Add(vt.DisplayName + "  ×" + vt.Numbers);
                keys.Add(i);
            }
            return outList;
        }

        /// <summary>中队下拉项（跟随当前机型，同样只列还有飞机的）。<paramref name="keys"/> 同上是原下标。</summary>
        internal static List<string> SquadronItems(FlightDeck deck, out List<int> keys)
        {
            var outList = new List<string>();
            keys = new List<int>();
            var vt = CurrentType(deck);
            if (vt == null || vt.Squadrons == null) return outList;
            for (int i = 0; i < vt.Squadrons.Count; i++)
            {
                var sq = vt.Squadrons[i];
                // 这个中队没飞机了就不列；**但有整备单的要列**（整备已把 Numbers 扣到 0 了）
                if (sq == null || (sq.Numbers <= 0 && !DeckOpsPrepared.AnyPrepared(deck, Ui(deck).TypeIdx, i))) continue;
                outList.Add(SquadronLabel(sq));
                keys.Add(i);
            }
            return outList;
        }

        /// <summary>升降机下拉项（**第 1 项固定是「自动选择」**，后面才是各台梯，带"几架/几个位"摘要）。</summary>
        internal static List<string> ElevatorItems(FlightDeck deck)
        {
            var outList = new List<string> { AutoElevatorLabel() };
            var list = deck != null ? deck._elevators : null;
            if (list == null) return outList;
            for (int i = 0; i < list.Count; i++)
            {
                var el = list[i];
                outList.Add((el != null ? (el._sectionName ?? "Elevator") : "?") + "  "
                    + (el != null ? DeckOpsElevatorMulti.Describe(deck, el) : ""));
            }
            return outList;
        }

        /// <summary>「自动选择」这一项的文案。</summary>
        internal static string AutoElevatorLabel()
        {
            return DeckOpsUiText.T("ElevatorAuto", "自动选择", "Auto");
        }

        /// <summary>当前机型可选挂载（下拉项 + 内部名 keys）——「机库进程表」的挂载下拉用。</summary>
        internal static List<string> LoadoutItems(FlightDeck deck, out List<string> keys)
        {
            var outList = new List<string>();
            keys = new List<string>();
            var vt = CurrentType(deck);
            if (vt == null || vt._loadouts == null) return outList;
            for (int i = 0; i < vt._loadouts.Count; i++)
            {
                var lo = vt._loadouts[i];
                if (lo == null || string.IsNullOrEmpty(lo.Name)) continue;
                outList.Add(DeckOpsUiText.Loadout(lo.Name));
                keys.Add(lo.Name);
            }
            return outList;
        }

        /// <summary>
        /// 当前机型可选挂载（**带 `(还能装几套)` 与悬浮详情**）——「机库进程表」的挂载下拉用。
        /// 与 <see cref="LoadoutItems"/> 同一批、同一顺序（keys 相同），只是换成了
        /// <see cref="DeckOpsLoadoutChoice"/>（照原版显示剩余可装套数 + 悬浮弹药表）。
        /// </summary>
        internal static List<DeckOpsLoadoutChoice> LoadoutChoices(FlightDeck deck, out List<string> keys)
        {
            var outList = new List<DeckOpsLoadoutChoice>();
            keys = new List<string>();
            var vt = CurrentType(deck);
            if (vt == null || vt._loadouts == null) return outList;
            for (int i = 0; i < vt._loadouts.Count; i++)
            {
                var lo = vt._loadouts[i];
                if (lo == null || string.IsNullOrEmpty(lo.Name)) continue;
                outList.Add(DeckOpsLoadoutChoice.Make(lo.Name, lo));
                keys.Add(lo.Name);
            }
            return outList;
        }

        /// <summary>当前中队呼号（下拉项）——「机库进程表」的呼号下拉用。</summary>
        internal static List<string> CallsignItems(FlightDeck deck)
        {
            var outList = new List<string>();
            var vt = CurrentType(deck);
            if (vt == null || vt.Squadrons == null || vt.Squadrons.Count == 0) return outList;
            var sq = vt.Squadrons[Mathf.Clamp(Ui(deck).SquadIdx, 0, vt.Squadrons.Count - 1)];
            if (sq == null || sq.Callsigns == null) return outList;
            for (int i = 0; i < sq.Callsigns.Count; i++)
                if (!string.IsNullOrEmpty(sq.Callsigns[i])) outList.Add(sq.Callsigns[i]);
            return outList;
        }

        internal static void CycleType(FlightDeck deck, int dir)
        {
            var list = deck._vehiclesOnBoard;
            if (list == null || list.Count == 0) return;
            for (int k = 0; k < list.Count; k++)
            {
                Ui(deck).TypeIdx = (Ui(deck).TypeIdx + dir + list.Count) % list.Count;
                if (list[Ui(deck).TypeIdx].Numbers > 0) break;
            }
            Ui(deck).SquadIdx = 0; Ui(deck).CallsignIdx = 0;
        }

        internal static void CycleSquadron(FlightDeck deck, int dir)
        {
            var vt = CurrentType(deck);
            if (vt == null || vt.Squadrons == null || vt.Squadrons.Count == 0) return;
            for (int k = 0; k < vt.Squadrons.Count; k++)
            {
                Ui(deck).SquadIdx = (Ui(deck).SquadIdx + dir + vt.Squadrons.Count) % vt.Squadrons.Count;
                if (vt.Squadrons[Ui(deck).SquadIdx].Numbers > 0) break;
            }
            Ui(deck).CallsignIdx = 0;
        }

        internal static void CycleElevator(FlightDeck deck, int dir)
        {
            var list = deck._elevators;
            if (list == null || list.Count == 0) return;
            // 取值域 = -1(自动) .. list.Count-1
            int n = list.Count + 1;
            Ui(deck).ElevIdx = ((Ui(deck).ElevIdx + 1 + dir + n) % n) - 1;
        }

        private static VehicleTypeOnBoard CurrentType(FlightDeck deck)
        {
            var list = deck._vehiclesOnBoard;
            if (list == null || list.Count == 0) return null;
            Ui(deck).TypeIdx = Mathf.Clamp(Ui(deck).TypeIdx, 0, list.Count - 1);
            return list[Ui(deck).TypeIdx];
        }

        internal static string VehicleText(FlightDeck deck)
        {
            var vt = CurrentType(deck);
            return vt == null ? DeckOpsUiText.T("None", "无", "(none)") : vt.DisplayName + " ×" + vt.Numbers;
        }

        /// <summary>
        /// 中队显示名（**照原版飞行甲板页面**，用户 2026-10-11："看一下原版的飞行甲板页面，中队是显示的什么"）：
        /// 原版下拉绑的是 `Squadron.DisplayName`（＝ `language_&lt;语言&gt;/aircraft_names.ini` 里以
        /// `_name`（`Default`/`Squadron1`…）为键那行取逗号前第一段，如"歼-15T"），数量以 `(N)` 缀在后面。
        /// 以前这里取的是 `_name`（内部键）→ 界面上显示成 `Squadron1 ×6`。
        /// `DisplayName` 拿不到才退回内部键（免得那行空着）。
        /// </summary>
        internal static string SquadronLabel(Squadron sq)
        {
            if (sq == null) return "?";
            string nm = sq.DisplayName;
            if (string.IsNullOrEmpty(nm)) nm = sq._name;
            if (string.IsNullOrEmpty(nm)) nm = "?";
            return nm + " (" + sq.Numbers + ")";
        }

        internal static string SquadronText(FlightDeck deck)
        {
            var vt = CurrentType(deck);
            if (vt == null || vt.Squadrons == null || vt.Squadrons.Count == 0)
                return DeckOpsUiText.T("None", "无", "(none)");
            Ui(deck).SquadIdx = Mathf.Clamp(Ui(deck).SquadIdx, 0, vt.Squadrons.Count - 1);
            return SquadronLabel(vt.Squadrons[Ui(deck).SquadIdx]);
        }

        internal static string ElevatorText(FlightDeck deck)
        {
            var list = deck._elevators;
            if (list == null || list.Count == 0) return DeckOpsUiText.T("None", "无", "(none)");
            if (Ui(deck).ElevIdx < 0 || Ui(deck).ElevIdx >= list.Count) return AutoElevatorLabel();
            var el = list[Ui(deck).ElevIdx];
            return (el._sectionName ?? "Elevator") + " " + DeckOpsElevatorMulti.Describe(deck, el);
        }

        /// <summary>
        /// 出库：照抄原版 `FlightDeckTestUI` 的配方（**不给挂载选择**，挂载位随便给——mod 出库强制空机）。
        /// 手动选梯：下单前把**其它梯**临时标成占用，原版扫描就只会挑到我们要的那台；发完放开。
        /// </summary>
        private static readonly List<KeyValuePair<Elevator, bool>> _lockedElevators = new List<KeyValuePair<Elevator, bool>>();
        private static float _lockUntil;

        /// <summary>临时把"没选中的升降机"标成占用（翻转 _isLowered），让原版只能挑到选定那台。</summary>
        private static void LockOtherElevators(FlightDeck deck, Elevator chosen)
        {
            UnlockElevators();
            if (deck._elevators == null) return;
            foreach (var el in deck._elevators)
            {
                if (el == null || el == chosen) continue;
                _lockedElevators.Add(new KeyValuePair<Elevator, bool>(el, el._isLowered));
                el._isLowered = !el._startsLowered;      // 与常态不符 → IsBusy = true
            }
            _lockUntil = Time.realtimeSinceStartup + 12f;
        }

        private static void UnlockElevators()
        {
            for (int i = 0; i < _lockedElevators.Count; i++)
                if (_lockedElevators[i].Key != null) _lockedElevators[i].Key._isLowered = _lockedElevators[i].Value;
            _lockedElevators.Clear();
        }

        /// <summary>
        /// 面板"出库"按钮共用：下单 + 把结果/原因整理成一句话（供状态栏显示）。
        /// <paramref name="armed"/> = **带挂载出库**（原版行为，机库进程表那颗按钮用）；
        /// false = **强制空机**（mod 的 30s CD 出库，甲板图顶栏那颗按钮用）。
        /// </summary>
        internal static string RunLaunchOrder(FlightDeck deck, bool armed)
        {
            FlightDeckOpsDebug.LastWarn = "";
            FlightDeckOpsDebug.LastInfo = "";
            try { OrderLaunch(deck, armed); }
            catch (Exception ex) { return DeckOpsUiText.T("LaunchErr", "出库失败：", "Launch error: ") + ex.Message; }
            string why = (FlightDeckOpsDebug.LastMessage ?? "").Replace("FlightDeckOps: ", "").Trim();
            string ok = FlightDeckOpsDebug.LastInfo ?? "";
            string mark = DeckOpsUiText.T("MsgPanelOrder", "面板下单", "panel order");
            int at = ok.IndexOf(mark, StringComparison.Ordinal);
            if (at >= 0) return DeckOpsUiText.T("Launched", "已下达出库指令：", "Launched: ") + ok.Substring(at + mark.Length).Trim();
            return DeckOpsUiText.T("LaunchDenied", "出库被拒绝", "Launch denied")
                 + (string.IsNullOrEmpty(why) ? DeckOpsUiText.T("SeeLog", "：原因详见日志", " (see log)") : DeckOpsUiText.Sep() + why);
        }

        /// <summary>
        /// 该挂载的**整备基准秒数**（＝原版 `ReadyUpTime`，加载时 ×60 存进 `Loadout._readyUpDuration`）。
        /// 万一这条挂载没读到（`&lt;= 0`），退而取该机型**其它挂载里最大的那个**；
        /// 全都没有就用原版默认（`ReadyUpTime` 默认 30 分钟）。
        /// </summary>
        private static float BaseReadyUpSeconds(VehicleTypeOnBoard vt, Loadout target)
        {
            try
            {
                if (target != null && target._readyUpDuration > 0f) return target._readyUpDuration;
                float best = 0f;
                if (vt != null && vt._loadouts != null)
                    for (int i = 0; i < vt._loadouts.Count; i++)
                    {
                        var l = vt._loadouts[i];
                        if (l != null && l._readyUpDuration > best) best = l._readyUpDuration;
                    }
                if (best > 0f) return best;
            }
            catch { /* 忽略 */ }
            return 1800f;      // 原版 ReadyUpTime 默认 30 分钟
        }

        /// <summary>
        /// 某个机型/中队**一次还能下多少架**的上限（用户 2026-10-12："两个地方选择飞机数量都应该加上这种
        /// 飞机的数量、中队飞机剩余数量的最小判定"）：
        /// `min(机型剩余 Numbers, 中队剩余 Numbers)`，**再加上已经整备好、还占着名额的那几架**
        /// （整备时已经扣过 `Numbers`，不加回来就没法把它们发出去）。至少 1。
        /// </summary>
        internal static int AvailableCount(FlightDeck deck, int typeIdx, int squadIdx)
        {
            try
            {
                var list = deck != null ? deck._vehiclesOnBoard : null;
                if (list == null || list.Count == 0) return 1;
                typeIdx = Mathf.Clamp(typeIdx, 0, list.Count - 1);
                var vt = list[typeIdx];
                if (vt == null) return 1;
                int vtN = Mathf.Max(0, vt.Numbers);
                int sqN = vtN;
                if (vt.Squadrons != null && vt.Squadrons.Count > 0)
                {
                    int si = Mathf.Clamp(squadIdx, 0, vt.Squadrons.Count - 1);
                    var sq = vt.Squadrons[si];
                    if (sq != null) sqN = Mathf.Max(0, sq.Numbers);
                }
                int prepared = DeckOpsPrepared.CountPrepared(deck, typeIdx, squadIdx);
                return Mathf.Max(1, Mathf.Min(vtN, sqN) + prepared);
            }
            catch { return 1; }
        }

        /// <summary>秒 → "X 分 Y 秒" / "X 秒"（与甲板整备面板同一套文案键）。</summary>
        private static string MmssText(float sec)
        {
            int t = Mathf.Max(0, Mathf.RoundToInt(sec));
            if (t < 60) return DeckOpsUiText.Fill("MmssSec", "${N} 秒", "${N} s", "N", t.ToString());
            return DeckOpsUiText.Fill("MmssMin", "${M} 分 ${S} 秒", "${M} min ${S} s",
                                      "M", (t / 60).ToString(), "S", (t % 60).ToString());
        }

        /// <summary>机型某挂载的内部名 → Loadout 对象（找不到/空名 → 该机型第一个挂载；没有则 null）。</summary>
        private static Loadout PickLoadout(VehicleTypeOnBoard vt, string name)
        {
            try
            {
                if (vt == null || vt.Loadouts == null || vt.Loadouts.Count == 0) return null;
                if (!string.IsNullOrEmpty(name))
                    for (int i = 0; i < vt.Loadouts.Count; i++)
                        if (vt.Loadouts[i] != null && string.Equals(vt.Loadouts[i].Name, name, StringComparison.OrdinalIgnoreCase))
                            return vt.Loadouts[i];
                return vt.Loadouts[0];
            }
            catch { return null; }
        }

        /// <summary>中队第 idx 个呼号（越界夹取；没有呼号给空串）。</summary>
        private static string PickCallsign(Squadron sq, int idx)
        {
            try
            {
                if (sq == null || sq.Callsigns == null || sq.Callsigns.Count == 0) return "";
                return sq.Callsigns[Mathf.Clamp(idx, 0, sq.Callsigns.Count - 1)];
            }
            catch { return ""; }
        }

        /// <summary>
        /// **「整备」（原版 Ready）**（用户 2026-10-12："整备=原版 Ready（准备好待命，不升甲板）"）。
        ///
        /// 照原版 `FlightDeckViewModel.Ready()` 的配方发一条
        /// `createLaunchTask(..., allowLaunch:false, readyUpTime:…)`：原版那条 pending 任务会走
        /// `ReadyUp → HandleAwaitSpawnTask` 然后就**停在那儿等**（`launchAllowed==false`）——
        /// 也就是"飞机在机库里准备好了、但不出库"。
        ///
        /// ⚠ **不能**设 <see cref="DeckOpsLaunchScheduler.ModOrder"/>：那条单要落进
        /// `DeckOpsLaunch_CooldownPatch` 里"`allowLaunch=false` 放行"的分支（否则会被 mod 截断）。
        /// 时长＝目标挂载的 `_readyUpDuration × 机库整备系数（默认 1.2）`（逐舰/全局可调）。
        /// 返回值是给面板状态栏显示的一句话（失败时是原因）。
        /// </summary>
        internal static string OrderReady(FlightDeck deck)
        {
            try
            {
                if (deck == null) return DeckOpsUiText.T("MsgNoDeck", "整备被拒绝：未找到甲板", "rearm denied: no deck");
                var vt = CurrentType(deck);
                if (vt == null || vt.Numbers < 1)
                {
                    // **自愈**（与 `OrderLaunch` 同规矩）：面板下标可能是过期的 → 顺位找一个还有飞机的机型
                    var l0 = deck._vehiclesOnBoard;
                    if (l0 != null)
                        for (int i = 0; i < l0.Count; i++)
                            if (l0[i] != null && l0[i].Numbers > 0) { Ui(deck).TypeIdx = i; Ui(deck).SquadIdx = 0; break; }
                    vt = CurrentType(deck);
                }
                if (vt == null || vt.Numbers < 1)
                    return DeckOpsUiText.T("MsgRejNoType", "整备被拒绝：该机型没有飞机", "rearm denied: no aircraft of this type");
                if (vt.Squadrons == null || vt.Squadrons.Count == 0)
                    return DeckOpsUiText.T("MsgRejNoSquadron", "整备被拒绝：该机型无中队", "rearm denied: this type has no squadron");
                Ui(deck).SquadIdx = Mathf.Clamp(Ui(deck).SquadIdx, 0, vt.Squadrons.Count - 1);
                var sq = vt.Squadrons[Ui(deck).SquadIdx];
                if (sq == null || sq.Numbers < 1)
                {
                    // **自愈**：选中的中队没飞机（面板下标过期/被过滤过）→ 顺位找第一个有飞机的中队。
                    // ⚠ 这就是用户 2026-10-12 报的那个 bug：**下拉显示的项和内部下标对不上** ——
                    //   `SquadronItems` 会把"没飞机也没整备单"的中队过滤掉，`Sync` 只把下拉夹到第 0 项，
                    //   **没把夹后的下标写回** `SquadronIndex` ⇒ 面板看着"有飞机"、实际查的是空中队。
                    for (int i = 0; i < vt.Squadrons.Count; i++)
                        if (vt.Squadrons[i] != null && vt.Squadrons[i].Numbers > 0) { Ui(deck).SquadIdx = i; break; }
                    sq = vt.Squadrons[Mathf.Clamp(Ui(deck).SquadIdx, 0, vt.Squadrons.Count - 1)];
                }
                if (sq == null || sq.Numbers < 1)
                {
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejSqEmptyDetail",
                        "整备被拒绝：机型 ${T}（${TN} 架）与中队 ${S}（${SN} 架）均无可整备飞机",
                        "rearm denied: type ${T} (${TN}) and squadron ${S} (${SN}) have no aircraft",
                        "T", vt.DisplayName, "TN", vt.Numbers.ToString(),
                        "S", sq != null ? sq._name : "?", "SN", sq != null ? sq.Numbers.ToString() : "0"));
                    return DeckOpsUiText.T("MsgRejSqEmpty", "整备被拒绝：该中队无飞机", "rearm denied: that squadron has no aircraft");
                }
                var loadout = PickLoadout(vt, Ui(deck).LoadoutName);
                if (loadout == null)
                    return DeckOpsUiText.T("MsgRejNoLoadout", "整备被拒绝：该机型无挂载", "rearm denied: this type has no loadout");
                string callsign = PickCallsign(sq, Ui(deck).CallsignIdx);
                var ltp = new LaunchTaskParameters();
                ltp._launchCount = Ui(deck).Assign;
                // ★ 整备时长＝**原版该挂载的整备时间 × 机库系数（默认 1.2）× 架数**。
                //   ⚠ 原版那条 `HandleReadyUpTask` 在 `FlightDeckTimingsMode == Cheater` 或
                //   `!DM_TestTools._allowAircraftReadyUpTime` 时会**直接判完成**（用户 2026-10-12 报
                //   "机库面板整备直接不花时间了"）—— 所以**倒计时由 mod 自己按游戏时间推进**
                //   （`DeckOpsPrepared.Tick(GameTime.deltaTime)`），下给原版的 `readyUpTime` 只是顺带。
                float factor = DeckOpsTuning.HangarRearmTimeFactor(deck);
                float baseSec = BaseReadyUpSeconds(vt, loadout);
                float unitSec = baseSec * factor;                  // 单机整备时长
                // ★ **地勤＝"同时能整备几架"**（用户 2026-10-13："地勤是同时能整备几架飞机，所以在计算总需时间的
                //   时候要除上"）⇒ 几架并着整，总时长按"批"算。
                //   倒计时仍按游戏时间平推（同甲板整备），所以挂钟时间就是这个总时长。
                // ★★ **但一架飞机只吃 1 个地勤**（用户 2026-10-13："一架飞机只能分配1个地勤"）——
                //   地勤多出来也不能摊到同一架上去提速（1 架 + 4 地勤 ≠ 1/4 时间）。
                //   ⇒ 并行度 = min(架数, 地勤数)，总时长 = 单机时长 × ⌈架数 ÷ 并行度⌉。
                //   （原来是 `单机 × 架数 ÷ 地勤`：1 架 4 地勤会被算成 0.25 个单机时长，明显不对。）
                int count = Mathf.Max(1, Ui(deck).Assign);
                int crew = Mathf.Max(1, deck.GroundCrewCount);
                int pace = Mathf.Max(1, Mathf.Min(count, crew));
                float total = unitSec * Mathf.Ceil((float)count / pace);
                // ★ 标记这次 `createLaunchTask` 是**面板的整备单**（`DeckOpsLaunch_CooldownPatch` 据此放行并登记；
                //   原版 AI 的 `allowLaunch=false` 预备单不带这个标记，仍会被截断）。
                DeckOpsLaunchScheduler.ModReadyOrder = true;
                DeckOpsLaunchScheduler.NextReadySeconds = total;
                PendingLaunchTask created = null;
                try { created = deck.createLaunchTask(vt, loadout, sq, callsign, ltp, false, unitSec); }
                finally { DeckOpsLaunchScheduler.ModReadyOrder = false; DeckOpsLaunchScheduler.NextReadySeconds = 0f; }
                // ★ **提示里的时间取 mod 自己记的那份**（用户 2026-10-15："提示的取数来源就使用 mod 自己算的"）：
                //   上面那句 `total` 是**下单前的估算**（按满员地勤 `GroundCrewCount` 算并行度），
                //   而实际推进用的是 `DeckOpsPrepared` 里登记的那条单子的剩余秒数 —— 两者在
                //   "地勤被别的单子占着 / 分到的地勤少于满员"时会对不上。这里改成**下单后回读**，
                //   提示里显示的就是真正会走完的那个数。
                float shown = total;
                try { if (created != null) shown = DeckOpsPrepared.Remaining(deck, created); }
                catch { /* 忽略：回读失败就用估算值 */ }
                // ★ **整句都得 ini 化**：这行直接贴进底边栏（`DeckOpsHangarBar._status`），
                //   以前只 ini 化了前缀"已下达整备指令："，尾句"（挂载，约 X 准备好，不出库）"是硬编码中文，
                //   英文界面下会露出来。
                string msg = DeckOpsUiText.T("Readied", "已下达整备指令：", "Rearm ordered: ") + vt.DisplayName + " ×" + Ui(deck).Assign
                           + DeckOpsUiText.Fill("ReadiedTail", "，${L}，约 ${T} 后完成整备，不出库",
                                                              " (${L}, ready in ${T}, not launching)",
                                "L", DeckOpsUiText.Loadout(loadout.Name), "T", MmssText(shown));
                FlightDeckOpsDebug.Info("FlightDeckOps: " + msg);
                return msg;
            }
            catch (Exception e)
            {
                string msg = DeckOpsUiText.Fill("MsgRejReadyEx", "整备失败：${Msg}", "rearm failed: ${Msg}", "Msg", e.Message);
                FlightDeckOpsDebug.Warn("FlightDeckOps: " + msg);
                return msg;
            }
        }

        /// <summary>
        /// 出库。两条**不同**的路径（用户 2026-10-12）：
        ///   · <paramref name="armed"/>=true → **机库进程表**那颗「出库」：像原版一样**带着挂载**升上来
        ///     （先吃掉机库里整备好的单子，剩下的也按选中挂载生成）；
        ///   · <paramref name="armed"/>=false → **甲板图顶栏**那颗「出库」（mod 的 30s CD 出库）：**强制空机**，
        ///     甲板上再整备；不吃机库整备单。
        /// </summary>
        internal static void OrderLaunch(FlightDeck deck, bool armed)
        {
            try
            {
                // 面板上的机型/中队下标可能是**过期**的（下拉被过滤成"还有飞机的"，用户换选后没同步过来）
                // → 这里先自愈：指向空机型就顺位找第一个有飞机的；中队同理。
                var vt = CurrentType(deck);
                if (vt == null)
                {
                    var list = deck._vehiclesOnBoard;
                    if (list != null && list.Count > 0) { Ui(deck).TypeIdx = 0; Ui(deck).SquadIdx = 0; vt = CurrentType(deck); }
                }
                if (vt == null){ _status = DeckOpsUiText.T("MsgRejNoType", "出库被拒绝：该机型无可出库飞机", "launch denied: no aircraft of this type to launch"); FlightDeckOpsDebug.Info("FlightDeckOps: " + _status); return; }
                if (vt.Squadrons == null || vt.Squadrons.Count == 0){ _status = DeckOpsUiText.T("MsgRejNoSquadron", "出库被拒绝：该机型无中队", "launch denied: this type has no squadron"); FlightDeckOpsDebug.Info("FlightDeckOps: " + _status); return; }
                Ui(deck).SquadIdx = Mathf.Clamp(Ui(deck).SquadIdx, 0, vt.Squadrons.Count - 1);
                var sq = vt.Squadrons[Ui(deck).SquadIdx];
                if (sq == null){ _status = DeckOpsUiText.T("MsgRejSqEmpty", "出库被拒绝：该中队无飞机", "launch denied: that squadron has no aircraft"); FlightDeckOpsDebug.Info("FlightDeckOps: " + _status); return; }

                // 手动选梯：**直接告诉 mod 的出库调度器**用哪台
                // 升降机：**Ui(deck).ElevIdx &lt; 0 = 自动选择**（由调度器按序挑"有空位且没用着的梯"）；否则用指定的那台
                var chosen = (deck._elevators != null && Ui(deck).ElevIdx >= 0 && Ui(deck).ElevIdx < deck._elevators.Count)
                           ? deck._elevators[Ui(deck).ElevIdx] : null;
                string elevSec = chosen != null ? chosen._sectionName : "";

                int need = Ui(deck).Assign;

                // ★ ① **带挂载出库时**先吃掉机库里「整备好」的（用户 2026-10-12："机库内整备好的飞机出库，
                //     应该带着他整备的挂载（原版出库行为）"）。这些架次在整备下单时**就已经扣过机库数量**，
                //     所以这里**不再重复扣**，只是带挂载交给调度器发出去。
                //   ⚠ **强制空机那条路（甲板图顶栏）不吃整备单** —— 那几架是"带挂载的存货"，留给机库面板发。
                int prepared = armed ? DeckOpsLaunchScheduler.LaunchPrepared(deck, Ui(deck).TypeIdx, Ui(deck).SquadIdx, need, elevSec) : 0;
                need -= prepared;

                // ★ ② 剩下的按原流程发**空机**（甲板上再整备）。
                //     ⚠ 整备过之后 `Numbers` 可能已经是 0（整备时扣了），此时只剩 ① 那部分能发。
                if (need > 0 && (vt.Numbers < 1 || sq.Numbers < 1))
                {
                    if (prepared <= 0)
                    {
                        _status = DeckOpsUiText.T("MsgRejNoType", "出库被拒绝：该机型无可出库飞机", "launch denied: no aircraft of this type to launch");
                        FlightDeckOpsDebug.Info("FlightDeckOps: " + _status);
                        return;
                    }
                    need = 0;                                   // 只有整备好的那几架
                }

                if (need > 0)
                {
                    // 挂载：优先用面板选中的（「机库进程表」的挂载下拉），否则第一个
                    // ⚠ 这**只决定扣哪套弹药**（`createLaunchTask` 按挂载扣甲板弹药账）——
                    //   mod 空机出库时 `getObjectToLaunch` 前缀仍会把实体强制成 Empty（甲板上再整备）。
                    var loadout = PickLoadout(vt, Ui(deck).LoadoutName);
                    string callsign = PickCallsign(sq, Ui(deck).CallsignIdx);
                    var ltp = new LaunchTaskParameters();
                    ltp._launchCount = need;
                    DeckOpsLaunchScheduler.PreferredElevator = elevSec;
                    // ★ `armed` → 这一单**带着选中挂载**生成（原版行为）；false → 强制空机（甲板上再整备）
                    DeckOpsLaunchScheduler.NextOrderKeepLoadout = armed;
                    DeckOpsLaunchScheduler.ModOrder = true;      // 这一单是我们发起的（原版自动空中行动会被截断）
                    try { deck.createLaunchTask(vt, loadout, sq, callsign, ltp); }
                    finally { DeckOpsLaunchScheduler.ModOrder = false; DeckOpsLaunchScheduler.NextOrderKeepLoadout = false; }
                }

                int total = prepared + need;
                string elevName = chosen != null ? chosen._sectionName : DeckOpsUiText.T("AutoPick", "自动", "auto");
                string preparedTag = prepared > 0
                    ? DeckOpsUiText.Fill("MsgPreparedPart", "，其中 ${N} 架带整备挂载", ", ${N} with prepared loadout", "N", prepared.ToString())
                    : "";
                if (armed && preparedTag.Length == 0 && need > 0)
                    preparedTag = DeckOpsUiText.T("MsgArmedTag", "，带挂载", ", armed");
                // ★ **这行 Info 会被原版面板的状态栏取走显示**（`RunLaunchOrder` / 顶层出库按钮按 `MsgPanelOrder`
                //   这个标记切掉前缀，剩下的当"已下达出库指令："的内容）⇒ 标记必须**两边用同一个 `T()` 取**。
                _status = DeckOpsUiText.T("Launched", "已下达出库指令：", "Launched: ") + vt.DisplayName + " ×" + total
                        + DeckOpsUiText.Paren(elevName) + preparedTag;
                FlightDeckOpsDebug.Info("FlightDeckOps: " + DeckOpsUiText.T("MsgPanelOrder", "面板下单", "panel order")
                    + " " + vt.DisplayName + " ×" + total
                    + " " + DeckOpsUiText.T("MsgOrderSquadron", "中队=", "squadron=") + sq._name
                    + " " + DeckOpsUiText.T("MsgOrderElevator", "升降机=", "elevator=")
                    + elevName + ("(prepared=" + prepared + " empty=" + need + ")"));
            }
            catch (Exception e)
            {
                _status = DeckOpsUiText.Fill("MsgRejLaunchEx", "出库失败：${Msg}", "launch failed: ${Msg}", "Msg", e.Message);
                FlightDeckOpsDebug.Warn("FlightDeckOps: " + DeckOpsUiText.Fill("MsgRejLaunchEx", "出库失败：${Msg}", "launch failed: ${Msg}", "Msg", e.Message));
            }
        }
    }
}
