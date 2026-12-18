using System;
using System.IO;
using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// 取"单位 ini"的统一入口 —— **保证 `#!extend` / `#!prepend` / copy 修饰链都生效**。
    ///
    /// 为什么需要它：mod 自己新增的键（`DeckOpsRole` / `DeckOpsPushOutPosition` / 逐舰参数…）
    /// 经常不是写在原始 ini 里，而是 modder 用一个 `#!extend 我的文件.ini` 挂上去的
    /// （也可能直接往搜索目录放同名 ini 覆盖）。游戏的 `IniHandler.open()` 内部会
    /// `ScanForModifierFiles()` + `GetModifierFiles(_extendRegistry/_prependRegistry)`，
    /// 把 extend 的文件**先读**、prepend 的**后读**，再叠上 copy 链 —— 所以只要**通过 IniHandler 打开**
    /// （而不是自己 File.ReadAllLines），这些键就都能读到。
    ///
    /// 取法按优先级（参考 SubAmmunitionMod / SecondThrustMod 的做法）：
    ///   ① 游戏已经加载好的那份 `obp.Simple._ini`（一定带完整修饰链，且是运行时真正生效的那份）；
    ///   ② `Utils.openIniFile("/<folder", "/<name>.ini")`（IniHandler.open 照样并 extend）；
    ///   ③ 倒序扫 `FileManager.Directories`（mod 目录优先），找 `<dir>/<folder>/<name>.ini` 打开。
    /// </summary>
    internal static class DeckOpsIni
    {
        private static IniHandler _lastLogged;
        private static string _lastSource = "";

        /// <summary>最近一次解析用到的来源（面板/日志用）。</summary>
        public static string LastSource { get { return _lastSource; } }

        /// <summary>取该单位的 ini（带修饰链）。找不到返回 null。</summary>
        public static IniHandler Resolve(ObjectBaseParameters obp)
        {
            if (obp == null) return null;

            // ① 游戏加载好的那份
            try
            {
                if (obp.Simple != null && obp.Simple._ini != null)
                {
                    Note(obp.Simple._ini, "已加载的 IniHandler（含 #!extend 链）");
                    return obp.Simple._ini;
                }
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 取 Simple._ini 失败: " + e.Message);
            }

            string name = obp._objectIniName;
            if (string.IsNullOrEmpty(name)) return null;
            string folder = obp._objectIniFolder;
            if (string.IsNullOrEmpty(folder)) folder = "aircraft";      // 飞机 ini 都在 /aircraft 下

            // ② 规范路径
            try
            {
                var ini = Utils.openIniFile("/" + folder, "/" + name + ".ini", false, true);
                if (ini != null && ini.Data != null)
                {
                    Note(ini, "openIniFile(/" + folder + "/" + name + ".ini)");
                    return ini;
                }
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: openIniFile 失败: " + e.Message);
            }

            // ③ 倒序扫搜索目录（mod 目录优先，和那两个 mod 一个路子）
            try
            {
                var dirs = Singleton<FileManager>.Instance != null ? Singleton<FileManager>.Instance.Directories : null;
                if (dirs != null)
                {
                    for (int i = dirs.Count - 1; i >= 0; i--)
                    {
                        var d = dirs[i];
                        if (d == null || !d.IsChecked || d.DirectoryInfo == null) continue;
                        string p = Path.Combine(d.DirectoryInfo.FullName, folder, name + ".ini");
                        if (!File.Exists(p)) continue;
                        // open() 里同样会并 extend；0.9.0 删了绝对路径 4 参重载 → 走 (rootPath, name)
                        var ini = Utils.openIniFile(Path.GetDirectoryName(p), Path.GetFileName(p), false, false);
                        if (ini != null && ini.Data != null)
                        {
                            Note(ini, "搜索目录 " + p);
                            return ini;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 扫搜索目录失败: " + e.Message);
            }

            _lastSource = "(未找到 " + folder + "/" + name + ".ini)";
            return null;
        }

        private static void Note(IniHandler ini, string src)
        {
            _lastSource = src;
            if (!ReferenceEquals(ini, _lastLogged))
            {
                _lastLogged = ini;
                FlightDeckOpsDebug.Diag("FlightDeckOps: 读单位 ini 用 " + src);
            }
        }

        /// <summary>读一个键（顺带做大小写/空白容错），没有就返回 def。</summary>
        public static string ReadKey(IniHandler ini, string section, string key, string def)
        {
            try
            {
                if (ini == null || string.IsNullOrEmpty(section) || string.IsNullOrEmpty(key)) return def;
                if (!ini.doesSectionExist(section)) return def;
                if (!ini.doesKeyExist(section, key)) return def;
                return ini.readValue(section, key, def, false);
            }
            catch { return def; }
        }
    }
}
