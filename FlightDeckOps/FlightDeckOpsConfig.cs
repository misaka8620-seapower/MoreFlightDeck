using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// 读取 mod 目录下的 flightdeckops.cfg（简单 key=value，同 DirectFlight / AceCombat 模式）。
    ///
    /// 注意：本 cfg 只是**全局**参数。真正的**逐舰开关**是舰船 ini 里的词条
    /// （[FlightDeck] DeckOps=...），见 FlightDeckOpsGate。两者都满足才覆盖原版行为。
    /// </summary>
    internal sealed class FlightDeckOpsConfig
    {
        /// <summary>全局已加载配置。</summary>
        public static FlightDeckOpsConfig Loaded { get; private set; } = new FlightDeckOpsConfig();

        // ---- 总开关 ----
        public bool Enabled = true;              // 1=允许本 mod 生效（仍需舰船 ini 有 DeckOps 词条）

        // ---- 自动机队（2026-12-11）----
        /// <summary>
        /// **未提前准备机队时自动生成飞机**（用户 2026-12-11）：
        /// 玩家航母的机库/甲板上一架飞机都没有（任务/战役没配 `[AirGroup]`，`Numbers` 全 0）时，
        /// 按机型自动补一批库存；`AutoAirWingOnDeck=1` 时再直接摆上甲板停放位。
        /// 只对**玩家舰**生效，且只在**机队完全为空**时触发（不会给人满为患的航母加机）。
        /// </summary>
        public bool AutoAirWing = true;
        /// <summary>自动机队**每种机型**补几架（战斗机/预警机/反潜机各按本值）。</summary>
        public int AutoAirWingPerType = 4;
        /// <summary>自动补的飞机**直接生成到甲板停放位**（0=只补进机库，由玩家自己出库）。</summary>
        public bool AutoAirWingOnDeck = true;

        /// <summary>
        /// **开局初始停放**（2026-12-22）：舰船 ini 里点位写了 `DeckOpsInitialSpot=`（Fighter/AEW/ASW）
        /// 时，开局从机库取飞机摆到这些点位上（`DeckOpsInitialParking`）。
        /// 1=开（默认，一直以来的行为）；0=不摆（开局甲板全空，飞机留在机库）。
        /// 与 AutoAirWing 独立：AutoAirWing 只管"机队完全为空时补库存"。
        /// </summary>
        public bool InitialParking = true;

        // ---- 面板 ----
        /// <summary>面板开关主键（默认 Alt+F11；cfg 里可写 "Alt+F11" / "Ctrl+Shift+K" 这类带修饰键的写法）。</summary>
        public KeyCode TogglePanel = KeyCode.F11;
        public bool TogglePanelAlt = true;
        public bool TogglePanelCtrl;
        public bool TogglePanelShift;

        /// <summary>
        /// **主菜单「甲板作业管理」窗口的开关热键**（用户 2026-12-11 改回 **Alt+F11**）。
        /// 与游戏内那个面板热键 `TogglePanel` 分开：改这里不会影响游戏内的甲板快照面板。
        /// </summary>
        public KeyCode ToggleSettings = KeyCode.F11;
        public bool ToggleSettingsAlt = true;
        public bool ToggleSettingsCtrl;
        public bool ToggleSettingsShift;
        public bool ChineseUi = true;             // 面板默认中文
        public bool ShowProgressInPanel = true;   // 面板显示作业进度条

        // ---- 出库（步骤1） ----
        /// <summary>下单到飞机升上甲板的等待秒数（原版走 FlightDeck._spawnInterval 实现）。</summary>
        public float SpawnCooldown = 30f;
        /// <summary>出库时的油量比例（0.25 = 25%）。</summary>
        public float SpawnFuelFraction = 0.25f;

        // ---- 起飞（步骤3） ----
        /// <summary>允许派往起飞位的最低油量比例。</summary>
        public float LaunchFuelThreshold = 0.15f;

        // ---- 降落后（步骤5） ----
        /// <summary>降落后进入存放位的不可操作时间（秒）。</summary>
        public float PostLandingLockdown = 120f;

        // ---- 降落（mod 接管进场航线 + 着舰）----
        /// <summary>1=返航的飞机由 mod 接管进场与着舰（拦下原版 ReturnTask/Circuit/Recovery 链）。</summary>
        public bool TakeOverLanding = true;

        /// <summary>
        /// 【执行空中行动】期间**把航母顶到 20 节 + 保持直航向**（补原版 `PerformingAirOps` 里漏掉的那一半，
        /// 见 `DeckOpsAirOpsSpeedPatch`）。默认开。**排查用开关**：如果着舰时出现异常（用户 2026-10-11
        /// "降落自爆"），把它设 0 再试一次 —— mod 的降落链以前是在"航母不顶速"的条件下跑的，
        /// 这是唯一会改变着舰环境的新东西。
        /// </summary>
        public bool AirOpsSpeedPush = true;

        /// <summary>
        /// **只有降落期间**钳住的时间加速上限（用户 2026-10-11："把在甲板上锁 30 倍速时间给删了，就 100 倍，
        /// 只有降落锁 30 倍"；2026-10-12 确认**保持 30**）。甲板阶段（出库/滑行/分区/起飞）**不钳**
        /// （原版那道 30 的上限被 mod 抬到 100）。设 0 = 降落也不钳。
        /// </summary>
        public float LandingTimeCompression = 30f;

        /// <summary>
        /// **起飞（滑向/到达起飞位/交还原版起飞）期间**钳住的时间加速上限。
        /// 大型机（如 P-42）在 50 倍以上时固定步长太粗，到起飞位会被判坠毁；默认钳到 30。
        /// 设 0 = 不钳。
        /// </summary>
        public float LaunchTimeCompression = 30f;

        /// <summary>
        /// **高倍速触舰修复的启用门槛（倍速）**，默认 20（用户 2026-10-12："试试只有在 20 倍速以上才采用
        /// 修复降落失败的方法，低倍速就正常"）。≥ 该倍速才用"放宽水平阈值 + 线段插值"的触舰判定，
        /// 并在触舰时把飞机水平吸附到降落点（见 `DeckOpsApproach.TickFloat` / `EnterRollout`）；
        /// 低于它一律走原版触舰判定、也不吸附 —— 低倍速下那两样会让着舰瞬间出现看得见的位置跳变。
        /// 设 0 或负 = 总是启用（改之前的行为）。
        /// </summary>
        public float TouchFixMinTimeCompression = 20f;

        /// <summary>
        /// **滑行路用 mod 自己从该舰 ini 建的那张图**（`DeckOpsTaxiGraph`，默认 1＝用）。
        /// 为什么默认用：原版那张图被 `DeckOpsIniInject` 的"子坐标注入"改坏了 —— 实测
        /// `TaxiPath256/257/260/261`（升降机推出位 → 起飞位）这些**直连边整条不在图里**，
        /// 而且多个子坐标端点**塌成同一个节点** ⇒ 明明 20~30 m 的直连却绕成 113 m
        /// （用户 2026-10-11："我看着有一架是绕到了 T37 再转回去的"）。
        /// 设 0 = 退回原版那张图（排查用）。
        /// </summary>
        public bool UseOwnTaxiGraph = true;

        /// <summary>
        /// **强制面板语言**（用户 2026-10-11："尝试在加载面板时读取当前游戏的语言设置，为 cn 就中文，
        /// 不是 cn 就英文"）：**留空 = 跟游戏**（`LanguageResourceHandler.Language`）；
        /// 填 `cn` / `en` 可强制。文案表见 mod 目录的 `flightdeckops_ui.ini`。
        /// </summary>
        public string ForceUiLanguage = "";

        /// <summary>
        /// **归 mod 管的飞机，在"不在飞"的阶段（机库/上梯/甲板滑行/各分区/降落全程）关掉物理碰撞网格**
        /// （用户 2026-10-11："mod 能不能直接把碰撞关了，这样直接阻止接管的飞机被碰撞伤害？"）。
        /// 只关碰撞网格、**hitbox 留着**（照样能被武器打中）；交还原版起飞时立刻恢复。
        /// 不想要就设 0。
        /// </summary>
        public bool DisableCollidersWhileManaged = true;

        /// <summary>
        /// 《自动清空着舰区》（用户 2026-10-11）：1=着舰停稳后**自动**把飞机派往最近的、**有滑行路线**的
        /// 空存放位（存放位/加油位/整备位都算，**也包括升降机点位**）；0=着舰后就地待命，等玩家下指令。
        /// </summary>
        public bool AutoClearLandingArea;
        /// <summary>**降落后自动回收入库**：与《自动清空着舰区》互斥。着舰停稳后选最近升降机，上梯即回收。</summary>
        public bool AutoRecallToHangar;

        /// <summary>
        /// **AI（非玩家）航母也走 mod 的甲板流程**（用户 2026-10-13）。默认 **1 = 开**。
        /// 开关只管"要不要给 AI 船开这个口子"；**逐舰仍然要 ini 里有 `[General] FlightDeckOps=` 词条**
        /// 才生效（＝那艘 AI 航母本来就是按 mod 契约配的甲板）。关掉 = 回到旧行为（AI 船一行代码都不碰）。
        /// </summary>
        public bool AiCarriers = true;

        /// <summary>
        /// **滑行路线冲突等待**（2026-10-14，用户："当规划路径上的滑行点已经有飞机占用或准备去时，
        /// 自动等待到不占用"）。默认 **1 = 开**：飞机每帧看一眼"我正要开进去的那个点"是不是被
        /// 别人占着（停在那儿）或已经被别人预定（正开过去），是就原地等，等它空出来再走。
        /// ⚠ **只对"由 AI 操作的 mod 航母"生效**（用户："路径预测只影响由 AI 操作的 mod 航母，不影响玩家"）
        /// —— 玩家自己的船不做这套让行。关掉 = 连 AI 也不做。
        /// </summary>
        public bool WaitOnPathConflict = true;

        /// <summary>
        /// AI 飞机着舰后**在甲板上停多久就自动转去升降机回收进机库**（秒，默认 8）。
        /// 原版 AI 的循环是"着舰 → 销毁回机库 → 冷却 → 回库存"，这里用 mod 的
        /// 「前往升降机 → 回收至机库」两步照做一遍，AI 的飞机才会重新回到库存里。
        /// </summary>
        public float AiHangarDelay = 8f;

        /// <summary>
        /// **同时最多几架"在降落航线上"**（进场航线 → 5 点短下滑 → 拉平 → 滑跑；排队区与返航不算）。
        /// **默认 4**（用户 2026-10-11："航行上限设为 4"）。设 0 或负 = 不限制（照原版 ——
        /// 原版 `HoldingPattern.TryGetRecoveryPoint` 本身没有航线上限）。排队里的飞机每 5 s 试一次，
        /// 被限住就接着排队。
        /// </summary>
        public int ApproachMaxOnRoute = 4;

        /// <summary>
        /// **放行间隔**（秒，整舰一份；用户 2026-10-11 定稿；2026-10-12 用户改为 40）：
        /// 距**上一次真正放行**满这么多秒才轮到下一架，
        /// **放行成功才起算**（第一架不受限）。设 0 或负 = 不限间隔。
        /// </summary>
        public float ApproachReleaseInterval = 40f;

        /// <summary>
        /// **航点间隔**（秒，游戏时间；用户 2026-10-13）：记录每个航点最近一次被走完的时间，
        /// 某架走完该航点时若上一次是**别的飞机**、且间隔小于本值 ⇒ 跟得太紧 →
        /// **打回排队区重新排队**（飞满一圈再重新抢降落位）。0/负 = 不启用。
        /// </summary>
        public float ApproachWaypointInterval = 20f;

        /// <summary>
        /// **"起飞"状态最多显示多久**（秒；用户 2026-10-16："起飞需要设定最大显示时间，大致和 log
        /// 第一次起飞后切换时间相等"）。交还原版起飞后，mod 等原版把 `_flightDeckState` 清空才算"已升空"；
        /// 日志实测这段约 **48–50 s**，所以默认 50。原版万一没清（卡弹射/甲板阻塞），面板会一直显示"起飞"、
        /// 这架也一直挂在本舰甲板名单里 ⇒ 到点按"已升空"收尾。逐舰 `[MoreFlightDeck]` 的
        /// `LaunchingMaxSeconds=` 可覆盖；**0/负 = 不设上限**（照旧等原版）。
        /// </summary>
        public float LaunchingMaxSeconds = 50f;


        // ---- 停机位 / 起飞位的**占地互斥**（2026-10-11）----
        /// <summary>停位互斥的"占地半径"（米）：**机翼展开**时用这个。点位间距小于两者半径之和就算互相占住，
        /// 别人不能再停进来（用户 2026-10-11："有些点位会部分重叠（比如展开只能放一架但是折叠能两架）"）。</summary>
        public float SpotRadiusSpread = 12f;
        /// <summary>同上，**机翼折叠**时的半径（更小，所以折叠能挤两架）。</summary>
        public float SpotRadiusFolded = 6f;

        /// <summary>
        /// **避碰安全间距的缩放**（用户 2026-10-11："然后改参数"）：原版 `GroundTaxiPhysics` 用的是机型
        /// `_obp._taxiInterval`（ini `GroundTaxiInterval`，全世界共享）。mod 在用原版避碰时把它**按这个系数缩一次**
        /// （默认 0.5＝缩小一半；填 1 = 不动）。想逐机型微调就直接改那个型号 ini 的 `GroundTaxiInterval`。
        /// </summary>
        public float TrafficIntervalScale = 0.5f;

        /// <summary>
        /// 升降机上那架**开出到多远才算"离开升降机"**（米，默认 20）—— 也就是"什么时候腾出存放位、
        /// 允许下放平台去接下一架"。用户 2026-10-11："升降机飞机刚一动，升降机就下去接第二架了"
        /// （原来是 4 m，飞机长快 20 m，机身大半还在平台上）。嫌早/晚就调大/调小。
        /// </summary>
        public float ElevatorClearDistance = 20f;
        /// <summary>距本舰多近开始进入 mod 进场航线（米）。</summary>
        public float ApproachStartDistance = 1800f;
        /// <summary>下滑道长度（米，从降落点向舰尾方向）。</summary>
        public float ApproachGlideLength = 1500f;
        /// <summary>下滑角（度）。</summary>
        public float ApproachGlideAngle = 3.5f;
        /// <summary>拉平（直接追踪降落点）阶段的超时秒数（超过就强制触舰收尾）。</summary>
        public float ApproachFloatTimeout = 25f;

        // ---- 加油区 ----
        /// <summary>加油流量 kg/s（0=瞬时加满）。可在面板里逐机调整。</summary>
        public float FuelRate = 800f;

        // ---- 整备区 ----
        /// <summary>整备时长系数：非空挂载 = ReadyUpTime × 本值。</summary>
        public float RearmTimeFactor = 0.55f;
        /// <summary>整备时长系数：首状态或末状态为 Empty 时 = ReadyUpTime × 本值。</summary>
        public float RearmTimeFactorEmpty = 0.30f;
        /// <summary>额外总倍率（调全场节奏用，1=不缩放）。</summary>
        public float ServiceTimeScale = 1f;

        // ---- 机库（机库进程表）----
        /// <summary>**机库地勤上限**（原版 `FlightDeck.GroundCrewCount` 被 mod 压到这个值；即同时至多几架在整备）。</summary>
        public int HangarGroundCrew = 4;
        /// <summary>**机库存放位上限**（原版 `FlightDeck.DeckParkSlots` 被 mod 压到这个值）。</summary>
        public int HangarParkSlots = 8;
        /// <summary>**机库内整备时间系数**（原版 ReadyUpTime × 本值；甲板整备走 `RearmTimeFactor`）。</summary>
        public float HangarRearmTimeFactor = 1.2f;

        /// <summary>
        /// **到达加油位就自动加油**（用户 2026-10-13）。默认开（＝一直以来的行为）；
        /// 关掉后飞机开到加油位只是停着，要玩家在面板上按「加油」才加。
        /// </summary>
        public bool AutoRefuelOnArrival = true;

        /// <summary>
        /// **到达起飞位就自动起飞**（用户 2026-10-17）。默认开（＝一直以来的行为）。
        /// 关掉后飞机滑到起飞位只是停着待命（`AtLaunchReady`），要玩家在面板/右键菜单按「起飞」才放飞。
        /// 面板边栏有同名勾选，只改运行时这一份。
        /// </summary>
        public bool AutoLaunchOnArrival = true;

        /// <summary>
        /// **红区（降落净空区）路线拦截**（用户 2026-10-17："将红区路经禁用……现在已经有复飞判定了，暂时不需要"）。
        /// false（**默认**）= 不再因为滑行路线穿过降落区而拒单/拦停；复飞判定（`ZoneOccupant`）照旧生效。
        /// 想恢复旧行为：cfg 写 `BlockRoutesInLandingZone=1`。
        /// </summary>
        public bool BlockRoutesInLandingZone = false;

        // ---- 折叠机翼 ----
        /// <summary>允许折叠机翼的挂载名白名单（逗号分隔，不区分大小写）。</summary>
        public string FoldableLoadouts = "Empty,Ferry,Recon";
        /// <summary>仅机炮挂载（能力位判定）是否也允许折叠。</summary>
        public bool AllowGunOnlyFold = true;

        private static string CfgPath
        {
            get
            {
                string dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? "";
                return Path.Combine(dir, "flightdeckops.cfg");
            }
        }

        public void Load()
        {
            try
            {
                string p = CfgPath;
                if (!File.Exists(p))
                {
                    FlightDeckOpsDebug.Info("FlightDeckOps: 未找到 flightdeckops.cfg（用默认值）: " + p);
                    return;
                }

                foreach (string raw in File.ReadAllLines(p))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;

                    string key = line.Substring(0, eq).Trim();
                    string val = line.Substring(eq + 1).Trim();
                    int hash = val.IndexOf('#');
                    if (hash >= 0) val = val.Substring(0, hash).Trim();
                    if (val.Length == 0) continue;

                    switch (key.ToLowerInvariant())
                    {
                        case "enabled": Enabled = ParseBool(val, Enabled); break;
                        case "autoairwing": AutoAirWing = ParseBool(val, AutoAirWing); break;
                        case "autoairwingpertype": AutoAirWingPerType = ParseInt(val, AutoAirWingPerType); break;
                        case "autoairwingondeck": AutoAirWingOnDeck = ParseBool(val, AutoAirWingOnDeck); break;
                        case "initialparking": InitialParking = ParseBool(val, InitialParking); break;
                        case "togglepanel": ParseHotkey(val); break;
                        case "togglesettings":
                            ParseHotkey(val, ref ToggleSettings, ref ToggleSettingsAlt, ref ToggleSettingsCtrl, ref ToggleSettingsShift);
                            break;
                        case "chineseui": ChineseUi = ParseBool(val, ChineseUi); break;
                        case "showprogressinpanel": ShowProgressInPanel = ParseBool(val, ShowProgressInPanel); break;

                        case "spawncooldown": SpawnCooldown = ParseFloat(val, SpawnCooldown); break;
                        case "spawnfuelfraction": SpawnFuelFraction = ParseFloat(val, SpawnFuelFraction); break;

                        case "launchfuelthreshold": LaunchFuelThreshold = ParseFloat(val, LaunchFuelThreshold); break;

                        case "postlandinglockdown": PostLandingLockdown = ParseFloat(val, PostLandingLockdown); break;

                        case "takeoverlanding": TakeOverLanding = ParseBool(val, TakeOverLanding); break;
                        case "autoclearlandingarea": AutoClearLandingArea = ParseBool(val, AutoClearLandingArea); break;
                        case "autorecalltohangar": AutoRecallToHangar = ParseBool(val, AutoRecallToHangar); break;
                        case "aicarriers": AiCarriers = ParseBool(val, AiCarriers); break;
                        case "waitonpathconflict": WaitOnPathConflict = ParseBool(val, WaitOnPathConflict); break;
                        case "aihangardelay": AiHangarDelay = ParseFloat(val, AiHangarDelay); break;
                        case "approachmaxonroute": ApproachMaxOnRoute = ParseInt(val, ApproachMaxOnRoute); break;
                        case "approachreleaseinterval": ApproachReleaseInterval = ParseFloat(val, ApproachReleaseInterval); break;
                        case "approachwaypointinterval": ApproachWaypointInterval = ParseFloat(val, ApproachWaypointInterval); break;
                        case "launchingmaxseconds": LaunchingMaxSeconds = ParseFloat(val, LaunchingMaxSeconds); break;
                        case "spotradiusspread": SpotRadiusSpread = ParseFloat(val, SpotRadiusSpread); break;
                        case "spotradiusfolded": SpotRadiusFolded = ParseFloat(val, SpotRadiusFolded); break;
                        case "trafficintervalscale": TrafficIntervalScale = ParseFloat(val, TrafficIntervalScale); break;
                        case "elevatorcleardistance": ElevatorClearDistance = ParseFloat(val, ElevatorClearDistance); break;
                        case "approachstartdistance": ApproachStartDistance = ParseFloat(val, ApproachStartDistance); break;
                        case "approachglidelength": ApproachGlideLength = ParseFloat(val, ApproachGlideLength); break;
                        case "approachglideangle": ApproachGlideAngle = ParseFloat(val, ApproachGlideAngle); break;
                        case "airoposspeedpush": AirOpsSpeedPush = ParseBool(val, AirOpsSpeedPush); break;
                        case "landingtimecompression": LandingTimeCompression = ParseFloat(val, LandingTimeCompression); break;
                        case "launchtimecompression": LaunchTimeCompression = ParseFloat(val, LaunchTimeCompression); break;
                        case "touchfixmintimecompression": TouchFixMinTimeCompression = ParseFloat(val, TouchFixMinTimeCompression); break;
                        case "useowntaxigraph": UseOwnTaxiGraph = ParseBool(val, UseOwnTaxiGraph); break;
                        case "forceuilanguage": ForceUiLanguage = (val ?? "").Trim(); break;
                        case "disablecolliderswhilemanaged": DisableCollidersWhileManaged = ParseBool(val, DisableCollidersWhileManaged); break;
                        case "approachfloattimeout": ApproachFloatTimeout = ParseFloat(val, ApproachFloatTimeout); break;

                        case "fuelrate": FuelRate = ParseFloat(val, FuelRate); break;

                        case "rearmtimefactor": RearmTimeFactor = ParseFloat(val, RearmTimeFactor); break;
                        case "rearmtimefactorempty": RearmTimeFactorEmpty = ParseFloat(val, RearmTimeFactorEmpty); break;
                        case "servicetimescale": ServiceTimeScale = ParseFloat(val, ServiceTimeScale); break;

                        case "hangargroundcrew": HangarGroundCrew = ParseInt(val, HangarGroundCrew); break;
                        case "hangarparkslots": HangarParkSlots = ParseInt(val, HangarParkSlots); break;   // 键名 HangarParkSlots
                        case "hangarrearmtimefactor": HangarRearmTimeFactor = ParseFloat(val, HangarRearmTimeFactor); break;

                        case "autorefuelonarrival": AutoRefuelOnArrival = ParseBool(val, AutoRefuelOnArrival); break;
                        case "autolaunchonarrival": AutoLaunchOnArrival = ParseBool(val, AutoLaunchOnArrival); break;
                        case "blockroutesinlandingzone": BlockRoutesInLandingZone = ParseBool(val, BlockRoutesInLandingZone); break;

                        case "foldableloadouts": FoldableLoadouts = val; break;
                        case "allowgunonlyfold": AllowGunOnlyFold = ParseBool(val, AllowGunOnlyFold); break;
                    }
                }

                if (AutoRecallToHangar && AutoClearLandingArea)
                {
                    AutoClearLandingArea = false;
                    FlightDeckOpsDebug.Warn("FlightDeckOps: 自动回收入库与自动清空着舰区互斥 → 以自动回收入库为准（自动清空已关）");
                }

                FlightDeckOpsDebug.Info("FlightDeckOps: cfg 已加载 " + p
                    + " Enabled=" + Enabled
                    + " 出库CD=" + SpawnCooldown + "s"
                    + " 出库油=" + SpawnFuelFraction.ToString("P0")
                    + " 起飞门限=" + LaunchFuelThreshold.ToString("P0")
                    + " 降落后锁定=" + PostLandingLockdown + "s"
                    + " 接管降落=" + (TakeOverLanding ? "开" : "关")
                    + "（进场 " + ApproachStartDistance + "m / 下滑 " + ApproachGlideLength + "m@" + ApproachGlideAngle + "°）"
                    + " 加油流量=" + FuelRate + "kg/s"
                    + " 整备系数=" + RearmTimeFactor + "/" + RearmTimeFactorEmpty);
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: cfg 加载异常: " + e);
            }
        }

        /// <summary>
        /// **把当前值写回 `flightdeckops.cfg`**（主菜单管理面板的「保存设置」用，2026-12-11）。
        ///
        /// 写法是**原地更新**：保留文件里原有的注释与键顺序，只把认得的键的值换掉；
        /// 新键（本次新增的三项自动机队）如果文件里没有，就按带注释的形式追加到末尾。
        /// </summary>
        public bool Save()
        {
            try
            {
                string p = CfgPath;
                var lines = File.Exists(p)
                    ? new List<string>(File.ReadAllLines(p))
                    : new List<string>();
                var values = Snapshot();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                for (int i = 0; i < lines.Count; i++)
                {
                    string raw = lines[i] ?? "";
                    string t = raw.Trim();
                    if (t.Length == 0 || t[0] == '#' || t[0] == ';') continue;
                    int eq = t.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = t.Substring(0, eq).Trim();
                    string v;
                    if (!values.TryGetValue(key, out v)) continue;
                    lines[i] = key + "=" + v;
                    seen.Add(key);
                }

                // 缺的键补在末尾（带一行说明，方便日后手改）
                foreach (var kv in values)
                {
                    if (seen.Contains(kv.Key)) continue;
                    if (kv.Key.Equals("AutoAirWing", StringComparison.OrdinalIgnoreCase))
                        lines.Add("");
                    lines.Add(kv.Key + "=" + kv.Value);
                }

                File.WriteAllLines(p, lines.ToArray());
                FlightDeckOpsDebug.Info("FlightDeckOps: 设置已保存 → " + p);
                return true;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: 设置保存失败: " + e);
                return false;
            }
        }

        /// <summary>当前值 → cfg 键值表（键名与 <see cref="Load"/> 里解析的完全一致）。</summary>
        private Dictionary<string, string> Snapshot()
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Action<string, bool> b = (k, v) => d[k] = v ? "1" : "0";
            Action<string, float> f = (k, v) => d[k] = v.ToString("0.####", CultureInfo.InvariantCulture);
            Action<string, int> n = (k, v) => d[k] = v.ToString(CultureInfo.InvariantCulture);

            b("Enabled", Enabled);
            b("AutoAirWing", AutoAirWing);
            n("AutoAirWingPerType", AutoAirWingPerType);
            b("AutoAirWingOnDeck", AutoAirWingOnDeck);
            b("InitialParking", InitialParking);
            d["TogglePanel"] = (TogglePanelAlt ? "Alt+" : "") + (TogglePanelCtrl ? "Ctrl+" : "")
                             + (TogglePanelShift ? "Shift+" : "") + TogglePanel.ToString();
            d["ToggleSettings"] = (ToggleSettingsAlt ? "Alt+" : "") + (ToggleSettingsCtrl ? "Ctrl+" : "")
                                + (ToggleSettingsShift ? "Shift+" : "") + ToggleSettings.ToString();
            b("ChineseUi", ChineseUi);
            b("ShowProgressInPanel", ShowProgressInPanel);

            f("SpawnCooldown", SpawnCooldown);
            f("SpawnFuelFraction", SpawnFuelFraction);
            f("LaunchFuelThreshold", LaunchFuelThreshold);
            f("PostLandingLockdown", PostLandingLockdown);

            b("TakeOverLanding", TakeOverLanding);
            b("AutoClearLandingArea", AutoClearLandingArea);
            b("AutoRecallToHangar", AutoRecallToHangar);
            b("AiCarriers", AiCarriers);
            b("WaitOnPathConflict", WaitOnPathConflict);
            f("AiHangarDelay", AiHangarDelay);
            n("ApproachMaxOnRoute", ApproachMaxOnRoute);
            f("ApproachReleaseInterval", ApproachReleaseInterval);
            f("ApproachWaypointInterval", ApproachWaypointInterval);
            f("LaunchingMaxSeconds", LaunchingMaxSeconds);
            f("SpotRadiusSpread", SpotRadiusSpread);
            f("SpotRadiusFolded", SpotRadiusFolded);
            f("TrafficIntervalScale", TrafficIntervalScale);
            f("ElevatorClearDistance", ElevatorClearDistance);
            f("ApproachStartDistance", ApproachStartDistance);
            f("ApproachGlideLength", ApproachGlideLength);
            f("ApproachGlideAngle", ApproachGlideAngle);
            b("AirOpsSpeedPush", AirOpsSpeedPush);
            f("LandingTimeCompression", LandingTimeCompression);
            f("LaunchTimeCompression", LaunchTimeCompression);
            f("TouchFixMinTimeCompression", TouchFixMinTimeCompression);
            b("UseOwnTaxiGraph", UseOwnTaxiGraph);
            d["ForceUiLanguage"] = ForceUiLanguage ?? "";
            b("DisableCollidersWhileManaged", DisableCollidersWhileManaged);
            f("ApproachFloatTimeout", ApproachFloatTimeout);

            f("FuelRate", FuelRate);
            f("RearmTimeFactor", RearmTimeFactor);
            f("RearmTimeFactorEmpty", RearmTimeFactorEmpty);
            f("ServiceTimeScale", ServiceTimeScale);

            n("HangarGroundCrew", HangarGroundCrew);
            n("HangarParkSlots", HangarParkSlots);
            f("HangarRearmTimeFactor", HangarRearmTimeFactor);

            b("AutoRefuelOnArrival", AutoRefuelOnArrival);
            b("AutoLaunchOnArrival", AutoLaunchOnArrival);
            b("BlockRoutesInLandingZone", BlockRoutesInLandingZone);
            d["FoldableLoadouts"] = FoldableLoadouts ?? "";
            b("AllowGunOnlyFold", AllowGunOnlyFold);
            return d;
        }

        /// <summary>把所有字段恢复成"新配置"的默认值（主菜单面板的「恢复默认」用）。</summary>
        public void ResetToDefaults()
        {
            var def = new FlightDeckOpsConfig();
            var fs = typeof(FlightDeckOpsConfig).GetFields(BindingFlags.Public | BindingFlags.Instance);
            for (int i = 0; i < fs.Length; i++)
            {
                try { fs[i].SetValue(this, fs[i].GetValue(def)); }
                catch { /* 忽略 */ }
            }
        }

        /// <summary>该挂载名是否在可折叠白名单里。</summary>
        public bool IsFoldableName(string loadoutName)
        {
            if (string.IsNullOrEmpty(loadoutName)) return false;
            if (string.IsNullOrEmpty(FoldableLoadouts)) return false;
            foreach (string s in FoldableLoadouts.Split(','))
            {
                string t = s.Trim();
                if (t.Length == 0) continue;
                if (string.Equals(t, loadoutName, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static bool ParseBool(string s, bool def)
        {
            if (s == "1") return true;
            if (s == "0") return false;
            if (s.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
            if (s.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
            if (s.Equals("on", StringComparison.OrdinalIgnoreCase)) return true;
            if (s.Equals("off", StringComparison.OrdinalIgnoreCase)) return false;
            if (s.Equals("yes", StringComparison.OrdinalIgnoreCase)) return true;
            if (s.Equals("no", StringComparison.OrdinalIgnoreCase)) return false;
            return def;
        }

        private static float ParseFloat(string s, float def)
        {
            return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : def;
        }

        private static int ParseInt(string s, int def)
        {
            return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : def;
        }


        private static KeyCode ParseKey(string s, KeyCode def)
        {
            try
            {
                return (KeyCode)Enum.Parse(typeof(KeyCode), s, ignoreCase: true);
            }
            catch
            {
                return def;
            }
        }

        /// <summary>
        /// 解析 "Alt+F11" / "Ctrl+Shift+K" / "F11" 这类热键写法。
        /// 只有主键写失败时才保留原值；修饰键按写法覆盖（不带修饰词的写法＝无修饰键）。
        /// </summary>
        private void ParseHotkey(string s)
        {
            ParseHotkey(s, ref TogglePanel, ref TogglePanelAlt, ref TogglePanelCtrl, ref TogglePanelShift);
        }

        private static void ParseHotkey(string s, ref KeyCode key, ref bool altWanted, ref bool ctrlWanted, ref bool shiftWanted)
        {
            if (string.IsNullOrEmpty(s)) return;
            bool alt = false, ctrl = false, shift = false;
            string main = null;
            foreach (string partRaw in s.Split('+'))
            {
                string part = partRaw.Trim();
                if (part.Length == 0) continue;
                if (part.Equals("alt", StringComparison.OrdinalIgnoreCase)) { alt = true; continue; }
                if (part.Equals("ctrl", StringComparison.OrdinalIgnoreCase)
                    || part.Equals("control", StringComparison.OrdinalIgnoreCase)) { ctrl = true; continue; }
                if (part.Equals("shift", StringComparison.OrdinalIgnoreCase)) { shift = true; continue; }
                main = part;
            }
            if (main == null) return;
            KeyCode parsed = ParseKey(main, (KeyCode)0);
            if (parsed == (KeyCode)0) return;      // 主键不认识 → 整条忽略
            key = parsed;
            altWanted = alt;
            ctrlWanted = ctrl;
            shiftWanted = shift;
        }
    }
}
