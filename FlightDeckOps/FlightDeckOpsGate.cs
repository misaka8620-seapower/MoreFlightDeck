using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SeaPower;

namespace FlightDeckOpsMod
{
    /// <summary>点位在甲板作业流程里扮演的角色（飞机状态用：正在加油/整备/停放）。</summary>
    internal enum DeckOpsRole
    {
        None = 0,
        /// <summary>升降机待命区（默认所有升降机天然就是这个角色，无需标注）。</summary>
        Elevator = 1,
        /// <summary>加油区：只加油。</summary>
        Fueling = 2,
        /// <summary>整备区：改挂载。</summary>
        Rearming = 3,
        /// <summary>仅存放区：不作任何作业。</summary>
        Parking = 4,
    }

    /// <summary>
    /// 停机位的**功能位标**（可组合，互不排斥）——用户 2026-10-08 定的思路：
    /// "加油位和整备位都是停机位，只是指定了功能"，所以：
    ///   · 任何分区点**天然带 Parking**（都是停机位）；
    ///   · 再按 ini 里的 `DeckOpsRole=` 追加 Fueling / Rearming（可同时具备，例如 `Parking,Fueling,Rearming`）；
    ///   · `Elevator` 是特例（升降机待命区，不是停机位），单独一位。
    /// </summary>
    [Flags]
    internal enum DeckOpsFeature
    {
        None = 0,
        Parking = 1,
        Fueling = 2,
        Rearming = 4,
        Elevator = 8,
        /// <summary>自动分配（《自动清空着舰区》）时**优先停放**的停机位（ini `DeckOpsPreferParking=1`，
        /// 用户 2026-10-11）。它是个标记、不改变位子本身的停放/作业功能。</summary>
        PreferParking = 16,
    }

    /// <summary>
    /// 逐舰状态。**只对玩家阵营的船生效**，ini 里全部使用 More* 段名，一个原版段名都不出现：
    ///
    ///     [General]
    ///     FlightDeckOps=1               ; ← 启用词条
    ///
    ///     [MoreFlightDeck]              ; 原版 [FlightDeck] 的完整替代（键名照旧）
    ///     NumberOfElevators=2
    ///     NumberOfLaunchPoints=7
    ///     NumberOfRecoveryPoints=3
    ///     NumberOfTaxiPoints=3
    ///     NumberOfTaxiPaths=14
    ///     LaunchDelay=5
    ///     SpawnInterval=30              ; 出库 CD
    ///     ForwardsTaxiVelocity=15
    ///     ... （原版键照抄）
    ///     LaunchFuelThreshold=0.15      ; 以下为 mod 专属键（原版会忽略）
    ///     PostLandingLockdown=120
    ///     FuelRate=800
    ///     RearmTimeFactor=0.55
    ///     RearmTimeFactorEmpty=0.30
    ///     ApproachMaxOnRoute=4          ; 降落航线上最多同时几架（不写=用 cfg；0=不限制）
    ///
    ///     [MoreElevator1]               ; 对应原版 [Elevator1]，键名照旧
    ///     [MoreLaunchPoint1]            ; 对应原版 [LaunchPoint1]
    ///     [MoreRecoveryPoint1]          ; 对应原版 [RecoveryPoint1]
    ///     [MoreTaxiPoint1]              ; 对应原版 [TaxiPoint1] —— **停机位/存放位**
    ///     DeckOpsRole=Parking           ; 声明这是存放位（分区点）。Elevator=升降机待命（特例）
    ///     DeckOpsFueling=1              ; ★ 单独给它"加油"功能（与整备**互不排斥**）
    ///     DeckOpsRearming=1             ; ★ 单独给它"整备"功能
    ///     ;（旧写法 DeckOpsRole=Fueling / Fueling,Rearming / Servicing 仍兼容）
    ///     [MoreTaxiPath12]              ; 对应原版 [TaxiPath12]，From/To 写目标段名（Elevator1/TaxiPoint1/...）
    ///
    /// 段名搬运由 DeckOpsIniInject 在"原版创建飞行甲板组件之前"完成。
    /// </summary>
    internal sealed class DeckOpsProfile
    {
        /// <summary>该舰是否启用了本 mod。</summary>
        public bool Enabled;

        /// <summary>词条原文，便于日志回显。</summary>
        public string RawToken = "";

        /// <summary>段名 → 角色（段名是原版名，如 TaxiPoint1）。</summary>
        /// <summary>存放位（TaxiPointN）→ 关联的升降机段名（读 AssociatedElevators）。</summary>
        public readonly Dictionary<string, List<string>> SpotElevators =
            new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>段名（运行时段名 TaxiPointN）→ 功能位标（可组合）。</summary>
        public readonly Dictionary<string, DeckOpsFeature> Features =
            new Dictionary<string, DeckOpsFeature>(StringComparer.OrdinalIgnoreCase);

        /// <summary>按声明顺序排列的各区段名。</summary>
        public readonly List<string> FuelingPoints = new List<string>();
        public readonly List<string> RearmingPoints = new List<string>();
        public readonly List<string> ParkingPoints = new List<string>();
        /// <summary>显式标注为升降机待命区的段名（一般不写，留空即"全部升降机"）。</summary>
        public readonly List<string> ElevatorPoints = new List<string>();

        /// <summary>该舰的甲板系统，便于反向查找。</summary>
        public FlightDeck Deck;

        /// <summary>该舰的原版起飞节流是否被出库 CD 抬高过。</summary>
        public bool SpawnIntervalPatched;
        public float OriginalSpawnInterval = -1f;

        // ---- [MoreFlightDeck] 逐舰覆盖（-1 = 用 cfg） ----
        public float SpawnCooldown = -1f;
        public float LaunchFuelThreshold = -1f;
        public float PostLandingLockdown = -1f;
        public float FuelRate = -1f;
        public float RearmTimeFactor = -1f;
        public float RearmTimeFactorEmpty = -1f;
        /// <summary>机库地勤上限（&lt;0 = 用 cfg；0 = 不改原版值）。</summary>
        public int HangarGroundCrew = -1;
        /// <summary>机库存放位上限（&lt;0 = 用 cfg；0 = 不改原版值）。</summary>
        public int HangarParkSlots = -1;
        /// <summary>机库内整备时间系数（&lt;0 = 用 cfg）。</summary>
        public float HangarRearmTimeFactor = -1f;
        /// <summary>**降落航线上最多同时几架**（&lt;0 = 用 cfg；0 = 不限制，照原版）。
        /// 用户 2026-10-13："让降落航线上最大数量可单舰 ini 定义"。</summary>
        public int ApproachMaxOnRoute = -1;

