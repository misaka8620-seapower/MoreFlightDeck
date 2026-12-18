using System;
using System.Collections.Generic;
using System.Globalization;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// 【完全隔断原版 [FlightDeck]】把用户写的 [MoreFlightDeck*] 段，在**原版创建飞行甲板组件之前**
    /// 整段搬运成原版段名，再交给原版加载器。
    ///
    /// 为什么要搬：飞行甲板组件（`new FlightDeck()`）只在
    /// `ObjectBaseLoader.loadFlightDeckSystems` 里创建，而它的门槛是
    /// `ini.doesSectionExist("FlightDeck") && ini.readValue("FlightDeck","NumberOfLaunchPoints",0) > 0`
    /// （ObjectBaseLoader.cs:1788）。想让玩家 ini 里一个原版段名都不出现，就必须在那一刻之前补上。
    ///
    /// 搬运规则（只对该舰 ini 里带 [General] FlightDeckOps 词条、且是玩家阵营的船生效）：
    ///     [MoreFlightDeck]     -> [FlightDeck]      （含 NumberOfElevators/LaunchPoints/... 与 mod 专属键）
    ///     [MoreElevatorN]      -> [ElevatorN]
    ///     [MoreLaunchPointN]   -> [LaunchPointN]
    ///     [MoreRecoveryPointN] -> [RecoveryPointN]
    ///     [MoreTaxiPointN]     -> [TaxiPointN]      （DeckOpsRole 也一起带过去，原版会忽略它）
    ///     [MoreTaxiPathN]      -> [TaxiPathN]       （From/To 里写目标段名，如 Elevator1 / TaxiPoint1）
    ///
    /// 另外：路径的 From/To 还允许写"&lt;段名&gt;.&lt;子键&gt;"——把存放点的推出/回收点
    /// （`DeckOpsPushOutPosition`）、升降机第 2 位起的存放位（`DeckOpsSlotN`）也当成滑行图里的节点用
    /// （编辑器就能拿它们当路径始终点）。这种名字原版查不到，装载前会被**注册成真实 [TaxiPointK]**。
    ///
    /// 搬过去的段保留在内存里（不落盘），原版此后完全按它们工作；mod 只额外接管"谁来调度飞机"。
    /// 若用户 ini 里本来就写了同名原版段，则**不覆盖**，尊重用户。
    /// </summary>
    [HarmonyPatch(typeof(ObjectBaseLoader), "loadFlightDeckSystems")]
    internal static class DeckOpsIniInjectPatch
    {
        [HarmonyPrefix]
        private static void Prefix(ObjectBase obj, ObjectBaseParameters obp, IniHandler ini)
        {
            try
            {
                if (ini == null) return;
                if (!DeckOpsIniInject.HasToken(ini)) return;
                if (!DeckOpsIniInject.IsSupportedVessel(obj)) return;    // 玩家船 + （cfg 允许时）AI 船
                DeckOpsIniInject.Inject(ini);
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: IniInject Prefix 异常: " + e);
            }
        }
    }

    /// <summary>段搬运工具。</summary>
    internal static class DeckOpsIniInject
    {
        public const string TokenKey = "FlightDeckOps";
        public const string GeneralSection = "General";
        public const string ModSection = "MoreFlightDeck";

        /// <summary>本舰是否带启用词条：[General] FlightDeckOps=（任意非空）。</summary>
        public static bool HasToken(IniHandler ini)
        {
            try
            {
                if (!ini.doesSectionExist(GeneralSection)) return false;
                if (!ini.doesKeyExist(GeneralSection, TokenKey)) return false;
                string v = ini.readValue(GeneralSection, TokenKey, "");
                return !string.IsNullOrEmpty(v);
            }
            catch { return false; }
        }

        /// <summary>只对玩家阵营的船做注入。</summary>
        public static bool IsPlayerVessel(ObjectBase obj)
        {
            try
            {
                return obj != null && obj._taskforce != null
                       && obj._taskforce.Side == Taskforce.TfType.Player;
            }
            catch { return false; }
        }

        /// <summary>
        /// 注入对象＝**玩家船，或（cfg 允许时）AI 船**（用户 2026-10-13："让 AI 也能操作 mod 改装的航母"）。
        /// 逐舰仍然要 ini 里有 `[General] FlightDeckOps=` 词条才走到这儿。
        /// </summary>
        public static bool IsSupportedVessel(ObjectBase obj)
        {
            return DeckOpsAi.IsSupportedVessel(obj);
        }

        /// <summary>按 [MoreFlightDeck] 里的数量键，把各 More* 段搬成原版段名。</summary>
        public static void Inject(IniHandler ini)
        {
            // 两种 ini 风格都认：More* 段名（mod 契约）或直接写原版段名。
            // 计数与"该改哪一段的数量键"都跟着这个来 —— 搬完以后原版段名里总是有东西。
            string deckSec = ini.doesSectionExist(ModSection) ? ModSection : "FlightDeck";
            int elev = Read(ini, deckSec, "NumberOfElevators");
            int launch = Read(ini, deckSec, "NumberOfLaunchPoints");
            int recov = Read(ini, deckSec, "NumberOfRecoveryPoints");
            int taxi = Read(ini, deckSec, "NumberOfTaxiPoints");
            int paths = Read(ini, deckSec, "NumberOfTaxiPaths");

            // 标量段（含所有原版 FlightDeck 键 + mod 专属键，原版只认它认识的）
            Copy(ini, ModSection, "FlightDeck");

            CopyNumbered(ini, "MoreElevator", "Elevator", elev);
            CopyNumbered(ini, "MoreLaunchPoint", "LaunchPoint", launch);
            CopyNumbered(ini, "MoreRecoveryPoint", "RecoveryPoint", recov);
            CopyNumbered(ini, "MoreTaxiPoint", "TaxiPoint", taxi);
            CopyNumbered(ini, "MoreTaxiPath", "TaxiPath", paths);

            // 路径端点写成"段名.子键"（推出/回收点、升降机额外存放位）→ 注册成真实滑行点
            int added = InjectSubNodes(ini, paths, taxi);
            if (added > 0) SetKey(ini, "FlightDeck", "NumberOfTaxiPoints", (taxi + added).ToString());

            // 路点：**只认编辑器写的 `DeckOpsWaypoints`**，把原版那份 `Waypoints` 换掉/删掉。
            // 为什么：舰船 ini 常见 `#!extend 原版同名 ini`，而游戏 ini 合并是**按 key** 的 ——
            // 我们自己文件里没写的 `Waypoints=` 会把原版那条路径的拐点捡回来，
            // 于是路线变成"舰艉→舰艏→舰艉"的来回折线（日志实证，用户 2026-10-10）。
            NormalizeWaypoints(ini, paths);

            FlightDeckOpsDebug.Info("FlightDeckOps: 甲板配置段注入完成（升降机 " + elev
                + " 起飞位 " + launch + " 回收点 " + recov
                + " 停放点 " + taxi + (added > 0 ? "＋子坐标 " + added : "") + " 滑行路 " + paths + "）");

            // **把注入后的滑行图整张打出来**（每条路径 From → To）：路由算出"往起飞点扯"这种怪路线时，
            // 一眼就能看出是图里多了/少了哪条边（用户 2026-10-10 那条 11 点来回折线就是这么来的）
            DumpGraph(ini, paths);
        }

        /// <summary>
        /// 把路径 From/To 里写的"&lt;段名&gt;.&lt;子键&gt;"注册成**真实滑行点**。
        ///
        /// 为什么：编辑器允许把"存放点的推出/回收点"（`DeckOpsPushOutPosition`）和"升降机第 2 位起的
        /// 存放位"（`DeckOpsSlotN`）当路径始终点，写成 `From=TaxiPoint2.DeckOpsPushOutPosition`。
        /// 但原版 TaxiPath 构造器是**按段名严格查点**（FlightDeckClasses.cs:1808 `_sectionName == from`），
        /// 这种名字查不到 → `_from` 为 null → 路由作废、指令永远失败。
        /// 所以这里在装载前把每个用到的子坐标合成一个 `[TaxiPointK]`（Position＝子坐标），
        /// 再把那条路径的 From/To 改写成新段名 —— 滑行图里就真的多了一个节点，
        /// 原版路由 / FindTaxiRoute / 队列判定全都照常工作。
        /// </summary>
        private static int InjectSubNodes(IniHandler ini, int pathCount, int taxiCount)
        {
            // 同一个子坐标在多条路径里出现 → **只建一个节点**（否则同位置会堆出一串重复节点）
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int added = 0;
            for (int i = 1; i <= pathCount; i++)
            {
                string sec = "TaxiPath" + i;
                if (!ini.doesSectionExist(sec)) continue;
                added += RewriteEndpoint(ini, sec, "From", ref taxiCount, map);
                added += RewriteEndpoint(ini, sec, "To", ref taxiCount, map);
            }
            return added;
        }

        /// <summary>是不是"推出/回收位"类的子键（`DeckOpsPushOutPosition` / `DeckOpsPushOut1` / `DeckOpsPushOut2`…）。</summary>
        private static bool IsPushOutKey(string k)
        {
            return !string.IsNullOrEmpty(k)
                && k.StartsWith("DeckOpsPushOut", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>改写一条路径的一个端点；是子坐标写法就返回 1（并新建一个滑行点）。</summary>
        private static int RewriteEndpoint(IniHandler ini, string sec, string key, ref int taxiCount,
                                           Dictionary<string, string> map)
        {
            try
            {
                if (!ini.doesKeyExist(sec, key)) return 0;
                string value = ini.readValue(sec, key, "");
                int dot = value == null ? -1 : value.IndexOf('.');
                if (dot <= 0) return 0;                                  // 普通段名，不动

                string cached;
                if (map.TryGetValue(value, out cached))                  // 已经为这个子坐标建过节点 → 直接复用
                {
                    SetKey(ini, sec, key, cached);
                    return 0;
                }

                string parent = value.Substring(0, dot).Trim();
                string subKey = value.Substring(dot + 1).Trim();
                if (!ini.doesSectionExist(parent) || !ini.doesKeyExist(parent, subKey))
                {
                    FlightDeckOpsDebug.Warn("FlightDeckOps: [" + sec + "] " + key + "=" + value
                        + " 指的子坐标不存在，按原样交给原版（会报未找到点）");
                    return 0;
                }

                // 升降机的存放位（Elevator1.DeckOpsSlotN）：**电梯本身就是滑行图里那个节点**，
                // 直接挂到段名上，不另建节点 —— 免得电梯节点被架空（用户若把所有边都连到"第 N 位"，
                // 电梯节点就成孤点，mod 的"前往升降机"路由会找不到路）。飞机到电梯之后，
                // 由 mod 自己的"最后一段直插平台上的存放位"把它摆到正确的第 N 位。
                // **存放位的推出位**（`Elevator1.DeckOpsPushOut1/2` 或整梯的 `DeckOpsPushOutPosition`）**例外**：
                // 它要和"存放位"之间连边（编辑器自动补），必须建成**独立节点** —— 折成电梯的话那条边就变成
                // 电梯自环、位置信息全丢（用户 2026-10-10："我要给双点也加单独的推出位，这样我才能给他连上路径"）。
                if (ini.doesKeyExist(parent, "RidePosition") && IsPushOutKey(subKey))
                {
                    Vector3 pupos = ini.readValue(parent, subKey, Vector3.zero, false);
                    if (pupos == Vector3.zero) return 0;
                    string puname;
                    do { puname = "TaxiPoint" + (++taxiCount); } while (ini.doesSectionExist(puname));
                    ini.AddSection(puname, new Dictionary<string, string> { { "Position", VecText(pupos) } });
                    SetKey(ini, sec, key, puname);
                    map[value] = puname;
                    FlightDeckOpsDebug.Info("FlightDeckOps: 升降机推出位端点注册为滑行点 " + puname
                        + "（" + value + " → " + VecText(pupos) + "）");
                    return 1;
                }

                if (ini.doesKeyExist(parent, "RidePosition"))
                {
                    SetKey(ini, sec, key, parent);
                    FlightDeckOpsDebug.Info("FlightDeckOps: [" + sec + "] " + key + "=" + value
                        + " → 挂到电梯节点 " + parent + "（存放位由 mod 摆位）");
                    return 0;
                }

                Vector3 pos = ini.readValue(parent, subKey, Vector3.zero, false);
                if (pos == Vector3.zero) return 0;

                string name;
                do { name = "TaxiPoint" + (++taxiCount); }           // 别撞上文件里残留的同名段
                while (ini.doesSectionExist(name));
                ini.AddSection(name, new Dictionary<string, string> { { "Position", VecText(pos) } });
                SetKey(ini, sec, key, name);
                map[value] = name;                                   // 后面再遇到同一个子坐标就复用这个节点
                FlightDeckOpsDebug.Info("FlightDeckOps: 子坐标端点注册为滑行点 " + name
                    + "（" + value + " → " + VecText(pos) + "）");
                return 1;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: 子坐标端点 " + sec + "." + key + " 处理异常: " + e.Message);
                return 0;
            }
        }

        /// <summary>
        /// 路径路点归一：`Waypoints` := `DeckOpsWaypoints`（编辑器写的那个键），没有就把 `Waypoints` **删掉**。
        /// 这样原版经 `#!extend` 链漏进来的拐点不会被 mod 的路由吃到，而**编辑器自己画的路点照旧生效**
        /// （用户 2026-10-10："你就不能让路点在 mod 环境下也能用？"）。
        /// </summary>
        private static void NormalizeWaypoints(IniHandler ini, int pathCount)
        {
            int kept = 0, dropped = 0;
            for (int i = 1; i <= pathCount; i++)
            {
                string sec = "TaxiPath" + i;
                try
                {
                    if (!ini.doesSectionExist(sec)) continue;
                    if (ini.doesKeyExist(sec, "DeckOpsWaypoints"))
                    {
                        string wp = ini.readValue(sec, "DeckOpsWaypoints", "", false);
                        if (!string.IsNullOrEmpty(wp))
                        {
                            SetKey(ini, sec, "Waypoints", wp);      // 编辑器那份就是权威
                            kept++;
                        }
                        else
                        {
                            // ⚠ 空值必须**删键**而不是写成 `Waypoints=` 空串：
                            // 原版 `readValue(section,"Waypoints", ...)` 对空串会按 `x,y,z|x,y,z` 切出
                            // 一个 (0,0,0) 占位，飞机会被拽向舰体原点。
                            RemoveKey(ini, sec, "Waypoints");
                            dropped++;
                        }
                    }
                    else if (ini.doesKeyExist(sec, "Waypoints"))
                    {
                        RemoveKey(ini, sec, "Waypoints");           // 原版漏进来的，丢掉
                        dropped++;
                    }
                }
                catch (Exception e)
                {
                    FlightDeckOpsDebug.Diag("FlightDeckOps: 路点归一 [" + sec + "] 异常: " + e.Message);
                }
            }
            if (dropped > 0)
                FlightDeckOpsDebug.Info("FlightDeckOps: 路点归一：保留编辑器路点 " + kept
                    + " 条，丢掉原版(经 #!extend)漏进来的 " + dropped + " 条");
        }

        /// <summary>从段里删掉一个键（大小写不敏感）。</summary>
        private static void RemoveKey(IniHandler ini, string section, string key)
        {
            var kv = ini.GetSectionKeyValues(section);
            if (kv == null) return;
            string real = null;
            foreach (string k in kv.Keys)
                if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) { real = k; break; }
            if (real != null) kv.Remove(real);
        }

        /// <summary>把注入后的滑行图打一行日志（每条 TaxiPath 的 From → To + Waypoints 点数）。</summary>
        private static void DumpGraph(IniHandler ini, int pathCount)
        {
            try
            {
                var sb = new System.Text.StringBuilder();
                sb.Append("FlightDeckOps: 滑行图（注入后）");
                for (int i = 1; i <= pathCount; i++)
                {
                    string sec = "TaxiPath" + i;
                    if (!ini.doesSectionExist(sec)) continue;
                    string from = ini.readValue(sec, "From", "", false);
                    string to = ini.readValue(sec, "To", "", false);
                    string wp = ini.readValue(sec, "Waypoints", "", false);
                    int n = string.IsNullOrEmpty(wp) ? 0 : wp.Split('|').Length;
                    sb.Append("\n  [" + sec + "] " + from + " → " + to + (n > 0 ? "   Waypoints=" + n + " 点" : ""));
                }
                FlightDeckOpsDebug.Info(sb.ToString());
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 打滑行图异常: " + e.Message);
            }
        }

        /// <summary>改/加一个键（大小写不敏感匹配已有键，保持原写法）。</summary>
        private static void SetKey(IniHandler ini, string section, string key, string value)
        {
            var kv = ini.GetSectionKeyValues(section);
            if (kv == null) return;
            string real = null;
            foreach (string k in kv.Keys)
                if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) { real = k; break; }
            if (real != null) kv[real] = value;
            else kv[key] = value;
        }

        /// <summary>向量写成 ini 的 "x,y,z"（小数点必须是点，别让本地化把逗号塞进来）。</summary>
        private static string VecText(Vector3 v)
        {
            return v.x.ToString("0.####", CultureInfo.InvariantCulture) + ","
                 + v.y.ToString("0.####", CultureInfo.InvariantCulture) + ","
                 + v.z.ToString("0.####", CultureInfo.InvariantCulture);
        }

        private static int Read(IniHandler ini, string key)
        {
            return Read(ini, ModSection, key);
        }

        private static int Read(IniHandler ini, string section, string key)
        {
            try { return ini.readValue(section, key, 0); }
            catch { return 0; }
        }

        private static void CopyNumbered(IniHandler ini, string fromPrefix, string toPrefix, int count)
        {
            for (int i = 1; i <= count; i++)
                Copy(ini, fromPrefix + i, toPrefix + i);
        }

        /// <summary>整段复制（键值全带）。目标段已存在则不动。</summary>
        private static void Copy(IniHandler ini, string from, string to)
        {
            try
            {
                if (!ini.doesSectionExist(from)) return;
                if (ini.doesSectionExist(to)) return;   // 原版段已存在 → 尊重用户，不覆盖

                var kv = ini.GetSectionKeyValues(from);
                if (kv == null || kv.Count == 0) return;

                // GetSectionKeyValues 返回的是内部字典引用，必须复制一份，
                // 否则后续对原版段的修改会串到 [More*] 段上去。
                ini.AddSection(to, new Dictionary<string, string>(kv));
                FlightDeckOpsDebug.Diag("FlightDeckOps: 段注入 [" + from + "] -> [" + to + "]（" + kv.Count + " 键）");
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 段注入 [" + from + "] 异常: " + e.Message);
            }
        }
    }
}
