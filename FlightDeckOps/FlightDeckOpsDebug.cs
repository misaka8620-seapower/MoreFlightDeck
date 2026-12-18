using System;
using System.IO;
using System.Reflection;
using BepInEx.Logging;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// Debug 日志：mod 目录放 debug.ini（含 Enabled=1）开启。关键事件进 BepInEx 日志 + debug 文件。
    /// 与 DirectFlight / AceCombat 同套路，便于多个 mod 并排排查。
    /// </summary>
    internal static class FlightDeckOpsDebug
    {
        public static bool Enabled { get; private set; }

        private static string _file;
        private static readonly object Sync = new object();
        private static readonly ManualLogSource Log = Logger.CreateLogSource("FlightDeckOps");

        public static void Init()
        {
            try
            {
                string dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                string ini = Path.Combine(dir ?? "", "debug.ini");
                Enabled = File.Exists(ini)
                          && File.ReadAllText(ini).IndexOf("Enabled=1", StringComparison.OrdinalIgnoreCase) >= 0;
                if (Enabled)
                {
                    _file = Path.Combine(dir ?? "", "FlightDeckOps_debug.log");
                    File.WriteAllText(_file, "=== FlightDeckOps debug " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ===\n");
                    Log.LogInfo("FlightDeckOps debug ON -> " + _file);
                }
            }
            catch (Exception e)
            {
                Log.LogWarning("FlightDeckOpsDebug.Init threw: " + e);
            }
        }

        /// <summary>
        /// 时间戳（任务时间 mm:ss.f）——出库 CD / 上梯时序这类问题只能靠它对日志，
        /// 2026-10-10 排查"出库 CD 没接管"时就是因为没有时间戳只能靠猜。
        /// </summary>
        private static string Stamp()
        {
            try
            {
                double t = SeaPower.GameTime.missionElapsedTime;
                return "[" + TimeSpan.FromSeconds(t).ToString(@"mm\:ss\.f") + "] ";
            }
            catch { return ""; }
        }

        /// <summary>只写 debug 文件（启用时），不进 BepInEx 日志。</summary>
        public static void Diag(string msg)
        {
            if (!Enabled) return;
            lock (Sync)
            {
                try { File.AppendAllText(_file, Stamp() + msg + "\n"); }
                catch { /* 忽略写文件失败 */ }
            }
        }

        /// <summary>进 BepInEx 日志 + debug 文件。</summary>
        public static void Info(string msg)
        {
            try { LastInfo = msg == null ? "" : (msg.Length > 120 ? msg.Substring(0, 120) : msg); } catch { }
            Log.LogInfo(msg);
            if (Enabled)
            {
                lock (Sync)
                {
                    try { File.AppendAllText(_file, Stamp() + msg + "\n"); }
                    catch { /* 忽略 */ }
                }
            }
        }

        /// <summary>
        /// 最近一条警告（截断）。面板显示"指令被拒绝"的原因用它 —— mod 的指令函数拒绝时都会 Warn 一句
        /// 具体原因（"没有滑行路线…" / "未找到空闲位置…"），面板按钮前把它清空、动作后取回即可。
        /// </summary>
        public static string LastWarn = "";

        /// <summary>最近一条 Info（出库那种"不是 Warn 的拒绝"也走这里，面板统一取用）。</summary>
        public static string LastInfo = "";

        /// <summary>最近一条消息（Warn 优先，其次 Info）——面板显示"被拒绝原因"用。</summary>
        public static string LastMessage
        {
            get { return !string.IsNullOrEmpty(LastWarn) ? LastWarn : LastInfo; }
        }

        /// <summary>警告：始终进 BepInEx 日志。</summary>
        public static void Warn(string msg)
        {
            try { LastWarn = msg == null ? "" : (msg.Length > 120 ? msg.Substring(0, 120) : msg); } catch { }
            Log.LogWarning(msg);
            if (Enabled)
            {
                lock (Sync)
                {
                    try { File.AppendAllText(_file, Stamp() + "[WARN] " + msg + "\n"); }
                    catch { /* 忽略 */ }
                }
            }
        }
    }
}