        /// <summary>**两次放行进降落航线的最小间隔（秒）**（&lt;0 = 用 cfg；≤0 = 不限间隔）。
        /// 词条 `ApproachReleaseInterval=`，全局那份在 `flightdeckops.cfg`。</summary>
        public float ApproachReleaseInterval = -1f;

        /// <summary>**"起飞"状态最多显示多少秒**（&lt;0 = 用 cfg；≤0 = 不设上限）。
        /// 词条 `LaunchingMaxSeconds=`，全局那份在 `flightdeckops.cfg`（用户 2026-10-16）。</summary>
        public float LaunchingMaxSeconds = -1f;

        /// <summary>段名 → 与它**互斥**的段名列表（ini `DeckOpsBlocks=LaunchPoint3,RecoveryPoint1,…`）。
        /// 写法照原版的 `BlocksLaunchPoints` 那套，但 mod 这边**双向**生效：任意一端被占，另一端都不可用。</summary>
        public readonly Dictionary<string, List<string>> Blocks =
            new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>这个段名挡住了哪些段名（永不为 null）。</summary>
        public List<string> BlocksOf(string sectionName)
        {
            if (string.IsNullOrEmpty(sectionName)) return EmptyBlocks;
            List<string> l;
            return Blocks.TryGetValue(sectionName, out l) && l != null ? l : EmptyBlocks;
        }
        private static readonly List<string> EmptyBlocks = new List<string>();

        /// <summary>段名 → **整备互斥**的段名列表（ini `DeckOpsServiceBlocks=TaxiPoint7,…`，双向）。
        ///
        /// ⚠ 与 <see cref="Blocks"/>（**占用互斥**：不能同时占用，会挡摆机/挡降落/挡进入）是**两个参数**
        /// （用户 2026-10-16："你为什么把整备互斥和互斥写一个参数？现在提前生成会被影响！"）：
        /// 这一份**只影响"能不能开始整备"**（`DeckOpsZones.ServicingBlocker`）——
        /// 不挡提前整备/初始停放摆机、不挡降落候选、不挡进出位。
        /// 老的 `DeckOpsBlocks` 写法仍按旧语义参与整备互斥（见 `ServicingBlocker`），不改老舰 ini 的行为。</summary>
        public readonly Dictionary<string, List<string>> ServiceBlocks =
            new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>这个段名整备时与哪些段名互斥（永不为 null）。</summary>
        public List<string> ServiceBlocksOf(string sectionName)
        {
            if (string.IsNullOrEmpty(sectionName)) return EmptyBlocks;
            List<string> l;
            return ServiceBlocks.TryGetValue(sectionName, out l) && l != null ? l : EmptyBlocks;
        }

        /// <summary>段名 → 该位子**被占用**时要禁用的**舰船武器系统**段名列表
        /// （ini `DeckOpsDisableWeapons=WeaponSystem1,WeaponSystem2`）。
        /// 判据＝"停着或正要去"（`DeckOpsZones.SpotClaimedBy`）；占用时把这些系统的 `_isOffline` 置真
        /// （原版禁用武器系统用的就是它，见 `Trigger` 的 Enable/Disable Weapon Systems），位子空了再恢复。
        /// 用户 2026-10-12："能为停机位标记被占用时，禁用某个武器系统，比如 WeaponSystem1"。</summary>
        public readonly Dictionary<string, List<string>> DisableWeapons =
            new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>这个段名被占用时要禁用的武器系统段名（永不为 null）。</summary>
        public List<string> DisableWeaponsOf(string sectionName)
        {
            if (string.IsNullOrEmpty(sectionName)) return EmptyBlocks;
            List<string> l;
            return DisableWeapons.TryGetValue(sectionName, out l) && l != null ? l : EmptyBlocks;
        }

        /// <summary>段名 → **单向**挡住它路线的段名（ini `DeckOpsBlockedBy=TaxiPoint3,LaunchPoint1`）。
        /// 对方有飞机时：这个位子上的飞机**出不去**，别人也**不能把它当目标**（到了也出不来）。
        /// 与 `Blocks` 的"双向互斥"不同，这是单向的（用户 2026-10-11："比如 P1 被 P2 挡住了路线，但是并没有重叠"）。</summary>
        public readonly Dictionary<string, List<string>> BlockedBy =
            new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// **原版甲板区**（舰船 ini 的 `[FlightDeck] NumberOfDeckZones` + `[DeckZoneN]`，见 `DeckZone`）。
        ///
        /// ⚠ 原版运行期**没有任何系统读它** —— `DeckZoneIni.Load` 在游戏里一个调用者都没有（只有甲板布局
        /// 编辑器在读写/烘焙它）。mod 拿它当现成的"多边形区域"用：**正在降落的那架飞机，它的降落点落在哪个
        /// 区里，那个区就要净空**（用户 2026-10-11："当有飞机降落时，拒绝所有路径会进入 Recovery 1 rollout
        /// 的移动指令"），见 <see cref="DeckOpsClearZone"/>。不用写死任何区名。
        /// </summary>
        public readonly List<DeckZone> DeckZones = new List<DeckZone>();
        /// <summary>甲板区读过没有（读不到也记一笔，免得反复重读）。</summary>
        public bool DeckZonesLoaded;

        /// <summary>
        /// **起飞待位点**：待位滑行点段名（`TaxiPointN`）→ 它绑定的起飞位段名列表
        /// （ini 写在滑行点段里：`DeckOpsLaunchHold=1` + `DeckOpsHoldForLaunchPoints=1,2`）。
        /// 起飞位不够时，排队的飞机先滑到这些点等，前机起飞后再进入绑定的起飞位。
        /// </summary>
        public readonly Dictionary<string, List<string>> LaunchHolds =
            new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>这个待位点绑定的起飞位段名（永不为 null）。</summary>
        public List<string> LaunchHoldsOf(string holdSection)
        {
            if (string.IsNullOrEmpty(holdSection)) return EmptyBlocks;
            List<string> l;
            return LaunchHolds.TryGetValue(holdSection, out l) && l != null ? l : EmptyBlocks;
        }

        /// <summary>这个段名被哪些段名挡住路线（永不为 null）。</summary>
        public List<string> BlockedByOf(string sectionName)
        {
            if (string.IsNullOrEmpty(sectionName)) return EmptyBlocks;
            List<string> l;
            return BlockedBy.TryGetValue(sectionName, out l) && l != null ? l : EmptyBlocks;
        }

        public bool HasAnyZone =>
            FuelingPoints.Count > 0 || RearmingPoints.Count > 0 || ParkingPoints.Count > 0;

        public List<string> PointsOf(DeckOpsRole role)
        {
            switch (role)
            {
                case DeckOpsRole.Fueling: return FuelingPoints;
                case DeckOpsRole.Rearming: return RearmingPoints;
                case DeckOpsRole.Parking: return ParkingPoints;
                case DeckOpsRole.Elevator: return ElevatorPoints;
                default: return null;
            }
        }

