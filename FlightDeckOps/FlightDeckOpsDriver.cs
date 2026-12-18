using System;
using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// 常驻 MonoBehaviour：每帧推进甲板作业（加油/整备/锁定/回收）+ 低频巡检 + 面板开关。
    /// 滑行本身在 Harmony 补丁里驱动（见 DeckOpsMove），这里只管与帧率无关的作业计时。
    /// </summary>
    internal class FlightDeckOpsDriver : MonoBehaviour
    {
        private bool _showPanel;
        private float _nextSweep;
        private const float SweepInterval = 2f;

        private void Update()
        {
            try
            {
                // 主菜单：Alt+F11（cfg ToggleSettings）开关「管理窗口」；
                // 游戏内：Alt+F11（cfg TogglePanel）开关甲板快照面板 —— 两个面板**按场景分开**，互不串场。
                bool mainMenu = DeckOpsMainMenu.IsMainMenuScene();
                bool inMission = DeckOpsMainMenu.IsMissionScene();
                if (!inMission) _showPanel = false;               // 甲板快照面板**只在局内**，离开任务就收起

                var cfg = FlightDeckOpsConfig.Loaded;
                if (cfg != null && inMission
                    && HotkeyDown(cfg.TogglePanel, cfg.TogglePanelAlt, cfg.TogglePanelCtrl, cfg.TogglePanelShift))
                {
                    _showPanel = !_showPanel;
                }
                if (cfg != null && mainMenu
                    && HotkeyDown(cfg.ToggleSettings, cfg.ToggleSettingsAlt, cfg.ToggleSettingsCtrl, cfg.ToggleSettingsShift))
                {
                    FlightDeckOpsDebug.Info("FlightDeckOps: 管理窗口热键 " + cfg.ToggleSettings
                        + " 当前页面=" + DeckOpsMainMenu.CurrentWindowName());
                    DeckOpsMainMenu.Toggle();
                }

                // ★ **时间量必须用 `GameTime.deltaTime`，不能用 `Time.deltaTime`**（用户 2026-10-12 转玩家反馈：
                //   "100 倍速时整备/加油倒计时跟 10 倍速一样"）。
                //   原因：`GameTime.TimeCompression` 会把 `Time.timeScale` **钳在 `_physicsTimeScaleCap`(=10)**，
                //   所以 10 倍和 100 倍下 `Time.deltaTime` 完全相同 → 用它计时，100 倍速下倒计时只有应有的 1/10 速度。
                //   原版同类计时全用 `GameTime.deltaTime`：`HandleReadyUpTask`（整备）、`HandleCoolDownTask`（冷却）
                //   都是 `_duration -= GameTime.deltaTime * Globals._multipliers[FlightDeckTimingsMode]`；
                //   `FlightDeck._activeTime += GameTime.fixedDeltaTime`。该值 = TimeCompression × Time.deltaTime / Time.timeScale，
                //   即"游戏时间"，与倍速无关地线性放大。
                DeckOpsZones.TickJobs(GameTime.deltaTime);

                // 机库「整备」倒计时：**mod 自己按游戏时间推进**（原版 HandleReadyUpTask 在
                // Cheater / 测试工具开关下会被直接判完成 —— 用户 2026-10-12："机库面板整备直接不花时间了"）。
                DeckOpsPrepared.Tick(GameTime.deltaTime);

                // 《到达加油位自动加油》：**每 5 秒（游戏内时间）**巡检一次"停在加油位上、没油、又不在加油"的飞机
                DeckOpsFuel.TickAuto(GameTime.deltaTime);

                // mod 接管降落：返航 → 进场航线 → 触舰滑跑 → 就地待命
                DeckOpsApproach.Tick(GameTime.deltaTime);

                // 归 mod 管的飞机（不在飞时）关掉物理碰撞网格，免得贴着船体走时被碰撞判成坠毁
                DeckOpsColliders.Tick();

                // 甲板阶段不钳时间加速（把原版那道"执行空中行动就钳到 30"的上限抬到 100）
                DeckOpsAirOpsTuning.Tick();

                // 升降机操作（完全由 mod 执行）：下放/开门/关门/升起 + 喂动画
                DeckOpsElevatorOps.Tick();

                // 停机位被占用时禁用指定舰船武器系统（DeckOpsDisableWeapons）
                DeckOpsWeaponLock.Tick();

                // 出库调度：mod 自己按"下单 → CD → 一架一架发"生成飞机
                DeckOpsLaunchScheduler.Tick();

                // 任务预设的"提前整备"飞机：甲板就绪后直接摆到停放位（关起降位 / 机库占位 / 回库存）
                DeckOpsReadyUp.Tick();

                // 自动机队：任务没配机队（机型 Numbers 全 0）时兜底补机（可在甲板上直接生成）
                DeckOpsAutoAirWing.Tick();

                // 初始停放：任务**没有**提前整备飞机时，按存放位的 `DeckOpsInitialSpot=` 摆战斗机/预警机
                DeckOpsInitialParking.Tick();

                // 《到达起飞位自动起飞》周期巡检：已经在起飞位待命的飞机，每 5 秒游戏时间检查一次
                // （用户 2026-10-17；"到位那一刻读一次"在 `OnArrivedAtLaunch` 里）
                DeckOpsZones.TickAutoLaunch(GameTime.deltaTime);

                // 「等起飞位」待办：起飞位不够被拒的那几架，一有空位就自己过去
                DeckOpsZones.TickLaunchQueue(GameTime.deltaTime);

                // 换回原版起飞任务（飞机贴正到起飞位那一刻排的队）—— 必须在这里执行，
                // **不能**在原版 `FlightDeck.OnFixedUpdate` 的调用链里改任务表（会抛
                // "Collection was modified"，用户 2026-10-15 的崩溃）
                DeckOpsZones.TickLaunchSwaps();

                // **AI 船**：着舰后的飞机自动"前往升降机 → 回收至机库"，补上原版 AI 那圈库存回流
                DeckOpsAi.Tick(GameTime.deltaTime);

                // 植入原版飞行甲板窗口的那块面板：每帧重画地图、4 次/秒刷新列表
                DeckOpsVanillaPanel.Tick();
                // 「单独窗口」里那几块面板（不在 `DeckOpsVanillaPanel.Panels` 里，得自己刷）
                DeckOpsDetachedWindows.Tick();

                // 底栏"状态："那格：还在甲板上的（归本 mod 管的）飞机显示"甲板调度"
                DeckOpsStatus.Tick();

                if (Time.unscaledTime >= _nextSweep)
                {
                    _nextSweep = Time.unscaledTime + SweepInterval;
                    FlightDeckOpsRuntime.Sweep();
                }
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: Update 异常: " + e);
            }
        }

        /// <summary>
        /// 带修饰键的热键判定：修饰键状态必须与配置**完全一致**，
        /// 否则按 Alt+F11 时被别的 mod 占用的裸 F11 也会一起触发。
        /// </summary>
        private static bool HotkeyDown(KeyCode key, bool alt, bool ctrl, bool shift)
        {
            if (key == KeyCode.None) return false;
            if (!Input.GetKeyDown(key)) return false;
            bool a = Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);
            bool c = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            bool s = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            return a == alt && c == ctrl && s == shift;
        }

        private void OnGUI()
        {
            if (!_showPanel) return;
            if (!DeckOpsMainMenu.IsMissionScene()) return;
            try
            {
                DeckOpsDeckPanel.Draw(ref _showPanel);   // 现在只有"甲板俯视快照（渲染并导出）"
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: OnGUI 异常: " + e);
            }
        }
    }
}
