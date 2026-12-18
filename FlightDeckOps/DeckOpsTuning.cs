using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// 逐舰参数取值：舰船 ini 的 [MoreFlightDeck] 段优先，缺省回退到 mod 目录的 flightdeckops.cfg。
    /// 约定：ini 里写 -1（或不写）= 用全局 cfg。
    /// </summary>
    internal static class DeckOpsTuning
    {
        private static DeckOpsProfile Profile(FlightDeck deck)
        {
            return DeckOpsRegistry.TryGet(deck, out var p) ? p : null;
        }

        private static float Pick(float perDeck, float global)
        {
            return perDeck >= 0f ? perDeck : global;
        }

        /// <summary>
        /// **原版的"整备时间"档位倍率**（用户 2026-10-14："原版有整备时间设置（应该是按档位折算比例），
        /// 需要同时为玩家和 AI 应用这一选项"）。
        ///
        /// 原版口径：`HandleReadyUpTask.onUpdate` 是
        /// `_duration -= GameTime.deltaTime × Globals._multipliers[FlightDeckTimingsMode] × 地勤数`，
        /// 倍率表见 `Globals.cs:488`（Cheater=1e6 / Arcade=10 / Casual=5 / Realistic=1）。
        /// 本 mod 的**甲板整备**（`DeckOpsService`）与**机库整备**（`DeckOpsPrepared`）倒计时都乘它 ——
        /// 这样选 Cheater 就真的瞬间完成、选 Realistic 就是原速，和原版一致。
        /// （⚠ 地勤数那一项**不乘**：本 mod 的时长里已经把"架数 ÷ 地勤"折进去了，见 `OrderReady`。）
        /// </summary>
        /// <summary>
        /// **游戏难度系数**（Easy 0 / Casual 1 / Moderate 2 / Challenging 3 / Merciless 4）。
        /// 以 Moderate=1.0 为基准，每档 ±10%。
        /// </summary>
        public static float DifficultyFactor()
        {
            try
            {
                int d = Globals._currentDificulty;
                return Mathf.Clamp(1f + (d - 2) * 0.1f, 0.6f, 1.6f);
            }
            catch { return 1f; }
        }

        public static float TimingsMultiplier()
        {
            try
            {
                var table = Globals._multipliers;
                if (table != null)
                {
                    var mode = Singleton<OptionsManager>.Instance.FlightDeckTimingsMode;
                    float v;
                    if (table.TryGetValue(mode, out v) && v > 0f) return v;
                }
            }
            catch { /* 读不到就按 1 倍 */ }
            return 1f;
        }

        /// <summary>
        /// 原版"整备时间"档位是不是**作弊档**（`Cheater`，倍率 1e6 ⇒ 整备瞬间完成）。
        ///
        /// 用途（用户 2026-10-14："整备完成后不是应该播放折翼动画吗，当游戏整备时间选作弊的时候，
        /// 应该不播放动画（因为 0 秒就好了）"）：作弊档下整备在同一帧里就做完了，
        /// 展开/折翼动画**不该播**（0 秒的事），直接把模型摆到终态即可 —— 见 `DeckOpsWings`。
        /// </summary>
        public static bool InstantServicing()
        {
            try
            {
                return Singleton<OptionsManager>.Instance.FlightDeckTimingsMode == FlightDeckTimingsMode.Cheater;
            }
            catch { return false; }
        }

        /// <summary>出库等待秒数（Gate 里用 profile 直接调）。</summary>
        public static float SpawnCooldown(DeckOpsProfile p)
        {
            var cfg = FlightDeckOpsConfig.Loaded;
            float g = cfg != null ? cfg.SpawnCooldown : 30f;
            return p != null ? Pick(p.SpawnCooldown, g) : g;
        }

        /// <summary>允许派往起飞位的最低油量比例。</summary>
        public static float LaunchFuelThreshold(FlightDeck deck)
        {
            var cfg = FlightDeckOpsConfig.Loaded;
            float g = cfg != null ? cfg.LaunchFuelThreshold : 0.15f;
            var p = Profile(deck);
            return p != null ? Pick(p.LaunchFuelThreshold, g) : g;
        }

        /// <summary>降落后不可操作秒数。</summary>
        public static float PostLandingLockdown(FlightDeck deck)
        {
            var cfg = FlightDeckOpsConfig.Loaded;
            float g = cfg != null ? cfg.PostLandingLockdown : 120f;
            var p = Profile(deck);
            return p != null ? Pick(p.PostLandingLockdown, g) : g;
        }

        /// <summary>加油流量 kg/s（逐舰：舰船 ini 的 [MoreFlightDeck]/[FlightDeck] FuelRate；没写才用 cfg）。</summary>
        public static float FuelRate(FlightDeck deck)
        {
            var cfg = FlightDeckOpsConfig.Loaded;
            float g = cfg != null ? cfg.FuelRate : 800f;
            var p = Profile(deck);
            return p != null ? Pick(p.FuelRate, g) : g;
        }

        /// <summary>本舰的流量是否来自舰船 ini（而不是 cfg 全局回退）。面板用来显示来源。</summary>
        public static bool FuelRateFromIni(FlightDeck deck)
        {
            var p = Profile(deck);
            return p != null && p.FuelRate >= 0f;
        }

        /// <summary>整备时长系数（一般情况）。</summary>
        public static float RearmTimeFactor(FlightDeck deck)
        {
            var cfg = FlightDeckOpsConfig.Loaded;
            float g = cfg != null ? cfg.RearmTimeFactor : 0.55f;
            var p = Profile(deck);
            return p != null ? Pick(p.RearmTimeFactor, g) : g;
        }

        /// <summary>
        /// **降落航线上最多同时几架**（用户 2026-10-13："让降落航线上最大数量可单舰 ini 定义"）——
        /// 逐舰 `[MoreFlightDeck]`/`[FlightDeck]` 的 `ApproachMaxOnRoute` 优先（**不写 = -1**，回退到 cfg）；
        /// **0 = 不限制**（照原版）。排队区（`Holding`）/返航（`Return`）不算"在航线上"。
        /// </summary>
        public static int ApproachMaxOnRoute(FlightDeck deck)
        {
            var cfg = FlightDeckOpsConfig.Loaded;
            int g = cfg != null ? cfg.ApproachMaxOnRoute : 0;
            var p = Profile(deck);
            return p != null && p.ApproachMaxOnRoute >= 0 ? p.ApproachMaxOnRoute : g;
        }

        /// <summary>
        /// **两次放行进降落航线之间的最小间隔**（秒；全局键在 `flightdeckops.cfg` 的 `ApproachReleaseInterval`）。
        /// 逐舰 `[MoreFlightDeck]`/`[FlightDeck]` 的 `ApproachReleaseInterval` 优先（**不写 = -1**，回退 cfg）；
        /// **≤0 = 不限间隔**。判定见 `DeckOpsApproach.ReleaseCooldownReady`。
        /// </summary>
        public static float ApproachReleaseInterval(FlightDeck deck)
        {
            var cfg = FlightDeckOpsConfig.Loaded;
            float g = cfg != null ? cfg.ApproachReleaseInterval : 30f;
            var p = Profile(deck);
            return p != null ? Pick(p.ApproachReleaseInterval, g) : g;
        }

        /// <summary>
        /// **"起飞"状态最多显示多少秒**（用户 2026-10-16："起飞需要设定最大显示时间，大致和 log 第一次
        /// 起飞后切换时间相等"）。全局默认在 `flightdeckops.cfg` 的 `LaunchingMaxSeconds`（50 s ——
        /// 日志实测"交还原版 → 已升空"约 48–50 s）；逐舰 `[MoreFlightDeck]`/`[FlightDeck]` 的同名键优先。
        /// **≤0 = 不设上限**（照旧等原版清 `_flightDeckState`）。判定见 `DeckOpsZones` 的起飞收尾那段。
        /// </summary>
        public static float LaunchingMaxSeconds(FlightDeck deck)
        {
            var cfg = FlightDeckOpsConfig.Loaded;
            float g = cfg != null ? cfg.LaunchingMaxSeconds : 50f;
            var p = Profile(deck);
            return p != null ? Pick(p.LaunchingMaxSeconds, g) : g;
        }

        /// <summary>整备时长系数（首末含 Empty）。</summary>
        public static float RearmTimeFactorEmpty(FlightDeck deck)
        {
            var cfg = FlightDeckOpsConfig.Loaded;
            float g = cfg != null ? cfg.RearmTimeFactorEmpty : 0.30f;
            var p = Profile(deck);
            return p != null ? Pick(p.RearmTimeFactorEmpty, g) : g;
        }

        /// <summary>机库地勤上限（面板「机库进程表」显示用；应用在 <c>ApplyHangarCaps</c>）。</summary>
        public static int HangarGroundCrew(FlightDeck deck)
        {
            var cfg = FlightDeckOpsConfig.Loaded;
            int g = cfg != null ? cfg.HangarGroundCrew : 4;
            var p = Profile(deck);
            return (p != null && p.HangarGroundCrew >= 0) ? p.HangarGroundCrew : g;
        }

        /// <summary>机库存放位上限。</summary>
        public static int HangarParkSlots(FlightDeck deck)
        {
            var cfg = FlightDeckOpsConfig.Loaded;
            int g = cfg != null ? cfg.HangarParkSlots : 8;
            var p = Profile(deck);
            return (p != null && p.HangarParkSlots >= 0) ? p.HangarParkSlots : g;
        }

        /// <summary>机库内整备时间系数（原版 ReadyUpTime × 本值）。</summary>
        public static float HangarRearmTimeFactor(FlightDeck deck)
        {
            var cfg = FlightDeckOpsConfig.Loaded;
            float g = cfg != null ? cfg.HangarRearmTimeFactor : 1.2f;
            var p = Profile(deck);
            return p != null ? Pick(p.HangarRearmTimeFactor, g) : g;
        }
    }
}