        /// <summary>这个停机位有没有某项功能。</summary>
        public bool Has(string sectionName, DeckOpsFeature f)
        {
            if (string.IsNullOrEmpty(sectionName)) return false;
            return (FeatureOf(sectionName) & f) != 0;
        }

        /// <summary>取停机位的功能位标（没登记过就是 None）。</summary>
        public DeckOpsFeature FeatureOf(string sectionName)
        {
            if (string.IsNullOrEmpty(sectionName)) return DeckOpsFeature.None;
            return Features.TryGetValue(sectionName, out var f) ? f : DeckOpsFeature.None;
        }

        /// <summary>
        /// 显示用：把位标翻成文字。
        /// ★ 它**嵌在会显示到面板状态栏的消息里**（`MsgOpDispatchSec` 的 "（${Ft}）"）⇒ 必须走 ini。
        /// </summary>
        public static string FeatureText(DeckOpsFeature f)
        {
            if (f == DeckOpsFeature.None) return DeckOpsUiText.T("FtNone", "无", "none");
            var parts = new List<string>();
            if ((f & DeckOpsFeature.Parking) != 0) parts.Add(DeckOpsUiText.T("FtParking", "存放", "parking"));
            if ((f & DeckOpsFeature.Fueling) != 0) parts.Add(DeckOpsUiText.T("FtFueling", "加油", "fuel"));
            if ((f & DeckOpsFeature.Rearming) != 0) parts.Add(DeckOpsUiText.T("FtRearming", "整备", "rearm"));
            if ((f & DeckOpsFeature.Elevator) != 0) parts.Add(DeckOpsUiText.T("FtElevator", "升降机待命", "elevator standby"));
            if ((f & DeckOpsFeature.PreferParking) != 0) parts.Add(DeckOpsUiText.T("FtPreferParking", "优先停放", "prefer parking"));
            return string.Join("+", parts);
        }
    }

    /// <summary>
    /// 逐舰状态表。Harmony 不能给 FlightDeck 加字段，故用 ConditionalWeakTable 旁挂
    /// （键是弱引用，舰船销毁后自动回收，无需手动清理）。
    /// </summary>
    internal static class DeckOpsRegistry
    {
        private static readonly ConditionalWeakTable<FlightDeck, DeckOpsProfile> Table =
            new ConditionalWeakTable<FlightDeck, DeckOpsProfile>();

        public static bool TryGet(FlightDeck deck, out DeckOpsProfile profile)
        {
            if (deck == null) { profile = null; return false; }
            return Table.TryGetValue(deck, out profile);
        }

        /// <summary>该舰是否启用了本 mod（全局开关 + 逐舰词条都满足）。</summary>
        public static bool IsEnabled(FlightDeck deck)
        {
            var cfg = FlightDeckOpsConfig.Loaded;
            if (cfg == null || !cfg.Enabled) return false;
            return TryGet(deck, out var p) && p.Enabled;
        }

        /// <summary>该段名在这条甲板上的**功能位标**（可组合）。</summary>
        public static DeckOpsFeature FeatureOf(FlightDeck deck, string sectionName)
        {
            if (string.IsNullOrEmpty(sectionName)) return DeckOpsFeature.None;
            if (!TryGet(deck, out var p)) return DeckOpsFeature.None;
            return p.FeatureOf(sectionName);
        }

        /// <summary>兼容旧调用：把位标折成"主角色"（显示用）。</summary>
        public static DeckOpsRole RoleOf(FlightDeck deck, string sectionName)
        {
            var f = FeatureOf(deck, sectionName);
            if ((f & DeckOpsFeature.Elevator) != 0) return DeckOpsRole.Elevator;
            if ((f & DeckOpsFeature.Rearming) != 0) return DeckOpsRole.Rearming;
            if ((f & DeckOpsFeature.Fueling) != 0) return DeckOpsRole.Fueling;
            if ((f & DeckOpsFeature.Parking) != 0) return DeckOpsRole.Parking;
            return DeckOpsRole.None;
        }

        public static DeckOpsProfile GetOrCreate(FlightDeck deck)
        {
            if (Table.TryGetValue(deck, out var p)) return p;
            p = new DeckOpsProfile { Deck = deck };
            Table.Add(deck, p);
            return p;
        }
    }

    /// <summary>
    /// 在 FlightDeck.LoadFromInI 之后贴角色标签 + 应用逐舰参数。
    /// 段注入已在更早的 ObjectBaseLoader.loadFlightDeckSystems 前完成（见 DeckOpsIniInject），
    /// 所以这里看到的 deck 已经是按 [MoreFlightDeck*] 建好的原版对象图。
    /// </summary>
    [HarmonyPatch(typeof(FlightDeck), nameof(FlightDeck.LoadFromInI))]
    internal static class FlightDeckOps_GatePatch
    {
        private const string GeneralSection = "General";
        private const string ClassicSection = "FlightDeck";
        private const string TokenKey = "FlightDeckOps";
        private const string ModSection = "MoreFlightDeck";

        [HarmonyPostfix]
        private static void Postfix(FlightDeck __instance, IniHandler ini, ObjectBaseParameters obp)
        {
            try
            {
                if (__instance == null || ini == null) return;

                string token = ReadToken(ini);
                if (string.IsNullOrEmpty(token))
                {
                    // 没词条 → 原版行为（这行一定要进日志：用户报"完全没接管"时，先看这行在不在）
                    string fn = "";
                    try { fn = ini.getFileName(); } catch { }
                    FlightDeckOpsDebug.Info("FlightDeckOps: 甲板 [" + fn + "] 没有 ["
                        + GeneralSection + "]" + TokenKey + " 词条 → 这艘船走原版行为");
                    return;
                }

                if (!DeckOpsIniInject.IsSupportedVessel(__instance._baseObject))
                {
                    FlightDeckOpsDebug.Diag("FlightDeckOps: 该船不在 mod 管辖范围（非玩家且未允许 AI / 中立），忽略词条（"
                        + SafeName(__instance) + "）");
                    return;
                }

                var profile = DeckOpsRegistry.GetOrCreate(__instance);
                profile.Enabled = true;
                profile.RawToken = token;

                // **初始停放**（用户 2026-10-15）：航母"生成"这一刻登记一次，等甲板就绪后再看
                // 任务有没有带提前整备飞机 —— 没带就按 `DeckOpsInitialSpot=` 摆战斗机/预警机。
                DeckOpsInitialParking.Register(__instance);

                // **未提前准备机队时自动生成飞机**（2026-12-11）：登记一次，等甲板就绪后
                // 若机队完全为空就按机型补库存（可选直接摆上甲板）。
                DeckOpsAutoAirWing.Register(__instance);

                ReadTuning(ini, profile);
                ScanRoles(ini, profile);
                ScanLaunchMutex(ini, profile);   // 起飞位段里的互斥（见该方法说明）
                ScanLaunchHolds(ini, profile);   // 起飞待位点（`DeckOpsLaunchHold=1` + `DeckOpsHoldForLaunchPoints=`）
                ScanPointDefaults(ini, __instance);   // 起降位默认开关（`DeckOpsDefaultState=Off`）
                ScanDeckZones(ini, profile);

                ApplySpawnCooldown(__instance, profile);
                ApplyHangarCaps(__instance, profile);

                // 登记进"占用时禁用武器系统"的巡检名单（见 DeckOpsWeaponLock）
                DeckOpsWeaponLock.Register(__instance);

                FlightDeckOpsDebug.Info("FlightDeckOps: 玩家舰船启用甲板机制 mod，词条=\"" + token
                    + "\" 加油区=" + profile.FuelingPoints.Count
                    + " 整备区=" + profile.RearmingPoints.Count
                    + " 存放区=" + profile.ParkingPoints.Count
                    + " 位置=[" + DumpFeatures(profile) + "]"
                    + " 升降机=" + __instance._elevators.Count
                    + "（多架停位：" + DeckOpsElevatorSlots.Dump(__instance) + "）"
                    + " 起飞位=" + __instance._launchPoints.Count
                    + " 滑行路=" + __instance._taxiPaths.Count
                    + "（" + SafeName(__instance) + "）");
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: Gate 词条解析异常: " + e);
            }
        }

