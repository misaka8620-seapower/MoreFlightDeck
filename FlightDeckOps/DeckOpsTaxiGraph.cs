using System;
using System.Collections.Generic;
using System.IO;
using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// **mod 自己的滑行图** —— 直接从该舰 ini 的**原始文本**读 `[TaxiPathN]`（From/To/Waypoints）
    /// 与各段的坐标（`Position` / 升降机的 `RidePosition` / `DeckOpsSlotN` / `DeckOpsPushOutN` /
    /// `DeckOpsPushOutPosition` 这些**子坐标**），自己在内存里建图跑 Dijkstra。
    ///
    /// **为什么要自己建**（用户 2026-10-11 的排查，日志铁证）：
    /// 原版那张图是 `DeckOpsIniInject` 把"子坐标写法"改写成合成出来的 `TaxiPointK` 再让原版解析的 ——
    /// 实测运行时会坏：`TaxiPath256/257/258/259/260/261`（"升降机推出位 → 起飞位"那几条直连边）
    /// **整条不在图里**，而且 `TaxiPoint44` 的"出边"里混进了 `TaxiPath142`(From=PushOut2)、
    /// `209`(From=PushOut1)、`98`(To=PushOutPosition) —— **多个子坐标端点塌成了同一个节点**。
    /// 于是 Dijkstra 顺着错的边走 ⇒ 明明有 20~30 m 的直连，却绕成 113 m（"绕到 T37 再转回去"）。
    ///
    /// 这里**不经原版那套注入**：段名就是节点身份（`Elevator1.DeckOpsPushOut1` 就是它自己），
    /// 坐标也从原始 ini 取 ⇒ 图是干净的。
    /// </summary>
    internal static class DeckOpsTaxiGraph
    {
        private sealed class Node
        {
            public string Name;
            public Vector3 Pos;
            public bool HasPos;
        }

        private sealed class Edge
        {
            public string Name;
            public string From, To;
            public List<Vector3> Wps = new List<Vector3>();
            public float Len;
        }

        private sealed class Graph
        {
            public Dictionary<string, Node> Nodes = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
            public List<Edge> Edges = new List<Edge>();
            public Dictionary<string, List<Edge>> Out = new Dictionary<string, List<Edge>>(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>每艘舰一份（key 是 deck；deck 销毁就重建）。</summary>
        private static readonly Dictionary<FlightDeck, Graph> Table = new Dictionary<FlightDeck, Graph>();

        public static void Forget(FlightDeck deck) { if (deck != null) Table.Remove(deck); }

        /// <summary>本舰的图（懒建 + 缓存）。建不出来返回 null。</summary>
        private static Graph Get(FlightDeck deck)
        {
            if (deck == null) return null;
            Graph g;
            if (Table.TryGetValue(deck, out g)) return g;
            g = Build(deck);
            Table[deck] = g;
            return g;
        }

        /// <summary>
        /// 从该舰的 ini 建图。**读原始文件那一份**（不走 `DeckOpsIni.Resolve` 的"已加载 ini"，
        /// 因为那份已经被 `DeckOpsIniInject` 改写过）。
        /// </summary>
        private static Graph Build(FlightDeck deck)
        {
            var g = new Graph();
            try
            {
                var ini = ReadRawFile(deck, out _);
                if (ini == null || ini.Count == 0)
                {
                    FlightDeckOpsDebug.Warn("FlightDeckOps: 自建滑行图失败：拿不到原始 ini 文件 → 这次用原版那张图");
                    return g;
                }

                // ---- ① 节点坐标：普通段用 Position / RidePosition；子坐标用"父段.子键" ----
                var subKeys = new[] { "DeckOpsSlot1", "DeckOpsSlot2", "DeckOpsSlot3", "DeckOpsSlot4",
                                      "DeckOpsPushOut1", "DeckOpsPushOut2", "DeckOpsPushOut3", "DeckOpsPushOut4",
                                      "DeckOpsPushOutPosition" };
                foreach (var kv in ini)
                {
                    string sec = kv.Key;
                    var d = kv.Value;
                    if (d == null) continue;

                    Vector3 p;
                    if (ReadVec(d, "Position", out p)) AddNode(g, sec, p);
                    if (ReadVec(d, "RidePosition", out p)) AddNode(g, sec, p);
                    for (int i = 0; i < subKeys.Length; i++)
                        if (ReadVec(d, subKeys[i], out p)) AddNode(g, sec + "." + subKeys[i], p);
                }

                // ---- ② 边：所有 [TaxiPathN] ----
                foreach (var kv in ini)
                {
                    if (!kv.Key.StartsWith("TaxiPath", StringComparison.OrdinalIgnoreCase)) continue;
                    string sec = kv.Key;
                    var d = kv.Value;
                    if (d == null) continue;
                    var e = new Edge { Name = sec };
                    e.From = ReadStr(d, "From");
                    e.To = ReadStr(d, "To");
                    if (string.IsNullOrEmpty(e.From) || string.IsNullOrEmpty(e.To)) continue;

                    // 路点：编辑器写的 DeckOpsWaypoints 优先（`DeckOpsIniInject.NormalizeWaypoints` 也是这么换的）
                    string wl = ReadStr(d, "DeckOpsWaypoints");
                    if (string.IsNullOrEmpty(wl)) wl = ReadStr(d, "Waypoints");
                    if (!string.IsNullOrEmpty(wl))
                        foreach (var one in wl.Split('|'))
                        {
                            Vector3 w;
                            if (ReadVecRaw(one, out w)) e.Wps.Add(w);
                        }

                    Node a, b;
                    if (!g.Nodes.TryGetValue(e.From, out a) || !g.Nodes.TryGetValue(e.To, out b)) continue;
                    if (!a.HasPos || !b.HasPos) continue;

                    float L = 0f;
                    Vector3 cur = a.Pos;
                    for (int i = 0; i < e.Wps.Count; i++) { L += Vector3.Distance(cur, e.Wps[i]); cur = e.Wps[i]; }
                    L += Vector3.Distance(cur, b.Pos);
                    e.Len = L;

                    g.Edges.Add(e);
                    List<Edge> list;
                    if (!g.Out.TryGetValue(e.From, out list)) { list = new List<Edge>(); g.Out[e.From] = list; }
                    list.Add(e);
                }

                FlightDeckOpsDebug.Info("FlightDeckOps: 自建滑行图 " + (deck._baseObject != null ? deck._baseObject.getUIDAndName() : "?")
                    + "：节点 " + g.Nodes.Count + "，边 " + g.Edges.Count);

                // 点名自检那几条"升降机推出位 → 起飞位"的直连边**在不在自建图里**（用户排查 E1→L1 绕路用）。
                try
                {
                    var sb = new System.Text.StringBuilder();
                    string[] probe = { "TaxiPath256", "TaxiPath257", "TaxiPath258", "TaxiPath259",
                                       "TaxiPath260", "TaxiPath261" };
                    for (int k = 0; k < probe.Length; k++)
                    {
                        bool found = false;
                        for (int i = 0; i < g.Edges.Count; i++)
                        {
                            if (!string.Equals(g.Edges[i].Name, probe[k], StringComparison.OrdinalIgnoreCase)) continue;
                            var e = g.Edges[i];
                            sb.Append(k == 0 ? "" : "、").Append(probe[k]).Append("[")
                              .Append(e.From).Append("→").Append(e.To).Append("]")
                              .Append("(").Append((e.Len * 67.200066f).ToString("0.#")).Append("m)");
                            found = true; break;
                        }
                        if (!found) sb.Append(k == 0 ? "" : "、").Append(probe[k]).Append("[不在自建图里]");
                    }
                    FlightDeckOpsDebug.Diag("FlightDeckOps: [自建图] 直连候选边：" + sb);
                }
                catch { /* 忽略 */ }
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: 自建滑行图异常: " + ex.Message);
            }
            return g;
        }

        /// <summary>自建图里离 <paramref name="world"/> 最近的节点（名字对不上时的兜底匹配）。
        /// 阈值 1.5 m —— 对不上就是真的找不到，别乱匹配。</summary>
        private static Node NearestNode(Graph g, Vector3 world)
        {
            try
            {
                if (g == null || g.Nodes.Count == 0) return null;
                Node best = null; float bd = float.MaxValue;
                foreach (var kv in g.Nodes)
                {
                    var n = kv.Value;
                    if (n == null || !n.HasPos) continue;
                    float d = (n.Pos - world).sqrMagnitude;
                    if (d < bd) { bd = d; best = n; }
                }
                const float lim = 1.5f / 67.200066f;                  // 1.5 m
                return (best != null && bd <= lim * lim) ? best : null;
            }
            catch { return null; }
        }

        private static void AddNode(Graph g, string name, Vector3 p)
        {
            if (string.IsNullOrEmpty(name)) return;
            Node n;
            if (g.Nodes.TryGetValue(name, out n)) { n.Pos = p; n.HasPos = true; return; }
            g.Nodes[name] = new Node { Name = name, Pos = p, HasPos = true };
        }

        /// <summary>
        /// 读该舰 ini 的**原始文本**：**自己找文件 + `File.ReadAllLines`**，**完全不经过 `IniHandler`**。
        ///
        /// 为什么不能用 `Utils.openIniFile` / `DeckOpsIni.Resolve`（用户 2026-10-11 实测）：
        /// 它们拿回来的**还是被 `DeckOpsIniInject` 改写过的同一份**（注入改的是内存里的 `IniHandler`），
        /// 于是自建图照样只有那些坏掉的边（算出来和原版那张图一字不差）。
        ///
        /// 找法：先试几个常见的相对路径（mod 的 `MoreFlightDeck/vessels/`、原版的 `<folder>/`、
        /// `original/<folder>/`、`user/<folder>/`）；都不行才退回 `IniHandler`（退化，但不会崩）。
        /// 多个候选时**优先含 mod 键（`DeckOpsSlot`/`DeckOpsPushOut`）的那个**。
        /// </summary>
        private static Dictionary<string, Dictionary<string, string>> ReadRawFile(FlightDeck deck, out string used)
        {
            used = null;
            try
            {
                var ob = deck != null ? deck._baseObject : null;
                var obp = ob != null ? ob._obp : null;
                if (obp == null) return null;
                string name = obp._objectIniName;
                if (string.IsNullOrEmpty(name)) return null;
                string folder = string.IsNullOrEmpty(obp._objectIniFolder) ? "ships" : obp._objectIniFolder;

                var cands = new List<string>();
                try
                {
                    string sa = Application.streamingAssetsPath;
                    cands.Add(Path.Combine(sa, "MoreFlightDeck", "vessels", name + ".ini"));
                    cands.Add(Path.Combine(sa, folder, name + ".ini"));
                    cands.Add(Path.Combine(sa, "original", folder, name + ".ini"));
                    cands.Add(Path.Combine(sa, "user", folder, name + ".ini"));
                }
                catch { /* 忽略 */ }

                Dictionary<string, Dictionary<string, string>> best = null;
                for (int i = 0; i < cands.Count; i++)
                {
                    if (!File.Exists(cands[i])) continue;
                    var d = ParseIniLines(File.ReadAllLines(cands[i]));
                    if (d == null || d.Count == 0) continue;
                    bool hasModKey = false, hasPaths = false;
                    foreach (var kv in d)
                    {
                        if (kv.Key.StartsWith("TaxiPath", StringComparison.OrdinalIgnoreCase)) hasPaths = true;
                        if (kv.Value != null && (kv.Value.ContainsKey("DeckOpsSlot1") || kv.Value.ContainsKey("DeckOpsPushOutPosition")
                            || kv.Value.ContainsKey("DeckOpsSlot2"))) hasModKey = true;
                    }
                    if (hasPaths && (hasModKey || best == null)) { best = d; used = cands[i]; }
                    if (hasPaths && hasModKey) break;                    // 命中"用户编辑过的那份"就不再找
                }
                if (best != null)
                {
                    FlightDeckOpsDebug.Info("FlightDeckOps: 自建滑行图读到的原始 ini：" + used);
                    return best;
                }
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 读原始 ini 失败: " + e.Message);
            }
            return null;
        }

        /// <summary>极简 ini 解析：`[段]` + `键=值`（值里带 `|` 的照原样留着，用到时再拆）。
        /// 注释行（`;` / `#`）跳过 —— `#!extend` 这类指令行也一并跳过（自建图只吃主文件）。</summary>
        private static Dictionary<string, Dictionary<string, string>> ParseIniLines(string[] lines)
        {
            var d = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            if (lines == null) return d;
            Dictionary<string, string> cur = null;
            for (int i = 0; i < lines.Length; i++)
            {
                string t = lines[i] == null ? "" : lines[i].Trim();
                if (t.Length == 0 || t[0] == ';' || t[0] == '#') continue;
                if (t[0] == '[')
                {
                    int e = t.IndexOf(']');
                    if (e < 0) continue;
                    string sec = t.Substring(1, e - 1).Trim().Split(new[] { ' ', '\t' }, 2)[0];
                    if (sec.Length == 0) { cur = null; continue; }
                    if (!d.TryGetValue(sec, out cur)) { cur = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); d[sec] = cur; }
                    continue;
                }
                int eq = t.IndexOf('=');
                if (eq <= 0 || cur == null) continue;
                cur[t.Substring(0, eq).Trim()] = t.Substring(eq + 1).Trim();
            }
            return d;
        }

        // ---- ini 读值小工具（都吃"段 → 键值表"这种 dict，不碰 IniHandler）----
        private static string ReadStr(Dictionary<string, string> sec, string key)
        {
            try
            {
                if (sec == null) return "";
                string v;
                return sec.TryGetValue(key, out v) ? (v ?? "") : "";
            }
            catch { return ""; }
        }

        private static bool ReadVec(Dictionary<string, string> sec, string key, out Vector3 v)
        {
            v = Vector3.zero;
            try
            {
                if (sec == null) return false;
                string s;
                if (!sec.TryGetValue(key, out s)) return false;
                return ReadVecRaw(s, out v);
            }
            catch { return false; }
        }

        private static bool ReadVecRaw(string s, out Vector3 v)
        {
            v = Vector3.zero;
            try
            {
                var a = s.Split(',');
                if (a.Length < 3) return false;
                float x, y, z;
                if (!float.TryParse(a[0].Trim(), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out x)) return false;
                if (!float.TryParse(a[1].Trim(), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out y)) return false;
                if (!float.TryParse(a[2].Trim(), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out z)) return false;
                v = new Vector3(x, y, z);
                return true;
            }
            catch { return false; }
        }

        // ------------------------------------------------------------------
        //  查询：算一条 from → to 的滑行路（摊平成 mod 的 Route 点列）
        // ------------------------------------------------------------------

        /// <summary>
        /// 用**mod 自己的图**算 from → to 的路线。返回 null = 这张图上走不通（调用方可退回原版图）。
        /// <paramref name="fromSection"/> / <paramref name="toSection"/> 是段名（子坐标写法也认）。
        /// </summary>
        public static List<Vector3> FindRoute(FlightDeck deck, FlightDeckPoint from, FlightDeckPoint to)
        {
            try
            {
                if (deck == null || from == null || to == null) return null;
                var g = Get(deck);
                if (g == null || g.Edges.Count == 0) return null;
                if (ReferenceEquals(from, to)) return null;

                string fromSection = from._sectionName, toSection = to._sectionName;
                if (string.IsNullOrEmpty(fromSection) || string.IsNullOrEmpty(toSection)) return null;

                // ⚠ **名字可能对不上**：mod 手里那个 `FlightDeckPoint` 是**运行时（注入改写后）**的对象
                //   （比如叫 `TaxiPoint44`），而自建图是从**原始 ini**建的（那儿叫 `Elevator1.DeckOpsPushOutPosition`）
                //   ⇒ 名字查不到时**按坐标兜底**找最近的那个节点（用户 2026-10-11："E1 前往 L1 仍然绕远路"）。
                Node na, nb;
                if (!g.Nodes.TryGetValue(fromSection, out na) || !na.HasPos) na = NearestNode(g, from._position);
                if (!g.Nodes.TryGetValue(toSection, out nb) || !nb.HasPos) nb = NearestNode(g, to._position);
                if (na == null || nb == null) return null;
                fromSection = na.Name; toSection = nb.Name;

                // Dijkstra（边权＝沿 waypoints 的折线长）
                var best = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
                var prev = new Dictionary<string, Edge>(StringComparer.OrdinalIgnoreCase);
                var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var open = new List<string>();
                best[fromSection] = 0f;
                open.Add(fromSection);

                while (open.Count > 0)
                {
                    int bi = 0;
                    for (int i = 1; i < open.Count; i++)
                        if (best[open[i]] < best[open[bi]]) bi = i;
                    string cur = open[bi];
                    open.RemoveAt(bi);
                    if (!done.Add(cur)) continue;
                    if (string.Equals(cur, toSection, StringComparison.OrdinalIgnoreCase)) break;

                    float curD = best[cur];
                    List<Edge> outs;
                    if (!g.Out.TryGetValue(cur, out outs)) continue;
                    for (int i = 0; i < outs.Count; i++)
                    {
                        var e = outs[i];
                        // ★ **被挡住的滑行点不作为中转**（用户 2026-10-13："为滑行点添加被某点挡住功能（同存放位）。
                        //   如果触发，在选择路径时跳过这个路点"）—— 除非它就是本次终点。
                        //   ⚠ 自建图的节点名来自**原始 ini**（升降机推出位那种叫 `Elevator1.DeckOpsPushOutPosition`），
                        //     与运行时段名对不上的节点在 `BlockedBy` 里查不到 ⇒ 视为不挡（安全）。
                        if (!string.Equals(e.To, toSection, StringComparison.OrdinalIgnoreCase)
                            && DeckOpsZones.IsBlockedNow(deck, e.To)) continue;
                        float nd = curD + e.Len;
                        float old;
                        if (best.TryGetValue(e.To, out old) && nd >= old) continue;
                        best[e.To] = nd;
                        prev[e.To] = e;
                        if (!done.Contains(e.To)) open.Add(e.To);
                    }
                }
                if (!prev.ContainsKey(toSection)) return null;

                // 重建边序列
                var chain = new List<Edge>();
                for (string n = toSection; !string.Equals(n, fromSection, StringComparison.OrdinalIgnoreCase); )
                {
                    Edge e;
                    if (!prev.TryGetValue(n, out e) || e == null) return null;
                    chain.Add(e);
                    n = e.From;
                }
                chain.Reverse();

                // 摊平成点列：每段的 waypoints + 途经 TaxiPoint 的位置 + 终点位置（与原来的 BuildRoute 同构）
                var route = new List<Vector3>();
                for (int i = 0; i < chain.Count; i++)
                {
                    var e = chain[i];
                    for (int k = 0; k < e.Wps.Count; k++) route.Add(e.Wps[k]);
                    if (e.To.StartsWith("TaxiPoint", StringComparison.OrdinalIgnoreCase))
                    {
                        Node n2;
                        if (g.Nodes.TryGetValue(e.To, out n2) && n2.HasPos) route.Add(n2.Pos);
                    }
                }
                if (route.Count == 0 || (route[route.Count - 1] - nb.Pos).sqrMagnitude > 1e-6f) route.Add(nb.Pos);

                try
                {
                    var sb = new System.Text.StringBuilder();
                    float tot = 0f;
                    for (int i = 0; i < chain.Count; i++)
                    {
                        tot += chain[i].Len;
                        sb.Append(i == 0 ? "" : " → ").Append(chain[i].Name)
                          .Append("(").Append((chain[i].Len * 67.200066f).ToString("0.#")).Append("m)");
                    }
                    FlightDeckOpsDebug.Diag("FlightDeckOps: [自建图] " + fromSection + " → " + toSection
                        + " 共 " + chain.Count + " 段 / " + (tot * 67.200066f).ToString("0.#") + " m：" + sb);
                }
                catch { /* 忽略 */ }

                return route;
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 自建图 FindRoute 异常: " + ex.Message);
                return null;
            }
        }
    }
}
