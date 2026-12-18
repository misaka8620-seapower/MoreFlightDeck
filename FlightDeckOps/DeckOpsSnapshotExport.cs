using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// 导出**甲板俯视快照**给浏览器版甲板布局编辑器当底图。
    ///
    /// 2026-10-08 改版：不再钩游戏内甲板布局编辑器（那条路走不通——原版编辑器要 ini 里的
    /// [Models] ResourcesRoot 才能取到舰模，而真实舰船只有 AssetBundleMesh，它直接 return，
    /// 于是永远拿不到 _modelTexture）。现在由 <see cref="DeckOpsTopView"/> **自己渲染场景里这艘船**，
    /// 输出：
    ///     snapshot/deck_snapshot.png     2048×2048，带 alpha 甲板遮罩（alpha=0 处是几何）
    ///     snapshot/deck_snapshot.json    { size, centerX, centerZ, worldHalf, ship, spanMeters }
    /// 另存一份带舰船名_deck_snapshot_&lt;ini名&gt; 的副本，方便同一目录下摊多艘船。
    ///
    /// centerX/centerZ 是**舰体本地坐标**（与 ini 里的点位同一坐标系），所以浏览器编辑器
    /// 拿到 json 就能零标定对齐：scale = 2*worldHalf/size, bg.x = centerX, bg.z = centerZ, 不翻转。
    /// </summary>
    internal static class DeckOpsSnapshotExport
    {
        /// <summary>面板用：最近一次导出结果文本。</summary>
        public static string LastMessage = "";

        /// <summary>面板用：当前选中的舰船。</summary>
        public static ObjectBase Selected { get; private set; }

        private static List<ObjectBase> _ships = new List<ObjectBase>();
        private static float _nextScan;

        public static List<ObjectBase> Ships
        {
            get { if (_ships.Count == 0) Refresh(); return _ships; }
        }

        /// <summary>重新扫描场景里带甲板的单位。</summary>
        public static void Refresh()
        {
            _ships = DeckOpsTopView.ListDeckShips();
            _nextScan = Time.realtimeSinceStartup + 10f;
            if (Selected == null || !_ships.Contains(Selected))
            {
                Selected = _ships.Count > 0 ? _ships[0] : null;
            }
        }

        /// <summary>场景加载后旧引用会失效，面板每次刷新时顺手清一次。</summary>
        public static void AutoRefreshIfStale()
        {
            if (_ships.Count == 0 || Time.realtimeSinceStartup > _nextScan)
            {
                for (int i = 0; i < _ships.Count; i++)
                {
                    if (_ships[i] == null) { Refresh(); return; }
                }
                if (_ships.Count == 0) Refresh();
            }
        }

        public static void Select(ObjectBase ship)
        {
            Selected = ship;
        }

        /// <summary>能出图的单位：带甲板的舰船/机场，或任意飞机（飞机用来做参考图）。</summary>
        public static bool HasShip(ObjectBase ship)
        {
            if (ship == null) return false;
            var obp = ship._obp;
            if (obp == null) return false;
            return obp._flightDeck != null || DeckOpsTopView.IsAir(ship);
        }

        /* ── 导出 ──────────────────────────────────────────────────────────── */

        public static bool TryExport()
        {
            string msg;
            bool ok = TryExport(Selected, out msg);
            LastMessage = msg;
            return ok;
        }

        /// <summary>
        /// 快照的元数据（`originU/originV/pixPerUnit/xAxisU/zAxisV` 都是**实测**：模型原点 (0,0,0)
        /// 在 PNG 上的像素位置与比例尺，浏览器优先用它锚定，比 center/half 推算更硬）。
        /// 整船图与净图**取景一致**，所以两份 PNG 共用这一份 JSON。
        /// </summary>
        private static string BuildJson(ObjectBase ship, DeckOpsTopView.Shot shot)
        {
            return string.Format(CultureInfo.InvariantCulture,
                "{{\n  \"size\": {0},\n  \"centerX\": {1},\n  \"centerZ\": {2},\n  \"worldHalf\": {3},"
                + "\n  \"originU\": {4},\n  \"originV\": {5},\n  \"pixPerUnit\": {6},\n"
                + "  \"xAxisU\": {7},\n  \"zAxisV\": {8},\n  \"kind\": \"{9}\",\n"
                + "  \"ship\": \"{10}\",\n  \"spanMeters\": {11}{12}\n}}\n",
                shot.Texture.width, shot.Center.x, shot.Center.y, shot.Half,
                shot.OriginU, shot.OriginV, shot.PixPerUnit, shot.XAxisU, shot.ZAxisV,
                shot.IsAircraft ? "aircraft" : "ship",
                Escape(DeckOpsTopView.Label(ship)), shot.Half * 2f * DeckOpsTopView.MetresPerUnit,
                // 飞机额外写枢轴（编辑器用它把参考图对准甲板点）
                shot.IsAircraft
                    ? string.Format(CultureInfo.InvariantCulture,
                        ",\n  \"pivotU\": {0},\n  \"pivotV\": {1},\n"
                        + "  \"groundPivot\": \"{2}\",\n  \"deckOffset\": \"{3}\"",
                        shot.PivotU, shot.PivotV,
                        DeckOpsTopView.V3(shot.GroundPivot), DeckOpsTopView.V3(shot.DeckOffset))
                    : "");
        }

        public static bool TryExport(ObjectBase ship, out string message)
        {
            message = "";
            if (ship == null)
            {
                message = "先在上面的列表里选一条舰船。";
                return false;
            }
            if (!HasShip(ship))
            {
                message = "选中的单位没有飞行甲板（FlightDeck）。";
                return false;
            }

            try
            {
                string dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? "";
                string outDir = Path.Combine(dir, "snapshot");
                Directory.CreateDirectory(outDir);
                string iniName = ship._obp != null ? ship._obp._objectIniName : "";
                string safe = Sanitize(iniName);

                // ★ **导两张**（用户 2026-10-14："渲染时导出两个，一个净图加个 `_deck` 后缀，一个渲染整船"）：
                //    · 净图（只画甲板相关部件，照原版甲板编辑器口径）→ 名字带 `_deck`
                //    · 整船（含舰体主体）→ 用原来的名字
                //   两张的取景/标定完全一样（都用**全部可见部件** ∪ 甲板点位算框），所以 JSON 只写一份、
                //   两张图共用同一套映射。
                DeckOpsTopView.Shot whole = DeckOpsTopView.Render(ship, false);
                DeckOpsTopView.Shot cleanShot = null;
                try { cleanShot = DeckOpsTopView.Render(ship, true); } catch { /* 净图失败也不影响整船那张 */ }

                byte[] pngWhole = ImageConversion.EncodeToPNG(whole.Texture);
                byte[] pngDeck = cleanShot != null ? ImageConversion.EncodeToPNG(cleanShot.Texture) : null;
                string json = BuildJson(ship, whole);

                WriteSet(outDir, "deck_snapshot", pngWhole, json);
                if (!string.IsNullOrEmpty(safe)) WriteSet(outDir, "deck_snapshot_" + safe, pngWhole, json);
                if (pngDeck != null)
                {
                    WriteSet(outDir, "deck_snapshot_deck", pngDeck, json);
                    if (!string.IsNullOrEmpty(safe)) WriteSet(outDir, "deck_snapshot_" + safe + "_deck", pngDeck, json);
                }

                // 诊断：出问题（全黑/全透明/取景怪）时把这个 txt 发出来就能定位
                string diag = "deck_snapshot" + (string.IsNullOrEmpty(safe) ? "" : "_" + safe) + "_debug.txt";
                try
                {
                    File.WriteAllText(Path.Combine(outDir, diag),
                        "===== 整船 =====\n" + whole.Diag
                        + (cleanShot != null ? "\n===== 净图（只画甲板部件）=====\n" + cleanShot.Diag : "\n净图渲染失败")
                        + "\nlastMessage:\n" + LastMessage);
                }
                catch { }

                int texSize = whole.Texture.width;
                UnityEngine.Object.Destroy(whole.Texture);
                if (cleanShot != null) UnityEngine.Object.Destroy(cleanShot.Texture);

                message = "已导出 " + texSize + "×" + texSize
                    + "\n" + DeckOpsTopView.Label(ship)
                    + "\n整船 deck_snapshot" + (string.IsNullOrEmpty(safe) ? "" : "_" + safe) + ".png（部件 "
                    + whole.Parts + " 个）"
                    + (pngDeck != null ? " ＋ 净图 …_deck.png（甲板部件 " + cleanShot.Parts + " 个）" : "（净图渲染失败）")
                    + "\n覆盖 " + DeckOpsTopView.SpanText(whole.Half)
                    + " · center=(" + whole.Center.x.ToString("0.####", CultureInfo.InvariantCulture)
                    + ", " + whole.Center.y.ToString("0.####", CultureInfo.InvariantCulture) + ")"
                    + (string.IsNullOrEmpty(whole.Note) ? "" : "\n" + whole.Note)
                    + "\n诊断: snapshot/" + diag
                    + "\n→ " + outDir;
                FlightDeckOpsDebug.Info("FlightDeckOps: 甲板快照导出 " + iniName
                    + " size=" + texSize + " center=(" + whole.Center.x + "," + whole.Center.y
                    + ") half=" + whole.Half + " 整船部件=" + whole.Parts
                    + " 甲板部件=" + (cleanShot != null ? cleanShot.Parts : -1));
                return true;
            }
            catch (Exception e)
            {
                message = "渲染失败: " + e.Message;
                FlightDeckOpsDebug.Warn("FlightDeckOps: 甲板快照渲染失败: " + e);
                return false;
            }
        }

        private static void WriteSet(string dir, string baseName, byte[] png, string json)
        {
            File.WriteAllBytes(Path.Combine(dir, baseName + ".png"), png);
            File.WriteAllText(Path.Combine(dir, baseName + ".json"), json);
        }

        private static string Sanitize(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new System.Text.StringBuilder(s.Length);
            foreach (char c in s)
            {
                sb.Append(char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.' ? c : '_');
            }
            return sb.ToString();
        }

        private static string Escape(string s)
        {
            return string.IsNullOrEmpty(s) ? "" : s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }
    }
}