        /// <summary>启用词条：[General] FlightDeckOps=...（写任意非空值即启用）。</summary>
        private static string ReadToken(IniHandler ini)
        {
            try
            {
                if (!ini.doesSectionExist(GeneralSection)) return null;
                if (!ini.doesKeyExist(GeneralSection, TokenKey)) return null;
                string v = ini.readValue(GeneralSection, TokenKey, "");
                return string.IsNullOrEmpty(v) ? null : v.Trim();
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 读逐舰参数（缺省 -1 = 用 cfg 的全局回退值）。
        /// **查两处**：先 `[MoreFlightDeck]`，没有再查原版段 `[FlightDeck]`——
        /// 这样"甲板配置写在 More* 段"和"直接用原版段名改舰船 ini"两种做法都能定义逐舰参数
        /// （浏览器编辑器的默认导出就是原版段名）。
        /// </summary>
        private static void ReadTuning(IniHandler ini, DeckOpsProfile profile)
        {
            profile.SpawnCooldown = ReadTuningFloat(ini, "SpawnCooldown", -1f);
            profile.LaunchFuelThreshold = ReadTuningFloat(ini, "LaunchFuelThreshold", -1f);
            profile.PostLandingLockdown = ReadTuningFloat(ini, "PostLandingLockdown", -1f);
            profile.FuelRate = ReadTuningFloat(ini, "FuelRate", -1f);
            profile.RearmTimeFactor = ReadTuningFloat(ini, "RearmTimeFactor", -1f);
            profile.RearmTimeFactorEmpty = ReadTuningFloat(ini, "RearmTimeFactorEmpty", -1f);
            profile.HangarGroundCrew = ReadTuningInt(ini, "HangarGroundCrew", -1);
            profile.HangarParkSlots = ReadTuningInt(ini, "HangarParkSlots", -1);
            profile.HangarRearmTimeFactor = ReadTuningFloat(ini, "HangarRearmTimeFactor", -1f);
            profile.ApproachMaxOnRoute = ReadTuningInt(ini, "ApproachMaxOnRoute", -1);
            profile.ApproachReleaseInterval = ReadTuningFloat(ini, "ApproachReleaseInterval", -1f);
            profile.LaunchingMaxSeconds = ReadTuningFloat(ini, "LaunchingMaxSeconds", -1f);
        }

        /// <summary>[MoreFlightDeck] → [FlightDeck] 两段依次查一个 float 键。</summary>
        private static float ReadTuningFloat(IniHandler ini, string key, float def)
        {
            try
            {
                if (ini.doesSectionExist(ModSection) && ini.doesKeyExist(ModSection, key))
                {
                    return ini.readValue(ModSection, key, def);
                }
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 读 [" + ModSection + "] " + key + " 异常: " + e.Message);
            }
            try
            {
                if (ini.doesSectionExist(ClassicSection) && ini.doesKeyExist(ClassicSection, key))
                {
                    return ini.readValue(ClassicSection, key, def);
                }
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 读 [" + ClassicSection + "] " + key + " 异常: " + e.Message);
            }
            return def;
        }

        /// <summary>
        /// **机库上限**（用户 2026-10-12："mod 限制机库内地勤数量为 4 个，存放位置为 8 个"）：
        /// 把原版 `FlightDeck.GroundCrewCount` / `DeckParkSlots` 直接压到 mod 的值。
        /// 这两个量是原版 `PendingLaunchTask` 那套"整备准备"的门槛 —— 整备倒计时按
        /// `AssignedGroundCrew`（受 `GroundCrewCount` 限制）加速，存放位按 `DeckParkSlots` 分配。
        /// 逐舰 ini（[MoreFlightDeck]/[FlightDeck]）能覆盖；写 0 表示"不动原版值"。
        /// </summary>
        private static void ApplyHangarCaps(FlightDeck deck, DeckOpsProfile p)
        {
            try
            {
                // **AI 船不吃这两个上限**（用户 2026-10-13 的 AI 接入）：`GroundCrewCount` /
                // `DeckParkSlots` 是原版 `PendingLaunchTask` 用来卡"一次能备几架"的闸门
                // （`UpdateAssignedDeckSpots` / `UpdateAssignedGroundCrew`），把 AI 航母压到 4/8
                // 会让它一次只能排几架 —— 那是给玩家机库页用的限制，不该套在 AI 头上。
                if (DeckOpsAi.IsAiVessel(deck != null ? deck._baseObject : null))
                {
                    FlightDeckOpsDebug.Diag("FlightDeckOps: AI 船不做机库上限（地勤/存放位保持原版）");
                    return;
                }

                var cfg = FlightDeckOpsConfig.Loaded;
                int crew = p.HangarGroundCrew >= 0 ? p.HangarGroundCrew : (cfg != null ? cfg.HangarGroundCrew : 4);
                int slots = p.HangarParkSlots >= 0 ? p.HangarParkSlots : (cfg != null ? cfg.HangarParkSlots : 8);
                if (crew > 0) deck.GroundCrewCount = crew;
                if (slots > 0) deck.DeckParkSlots = slots;
                FlightDeckOpsDebug.Info("FlightDeckOps: 机库上限 地勤=" + deck.GroundCrewCount
                    + "（原版默认 16） 存放位=" + deck.DeckParkSlots
                    + "（原版默认 32） 整备系数=" + (p.HangarRearmTimeFactor >= 0f ? p.HangarRearmTimeFactor
                        : (cfg != null ? cfg.HangarRearmTimeFactor : 1.2f)));
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 应用机库上限异常: " + e.Message);
            }
        }

        /// <summary>[MoreFlightDeck] → [FlightDeck] 两段依次查一个 int 键（与 ReadTuningFloat 同规矩）。</summary>
        private static int ReadTuningInt(IniHandler ini, string key, int def)
        {
            try
            {
                if (ini.doesSectionExist(ModSection) && ini.doesKeyExist(ModSection, key))
                    return ini.readValue(ModSection, key, def);
            }
            catch { /* 忽略 */ }
            try
            {
                if (ini.doesSectionExist(ClassicSection) && ini.doesKeyExist(ClassicSection, key))
                    return ini.readValue(ClassicSection, key, def);
            }
            catch { /* 忽略 */ }
            return def;
        }

        /// <summary>逐舰键所在的源段：优先 [MoreFlightDeck]，否则原版 [FlightDeck]。</summary>
        private static string TuningSection(IniHandler ini)
        {
            try { if (ini.doesSectionExist(ModSection)) return ModSection; } catch { }
            return ClassicSection;
        }

        /// <summary>启动日志用：列出各停机位及其功能。</summary>
        private static string DumpFeatures(DeckOpsProfile p)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var kv in p.ParkingPoints)
            {
                if (sb.Length > 0) sb.Append(", ");
                sb.Append(kv).Append("=").Append(DeckOpsProfile.FeatureText(p.FeatureOf(kv)));
            }
            foreach (var kv in p.ElevatorPoints)
            {
                if (sb.Length > 0) sb.Append(", ");
                sb.Append(kv).Append("=升降机待命");
            }
            return sb.ToString();
        }

