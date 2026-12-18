using System;
using System.Collections.Generic;
using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// 升降机的**停机位**（一个升降机同时放多架用）。
    ///
    /// 约定（配合浏览器编辑器"升降机停机位"那一栏）：
    ///   · 第 1 位 = 段里显式写的 `DeckOpsSlot1`；**没写才退回原版 `RidePosition`**
    ///     （编辑器"生成第二点"会把第 1 位也显式写成 `DeckOpsSlot1`，让两个位子都能拖；
    ///      2026-10-10 修：原来第 1 位**固定**取 `RidePosition`，于是"编辑器把第 1 位拖开"的布局里，
    ///      飞机会停在两个位子**中间的 RidePosition** 上 —— 用户报"占用中间、不是双位之一"）；
    ///   · 第 2 位起 = 段里的 `DeckOpsSlotN`（x,y,z），N 从 2 开始。
    /// 位置都是**甲板本地坐标**，和 RidePosition 同一个系（y 是甲板面高度）。
    /// </summary>
    internal static class DeckOpsElevatorSlots
    {
        public const int MaxSlots = 4;

        /// <summary>双点**白名单**键（准入表）。</summary>
        public const string WhitelistKey = "DeckOpsDoubleSlotTypes";

        /// <summary>双点**黑名单**键（排除表）。</summary>
        public const string BlacklistKey = "DeckOpsNoDoubleSlotTypes";

        /// <summary>
        /// 这架飞机能不能用该梯的**第 2 及以后**存放位（＝"双点"）。
        ///
        /// 两张表都写在**船 ini 的升降机段**里，机型用 `objectIniName`，逗号分隔
        /// （中英文逗号/分号/空白都认，写 `.ini` 后缀也认）：
        ///   · 白名单 `DeckOpsDoubleSlotTypes=plan_j-15t,plan_kj-600`（2026-10-11 加）
        ///   · 黑名单 `DeckOpsNoDoubleSlotTypes=plan_e-2c`（2026-10-13 加）
        ///
        /// 规则（**白名单优先**，用户 2026-10-13："黑名单内的飞机不允许使用双点，白名单优先级更高"）：
        ///   1. 两张表都没写 → 不限制（保持旧行为，谁都能用双点）；
        ///   2. 白名单命中 → **允许**（即使同时也在黑名单里）；
        ///   3. 否则黑名单命中 → 拒绝；
        ///   4. 否则白名单非空 → 拒绝（准入表模式下，名单外一律单点）；
        ///   5. 否则（只有黑名单）→ 允许。
        /// </summary>
        public static bool AllowsMultiSlot(FlightDeck deck, Elevator elevator, ObjectBase veh)
        {
            return AllowsMultiSlot(deck, elevator != null ? elevator._sectionName : null, veh);
        }

        /// <summary>同上，按**段名**给（没有 `Elevator` 对象时用）。</summary>
        public static bool AllowsMultiSlot(FlightDeck deck, string elevatorSection, ObjectBase veh)
        {
            string name = veh != null && veh._obp != null ? veh._obp._objectIniName : "";
            return AllowsMultiSlotForType(deck, elevatorSection, name);
        }

        /// <summary>同上，按**机型 ini 名**给（出库分发表只有型号名、拿不到实体时用）。</summary>
        public static bool AllowsMultiSlotForType(FlightDeck deck, string elevatorSection, string aircraftIni)
        {
            try
            {
                if (string.IsNullOrEmpty(elevatorSection)) return true;
                var obp = deck != null && deck._baseObject != null ? deck._baseObject._obp : null;
                var ini = DeckOpsIni.Resolve(obp);
                if (ini == null) return true;

                string white = ini.readValue(elevatorSection, WhitelistKey, "");
                string black = ini.readValue(elevatorSection, BlacklistKey, "");
                bool hasWhite = !string.IsNullOrEmpty(white);
                bool hasBlack = !string.IsNullOrEmpty(black);
                if (!hasWhite && !hasBlack) return true;                          // 两张表都没写 → 不限制

                if (string.IsNullOrEmpty(aircraftIni)) return !hasWhite;          // 认不出机型：有白名单就按名单外处理
                if (hasWhite && ContainsType(white, aircraftIni)) return true;    // ② 白名单优先
                if (hasBlack && ContainsType(black, aircraftIni)) return false;   // ③ 黑名单命中
                if (hasWhite) return false;                                       // ④ 准入表模式下名单外 → 单点
                return true;                                                      // ⑤ 只有黑名单，且未命中
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 读双点名单异常: " + e.Message);
                return true;
            }
        }

        /// <summary>逗号/分号/空白分隔的机型名单里有没有这一型（忽略大小写、容忍 `.ini` 后缀）。</summary>
        public static bool ContainsType(string raw, string aircraftIni)
        {
            if (string.IsNullOrEmpty(raw) || string.IsNullOrEmpty(aircraftIni)) return false;
            string[] parts = raw.Split(new[] { ',', '，', ';', '；', ' ', '\t', '\r', '\n' },
                                       StringSplitOptions.RemoveEmptyEntries);
            foreach (string part in parts)
            {
                string t = part.Trim();
                if (t.Length == 0) continue;
                if (t.EndsWith(".ini", StringComparison.OrdinalIgnoreCase))
                    t = t.Substring(0, t.Length - 4);
                if (string.Equals(t, aircraftIni, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        /// <summary>读某个升降机的停机位（至少 1 个）。</summary>
        public static List<Vector3> Read(FlightDeck deck, Elevator elevator)
        {
            var list = new List<Vector3>();
            if (elevator == null) return list;
            list.Add(elevator._position);                    // 第 1 位：默认 RidePosition（下面有 DeckOpsSlot1 就换成它）

            try
            {
                var obp = deck != null && deck._baseObject != null ? deck._baseObject._obp : null;
                var ini = DeckOpsIni.Resolve(obp);
                if (ini != null && !string.IsNullOrEmpty(elevator._sectionName))
                {
                    // 显式标注：DeckOpsSlots=1（单架存放位）/ 2（双存放位），缺省 1
                    int declared = 1;
                    if (ini.doesKeyExist(elevator._sectionName, "DeckOpsSlots"))
                        declared = Mathf.Clamp(ini.readValue(elevator._sectionName, "DeckOpsSlots", 1, false), 1, MaxSlots);

                    // 第 1 位：显式 DeckOpsSlot1 优先（编辑器把两个点都写出来，允许各自拖开）
                    if (ini.doesKeyExist(elevator._sectionName, "DeckOpsSlot1"))
                    {
                        Vector3 s1 = ini.readValue(elevator._sectionName, "DeckOpsSlot1", Vector3.zero, false);
                        if (s1 != Vector3.zero) list[0] = s1;
                    }

                    for (int i = 2; i <= declared; i++)
                    {
                        string key = "DeckOpsSlot" + i;
                        if (ini.doesKeyExist(elevator._sectionName, key))
                        {
                            Vector3 v = ini.readValue(elevator._sectionName, key, Vector3.zero, false);
                            if (v != Vector3.zero){ list.Add(v); continue; }
                        }
                        // 只写了数量、没给第 i 点 → 按朝向的垂直方向自动排开（保证数量与位表一致）
                        float rad = elevator._spawnRotation * Mathf.Deg2Rad;
                        float rx = Mathf.Cos(rad), rz = -Mathf.Sin(rad);
                        float d = 8f * 0.0148809375f * (i - 1);
                        var s0 = list[0];
                        var synth = new Vector3(s0.x + rx * d, s0.y, s0.z + rz * d);
                        list.Add(synth);
                        FlightDeckOpsDebug.Diag("FlightDeckOps: " + elevator._sectionName + " 声明了 " + declared
                            + " 个存放位但缺 " + key + "，按侧向偏移补位");
                    }
                }
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 读升降机停机位失败: " + e.Message);
            }
            return list;
        }

        /// <summary>读整条船所有升降机的停机位（段名 → 位表）。</summary>
        public static Dictionary<string, List<Vector3>> ReadAll(FlightDeck deck)
        {
            var map = new Dictionary<string, List<Vector3>>(StringComparer.OrdinalIgnoreCase);
            if (deck == null || deck._elevators == null) return map;
            foreach (var el in deck._elevators)
            {
                if (el == null) continue;
                map[el._sectionName ?? ("Elevator" + map.Count)] = Read(deck, el);
            }
            return map;
        }

        /// <summary>架数 &gt; 1 的升降机有几台（面板/日志用）。</summary>
        public static string Dump(FlightDeck deck)
        {
            var map = ReadAll(deck);
            var sb = new System.Text.StringBuilder();
            foreach (var kv in map)
            {
                if (kv.Value.Count <= 1) continue;
                if (sb.Length > 0) sb.Append(", ");
                sb.Append(kv.Key).Append("×").Append(kv.Value.Count);
            }
            return sb.Length > 0 ? sb.ToString() : "（都是单架）";
        }
    }
}
