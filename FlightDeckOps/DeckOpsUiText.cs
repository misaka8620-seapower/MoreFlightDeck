using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// **面板 UI 文案**（用户 2026-10-11："将 ui 文字 ini 化，尝试在加载面板时读取当前游戏的语言设置，
    /// 为 cn 就中文，不是 cn 就英文"）。
    ///
    /// 语言来源＝**游戏自己的语言设置** `LanguageResourceHandler.Language`（原版界面的语言就是它）。
    /// 文案来源＝mod 目录下的 **`flightdeckops_ui.ini`**，格式（一行一键，`|` 分开中英）：
    /// <code>
    /// [UI]
    /// Launch=去起飞位|Launch
    /// </code>
    /// ini 里**没写的键**就用代码里的默认（`T(key, 中文, English)` 的兜底）⇒ 删了 ini 也不会没字。
    /// `[General] ForceLanguage=` 可以强制 `cn` / `en`（留空＝跟游戏）。
    /// </summary>
    internal static class DeckOpsUiText
    {
        private static bool _loaded;
        private static bool _cn = true;
        private static string _lang = "en";


        /// <summary>键 → 该语言专属文案（`language_<lang>/flightdeckops_ui.ini`，单列，优先于两列表）。</summary>
        private static readonly Dictionary<string, string> Exact =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public static bool IsChinese { get { Ensure(); return _cn; } }
        public static string Language { get { Ensure(); return _lang; } }

        /// <summary>**面板加载时调一次**（也做兜底：没载过就现载）。</summary>
        public static void Load() { _loaded = false; Ensure(); }

        private static bool _loadedOnFirstDeck;

        /// <summary>
        /// **第一次打开 mod 船面板时再识别一次语言**（只一次）。
        /// 插件刚加载时游戏的语言设置可能还没初始化；等玩家第一次打开有甲板调度的船，
        /// 这时再读一次才能拿到真正的用户语言（2026-12-06 用户）。
        /// </summary>
        public static void LoadOnFirstDeck()
        {
            if (_loadedOnFirstDeck) return;
            _loadedOnFirstDeck = true;
            Load();
        }

        /// <summary>
        /// **游戏可用的语言**：枚举 `StreamingAssets/original/language_*` 的目录名（cn/en/de/es/fr/ja/ko/ru/vn）。
        /// 这是**活口**：以后要加语言，在 `original/` 下建 `language_xx/`、再在 mod 目录放
        /// `language_xx/flightdeckops_ui.ini` 就行，不用改代码（用户 2026-10-11）。
        /// </summary>
        public static List<string> AvailableLanguages()
        {
            var list = new List<string>();
            try
            {
                string root = Path.Combine(Application.streamingAssetsPath, "original");
                if (!Directory.Exists(root)) return list;
                foreach (var d in Directory.GetDirectories(root, "language_*"))
                {
                    string n = Path.GetFileName(d);
                    if (string.IsNullOrEmpty(n)) continue;
                    n = n.Substring("language_".Length).Trim().ToLowerInvariant();
                    if (n.Length > 0 && !list.Contains(n)) list.Add(n);
                }
            }
            catch { /* 忽略 */ }
            return list;
        }

        private static void Ensure()
        {
            if (_loaded) return;
            _loaded = true;
            Exact.Clear();
            try
            {
                // ── ① 定语言：cfg 强制 > 游戏语言 > 失败退回 en ──
                string want = "";
                try
                {
                    var cfg = FlightDeckOpsConfig.Loaded;
                    want = cfg != null && cfg.ForceUiLanguage != null ? cfg.ForceUiLanguage.Trim() : "";
                    if (string.IsNullOrEmpty(want))
                    {
                        var lh = Singleton<LanguageResourceHandler>.Instance;
                        want = lh != null ? (lh.Language ?? "") : "";
                    }
                }
                catch { /* 忽略 */ }

                var avail = AvailableLanguages();
                string lang = Normalize(want, avail);
                if (string.IsNullOrEmpty(lang)) lang = "en";           // **读不到/认不出 ⇒ 英文**
                _lang = lang;
                _cn = lang == "cn";

                // ── ② 文案：**照原版那样按语言分目录**（用户 2026-10-11："参考原版布置，中英文分开"）：
                //   `<mod目录>/language_cn/flightdeckops_ui.ini`、`<mod目录>/language_en/flightdeckops_ui.ini`
                //   各自是**单列** `键=文案`；要的语言目录不存在（或读不到）⇒ **用 `language_en/`**，
                //   `language_en/` 也没有 ⇒ 全走代码里的默认。
                string dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                if (!string.IsNullOrEmpty(dir))
                {
                    string p1 = Path.Combine(Path.Combine(dir, "language_" + lang), "flightdeckops_ui.ini");
                    ReadSingle(p1);
                    if (Exact.Count == 0 && !string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase))
                    {
                        string p2 = Path.Combine(Path.Combine(dir, "language_en"), "flightdeckops_ui.ini");
                        ReadSingle(p2);                // **读不到/没有对应语言 ⇒ 退回 en**
                    }
                }
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: UI 文案表加载异常: " + e.Message);
            }
        }

        /// <summary>把游戏语言值归一到 `original/language_*` 里存在的名字；认不出返回 ""。</summary>
        private static string Normalize(string raw, List<string> avail)
        {
            try
            {
                string s = (raw ?? "").Trim().ToLowerInvariant();
                if (s.Length == 0) return "";
                // 常见写法先归一下：zh-CN / zh_hans / chinese → cn
                if (s.StartsWith("zh") || s.StartsWith("chinese")) s = "cn";
                if (s.StartsWith("english")) s = "en";
                // 取前两个字母再试（"en-US" → "en"）
                string two = s.Length >= 2 ? s.Substring(0, 2) : s;
                if (avail.Count == 0) return (two == "cn" || two == "zh") ? "cn" : two;   // 目录都没扫到也别慌
                for (int i = 0; i < avail.Count; i++)
                    if (string.Equals(avail[i], s, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(avail[i], two, StringComparison.OrdinalIgnoreCase)) return avail[i];
                return "";
            }
            catch { return ""; }
        }

        /// <summary>单列格式（某语言专属）：`键=文案`。</summary>
        private static void ReadSingle(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
                foreach (var line in File.ReadAllLines(path))
                {
                    string t = (line ?? "").Trim();
                    if (t.Length == 0 || t[0] == ';' || t[0] == '#' || t[0] == '[') continue;
                    int eq = t.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = t.Substring(0, eq).Trim();
                    if (k.Length > 0) Exact[k] = t.Substring(eq + 1).Trim();
                }
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 读单列文案异常: " + e.Message); }
        }

        /// <summary>
        /// 取一条文案：**语言目录里的单列 > 代码兜底**。
        /// 对应语言目录读不到时 `Ensure` 已退回 `language_en/`（用户："读取失败就返回 en"）。
        /// </summary>
        public static string T(string key, string cn, string en = null)
        {
            Ensure();
            if (!string.IsNullOrEmpty(key))
            {
                string s;
                if (Exact.TryGetValue(key, out s) && !string.IsNullOrEmpty(s)) return s;
            }
            return _cn ? cn : (en ?? cn);
        }

        /// <summary>
        /// 挂载**显示名**：照原版 `LoadoutNameConverter` 的口径 —— `getText("LoadoutNames", 内部名)`，
        /// 也就是 `original/language_&lt;语言&gt;/loadout_names.ini` 里那行（`AirToAir=空对空`）。
        ///
        /// 用户 2026-10-11："中文环境下，挂载下拉菜单显示的英文" —— 以前面板直接把**内部名**
        /// （`AirToAir` / `Strike` 这种）摆出来了。查不到就退回内部名（不刷错误日志）。
        /// </summary>
        public static string Loadout(string name)
        {
            if (string.IsNullOrEmpty(name)) return name ?? "";
            try
            {
                var lh = Singleton<LanguageResourceHandler>.Instance;
                if (lh != null)
                {
                    string s = lh.getText("LoadoutNames", name, false, false);   // 缺了就直接给回 key
                    if (!string.IsNullOrEmpty(s) && !string.Equals(s, "UNINITIALISED", StringComparison.Ordinal))
                        return s;
                }
            }
            catch { /* 忽略 */ }
            return name;
        }

        /// <summary>
        /// **底边栏状态行里"标签 ／ 原因"之间的分隔符**（中文全角"："、英文":"+空格）。
        /// 它同样是**界面上看得见的字**（`DeckOpsVanillaPanel.RunCmd` 那句"X 被拒绝：原因"、
        /// `DeckOpsDeckPanel.RunLaunchOrder` 的"出库被拒绝：原因"）⇒ 一并 ini 化，
        /// 否则英文界面下会冒出中文冒号。
        /// </summary>
        public static string Sep() { return T("SepColon", "：", ": "); }

        /// <summary>状态行里两个短句之间的分隔符（中文"，"、英文", "）。</summary>
        public static string SepComma() { return T("SepComma", "，", ", "); }

        /// <summary>把段名用括号缀在命令文案后面（"已下达出库指令：F-14 ×2（Elevator1）"里那对括号）。</summary>
        public static string Paren(string sec)
        {
            return Fill("Paren", "（${Sec}）", " (${Sec})", "Sec", sec ?? "");
        }

        /// <summary>
        /// 取一条**带占位符**的文案（占位符写成 `${名字}`），再按 <paramref name="kv"/> 里的
        /// `名字, 值, 名字, 值…` 逐对替换。
        /// 状态栏/指令栏那种"变量夹在句子里"的文案用它 —— 中英文语序不一样，光靠字符串拼接摆不平。
        /// </summary>
        public static string Fill(string key, string cn, string en, params string[] kv)
        {
            string s = T(key, cn, en);
            try
            {
                if (s != null && kv != null)
                    for (int i = 0; i + 1 < kv.Length; i += 2)
                        if (kv[i] != null) s = s.Replace("${" + kv[i] + "}", kv[i + 1] ?? "");
            }
            catch { /* 忽略 */ }
            return s;
        }
    }
}