        /// <summary>ini 里的布尔值：1/true/on/yes 都算真。</summary>
        private static bool Truthy(string v)
        {
            if (string.IsNullOrWhiteSpace(v)) return false;
            v = v.Trim();
            return v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase)
                || v.Equals("on", StringComparison.OrdinalIgnoreCase)
                || v.Equals("yes", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>解析 DeckOpsRole 的逗号组合 → 功能位标（Parking 隐含；Elevator 特例）。</summary>
        private static DeckOpsFeature ParseFeatures(IniHandler ini, string src, string raw)
        {
            var feat = DeckOpsFeature.None;
            // ① **独立开关**（推荐写法，和"存放位"分开设）：
            //     DeckOpsFueling=1 / DeckOpsRearming=1
            if (Truthy(DeckOpsIni.ReadKey(ini, src, "DeckOpsFueling", ""))) feat |= DeckOpsFeature.Fueling;
            if (Truthy(DeckOpsIni.ReadKey(ini, src, "DeckOpsRearming", ""))) feat |= DeckOpsFeature.Rearming;
            // ③ 《自动清空着舰区》的**优先停放**标记（用户 2026-10-11）：自动派位时先挑这些位子
            if (Truthy(DeckOpsIni.ReadKey(ini, src, "DeckOpsPreferParking", ""))) feat |= DeckOpsFeature.PreferParking;
            // ② 旧的 DeckOpsRole= 写法（单值或逗号组合）依旧认
            foreach (string partRaw in (raw ?? "").Split(','))
            {
                string part = partRaw.Trim().ToLowerInvariant();
                if (part.Length == 0) continue;
                switch (part)
                {
                    case "elevator": feat |= DeckOpsFeature.Elevator; break;
                    case "fueling":
                    case "fuel": feat |= DeckOpsFeature.Fueling; break;
                    case "rearming":
                    case "servicing": feat |= DeckOpsFeature.Rearming; break;     // servicing = 旧词条
                    case "parking":
                    case "staging":
                    case "none": feat |= DeckOpsFeature.Parking; break;          // staging = 旧词条
                    default:
                        FlightDeckOpsDebug.Diag("FlightDeckOps: [" + src + "] DeckOpsRole 里有未认识的词 \"" + part + "\"，已忽略");
                        break;
                }
            }
            if (feat == DeckOpsFeature.None) return DeckOpsFeature.None;   // 完全没有标注 → 不是分区点
            // 只要不是"纯升降机待命"，就天然带停机位（用户：加油位/整备位都是停机位）
            feat = ((feat & DeckOpsFeature.Elevator) != 0 && feat == DeckOpsFeature.Elevator)
                 ? DeckOpsFeature.Elevator
                 : (feat | DeckOpsFeature.Parking);
            return feat;
        }

        /// <summary>
        /// 读原版甲板区（`DeckZoneIni.Load`）—— 原版运行期没人读它，mod 拿它当"降落区"的多边形（见
        /// <see cref="DeckOpsClearZone"/>）。读不到就空着（净空判据自然失效，不影响别的功能）。
        /// </summary>
        private static void ScanDeckZones(IniHandler ini, DeckOpsProfile profile)
        {
            if (profile.DeckZonesLoaded) return;
            profile.DeckZonesLoaded = true;
            try
            {
                var zs = DeckZoneIni.Load(ini);
                if (zs != null && zs.Count > 0) profile.DeckZones.AddRange(zs);
                if (profile.DeckZones.Count > 0)
                {
                    var parts = new List<string>();
                    for (int i = 0; i < profile.DeckZones.Count; i++)
                    {
                        var z = profile.DeckZones[i];
                        parts.Add(z.Type + ":" + z.DisplayName + "(" + z.Points.Count + "点)");
                    }
                    FlightDeckOpsDebug.Info("FlightDeckOps: 甲板区 " + profile.DeckZones.Count + " 个 —— "
                        + string.Join("，", parts.ToArray()));
                }
                else FlightDeckOpsDebug.Diag("FlightDeckOps: 该舰没写甲板区（NumberOfDeckZones=0）");
                DeckOpsClearZone.SelfTest(profile.Deck);   // 自检：每个降落点落在哪个区（诊断用）
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 读甲板区异常（忽略）: " + e.Message);
            }
        }

        /// <summary>
        /// 扫描滑行点的 DeckOpsRole（读**源段**，不依赖注入是否成功）。
        /// 源段优先 [MoreTaxiPointN]，没有就认原版 [TaxiPointN]（浏览器编辑器导出的就是后者）；
        /// 角色字典的键一律用**原版段名**（TaxiPointN），因为运行时 deck._taxiPoints 里的段名就是这个。
        /// </summary>
        /// <summary>
        /// **起飞位**段里也能写占用互斥（用户 2026-10-12："当存放位设起飞位为互斥时，
        /// 起飞位不能在该存放位被占用时打开……我说的仅仅是起飞位"）。
        ///
        /// `ScanRoles` 只扫 `TaxiPointN`，所以写在 `[LaunchPointN]` 段里的 `DeckOpsBlocks` **没人读**，
        /// "从起飞位一侧标互斥"就完全失效。这里把起飞位段的这一个键补读进来（其余点位类型不动）。
        /// </summary>
        private static void ScanLaunchMutex(IniHandler ini, DeckOpsProfile profile)
        {
            // 同 `ScanRoles`：`TuningSection` 只要 `[MoreFlightDeck]` 存在就返回它，
            // 那个段里没写这个键时会读到 0 ⇒ 起飞位互斥表整张丢掉。改走两段依次查。
            int count = ReadTuningInt(ini, "NumberOfLaunchPoints", 0);
            if (count <= 0) return;
            for (int i = 1; i <= count; i++)
            {
                string dst = "LaunchPoint" + i;
                string src = "MoreLaunchPoint" + i;
                try
                {
                    if (!ini.doesSectionExist(src)) src = dst;      // 原版段名风格
                    if (!ini.doesSectionExist(src)) continue;
                    string blk = DeckOpsIni.ReadKey(ini, src, "DeckOpsBlocks", "");
                    if (string.IsNullOrEmpty(blk)) continue;
                    var lst = new List<string>();
                    foreach (string b in blk.Split(new[] { ',', '，', ';', '；', ' ', '\t' },
                                                   StringSplitOptions.RemoveEmptyEntries))
                    { string t = b.Trim(); if (t.Length > 0) lst.Add(t); }
                    if (lst.Count > 0) profile.Blocks[dst] = lst;
                }
                catch { /* 忽略 */ }
            }
        }

        /// <summary>
        /// **起飞待位点**（用户 2026-10-17）：滑行点段里写
        /// <code>
        /// DeckOpsLaunchHold=1
        /// DeckOpsHoldForLaunchPoints=1,2     ; 绑定的起飞位（编号或 LaunchPointN 段名都认）
        /// </code>
        /// 起飞位不够时，排队的飞机先滑到这里等；绑定的起飞位空出来后自动进入
        /// （见 `DeckOpsZones.SendToLaunchHold` / `TickLaunchQueue`）。
        ///
        /// **不进 `ScanRoles`**：待位点只是滑行图上的一个普通点，不是存放位/整备位 ——
        /// 否则 `DeckOpsRole` 那套会给它自动补 `Parking`，凭空多出一个停机位。
        /// </summary>
        private static void ScanLaunchHolds(IniHandler ini, DeckOpsProfile profile)
        {
            int count = ReadTuningInt(ini, "NumberOfTaxiPoints", 0);
            var names = new List<string>();
            for (int i = 1; i <= count; i++)
            {
                string dst = "TaxiPoint" + i;
                string src = "More" + dst;
                try
                {
                    if (!ini.doesSectionExist(src)) src = dst;
                    if (!ini.doesSectionExist(src)) continue;
                    string flag = DeckOpsIni.ReadKey(ini, src, "DeckOpsLaunchHold", "");
                    string binds = DeckOpsIni.ReadKey(ini, src, "DeckOpsHoldForLaunchPoints", "");
                    if (!IsOnValue(flag) && string.IsNullOrWhiteSpace(binds)) continue;

                    var list = new List<string>();
                    if (!string.IsNullOrWhiteSpace(binds))
                    {
                        foreach (string t in binds.Split(new[] { ',', '，', ';', '；', ' ', '\t' },
                                                        StringSplitOptions.RemoveEmptyEntries))
                        {
                            string s = t.Trim();
                            if (s.Length == 0) continue;
                            int idx;
                            if (int.TryParse(s, out idx))
                            {
                                if (idx > 0 && !list.Contains("LaunchPoint" + idx)) list.Add("LaunchPoint" + idx);
                            }
                            else if (s.StartsWith("LaunchPoint", StringComparison.OrdinalIgnoreCase)
                                     && !list.Contains(s)) list.Add(s);
                        }
                    }
                    if (list.Count == 0)
                    {
                        FlightDeckOpsDebug.Diag("FlightDeckOps: [待位点] " + dst
                            + " 标了 DeckOpsLaunchHold 但没绑定起飞位（DeckOpsHoldForLaunchPoints）→ 忽略");
                        continue;
                    }
                    profile.LaunchHolds[dst] = list;
                    names.Add(dst + "→" + string.Join("+", list.ToArray()));
                }
                catch { /* 忽略 */ }
            }
            if (names.Count > 0)
                FlightDeckOpsDebug.Info("FlightDeckOps: 起飞待位点 " + names.Count + " 个 —— "
                    + string.Join("，", names.ToArray()));
        }

        /// <summary>`=1/on/true/yes/开/是` 都算"开"（空 = 关）。</summary>
        private static bool IsOnValue(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string v = raw.Trim();
            return v == "1" || v == "开" || v == "是" || v == "启用"
                || v.Equals("on", StringComparison.OrdinalIgnoreCase)
                || v.Equals("true", StringComparison.OrdinalIgnoreCase)
                || v.Equals("yes", StringComparison.OrdinalIgnoreCase)
                || v.Equals("enable", StringComparison.OrdinalIgnoreCase)
                || v.Equals("enabled", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// **起降位默认状态**（用户 2026-10-17）：`[MoreLaunchPointN]` / `[MoreRecoveryPointN]`
        /// （或原版段名）里写 `DeckOpsDefaultState=Off`，这艘船一生成该点位就是"关"的；
        /// 不写 / `On` = 开。浏览器编辑器里就是点位属性面板上的"默认开启"勾选。
        ///
        /// 只是**初始值**：运行时舰船面板上的开/关照旧能改（<see cref="DeckOpsPointToggle"/>），
        /// 提前整备之类的自动关闭也仍在这之上叠加。每次 `LoadFromInI` 都先清空再按 ini 重来
        /// （读档/重新生成时状态跟 ini 走）。
        /// </summary>
        private static void ScanPointDefaults(IniHandler ini, FlightDeck deck)
        {
            if (deck == null) return;
            DeckOpsPointToggle.ResetAll(deck);
            int offCount = 0;
            var offNames = new List<string>();
            for (int kind = 0; kind < 2; kind++)
            {
                string type = kind == 0 ? "LaunchPoint" : "RecoveryPoint";
                string countKey = kind == 0 ? "NumberOfLaunchPoints" : "NumberOfRecoveryPoints";
                int count = ReadTuningInt(ini, countKey, 0);
                for (int i = 1; i <= count; i++)
                {
                    string dst = type + i;
                    string src = "More" + dst;
                    try
                    {
                        if (!ini.doesSectionExist(src)) src = dst;      // 原版段名风格
                        if (!ini.doesSectionExist(src)) continue;
                        string raw = DeckOpsIni.ReadKey(ini, src, "DeckOpsDefaultState", "");
                        if (!IsOffValue(raw)) continue;
                        DeckOpsPointToggle.SetEnabled(deck, dst, false);
                        offCount++;
                        offNames.Add(dst);
                    }
                    catch { /* 忽略 */ }
                }
            }
            if (offCount > 0)
                FlightDeckOpsDebug.Info("FlightDeckOps: 起降位默认关闭 " + offCount + " 个 —— "
                    + string.Join("，", offNames.ToArray()));
        }

        /// <summary>`DeckOpsDefaultState` 的"关"：Off/0/False/No/Disable/关闭/关 都认（大小写不敏感）。</summary>
        private static bool IsOffValue(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string v = raw.Trim();
            return v == "0"
                || v == "关" || v == "关闭" || v == "否"
                || v.Equals("off", StringComparison.OrdinalIgnoreCase)
                || v.Equals("false", StringComparison.OrdinalIgnoreCase)
                || v.Equals("no", StringComparison.OrdinalIgnoreCase)
                || v.Equals("disable", StringComparison.OrdinalIgnoreCase)
                || v.Equals("disabled", StringComparison.OrdinalIgnoreCase)
                || v.Equals("close", StringComparison.OrdinalIgnoreCase)
                || v.Equals("closed", StringComparison.OrdinalIgnoreCase);
        }

        private static void ScanRoles(IniHandler ini, DeckOpsProfile profile)
        {
            // ⚠ **不要用 `TuningSection`**（用户 2026-10-15 玩家反馈："编辑器里放了存放位，游戏里没有"）：
            //   它只要 `[MoreFlightDeck]` **段存在**就返回那个段名，而很多舰的 `[MoreFlightDeck]`
            //   只是挂了几个参数、**并没有写 `NumberOfTaxiPoints`** ⇒ `readValue` 直接给 0
            //   ⇒ 下面这个 `for` 一次都不跑 ⇒ **分区点/存放位全丢**（日志表现正是"存放区=0 位置=[]"，
            //   而同一份 ini 里 `[TaxiPointN] DeckOpsRole=` 明明写着）。
            //   `ReadTuningInt` 是**两个段依次查**的写法，才是对的。
            int count = ReadTuningInt(ini, "NumberOfTaxiPoints", 0);
            FlightDeckOpsDebug.Diag("FlightDeckOps: [诊断·分区点] NumberOfTaxiPoints=" + count
                + "（[MoreFlightDeck]=" + (ini.doesSectionExist(ModSection) ? "有" : "无") + "）");

            for (int i = 1; i <= count; i++)
            {
                string dst = "TaxiPoint" + i;
                string src = "MoreTaxiPoint" + i;
                try
                {
                    if (!ini.doesSectionExist(src)) src = dst;      // 原版段名风格
                    if (!ini.doesSectionExist(src)) continue;
                    bool isZone = ini.doesKeyExist(src, "DeckOpsRole")
                        || ini.doesKeyExist(src, "DeckOpsFueling")
                        || ini.doesKeyExist(src, "DeckOpsRearming")
                        || ini.doesKeyExist(src, "DeckOpsPreferParking")
                        || ini.doesKeyExist(src, "DeckOpsBlocks")
                        || ini.doesKeyExist(src, "DeckOpsServiceBlocks")
                        || ini.doesKeyExist(src, "DeckOpsDisableWeapons")
                        || ini.doesKeyExist(src, "DeckOpsBlockedBy");   // 存放位 + 独立开关（含"优先停放"/"互斥"/"整备互斥"/"禁武器"/"单向排斥"）
                    if (!isZone)
                    {
                        // 诊断：说清"这个点存在但没被当成分区点"（玩家反馈排查用）
                        FlightDeckOpsDebug.Diag("FlightDeckOps: [诊断·分区点] " + dst
                            + " 段存在=" + ini.doesSectionExist(dst) + "，但没有 DeckOpsRole/Fueling/Rearming 等词条 → 不算分区点");
                        continue;
                    }

                    string raw = ini.readValue(src, "DeckOpsRole", "");   // 可留空：只要有独立开关也算分区点

                    // **互斥点位**（`DeckOpsBlocks=LaunchPoint3,RecoveryPoint1,…`）：与哪些段名不能同时占用。
                    // 段名照 ini 里写的（`LaunchPoint3` / `RecoveryPoint1` / `TaxiPoint5` / `Elevator2` 都行）。
                    try
                    {
                        string blk = DeckOpsIni.ReadKey(ini, src, "DeckOpsBlocks", "");
                        if (!string.IsNullOrEmpty(blk))
                        {
                            var lst = new List<string>();
                            foreach (string b in blk.Split(new[] { ',', '，', ';', '；', ' ', '\t' },
                                                           StringSplitOptions.RemoveEmptyEntries))
                            { string t = b.Trim(); if (t.Length > 0) lst.Add(t); }
                            if (lst.Count > 0) profile.Blocks[dst] = lst;
                        }
                    }
                    catch { /* 忽略 */ }

                    // **整备互斥**（`DeckOpsServiceBlocks=TaxiPoint7,…`，双向）：对方**正在整备**时本点不能开始整备。
                    // 与上面的占用互斥 `DeckOpsBlocks` **分开一份**（用户 2026-10-16：写成一个参数会让
                    // "提前整备/初始停放摆机"也被挡掉）。只喂 `DeckOpsZones.ServicingBlocker`。
                    try
                    {
                        string svc = DeckOpsIni.ReadKey(ini, src, "DeckOpsServiceBlocks", "");
                        if (!string.IsNullOrEmpty(svc))
                        {
                            var lst = new List<string>();
                            foreach (string b in svc.Split(new[] { ',', '，', ';', '；', ' ', '\t' },
                                                           StringSplitOptions.RemoveEmptyEntries))
                            { string t = b.Trim(); if (t.Length > 0) lst.Add(t); }
                            if (lst.Count > 0) profile.ServiceBlocks[dst] = lst;
                        }
                    }
                    catch { /* 忽略 */ }

                    // **被占用时禁用的武器系统**（`DeckOpsDisableWeapons=WeaponSystem1,…`）：
                    // 本点被占用（停着/正要去）时，把这些舰船武器系统的 `_isOffline` 置真（见 DeckOpsWeaponLock）。
                    try
                    {
                        string dw = DeckOpsIni.ReadKey(ini, src, "DeckOpsDisableWeapons", "");
                        if (!string.IsNullOrEmpty(dw))
                        {
                            var lst = new List<string>();
                            foreach (string b in dw.Split(new[] { ',', '，', ';', '；', ' ', '\t' },
                                                          StringSplitOptions.RemoveEmptyEntries))
                            { string t = b.Trim(); if (t.Length > 0) lst.Add(t); }
                            if (lst.Count > 0) profile.DisableWeapons[dst] = lst;
                        }
                    }
                    catch { /* 忽略 */ }
                    // 它们有飞机时，我出不去、也不能被当目标。
                    try
                    {
                        string blkBy = DeckOpsIni.ReadKey(ini, src, "DeckOpsBlockedBy", "");
                        if (!string.IsNullOrEmpty(blkBy))
                        {
                            var lst = new List<string>();
                            foreach (string b in blkBy.Split(new[] { ',', '，', ';', '；', ' ', '\t' },
                                                             StringSplitOptions.RemoveEmptyEntries))
                            { string t = b.Trim(); if (t.Length > 0) lst.Add(t); }
                            if (lst.Count > 0) profile.BlockedBy[dst] = lst;
                        }
                    }
                    catch { /* 忽略 */ }

                    // ★ **只写了 `DeckOpsBlockedBy`（没有角色/功能键）的段 ⇒ 不当分区点**（用户 2026-10-13：
                    //   "让这个只影响路径选择"）。那种段就是个**普通滑行点/路点**，加"被挡"只为**选路时绕开**它；
                    //   以前它会因 `ParseFeatures` 的"Parking 隐含"**凭空变成存放位** —— 甲板图上多画一个点、
                    //   又成了停机/自动派位候选，跟"只影响路径选择"完全不是一回事。
                    //   （它的 `BlockedBy` 在上面已经登记好了 ✔，这里只是不再往"分区点"那套登记。）
                    bool hasRoleKey = false;
                    try
                    {
                        hasRoleKey = ini.doesKeyExist(src, "DeckOpsRole")
                                  || ini.doesKeyExist(src, "DeckOpsFueling")
                                  || ini.doesKeyExist(src, "DeckOpsRearming")
                                  || ini.doesKeyExist(src, "DeckOpsPreferParking");
                    }
                    catch { hasRoleKey = true; }
                    if (!hasRoleKey) continue;

                    // DeckOpsRole 支持**逗号组合**（加油/整备不互斥），例如：
                    //     DeckOpsRole=Fueling,Rearming        → 停放 + 加油 + 整备
                    //     DeckOpsRole=Parking                 → 只是停机位
                    //     DeckOpsRole=Elevator                → 升降机待命（特例，不是停机位）
                    var feat = ParseFeatures(ini, src, raw);
                    if (feat == DeckOpsFeature.None) continue;

                    profile.Features[dst] = feat;

                    // 存放位关联哪台升降机（原版 RecoveryPoint 那套 AssociatedElevators 写法，写索引）
                    try
                    {
                        string assoc = ini.readValue(src, "AssociatedElevators", "", false);
                        if (!string.IsNullOrWhiteSpace(assoc))
                        {
                            var list = new List<string>();
                            foreach (string t in assoc.Split(","))
                            {
                                int idx;
                                if (int.TryParse(t.Trim(), out idx) && idx > 0) list.Add("Elevator" + idx);
                            }
                            if (list.Count > 0) profile.SpotElevators[dst] = list;
                        }
                    }
                    catch { }
                    // 任何分区点天然是停机位；再按位标进各功能列表
                    if ((feat & DeckOpsFeature.Elevator) != 0)
                    {
                        if (!profile.ElevatorPoints.Contains(dst)) profile.ElevatorPoints.Add(dst);
                    }
                    else
                    {
                        if (!profile.ParkingPoints.Contains(dst)) profile.ParkingPoints.Add(dst);
                        if ((feat & DeckOpsFeature.Fueling) != 0 && !profile.FuelingPoints.Contains(dst)) profile.FuelingPoints.Add(dst);
                        if ((feat & DeckOpsFeature.Rearming) != 0 && !profile.RearmingPoints.Contains(dst)) profile.RearmingPoints.Add(dst);
                    }

                    FlightDeckOpsDebug.Diag("FlightDeckOps: " + src + " -> " + DeckOpsProfile.FeatureText(feat)
                        + "（运行时段名 " + dst + "）");
                }
                catch (Exception e)
                {
                    FlightDeckOpsDebug.Diag("FlightDeckOps: 扫描 [" + src + "] 异常: " + e.Message);
                }
            }

            // 升降机也可显式标注（一般不需要）：[MoreElevatorN] / [ElevatorN] DeckOpsRole=Elevator
            int elev = ReadTuningInt(ini, "NumberOfElevators", 0);
            for (int i = 1; i <= elev; i++)
            {
                string src = "MoreElevator" + i;
                try
                {
                    if (!ini.doesSectionExist(src)) src = "Elevator" + i;
                    if (!ini.doesSectionExist(src) || !ini.doesKeyExist(src, "DeckOpsRole")) continue;
                    string raw = ini.readValue(src, "DeckOpsRole", "");
                    if (!string.IsNullOrEmpty(raw) && raw.Trim().Equals("Elevator", StringComparison.OrdinalIgnoreCase))
                    {
                        string dst = "Elevator" + i;
                        profile.Features[dst] = DeckOpsFeature.Elevator;
                        if (!profile.ElevatorPoints.Contains(dst)) profile.ElevatorPoints.Add(dst);
                    }
                }
                catch { /* 忽略 */ }
            }
        }

        /// <summary>
        /// 出库 CD：把 `deck._spawnInterval` 抬到"本舰 SpawnCooldown（[MoreFlightDeck] 优先，没写就用 cfg）"。
        ///
        /// ⚠ 2026-10-10 修：原来第一行是 `if (profile.SpawnCooldown &lt; 0f) return;` ——
        /// 而 `profile.SpawnCooldown` 只在 ini 里**显式写了** `SpawnCooldown=` 时才是非负数，
        /// 于是"ini 只写了原版 `SpawnInterval=30`"或"只想用 cfg 的 30"这两种情况全被跳过 → CD 根本没接管。
        /// 现在一律按 tuning 值（含 cfg 回退）来算。
        /// </summary>
        private static void ApplySpawnCooldown(FlightDeck deck, DeckOpsProfile profile)
        {
            try
            {
                float cd = DeckOpsTuning.SpawnCooldown(profile);
                if (cd <= 0f) return;

                profile.OriginalSpawnInterval = deck._spawnInterval;
                if (deck._spawnInterval < cd)
                {
                    deck._spawnInterval = cd;
                    profile.SpawnIntervalPatched = true;
                    FlightDeckOpsDebug.Diag("FlightDeckOps: 出库 CD 抬高到 " + cd
                        + "s（原 " + profile.OriginalSpawnInterval + "s）");
                }
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: ApplySpawnCooldown 异常: " + e.Message);
            }
        }

        private static string SafeName(FlightDeck deck)
        {
            try { return deck._baseObject != null ? deck._baseObject.getUIDAndName() : "?"; }
            catch { return "?"; }
        }
    }
}
