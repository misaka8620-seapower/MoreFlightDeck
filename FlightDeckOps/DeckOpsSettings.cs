using System;
using System.Collections.Generic;
using System.Globalization;
using HarmonyLib;
using Noesis;
using SeaPower;
using SeapowerUI.ViewModels;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// **主菜单管理窗口开关**（用户 2026-12-11）：
    /// 主菜单界面按 **Ctrl+F11**（cfg `ToggleSettings`）开关本窗口。
    ///
    /// ⚠ **不能用原版 `SeapowerUI.Window`**（2026-12-11 用户实测：窗口透明、无法移动）：
    /// 它的模板资源 `WindowLayoutNoScroll` / 隐式 `Window` 样式只合并在 **MainGameView** 的资源里，
    /// 主菜单里 `FindResource` 拿不到 ⇒ 窗口**没有模板**：只剩内容、没有标题栏与拖动条。
    /// 所以这里自建一块 <see cref="DeckOpsMenuWindow"/>（不透明底 + 标题栏 + 自绘拖动），
    /// 直接塞进主菜单的 `WindowHost.Windows`。
    /// </summary>
    internal static class DeckOpsMainMenu
    {
        private static DeckOpsMenuWindow _win;
        private static SeapowerUI.WindowHost _host;          // 挂在主菜单哪个 WindowHost 上（换场景后旧窗作废）
        private static bool _hookedLanguage;

        public static bool IsOpen
        {
            get
            {
                try { return _win != null && _host != null && _host.Windows.Contains(_win); }
                catch { return false; }
            }
        }

        /// <summary>
        /// 当前是否正显示主菜单。
        ///
        /// ⚠ **不能用 `GetActiveScene().buildIndex == 1`**：主菜单是**加法加载**的
        /// （`LoadSceneAsync(1, Additive)`），而 `SetActiveScene` 在菜单流程里并没有被调用
        /// ⇒ 开局 active scene 仍是 background/console，判断恒为 false（2026-12-11 用户实测"按了没反应"）。
        ///
        /// 菜单系统自己的状态最准：`MenuSystemViewModel.CurrentWindow is MainMenuView`
        /// 只在"主菜单页面"为真；进任务后它会被换成 `BlankMenuView`。
        /// `InstanceExists()` 先判，避免 `Instance` 的自动创建（Singleton 在找不到时会 new 一个 GameObject）。
        /// </summary>
        public static bool IsMainMenuScene()
        {
            try
            {
                if (!Singleton<MenuSystemViewModel>.InstanceExists()) return false;
                var ms = Singleton<MenuSystemViewModel>.Instance;
                return ms != null && ms.CurrentWindow is SeapowerUI.MainMenuView;
            }
            catch { return false; }
        }

        /// <summary>
        /// 当前是否在**局内**（mission 场景已加载）。
        /// 甲板快照面板只允许在这里打开 —— 主菜单/战役地图/剧本编辑器都不算。
        /// </summary>
        public static bool IsMissionScene()
        {
            try
            {
                return UnityEngine.SceneManagement.SceneManager
                    .GetSceneByBuildIndex((int)SceneIndex.Mission).isLoaded;
            }
            catch { return false; }
        }

        /// <summary>诊断用：菜单系统当前页面类型名（没有菜单系统时说明不在菜单场景）。</summary>
        public static string CurrentWindowName()
        {
            try
            {
                if (!Singleton<MenuSystemViewModel>.InstanceExists()) return "(无菜单系统)";
                var ms = Singleton<MenuSystemViewModel>.Instance;
                return ms == null || ms.CurrentWindow == null ? "(null)" : ms.CurrentWindow.GetType().Name;
            }
            catch { return "?"; }
        }

        /// <summary>热键入口：开着就关、关着就开。</summary>
        public static void Toggle()
        {
            try
            {
                if (IsOpen) { Close(); return; }
                if (!IsMainMenuScene()) return;
                Open();
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: 管理窗口开关异常: " + e);
            }
        }

        /// <summary>恢复默认后重建内容（旧控件上的勾选/输入都已经过期）。</summary>
        public static void Reopen()
        {
            try
            {
                bool was = _win != null;
                Close();
                if (was) Open();
            }
            catch { /* 忽略 */ }
        }

        /// <summary>关窗（标题栏 ✕、页面里的「关闭」、再按一次热键都走这里）。</summary>
        public static void Close()
        {
            var win = _win;
            var host = _host;
            _win = null;
            _host = null;
            if (win == null) return;
            try
            {
                if (host != null && host.Windows.Contains(win)) host.Windows.Remove(win);
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 关闭管理窗口异常: " + e.Message); }
            FlightDeckOpsDebug.Info("FlightDeckOps: 主菜单管理窗口已关闭");
        }

        private static void Open()
        {
            if (_win != null) Close();          // 旧窗口（主菜单视图换过时）先收掉，别叠两块

            var mm = SeapowerUI.MainMenuView.Instance;
            if (mm == null) return;

            // 主菜单出现时再识别一次语言（插件加载时游戏语言可能还没初始化）
            try
            {
                DeckOpsUiText.Load();
                if (!_hookedLanguage)
                {
                    var lh = Singleton<LanguageResourceHandler>.Instance;
                    if (lh != null)
                    {
                        lh.PropertyChanged += (s, e) =>
                        {
                            if (e != null && e.PropertyName == "Language")
                            {
                                try { DeckOpsUiText.Load(); } catch { /* 忽略 */ }
                            }
                        };
                        _hookedLanguage = true;
                    }
                }
            }
            catch { /* 忽略 */ }

            try
            {
                var host = mm.FindName("WindowHost") as SeapowerUI.WindowHost;
                if (host == null)
                {
                    FlightDeckOpsDebug.Warn("FlightDeckOps: 主菜单没找到 WindowHost，管理窗口无法显示");
                    return;
                }

                var win = new DeckOpsMenuWindow(mm, Close);
                _win = win;
                _host = host;
                host.Windows.Add(win);
                FlightDeckOpsDebug.Info("FlightDeckOps: 主菜单管理窗口已打开（Ctrl+F11 关闭）");
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: 打开管理窗口异常: " + e);
                _win = null; _host = null;
            }
        }
    }

    /// <summary>
    /// **自建的管理窗口**（2026-12-11）——不依赖原版 `Window` 模板：
    /// 不透明外框 + 30 px 标题栏（标题 + 关闭按钮）+ 可拖动。
    ///
    /// 拖动用标题栏上的鼠标事件 + `TranslateTransform`：主菜单的窗口宿主是一个 `Canvas`，
    /// 每个窗口外面还包了一层 `ContentControl`，所以坐标用"父元素"做参照系，拖动时只改
    /// `RenderTransform.X/Y`，不碰布局。
    /// </summary>
    internal sealed class DeckOpsMenuWindow : Border
    {
        private readonly TranslateTransform _xform;
        private bool _dragging;
        private UIElement _dragRef;
        private Point _dragStart;
        private float _x0, _y0;

        public DeckOpsMenuWindow(FrameworkElement resRoot, Action onClose)
        {
            Background = Fg(0xFF2B2D31);                    // 主题 Brush.Window.Background 的实色
            BorderBrush = Fg(0xFF6E7884);
            BorderThickness = new Thickness(1f);
            Width = 920f;
            Height = 700f;
            HorizontalAlignment = HorizontalAlignment.Left;
            VerticalAlignment = VerticalAlignment.Top;
            _xform = new TranslateTransform(60f, 20f);      // 别盖住主菜单左侧按钮
            RenderTransform = _xform;

            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(30f, GridUnitType.Pixel) });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1f, GridUnitType.Star) });

            // ── 标题栏：拖动区（左） + 关闭（右）──
            var head = new Grid { Background = Fg(0xFF242629) };
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1f, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var dragBar = new Border { Background = Fg(0xFF242629), Padding = new Thickness(10f, 0f, 0f, 0f) };
            dragBar.Child = new TextBlock
            {
                Text = DeckOpsUiText.T("SetTitle", "飞行甲板作业 · 管理", "FLIGHT DECK OPS · SETTINGS"),
                Foreground = Fg(0xFFE8EEF5),
                FontSize = 16f,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(dragBar, 0);
            head.Children.Add(dragBar);

            var close = new Button
            {
                Content = "✕",
                Width = 30f,
                Height = 28f,
                Margin = new Thickness(0f, 1f, 1f, 1f),
                Focusable = false,
                IsTabStop = false,
            };
            if (onClose != null) close.Click += (s, e) => { try { onClose(); } catch { /* 忽略 */ } };
            Grid.SetColumn(close, 1);
            head.Children.Add(close);

            // 拖动：按在标题栏空白处拖动，`TranslateTransform` 只动视觉不影响布局
            dragBar.MouseLeftButtonDown += (s, e) =>
            {
                try
                {
                    _dragging = true;
                    _dragRef = Noesis.VisualTreeHelper.GetParent(this) as UIElement;
                    if (_dragRef == null) _dragRef = this;
                    _dragStart = e.GetPosition(_dragRef);
                    _x0 = _xform.X; _y0 = _xform.Y;
                    ((UIElement)s).CaptureMouse();
                    e.Handled = true;
                }
                catch { _dragging = false; }
            };
            dragBar.MouseMove += (s, e) =>
            {
                if (!_dragging) return;
                try
                {
                    var p = e.GetPosition(_dragRef);
                    _xform.X = Math.Max(0f, _x0 + (p.X - _dragStart.X));
                    _xform.Y = Math.Max(0f, _y0 + (p.Y - _dragStart.Y));
                    e.Handled = true;
                }
                catch { /* 忽略 */ }
            };
            dragBar.MouseLeftButtonUp += (s, e) =>
            {
                if (!_dragging) return;
                _dragging = false;
                try { ((UIElement)s).ReleaseMouseCapture(); } catch { /* 忽略 */ }
                e.Handled = true;
            };
            grid.Children.Add(head);

            // ── 内容区：再铺一层不透明底，避免任何主题画刷带透明度 ──
            var body = new Border { Background = Fg(0xFF2B2D31), Child = new DeckOpsSettingsView() };
            Grid.SetRow(body, 1);
            grid.Children.Add(body);

            Child = grid;
        }

        private static SolidColorBrush Fg(uint argb)
        {
            return DeckOpsPanelRoot.Brush(argb);
        }
    }

    /// <summary>
    /// **甲板作业管理面板**（主菜单里的独立页面，2026-12-11）。
    ///
    /// 与游戏内面板不同，这一页是**全局设置**：打开时读 `flightdeckops.cfg`，
    /// 勾选/输入**立即写回内存里的配置**（大部分开关本来就是每次现读 cfg），
    /// 点「保存设置」再原地写回 `flightdeckops.cfg`（保留原注释）。
    /// </summary>
    internal sealed class DeckOpsSettingsView : UserControl
    {
        private readonly FlightDeckOpsConfig _cfg;
        private readonly List<Action> _commits = new List<Action>();
        private readonly TextBlock _status = new TextBlock();
        private bool _bad;

        public DeckOpsSettingsView()
        {
            _cfg = FlightDeckOpsConfig.Loaded;
            try { Build(); }
            catch (Exception e) { FlightDeckOpsDebug.Warn("FlightDeckOps: 管理面板构建异常: " + e); }
        }

        // ── 配色（与游戏内 mod 面板一套）────────────────────────────────
        private static SolidColorBrush Fg(uint argb) { return DeckOpsPanelRoot.Brush(argb); }
        private const uint ColText = 0xFFE8EEF5;
        private const uint ColLabel = 0xFF9FB0C0;
        private const uint ColHint = 0xFF6F7C8A;
        private const uint ColAccent = 0xFF9BD0FF;
        private const uint ColOk = 0xFF9BD48A;
        private const uint ColBad = 0xFFFF8A80;

        private static string T(string key, string cn, string en) { return DeckOpsUiText.T(key, cn, en); }

        private void Build()
        {
            var scroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Margin = new Thickness(16f, 10f, 16f, 10f),
            };
            var root = new StackPanel
            {
                Orientation = Noesis.Orientation.Vertical,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            scroll.Content = root;
            Content = scroll;

            root.Children.Add(Hint(T("SetHint",
                "Alt+F11 开关本窗口；更改立即生效，点「保存设置」写入 flightdeckops.cfg。",
                "Alt+F11 toggles this window; changes apply immediately, press Save to write flightdeckops.cfg.")));

            // ── 总开关 ──
            Section(root, "SetSecGeneral", "总开关", "GENERAL");
            AddBool(root, "SetEnabled", "启用飞行甲板作业 mod", "Enable Flight Deck Ops",
                    _cfg.Enabled, v => _cfg.Enabled = v);

            // ── 自动机队（本次新增）──
            Section(root, "SetSecAutoWing", "自动机队", "AUTO AIR WING");
            AddBool(root, "SetAutoWing", "未配置机队时自动生成飞机", "Auto-generate aircraft when no air wing",
                    _cfg.AutoAirWing, v => _cfg.AutoAirWing = v);
            AddInt(root, "SetAutoWingPerType", "每型架数", "Aircraft per type",
                   _cfg.AutoAirWingPerType, v => _cfg.AutoAirWingPerType = v);
            AddBool(root, "SetAutoWingOnDeck", "直接生成到甲板", "Spawn directly on deck",
                    _cfg.AutoAirWingOnDeck, v => _cfg.AutoAirWingOnDeck = v);
            AddBool(root, "SetInitialParking", "开局按初始停放点摆机", "Initial parking at start",
                    _cfg.InitialParking, v => _cfg.InitialParking = v);
            root.Children.Add(Hint(T("SetAutoWingHint",
                "仅玩家航母；机队为空（0 架）时按 战斗机→预警机→反潜机 补机，其余留在机库。",
                "Player carriers only; fills an empty air wing (fighters, AEW, ASW); the rest stay in the hangar.")));

            // ── 甲板作业 ──
            Section(root, "SetSecDeck", "甲板作业", "DECK OPS");
            root.Children.Add(Hint(T("SetIniNote",
                "标「舰 ini 优先」的项目：该舰 ini 的 [MoreFlightDeck]/[FlightDeck] 写了同名键就以它为准，这里只是全局默认。",
                "Items marked “per-ship ini”: a same-named key in the ship's [MoreFlightDeck]/[FlightDeck] wins; this is only the global default.")));
            AddNum(root, "SetSpawnCd", "出库冷却（秒）", "Spawn cooldown (s)",
                   _cfg.SpawnCooldown, v => _cfg.SpawnCooldown = v, true);
            AddNum(root, "SetSpawnFuel", "出库油量（0-1）", "Spawn fuel fraction (0-1)",
                   _cfg.SpawnFuelFraction, v => _cfg.SpawnFuelFraction = v);
            AddNum(root, "SetLaunchFuel", "起飞最低油量（0-1）", "Min launch fuel (0-1)",
                   _cfg.LaunchFuelThreshold, v => _cfg.LaunchFuelThreshold = v, true);
            AddNum(root, "SetLandingLock", "降落后锁定（秒）", "Post-landing lock (s)",
                   _cfg.PostLandingLockdown, v => _cfg.PostLandingLockdown = v, true);
            AddNum(root, "SetFuelRate", "加油流量（kg/s）", "Fuel rate (kg/s)",
                   _cfg.FuelRate, v => _cfg.FuelRate = v, true);
            AddNum(root, "SetRearm", "整备时长系数", "Rearm time factor",
                   _cfg.RearmTimeFactor, v => _cfg.RearmTimeFactor = v, true);
            AddNum(root, "SetRearmEmpty", "空挂整备系数", "Empty loadout factor",
                   _cfg.RearmTimeFactorEmpty, v => _cfg.RearmTimeFactorEmpty = v, true);
            AddNum(root, "SetService", "作业总倍率（1=不缩放）", "Service time scale (1=off)",
                   _cfg.ServiceTimeScale, v => _cfg.ServiceTimeScale = v);
            AddBool(root, "SetAutoClear", "自动清空着舰区", "Auto-clear landing area",
                    _cfg.AutoClearLandingArea, v => _cfg.AutoClearLandingArea = v);
            AddBool(root, "SetAutoRecall", "自动回收入库", "Auto-recall to hangar",
                    _cfg.AutoRecallToHangar, v => _cfg.AutoRecallToHangar = v);
            AddBool(root, "SetAutoRefuel", "到达加油位自动加油", "Auto refuel on arrival",
                    _cfg.AutoRefuelOnArrival, v => _cfg.AutoRefuelOnArrival = v);
            AddBool(root, "SetAutoLaunch", "到达起飞位自动起飞", "Auto launch on arrival",
                    _cfg.AutoLaunchOnArrival, v => _cfg.AutoLaunchOnArrival = v);

            // ── 降落与进场 ──
            Section(root, "SetSecLanding", "降落与进场", "LANDING & APPROACH");
            AddBool(root, "SetTakeOver", "接管降落（进场→着舰）", "Take over landing",
                    _cfg.TakeOverLanding, v => _cfg.TakeOverLanding = v);
            AddInt(root, "SetAppMax", "航线上限（架）", "Max on approach",
                   _cfg.ApproachMaxOnRoute, v => _cfg.ApproachMaxOnRoute = v, true);
            AddNum(root, "SetAppInterval", "放行间隔（秒）", "Release interval (s)",
                   _cfg.ApproachReleaseInterval, v => _cfg.ApproachReleaseInterval = v, true);
            AddNum(root, "SetAppStart", "起始距离（米）", "Approach start (m)",
                   _cfg.ApproachStartDistance, v => _cfg.ApproachStartDistance = v);
            AddNum(root, "SetGlideLen", "下滑长度（米）", "Glide length (m)",
                   _cfg.ApproachGlideLength, v => _cfg.ApproachGlideLength = v);
            AddNum(root, "SetGlideAngle", "下滑角（度）", "Glide angle (deg)",
                   _cfg.ApproachGlideAngle, v => _cfg.ApproachGlideAngle = v);

            // ── 时间与其他 ──
            Section(root, "SetSecMisc", "时间与其他", "TIME & MISC");
            AddBool(root, "SetAiCarriers", "AI 航母也走甲板流程", "AI carriers use deck ops",
                    _cfg.AiCarriers, v => _cfg.AiCarriers = v);
            AddNum(root, "SetLandingSpeed", "降落时间倍速上限（0=不钳）", "Landing time-compression cap (0=off)",
                   _cfg.LandingTimeCompression, v => _cfg.LandingTimeCompression = v);
            AddNum(root, "SetLaunchSpeed", "起飞时间倍速上限（0=不钳）", "Launch time-compression cap (0=off)",
                   _cfg.LaunchTimeCompression, v => _cfg.LaunchTimeCompression = v);
            AddText(root, "SetUiLang", "面板语言（空=跟随游戏，cn/en）", "UI language (blank=game, cn/en)",
                    _cfg.ForceUiLanguage ?? "", v => _cfg.ForceUiLanguage = v);

            // ── 保存 / 恢复默认 / 关闭 ──
            var actions = new StackPanel { Orientation = Noesis.Orientation.Horizontal, Margin = new Thickness(0f, 24f, 0f, 8f) };
            actions.Children.Add(Btn(T("SetSave", "保存设置", "SAVE"), DoSave, 160f));
            var def = Btn(T("SetDefaults", "恢复默认", "RESET"), ResetAll, 140f);
            def.Margin = new Thickness(14f, 2f, 0f, 0f);
            actions.Children.Add(def);
            var close = Btn(T("SetClose", "关闭", "CLOSE"), DeckOpsMainMenu.Close, 120f);
            close.Margin = new Thickness(14f, 2f, 0f, 0f);
            actions.Children.Add(close);
            root.Children.Add(actions);

            _status.FontSize = 16f;
            _status.TextWrapping = TextWrapping.Wrap;
            _status.Foreground = Fg(ColHint);
            _status.Text = "";
            root.Children.Add(_status);
        }

        // ── 构建助手 ─────────────────────────────────────────────────

        private static void Section(StackPanel p, string key, string cn, string en)
        {
            p.Children.Add(new TextBlock
            {
                Text = T(key, cn, en),
                FontSize = 22f,
                Foreground = Fg(ColAccent),
                Margin = new Thickness(0f, 22f, 0f, 6f),
            });
        }

        private static TextBlock Hint(string text)
        {
            return new TextBlock
            {
                Text = text,
                FontSize = 14f,
                Foreground = Fg(ColHint),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0f, 2f, 0f, 2f),
            };
        }

        private static Button Btn(string text, Action act, float width)
        {
            var b = new Button
            {
                Content = text,
                Width = width,
                Height = 32f,
                Focusable = false,
                IsTabStop = false,
            };
            if (act != null) b.Click += (s, e) => { try { act(); } catch { /* 忽略 */ } };
            return b;
        }

        private void AddBool(StackPanel p, string key, string cn, string en, bool init, Action<bool> set)
        {
            var cb = new CheckBox
            {
                Content = T(key, cn, en),
                IsChecked = init,
                Foreground = Fg(ColText),
                Margin = new Thickness(0f, 4f, 0f, 4f),
                Focusable = false,
                IsTabStop = false,
            };
            cb.Click += (s, e) =>
            {
                _status.Text = "";
                try { set(cb.IsChecked == true); } catch { /* 忽略 */ }
            };
            p.Children.Add(cb);
        }

        private void AddNum(StackPanel p, string key, string cn, string en, float val, Action<float> set,
                            bool iniOverride = false)
        {
            var box = NumRow(p, key, cn, en, val.ToString("0.####", CultureInfo.InvariantCulture), iniOverride);
            _commits.Add(() =>
            {
                float v;
                if (!TryFloat(box.Text, out v)) { _bad = true; return; }
                set(v);
            });
        }

        private void AddInt(StackPanel p, string key, string cn, string en, int val, Action<int> set,
                            bool iniOverride = false)
        {
            var box = NumRow(p, key, cn, en, val.ToString(CultureInfo.InvariantCulture), iniOverride);
            _commits.Add(() =>
            {
                int v;
                if (!int.TryParse((box.Text ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v))
                { _bad = true; return; }
                set(v);
            });
        }

        private void AddText(StackPanel p, string key, string cn, string en, string val, Action<string> set)
        {
            var row = new StackPanel { Orientation = Noesis.Orientation.Horizontal, Margin = new Thickness(0f, 3f, 0f, 3f) };
            row.Children.Add(new TextBlock
            {
                Text = T(key, cn, en),
                MinWidth = 320f,
                Foreground = Fg(ColLabel),
                Margin = new Thickness(0f, 5f, 12f, 0f),
            });
            var box = MakeTextBox(val);
            box.Width = 140f;
            row.Children.Add(box);
            p.Children.Add(row);
            _commits.Add(() => set((box.Text ?? "").Trim()));
        }

        private static TextBox NumRow(StackPanel p, string key, string cn, string en, string val,
                                      bool iniOverride)
        {
            var row = new StackPanel { Orientation = Noesis.Orientation.Horizontal, Margin = new Thickness(0f, 3f, 0f, 3f) };
            row.Children.Add(new TextBlock
            {
                Text = T(key, cn, en),
                MinWidth = 320f,
                Foreground = Fg(ColLabel),
                Margin = new Thickness(0f, 5f, 12f, 0f),
            });
            var box = MakeTextBox(val);
            box.Width = 120f;
            row.Children.Add(box);
            if (iniOverride)
            {
                row.Children.Add(new TextBlock
                {
                    Text = T("SetIniOverride", "（舰 ini 优先）", " (per-ship ini)"),
                    FontSize = 13f,
                    Foreground = Fg(ColHint),
                    Margin = new Thickness(8f, 7f, 0f, 0f),
                    VerticalAlignment = VerticalAlignment.Top,
                });
            }
            p.Children.Add(row);
            return box;
        }

        private static TextBox MakeTextBox(string val)
        {
            return new TextBox
            {
                Text = val ?? "",
                Height = 28f,
                Foreground = Fg(ColText),
                Background = Fg(0xFF16202B),
                Padding = new Thickness(4f, 2f, 4f, 2f),
                Focusable = true,
            };
        }

        private static bool TryFloat(string s, out float v)
        {
            s = (s ?? "").Trim();
            if (float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v)) return true;
            return float.TryParse(s, NumberStyles.Float, CultureInfo.CurrentCulture, out v);
        }

        // ── 动作 ─────────────────────────────────────────────────────

        private void DoSave()
        {
            _bad = false;
            for (int i = 0; i < _commits.Count; i++)
            {
                try { _commits[i](); }
                catch { _bad = true; }
            }
            if (_bad)
            {
                _status.Text = T("SetInvalid", "有数值格式无效，未保存（请检查后重试）。",
                                 "Some values are invalid; nothing was saved.");
                _status.Foreground = Fg(ColBad);
                return;
            }

            bool ok = _cfg != null && _cfg.Save();
            // 面板语言若改了，重新载一次文案表（下次打开面板/菜单刷新时生效）
            try { DeckOpsUiText.Load(); } catch { /* 忽略 */ }

            _status.Text = ok
                ? T("SetSaved", "已保存到 flightdeckops.cfg。", "Saved to flightdeckops.cfg.")
                : T("SetSaveFail", "保存失败，请查看 BepInEx 日志。", "Save failed; see the BepInEx log.");
            _status.Foreground = Fg(ok ? ColOk : ColBad);
        }

        private void ResetAll()
        {
            try
            {
                _cfg.ResetToDefaults();
                _cfg.Save();
                DeckOpsUiText.Load();
            }
            catch { /* 忽略 */ }
            // 旧控件上的勾选/输入都已经过期 → 关掉重开一块新内容
            DeckOpsMainMenu.Reopen();
        }
    }
}
