using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// **甲板俯视图——mod 自己渲染**，给浏览器版甲板布局编辑器当底图。
    ///
    /// 为什么不用原版：`FlightDeckLayoutEditorViewModel.TryRenderModelSnapshot` 要先从 ini 的
    /// `[Models]` 读 `ResourcesFolder`+`ResourcesRoot` 才能取舰模，而真实舰船的 ini 里只有
    /// `AssetBundleMesh` → 它直接 return，`_modelTexture` 永远 null。
    ///
    /// 本类直接渲染**场景里这艘船**（见 Render 的注释）。第一版踩过的三个坑（都修了）：
    ///   ① 照抄原版 `IsExcludedName` 会把 `*_lod0` 这样的 LOD 几何全排掉 → 一个都不剩 →
    ///      退化成"整舰"。现在改成**先 ForceLOD(0)**，再取"当前启用且激活"的 renderer，
    ///      不按名字排 LOD。
    ///   ② 相机高度曾按"60 单位"算 = 4 公里高，撞进场景雾里 → 整幅发黑发灰。
    ///      现在高度 = 半视野 × 0.6（≈ 百米级），并且渲染期间临时关雾。
    ///   ③ 取景跟着"部件包围盒"走，退化时被杂物撑大 → 主体只剩几个像素。
    ///      现在**按甲板点位取景**（FlightDeck 的起飞位/降落点/升降机/滑行点，都是舰体本地坐标）。
    ///   另外把部件临时换成 Unlit/Texture 平光材质（原版编辑器的做法），
    ///   这样夜里导出也不会是一片黑。
    /// </summary>
    internal static class DeckOpsTopView
    {
        public const int TexSize = 2048;
        /// <summary>1 世界单位 = 67.2 m（游戏全局常量）。</summary>
        public const float MetresPerUnit = 67.200066f;

        public sealed class Shot
        {
            public Texture2D Texture;
            public Vector2 Center;      // 舰体本地坐标 x/z
            public float Half;          // 半视野（世界单位）
            public string Note = "";    // 面板显示的一行说明
            public string Diag = "";    // 完整诊断（写成 txt）
            public int Parts;
            /* 实测标定（PNG 像素坐标，左上为原点、v 向下） */
            public float OriginU, OriginV;   // 模型原点 (0,0,0) 落在哪个像素
            public float PixPerUnit;         // 一个世界单位 = 多少像素
            public float XAxisU, ZAxisV;     // +X 在 u 上的方向、+Z 在 v 上的方向（±1）
            /* 舰体本地 x/z 包围盒（首尾 + 两舷）——面板取景用 */
            public bool HasLocalBox;
            public float LocalMinX, LocalMaxX, LocalMinZ, LocalMaxZ;
            /* 飞机：枢轴标记（GroundPivot + OnDeckPositionOffset） */
            public bool IsAircraft;
            public float PivotU, PivotV;     // 枢轴点落在哪个 PNG 像素（已画进图里）
            public Vector3 GroundPivot;
            public Vector3 DeckOffset;
        }

        /* ── 舰船枚举 / 标签 ─────────────────────────────────────────────── */

        /// <summary>场景里所有**带飞行甲板的单位**（舰船/机场）+ **所有在飞的飞机**（可以拿飞机做参考图）。</summary>
        public static List<ObjectBase> ListDeckShips()
        {
            var list = new List<ObjectBase>();
            try
            {
                var seen = new HashSet<int>();
                foreach (var ob in UnityEngine.Object.FindObjectsOfType<ObjectBase>())
                {
                    if (ob == null) continue;
                    var obp = ob._obp;
                    if (obp == null) continue;
                    if (obp._flightDeck == null && !IsAir(ob)) continue;
                    if (!seen.Add(ob.GetInstanceID())) continue;
                    list.Add(ob);
                }
                list.Sort((a, b) => string.Compare(Label(a), Label(b), StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: 枚举带甲板单位失败: " + e.Message);
            }
            return list;
        }

        public static bool IsAir(ObjectBase ob)
        {
            try { return ob != null && ob.IsAirUnit; } catch { return false; }
        }

        public static string Label(ObjectBase ob)
        {
            if (ob == null) return "?";
            try
            {
                string ini = ob._obp != null ? ob._obp._objectIniName : "";
                string name = "";
                try { name = ob.getUIDAndName(); } catch { }
                if (string.IsNullOrEmpty(name)) name = ini;
                string core = (string.IsNullOrEmpty(ini) || string.Equals(name, ini, StringComparison.OrdinalIgnoreCase))
                    ? name : name + "  [" + ini + "]";
                return (IsAir(ob) ? "✈ " : "") + core;
            }
            catch { return "?"; }
        }

        /// <summary>飞机所属的甲板（拿 OnDeckPositionOffset 用）。</summary>
        private static FlightDeck HomeDeck(ObjectBase ob)
        {
            try
            {
                var obp = ob != null ? ob._obp : null;
                if (obp == null) return null;
                if (obp._flightDeck != null) return obp._flightDeck;
                var home = ob._homeBase;
                return home != null && home._obp != null ? home._obp._flightDeck : null;
            }
            catch { return null; }
        }

        /// <summary>
        /// 飞机在甲板上的"枢轴点" = `[GroundPivot]`(飞机 ini，默认 0,-0.027,0) + `[General] OnDeckPositionOffset`
        /// (机型 ini，承载在 VehicleTypeOnBoard._offset)。游戏就是用它把飞机摆到甲板点上的
        /// （例：FlightDeck.cs:3022 `transform.localPosition = 点位 - _onGroundPivot`；
        ///  EmbarkElevator.cs:60 把 `_offset` 加到升降机停位上）。
        /// </summary>
        private static void ReadPivot(ObjectBase ob, out Vector3 groundPivot, out Vector3 deckOffset, out string src)
        {
            groundPivot = Vector3.zero; deckOffset = Vector3.zero; src = "";
            try
            {
                var obp = ob != null ? ob._obp : null;
                if (obp != null) groundPivot = obp._onGroundPivot;
            }
            catch { }
            try
            {
                var deck = HomeDeck(ob);
                var obp = ob != null ? ob._obp : null;
                var vob = (deck != null && obp != null) ? deck.GetVehicleByName(obp._objectIniName) : null;
                if (vob != null)
                {
                    deckOffset = vob._offset;
                    src = "OnDeckPositionOffset=" + V(deckOffset);
                }
                else src = "未找到该机型的 VehicleTypeOnBoard（OnDeckPositionOffset 记 0）";
            }
            catch (Exception e)
            {
                src = "读 OnDeckPositionOffset 失败: " + e.Message;
            }
        }

        public static FlightDeck DeckOf(ObjectBase ship)
        {
            var obp = ship != null ? ship._obp : null;
            return obp != null ? obp._flightDeck : null;
        }

        /* ── 渲染 ──────────────────────────────────────────────────────────── */

        /// <summary>
        /// 从正上方渲染一张舰船/飞机的俯视图。
        /// <paramref name="cleanDeck"/> = true ⇒ **只画"甲板相关部件"**（照原版甲板编辑器的净图口径，
        /// 底图上甲板轮廓最清楚）；false ⇒ **画整舰**（含舰体主体）。
        /// </summary>
        public static Shot Render(ObjectBase ship, bool cleanDeck = true)
        {
            if (ship == null) throw new ArgumentNullException("ship");
            var t = ship.transform;
            var shot = new Shot();
            var log = new StringBuilder();
            log.AppendLine("=== FlightDeckOps 甲板快照诊断 ===");
            log.AppendLine("ship   = " + Label(ship));
            log.AppendLine("time   = " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));

            /* ① LOD 归零：截图要 LOD0，同时让"当前启用的 renderer"就是 LOD0 那一层 */
            var lodGroups = new List<LODGroup>();
            foreach (var g in ship.GetComponentsInChildren<LODGroup>(true))
            {
                if (g == null) continue;
                lodGroups.Add(g);
                try { g.ForceLOD(0); } catch { }
            }
            log.AppendLine("LODGroup = " + lodGroups.Count);

            /* ② 收集"看得见"的部件（不按 _lod 名字排除！） */
            var all = ship.GetComponentsInChildren<Renderer>(true);
            var vis = new List<Renderer>();
            foreach (var r in all)
            {
                if (r == null) continue;
                if (!r.gameObject.activeInHierarchy || !r.enabled) continue;
                if (r is ParticleSystemRenderer || r is TrailRenderer || r is LineRenderer) continue;
                if (HasExcludedAncestor(r.transform, t)) continue;
                // ★ **甲板上的飞机不算"船"**（用户 2026-10-11："让甲板图的界限与投影只受船本身影响，
                //   而不是包含上面的飞机"）：`GetComponentsInChildren<Renderer>` 会把挂在舰上的
                //   `Aircraft`/`Helicopter` 一起收进来，于是**取景包围盒被飞机撑大/带偏**
                //   （底图"净图"回退成整舰时还会把飞机画上去）。判据：从该部件往上走，
                //   在**到达舰体之前**先碰到别的 `ObjectBase` ⇒ 它属于那架飞机 ⇒ 排除。
                if (HasForeignObjectAncestor(r.transform, t)) continue;
                vis.Add(r);
            }
            log.AppendLine("renderer 总数 = " + all.Length + "，可见 = " + vis.Count);
            if (vis.Count == 0) throw new InvalidOperationException("舰船模型上没有可见部件（renderer）");

            /* ③ 甲板部件优先（够 3 个才用来"净图"，否则整舰） */
            var deckParts = new List<Renderer>();
            foreach (var r in vis)
            {
                if (IsDeckPartName(r.transform.name.ToLowerInvariant())) deckParts.Add(r);
            }
            // 「净图」（只画甲板相关部件）**按部件名筛**（`IsDeckPartName`：deck/island/elevator/sponson/
            // superstructure/bridge/deflector/catwalk/_cat/equip/hull/runway/taxiway/apron/tower）——
            // 船体主部件名里没这些词的船会被整条筛掉（底图"没有主体"）。
            // ⇒ 调用方自己选：`cleanDeck:true` = 只画甲板（原版甲板编辑器的净图口径）、
            //    `false` = 画整舰。导出那条路**两种都导**（净图带 `_deck` 后缀），面板底图用整舰。
            bool clean = cleanDeck && deckParts.Count >= 3;
            var keep = clean ? deckParts : vis;
            shot.Parts = keep.Count;
            log.AppendLine("甲板部件名命中 = " + deckParts.Count + " → " + (clean ? "只画甲板部件（净图）" : "画全部可见部件"));
            AppendBiggest(log, keep, 16);

            /* ④ 取景：**整舰部件包围盒 ∪ 甲板点位包围盒** —— 保证整艘船都在画面里 */
            var deck = DeckOf(ship);
            float rx0, rx1, rz0, rz1, rTop;
            bool hasR = TryLocalBox(vis, t, out rx0, out rx1, out rz0, out rz1, out rTop);
            float px0, px1, pz0, pz1;
            int pn;
            bool hasP = TryDeckFrame(deck, out px0, out px1, out pz0, out pz1, out pn);
            log.AppendLine("整舰本地盒 x[" + F(rx0) + "," + F(rx1) + "] z[" + F(rz0) + "," + F(rz1) + "]"
                + "  → " + F((rx1 - rx0) * MetresPerUnit) + " × " + F((rz1 - rz0) * MetresPerUnit) + " m");
            if (hasP) log.AppendLine("甲板点位盒 x[" + F(px0) + "," + F(px1) + "] z[" + F(pz0) + "," + F(pz1) + "]  (" + pn + " 个点)");

            float bx0, bx1, bz0, bz1;
            bool any;
            string frameSrc;
            if (hasR && hasP)
            {
                bx0 = Mathf.Min(rx0, px0); bx1 = Mathf.Max(rx1, px1);
                bz0 = Mathf.Min(rz0, pz0); bz1 = Mathf.Max(rz1, pz1);
                any = true;
                frameSrc = "整舰包围盒 ∪ 甲板点位 " + pn + " 个";
                float rSpan = Mathf.Max(rx1 - rx0, rz1 - rz0);
                float pSpan = Mathf.Max(px1 - px0, pz1 - pz0);
                if (pSpan > 1e-4f && rSpan / pSpan > 8f)
                    frameSrc += "（整舰/甲板 跨度比 " + F(rSpan / pSpan) + "，偏大请查诊断）";
            }
            else if (hasR)
            {
                bx0 = rx0; bx1 = rx1; bz0 = rz0; bz1 = rz1; any = true;
                frameSrc = "整舰包围盒（未找到甲板点位）";
            }
            else if (hasP)
            {
                bx0 = px0; bx1 = px1; bz0 = pz0; bz1 = pz1; any = true;
                frameSrc = "甲板点位 " + pn + " 个（没有部件包围盒）";
            }
            else
            {
                bx0 = -0.05f; bx1 = 0.05f; bz0 = -0.05f; bz1 = 0.05f; any = false;
                frameSrc = "兜底";
            }
            Vector2 center = any ? new Vector2((bx0 + bx1) * 0.5f, (bz0 + bz1) * 0.5f) : Vector2.zero;
            float half = any ? Mathf.Max(Mathf.Max(bx1 - bx0, bz1 - bz0) * 0.5f * 1.08f, 1e-4f) : 3f;  // 外扩 8%
            // 舰体本地的 x/z 包围盒（首尾 + 两舷）——面板用它取景，保证首尾不超出 UI 框
            shot.LocalMinX = bx0; shot.LocalMaxX = bx1; shot.LocalMinZ = bz0; shot.LocalMaxZ = bz1;
            shot.HasLocalBox = any;
            float topY = hasR ? rTop : 0f;
            log.AppendLine("取景 = " + frameSrc);
            log.AppendLine("center(local) = " + F(center.x) + ", " + F(center.y));
            log.AppendLine("half = " + F(half) + " 单位 = " + F(half * 2f * MetresPerUnit) + " m 跨度");
            log.AppendLine("topY(local) = " + F(topY));

            // 甲板点位是否都落在取景框里（框错了这里会立刻暴露）
            if (hasP)
            {
                bool inside = px0 >= center.x - half - 1e-4f && px1 <= center.x + half + 1e-4f
                           && pz0 >= center.y - half - 1e-4f && pz1 <= center.y + half + 1e-4f;
                log.AppendLine("甲板点位全在框内 = " + inside
                    + (inside ? "" : "  ← 取景有问题！"));
            }

            /* ⑤ 相机：舰体本地坐标正上方，朝下；高度按半视野算（**不是**几十个世界单位） */
            float camH = Mathf.Max(half * 0.6f, 0.02f);
            int layer = EnsureLayer();
            var camGo = new GameObject("DeckOpsTopViewCam");
            camGo.hideFlags = HideFlags.HideAndDontSave;
            var cam = camGo.AddComponent<Camera>();
            cam.enabled = false;
            cam.orthographic = true;
            cam.orthographicSize = Mathf.Max(half, 1e-4f);
            cam.aspect = 1f;
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.nearClipPlane = 0.005f;
            cam.farClipPlane = camH + half * 2f + 2f;
            cam.allowHDR = false;
            cam.allowMSAA = false;
            cam.cullingMask = 1 << layer;      // 只画搬到这个层的部件：海面/别的船/天空都进不来
            camGo.transform.position = t.TransformPoint(new Vector3(center.x, topY + camH, center.y));
            camGo.transform.rotation = t.rotation * Quaternion.Euler(90f, 0f, 0f);
            log.AppendLine("相机 世界位置 = " + V(camGo.transform.position));
            log.AppendLine("相机 世界朝向 = " + V(camGo.transform.eulerAngles));
            log.AppendLine("near/far = " + F(cam.nearClipPlane) + " / " + F(cam.farClipPlane));
            log.AppendLine("隔离层 = " + layer + "（\"" + LayerMask.LayerToName(layer) + "\"）");

            RenderTexture rt = null;
            var prevActive = RenderTexture.active;
            bool prevFog = RenderSettings.fog;
            Color prevFogColor = RenderSettings.fogColor;
            float prevFogStart = RenderSettings.fogStartDistance, prevFogEnd = RenderSettings.fogEndDistance;
            var mats = new List<KeyValuePair<Renderer, Material[]>>();
            var madeMats = new List<Material>();
            var savedLayers = new List<KeyValuePair<GameObject, int>>();
            var savedEnabled = new List<KeyValuePair<Renderer, bool>>();
            GameObject lightGo = null;

            try
            {
                /* ⑤b 层隔离：keep 搬到空层，其它可见 renderer 先关掉（一帧内还原，画面不动） */
                var keepSet = new HashSet<int>();
                foreach (var r in keep) keepSet.Add(r.GetInstanceID());
                foreach (var r in all)
                {
                    if (r == null || !r.gameObject.activeInHierarchy) continue;
                    if (keepSet.Contains(r.GetInstanceID()))
                    {
                        savedLayers.Add(new KeyValuePair<GameObject, int>(r.gameObject, r.gameObject.layer));
                        r.gameObject.layer = layer;
                    }
                    else if (r.enabled)
                    {
                        savedEnabled.Add(new KeyValuePair<Renderer, bool>(r, r.enabled));
                        r.enabled = false;
                    }
                }

                /* ⑥ 平光材质：原版编辑器同款（Unlit/Texture + 漫反射贴图）→ 不受昼夜/太阳角度影响 */
                bool flat = TryFlatMaterials(keep, mats, madeMats);
                log.AppendLine("平光材质 = " + (flat ? "已替换 " + mats.Count + " 个 renderer" : "不可用（Shader.Find 失败），用原材质"));
                if (!flat)
                {
                    // 换不了材质就只能靠灯：夜战里加一盏只照本层的方向光，免得导出全黑
                    lightGo = new GameObject("DeckOpsTopViewLight");
                    lightGo.hideFlags = HideFlags.HideAndDontSave;
                    var li = lightGo.AddComponent<Light>();
                    li.type = LightType.Directional;
                    li.intensity = 2.2f;
                    li.color = Color.white;
                    li.cullingMask = 1 << layer;
                    lightGo.transform.rotation = t.rotation * Quaternion.Euler(75f, 30f, 0f);
                    log.AppendLine("补光 = 已加（只照隔离层）");
                }

                /* ⑦ 关雾：场景雾会把远处的俯视渲染糊成一片 */
                try
                {
                    RenderSettings.fog = false;
                }
                catch { }

                /* ⑧ 两遍渲染 → alpha 遮罩（原版同款技巧：两遍 RGB 相同的像素＝有几何） */
                rt = RenderTexture.GetTemporary(TexSize, TexSize, 24, RenderTextureFormat.ARGB32);
                cam.targetTexture = rt;

                /* ⑦b 实测标定：把**模型原点 (0,0,0)** 和 ±X/±Z 单位点投影到图像像素上。
                   这样对齐就不再依赖"我猜的映射"，浏览器可以直接用实测值锚定。
                   注意 Unity 的屏幕 y 向上、PNG 的 v 向下，这里统一换算成 **PNG 像素坐标**。 */
                Vector3 o = cam.WorldToScreenPoint(t.TransformPoint(Vector3.zero));
                Vector3 ex = cam.WorldToScreenPoint(t.TransformPoint(new Vector3(1f, 0f, 0f)));
                Vector3 ez = cam.WorldToScreenPoint(t.TransformPoint(new Vector3(0f, 0f, 1f)));
                shot.OriginU = o.x;
                shot.OriginV = TexSize - o.y;                        // 翻成 PNG 的 v（自上而下）
                shot.XAxisU = (ex.x > o.x) ? 1f : -1f;
                shot.ZAxisV = (ez.y > o.y) ? -1f : 1f;               // 屏幕 y 增 → PNG v 减
                float ppu = Mathf.Max(Mathf.Abs(ex.x - o.x), Mathf.Abs(ez.y - o.y));
                shot.PixPerUnit = ppu;
                float sExp = 2f * half / TexSize;
                float expU = TexSize * 0.5f - center.x / sExp;
                float expV = TexSize * 0.5f + center.y / sExp;
                log.AppendLine("【实测标定】模型原点(0,0,0) → 图 " + F(shot.OriginU) + ", " + F(shot.OriginV) + " px（PNG 左上为原点）");
                log.AppendLine("   像素/单位 = " + F(ppu) + "（按半视野推算 " + F(1f / sExp) + "）");
                log.AppendLine("   +X → u " + (shot.XAxisU > 0 ? "递增" : "递减")
                    + "，+Z → v " + (shot.ZAxisV > 0 ? "递增" : "递减"));
                log.AppendLine("   按 center/half 推算原点应在 " + F(expU) + ", " + F(expV)
                    + " px，实测偏差 = " + F(shot.OriginU - expU) + ", " + F(shot.OriginV - expV) + " px"
                    + (Mathf.Abs(shot.OriginU - expU) > 1f || Mathf.Abs(shot.OriginV - expV) > 1f ? "  ← 与推算不符！" : " ✓"));

                Color32[] passA = ReadPass(cam, rt, new Color(0.15f, 0.15f, 0.15f, 0f));
                Color32[] passB = ReadPass(cam, rt, new Color(0.85f, 0.40f, 0.85f, 0f));

                int covered = 0;
                long lum = 0;
                for (int i = 0; i < passA.Length; i++)
                {
                    var a = passA[i];
                    var b = passB[i];
                    bool geom = a.r == b.r && a.g == b.g && a.b == b.b;
                    if (geom)
                    {
                        covered++;
                        lum += (a.r + a.g + a.b) / 3;
                    }
                    a.a = geom ? (byte)255 : (byte)0;
                    // ★ 非几何像素**连 RGB 一起清零**（用户 2026-10-11："这个甲板图有一个半透明的灰底，
                    //   能不能去掉了"）：清屏色带 alpha=0，RGB 却留着 0.15 的灰；Noesis 画 ImageBrush
                    //   走的是**预乘 alpha**（`结果 = 源RGB + 底 × (1 − 源A)`）—— RGB 不清零就会把
                    //   那层灰**整幅加**上去，看着就是"半透明灰底"。清成 0 就彻底不参与合成。
                    if (!geom) { a.r = 0; a.g = 0; a.b = 0; }
                    passA[i] = a;
                }
                log.AppendLine("覆盖像素 = " + covered + " / " + passA.Length
                    + " （" + (100f * covered / passA.Length).ToString("0.0") + "%）");
                log.AppendLine("几何平均亮度 = " + (covered > 0 ? (lum / covered).ToString() : "n/a")
                    + " / 255" + (covered > 0 && lum / covered < 25 ? "  ← 太暗！" : ""));
                if (covered == 0) shot.Note = "渲染出来是空的（一个几何像素都没有）";
                else if (covered == passA.Length) shot.Note = "整幅都被几何盖住（相机可能埋进模型里）";

                /* ⑨ 飞机：把"甲板枢轴点"(GroundPivot + OnDeckPositionOffset) 标进图里 */
                bool isAir = IsAir(ship);
                shot.IsAircraft = isAir;
                if (isAir)
                {
                    Vector3 gp, off; string psrc;
                    ReadPivot(ship, out gp, out off, out psrc);
                    shot.GroundPivot = gp; shot.DeckOffset = off;
                    Vector3 pivotLocal = gp + off;
                    Vector3 pw = cam.WorldToScreenPoint(t.TransformPoint(pivotLocal));
                    shot.PivotU = pw.x;
                    shot.PivotV = TexSize - pw.y;                     // PNG 的 v 自上而下
                    DrawPivotMarker(passA, shot.PivotU, shot.PivotV);
                    log.AppendLine("【飞机枢轴】GroundPivot=" + V(gp) + " + OnDeckPositionOffset=" + V(off)
                        + " → 机型本地 " + V(pivotLocal));
                    log.AppendLine("   来源: " + psrc);
                    log.AppendLine("   枢轴落在图 " + F(shot.PivotU) + ", " + F(shot.PivotV)
                        + " px（已画成黄色十字+圆环，同样写进 json 的 pivotU/pivotV）");
                }


                var tex = new Texture2D(TexSize, TexSize, TextureFormat.ARGB32, false);
                tex.SetPixels32(passA);
                tex.Apply();

                shot.Texture = tex;
                shot.Center = center;
                shot.Half = half;
                if (string.IsNullOrEmpty(shot.Note))
                {
                    shot.Note = (clean ? "甲板部件 " + keep.Count + " 个" : "整舰部件 " + keep.Count + " 个（未匹配到甲板部件名）")
                              + " · 覆盖 " + (100f * covered / passA.Length).ToString("0") + "%";
                }
                log.AppendLine("结果 = OK");
                return shot;
            }
            finally
            {
                if (cam != null) cam.targetTexture = null;
                RenderTexture.active = prevActive;
                if (rt != null) RenderTexture.ReleaseTemporary(rt);
                try
                {
                    RenderSettings.fog = prevFog;
                    RenderSettings.fogColor = prevFogColor;
                    RenderSettings.fogStartDistance = prevFogStart;
                    RenderSettings.fogEndDistance = prevFogEnd;
                }
                catch { }
                RestoreMaterials(mats, madeMats);
                foreach (var g in lodGroups) { try { g.ForceLOD(-1); } catch { } }
                foreach (var kv in savedEnabled) if (kv.Key != null) kv.Key.enabled = kv.Value;
                foreach (var kv in savedLayers) if (kv.Key != null) kv.Key.layer = kv.Value;
                UnityEngine.Object.Destroy(camGo);
                if (lightGo != null) UnityEngine.Object.Destroy(lightGo);
                shot.Diag = log.ToString();
            }
        }

        /// <summary>把部件材质临时换成 Unlit/Texture（保留漫反射贴图），返回是否成功。</summary>
        private static bool TryFlatMaterials(List<Renderer> keep, List<KeyValuePair<Renderer, Material[]>> saved, List<Material> made)
        {
            Shader shader = Shader.Find("Unlit/Texture");
            if (shader == null) shader = Shader.Find("UI/Default");
            if (shader == null) return false;
            foreach (var r in keep)
            {
                if (r == null) continue;
                try
                {
                    var src = r.sharedMaterials;
                    if (src == null || src.Length == 0) continue;
                    var dst = new Material[src.Length];
                    for (int i = 0; i < src.Length; i++)
                    {
                        var m = new Material(shader);
                        Texture tex = PickTexture(src[i]);
                        if (tex != null) m.mainTexture = tex;
                        made.Add(m);
                        dst[i] = m;
                    }
                    saved.Add(new KeyValuePair<Renderer, Material[]>(r, src));
                    r.sharedMaterials = dst;
                }
                catch { /* 单个部件失败不影响整体 */ }
            }
            return saved.Count > 0;
        }

        private static void RestoreMaterials(List<KeyValuePair<Renderer, Material[]>> saved, List<Material> made)
        {
            foreach (var kv in saved)
            {
                if (kv.Key != null) { try { kv.Key.sharedMaterials = kv.Value; } catch { } }
            }
            foreach (var m in made) if (m != null) UnityEngine.Object.Destroy(m);
        }

        private static Texture PickTexture(Material m)
        {
            if (m == null) return null;
            if (m.mainTexture != null) return m.mainTexture;
            try
            {
                foreach (var name in m.GetTexturePropertyNames())
                {
                    var t = m.GetTexture(name);
                    if (t != null) return t;
                }
            }
            catch { }
            return null;
        }

        /// <summary>把枢轴点画成黄色十字 + 圆环（直接写进像素数组；数组自下而上）。</summary>
        private static void DrawPivotMarker(Color32[] px, float u, float vPng)
        {
            var col = new Color32(255, 210, 74, 255);
            var hot = new Color32(255, 70, 60, 255);
            int cx = Mathf.RoundToInt(u);
            int cy = TexSize - 1 - Mathf.RoundToInt(vPng);
            const int arm = 18, ring = 8;
            for (int d = -arm; d <= arm; d++)
            {
                Put(px, cx + d, cy, (Math.Abs(d) <= 2) ? hot : col);
                Put(px, cx, cy + d, (Math.Abs(d) <= 2) ? hot : col);
            }
            for (int a = 0; a < 360; a += 5)
            {
                float r = a * Mathf.Deg2Rad;
                Put(px, cx + Mathf.RoundToInt(ring * Mathf.Cos(r)), cy + Mathf.RoundToInt(ring * Mathf.Sin(r)), col);
            }
        }

        private static void Put(Color32[] px, int x, int y, Color32 c)
        {
            if (x < 0 || y < 0 || x >= TexSize || y >= TexSize) return;
            px[y * TexSize + x] = c;
        }

        private static Color32[] ReadPass(Camera cam, RenderTexture rt, Color clear)
        {
            cam.backgroundColor = clear;
            cam.Render();
            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            var tmp = new Texture2D(rt.width, rt.height, TextureFormat.ARGB32, false);
            tmp.ReadPixels(new Rect(0f, 0f, rt.width, rt.height), 0, 0);
            tmp.Apply();
            RenderTexture.active = prev;
            var px = tmp.GetPixels32();
            UnityEngine.Object.Destroy(tmp);
            return px;
        }

        /* ── 取景 ──────────────────────────────────────────────────────────── */

        /// <summary>甲板点位在**舰体本地系**的包围盒（点位本身就是本地坐标）。</summary>
        private static bool TryDeckFrame(FlightDeck deck, out float x0, out float x1, out float z0, out float z1, out int n)
        {
            float lx0 = float.MaxValue, lx1 = float.MinValue, lz0 = float.MaxValue, lz1 = float.MinValue;
            int count = 0;
            x0 = z0 = float.MaxValue; x1 = z1 = float.MinValue; n = 0;
            if (deck == null) return false;
            Action<Vector3> add = p =>
            {
                if (p.x < lx0) lx0 = p.x;
                if (p.x > lx1) lx1 = p.x;
                if (p.z < lz0) lz0 = p.z;
                if (p.z > lz1) lz1 = p.z;
                count++;
            };
            try
            {
                foreach (var p in deck._launchPoints) if (p != null) add(p._position);
                foreach (var p in deck._recoveryPoints) if (p != null) add(p._position);
                foreach (var p in deck._elevators) if (p != null) add(p._position);
                foreach (var p in deck._taxiPoints) if (p != null) add(p._position);
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 甲板点位取景失败: " + e.Message);
                return false;
            }
            if (count < 3) return false;
            x0 = lx0; x1 = lx1; z0 = lz0; z1 = lz1; n = count;
            return true;
        }

        /// <summary>
        /// 部件在**舰体本地系**的包围盒 + 本地最高点。
        ///
        /// ⚠️ 这里不能用"世界轴对齐包围盒的 8 个角点 → InverseTransformPoint"那套：
        /// 世界 AABB 是**世界轴**对齐的，它的角点变换回本地后围出的框，中心只有在几何
        /// 对称于本地 AABB 时才等于真中心；舰体这种长条非对称体一转，中心就整体偏掉
        /// （偏多少跟航向有关）——第一版就是这么"整幅偏移"的。
        /// 正确做法：逐部件取它**自己的局部包围盒**（`renderer.localBounds`）的 8 个角点，
        /// 各自经 `transform→世界→舰体本地` 变换，再求并集；盒子的角点本身对称，
        /// 中心不会被旋转带偏（尺寸只会略微保守）。
        /// </summary>
        private static bool TryLocalBox(List<Renderer> keep, Transform t,
            out float x0, out float x1, out float z0, out float z1, out float topY)
        {
            x0 = z0 = float.MaxValue; x1 = z1 = float.MinValue; topY = float.MinValue;
            bool has = false;
            foreach (var r in keep)
            {
                if (r == null) continue;
                Bounds lb;
                try { lb = r.localBounds; } catch { continue; }
                if (lb.size.x <= 0f && lb.size.y <= 0f && lb.size.z <= 0f) lb = r.bounds;
                for (int i = 0; i < 8; i++)
                {
                    var c = lb.center + new Vector3(
                        (i & 1) == 0 ? -lb.extents.x : lb.extents.x,
                        (i & 2) == 0 ? -lb.extents.y : lb.extents.y,
                        (i & 4) == 0 ? -lb.extents.z : lb.extents.z);
                    var w = r.transform.TransformPoint(c);
                    var l = t.InverseTransformPoint(w);
                    if (l.x < x0) x0 = l.x;
                    if (l.x > x1) x1 = l.x;
                    if (l.z < z0) z0 = l.z;
                    if (l.z > z1) z1 = l.z;
                    if (l.y > topY) topY = l.y;
                }
                has = true;
            }
            return has;
        }

        /// <summary>部件在世界空间包围盒 → 换到舰体本地系，取最高点。</summary>
        private static float LocalTop(List<Renderer> keep, Transform t, out bool ok)
        {
            ok = false;
            float top = float.MinValue;
            foreach (var r in keep)
            {
                if (r == null) continue;
                var b = r.bounds;
                var p = t.InverseTransformPoint(new Vector3(b.center.x, b.max.y, b.center.z));
                if (p.y > top) top = p.y;
                ok = true;
            }
            return ok ? top : 0f;
        }

        /// <summary>找一个没被占用的 layer（名字为空）来隔离渲染；都被占了就用 30。</summary>
        private static int EnsureLayer()
        {
            if (_layer > 0) return _layer;
            for (int i = 31; i >= 8; i--)
            {
                try { if (string.IsNullOrEmpty(LayerMask.LayerToName(i))) { _layer = i; break; } }
                catch { }
            }
            if (_layer <= 0) _layer = 30;
            return _layer;
        }
        private static int _layer = -1;

        /* ── 名字过滤 ──────────────────────────────────────────────────────── */

        /// <summary>这个部件的祖先里，在**到达舰体之前**有没有别的 `ObjectBase`（＝挂在舰上的飞机/直升机）。
        /// 有 ⇒ 它属于那架飞机，取景包围盒与底图都该**只按船本身**算（用户 2026-10-11：
        /// "让甲板图的界限与投影只受船本身影响，而不是包含上面的飞机"）。</summary>
        private static bool HasForeignObjectAncestor(Transform tr, Transform shipT)
        {
            try
            {
                var cur = tr != null ? tr.parent : null;
                int guard = 0;
                while (cur != null && cur != shipT && guard++ < 24)
                {
                    if (cur.GetComponent<ObjectBase>() != null) return true;
                    cur = cur.parent;
                }
            }
            catch { /* 忽略 */ }
            return false;
        }

        private static bool HasExcludedAncestor(Transform node, Transform root)
        {
            var cur = node;
            while (cur != null && cur != root)
            {
                if (IsExcludedName(cur.name.ToLowerInvariant())) return true;
                cur = cur.parent;
            }
            return false;
        }

        /// <summary>
        /// 明确不该进画面的东西：碰撞体 / 损管 / 空化 / 舰员 / 座舱盖 / 旗 / 尾流浪花 / 阴影贴片。
        /// **故意不排 `_lod`**——第一版就是被这条把整个 LOD0 几何排空、退化成"整舰"的。
        /// </summary>
        private static bool IsExcludedName(string n)
        {
            if (n.Contains("_coll")) return true;
            if (n.Contains("damage")) return true;
            if (n.Contains("cavitation")) return true;
            if (n.Contains("crew")) return true;
            if (n.Contains("canopies")) return true;
            if (n.Contains("flag")) return true;
            if (n.Contains("wake")) return true;
            if (n.Contains("bubble")) return true;
            if (n.Contains("foam")) return true;
            if (n.Contains("spray")) return true;
            if (n.Contains("waterline")) return true;
            if (n.Contains("_shadow")) return true;
            return false;
        }

        /// <summary>原版 FlightDeckLayoutEditorViewModel.IsDeckPartName（优先画甲板相关部件）。</summary>
        private static bool IsDeckPartName(string n)
        {
            if (!n.Contains("deck") && !n.Contains("island") && !n.Contains("elevator") && !n.Contains("sponson")
                && !n.Contains("superstructure") && !n.Contains("bridge") && !n.Contains("deflector")
                && !n.Contains("catwalk") && !n.Contains("_cat") && !n.Contains("equip") && !n.Contains("hull")
                && !n.Contains("runway") && !n.Contains("taxiway") && !n.Contains("apron"))
            {
                return n.Contains("tower");
            }
            return true;
        }

        private static void AppendBiggest(StringBuilder log, List<Renderer> keep, int max)
        {
            var list = new List<KeyValuePair<float, string>>();
            foreach (var r in keep)
            {
                if (r == null) continue;
                var s = r.bounds.size;
                list.Add(new KeyValuePair<float, string>(Mathf.Max(s.x, s.z),
                    r.transform.name + "  " + F(s.x * MetresPerUnit) + "×" + F(s.z * MetresPerUnit) + " m"));
            }
            list.Sort((a, b) => b.Key.CompareTo(a.Key));
            log.AppendLine("最大的部件（世界尺寸，米）：");
            for (int i = 0; i < list.Count && i < max; i++) log.AppendLine("   " + list[i].Value);
        }

        public static string SpanText(float half)
        {
            return (half * 2f * MetresPerUnit).ToString("0", CultureInfo.InvariantCulture) + " m";
        }

        private static string F(float v) { return v.ToString("0.####", CultureInfo.InvariantCulture); }
        private static string V(Vector3 v) { return F(v.x) + "," + F(v.y) + "," + F(v.z); }
        /// <summary>给 json 用（外面也能调）。</summary>
        public static string V3(Vector3 v) { return V(v); }
    }
}
