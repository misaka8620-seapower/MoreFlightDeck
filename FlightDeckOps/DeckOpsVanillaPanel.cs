using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Noesis;
using SeaPower;
using UnityEngine;
using NColor = Noesis.Color;
using NRect  = Noesis.Rect;
using NPoint = Noesis.Point;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// 挂钩子：原版飞行甲板面板（`SeapowerUI.FlightDeckContentView`）每 new 一个，
    /// 就交给 <see cref="DeckOpsVanillaPanel.Attach"/> 去判断要不要换内容。
    /// </summary>
    [HarmonyPatch(typeof(SeapowerUI.FlightDeckContentView), MethodType.Constructor)]
    internal static class DeckOpsFlightDeckContentPatch
    {
        [HarmonyPostfix]
        private static void Postfix(SeapowerUI.FlightDeckContentView __instance)
        {
            try { DeckOpsVanillaPanel.Attach(__instance); }
            catch (Exception e) { FlightDeckOpsDebug.Warn("FlightDeckOps: 挂接原版飞行甲板面板异常: " + e); }
        }
    }

    /// <summary>
    /// **把 mod 的可视化甲板面板直接植入原版的飞行甲板窗口**（用户 2026-10-09 要求：
    /// "不想要这个经典的 unity 管理版，直接覆盖原版的飞行甲板面板"）。
    ///
    /// 做法：原版面板就是 `SeapowerUI.FlightDeckContentView`（UserControl），它有两个宿主：
    ///   · `FlightDeckView.xaml` 里 `FlightDeckViewModel` 的 DataTemplate（弹出窗口）
    ///   · `UnitStatusView.xaml` 里"飞行甲板"标签页
    /// 两个宿主共用同一个视图类，所以**只换它自身的 `Content`** 就都覆盖到了
    /// （不能去找 Window：标签页根本没有 Window 祖先）。
    ///
    /// 只对**启用了 mod 的舰船**生效（`DeckOpsRegistry.IsEnabled`），别的船原版面板原样不动。
    /// </summary>
    internal static class DeckOpsVanillaPanel
    {
        /// <summary>**机库里还剩几架**（各机型 `Numbers` 之和；用户 2026-10-17）。
        /// 别用 `AircraftCurrentlyOnBoard`：那是"舰上总机数"，飞机摆上甲板后不会减少
        /// （原版只在起飞离舰时才减）⇒ 预设/提前整备摆上甲板时机库读数看起来"没扣"。</summary>
        internal static int HangarStock(FlightDeck deck)
        {
            try { return deck != null ? Mathf.Max(0, deck.TotalVehiclesOnBoard()) : 0; }
            catch { return 0; }
        }

        /// <summary>
        /// **按舰保存的面板**（用户 2026-10-13："同时有两架 mod 航母，mod 功能是否会冲突"）——
        /// 以前这里只存**一个** `_root`：两艘航母时只有**最后建的那块面板**会被每帧 `Tick`，
        /// 另一条船的甲板图/名单就**冻住**了（底图不画、名单不刷）。现在一舰一份。
        /// （面板与舰的对应关系由 `Replace` 从 DataContext 的 `FlightDeckViewModel.FlightDeck` 取。）
        /// </summary>
        private static readonly Dictionary<FlightDeck, DeckOpsPanelRoot> Panels =
            new Dictionary<FlightDeck, DeckOpsPanelRoot>();

        /// <summary>还没换掉的原版面板（`Loaded`/`DataContext` 太早时留给 `Tick` 重试）——**可以是多块**。</summary>
        private static readonly List<FrameworkElement> Pendings = new List<FrameworkElement>();
        private static string _why = "";               // 上次的结论（只在变化时打日志，免得刷屏）

        /// <summary>取这条舰的**原版宿主**那份面板（独立窗口关闭时用它把「视线跟随」认领回来）。</summary>
        public static DeckOpsPanelRoot GetPanel(FlightDeck deck)
        {
            if (deck == null) return null;
            DeckOpsPanelRoot r;
            return Panels.TryGetValue(deck, out r) ? r : null;
        }

        public static void Attach(FrameworkElement content)
        {
            if (content == null) return;
            if (!Pendings.Contains(content)) Pendings.Add(content);
            FlightDeckOpsDebug.Info("FlightDeckOps: 原版 FlightDeckContentView 已构造（等 DataContext 到位就换）");
            content.Loaded += (s, e) => SafeReplace(content);
            content.DataContextChanged += (s, e) => SafeReplace(content);
        }

        private static void SafeReplace(FrameworkElement content)
        {
            try { Replace(content); }
            catch (Exception ex) { FlightDeckOpsDebug.Warn("FlightDeckOps: 覆盖原版面板异常: " + ex); }
        }

        /// <summary>
        /// 把原版飞行甲板面板的**自身内容**换掉（`UserControl.Content`）。
        /// 注意这个视图有**两个宿主**：`FlightDeckView.xaml` 里的弹出窗口，以及
        /// `UnitStatusView.xaml` 里的"飞行甲板"标签页 —— 后者根本没有 Window 祖先，
        /// 所以不能靠找 Window 来换（用户 2026-10-09 报"没用"就是踩了这个）。
        /// </summary>
        private static void Replace(FrameworkElement content)
        {
            var cc = content as ContentControl;
            if (cc == null){ Say("不是 ContentControl，换不了内容"); return; }
            if (cc.Content is DeckOpsPanelRoot r0)
            {
                try { if (r0.Deck != null) Panels[r0.Deck] = r0; } catch { /* 忽略 */ }
                Say("已替换 ✔（沿用）");
                return;
            }

            var vm = content.DataContext as SeapowerUI.ViewModels.FlightDeckViewModel;
            var deck = vm != null ? vm.FlightDeck : null;
            if (deck == null){ Say("DataContext 还不是 FlightDeckViewModel（" + (content.DataContext == null ? "null" : content.DataContext.GetType().Name) + "）"); return; }
            if (!DeckOpsRegistry.IsEnabled(deck)){ Say("这艘船没启用 mod（要 [General] FlightDeckOps=1 且总开关开着）"); return; }
            // **AI 船的甲板不要换成 mod 面板**（用户 2026-10-13 的 AI 接入是"机制接入"，不是给 AI 开操作界面）：
            // 面板上的按钮是给玩家用的，换上去等于让玩家能指挥敌方飞机。
            if (DeckOpsAi.IsAiVessel(deck._baseObject)) { Say("AI 船的甲板面板保持原样（mod 只接入机制）"); return; }

            // ★ **第一次打开 mod 船面板时再识别一次语言**（只一次；插件加载时已识别过一次，
            //   那时游戏语言可能还没初始化）——之后构建的面板文案直接按这次结果取。
            try { DeckOpsUiText.LoadOnFirstDeck(); } catch { /* 忽略 */ }

            var root = new DeckOpsPanelRoot(deck);
            cc.Content = root;
            Panels[deck] = root;                       // ★ 一舰一份（多航母各自刷新）
            Say("已替换 ✔ —— " + (deck._baseObject != null ? deck._baseObject.getUIDAndName() : "?"));
        }

        private static void Say(string s)
        {
            if (s == _why) return;
            _why = s;
            FlightDeckOpsDebug.Info("FlightDeckOps: 原版面板替换：" + s);
        }

        /// <summary>
        /// 每帧由 `FlightDeckOpsDriver` 调用：补两次替换 + **刷新所有舰的面板**（用户 2026-10-13：
        /// 多航母时不能只刷最后一块）。很便宜 —— 面板没开着（`!IsVisible`）的直接跳过。
        /// </summary>
        public static void Tick()
        {
            // 事件没来或来早了 → 每帧兜底重试（很便宜）；**逐块**处理（多航母会有多块）
            for (int i = Pendings.Count - 1; i >= 0; i--)
            {
                var p = Pendings[i];
                if (p == null) { Pendings.RemoveAt(i); continue; }
                try
                {
                    var cc0 = p as ContentControl;
                    if (cc0 != null && cc0.Content is DeckOpsPanelRoot) { Pendings.RemoveAt(i); continue; }   // 已经换好了
                    SafeReplace(p);
                }
                catch { Pendings.RemoveAt(i); }
            }

            // 逐舰刷新（遍历期间面板不会增删 ⇒ 直接遍历 Values 安全）
            foreach (var kv in Panels)
            {
                var r = kv.Value;
                if (r == null) continue;
                try
                {
                    if (!r.IsVisible) continue;    // 面板没开着就别渲染底图/重画
                    r.Tick();
                }
                catch { /* 忽略：一块面板出错不影响别的船 */ }
            }
        }
    }

    /* ══════════════════════════════════════════════════════════════════════
     *  面板骨架：顶栏（出库）+ 右栏（飞机列表/指令）+ 中间地图 + 底栏（说明）
     * ══════════════════════════════════════════════════════════════════════ */
    internal sealed class DeckOpsPanelRoot : DockPanel
    {
        /// <summary>四个显示面板：甲板图 / 甲板进程表 / 机库进程表 / 航空管制。</summary>
        private enum Mode { Map, Progress, Hangar, Atc }

        /// <summary>当前显示的面板。</summary>
        private Mode _mode = Mode.Map;

        /// <summary>这块面板属于哪条舰（`DeckOpsVanillaPanel` 用它"一舰一份"地登记与刷新）。</summary>
        internal FlightDeck Deck { get { return _deck; } }

        private readonly FlightDeck _deck;
        private readonly DeckOpsMapView _map;

        // 四个面板的切换按钮 + 各自的右栏/顶栏
        private Button _bModeMap, _bModeProg, _bModeHangar, _bModeAtc;
        private FrameworkElement _mapBar;                // 甲板图那一排按钮/图例（ATC 模式收起）
        private FrameworkElement _atcBar;                // ATC 的"左右切换距离档位"那一行
        private readonly TextBlock _atcRangeText = new TextBlock();   // 当前档位读数
        private readonly TextBlock _atcSquad = new TextBlock();       // 右栏最顶上：小队状态栏
        private DeckOpsAtcView _atcView;                 // 第四个面板：航空管制态势图
        private DeckOpsProgressList _atcList;            // 它的右栏名单（与甲板进程表同一套折叠/选中机制）
        private FrameworkElement _rightAtc;
        private DeckOpsProgressList _progList;
        private DeckOpsHangarBar _hangarBar;
        private DeckOpsTaskList _taskList;
        private FrameworkElement _topBar;         // mod 自己那条出库条（甲板图/进程表时显示）
        private FrameworkElement _hangarTop;      // 原版风格顶栏（机库进程表时替换它）
        private FrameworkElement _rightCmd;       // 甲板图：指令栏
        private FrameworkElement _rightProg;      // 甲板进程表：进程名单
        private FrameworkElement _rightHangar;    // 机库进程表：原版任务名单
        private readonly TextBlock _title = new TextBlock();

        /// <summary>**机库容量**读数（用户 2026-10-15："将机库容量也显示在甲板图和甲板进程表的顶栏上"）：
        /// 甲板图顶栏一条、进程表顶栏一条，读的是与「机库进程表」**同一份**数据
        /// （`AircraftCurrentlyOnBoard / MaxAircraftOnBoard`）。</summary>
        private readonly TextBlock _capTop = new TextBlock();
        private readonly TextBlock _capProg = new TextBlock();
        private readonly ComboBox _vehCombo = new ComboBox();     // 机型（下拉，原版风格）
        private readonly ComboBox _sqCombo = new ComboBox();      // 中队
        private readonly ComboBox _elCombo = new ComboBox();      // 升降机
        private readonly ComboBox _countCombo = new ComboBox();   // 出库数量
        private readonly TextBlock _status = new TextBlock();
        private readonly TextBlock _note = new TextBlock();
        private readonly TextBlock _statText = new TextBlock();   // 选中飞机：挂载 + 油量
        private readonly StackPanel _cmdRow = new StackPanel();
        private readonly TextBlock _selText = new TextBlock();
        private readonly TextBlock _opText = new TextBlock();      // 右下角：选中飞机正在做什么
        private readonly ComboBox _loadoutCombo = new ComboBox();     // 整备挂载下拉
        private readonly List<DeckOpsLoadoutChoice> _loadoutItems = new List<DeckOpsLoadoutChoice>();
        private List<string> _loadoutKeys = new List<string>();
        private int _loadoutPick;                                     // 玩家选的挂载下标（刷新时保留）
        private Button _bLaunch, _bFuel, _bRearm, _bRecall;           // 指令按钮（只建一次）
        private Button _bGoRearm, _bGoFuel;                            // 去整备位 / 去加油位（常显）
        private Button _bGoElev;                                       // 去升降机（常显）
        private Button _bPause, _bBack;                                // 暂停/继续滑行、倒车回出发点（滑行中才显示）
        private Button _bMove;                                        // 「转移到…」（作业进行中要跟着变灰）
        private CheckBox _bFollow;                                     // 视线跟随开关
        /// <summary>面板「开关起降位」模式：下一次点地图上的起飞位或降落位就切换它开/关（用户 2026-10-11，起飞位/降落位共用同一颗按键）。</summary>
        private bool _toggleLaunchMode;
        private StackPanel _loadoutRow;

        private ObjectBase _sel;
        private float _nextRefresh;
        private bool _syncing;                                    // 程序设 SelectedIndex 时别当成用户改选
        private readonly List<string> _vehItems = new List<string>(), _sqItems = new List<string>(),
                                      _elItems = new List<string>(), _cntItems = new List<string>();
        private List<int> _vehKeys = new List<int>(), _sqKeys = new List<int>();   // 下拉位置 → 模型下标

        /// <summary>
        /// 这块面板是不是**独立窗口**里那一份（用户 2026-10-16："单独窗口"）。区别只有两处：
        ///   · 独立窗口那份**自绘**"最小化/关闭"两颗按钮（原版 `Window` 只有最大化、没有最小化）；
        ///   · 原版宿主那份才显示「单独窗口」按钮（独立窗口里再点一次没意义）。
        /// </summary>
        private readonly bool _detached;
        /// <summary>独立窗口那份的"最小化"回调（由 `DeckOpsDetachedWindows` 挂；原版宿主那份为 null）。</summary>
        public Action MinimizeRequest;
        /// <summary>独立窗口那份的"关闭"回调。</summary>
        public Action CloseRequest;

        /// <summary>独立窗口那两颗兜底按钮（标题栏注入成功后会被藏起来）。</summary>
        private Button _bWinMin, _bWinClose;

        /// <summary>
        /// **尺寸诊断**（用户 2026-10-16："为什么缩小窗口甲板图缩小到一定大小就开始折叠边栏了？"）——
        /// 把这块面板自己和每个直接子项的实测尺寸打一行，看**谁被压成了 0**：甲板图本该先被压，
        /// 边栏（右栏/底栏）被压就说明面板的可用空间比它需要的还小。
        /// </summary>
        public string DebugSizes()
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                sb.Append("面板 ").Append(((int)ActualWidth)).Append("×").Append((int)ActualHeight);
                for (int i = 0; i < Children.Count; i++)
                {
                    var c = Children[i] as FrameworkElement;
                    if (c == null) continue;
                    sb.Append(" | ").Append(c.GetType().Name)
                      .Append("=").Append((int)c.ActualWidth).Append("×").Append((int)c.ActualHeight);
                    if (c.Visibility != Visibility.Visible) sb.Append("(隐藏)");
                }
            }
            catch { /* 忽略 */ }
            return sb.ToString();
        }

        /// <summary>藏起面板右上角那两颗兜底按钮（标题栏已经放好"切换 + ✕"时调用；注入失败就别调）。</summary>
        public void HideTopButtons()
        {
            try
            {
                if (_bWinMin != null) _bWinMin.Visibility = Visibility.Collapsed;
                if (_bWinClose != null) _bWinClose.Visibility = Visibility.Collapsed;
            }
            catch { /* 忽略 */ }
        }

        /// <summary>
        /// **强制重渲底图**（用户 2026-10-16 第 3 条：独立窗口刚开出来时"图不重新渲染"）。
        /// 把 `_texShip` 清掉，下一帧 `Tick` 就会照这艘船**现场重渲一张**（不复用原版那块缓存下来的那张）。
        /// </summary>
        public void ForceMapReRender()
        {
            try { _map.InvalidateDeck(); } catch { /* 忽略 */ }
        }

        /// <summary>
        /// **认领「视线跟随」的选中来源**（`DeckOpsCameraFollow.SelectionProvider` 是**静态**的，
        /// 一舰两份面板时后建的那份会把它顶掉）。独立窗口打开时由它认领，关闭时由
        /// `DeckOpsDetachedWindows` 把原版那块重新认领回来。
        /// </summary>
        public void ClaimSelectionProvider()
        {
            try { DeckOpsCameraFollow.SelectionProvider = () => _sel; } catch { /* 忽略 */ }
        }

        public DeckOpsPanelRoot(FlightDeck deck, bool detached = false)
        {
            _deck = deck;
            _detached = detached;
            // 「视线跟随」每帧**现取**当前选中单位（换选一架镜头就跟着换；没选＝不跟）
            ClaimSelectionProvider();

            // **文字别被行高裁掉**（用户 2026-10-11："ui 的文字部分上下还是会被吞，基本就和小写英文
            //   字母 abc 的下端齐平，gq 等显示不完全"）：默认行高在有些字体下会切掉 descender 那截，
            //   给面板里这几块文本统一设个够用的行高（按钮/下拉那边是把固定高度从 26 加到 30）。
            try
            {
                var texts = new[] { _status, _note, _statText, _selText, _opText };
                for (int i = 0; i < texts.Length; i++) if (texts[i] != null) texts[i].LineHeight = 20f;
            }
            catch { /* 忽略 */ }

            Background = Brush(0xFF0E141B);
            // ★ 边距**照原版**（用户 2026-10-16："面板边距调整为原版一样"）：原版那份视图
            //   `FlightDeckContentView.xaml` 的根节点是 `<Grid Margin="5" MinWidth="600" MinHeight="300" …>`
            //   —— 我们替换它的 `Content` 时把这个 5 丢了（所以面板一直贴着窗框/标签页边缘）。
            //   ⚠ 只补 Margin：`MinWidth/MinHeight` 那对**不要**抄（它会把"甲板图吃压缩量、边栏保位"堵死，
            //     见 `DeckOpsDetachedWindows.SyncContentSize` 的注释）。
            Margin = new Thickness(5f);

            /* ── 顶栏 ── */
            var top = new StackPanel { Orientation = Noesis.Orientation.Vertical, Margin = new Thickness(6f, 4f, 6f, 2f) };
            SetDock(top, Dock.Top);

            _title.Text = deck._baseObject != null ? deck._baseObject.getUIDAndName() + DeckOpsUiText.T("DeckOpsSuffix", " · 甲板作业", " (Deck Ops)") : DeckOpsUiText.T("DeckOps", "甲板作业", "Deck Ops");
            _title.Foreground = Brush(0xFFE8EEF5);
            // ★ 标题与「最小化 / 关闭」同一行：独立窗口那份要自带这两个按钮
            //   （原版 `Window` 模板只有"最大化"，没有最小化 —— 见 `DeckOpsDetachedWindows`）。
            var titleRow = new DockPanel { LastChildFill = false };
            titleRow.Children.Add(_title);
            if (_detached)
            {
                // 这两颗只是**兜底**：正常会把它们藏起来，由 `DeckOpsDetachedWindows` 把
                // 「最小化/还原（一颗切换键）+ 关闭 ✕」放进**原版窗口标题栏**（用户 2026-10-16）。
                // 注入失败（模板结构变了）才留着它们顶用。
                // 图标**必须放进 TextBlock**（照原版 `Window.xaml` 的 ButtonsTemplate：`Button` 里套
                // `<TextBlock FontWeight=Bold Text="X"/>`）—— 直接把字符串当 `Button.Content` 在这套按钮样式下
                // **看不见**（用户 2026-10-16："两个按钮的图标压根看不见"）。
                _bWinClose = new Button { Width = 30f, Height = 22f, Focusable = false, IsTabStop = false, Padding = new Thickness(0f), Margin = new Thickness(2f, 0f, 0f, 0f) };
                _bWinClose.Content = new TextBlock { Text = "X", FontWeight = FontWeight.Bold };
                _bWinClose.Click += (s2, e2) => { try { if (CloseRequest != null) CloseRequest(); } catch { /* 忽略 */ } };
                SetDock(_bWinClose, Dock.Right); titleRow.Children.Add(_bWinClose);
                _bWinMin = new Button { Width = 30f, Height = 22f, Focusable = false, IsTabStop = false, Padding = new Thickness(0f), Margin = new Thickness(2f, 0f, 0f, 0f) };
                _bWinMin.Content = new TextBlock { Text = "–", FontWeight = FontWeight.Bold };
                _bWinMin.Click += (s2, e2) => { try { if (MinimizeRequest != null) MinimizeRequest(); } catch { /* 忽略 */ } };
                SetDock(_bWinMin, Dock.Right); titleRow.Children.Add(_bWinMin);
            }
            top.Children.Add(titleRow);

            // 甲板图顶栏的**机库容量**读数（用户 2026-10-15）
            _capTop.Foreground = Brush(0xFF9BD0FF);
            _capTop.LineHeight = 18f;
            _capTop.Margin = new Thickness(0f, 1f, 0f, 0f);
            top.Children.Add(_capTop);

            for (int i = 1; i <= 8; i++) _cntItems.Add(i.ToString());          // 数量下拉固定 1..8
            _countCombo.ItemsSource = new List<string>(_cntItems);
            SetupLoadoutCombo(_loadoutCombo);      // 挂载下拉：显示"名字 (还能装几套)" + 悬浮详情（照原版）
            // 挂载下拉与「机库进程表」共用同一个"选中挂载"（`DeckOpsDeckPanel.Ui(_deck).LoadoutName`）——
            // 小队/单机的"整备"都按它走。
            _loadoutCombo.SelectionChanged += (s, e) =>
            {
                if (_syncing || _loadoutCombo.SelectedIndex < 0) return;
                _loadoutPick = _loadoutCombo.SelectedIndex;
                if (_loadoutPick < _loadoutKeys.Count) DeckOpsDeckPanel.Ui(_deck).LoadoutName = _loadoutKeys[_loadoutPick];
            };

            // 出库条：**原版风格的下拉菜单**（用户要求：多选项菜单用下拉，不要 ◀▶ 循环按钮）
            var bar = new StackPanel { Orientation = Noesis.Orientation.Horizontal, Margin = new Thickness(0f, 4f, 0f, 0f) };
            bar.Children.Add(Label(DeckOpsUiText.T("Type", "类型", "Type")));
            // 机型条让**三分之一**给中队条（用户 2026-10-11："飞机名称的下拉条太宽了，中队又有点窄，
            // 飞机名称的条可以让三分之一给中队"）：原 200 的三分之一 ≈ 66 → 机型 134 / 中队 256（总宽不变）。
            _vehCombo.Width = 134f; _vehCombo.Height = 30f; _vehCombo.Margin = new Thickness(2f, 0f, 8f, 0f);
            _vehCombo.SelectionChanged += (s, e) => {
                if (_syncing) return;
                int i = _vehCombo.SelectedIndex;
                if (i >= 0 && i < _vehKeys.Count) DeckOpsDeckPanel.SetType(_deck, _vehKeys[i]);
                Refresh();
            };
            bar.Children.Add(_vehCombo);

            bar.Children.Add(Label(DeckOpsUiText.T("Squadron", "中队", "Squadron"), 40f));
            _sqCombo.Width = 256f; _sqCombo.Height = 30f; _sqCombo.Margin = new Thickness(2f, 0f, 8f, 0f);
            _sqCombo.SelectionChanged += (s, e) => {
                if (_syncing) return;
                int i = _sqCombo.SelectedIndex;
                if (i >= 0 && i < _sqKeys.Count) DeckOpsDeckPanel.SetSquadron(_deck, _sqKeys[i]);
                Refresh();
            };
            bar.Children.Add(_sqCombo);

            bar.Children.Add(Label(DeckOpsUiText.T("Elevator", "升降机", "Elevator"), 46f));
            _elCombo.Width = 180f; _elCombo.Height = 30f; _elCombo.Margin = new Thickness(2f, 0f, 8f, 0f);
            _elCombo.SelectionChanged += (s, e) => {
                if (_syncing) return;
                // 第 0 项是「自动选择」⇒ 模型下标 = 下拉下标 − 1
                DeckOpsDeckPanel.Ui(_deck).ElevIdx = _elCombo.SelectedIndex - 1;
                Refresh();
            };
            bar.Children.Add(_elCombo);

            bar.Children.Add(Label(DeckOpsUiText.T("Count", "数量", "Count"), 34f));
            _countCombo.Width = 60f; _countCombo.Height = 30f; _countCombo.Margin = new Thickness(2f, 0f, 8f, 0f);
            _countCombo.SelectionChanged += (s, e) => {
                if (_syncing) return;
                if (_countCombo.SelectedIndex >= 0) DeckOpsDeckPanel.Ui(_deck).Assign = _countCombo.SelectedIndex + 1;
                Refresh();
            };
            bar.Children.Add(_countCombo);

            var launch = new Button { Content = DeckOpsUiText.T("LaunchOrder", "出库", "Launch"), Width = 64f, Height = 30f, Margin = new Thickness(6f, 0f, 0f, 0f) };
            launch.Click += (s, e) =>
            {
                // ★ **这条顶栏的出库＝mod 的 30s CD 出库，强制空机**（用户 2026-10-12：
                //   "甲板图顶栏那个用 30s 出库的则是强制空机"）——**不**带挂载、也不吃机库整备单；
                //   要"像原版那样带选中挂载"的出库在**机库进程表**那颗按钮上（`armed: true`）。
                SetStatus(DeckOpsDeckPanel.RunLaunchOrder(_deck, false));
                Refresh();
            };
            bar.Children.Add(launch);
            top.Children.Add(bar);
            _topBar = top;
            Children.Add(top);

            /* ── 机库进程表的**原版风格顶栏**（用户 2026-10-12："把顶部的那条替换成原版那条"）──
             * 只在机库模式显示；同一时刻 mod 自己那条出库条（_topBar）收起。 */
            var hangarWrap = new StackPanel { Orientation = Noesis.Orientation.Vertical, Margin = new Thickness(6f, 4f, 6f, 2f) };
            hangarWrap.Children.Add(new TextBlock
            {
                Text = DeckOpsUiText.T("HangarPageTitle", "机库进程表", "Hangar progress"),
                Foreground = Brush(0xFFE8EEF5),
            });
            _hangarBar = new DeckOpsHangarBar(deck);
            hangarWrap.Children.Add(_hangarBar);
            SetDock(hangarWrap, Dock.Top);
            hangarWrap.Visibility = Visibility.Collapsed;
            _hangarTop = hangarWrap;
            Children.Add(hangarWrap);

            /* ── 底栏：说明 + 底图操作 ── */
            var bottom = new StackPanel { Orientation = Noesis.Orientation.Vertical, Margin = new Thickness(6f, 2f, 6f, 4f) };
            SetDock(bottom, Dock.Bottom);
            var bb = new StackPanel { Orientation = Noesis.Orientation.Horizontal };
            var again = new Button { Content = DeckOpsUiText.T("RebuildMap", "重渲染底图", "Redraw map"), Height = 30f, Margin = new Thickness(0f, 0f, 6f, 0f) };
            again.Click += (s, e) => { _map.InvalidateDeck(); Refresh(); };
            bb.Children.Add(again);
            var rot180 = new Button { Content = DeckOpsUiText.T("Rot180", "旋转 180°", "Rotate 180°"), Height = 30f, Margin = new Thickness(0f, 0f, 6f, 0f) };
            rot180.Click += (s, e) => { _map.Ccw = !_map.Ccw; _map.RebuildRotated(); };   // 顺/逆时针互换 = 图转 180°
            bb.Children.Add(rot180);
            var flip = new Button { Content = DeckOpsUiText.T("FlipMap", "横置翻转", "Flip map"), Height = 30f, Margin = new Thickness(0f, 0f, 6f, 0f) };
            flip.Click += (s, e) => { _map.FlipX = !_map.FlipX; _map.RebuildRotated(); };   // 镜像要重切贴图
            bb.Children.Add(flip);
            var zoom = new Button { Content = DeckOpsUiText.T("Zoom", "缩放", "Zoom"), Height = 30f };
            zoom.Click += (s, e) => { _map.CycleZoom(); _map.InvalidateVisual(); };
            bb.Children.Add(zoom);
            // 图例：色块 + 短标签（用户要求：不要"中文颜色+区域"那种说明）
            bb.Children.Add(new TextBlock { Text = "　", Foreground = Brush(0xFF8A97A6) });
            bb.Children.Add(Swatch(0xFFFFD24A, DeckOpsUiText.T("LgElevator", "升降机", "Elevator")));
            bb.Children.Add(Swatch(0xFF5AA2FF, DeckOpsUiText.T("LgLaunch", "起飞位", "Launch pt")));
            bb.Children.Add(Swatch(0xFFE066E0, DeckOpsUiText.T("LgRecovery", "降落点", "Recovery")));
            bb.Children.Add(Swatch(0xFF63B970, DeckOpsUiText.T("LgParking", "存放位", "Parking")));
            bb.Children.Add(Swatch(0xFFFFB347, DeckOpsUiText.T("LgFuel", "加油位", "Fuel")));
            bb.Children.Add(Swatch(0xFF45C8E8, DeckOpsUiText.T("LgRearm", "整备位", "Rearm")));
            bb.Children.Add(Swatch(0xFFFF735A, DeckOpsUiText.T("LgAircraft", "飞机", "Aircraft")));
            bb.Children.Add(Swatch(0xFF80E080, DeckOpsUiText.T("LgHelo", "直升机", "Helicopter")));
            bb.Children.Add(new TextBlock
            {
                Text = DeckOpsUiText.T("MapHint", "左键拖动平移，单击选中", "(drag = pan, click = select)"),
                Foreground = Brush(0xFF6F7C8A), Margin = new Thickness(10f, 4f, 0f, 0f)
            });
            bottom.Children.Add(bb);
            _mapBar = bb;

            /* ── **航空管制**的底栏（用户 2026-10-14："ATC 页面应该没有重渲染底图等按钮，
             *   改为左右切换显示距离档位"）：甲板图那一排（重渲染/旋转/翻转/缩放/图例）在 ATC 收起，
             *   换成 **◀ 档位 ▶**。档位 = 15 / 25 / 45 nm（`DeckOpsAtcView.Ranges`）。 ── */
            var atcBar = new StackPanel { Orientation = Noesis.Orientation.Horizontal };
            var rPrev = new Button { Content = "◀", Width = 34f, Height = 30f, Focusable = false, IsTabStop = false };
            rPrev.Click += (s, e) => { _atcView.StepRange(-1); _atcRangeText.Text = _atcView.RangeLabel(); };
            atcBar.Children.Add(rPrev);
            // ⚠ 这里**不能**读 `_atcView`（本行代码在它构造之前跑）—— 读数由 `ApplyMode()` 里统一刷新。
            _atcRangeText.Foreground = Brush(0xFFFFD24A);
            _atcRangeText.Margin = new Thickness(10f, 0f, 10f, 0f);
            _atcRangeText.Width = 78f;
            atcBar.Children.Add(_atcRangeText);
            var rNext = new Button { Content = "▶", Width = 34f, Height = 30f, Focusable = false, IsTabStop = false };
            rNext.Click += (s, e) => { _atcView.StepRange(1); _atcRangeText.Text = _atcView.RangeLabel(); };
            atcBar.Children.Add(rNext);
            atcBar.Children.Add(new TextBlock
            {
                Text = DeckOpsUiText.T("AtcRangeHint", "　左右切换显示距离", "  (distance range)"),
                Foreground = Brush(0xFF6F7C8A),
                Margin = new Thickness(8f, 6f, 0f, 0f),
            });
            atcBar.Visibility = Visibility.Collapsed;
            bottom.Children.Add(atcBar);
            _atcBar = atcBar;
            _note.Foreground = Brush(0xFF8A97A6); _note.TextWrapping = TextWrapping.Wrap; _note.Margin = new Thickness(0f, 3f, 0f, 0f);
            bottom.Children.Add(_note);
            /* ── **命令状态 + 三个面板切换按键**放**同一行**（用户 2026-10-13："将左下角三个按钮
             *   往上一行，和命令状态放一行"）：状态文字占满左边，三颗按钮靠右停靠。 ── */
            var statusRow = new DockPanel { Margin = new Thickness(0f, 2f, 0f, 0f) };
            _status.Foreground = Brush(0xFFB8E986); _status.TextWrapping = TextWrapping.Wrap;
            var modeRow = new DockPanel { LastChildFill = false };
            _bModeMap = ModeBtn(DeckOpsUiText.T("ModeMap", "甲板图", "Deck map"), Mode.Map);
            _bModeProg = ModeBtn(DeckOpsUiText.T("ModeProgress", "甲板进程表", "Deck progress"), Mode.Progress);
            _bModeHangar = ModeBtn(DeckOpsUiText.T("ModeHangar", "机库进程表", "Hangar progress"), Mode.Hangar);
            _bModeAtc = ModeBtn(DeckOpsUiText.T("ModeAtc", "航空管制", "Air control"), Mode.Atc);
            // 停靠顺序（从右往左）：航空管制 → 机库进程表 → 甲板进程表 → 甲板图
            SetDock(_bModeAtc, Dock.Right); modeRow.Children.Add(_bModeAtc);
            SetDock(_bModeHangar, Dock.Right); modeRow.Children.Add(_bModeHangar);
            SetDock(_bModeProg, Dock.Right); modeRow.Children.Add(_bModeProg);
            SetDock(_bModeMap, Dock.Right); modeRow.Children.Add(_bModeMap);
            // ★ **「单独窗口」按钮：摆在「甲板图」左边**（用户 2026-10-16）。`Dock.Right` 按加入顺序
            //   从右往左排 ⇒ 后加的落在更左边。只在原版宿主那份显示（独立窗口里点了没意义）。
            if (!_detached)
            {
                var bDetach = new Button
                {
                    Content = DeckOpsUiText.T("DetachWindow", "单独窗口", "Detach"),
                    Height = 30f, Margin = new Thickness(0f, 2f, 0f, 0f),
                    Focusable = false, IsTabStop = false
                };
                bDetach.Click += (s2, e2) => { try { DeckOpsDetachedWindows.Toggle(_deck); } catch { /* 忽略 */ } };
                SetDock(bDetach, Dock.Right); modeRow.Children.Add(bDetach);
            }
            SetDock(modeRow, Dock.Right);
            statusRow.Children.Add(modeRow);
            statusRow.Children.Add(_status);        // 最后一个 = 填满左边那块
            bottom.Children.Add(statusRow);

            Children.Add(bottom);

            /* ── 右栏：**指令在上、飞机列表在下**，并套一层 ScrollViewer ──
             * 用户 2026-10-10："ui 里压根没显示整备的下滑栏" —— 原因是右栏内容超高被裁掉，
             * 挂载下拉排在列表下面根本露不出来。现在指令排在前面 + 整栏可滚动。 */
            var rightFlow = new StackPanel { Orientation = Noesis.Orientation.Vertical, Width = 232f, Margin = new Thickness(4f, 0f, 0f, 0f) };
            rightFlow.Children.Add(Section(DeckOpsUiText.T("ForThisAircraft", "单机指令", "This aircraft")));
            _selText.Foreground = Brush(0xFFE8EEF5); _selText.TextWrapping = TextWrapping.Wrap;
            rightFlow.Children.Add(_selText);
            _statText.Foreground = Brush(0xFF9BD0FF); _statText.TextWrapping = TextWrapping.Wrap;
            _statText.Margin = new Thickness(0f, 2f, 0f, 2f);
            rightFlow.Children.Add(_statText);
            _cmdRow.Orientation = Noesis.Orientation.Vertical;
            BuildCmdRow();                                   // 指令控件只建一次（下拉才不会闪）
            rightFlow.Children.Add(_cmdRow);

            // 右下角空白处：**选中飞机正在做什么**（用户 2026-10-10 要求）
            rightFlow.Children.Add(Section(DeckOpsUiText.T("DoingWhat", "当前作业", "Doing now")));
            _opText.Foreground = Brush(0xFFB8E986);
            _opText.TextWrapping = TextWrapping.Wrap;
            _opText.Margin = new Thickness(0f, 2f, 0f, 6f);
            rightFlow.Children.Add(_opText);
            // 「视线跟随」**开关**（用户 2026-10-11："改成开关，开后始终朝向当前选择的飞机；
            //   没有选就等同于关；关就恢复"）：勾上＝每帧让镜头朝**选中那架**；换选/取消选立刻跟着变。
            // 只改相机**朝向**，**不改游戏选中单位**（用原版 Follow 会把单位面板切走，见 DeckOpsCameraFollow）。
            _bFollow = Chk(DeckOpsUiText.T("CamFollow", "镜头跟随飞机", "Camera follows aircraft"), DeckOpsCameraFollow.Enabled, on =>
            {
                DeckOpsCameraFollow.Enabled = on;
                SetStatus(on ? DeckOpsUiText.T("CamFollowOn", "镜头跟随飞机：开", "Camera follows aircraft: on") : DeckOpsUiText.T("CamFollowOff", "镜头跟随飞机：关", "Camera follows aircraft: off"));
            });
            rightFlow.Children.Add(_bFollow);

            var right = new ScrollViewer { Content = rightFlow, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            SetDock(right, Dock.Right);
            _bMove = Btn(DeckOpsUiText.T("MoveTo", "转移至…", "Move to…"), () => {
                if (_sel == null) return;
                _map.PickMode = true;
                SetStatus(DeckOpsUiText.T("PickSpot", "请在甲板图上选择位置", "Click a spot"));
            });
            rightFlow.Children.Add(_bMove);
            rightFlow.Children.Add(Btn(DeckOpsUiText.T("CancelPick", "取消选择", "Cancel target"), () => { _map.PickMode = false; _toggleLaunchMode = false; SetStatus(""); }));
            // 「点位开关」（用户 2026-10-11，2026-10-19 加入升降机）：按下后再点地图上的
            // **起飞位 / 降落位 / 升降机**就切换它的开/关（同一颗按键）。
            // 关掉的起飞位不能派飞机去、关掉的降落位不能用来降落、关掉的升降机不接收新派入；
            // **开着**的点位与互斥的存放位/停机位冲突（停机会被拒）。
            rightFlow.Children.Add(Btn(DeckOpsUiText.T("TogglePointMode", "点位开关（起降位/升降机）", "Toggle points (launch/recovery/elevator)"), () => {
                _toggleLaunchMode = true;
                _map.PickMode = true;
                SetStatus(DeckOpsUiText.T("PickPointToggle", "请在甲板图上选择起飞位、降落位或升降机", "Click a launch, recovery point or elevator"));
            }));
            // 《自动清空着舰区》勾选（用户 2026-10-11："做成面板里的勾选选项"）——
            // 着舰停稳后**自动**把飞机派往最近的、有滑行路线的空闲存放位/停机位
            // （带 `DeckOpsPreferParking` 标记的优先，见 `DeckOpsApproach.TryAutoClearLandingArea`）。
            // 初始状态取 cfg（代码默认关）；勾选只改**运行时**这一份，不写回 cfg（想开机就带，改 cfg 那行）。
            CheckBox autoParkChk = null, autoRecallChk = null;
            autoParkChk = Chk(DeckOpsUiText.T("AutoClear", "自动清空着舰区", "Auto-clear runway"), AutoClearOfCfg(), v =>
            {
                try
                {
                    var c = FlightDeckOpsConfig.Loaded;
                    if (c != null)
                    {
                        c.AutoClearLandingArea = v;
                        if (v) c.AutoRecallToHangar = false;   // 与自动回收互斥
                    }
                }
                catch { /* 忽略 */ }
                if (v && autoRecallChk != null) autoRecallChk.IsChecked = false;
                SetStatus(v ? DeckOpsUiText.T("AutoClearOn", "自动清空着舰区：开（自动回收已关）", "Auto-clear runway: on (auto-recall off)")
                            : DeckOpsUiText.T("AutoClearOff", "自动清空着舰区：关", "Auto-clear runway: off"));
            });
            rightFlow.Children.Add(autoParkChk);
            // 《降落后自动回收入库》（2026-10-18）：与自动清空着舰区互斥；到梯即入库
            autoRecallChk = Chk(DeckOpsUiText.T("AutoRecall", "降落后自动回收入库", "Auto-recall to hangar"), AutoRecallOfCfg(), v =>
            {
                try
                {
                    var c = FlightDeckOpsConfig.Loaded;
                    if (c != null)
                    {
                        c.AutoRecallToHangar = v;
                        if (v) c.AutoClearLandingArea = false;   // 与自动停机互斥
                    }
                }
                catch { /* 忽略 */ }
                if (v && autoParkChk != null) autoParkChk.IsChecked = false;
                SetStatus(v ? DeckOpsUiText.T("AutoRecallOn", "降落后自动回收入库：开（自动清空着舰区已关）", "Auto-recall to hangar: on (auto-clear off)")
                            : DeckOpsUiText.T("AutoRecallOff", "降落后自动回收入库：关", "Auto-recall to hangar: off"));
            });
            rightFlow.Children.Add(autoRecallChk);
            _rightCmd = right;
            // 《到达加油位自动加油》（用户 2026-10-13）：勾上＝飞机开到加油位就自动开加（默认开，＝一直以来的行为）；
            // 取消后只是停在那儿，要按面板上的「加油」才加。初始状态取 cfg，勾选只改**运行时**这一份。
            rightFlow.Children.Add(Chk(DeckOpsUiText.T("AutoRefuel", "到达加油位自动加油", "Auto-refuel on arrival"),
                AutoRefuelOfCfg(), v =>
                {
                    try { var c = FlightDeckOpsConfig.Loaded; if (c != null) c.AutoRefuelOnArrival = v; }
                    catch { /* 忽略 */ }
                    SetStatus(v ? DeckOpsUiText.T("AutoRefuelOn", "到达加油位自动加油：开", "Auto-refuel on arrival: on")
                                : DeckOpsUiText.T("AutoRefuelOff", "到达加油位自动加油：关", "Auto-refuel on arrival: off"));
                }));
            // 《到达起飞位自动起飞》（用户 2026-10-17，默认开）：关掉后飞机滑到起飞位只停着待命，
            // 要在右栏/右键菜单按「起飞」才放飞。初始状态取 cfg，勾选只改**运行时**这一份。
            rightFlow.Children.Add(Chk(DeckOpsUiText.T("AutoLaunch", "到达起飞位自动起飞", "Auto-launch on arrival"),
                AutoLaunchOfCfg(), v =>
                {
                    try { var c = FlightDeckOpsConfig.Loaded; if (c != null) c.AutoLaunchOnArrival = v; }
                    catch { /* 忽略 */ }
                    SetStatus(v ? DeckOpsUiText.T("AutoLaunchOn", "到达起飞位自动起飞：开", "Auto-launch on arrival: on")
                                : DeckOpsUiText.T("AutoLaunchOff", "到达起飞位自动起飞：关（停在起飞位待命）", "Auto-launch on arrival: off (hold on launch point)"));
                }));
            Children.Add(right);

            /* ── 甲板进程表的右栏：上下滚动名单（用户 2026-10-12）── */
            _progList = new DeckOpsProgressList(deck, ob =>
            {
                _sel = ob; _map.Selected = ob; _map.SelectedSquad = null;   // 点单架 → 撤掉整队高亮
                SetStatus(DeckOpsUiText.T("Selected", "选中 ", "Selected ") + NameOf(ob));
                Refresh();
            }, OnAircraftRightClick);      // 名单里右键 → 同一份右键菜单

            // **点组头＝选中整队**（组内全部高亮；当前选中落到第一架）
            _progList.OnSquadClick = (vehs, f) =>
            {
                try
                {
                    if (vehs != null && vehs.Count > 0) { _sel = vehs[0]; _map.Selected = _sel; }
                    _map.SelectedSquad = f;                        // 地图上把整队都描白边
                    SetStatus(DeckOpsUiText.Fill("SquadSelected", "选中小队：${Name}，共 ${N} 架", "squad selected: ${Name} (${N})",
                        "Name", SquadName(f), "N", (vehs != null ? vehs.Count : 0).ToString()));
                }
                catch { /* 忽略 */ }
            };
            // **右键组头＝小队菜单**（去起飞位 / 整备）
            _progList.OnSquadContext = (vehs, f) =>
            {
                try
                {
                    // 「整备」要**挂载子菜单**（用户 2026-10-14）：用**长机**的机型取挂载清单
                    // —— 与单机右键、甲板图右栏那个下拉是同一份数据（`LoadoutChoices`）。
                    List<DeckOpsLoadoutChoice> squadLoadouts = null;
                    try
                    {
                        var lead = SquadLeader(f, vehs);
                        DeckOpsAircraft le;
                        if (lead != null && FlightDeckOpsRuntime.TryGet(lead, out le) && le != null)
                        {
                            List<string> dummy;
                            squadLoadouts = LoadoutChoices(le, out dummy);
                        }
                    }
                    catch { /* 拿不到就走旧的单颗按钮 */ }

                    bool ok = DeckOpsVanillaContextMenu.ShowSquad(SquadName(f),
                        // 同一颗菜单项按状态换语义（用户 2026-10-17）：
                        //   起飞位待命 → 起飞；代办中 → 取消代办；其余 → 前往起飞位。
                        () => SquadOrder(vehs, ent => DeckOpsZones.IsWaitingForLaunch(ent)
                                ? DeckOpsZones.CancelLaunchWait(ent)
                                : (ent.Phase == DeckOpsPhase.AtLaunchReady
                                    ? DeckOpsZones.LaunchFromLaunchPoint(ent)
                                    : DeckOpsZones.AssignLaunch(ent)),
                            DeckOpsUiText.T("Launch", "前往起飞位", "Launch")),
                        // key："" = 默认挂载、"Empty" = 空机，其余是挂载内部名（与单机那条一致）
                        key => SquadOrder(vehs, ent => DeckOpsZones.AssignRearming(ent, key), DeckOpsUiText.T("Rearm", "整备", "Rearm")),
                        // 去整备位 / 去加油位：给队里每架自动找最近的可用点（不指定挂载；挂载到了再选）。
                        // 已经在该功能位子上的会被拒（`GoTo*` 那两颗的语义）。
                        () => SquadOrder(vehs, ent => DeckOpsZones.GoToRearming(ent), DeckOpsUiText.T("GoRearmSpot", "前往整备位", "To rearm spot")),
                        () => SquadOrder(vehs, ent => DeckOpsZones.GoToFueling(ent), DeckOpsUiText.T("GoFuelSpot", "前往加油位", "To fuel spot")),
                        () => SquadOrder(vehs, ent => DeckOpsZones.GoToElevator(ent), DeckOpsUiText.T("GoElevSpot", "前往升降机", "To elevator")),
                        squadLoadouts);
                    if (!ok) SetStatus(DeckOpsUiText.T("MenuUnavailable", "右键菜单不可用", "(context menu unavailable)"));
                }
                catch { /* 忽略 */ }
            };
            var progView = new ScrollViewer { Content = _progList, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            // 进程表**顶栏**也挂一条同样的容量读数（用户 2026-10-15）—— 所以要包一层 DockPanel：
            // 顶上一行读数、下面才是滚动名单。
            _capProg.Foreground = Brush(0xFF9BD0FF);
            _capProg.LineHeight = 18f;
            _capProg.Margin = new Thickness(4f, 0f, 0f, 2f);
            var progPane = new DockPanel { Width = 232f, Margin = new Thickness(4f, 0f, 0f, 0f) };
            SetDock(_capProg, Dock.Top); progPane.Children.Add(_capProg);
            progPane.Children.Add(progView);                 // 最后一个子元素填满
            SetDock(progPane, Dock.Right);
            progPane.Visibility = Visibility.Collapsed;
            _rightProg = progPane;
            Children.Add(progPane);

            /* ── 第四个面板「航空管制」的右栏名单（用户 2026-10-13）──
             * 与甲板进程表**同一套**折叠/选中机制（同一个 `DeckOpsProgressList` 类，只是名单来源换成
             * "本舰 18 nm 内的飞机"）。 */
            _atcList = new DeckOpsProgressList(deck, ob =>
            {
                _sel = ob; _atcView.Selected = ob; _atcView.SelectedSquad = null;
                SetStatus(DeckOpsUiText.T("Selected", "选中 ", "Selected ") + NameOf(ob));
                Refresh();
            }, OnAtcRightClick, atc: true);
            _atcList.AtcSource = () => AtcAircraft();
            _atcList.OnSquadClick = (vehs, f) =>
            {
                try
                {
                    // 选中小队 → 当前选中落到**长机**（命令也发给长机，见 `OnAtcContext`）
                    var lead = SquadLeader(f, vehs);
                    if (lead != null) { _sel = lead; _atcView.Selected = lead; }
                    _atcView.SelectedSquad = f;
                    SetStatus(DeckOpsUiText.Fill("SquadSelected", "选中小队：${Name}，共 ${N} 架", "squad selected: ${Name} (${N})",
                        "Name", SquadName(f), "N", (vehs != null ? vehs.Count : 0).ToString()));
                }
                catch { /* 忽略 */ }
            };
            // 右键组头＝**对小队下飞行命令**（用户 2026-10-13）：命令发给**长机**（菜单项的 `veh` 就是长机）。
            // ⚠ **不再顺手"召回"**（用户 2026-10-14："右键想改高度，会给我的路点删掉"）：
            //   召回＝`ReturnToFormation` ⇒ 原版会 `RemoveWaypoints()`，右键开个菜单就把刚放的路点清了。
            //   要召回请用菜单里的「返回编队」/「脱离编队」，别再拿"开菜单"当命令发。
            _atcList.OnSquadContext = (vehs, f) =>
            {
                try
                {
                    var lead = SquadLeader(f, vehs);
                    if (lead == null) return;
                    _sel = lead; _atcView.Selected = lead; _atcView.SelectedSquad = f;
                    ShowAtcMenu(lead);                 // 右键只开菜单；召回在"点中菜单项"时发生
                }
                catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 航空管制小队右键异常: " + e.Message); }
            };
            /* 右栏**最顶上**的小队状态栏（用户 2026-10-14："需要在右边栏的最顶上加上小队状态栏，
             * 飞机类型、队内数量、当前设置的速度档位、高度"）——固定在上面，名单在下面滚动。 */
            _atcSquad.Foreground = Brush(0xFF9BD0FF);
            _atcSquad.TextWrapping = TextWrapping.Wrap;
            _atcSquad.LineHeight = 20f;
            _atcSquad.Margin = new Thickness(4f, 2f, 4f, 4f);
            _atcSquad.Visibility = Visibility.Collapsed;
            var atcPane = new DockPanel { Width = 232f, Margin = new Thickness(4f, 0f, 0f, 0f) };
            SetDock(_atcSquad, Dock.Top); atcPane.Children.Add(_atcSquad);
            var atcView = new ScrollViewer { Content = _atcList, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            atcPane.Children.Add(atcView);                  // 最后一个子元素填满
            SetDock(atcPane, Dock.Right);
            atcPane.Visibility = Visibility.Collapsed;
            _rightAtc = atcPane;
            Children.Add(atcPane);

            /* ── 机库进程表的右栏：原版那份任务名单（用户 2026-10-12）── */
            _taskList = new DeckOpsTaskList(deck);
            var taskView = new ScrollViewer { Content = _taskList, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Width = 232f, Margin = new Thickness(4f, 0f, 0f, 0f) };
            SetDock(taskView, Dock.Right);
            taskView.Visibility = Visibility.Collapsed;
            _rightHangar = taskView;
            Children.Add(taskView);

            /* ── 第四个面板：**航空管制**态势图（用户 2026-10-13）──
             * 放在甲板图**之前**（两者互斥显示，甲板图仍是"最后一个子元素＝填满"的那个）。 */
            _atcView = new DeckOpsAtcView(deck);
            _atcView.Margin = new Thickness(6f, 2f, 4f, 2f);
            _atcView.OnStatus = SetStatus;
            _atcView.OnPick = ob =>
            {
                _sel = ob; _atcView.Selected = ob; _atcView.SelectedSquad = null;
                SetStatus(DeckOpsUiText.T("Selected", "选中 ", "Selected ") + NameOf(ob));
                Refresh();
            };
            _atcView.OnContext = OnAtcContext;
            _atcView.OnWaypoint = OnAtcWaypoint;
            SetDock(_atcView, Dock.Left);
            _atcView.Visibility = Visibility.Collapsed;
            Children.Add(_atcView);

            /* ── 中间：地图 ── */
            _map = new DeckOpsMapView(deck);
            _map.Margin = new Thickness(6f, 2f, 4f, 2f);
            _map.OnAircraftPicked = ob => { _sel = ob; _map.Selected = ob; _map.SelectedSquad = null; SetStatus(DeckOpsUiText.T("Selected", "选中 ", "Selected ") + NameOf(ob)); Refresh(); };
            _map.OnAircraftRightClick = OnAircraftRightClick;
            _map.OnPointsRightClick = OnPointsRightClick;
            _map.OnSpotPicked = (kind, sec) => OnSpotPicked(kind, sec);
            _map.OnStatus = SetStatus;

            var center = new Grid();
            center.Children.Add(_map);
            Children.Add(center);

            ApplyMode();
            Refresh();
        }

        /* ── 三个显示面板的切换（用户 2026-10-12） ── */

        private Button ModeBtn(string text, Mode m)
        {
            var b = new Button { Content = text, Height = 30f, Margin = new Thickness(6f, 0f, 0f, 0f), Focusable = false, IsTabStop = false };
            b.Click += (s, e) => { _mode = m; ApplyMode(); Refresh(); };
            return b;
        }

        /// <summary>按当前模式切各栏的可见性 + 地图的路径画法 + 高亮当前那颗按钮。</summary>
        private void ApplyMode()
        {
            try
            {
                bool map = _mode == Mode.Map, prog = _mode == Mode.Progress, hangar = _mode == Mode.Hangar,
                     atc = _mode == Mode.Atc;
                // 航空管制：**去掉顶栏**（用户 2026-10-13）；也不显示底图与甲板图标
                if (_topBar != null) _topBar.Visibility = (hangar || atc) ? Visibility.Collapsed : Visibility.Visible;
                if (_hangarTop != null) _hangarTop.Visibility = hangar ? Visibility.Visible : Visibility.Collapsed;
                if (_rightCmd != null) _rightCmd.Visibility = map ? Visibility.Visible : Visibility.Collapsed;
                if (_rightProg != null) _rightProg.Visibility = prog ? Visibility.Visible : Visibility.Collapsed;
                if (_rightHangar != null) _rightHangar.Visibility = hangar ? Visibility.Visible : Visibility.Collapsed;
                if (_rightAtc != null) _rightAtc.Visibility = atc ? Visibility.Visible : Visibility.Collapsed;
                if (_atcView != null) _atcView.Visibility = atc ? Visibility.Visible : Visibility.Collapsed;
                if (_map != null) _map.Visibility = atc ? Visibility.Collapsed : Visibility.Visible;
                // 底栏：甲板图那一排（重渲染底图/旋转/翻转/缩放/图例）只在甲板图与进程表出现；
                // ATC 换成"左右切换显示距离档位"那一行（用户 2026-10-14）。
                if (_mapBar != null) _mapBar.Visibility = atc ? Visibility.Collapsed : Visibility.Visible;
                if (_atcBar != null) _atcBar.Visibility = atc ? Visibility.Visible : Visibility.Collapsed;
                if (_note != null) _note.Visibility = atc ? Visibility.Collapsed : Visibility.Visible;
                if (_atcRangeText != null && _atcView != null) _atcRangeText.Text = _atcView.RangeLabel();
                // 地图：甲板图只画**选中那架**的路径；甲板进程表画**所有**在走路径（降落橙线）
                if (_map != null) _map.ShowAllPaths = prog;
                Highlight(_bModeMap, map); Highlight(_bModeProg, prog); Highlight(_bModeHangar, hangar);
                Highlight(_bModeAtc, atc);
            }
            catch { /* 忽略 */ }
        }

        private static void Highlight(Button b, bool on)
        {
            try { if (b != null) b.Foreground = on ? Brush(0xFFFFD24A) : Brush(0xFFB8C4D0); }
            catch { /* 忽略 */ }
        }

        /// <summary>地图上右键一架飞机：先选中它，再弹**原版形式的右键菜单**（用户 2026-10-12）。</summary>
        private void OnAircraftRightClick(ObjectBase veh)
        {
            try
            {
                if (veh == null) return;
                _sel = veh; _map.Selected = veh;
                DeckOpsAircraft ent;
                if (!FlightDeckOpsRuntime.TryGet(veh, out ent) || ent == null) { SetStatus(DeckOpsUiText.T("Selected", "选中 ", "Selected ") + NameOf(veh)); Refresh(); return; }
                SetStatus(DeckOpsUiText.T("Selected", "选中 ", "Selected ") + NameOf(veh));
                bool ok = DeckOpsVanillaContextMenu.Show(ent,
                    moveTo: () => { _map.PickMode = true; SetStatus(DeckOpsUiText.T("PickSpot", "请在甲板图上选择位置", "Click a spot")); },
                    fuel:   () => RunCmd(DeckOpsUiText.T("Fuel", "加油", "Refuel"), () => DeckOpsZones.AssignFueling(ent)),
                    rearm:  key => RunCmd(DeckOpsUiText.T("Rearm", "整备", "Rearm"), () => DeckOpsZones.AssignRearming(ent, key)),
                    launch: () => RunCmd(DeckOpsUiText.T("Launch", "前往起飞位", "Launch"), () => DeckOpsZones.AssignLaunch(ent)),
                    recall: () => RunCmd(DeckOpsUiText.T("Recall", "回收至机库", "Recall to hangar"), () => DeckOpsLanding.RecallToHangar(ent)),
                    elevator: () => RunCmd(DeckOpsUiText.T("GoElevSpot", "前往升降机", "To elevator"), () => DeckOpsZones.GoToElevator(ent)),
                    goRearm: () => RunCmd(DeckOpsUiText.T("GoRearmSpot", "前往整备位", "To rearm spot"), () => DeckOpsZones.GoToRearming(ent)),
                    goFuel:  () => RunCmd(DeckOpsUiText.T("GoFuelSpot", "前往加油位", "To fuel spot"), () => DeckOpsZones.GoToFueling(ent)),
                    pause:   () => RunCmd(DeckOpsUiText.T("BtnPause", "暂停滑行", "Pause taxi"), () => DeckOpsMove.Pause(ent)),
                    resume:  () => RunCmd(DeckOpsUiText.T("BtnResume", "继续滑行", "Resume taxi"), () => DeckOpsMove.Resume(ent)),
                    back:    () => RunCmd(DeckOpsUiText.T("BtnBack", "倒车回出发点", "Back to origin"), () => DeckOpsMove.ReturnToOrigin(ent)));
                if (!ok && _map != null) _map.Note = DeckOpsUiText.T("MenuUnavailable", "右键菜单不可用", "(context menu unavailable)");
                Refresh();
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 右键飞机异常: " + e.Message); }
        }

        /* ══════════════════════════════════════════════════════════════════
         *  **航空管制**（用户 2026-10-13 第四个面板）
         * ══════════════════════════════════════════════════════════════════ */

        /// <summary>图上 / 名单里收录的飞机：**本舰所属、水平距离在 18 海里以内**。</summary>
        private const float AtcRangeNm = 18f;

        private List<ObjectBase> AtcAircraft()
        {
            var res = new List<ObjectBase>();
            try
            {
                var ship = _deck != null ? _deck._baseObject : null;
                if (ship == null || ship.transform == null) return res;
                var src = ship._childAircraft;
                if (src == null) return res;
                var c = ship.transform.position;
                float maxU = AtcRangeNm * DeckOpsAtcView.UnitsPerNm;
                for (int i = 0; i < src.Count; i++)
                {
                    var a = src[i];
                    if (a == null || a.transform == null) continue;
                    try { if (a.IsDestroyed) continue; } catch { }
                    if (DeckOpsAtcView.OnDeck(a, c)) continue;      // 甲板上的（起飞前/降落后）不列
                    var d = a.transform.position - c; d.y = 0f;
                    if (d.magnitude <= maxU) res.Add(a);
                }
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 航空管制名单异常: " + e.Message); }
            return res;
        }

        /// <summary>
        /// 右栏最顶上的**小队状态栏**（用户 2026-10-14）：选中整队时显示
        /// 「机型 · 队内数量 · 当前速度档 · 高度」。没选队的时候显示被选中的那一架的同样信息。
        /// </summary>
        private void RefreshAtcSquadBar()
        {
            try
            {
                if (_atcSquad == null) return;
                var f = _atcView != null ? _atcView.SelectedSquad : null;
                var list = new List<ObjectBase>();

                if (f != null)
                {
                    try
                    {
                        var sts = f.Stations;
                        if (sts != null)
                            for (int i = 0; i < sts.Count; i++)
                            {
                                var u = sts[i] != null ? sts[i].UnitObject : null;
                                if (u != null) list.Add(u);
                            }
                    }
                    catch { /* 忽略 */ }
                }
                if (list.Count == 0 && _sel != null) list.Add(_sel);

                if (list.Count == 0)
                {
                    _atcSquad.Text = DeckOpsUiText.T("AtcNoSquad", "未选中小队", "no formation selected");
                    _atcSquad.Visibility = Visibility.Visible;
                    return;
                }

                var lead = list[0];
                string type = DeckOpsProgressList.TypeTextOf(_deck, lead);
                // 速度档 = 长机当前档位；高度 = 长机的高度（都是"当前"值，随刷新走）
                string spd = MachTextOf(lead);
                string alt = AltTextOf(lead);
                // 单行（靠 TextWrapping 自动折行，ini 里也没法写换行）
                _atcSquad.Text = DeckOpsUiText.Fill("AtcSquadBar",
                    "小队：${T}　${N} 架　速度 ${S}　高度 ${A}",
                    "Flight: ${T}  (${N})  Speed ${S}  Alt ${A}",
                    "T", type, "N", list.Count.ToString(), "S", spd, "A", alt);
                _atcSquad.Visibility = Visibility.Visible;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 小队状态栏异常: " + e.Message);
                try { _atcSquad.Visibility = Visibility.Collapsed; } catch { }
            }
        }

        /// <summary>当前速度档（Mach 序号 + 值，例如 "M0.8"；取不到就 "—"）。</summary>
        internal static string MachTextOf(ObjectBase veh)
        {
            try
            {
                var ac = veh as Aircraft;
                if (ac != null && ac.Ap != null && ac.Ap._speedValuesInMach != null)
                {
                    int i = Mathf.Clamp(ac._telegraph, 0, ac.Ap._speedValuesInMach.Length - 1);
                    return "M" + ac.Ap._speedValuesInMach[i].ToString("0.##");
                }
            }
            catch { /* 忽略 */ }
            return "—";
        }

        /// <summary>当前高度（ft）。</summary>
        internal static string AltTextOf(ObjectBase veh)
        {
            try { return (veh.DesiredAltitude.Value * 220.47266f).ToString("0") + " ft"; }
            catch { return "—"; }
        }

        /// <summary>编队**长机**（拿不到编队对象时退化成队里第一架）。</summary>
        private static ObjectBase SquadLeader(UnitFormation f, IReadOnlyList<ObjectBase> vehs)
        {
            try
            {
                if (f != null)
                {
                    var st = f.LeaderStation;
                    if (st != null && st.UnitObject != null) return st.UnitObject;
                }
            }
            catch { /* 忽略 */ }
            if (vehs != null)
            {
                for (int i = 0; i < vehs.Count; i++) { try { if (vehs[i] != null && vehs[i].IsFormationLeader) return vehs[i]; } catch { } }
                if (vehs.Count > 0) return vehs[0];
            }
            return null;
        }

        /// <summary>
        /// **把僚机召回编队**（用户 2026-10-13 提出、2026-10-14 修正口径）：
        /// "选中小队发布命令时，会先召回小队内的飞机" —— 但**只召回僚机**。
        ///
        /// ⚠ **长机不召回**（用户 2026-10-14："还是需要召回，但是只有僚机需要召回"）：
        /// 命令是发给长机的（菜单里的高度/速度/路点都作用在长机身上），而召回＝
        /// `UnitFormation.ReturnToFormation` ⇒ 原版第一件事就是 `RemoveWaypoints()`，
        /// 把长机刚拿到的路点清掉 —— 上一版就是栽在这里（"右键改高度会把路点删掉"）。
        /// 僚机召回是对的：它们本来就该跟着长机飞，各自挂着的旧路点该清掉。
        /// </summary>
        private void RecallSquad(UnitFormation f)
        {
            int n = 0;
            try
            {
                var sts = f != null ? f.Stations : null;
                if (sts == null) return;
                var lead = SquadLeader(f, null);
                for (int i = 0; i < sts.Count; i++)
                {
                    var u = sts[i] != null ? sts[i].UnitObject : null;
                    if (u == null || ReferenceEquals(u, lead)) continue;      // ★ 长机跳过
                    if (DeckOpsFlight.ReturnToFormation(u)) n++;
                }
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 召回僚机异常: " + e.Message); }
            if (n > 0)
                SetStatus(DeckOpsUiText.Fill("AtcRecalled", "已召回僚机 ${N} 架", "recalled ${N} wingmen", "N", n.ToString()));
        }

        /// <summary>
        /// 这架**现在能不能操作**。用户 2026-10-14："选择的飞机降落锁定后不能点操作"
        /// —— 归 mod 管的飞机在降落锁定 / 作业中时 `CanAcceptOrders` 为假，这里直接**不弹菜单**，
        /// 并在状态栏说明原因（比"菜单项变灰"更清楚）。
        /// </summary>
        private bool AtcCanOperate(ObjectBase target)
        {
            if (target == null) return false;
            if (DeckOpsFlight.CanOperate(target)) return true;
            string why = DeckOpsFlight.BlockReason(target);
            if (string.IsNullOrEmpty(why)) why = DeckOpsUiText.T("AtcLockedShort", "已被锁定", "locked");
            SetStatus(DeckOpsUiText.Fill("AtcLocked", "${Name} 当前不能接受操作：${Why}",
                "${Name}: cannot accept orders — ${Why}", "Name", NameOf(target), "Why", why));
            return false;
        }

        /// <summary>弹出"飞行操作"菜单（高度 / 速度 / 盘旋等待 / 返回基地 / 返回编队 / 清除航线）。</summary>
        private void ShowAtcMenu(ObjectBase veh)
        {
            if (veh == null) return;
            if (!AtcCanOperate(veh)) { Refresh(); return; }
            // ★ **召回的时机＝真正下令那一刻**（用户 2026-10-14："应该我下指令才召回，而不是我右键就直接召回了"）：
            //   右键只是开菜单（什么都不该动）；点中菜单里哪一项，才先召回僚机、再执行那一条。
            var f = _atcView.SelectedSquad;
            Action before = f != null ? (Action)(() => RecallSquad(f)) : null;
            bool ok = DeckOpsVanillaContextMenu.ShowFlight(veh, before);
            if (!ok) SetStatus(DeckOpsUiText.T("MenuUnavailable", "右键菜单不可用", "(context menu unavailable)"));
            Refresh();
        }

        /// <summary>
        /// 图上右键一架（`DeckOpsAtcView.OnContext`）：选中小队时菜单发给**长机**，否则发给这一架。
        ///
        /// ⚠ **右键本身什么都不做**（用户 2026-10-14："应该我下指令才召回，而不是我右键就直接召回了"）：
        /// 召回挂在菜单项的**执行**上（`ShowAtcMenu` 传的 `before`），点中哪一项才召回僚机 + 执行。
        /// </summary>
        private void OnAtcContext(ObjectBase veh)
        {
            try
            {
                if (veh == null) return;
                _sel = veh; _atcView.Selected = veh;
                var f = _atcView.SelectedSquad;
                var target = veh;
                if (f != null)
                {
                    var lead = SquadLeader(f, null);
                    if (lead != null) target = lead;
                }
                ShowAtcMenu(target);
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 航空管制右键异常: " + e.Message); }
        }

        /// <summary>名单里右键一架：与图上一样走"飞行操作"菜单。</summary>
        private void OnAtcRightClick(ObjectBase veh)
        {
            try
            {
                if (veh == null) return;
                _sel = veh; _atcView.Selected = veh;
                // 名单里点单架 ⇒ 撤掉"整队选中"，命令就发给这一架
                _atcView.SelectedSquad = null;
                ShowAtcMenu(veh);
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 航空管制名单右键异常: " + e.Message); }
        }

        /// <summary>Ctrl+右键＝指定路点；Shift+右键＝连续放置路点（都是原版做法）。</summary>
        private void OnAtcWaypoint(GeoPosition geo, bool append)
        {
            try
            {
                ObjectBase target = _sel;
                var f = _atcView.SelectedSquad;
                if (f != null)
                {
                    // 选中小队：**先召回僚机**（让它们跟着长机飞），命令发给**长机**。
                    // ⚠ 长机不召回（用户 2026-10-14："只有僚机需要召回"）—— 召回它会清掉刚放的路点。
                    var lead = SquadLeader(f, null);
                    if (lead != null) target = lead;
                    RecallSquad(f);
                }
                if (target == null)
                {
                    SetStatus(DeckOpsUiText.T("AtcNeedSel", "请先选中一架飞机", "Select an aircraft first"));
                    return;
                }
                if (!AtcCanOperate(target)) { Refresh(); return; }   // 降落锁定 / 作业中 → 不下令
                bool ok = DeckOpsFlight.AssignWaypoint(target, geo, append);
                SetStatus(ok
                    ? DeckOpsUiText.T(append ? "AtcWpAdd" : "AtcWpSet", append ? "已追加路点：" : "已指定路点：",
                                      append ? "waypoint appended: " : "waypoint set: ") + NameOf(target)
                    : DeckOpsUiText.T("AtcWpFail", "路点下达失败", "waypoint failed"));
                Refresh();
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 航空管制路点异常: " + e.Message); }
        }

        /// <summary>
        /// 右键地图上的起飞位/降落位 → 弹「开关起降位」菜单。
        /// ★ 点位重叠时（如 LaunchPoint3 与 RecoveryPoint2 画在一起）**列出所有命中的点位**，
        ///   每个点位一条菜单项（用户 2026-10-19："右键菜单要有开关起降位L3和开关起降位R2"）。
        /// </summary>
        private void OnPointsRightClick(List<KeyValuePair<string, string>> points)
        {
            try
            {
                if (points == null || points.Count == 0) return;
                var entries = new List<KeyValuePair<string, Action>>();
                for (int i = 0; i < points.Count; i++)
                {
                    string section = points[i].Value;
                    if (string.IsNullOrEmpty(section)) continue;
                    string label = (points[i].Key == "Elevator"
                            ? DeckOpsUiText.T("ToggleElevator", "升降机开关", "Toggle elevator")
                            : DeckOpsUiText.T("ToggleLaunch", "起降位开关", "Toggle launch/recovery"))
                                 + DeckOpsUiText.Paren(section);
                    entries.Add(new KeyValuePair<string, Action>(label,
                        () => { TogglePoint(section); Refresh(); }));
                }
                if (entries.Count == 0) return;
                bool ok = DeckOpsVanillaContextMenu.ShowPointToggles(entries);
                // 菜单弹不出来：只有一个点位时直接切（原来那套兜底）
                if (!ok && entries.Count == 1) { TogglePoint(points[0].Value); Refresh(); }
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 右键点位异常: " + e.Message); }
        }

        /// <summary>编队名（拿不到给 "?"）。</summary>
        private static string SquadName(UnitFormation f)
        {
            try { return f != null ? f.Name : "?"; } catch { return "?"; }
        }

        /// <summary>
        /// **对小队里每一架下同一道令**（去起飞位 / 整备），逐架按**各自的既定条件**校验 ——
        /// 不满足的会被**拒绝**并计入统计，状态栏报"已下达 N 架，被拒绝 M 架（第一条原因）"。
        ///
        /// ⚠ 回答用户 2026-10-12 的提问："如果不在整备位、不满足条件等应该能够拒绝执行？" ——
        ///   **会拒**，但要注意「不在整备位」**本身不是**拒绝理由：整备令本来就先把飞机滑到整备位再开工。
        ///   真正会被拒的是：正在加油/整备中（`JobInProgress`）、降落锁定未过、没有空闲整备位、
        ///   与开着的起飞位/降落位互斥、位子已被占、到该点没有滑行路线、机型与位子不匹配……
        ///   每条拒绝都会在日志里写明原因，状态栏取第一条显示。
        /// </summary>
        private void SquadOrder(IReadOnlyList<ObjectBase> vehs, Func<DeckOpsAircraft, bool> act, string what)
        {
            try
            {
                int ok = 0, bad = 0;
                string why = "";
                string note = "";
                if (vehs != null)
                    for (int i = 0; i < vehs.Count; i++)
                    {
                        DeckOpsAircraft ent;
                        if (vehs[i] == null || !FlightDeckOpsRuntime.TryGet(vehs[i], out ent) || ent == null) continue;
                        FlightDeckOpsDebug.LastWarn = "";
                        FlightDeckOpsDebug.LastInfo = "";
                        bool r;
                        try { r = act(ent); } catch { r = false; }
                        if (r)
                        {
                            ok++;
                        }
                        else
                        {
                            bad++;
                            if (why.Length == 0)
                            {
                                var m = (FlightDeckOpsDebug.LastMessage ?? "").Replace("FlightDeckOps: ", "").Trim();
                                if (!string.IsNullOrEmpty(m)) why = m;
                            }
                        }
                        // 附注（第一条）：成功时说"已经在位置上"；失败时可能就是"起飞位不够 → 已转待办"
                        if (note.Length == 0 && !string.IsNullOrEmpty(DeckOpsZones.LastNote))
                            note = DeckOpsZones.LastNote;
                    }
                string msg = DeckOpsUiText.Fill("SquadOrdered", "${What}：已下达 ${N} 架", "${What}: ordered ${N}",
                                                "What", what, "N", ok.ToString());
                if (bad > 0)
                    msg += DeckOpsUiText.Fill("SquadRejected", "，被拒绝 ${M} 架${Why}", ", ${M} rejected${Why}",
                        "M", bad.ToString(),
                        "Why", string.IsNullOrEmpty(why) ? DeckOpsUiText.T("SeeLog", "：原因详见日志", " (see log)") : DeckOpsUiText.Sep() + why);
                // 队里若有人"已经在这种位置上"（就地开工），把说明也带上
                if (!string.IsNullOrEmpty(note)) msg += DeckOpsUiText.SepComma() + note;
                SetStatus(msg);
                Refresh();
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 小队指令异常: " + e.Message); }
        }

        /* ── 刷新（飞机列表 4 次/秒即可，地图每帧重画） ── */
        public void Tick()
        {
            _map.Tick();                       // 需要时现场渲染底图 + 重画地图
            if (_mode == Mode.Atc && _atcView != null) _atcView.Tick();   // 航空管制：每帧重算布局（可拖动/缩放感）
            if (Time.unscaledTime < _nextRefresh) return;
            _nextRefresh = Time.unscaledTime + 0.25f;
            Refresh();
        }

        private void Refresh()
        {
            try
            {
                // **机库容量**读数（甲板图顶栏 + 进程表顶栏）：
                // "机库 当前/上限（停放位 已用/上限）"，一眼看出还能塞几架。
                //
                // ★ 用 **`TotalVehiclesOnBoard()`（各机型 `Numbers` 之和＝机库里还剩的架数）**，
                //   不再用 `AircraftCurrentlyOnBoard`（用户 2026-10-17："预设的飞机没有扣除显示的机库容量"）：
                //   后者是"**舰上总机数**"，飞机被摆到甲板后**不会减少**（原版只在起飞离舰时才减），
                //   所以预设/提前整备把飞机摆上甲板时，机库读数一直不动，看起来像没扣。
                try
                {
                    string cap = DeckOpsUiText.T("HangarCapShort", "机库 ", "Hangar ")
                        + DeckOpsVanillaPanel.HangarStock(_deck) + " / " + _deck.MaxAircraftOnBoard
                        + DeckOpsUiText.T("HangarParkShort", "　停放位 ", "  slots ")
                        + _deck.AssignedDeckParkSlots + " / " + _deck.DeckParkSlots;
                    if (_capTop.Text != cap) _capTop.Text = cap;
                    if (_capProg.Text != cap) _capProg.Text = cap;
                }
                catch { /* 忽略 */ }
                // 四个下拉：内容变了才重建，选择变了才回写
                // 机型/中队只列"这艘船还有的"（Numbers>0）；下拉位置 ≠ 模型下标，所以用 keys 映射
                var vehItems = DeckOpsDeckPanel.VehicleItems(_deck, out _vehKeys);
                var sqItems = DeckOpsDeckPanel.SquadronItems(_deck, out _sqKeys);
                SyncCombo(_vehCombo, vehItems, _vehKeys.IndexOf(DeckOpsDeckPanel.Ui(_deck).TypeIdx), _vehItems);
                SyncCombo(_sqCombo, sqItems, _sqKeys.IndexOf(DeckOpsDeckPanel.Ui(_deck).SquadIdx), _sqItems);
                SyncCombo(_elCombo, DeckOpsDeckPanel.ElevatorItems(_deck), DeckOpsDeckPanel.Ui(_deck).ElevIdx + 1, _elItems);
                // ★ 与「机库进程表」同样的修法：**把夹取后的选择写回模型下标**，免得"下拉显示的项"和
                //   "实际下令用的下标"对不上（被过滤掉的机型/中队会让内部下标停在没飞机的那个上）。
                int typeBefore = DeckOpsDeckPanel.Ui(_deck).TypeIdx;
                if (_vehKeys.Count > 0)
                    DeckOpsDeckPanel.SetType(_deck, _vehKeys[Mathf.Clamp(_vehCombo.SelectedIndex < 0 ? 0 : _vehCombo.SelectedIndex, 0, _vehKeys.Count - 1)]);
                if (_sqKeys.Count > 0 && DeckOpsDeckPanel.Ui(_deck).TypeIdx == typeBefore)
                    DeckOpsDeckPanel.SetSquadron(_deck, _sqKeys[Mathf.Clamp(_sqCombo.SelectedIndex < 0 ? 0 : _sqCombo.SelectedIndex, 0, _sqKeys.Count - 1)]);

                // 数量下拉：上限 = **min(机型剩余, 中队剩余) + 已整备好的**（用户 2026-10-12）
                int capCount = Mathf.Clamp(DeckOpsDeckPanel.AvailableCount(_deck, DeckOpsDeckPanel.Ui(_deck).TypeIdx, DeckOpsDeckPanel.Ui(_deck).SquadIdx), 1, 8);
                if (_cntItems.Count != capCount)
                {
                    _cntItems.Clear();
                    for (int i = 1; i <= capCount; i++) _cntItems.Add(i.ToString());
                    _countCombo.ItemsSource = new List<string>(_cntItems);
                }
                if (DeckOpsDeckPanel.Ui(_deck).Assign > capCount) DeckOpsDeckPanel.Ui(_deck).Assign = capCount;
                SyncCombo(_countCombo, _cntItems, DeckOpsDeckPanel.Ui(_deck).Assign - 1, null);
                // 只留**动态取向**（用户 2026-10-11："UI 文字精简，删掉那些注释之类的，只保留按键名称"）
                _note.Text = (_map.Ccw ? DeckOpsUiText.T("Ccw", "逆时针", "CCW") : DeckOpsUiText.T("Cw", "顺时针", "CW")) + (_map.FlipX ? DeckOpsUiText.T("Mirror", " · 镜像", " · mirrored") : "");

                /* 选中飞机的指令行：**控件只建一次**，这里只更新内容与可用性 ——
                 * 之前每 0.25 秒清空重建，ComboBox 反复卸载/重挂 → 下拉会闪（用户 2026-10-10 报）。 */
                DeckOpsAircraft ent = null;
                bool have = _sel != null && FlightDeckOpsRuntime.TryGet(_sel, out ent) && ent != null;
                // 「当前飞机」那一行：名字后面**带上机型**（用户 2026-10-13："要显示飞机型号"）
                string selLine = NameOf(_sel);
                if (have && ent.VehicleType != null && !string.IsNullOrEmpty(ent.VehicleType.DisplayName))
                    selLine += DeckOpsUiText.Fill("SelType", "，机型 ${T}", " (${T})", "T", ent.VehicleType.DisplayName);
                _selText.Text = _sel == null ? DeckOpsUiText.T("NoSel", "未选择飞机", "No aircraft selected") : selLine;
                // 「去起飞位」这类**快捷按钮**常显；**功能型按钮**（加油/整备/回收进机库）只在
                // "人**就在**带这个功能的位置上，或者**正要去**那样的位置"时才显示（用户 2026-10-11）。
                bool fitsFuel = have && (((ent.CurrentSpotFeatures & DeckOpsFeature.Fueling) != 0)
                                      || ((ent.TargetSpotFeatures & DeckOpsFeature.Fueling) != 0));
                bool fitsRearm = have && (((ent.CurrentSpotFeatures & DeckOpsFeature.Rearming) != 0)
                                       || ((ent.TargetSpotFeatures & DeckOpsFeature.Rearming) != 0));
                bool fitsRecall = have && (ent.CurrentZone == DeckOpsRole.Elevator || ent.TargetZone == DeckOpsRole.Elevator);
                // ★ **作业进行中就锁住所有会"动"的按钮**（用户 2026-10-11："整备、加油等项目，
                //   正在进行时应该禁止移动"）—— 逻辑层的闸在 `CanAcceptOrders`，这里只是让按钮变灰、
                //   玩家一眼就知道现在点不动（不用点了才看到"被拒绝"）。
                bool canOrder = have && !ent.JobInProgress;
                // 视线跟随被"切换单位"自动关掉时，勾选框要跟着取消（`Chk` 用的是 `Click`，程序改值不会回调）
                if (_bFollow != null && _bFollow.IsChecked != DeckOpsCameraFollow.Enabled)
                    _bFollow.IsChecked = DeckOpsCameraFollow.Enabled;
                if (_bMove != null) _bMove.IsEnabled = canOrder;
                bool waitingLaunch = have && DeckOpsZones.IsWaitingForLaunch(ent);
                bool readyOnLp = have && ent.Phase == DeckOpsPhase.AtLaunchReady;
                if (_bLaunch != null)
                {
                    // 同一颗按钮按状态换字（用户 2026-10-17）：
                    //   起飞位待命 → 起飞；起飞代办中 → 取消起飞代办；否则 → 前往起飞位。
                    _bLaunch.IsEnabled = canOrder || waitingLaunch || readyOnLp;
                    string lab = readyOnLp
                        ? DeckOpsUiText.T("LaunchNow", "起飞", "Launch now")
                        : waitingLaunch
                            ? DeckOpsUiText.T("CancelLaunch", "取消起飞代办", "Cancel launch queue")
                            : DeckOpsUiText.T("Launch", "前往起飞位", "Launch");
                    if (!string.Equals(_bLaunch.Content as string, lab, StringComparison.Ordinal))
                        _bLaunch.Content = lab;
                }
                if (_bGoRearm != null) _bGoRearm.IsEnabled = canOrder;      // 去整备位/去加油位：常显，只按"能不能下指令"变灰
                if (_bGoFuel != null) _bGoFuel.IsEnabled = canOrder;
                if (_bGoElev != null) _bGoElev.IsEnabled = canOrder;
                // 「暂停/继续滑行」「倒车回出发点」：**只在正在甲板滑行时**出现（用户 2026-10-13）
                bool taxiing = have && DeckOpsMove.IsTaxiPhase(ent.Phase) && !DeckOpsMove.InHangarOps(ent);
                if (_bPause != null)
                {
                    _bPause.Visibility = taxiing ? Visibility.Visible : Visibility.Collapsed;
                    // 这颗是「暂停 / 继续」同一颗：滑行中（没倒车）就能按 —— 停着时按＝继续（用户 2026-10-13）
                    // ⚠ 这颗按钮**兼任"暂停/继续"**：所以启用规则是"能暂停 **或** 能继续"。
                    //   用户 2026-10-16："为路点暂停功能加上离开位置后 2s 游戏时间才能暂停……直接让按键不能按就行"
                    //   ⇒ 刚开动那 2 秒（游戏时间）里直接置灰（`CanPause` 现在含这条）。
                    _bPause.IsEnabled = taxiing && !ent.TaxiReversing && (ent.TaxiPaused || DeckOpsMove.CanPause(ent));
                    string lab = PauseLabel(ent);
                    if (!string.Equals(_bPause.Content as string, lab, StringComparison.Ordinal)) _bPause.Content = lab;
                }
                if (_bBack != null)
                {
                    // 「倒车回出发点」**只有在暂停状态**能按（用户 2026-10-13）；滑行中就**常显**、不可用时变灰
                    // （用户 2026-10-14："我怎么暂停和继续状态都没法点倒车回" —— 以前不可用就直接 Collapsed，
                    // 那颗按钮干脆看不见）。按钮的 ToolTip 里写清"为什么不能按"。
                    bool canBack = have && DeckOpsMove.CanReturnToOrigin(ent);
                    _bBack.Visibility = taxiing ? Visibility.Visible : Visibility.Collapsed;
                    _bBack.IsEnabled = canBack;
                    string why = taxiing && !canBack ? DeckOpsMove.ReverseBlockReason(ent) : null;
                    try { _bBack.ToolTip = string.IsNullOrEmpty(why) ? null : why; } catch { /* 忽略 */ }
                }
                if (_bFuel != null)
                {
                    _bFuel.Visibility = fitsFuel ? Visibility.Visible : Visibility.Collapsed;
                    _bFuel.IsEnabled = canOrder;
                }
                if (_bRecall != null)
                {
                    _bRecall.Visibility = fitsRecall ? Visibility.Visible : Visibility.Collapsed;
                    _bRecall.IsEnabled = canOrder;
                }
                if (_bRearm != null)
                {
                    // 被"整备互斥"挡着（互斥点位上有人在整备）→ 就地开不了工，按钮直接变灰
                    bool rearmBlocked = have && ServiceBlockerOf(ent) != null;
                    _bRearm.Visibility = fitsRearm ? Visibility.Visible : Visibility.Collapsed;
                    _bRearm.IsEnabled = canOrder && _loadoutKeys.Count > 0 && !rearmBlocked;
                }
                if (_loadoutRow != null)
                    _loadoutRow.Visibility = (have && _loadoutKeys.Count > 0) ? Visibility.Visible : Visibility.Collapsed;
                if (have)
                {
                    // 整备挂载：**下拉选**（默认挂载 / 空机 / 该机型的每一个挂载）
                    // 与「机库进程表」的挂载下拉共用状态：优先跟随 `DeckOpsDeckPanel.Ui(_deck).LoadoutName`
                    var loadouts = LoadoutChoices(ent, out _loadoutKeys);
                    if (loadouts.Count > 0)
                    {
                        int li = _loadoutKeys.IndexOf(DeckOpsDeckPanel.Ui(_deck).LoadoutName);
                        _syncing = true;
                        try { SyncChoices(_loadoutCombo, loadouts, li >= 0 ? li : _loadoutPick, _loadoutItems); }
                        finally { _syncing = false; }
                    }
                }
                _statText.Text = StatText(ent);
                _opText.Text = OpText(ent);

                // 当前显示的那个面板的右栏/顶栏内容
                if (_mode == Mode.Progress && _progList != null) { _progList.Selected = _sel; _progList.Refresh(); }
                else if (_mode == Mode.Atc && _atcList != null)
                {
                    _atcList.Selected = _sel;
                    if (_atcView != null) _atcView.Selected = _sel;   // 态势图的高亮也要跟着"当前选中"走
                    _atcList.Refresh();
                    RefreshAtcSquadBar();
                }
                else if (_mode == Mode.Hangar)
                {
                    if (_hangarBar != null) _hangarBar.Refresh();
                    if (_taskList != null) _taskList.Refresh();
                }
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: 面板刷新异常: " + e.Message);
            }
        }

        private void OnSpotPicked(string kind, string section)
        {
            // 重叠点位那套：先把提示取走，再决定要不要**留着**拾取模式（留着就能"再点一次切换下一个"）
            string hint = _map.PickHint; _map.PickHint = null;
            string tail = string.IsNullOrEmpty(hint) ? "" : "　" + hint;

            // 「开关起降位」模式：点起飞位/降落位就是切换它的开/关（用户 2026-10-11，起飞位/降落位共用同一颗按键）
            if (_toggleLaunchMode)
            {
                _toggleLaunchMode = false;
                _map.PickMode = false;
                _map.KeepPickMode = false;
                if ((kind != "Launch" && kind != "Recovery" && kind != "Elevator") || string.IsNullOrEmpty(section))
                { SetStatus(DeckOpsUiText.T("Cancelled", "已取消", "Cancelled")); Refresh(); return; }
                // 点的如果是升降机的第 N 位（`Elevator2#2`），开关按**整台梯**处理。
                int hashEl = section.IndexOf('#');
                if (hashEl > 0) section = section.Substring(0, hashEl);
                TogglePoint(section);
                return;
            }
            if (!_map.KeepPickMode) _map.PickMode = false;      // 还叠着别的点位 → 留着拾取模式，再点一次切换
            _map.KeepPickMode = false;
            // 走到死路（没选中/拿不到条目）也一样：**收起拾取模式**，别留着让人继续点
            if (_sel == null || string.IsNullOrEmpty(section)) { _map.PickMode = false; _map.KeepPickMode = false; return; }
            DeckOpsAircraft ent;
            if (!FlightDeckOpsRuntime.TryGet(_sel, out ent) || ent == null)
            { _map.PickMode = false; _map.KeepPickMode = false; return; }
            FlightDeckOpsDebug.LastWarn = "";
            FlightDeckOpsDebug.LastInfo = "";
            bool ok;
            if (kind == "Launch") ok = DeckOpsZones.AssignLaunchTo(ent, section);
            else if (kind == "Elevator") ok = DeckOpsLanding.SendToElevator(ent, section);
            else ok = DeckOpsZones.AssignSpotTo(ent, section);
            string why = (FlightDeckOpsDebug.LastMessage ?? "").Replace("FlightDeckOps: ", "").Trim();
            // `Elevator2#2` → `Elevator2 第 2 位`（只给界面显示）
            string pretty = section ?? "";
            int hh = pretty.IndexOf('#');
            if (hh > 0) pretty = pretty.Substring(0, hh) + " "
                + DeckOpsUiText.Fill("SlotN", "第 ${N} 位", "slot ${N}", "N", pretty.Substring(hh + 1));
            // ★ **被拒之后就别再接着点了**（用户 2026-10-11："转移到命令被拒绝后，不应该能继续点击"）——
            //   以前"同一点叠着多个目标"时会把拾取模式**留着**（好让"再点一次切换下一个"），
            //   于是被拒之后还能继续点、一路点到别的目标上去（上一次那个"向后瞬移"就是这么点出来的）。
            //   被拒就收起拾取模式，重叠提示也别再显示（那提示是"再点一次切换"，这会儿已经不能点了）。
            if (!ok) { _map.PickMode = false; _map.KeepPickMode = false; tail = ""; }

            SetStatus((ok ? DeckOpsUiText.T("Ordered", "已下达 → ", "Ordered → ") + pretty
                          : DeckOpsUiText.T("MoveDenied", "转移失败 → ", "Move denied → ") + pretty + (string.IsNullOrEmpty(why) ? DeckOpsUiText.T("SeeLog", "：原因详见日志", " (see log)") : DeckOpsUiText.Sep() + why)) + tail);
            Refresh();
        }

        private void SetStatus(string s) { _status.Text = s ?? ""; }

        /// <summary>
        /// 切换一个起飞位/降落位的开/关（面板「开关起飞位」「开关降落位」共用）。
        /// ⚠ **开启方向要查占用**（用户 2026-10-11："当与降落、起飞位互斥的停机位仍被占用时，无法开启"）：
        /// 关 → 开之前，若与它**互斥的点位上还有飞机**（停着，或正要去），就**拒绝开启** ——
        /// 否则一开就等于"占位"，会和那架飞机冲突（那时互斥位反而变成了用不了、进不去的那一端）。
        /// 开 → 关（释放）方向永远放行。
        /// </summary>
        private void TogglePoint(string section)
        {
            if (DeckOpsPointToggle.IsEnabled(_deck, section))          // 已开着 → 本次是关闭
            {
                // ★ **降落航线上有飞机时不许关**（用户 2026-10-16："当降落航线上有飞机的时候
                //   （也就是和降落的红区同一个时间），不允许关闭这个降落点"）：
                //   否则那架飞机到最后进近会没跑道可落（复飞只是保底，见 `DeckOpsApproach.TickFinal`）。
                //   `RecoveryPointUser` 按段名匹配，起飞位/升降机传进来自然返回 null，不影响它们。
                // ★ 升降机正在用时不许关（用户 2026-10-19）：关掉会让梯上/正开过去的飞机卡死。
                try
                {
                    Elevator elTog = _deck != null && _deck._elevators != null
                        ? _deck._elevators.FirstOrDefault(x => x != null
                            && string.Equals(x._sectionName, section, StringComparison.OrdinalIgnoreCase))
                        : null;
                    if (elTog != null && DeckOpsZones.ElevatorInUse(_deck, elTog))
                    {
                        SetStatus(section + DeckOpsUiText.T("CannotCloseEl",
                            " 无法关闭：升降机正在使用中", " cannot close: elevator is in use"));
                        Refresh();
                        return;
                    }
                }
                catch { /* 忽略 */ }
                int left;
                var user = DeckOpsApproach.RecoveryPointUser(_deck, section, out left);
                if (user != null)
                {
                    SetStatus(section + DeckOpsUiText.Fill("CannotClose",
                        " 无法关闭：${Name} 正在进近（还剩 ${N} 个航点）",
                        " cannot close: ${Name} is on approach (${N} waypoints left)",
                        "Name", user.DisplayName, "N", left.ToString()));
                    Refresh();
                    return;
                }
                DeckOpsPointToggle.Toggle(_deck, section);
                SetStatus(section + DeckOpsUiText.T("SwOff", " → 关", " → off"));
                Refresh();
                return;
            }
            // 关着 → 要开启：先看互斥位占没占（`BlockedBy` 查双向互斥、`CurrentSection`/`TargetSection` 都算）
            var blk = DeckOpsZones.BlockedBy(_deck, section, null);
            if (blk != null)
            {
                string bs = !string.IsNullOrEmpty(blk.CurrentSection) ? blk.CurrentSection : blk.TargetSection;
                SetStatus(section + DeckOpsUiText.T("CannotOpen", " 无法开启：", " cannot open: blocked by ")
                    + bs + DeckOpsUiText.T("Occupied", " 上有飞机", " occupied"));
                Refresh();
                return;
            }
            // ★ **再查一遍"原版互斥"**（用户 2026-10-14："降落点有被互斥的位被占用，应该也和起飞位一样无法打开"）：
            //   舰 ini 里 `[RecoveryPoint1] BlocksLaunchPoints=1..7`／`BlocksRecoveryPoints=2,3` 这类
            //   **原版键**声明的是另一套互斥关系，mod 的 `DeckOpsBlocks` 词条查不到它。
            string blkV = DeckOpsZones.BlockedByVanilla(_deck, section);
            if (!string.IsNullOrEmpty(blkV))
            {
                SetStatus(section + DeckOpsUiText.T("CannotOpen", " 无法开启：", " cannot open: blocked by ")
                    + blkV + DeckOpsUiText.T("Occupied", " 上有飞机", " occupied"));
                Refresh();
                return;
            }
            DeckOpsPointToggle.Toggle(_deck, section);
            SetStatus(section + DeckOpsUiText.T("SwOn", " → 开", " → on"));
            Refresh();
        }

        /* ── 小工具 ── */
        private static string NameOf(ObjectBase ob)
        {
            try
            {
                DeckOpsAircraft e;
                if (ob != null && FlightDeckOpsRuntime.TryGet(ob, out e) && e != null) return e.DisplayName;
                return ob != null ? ob.getUIDAndName() : "?";
            }
            catch { return "?"; }
        }

        private static string RowText(DeckOpsAircraft e)
        {
            try { return e.DisplayName + "  [" + PhaseOf(e) + "]"; }
            catch { return "?"; }
        }

        /// <summary>相位 → **本地化短名**（用户 2026-10-12：相位文字要 ini 化）。</summary>
        internal static string PhaseName(DeckOpsPhase p)
        {
            switch (p)
            {
                case DeckOpsPhase.Hangar:          return DeckOpsUiText.T("PhHangar", "机库", "hangar");
                case DeckOpsPhase.OnElevator:      return DeckOpsUiText.T("PhOnElevator", "升降机待命", "elevator standby");
                case DeckOpsPhase.MovingToZone:    return DeckOpsUiText.T("PhMovingToZone", "滑行中", "taxiing");
                case DeckOpsPhase.AtFueling:       return DeckOpsUiText.T("PhAtFueling", "加油中", "refueling");
                case DeckOpsPhase.AtRearming:      return DeckOpsUiText.T("PhAtRearming", "整备中", "servicing");
                case DeckOpsPhase.AtParking:       return DeckOpsUiText.T("PhAtParking", "停放中", "parked");
                case DeckOpsPhase.MovingToLaunch:  return DeckOpsUiText.T("PhMovingToLaunch", "滑往起飞位", "taxi to launch");
                case DeckOpsPhase.Launching:       return DeckOpsUiText.T("PhLaunching", "起飞中", "launching");
                case DeckOpsPhase.Airborne:        return DeckOpsUiText.T("PhAirborne", "空中", "airborne");
                case DeckOpsPhase.PostLanding:     return DeckOpsUiText.T("PhPostLanding", "刚降落", "just landed");
                case DeckOpsPhase.Recalling:       return DeckOpsUiText.T("PhRecalling", "回收中", "recalling");
                case DeckOpsPhase.MovingToSlot:    return DeckOpsUiText.T("PhMovingToSlot", "滑往升降机位", "taxi to elevator slot");
                case DeckOpsPhase.Approaching:     return DeckOpsUiText.T("PhApproaching", "进场中", "approaching");
                case DeckOpsPhase.MovingToLaunchHold: return DeckOpsUiText.T("PhMovingToLaunchHold", "滑往待位点", "taxi to hold spot");
                case DeckOpsPhase.AtLaunchHold:    return DeckOpsUiText.T("PhAtLaunchHold", "待位中", "holding for launch");
                case DeckOpsPhase.AtLaunchReady:   return DeckOpsUiText.T("PhAtLaunchReady", "起飞位待命", "ready on launch point");
                default:                           return p.ToString();
            }
        }

        /// <summary>
        /// 段名 → **好读的本地化名**（`TaxiPoint3` → "停放位3"、`Elevator2#1` → "升降机2 第 1 位"）。
        /// 认不出的段名原样返回。
        /// </summary>
        internal static string PrettySection(string sec)
        {
            if (string.IsNullOrEmpty(sec)) return "";
            try
            {
                string slotTail = "";
                int h = sec.IndexOf('#');
                if (h > 0)
                {
                    slotTail = " " + DeckOpsUiText.Fill("SlotN", "第 ${N} 位", "slot ${N}", "N", sec.Substring(h + 1));
                    sec = sec.Substring(0, h);
                }
                string name = null;
                if (sec.StartsWith("Elevator", StringComparison.OrdinalIgnoreCase)) name = DeckOpsUiText.T("LgElevator", "升降机", "Elevator");
                else if (sec.StartsWith("LaunchPoint", StringComparison.OrdinalIgnoreCase)) name = DeckOpsUiText.T("LgLaunch", "起飞位", "Launch pt");
                else if (sec.StartsWith("RecoveryPoint", StringComparison.OrdinalIgnoreCase)) name = DeckOpsUiText.T("LgRecovery", "降落点", "Recovery");
                else if (sec.StartsWith("TaxiPoint", StringComparison.OrdinalIgnoreCase)) name = DeckOpsUiText.T("SecTaxiPoint", "停放位", "Parking");
                if (name == null) return sec + slotTail;
                int i = 0;
                while (i < sec.Length && !char.IsDigit(sec[i])) i++;
                string num = i < sec.Length ? sec.Substring(i) : "";
                return name + num + slotTail;
            }
            catch { return sec; }
        }

        /// <summary>
        /// 相位文本。**整备中要把"剩余时间 + 目标挂载"写出来**（用户 2026-10-10 要求），加油同理。
        /// </summary>
        internal static string PhaseOf(DeckOpsAircraft e)
        {
            try
            {
                if (e == null) return "";
                // ★ **文字 ini 化**（用户 2026-10-12："AtParking@TaxiPoint 啥啥的应该文字 ini 化"）：
                //   相位走本地化短名，段名也翻成"升降机2 / 停放位3"这种好读的形式。
                // ★ 作业**已经收尾**的就不该再叫"整备中/加油中"（用户 2026-10-15："挂载换了但还没完成"）——
                //   挂载在 50% 就换好了、`Job` 也清成 None 了，可相位还留在 `AtRearming`，
                //   行上就一直挂着"整备中 · 整备位12"，看着像还没干完。
                // ★ **加油状态不能只看相位**（用户 2026-10-17："甲板进程表的飞机名单状态缺少加油，
                //   加油时不显示"）：在"存放+加油"这类合并点位上就地加油时，`DeckOpsFuel.Begin` 只设
                //   `Job = Fuel`，**相位仍是 AtParking/AtRearming**（是当年按哪件事派进来的）。
                //   所以这里同时认 `Job == Fuel`：正在加油就显示"加油中 + 剩余秒数"。
                bool fuelJob = e.Job == DeckOpsSpotJob.Fuel || e.Phase == DeckOpsPhase.AtFueling;
                bool fuelRunning = fuelJob && e.FuelDuration > 0f && e.FuelElapsed < e.FuelDuration;
                bool fuelDone = fuelJob && e.FuelDuration > 0f && e.FuelElapsed >= e.FuelDuration;

                string s = fuelDone
                         ? DeckOpsUiText.T("PhFuelDone", "加油完毕", "refuelled")
                         : fuelRunning
                         ? DeckOpsUiText.T("PhAtFueling", "加油中", "refueling")
                         : (e.Phase == DeckOpsPhase.AtRearming && e.LoadoutApplied)
                         ? DeckOpsUiText.T("PhSvcDone", "整备完毕", "serviced")
                         : PhaseName(e.Phase);
                if (!string.IsNullOrEmpty(e.CurrentSection)) s += " · " + PrettySection(e.CurrentSection);

                if (e.Phase == DeckOpsPhase.AtRearming && !e.LoadoutApplied && e.ServiceDuration > 0f && !fuelRunning)
                {
                    float left = Mathf.Max(0f, e.ServiceDuration - e.ServiceElapsed);
                    // 行首那个全角空格**留在代码里**：ini 读取会 Trim() 掉行首空白
                    s += "　" + DeckOpsUiText.Fill("PhSvcLeft", "整备 ${T} 秒 → ${L}", "servicing ${T}s → ${L}",
                            "T", left.ToString("0"),
                            "L", string.IsNullOrEmpty(e.ServicingLoadoutName)
                                 ? DeckOpsUiText.T("SvcPick", "待选挂载", "(pick loadout)") : DeckOpsUiText.Loadout(e.ServicingLoadoutName));
                }
                else if (fuelRunning)
                {
                    s += "　" + DeckOpsUiText.Fill("PhFuelLeft", "加油 ${T} 秒", "refueling ${T}s",
                            "T", Mathf.Max(0f, e.FuelDuration - e.FuelElapsed).ToString("0"));
                }
                return s;
            }
            catch { return ""; }
        }

        private Button PlaneRow(DeckOpsAircraft e)
        {
            var b = new Button { Height = 28f, Margin = new Thickness(0f, 1f, 0f, 1f), Content = RowText(e) };
            b.Click += (s, ev) => { _sel = e.Vehicle; _map.Selected = _sel; SetStatus(DeckOpsUiText.T("Selected", "选中 ", "Selected ") + NameOf(e.Vehicle)); Refresh(); };
            return b;
        }

        /// <summary>
        /// 程序化刷一个下拉：**内容变了才换 `ItemsSource`**（否则每 0.25 秒重建会把玩家的选择/展开状态打掉），
        /// 选择变了才改 `SelectedIndex`；期间 `_syncing = true`，避免把自己的设置当成"玩家改选"再回调一次。
        /// <paramref name="cache"/> 传 null 表示源固定不换（比如数量 1..8）。
        /// </summary>
        private void SyncCombo(ComboBox combo, List<string> items, int index, List<string> cache)
        {
            _syncing = true;
            try
            {
                if (cache != null)
                {
                    bool same = cache.Count == items.Count;
                    if (same)
                        for (int i = 0; i < items.Count; i++) if (cache[i] != items[i]) { same = false; break; }
                    if (!same)
                    {
                        cache.Clear(); cache.AddRange(items);
                        combo.ItemsSource = new List<string>(cache);   // 给一份拷贝，之后改缓存不影响控件
                    }
                }
                if (items.Count > 0)
                {
                    int want = Mathf.Clamp(index, 0, items.Count - 1);
                    if (combo.SelectedIndex != want) combo.SelectedIndex = want;
                }
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 下拉刷新异常: " + e.Message); }
            finally { _syncing = false; }
        }

        /// <summary>
        /// 挂载下拉的项样式 —— **原版 `FlightDeckView.xaml` 那条 `ItemContainerStyle` 的移植**：
        /// `BasedOn` 主题的 `ComboBoxItem`（配色/高亮跟原版一致），ToolTip 里按原版那套渲染
        /// **弹药清单**（`TipRows` ← `Loadout.DisplayAmounts`，已经滤掉箔条这类）
        /// ＋ **作战半径**（`HasRadius`/`RadiusText`，标签用游戏自己的语言键 `flightdeckcombatradius`）。
        ///
        /// 名字全部交给**原版的转换器**（`AmmunitionNameConverter`，按 `language_&lt;lang&gt;/ammunition_names` 查表
        /// ＋ NATO 名处理），所以译文/过滤/版式都跟原版一模一样
        /// （用户 2026-10-14："不稳定、没翻译、箔条没忽略、ui 和原版有差 —— 能不能给原版的直接移植出来"）。
        /// </summary>
        private const string LoadoutComboStyleXaml =
            "<Style xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" " +
                   "xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" " +
                   "TargetType=\"ComboBoxItem\" BasedOn=\"{StaticResource {x:Type ComboBoxItem}}\">" +
              "<Setter Property=\"ToolTip\">" +
                "<Setter.Value>" +
                  "<StackPanel Orientation=\"Vertical\">" +
                    "<ListBox ItemsSource=\"{Binding TipRows}\">" +
                      "<ListBox.ItemTemplate>" +
                        "<DataTemplate>" +
                          "<TextBlock>" +
                            "<Run Text=\"{Binding Item1, Converter={StaticResource AmmunitionNameConverter}}\"/>" +
                            "<Run Text=\" x \"/>" +
                            "<Run Text=\"{Binding Item2}\"/>" +
                          "</TextBlock>" +
                        "</DataTemplate>" +
                      "</ListBox.ItemTemplate>" +
                    "</ListBox>" +
                    "<TextBlock Visibility=\"{Binding HasRadius, Converter={StaticResource CollapsedConverter}}\">" +
                      "<Run Text=\"{Binding LanguageDictionary[CombatRadius], " +
                                "Source={StaticResource LanguageResourceInterface}, FallbackValue='Combat Radius:'}\"/>" +
                      "<Run Text=\" \"/>" +
                      "<Run Text=\"{Binding RadiusText}\"/>" +
                    "</TextBlock>" +
                  "</StackPanel>" +
                "</Setter.Value>" +
              "</Setter>" +
            "</Style>";

        private static Style _loadoutStyle;
        private static bool _loadoutStyleTried;

        /// <summary>解析那条项样式（只试一次）。失败返回 null ⇒ 退回不带悬浮的备用样式。</summary>
        private static Style TryLoadoutStyle()
        {
            if (_loadoutStyleTried) return _loadoutStyle;
            _loadoutStyleTried = true;
            try { _loadoutStyle = Noesis.GUI.ParseXaml(LoadoutComboStyleXaml) as Style; }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 挂载下拉项样式解析失败（只少悬浮弹药清单）: " + e.Message);
            }
            return _loadoutStyle;
        }

        /// <summary>
        /// **把挂载下拉改成原版那种样子**：列表项显示 `Display`（"名字 (还能装几套)"），
        /// 悬浮弹原版同款的**弹药清单 + 作战半径**（见 <see cref="LoadoutComboStyleXaml"/>）。
        /// 样式解析不出来就退回"只 BasedOn 主题样式"（配色正确、没有悬浮），不影响功能。
        /// </summary>
        internal static void SetupLoadoutCombo(ComboBox combo)
        {
            try
            {
                if (combo == null) return;
                combo.DisplayMemberPath = "Display";
                var st = TryLoadoutStyle();
                if (st != null) { combo.ItemContainerStyle = st; return; }
                ApplyLoadoutItemStyle(combo);
                // 面板刚构造时元素还没进可视树，`FindResource` 可能查不到主题那份样式
                // ⇒ 等 `Loaded`（这时资源字典已经挂上）再补一次。
                if (_loadoutBase == null)
                    combo.Loaded += (s, e) => ApplyLoadoutItemStyle(combo);
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 挂载下拉样式设置失败（只少悬浮提示）: " + e.Message);
            }
        }

        /// <summary>主题里 `ComboBoxItem` 的隐式样式（给 `BasedOn` 用；查到一次就缓存）。</summary>
        private static Style _loadoutBase;

        /// <summary>
        /// 给挂载下拉的**列表项**挂上"悬浮详情"。
        ///
        /// ★ 必须 `BasedOn` 主题那份 `ComboBoxItem` 样式 —— 照原版 `FlightDeckView.xaml` 里
        ///   `BasedOn="{StaticResource {x:Type ComboBoxItem}}"` 的写法。
        ///   **不 BasedOn 就等于把主题样式整个换掉**：Noesis 主题那份自带
        ///   `OverridesDefaultStyle=True` + `Template=Template.ComboBoxItem`，一旦被顶掉，
        ///   列表项就退回 Noesis 默认模板/配色（用户 2026-10-13 报的"挂载选择栏全是紫色、
        ///   悬浮是固定英文"就是这个），拿到查不到主题样式就别换（宁可没有悬浮提示，也别把配色搞坏）。
        /// </summary>
        private static void ApplyLoadoutItemStyle(ComboBox combo)
        {
            try
            {
                if (combo == null || combo.ItemContainerStyle != null) return;
                if (_loadoutBase == null)
                {
                    try { _loadoutBase = combo.FindResource(typeof(ComboBoxItem)) as Style; }
                    catch { /* 忽略：查不到就下面直接 return */ }
                }
                if (_loadoutBase == null) return;
                var st = new Style();
                st.TargetType = typeof(ComboBoxItem);
                st.BasedOn = _loadoutBase;
                var setter = new Setter();
                setter.Property = FrameworkElement.ToolTipProperty;
                setter.Value = new Binding("Tip");
                st.Setters.Add(setter);
                combo.ItemContainerStyle = st;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 挂载下拉项样式设置失败（只少悬浮提示）: " + e.Message);
            }
        }

        /// <summary>刷一个"对象项"下拉（挂载）：内容变了才换 `ItemsSource`、选择变了才改 `SelectedIndex`。</summary>
        internal static void SyncChoices(ComboBox combo, List<DeckOpsLoadoutChoice> items, int index, List<DeckOpsLoadoutChoice> cache)
        {
            try
            {
                if (cache != null)
                {
                    bool same = cache.Count == items.Count;
                    if (same)
                        for (int i = 0; i < items.Count; i++)
                            if (cache[i].Key != items[i].Key || cache[i].Display != items[i].Display) { same = false; break; }
                    if (!same)
                    {
                        cache.Clear(); cache.AddRange(items);
                        combo.ItemsSource = new List<DeckOpsLoadoutChoice>(cache);
                    }
                }
                if (items.Count > 0)
                {
                    int want = Mathf.Clamp(index < 0 ? 0 : index, 0, items.Count - 1);
                    if (combo.SelectedIndex != want) combo.SelectedIndex = want;
                }
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 挂载下拉刷新异常: " + e.Message); }
        }

        /// <summary>整备挂载下拉项：第 1 项＝默认挂载（key 空串 = 原版默认），第 2 项＝空机，后面是机型自带的每一个挂载。</summary>
        internal static List<DeckOpsLoadoutChoice> LoadoutChoices(DeckOpsAircraft ent, out List<string> keys)
        {
            var items = new List<DeckOpsLoadoutChoice>();
            keys = new List<string> { "", "Empty" };
            Loadout defLo = null, emptyLo = null;
            try
            {
                var l = ent != null && ent.VehicleType != null ? ent.VehicleType.Loadouts : null;
                if (l != null)
                    for (int i = 0; i < l.Count; i++)
                    {
                        var lo = l[i];
                        string nm = lo != null ? lo.Name : null;
                        if (string.IsNullOrEmpty(nm)) continue;
                        if (string.Equals(nm, "Empty", StringComparison.OrdinalIgnoreCase))
                        { if (emptyLo == null) emptyLo = lo; continue; }                  // 下面单独占一项
                        if (string.Equals(nm, "Default", StringComparison.OrdinalIgnoreCase))
                        { if (defLo == null) defLo = lo; }                                 // 给"默认挂载"那项做提示
                        if (keys.Contains(nm)) continue;
                        items.Add(DeckOpsLoadoutChoice.Make(nm, lo));       // 显示**本地化名 + (还能装几套)**
                        keys.Add(nm);                                       // 映射仍用内部名
                    }
            }
            catch { /* 忽略 */ }
            // 头两项固定："默认挂载"、"空机"（顺序与 keys 对齐）
            items.Insert(0, DeckOpsLoadoutChoice.Make("Empty", emptyLo));
            items.Insert(0, DeckOpsLoadoutChoice.Make("", defLo));
            return items;
        }

        /// <summary>
        /// 指令行的控件**只建一次**（按钮闭包在点击时现查 `_sel`，所以不用重建）。
        /// 每帧清空重建会让 ComboBox 反复卸载重挂 → 下拉闪现（用户 2026-10-10 报）。
        /// </summary>
        private void BuildCmdRow()
        {
            _cmdRow.Children.Clear();
            _bLaunch = Btn(DeckOpsUiText.T("Launch", "前往起飞位", "Launch"), () => RunCmd(DeckOpsUiText.T("Launch", "前往起飞位", "Launch"), () => {
                var ent = Sel();
                if (ent == null) return false;
                // 同一颗按钮按状态换语义（用户 2026-10-17）：
                //   在起飞代办队列 → 取消代办；停在起飞位待命 → 起飞；否则 → 前往起飞位。
                if (DeckOpsZones.IsWaitingForLaunch(ent)) return DeckOpsZones.CancelLaunchWait(ent);
                if (ent.Phase == DeckOpsPhase.AtLaunchReady) return DeckOpsZones.LaunchFromLaunchPoint(ent);
                return DeckOpsZones.AssignLaunch(ent);
            }));
            _cmdRow.Children.Add(_bLaunch);

            /* ── 「去整备位」/「去加油位」（用户 2026-10-13）：与「去起飞位」同栏、**常显** ——
             * 点一下由 mod 给这架**自动找一个最近的可用整备位/加油位**（`AssignZone`→`FindFreeSpot`），
             * 不要求它现在就在那种位子上（所以不像下面那两颗"就地加油/整备"按钮要满足条件才显示）。 */
            _bGoRearm = Btn(DeckOpsUiText.T("GoRearmSpot", "前往整备位", "To rearm spot"),
                () => RunCmd(DeckOpsUiText.T("GoRearmSpot", "前往整备位", "To rearm spot"), () =>
                {
                    var ent = Sel();
                    return ent != null && DeckOpsZones.GoToRearming(ent);   // 已在该功能的位子上 → 拒绝并说明
                }));
            _cmdRow.Children.Add(_bGoRearm);

            _bGoFuel = Btn(DeckOpsUiText.T("GoFuelSpot", "前往加油位", "To fuel spot"),
                () => RunCmd(DeckOpsUiText.T("GoFuelSpot", "前往加油位", "To fuel spot"), () =>
                {
                    var ent = Sel();
                    return ent != null && DeckOpsZones.GoToFueling(ent);
                }));
            _cmdRow.Children.Add(_bGoFuel);

            /* ── 「去升降机」（用户 2026-10-13）：同栏常显，点一下**自动挑最近的可用升降机**
             * （`GoToElevator`→`FindFreeElevator`；没有可用的就拒绝并说明）。 */
            _bGoElev = Btn(DeckOpsUiText.T("GoElevSpot", "前往升降机", "To elevator"),
                () => RunCmd(DeckOpsUiText.T("GoElevSpot", "前往升降机", "To elevator"), () =>
                {
                    var ent = Sel();
                    return ent != null && DeckOpsZones.GoToElevator(ent);
                }));
            _cmdRow.Children.Add(_bGoElev);

            /* ── 「暂停滑行 / 继续滑行」「倒车回出发点」（用户 2026-10-13）：
             *   · 暂停＝就地钉住、路线留着（按钮停着时变字「继续滑行」）；
             *   · 倒车回出发点＝沿原路倒着退回出发位（**只有暂停时**能按、出发点被占也拒）。
             *  两颗都只在**正在甲板滑行**时出现（`Refresh` 里按 `IsTaxiPhase` 切可见性）。 */
            _bPause = Btn(DeckOpsUiText.T("BtnPause", "暂停滑行", "Pause taxi"), () => RunCmd(PauseLabel(Sel()), () => {
                var ent = Sel();
                if (ent == null) return false;
                return ent.TaxiPaused ? DeckOpsMove.Resume(ent) : DeckOpsMove.Pause(ent);
            }));
            _cmdRow.Children.Add(_bPause);

            _bBack = Btn(DeckOpsUiText.T("BtnBack", "倒车回出发点", "Back to origin"), () => RunCmd(DeckOpsUiText.T("BtnBack", "倒车回出发点", "Back to origin"), () => {
                var ent = Sel();
                return ent != null && DeckOpsMove.ReturnToOrigin(ent);
            }));
            _cmdRow.Children.Add(_bBack);

            _bFuel = Btn(DeckOpsUiText.T("Fuel", "加油", "Refuel"), () => RunCmd(DeckOpsUiText.T("Fuel", "加油", "Refuel"), () => {
                var ent = Sel();
                if (ent == null) return false;
                // 已经在**去**加油位的路上 → 只把它**记成"到了再加"的待办**，不改路线（用户 2026-10-11：
                // "按下后列为到达点位后的代办清单"）
                if (ent.Phase == DeckOpsPhase.MovingToZone && (ent.TargetSpotFeatures & DeckOpsFeature.Fueling) != 0)
                {
                    ent.Job = DeckOpsSpotJob.Fuel;
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + ent.DisplayName + " 记下待办：到达 "
                        + ent.TargetSection + " 后加油");
                    return true;
                }
                return DeckOpsZones.AssignFueling(ent);
            }));
            _cmdRow.Children.Add(_bFuel);

            _loadoutRow = DropRow(DeckOpsUiText.T("LbLoadout", "挂载", "Loadout"), _loadoutCombo);
            _cmdRow.Children.Add(_loadoutRow);

            _bRearm = Btn(DeckOpsUiText.T("Rearm", "整备", "Rearm"), () => RunCmd(DeckOpsUiText.T("Rearm", "整备", "Rearm"), () => {
                var ent = Sel();
                if (ent == null) return false;
                // 已经在**去**整备位的路上 → 只记成"到了再整"的待办，不改路线（同上）
                if (ent.Phase == DeckOpsPhase.MovingToZone && (ent.TargetSpotFeatures & DeckOpsFeature.Rearming) != 0)
                {
                    string k0 = _loadoutKeys.Count > 0
                              ? _loadoutKeys[Mathf.Clamp(_loadoutCombo.SelectedIndex, 0, _loadoutKeys.Count - 1)] : "";
                    if (!string.IsNullOrEmpty(k0))
                    {
                        try
                        {
                            var vt0 = ent.VehicleType;
                            if (vt0 != null && vt0.Loadouts != null)
                                for (int i = 0; i < vt0.Loadouts.Count; i++)
                                    if (vt0.Loadouts[i] != null
                                        && string.Equals(vt0.Loadouts[i].Name, k0, StringComparison.OrdinalIgnoreCase))
                                    { ent.LoadoutIndex = i; ent.LoadoutName = vt0.Loadouts[i].Name; break; }
                        }
                        catch { /* 忽略 */ }
                    }
                    ent.Job = DeckOpsSpotJob.Service;
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + ent.DisplayName + " 记下待办：到达 "
                        + ent.TargetSection + " 后整备 → " + (string.IsNullOrEmpty(ent.LoadoutName) ? DeckOpsUiText.T("DefaultLoadout", "默认挂载", "default loadout") : ent.LoadoutName));
                    return true;
                }
                string key = _loadoutKeys.Count > 0
                           ? _loadoutKeys[Mathf.Clamp(_loadoutCombo.SelectedIndex, 0, _loadoutKeys.Count - 1)] : "";
                bool ok = DeckOpsZones.AssignRearming(ent, key);
                if (ok) SetStatus(DeckOpsUiText.T("OrderedRearm", "已下达整备 → ", "Rearm ordered → ")
                    + (string.IsNullOrEmpty(key) ? DeckOpsUiText.T("DefaultLoadout", "默认挂载", "default loadout")
                                                 : DeckOpsUiText.Loadout(key)));
                return ok;
            }));
            _cmdRow.Children.Add(_bRearm);

            _bRecall = Btn(DeckOpsUiText.T("Recall", "回收至机库", "Recall to hangar"), () => RunCmd(DeckOpsUiText.T("Recall", "回收至机库", "Recall to hangar"), () => {
                var ent = Sel();
                return ent != null && DeckOpsLanding.RecallToHangar(ent);
            }));
            _cmdRow.Children.Add(_bRecall);
        }

        /// <summary>
        /// 跑一条指令并写状态栏：**被拒时带上原因**（用户 2026-10-10 要求）。
        /// 原因来自 mod 自己的日志 —— 指令函数拒绝时都会 `Warn` 一句具体原因
        /// （"没有滑行路线…" / "未找到空闲位置…" …），所以按钮前清空 `LastWarn`、动作后取回来显示。
        /// </summary>
        private void RunCmd(string label, Func<bool> act)
        {
            try
            {
                FlightDeckOpsDebug.LastWarn = "";
                FlightDeckOpsDebug.LastInfo = "";
                DeckOpsZones.LastNote = "";
                bool ok = act();
                string ordered = DeckOpsUiText.T("CmdOrdered", "已下达", "Ordered: ");
                if (ok)
                {
                    // 成功时若指令自己带了说明（如"当前点位已经是整备区（就地开工）"）就一并显示；
                    // 没有说明才走原来的"已下达 X"（且不覆盖更具体的信息）
                    string note = DeckOpsZones.LastNote;
                    if (!string.IsNullOrEmpty(note)) SetStatus(label + DeckOpsUiText.Sep() + note);
                    else if (string.IsNullOrEmpty(_status.Text) || _status.Text.IndexOf(ordered, StringComparison.Ordinal) < 0)
                        SetStatus(ordered + label);
                }
                else
                {
                    string why = (FlightDeckOpsDebug.LastMessage ?? "").Replace("FlightDeckOps: ", "").Trim();
                    SetStatus(label + DeckOpsUiText.T("Denied", "被拒绝", "Denied") + (string.IsNullOrEmpty(why) ? DeckOpsUiText.T("SeeLog", "：原因详见日志", " (see log)") : DeckOpsUiText.Sep() + why));
                }
            }
            catch (Exception ex) { SetStatus(label + DeckOpsUiText.T("Err", "异常：", "Error: ") + ex.Message); }
            Refresh();
        }

        /// <summary>
        /// 右下角那行"选中飞机当前作业"：滑行去哪 / 整备什么还剩多久 / 停放 / 回收…
        /// （用户 2026-10-10 要求；文案保持一行内说清）
        /// </summary>
        private string OpText(DeckOpsAircraft e)
        {
            if (e == null) return DeckOpsUiText.T("OpNoSel", "选中飞机后显示其作业状态", "(select an aircraft to see what it's doing)");
            string main = OpTextMain(e);
            // ★ **降落锁定 CD 统一挂在末尾**（用户 2026-10-11："降落后不是有锁定 cd 吗，那个没显示"）——
            //   锁定是"进入位置后才开始结算"的，所以它可能和"正在加油/正在整备/停在存放位"同时成立；
            //   以前只有 `PostLanding`/`AtParking` 带它，加油/整备那两条**提前 return**，CD 就看不见了。
            try
            {
                string lockTag = LockTag();
                if (e.LockdownRemaining > 0f && !string.IsNullOrEmpty(main)
                    && main.IndexOf(lockTag, StringComparison.Ordinal) < 0)
                    main += DeckOpsUiText.Fill("OpLockTail", "，降落锁定还剩 ${T}", ", landing lock ${T} left",
                                               "T", Mmss(e.LockdownRemaining));
            }
            catch { /* 忽略 */ }
            return main;
        }

        /// <summary>「降落锁定」这四个字（同一份文案到处用，改 ini 一处就全变）。</summary>
        internal static string LockTag() { return DeckOpsUiText.T("LandingLock", "降落锁定", "landing lock"); }

        /// <summary>
        /// 这架飞机的**整备**这一轮正被「整备互斥」挡着吗？挡着就返回**那架正在整备的飞机**。
        /// 判据：它停在带整备功能的位子上、这轮还没开工（`ServiceDuration &lt;= 0`），而互斥点位上有人在整备。
        /// 面板用两处：`整备`按钮变灰、指令行补一句"等谁挂完"（用户 2026-10-11：
        /// "底下的命令显示的成功，机翼也展开了" —— 现在被挡就当场拒，这两处都跟着变）。
        /// </summary>
        internal static DeckOpsAircraft ServiceBlockerOf(DeckOpsAircraft e)
        {
            try
            {
                if (e == null || !e.IsParked) return null;
                if ((e.CurrentSpotFeatures & DeckOpsFeature.Rearming) == 0) return null;
                if (e.ServiceDuration > 0f) return null;          // 已经开工了 → 不算被挡
                return DeckOpsZones.ServicingBlocker(e.Deck, e.CurrentSection, e);
            }
            catch { return null; }
        }

        /// <summary>整备被互斥挡着时的补充说明（没被挡返回空串）。</summary>
        private static string SvcBlockTag(DeckOpsAircraft e)
        {
            var b = ServiceBlockerOf(e);
            if (b == null) return "";
            return DeckOpsUiText.Fill("OpSvcBlocked", "，等待 ${Name} 整备完成", " (waiting for ${Name} · exclusive)",
                                      "Name", b.DisplayName);
        }

        /// <summary>「暂停/继续滑行」那颗按钮当前该显示的字（停着的时候是「继续滑行」）。</summary>
        private static string PauseLabel(DeckOpsAircraft e)
        {
            return e != null && e.TaxiPaused
                 ? DeckOpsUiText.T("BtnResume", "继续滑行", "Resume taxi")
                 : DeckOpsUiText.T("BtnPause", "暂停滑行", "Pause taxi");
        }

        private string OpTextMain(DeckOpsAircraft e)
        {
            try
            {
                // 「倒车回出发点 / 已停止滑行」优先报（用户 2026-10-13）
                if (e.TaxiReversing)
                    return DeckOpsUiText.T("OpBacking", "正在倒车返回出发点", "reversing back to the origin");
                if (e.TaxiPaused)
                    return DeckOpsUiText.T("OpPaused", "已停止滑行，等待指令", "taxi paused — awaiting orders");
                // 加油/整备**互斥**（见 TickJobs）：先看"正在做哪件"，别按相位瞎报
                // （整备+加油位子上，相位可能是 AtRearming，但实际在做的是加油）
                var job = e.Job;
                if (job == DeckOpsSpotJob.None)
                    job = e.Phase == DeckOpsPhase.AtRearming ? DeckOpsSpotJob.Service
                        : e.Phase == DeckOpsPhase.AtFueling ? DeckOpsSpotJob.Fuel
                        : DeckOpsSpotJob.None;
                if (job == DeckOpsSpotJob.Fuel && (e.CurrentSpotFeatures & DeckOpsFeature.Fueling) != 0)
                    return e.FuelDuration > e.FuelElapsed
                         ? DeckOpsUiText.Fill("OpFuel", "正在加油，还剩 ${T}，位置 ${Sec}", "Refueling, ${T} left (${Sec})",
                             "T", Mmss(e.FuelDuration - e.FuelElapsed), "Sec", e.CurrentSection)
                         : DeckOpsUiText.Fill("OpFuelDone", "加油完成，位置 ${Sec}", "Refueled (${Sec})", "Sec", e.CurrentSection);
                if (job == DeckOpsSpotJob.Service && (e.CurrentSpotFeatures & DeckOpsFeature.Rearming) != 0)
                    return e.LoadoutApplied
                         ? DeckOpsUiText.Fill("OpSvcDone", "整备完成：挂载 ${L}，位置 ${Sec}", "Serviced: loadout ${L} (${Sec})",
                             "L", DeckOpsUiText.Loadout(e.InstalledLoadoutName), "Sec", e.CurrentSection)
                         : DeckOpsUiText.Fill("OpSvcIng", "正在整备：挂载 → ${L}，还剩 ${T}", "Servicing: loadout → ${L}, ${T} left",
                             "L", string.IsNullOrEmpty(e.ServicingLoadoutName)
                                  ? DeckOpsUiText.T("SvcPickWait", "请在上方选择挂载", "(pick one above)") : DeckOpsUiText.Loadout(e.ServicingLoadoutName),
                             "T", Mmss(Mathf.Max(0f, e.ServiceDuration - e.ServiceElapsed))) + SvcBlockTag(e);

                // 指派已受理、人还在没升上甲板的升降机上（见 DeckOpsMove.HeldOnElevator）：
                // 状态行说清楚"在等电梯"，别显示成"正在滑行"（用户 2026-10-13）。
                if (e.AwaitingElevatorRise)
                    return DeckOpsUiText.Fill("OpWaitElevRise", "已受理，等升降机 ${Sec} 升上甲板后再滑行",
                        "Ordered — will taxi once elevator ${Sec} reaches the deck",
                        "Sec", string.IsNullOrEmpty(e.AwaitingElevatorSection) ? "?" : e.AwaitingElevatorSection);

                switch (e.Phase)
                {
                    case DeckOpsPhase.Hangar:
                        return DeckOpsUiText.T("OpHangar", "在机库等待升上甲板", "In hangar, waiting to come up")
                             + (e.VanillaFallback ? DeckOpsUiText.T("OpHangarVanilla", "，按游戏原生流程", " (vanilla flow)") : "");
                    case DeckOpsPhase.MovingToSlot:
                        return DeckOpsUiText.Fill("OpTaxiElevator", "正在滑行到升降机 ${Sec} 第 ${Slot} 位",
                                                  "Taxiing to elevator ${Sec} slot ${Slot}",
                                                  "Sec", e.ElevatorTargetSection ?? "", "Slot", (e.ElevatorSlot + 1).ToString())
                             + RouteHint(e);
                    case DeckOpsPhase.MovingToZone:
                        return DeckOpsUiText.Fill("OpTaxiZone", "正在滑行到 ${Sec}", "Taxiing to ${Sec}", "Sec",
                                                  string.IsNullOrEmpty(e.TargetSection)
                                                      ? DeckOpsUiText.T("OpSpotTarget", "目标位置", "target spot") : e.TargetSection)
                             + RouteHint(e);
                    case DeckOpsPhase.MovingToLaunch:
                        return DeckOpsUiText.Fill("OpTaxiLaunch", "正在滑行到起飞位 ${Sec}", "Taxiing to launch point ${Sec}",
                                                  "Sec", e.TargetSection ?? "") + RouteHint(e);
                    case DeckOpsPhase.MovingToLaunchHold:
                        return DeckOpsUiText.Fill("OpTaxiLaunchHold", "正在滑行到起飞待位点 ${Sec}",
                                                  "Taxiing to launch hold spot ${Sec}",
                                                  "Sec", e.TargetSection ?? "") + RouteHint(e);
                    case DeckOpsPhase.AtLaunchHold:
                        return DeckOpsUiText.Fill("OpAtLaunchHold", "在待位点 ${Sec} 排队，等起飞位空出",
                                                  "Holding at ${Sec}, waiting for a launch point",
                                                  "Sec", string.IsNullOrEmpty(e.CurrentSection) ? "?" : e.CurrentSection);
                    case DeckOpsPhase.AtLaunchReady:
                        return DeckOpsUiText.Fill("OpAtLaunchReady", "停在起飞位 ${Sec} 待命，按「起飞」放飞",
                                                  "Ready on launch point ${Sec} — press Launch to release",
                                                  "Sec", string.IsNullOrEmpty(e.CurrentSection) ? "?" : e.CurrentSection);
                    case DeckOpsPhase.OnElevator:
                        return DeckOpsUiText.Fill("OpOnElevator", "停在升降机 ${Sec} 第 ${Slot} 位待命，机翼已折叠",
                                                  "Holding on elevator ${Sec} slot ${Slot} (wings folded, awaiting orders)",
                                                  "Sec", e.CurrentSection ?? "", "Slot", (e.ElevatorSlot + 1).ToString());
                    case DeckOpsPhase.AtFueling:
                        return e.FuelDuration > e.FuelElapsed
                             ? DeckOpsUiText.Fill("OpFuelShort", "正在加油，还剩 ${T}", "Refueling, ${T} left",
                                                  "T", Mmss(e.FuelDuration - e.FuelElapsed))
                             : DeckOpsUiText.Fill("OpFuelDone", "加油完成，位置 ${Sec}", "Refueled (${Sec})", "Sec", e.CurrentSection);
                    case DeckOpsPhase.AtRearming:
                        if (e.LoadoutApplied)
                            return DeckOpsUiText.Fill("OpSvcDone", "整备完成：挂载 ${L}，位置 ${Sec}", "Serviced: loadout ${L} (${Sec})",
                                                      "L", DeckOpsUiText.Loadout(e.InstalledLoadoutName), "Sec", e.CurrentSection);
                        return DeckOpsUiText.Fill("OpSvcIng", "正在整备：挂载 → ${L}，还剩 ${T}", "Servicing: loadout → ${L}, ${T} left",
                             "L", string.IsNullOrEmpty(e.ServicingLoadoutName)
                                  ? DeckOpsUiText.T("SvcPickWait", "请在上方选择挂载", "(pick one above)") : DeckOpsUiText.Loadout(e.ServicingLoadoutName),
                             "T", Mmss(Mathf.Max(0f, e.ServiceDuration - e.ServiceElapsed))) + SvcBlockTag(e);
                    case DeckOpsPhase.AtParking:
                        return DeckOpsUiText.Fill("OpParked", "停在存放位 ${Sec}", "Parked at ${Sec}", "Sec", e.CurrentSection ?? "")
                             + (e.LockdownRemaining > 0f
                                 ? DeckOpsUiText.Fill("OpLockTail", "，降落锁定还剩 ${T}", ", landing lock ${T} left", "T", Mmss(e.LockdownRemaining))
                                 : " " + DeckOpsUiText.T("OpParkedIdle", "待命", "standby"));
                    case DeckOpsPhase.PostLanding:
                        if (e.LockdownRemaining > 0f)
                            return DeckOpsUiText.Fill("OpLockNow", "降落锁定中，还剩 ${T}", "Landing lock, ${T} left",
                                                      "T", Mmss(e.LockdownRemaining));
                        return DeckOpsUiText.Fill("OpJustLanded", "刚降落，停在 ${Sec} 待命，派位后开始计算降落锁定",
                                                  "Just landed, holding at ${Sec} (landing CD starts once assigned to a spot)",
                                                  "Sec", string.IsNullOrEmpty(e.CurrentSection)
                                                          ? DeckOpsUiText.T("OpLandedSpot", "降落点", "recovery point") : e.CurrentSection);
                    case DeckOpsPhase.Launching:
                        return DeckOpsUiText.T("OpLaunching", "已移交游戏原生流程：正在起飞", "Handed to vanilla: taking off");
                    case DeckOpsPhase.Approaching:
                    {
                        string what;
                        switch (e.ApproachStage)
                        {
                            case DeckOpsApproachStage.Glide: what = DeckOpsUiText.T("OpAppGlide", "沿进场航线飞行", "flying the approach circuit (vanilla CircuitWaypoints)"); break;
                            case DeckOpsApproachStage.Final: what = DeckOpsUiText.T("OpAppFinal", "切入下滑道", "intercepting glideslope"); break;
                            case DeckOpsApproachStage.Float: what = DeckOpsUiText.T("OpAppFloat", "拉平、追踪降落点", "flaring, tracking recovery point"); break;
                            case DeckOpsApproachStage.Rollout: what = DeckOpsUiText.T("OpAppRollout", "已触舰，滑跑减速", "on deck, rolling out"); break;
                            default: what = DeckOpsUiText.T("OpAppDefault", "返航中，飞向本舰", "returning to the ship"); break;
                        }
                        return DeckOpsUiText.Fill("OpLandingHead", "正在降落：${What}", "Landing (mod): ${What}", "What", what)
                            + (string.IsNullOrEmpty(e.ApproachPointSection) ? "" : " → " + e.ApproachPointSection);
                    }
                    case DeckOpsPhase.Recalling:
                        return e.RecallTimer > 0f
                             ? DeckOpsUiText.Fill("OpRecallingLeft", "正在回收至机库，还剩 ${T}", "Recalling to hangar, ${T} left", "T", Mmss(e.RecallTimer))
                             : DeckOpsUiText.T("OpRecalling", "正在回收至机库", "Recalling to hangar");
                    default:
                        return "";
                }
            }
            catch { return ""; }
        }

        /// <summary>滑行中的补充：还剩几段路 + 到下一段的距离（米）。</summary>
        private static string RouteHint(DeckOpsAircraft e)
        {
            try
            {
                if (e == null || e.Route == null || e.Route.Count == 0) return "";
                if (e.Turning) return DeckOpsUiText.T("RtTurning", "，在推出点原地掉头", "(turning at push-out point)");
                if (e.Docking) return DeckOpsUiText.T("RtDocking", "，正在倒车进位", "(reversing into spot)");
                if (e.Vehicle != null)
                {
                    float d = Vector3.Distance(e.Vehicle.transform.localPosition, e.Route[0]) / 0.0148809375f;
                    return DeckOpsUiText.Fill("RtLeft2", "，还剩 ${N} 段，下一段 ${D} m", "(${N} legs left · next ${D} m)",
                                              "N", e.Route.Count.ToString(), "D", d.ToString("0"));
                }
                return DeckOpsUiText.Fill("RtLeft1", "，还剩 ${N} 段", "(${N} legs left)", "N", e.Route.Count.ToString());
            }
            catch { return ""; }
        }

        /// <summary>秒 → "X 分 Y 秒" / "X 秒"。</summary>
        internal static string Mmss(float sec)
        {
            int t = Mathf.Max(0, Mathf.RoundToInt(sec));
            if (t < 60) return DeckOpsUiText.Fill("MmssSec", "${N} 秒", "${N} s", "N", t.ToString());
            return DeckOpsUiText.Fill("MmssMin", "${M} 分 ${S} 秒", "${M} min ${S} s",
                                      "M", (t / 60).ToString(), "S", (t % 60).ToString());
        }

        /// <summary>
        /// 选中飞机的"当前状态"一行：**挂载 + 油量**（用户 2026-10-10 要求）。
        /// 挂载同时给"实际装的"和"计划/正在整备的目标"；油量给百分比 + 公斤数。
        /// </summary>
        private static string StatText(DeckOpsAircraft e)
        {
            if (e == null) return "";
            try
            {
                // ⚠ 比较一律用**内部名**（`rawLoad`），只有**显示**才走本地化名
                string rawLoad = e.InstalledLoadoutName;
                string load = string.IsNullOrEmpty(rawLoad)
                              ? DeckOpsUiText.T("StUnknown", "未知", "(unknown)") : DeckOpsUiText.Loadout(rawLoad);
                string planned = "";
                if (!string.IsNullOrEmpty(e.ServicingLoadoutName) && !string.Equals(e.ServicingLoadoutName, rawLoad, StringComparison.OrdinalIgnoreCase))
                    planned = " → " + DeckOpsUiText.Loadout(e.ServicingLoadoutName);
                else if (!string.IsNullOrEmpty(e.LoadoutName) && !string.Equals(e.LoadoutName, rawLoad, StringComparison.OrdinalIgnoreCase))
                    planned = DeckOpsUiText.Fill("StTarget", "，目标 ${L}", "(target ${L})", "L", DeckOpsUiText.Loadout(e.LoadoutName));

                string fuel = "";
                // **直升机也认**（用户 2026-10-11："直升机读取油量失败"）：统一走 `DeckOpsFuel.TryGet`
                float cur = 0f, max = 0f;
                if (DeckOpsFuel.TryGet(e.Vehicle, out cur, out max) && max > 1f)
                {
                    fuel = "　" + DeckOpsUiText.Fill("StFuel", "油量 ${P}%（${C} / ${M} kg）", "fuel ${P}% (${C} / ${M} kg)",
                                              "P", (100f * cur / max).ToString("0"),
                                              "C", cur.ToString("0"), "M", max.ToString("0"));
                }
                return DeckOpsUiText.Fill("StLoadout", "挂载 ${L}", "Loadout ${L}", "L", load) + planned + fuel;
            }
            catch { return ""; }
        }

        /// <summary>当前选中的那架（没有就 null）。</summary>
        private DeckOpsAircraft Sel()
        {
            DeckOpsAircraft ent = null;
            if (_sel != null) FlightDeckOpsRuntime.TryGet(_sel, out ent);
            return ent;
        }

        /// <summary>一行"标签 + 控件"（窄列里排下拉用）。</summary>
        private static StackPanel DropRow(string label, ComboBox combo)
        {
            var sp = new StackPanel { Orientation = Noesis.Orientation.Horizontal, Margin = new Thickness(0f, 2f, 0f, 0f) };
            sp.Children.Add(new TextBlock { Text = label, Foreground = Brush(0xFF8A97A6), Margin = new Thickness(0f, 4f, 4f, 0f) });
            combo.Width = 150f; combo.Height = 30f;
            sp.Children.Add(combo);
            return sp;
        }

        /// <summary>图例的一小块：色块 + 短标签。</summary>
        private static StackPanel Swatch(uint argb, string label)
        {
            var sp = new StackPanel { Orientation = Noesis.Orientation.Horizontal, Margin = new Thickness(9f, 4f, 0f, 0f) };
            sp.Children.Add(new Rectangle
            {
                Width = 10f, Height = 10f, Fill = Brush(argb),
                Margin = new Thickness(0f, 2f, 4f, 0f)
            });
            sp.Children.Add(new TextBlock { Text = label, Foreground = Brush(0xFFB8C4D0) });
            return sp;
        }

        private static TextBlock Section(string t)
        {
            return new TextBlock { Text = t, Foreground = Brush(0xFF8A97A6), Margin = new Thickness(0f, 4f, 0f, 0f) };
        }
        private static TextBlock Tiny(string t)
        {
            return new TextBlock { Text = t, Foreground = Brush(0xFF6F7C8A), TextWrapping = TextWrapping.Wrap };
        }
        private static TextBlock Label(string t, float w = 30f)
        {
            return new TextBlock { Text = t, Foreground = Brush(0xFF8A97A6), MinWidth = w, Margin = new Thickness(0f, 3f, 0f, 0f) };
        }
        private static Button Btn(string t, Action act)
        {
            // ⚠ `Focusable=false` / `IsTabStop=false`：**别让面板控件抢键盘焦点**（用户 2026-10-11：
            // "给视线跟随的空格快捷键删了"）。Noesis 是 WPF 那套默认行为 —— 点过的控件会拿到焦点，
            // 之后按**空格**就是对焦控件再来一次（勾选框被再切换一次、按钮被再点一次），
            // 而空格在游戏里是原版 `Pause`（`user/controls.ini` 里 `Pause=Space`）⇒ 全被面板吃掉了。
            var b = new Button { Content = t, Height = 30f, Margin = new Thickness(0f, 2f, 0f, 0f),
                                Focusable = false, IsTabStop = false };
            if (act != null) b.Click += (s, e) => act();
            return b;
        }
        /// <summary>cfg 里《自动清空着舰区》的当前值（勾选框的初始状态；读不到就当关）。</summary>
        private static bool AutoClearOfCfg()
        {
            try { var c = FlightDeckOpsConfig.Loaded; return c != null && c.AutoClearLandingArea; }
            catch { return false; }
        }

        private static bool AutoRecallOfCfg()
        {
            try { var c = FlightDeckOpsConfig.Loaded; return c != null && c.AutoRecallToHangar; }
            catch { return false; }
        }

        /// <summary>cfg 里《到达加油位自动加油》的当前值（勾选框初始状态；读不到就当开）。</summary>
        private static bool AutoRefuelOfCfg()
        {
            try { var c = FlightDeckOpsConfig.Loaded; return c == null || c.AutoRefuelOnArrival; }
            catch { return true; }
        }

        /// <summary>cfg 里《到达起飞位自动起飞》的当前值（勾选框初始状态；读不到就当开）。</summary>
        private static bool AutoLaunchOfCfg()
        {
            try { var c = FlightDeckOpsConfig.Loaded; return c == null || c.AutoLaunchOnArrival; }
            catch { return true; }
        }

        /// <summary>勾选框（面板上的运行时开关用）。
        /// ⚠ **不可聚焦**：否则点过一次之后按**空格**会把勾选再翻一次（Noesis/WPF 默认行为），
        /// 而空格是原版 `Pause` —— 用户 2026-10-11："给视线跟随的空格快捷键删了"。</summary>
        private static CheckBox Chk(string t, bool init, Action<bool> onToggle)
        {
            var c = new CheckBox { Content = t, IsChecked = init, Margin = new Thickness(0f, 3f, 0f, 0f),
                                   Focusable = false, IsTabStop = false };
            if (onToggle != null) c.Click += (s, e) =>
            {
                try { onToggle(c.IsChecked == true); } catch { /* 忽略 */ }
            };
            return c;
        }

        internal static SolidColorBrush Brush(uint argb)
        {
            return new SolidColorBrush(NColor.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
        }
    }

    /* ══════════════════════════════════════════════════════════════════════
     *  地图：现场渲染的当前舰船俯视图 + 点位/飞机方块 + 鼠标
     * ══════════════════════════════════════════════════════════════════════ */
    /// <summary>
    /// 甲板地图。**用 `Canvas` 而不是 `FrameworkElement`**：自带 OnRender 之外还能挂子控件，
    /// 子控件画在本层 OnRender 之上 —— 选中飞机的状态标签就是这么叠在最上层的
    /// （用户 2026-10-10：飞机标记要在最上层、选中后在标记上方显示状态）。
    /// </summary>
    internal sealed class DeckOpsMapView : Canvas
    {
        private readonly FlightDeck _deck;
        private readonly TextBlock _selTag = new TextBlock();   // 选中飞机的状态标签（叠在最上层）

        private Texture2D _unityTex;          // 现场渲染出来的原图（留活：重新横置/镜像时要再切一次）
        private Texture2D _unityTexRot;       // 横置（+镜像）后的图 —— Noesis 包的是这张，别 Destroy
        private TextureSource _tex;
        private ImageBrush _brush;
        private ObjectBase _texShip;
        private Vector2 _center; private float _half;   // 渲染取景中心/半幅（世界单位，仅作参考）
        /* 实测标定（渲染时量的，和浏览器编辑器同一套）：模型原点的像素 + 每单位像素 + 轴方向 */
        private float _calU, _calV, _pix, _xAxisU, _zAxisV;
        private float _texW, _texH;                     // 渲染出来的**未旋转**图尺寸
        /* 舰体本地包围盒（首尾/两舷）—— 取景用 */
        private bool _hasLocalBox;
        private float _localMinX, _localMaxX, _localMinZ, _localMaxZ;
        private bool _busy;

        private float _zoom = 1f, _panX, _panY;
        /// <summary>
        /// 贴图横轴镜像。**默认开**：标定是从 PNG 文件量的（v 向下），而 Noesis 从 Unity 贴图采样
        /// 走的是 WPF 那套 Y 向下、通常与 Unity 的相反 → 显示出来会上下颠倒，这里预先纠掉。
        /// 如果实测发现反了，按面板上的「横置翻转」即可。
        /// </summary>
        private bool _flipX = false;
        /// <summary>
        /// 贴图取向开关（**只动图、不动标记**，用来把图对到标记上）：
        /// `_ccw` = 贴图转 180°；`_flipX` = 贴图沿横轴镜像。
        /// 标记固定走"顺时针"那一套（`WorldToRotPixel`）；两个开关合起来能覆盖
        /// {原样, 180°, 竖向镜像, 横向镜像} 四种误差 —— 对不上就挨个按，最多四下必中。
        /// </summary>
        private bool _ccw = true;

        public bool PickMode;

        // ---- 重叠点位：同一点再点一次就切换到下一个候选（照浏览器编辑器"再点一次可循环切换"）----
        /// <summary>上次点击命中的候选（kind, section），以及当前循环到第几个。</summary>
        private List<KeyValuePair<string, string>> _cycleHits;
        private int _cycleIdx;
        private Point _cycleAt;
        /// <summary>本次点击命中了多个重叠点位 → 面板**先别关** `PickMode`，好让再点一次切换。</summary>
        public bool KeepPickMode;
        /// <summary>重叠提示（面板把它接在"已下达 → X"后面显示；取完即清）。</summary>
        public string PickHint;

        public Action<ObjectBase> OnAircraftPicked;
        public Action<ObjectBase> OnAircraftRightClick;         // 右键一架飞机（面板据此弹原版右键菜单）
        public Action<List<KeyValuePair<string, string>>> OnPointsRightClick;   // 右键起飞位/降落位（重叠时多个）(kind, section)
        public Action<string, string> OnSpotPicked;             // (kind, section)
        public Action<string> OnStatus;
        public string Note = "";

        /// <summary>
        /// **画所有在走路径**（用户 2026-10-12）：甲板图为 false（只画选中那架的路径），
        /// 甲板进程表为 true（所有飞机的路径都用**透明的白线**画，**正在降落的用橙色**）。
        /// </summary>
        public bool ShowAllPaths;

        public DeckOpsMapView(FlightDeck deck)
        {
            _deck = deck;
            // 背景由 OnRender 自己铺
            MouseLeftButtonDown += OnDown;
            MouseMove += OnMove;                // 左键拖动＝平移（移动过就不是"点击"，不会误选）
            MouseLeftButtonUp += OnUp;
            MouseRightButtonDown += OnRightDown;

            // 选中飞机的状态标签：子控件 → 画在本层之上（即"飞机标记的最上层"）
            _selTag.Foreground = new SolidColorBrush(NColor.FromArgb(255, 255, 232, 150));
            _selTag.Visibility = Visibility.Collapsed;
            _selTag.IsHitTestVisible = false;   // 标签不挡点击
            Children.Add(_selTag);              // Canvas 子控件才是"最上层"
        }

        /// <summary>选中哪架（面板把它设进来；地图会在它的方块上方写状态）。</summary>
        public ObjectBase Selected { get { return _selected; } set { _selected = value; } }
        private ObjectBase _selected;

        /// <summary>
        /// **选中的整队**（用户 2026-10-12："甲板进程表选小队，应该在甲板图高亮这个小队内的所有飞机"）——
        /// 队内每一架都画**白色描边**（选中的那架描边更粗、另外还有状态标签）。
        /// </summary>
        public UnitFormation SelectedSquad;

        /// <summary>FrameworkElement 默认 DesiredSize 是 0，给个像样的期望尺寸免得被压扁。</summary>
        protected override Size MeasureOverride(Size availableSize)
        {
            float w = float.IsInfinity(availableSize.Width) ? 480f : availableSize.Width;
            float h = float.IsInfinity(availableSize.Height) ? 320f : availableSize.Height;
            return new Size(w, h);
        }

        /// <summary>
        /// **把底图裁在自己的框里**（用户 2026-10-10 报"底图超出 UI 框定范围"）——
        /// 层里的 `DrawRectangle` 不会自动被控件边界裁掉，得显式挂 `Clip`。
        /// </summary>
        protected override Size ArrangeOverride(Size finalSize)
        {
            Size s = base.ArrangeOverride(finalSize);
            try
            {
                Clip = new RectangleGeometry { Rect = new NRect(0f, 0f, (float)s.Width, (float)s.Height) };
            }
            catch { /* 忽略 */ }
            return s;
        }

        public bool FlipX { get { return _flipX; } set { _flipX = value; } }
        public bool Ccw { get { return _ccw; } set { _ccw = value; } }
        public void CycleZoom() { _zoom = _zoom > 1.01f ? 1f : (_zoom < 1.5f ? 1.6f : 1f); }
        public void InvalidateDeck() { _texShip = null; Note = ""; }

        /// <summary>
        /// 每帧由 Update 调（**不能放在 OnRender 里**：那会儿正在 Noesis 的绘制阶段，
        /// 再调 Camera.Render 有重入风险）。渲染只在需要时做一次。
        /// </summary>
        public void Tick()
        {
            var ship = _deck != null ? _deck._baseObject : null;
            if (ship != null && !ReferenceEquals(_texShip, ship)) EnsureTexture(ship);
            InvalidateVisual();
        }

        /* ── 底图：现场渲染这艘船（不读磁盘上的旧快照） ── */
        private void EnsureTexture(ObjectBase ship)
        {
            if (ship == null || ReferenceEquals(_texShip, ship) || _busy) return;
            _busy = true;
            try
            {
                // 面板底图画**整舰**（含舰体主体）—— 净图那条按部件名筛，很多附加舰的主体会被筛掉，
                // 底图就成了"没有主体"的一张图（用户 2026-10-14 报的就是这个）。
                var shot = DeckOpsTopView.Render(ship, false);
                if (shot == null || shot.Texture == null) { Note = DeckOpsUiText.T("NoteNoTex", "底图渲染失败：未获取到贴图", "Map render failed: no texture"); return; }
                if (_unityTex != null) UnityEngine.Object.Destroy(_unityTex);
                _unityTex = shot.Texture;
                _center = shot.Center; _half = shot.Half;
                // 实测标定 + 舰体包围盒：对齐与取景全靠它们
                _calU = shot.OriginU; _calV = shot.OriginV; _pix = shot.PixPerUnit;
                _xAxisU = shot.XAxisU; _zAxisV = shot.ZAxisV;
                _texW = shot.Texture.width; _texH = shot.Texture.height;
                _hasLocalBox = shot.HasLocalBox;
                _localMinX = shot.LocalMinX; _localMaxX = shot.LocalMaxX;
                _localMinZ = shot.LocalMinZ; _localMaxZ = shot.LocalMaxZ;
                _texShip = ship;
                RebuildRotated();
                Note = DeckOpsUiText.Fill("NoteRendered", "底图：现场渲染 ${What}，横置并按舰体取景",
                                          "Map: rendered live ${What} (sideways, framed to hull)",
                                          "What", DeckOpsTopView.Label(ship))
                     + (string.IsNullOrEmpty(shot.Note) ? ""
                        : DeckOpsUiText.Fill("NoteTail", " · ${S}", " (${S})", "S", shot.Note));
            }
            catch (Exception e)
            {
                Note = DeckOpsUiText.Fill("NoteFail", "底图渲染失败：${M}", "Map render failed: ${M}", "M", e.Message);
            }
            finally { _busy = false; }
        }

        /// <summary>
        /// 把渲染出来的原图**横置**（顺时针 90°，舰体长轴变横向；`_flipX` 时再镜像一次）后交给 Noesis。
        /// 换方向不用重渲，从留活的原图重切一次就行。
        /// </summary>
        public void RebuildRotated()
        {
            try
            {
                if (_unityTex == null) return;
                if (_tex != null) { _tex.Dispose(); _tex = null; }
                if (_unityTexRot != null) UnityEngine.Object.Destroy(_unityTexRot);
                _unityTexRot = DeckOpsTexUtil.Rotate90(_unityTex, _ccw, _flipX);
                _tex = new TextureSource(_unityTexRot);
                _brush = new ImageBrush(_tex) { Stretch = Stretch.Fill };
                InvalidateVisual();
            }
            catch (Exception e) { FlightDeckOpsDebug.Warn("FlightDeckOps: 底图横置失败: " + e.Message); }
        }

        /* ── 映射 ──────────────────────────────────────────────────────────
         * **与浏览器编辑器同一套**：用渲染时实测的标定
         *   `OriginU/OriginV/PixPerUnit/zAxisV`（模型原点落在哪个像素、一个世界单位多少像素、
         *   +Z 在 v 上的方向）算"世界 → 底图像素"，再按 `RotateCW` 的 (u,v)→(h-1-v,u) 换到横置像素。
         * 取景用**舰体本地包围盒（首尾/两舷，`shot.Local*`）**等比铺满视图 ——
         * 于是标记与底图**对得上**，一打开面板航母首尾也都在框内。
         * 没有标定（渲染失败）时退化成"整幅横置底图"，至少不炸。                       */

        /// <summary>
        /// 世界（舰体本地 x/z）→ 底图**未旋转**像素。
        /// 直接用实测标定的两个轴方向（编辑器 `applyBgMeta` 里 bg.x/bg.z/bgSgn 那套化简后的等价形式）：
        /// `u = originU + xAxisU·x·pixPerUnit`、`v = originV + zAxisV·z·pixPerUnit`。
        /// </summary>
        private bool WorldToShotPixel(float wx, float wz, out float u, out float v)
        {
            u = 0f; v = 0f;
            if (_texW <= 1f || _pix <= 0f) return false;
            float ax = Mathf.Approximately(_xAxisU, 0f) ? 1f : Mathf.Sign(_xAxisU);   // 拿不到就按 +1
            float az = Mathf.Approximately(_zAxisV, 0f) ? -1f : Mathf.Sign(_zAxisV);
            u = _calU + ax * wx * _pix;
            v = _calV + az * wz * _pix;
            return true;
        }

        /// <summary>
        /// 世界 → **横置后**底图像素。这里固定成"顺时针"那一套（横轴 = 原来的 v 轴反向、纵轴 = u）：
        /// 标记的坐标系**不跟着** `_ccw` / `_flipX` 动 —— 那两个开关只旋转/镜像**贴图**，
        /// 让玩家把"图"对到"标记"上。
        ///
        /// 为什么要这样：Noesis 从 Unity 贴图采样时的 v 方向和 PNG 的约定**不一定一致**，
        /// 那种误差是"镜像"而不是"旋转"，光靠顺/逆时针（互为 180°）永远对不上
        /// （用户 2026-10-10 报"标记和图对不上、是相反 180 度的"）。
        /// </summary>
        private bool WorldToRotPixel(float wx, float wz, out float nu, out float nv)
        {
            nu = 0f; nv = 0f;
            float u, v;
            if (!WorldToShotPixel(wx, wz, out u, out v)) return false;
            nu = (_texH - 1f) - v;        // 横轴 = 原来的 v 轴（反向）→ 舰体长轴横向
            nv = u;                       // 纵轴 = 原来的 u 轴
            return true;
        }

        /// <summary>取景：把"舰体包围盒"等比铺进视图（含 6% 边距），返回 缩放 k 与 偏移。</summary>
        private void ViewFit(out float k, out float ox, out float oy)
        {
            float w = ActualWidth, h = ActualHeight;
            k = 1f; ox = 0f; oy = 0f;
            if (w <= 1f || h <= 1f) return;

            float minU = float.MaxValue, maxU = float.MinValue, minV = float.MaxValue, maxV = float.MinValue;
            Action<float, float> grow = (wx, wz) =>
            {
                float nu, nv;
                if (!WorldToRotPixel(wx, wz, out nu, out nv)) return;
                minU = Mathf.Min(minU, nu); maxU = Mathf.Max(maxU, nu);
                minV = Mathf.Min(minV, nv); maxV = Mathf.Max(maxV, nv);
            };

            if (_hasLocalBox)
            {
                grow(_localMinX, _localMinZ); grow(_localMaxX, _localMinZ);
                grow(_localMinX, _localMaxZ); grow(_localMaxX, _localMaxZ);
            }
            if (minU > maxU)                       // 没标定/没盒子：退化成"整幅横置底图"
            {
                minU = 0f; maxU = Mathf.Max(_texH - 1f, 1f);
                minV = 0f; maxV = Mathf.Max(_texW - 1f, 1f);
            }

            float bw = Mathf.Max(maxU - minU, 1e-3f), bh = Mathf.Max(maxV - minV, 1e-3f);
            k = Mathf.Min(w / bw, h / bh) * 0.94f * _zoom;
            ox = w * 0.5f - (minU + maxU) * 0.5f * k + _panX;
            oy = h * 0.5f - (minV + maxV) * 0.5f * k + _panY;
        }

        private bool WorldToView(Vector3 local, out Vector2 p)
        {
            p = Vector2.zero;
            float nu, nv;
            if (!WorldToRotPixel(local.x, local.z, out nu, out nv)) return false;
            float k, ox, oy;
            ViewFit(out k, out ox, out oy);
            p = new Vector2(ox + nu * k, oy + nv * k);
            return true;
        }

        /// <summary>横置底图整幅在视图里的矩形（四角走同一套映射，所以和标记严丝合缝）。</summary>
        private NRect DeckRect()
        {
            float k, ox, oy;
            ViewFit(out k, out ox, out oy);
            return new NRect(ox, oy, Mathf.Max((_texH - 1f) * k, 0f), Mathf.Max((_texW - 1f) * k, 0f));
        }

        /* ── 绘制 ──
         * 元素与配色**照抄浏览器版编辑器**：
         *   升降机＝方块(黄) / 起飞位＝菱形(蓝) / 降落点＝菱形(紫) / 普通滑行点＝空心圆(红)
         *   存放位＝**按功能着色的实心圆**（整备蓝 / 加油橙 / 存放绿）/ 飞机＝方块(红·浅绿)
         * 每个有朝向的点再画一条 16px 朝向线（0°＝+Z，屏幕横轴＝舰体 z、纵轴＝舰体 x）。          */
        protected override void OnRender(DrawingContext ctx)
        {
            base.OnRender(ctx);
            float w = ActualWidth, h = ActualHeight;
            if (w <= 1f || h <= 1f) return;

            ctx.DrawRectangle(new SolidColorBrush(NColor.FromArgb(255, 10, 16, 22)), null, new NRect(0f, 0f, w, h));
            if (_brush != null) ctx.DrawRectangle(_brush, null, DeckRect());

            // 近处叠在一起的点位 → 先算好"这堆里我是第几个"（见 BuildStackOffsets），绘制时按它往外画
            BuildStackOffsets();

            // 点位（不画路点/路径）
            DrawPointKind(ctx, _deck._elevators, "Elevator");
            DrawPointKind(ctx, _deck._launchPoints, "Launch");
            DrawPointKind(ctx, _deck._recoveryPoints, "Recovery");
            DrawSpotPoints(ctx);
            DrawZoneSpots(ctx);

            // ★ **净空中的甲板区：半透明红铺一层**（用户 2026-10-11："在武装时在甲板图用透明红色画上甲板区"）
            //   —— 画在点位/飞机**之前**，这样标记和飞机仍压在它上面、不会被挡住。
            DrawClearZones(ctx);

            // ★ **在走路径**（用户 2026-10-12）：白色半透明折线；正在降落的用橙色。
            //   画在飞机方块之前 ⇒ 飞机标记仍压在线上。
            DrawPaths(ctx);

            // 甲板上的飞机：**画在最后 = 在点位标记的最上层**（方块 + 机头朝向 + 深色描边好认）
            var list = FlightDeckOpsRuntime.Snapshot();
            string selText = null; Vector2 selAt = default(Vector2);
            for (int i = 0; i < list.Count; i++)
            {
                var e = list[i];
                if (e == null || e.Vehicle == null || e.Deck != _deck) continue;
                // ★ **只画甲板上的**：`Airborne` / `Approaching` 的飞机还在 `Snapshot()` 里，
                //   但它们的位置早就飞出甲板范围了 —— 投影到甲板图上会变成位置诡异的杂散标记
                //   （用户 2026-10-17 报"甲板图有一个鬼畜的扇形"）。Approaching 的**进场路径**
                //   仍由 `DrawPaths` 单独画（橙色），不受这里影响。
                if (e.Phase == DeckOpsPhase.Airborne || e.Phase == DeckOpsPhase.Approaching) continue;
                Vector3 local; float hdg;
                if (!LocalOf(e.Vehicle, out local, out hdg)) continue;
                Vector2 q;
                if (!WorldToView(local, out q)) continue;
                bool helo = e.Vehicle is Helicopter;
                uint col = helo ? 0xFF80E080u : 0xFFFF735Au;

                // ★ **闪烁提示**（整备完成 / 加油完成 / 降落后移交 —— 用户 2026-10-11：
                //   "应该在甲板图上闪烁描边（0.5s 切换黑白），选中后停止"）：
                //   描边 **0.5 s 在黑 / 白之间切一次**；**玩家一选中这架就停**（顺手把标记清掉）。
                bool isSel = ReferenceEquals(e.Vehicle, _selected);
                // **选中的整队里的每一架**也描白边（用户 2026-10-12）——选中的那架更粗、另有状态标签
                bool inSquad = false;
                if (!isSel && SelectedSquad != null)
                {
                    try { inSquad = ReferenceEquals(e.Vehicle.Formation, SelectedSquad); } catch { /* 忽略 */ }
                }
                uint stroke = 0xFF10161Eu;                                  // 平常：深色描边（压在所有标记之上）
                if (e.NeedsAttention)
                {
                    if (isSel) e.NeedsAttention = false;                    // 选中 → 停
                    else stroke = (Mathf.FloorToInt(Time.unscaledTime / 0.5f) & 1) == 0
                                  ? 0xFF000000u : 0xFFFFFFFFu;              // 黑 ⇄ 白
                }
                DrawShape(ctx, Shape.Square, q, 6f, col, stroke);
                DrawHeading(ctx, q, hdg, 14f, col);
                if (isSel || inSquad)
                {
                    if (isSel)
                    {
                        // 地图上的选中标签也带上机型（用户 2026-10-13："要显示飞机型号"）
                        string typeTag = (e.VehicleType != null && !string.IsNullOrEmpty(e.VehicleType.DisplayName))
                                       ? DeckOpsUiText.Fill("SelType", "，机型 ${T}", " (${T})", "T", e.VehicleType.DisplayName) : "";
                        selText = NameOf(e.Vehicle) + typeTag + "　" + DeckOpsPanelRoot.PhaseOf(e);
                        selAt = q;
                    }
                    ctx.DrawRectangle(null, new Pen { Brush = new SolidColorBrush(ColorOf(0xFFFFFFFFu)), Thickness = isSel ? 1.6f : 1.2f },
                                      new NRect(q.x - 8f, q.y - 8f, 16f, 16f));
                }
            }

            // 选中飞机的状态：写在方块**上方**（子控件，永远在标记之上）
            if (selText != null)
            {
                _selTag.Text = selText;
                _selTag.Visibility = Visibility.Visible;
                Canvas.SetLeft(_selTag, selAt.x + 10f);
                Canvas.SetTop(_selTag, selAt.y - 20f);
            }
            else _selTag.Visibility = Visibility.Collapsed;
        }

        private static string NameOf(ObjectBase ob)
        {
            try
            {
                DeckOpsAircraft e;
                if (ob != null && FlightDeckOpsRuntime.TryGet(ob, out e) && e != null) return e.DisplayName;
                return ob != null ? ob.getUIDAndName() : "?";
            }
            catch { return "?"; }
        }


        private enum Shape { Square, Diamond, Circle, FilledCircle }

        /// <summary>
        /// 这个点位现在是不是**被锁住**了（被 `DeckOpsBlocks` 双向互斥、或被 `DeckOpsBlockedBy` 单向排斥挡住）——
        /// 锁住的话地图上画得**很淡**（用户 2026-10-11："我说的减小透明度应该是对于被互斥锁住的位置，
        /// 并且透明度减的不够"）。
        /// </summary>
        private bool IsSpotLocked(string section)
        {
            try
            {
                if (string.IsNullOrEmpty(section)) return false;
                // 用户 2026-10-11："已经互斥（虽然是空位但是不能进入的点位）应该是非常透明的" ——
                // 凡是"现在进不去"的都算：被别的飞机占着/已被预定、单向排斥（出路被堵）、或压着开着的起飞位。
                // （`DeckOpsBlocks` 只做整备互斥、**不挡进入**，所以不算。）
                if (DeckOpsZones.SpotClaimedBy(_deck, section, null) != null) return true;    // 已被占 / 已被预定
                if (DeckOpsZones.RouteBlockedBy(_deck, section, null) != null) return true;   // 单向排斥（出路被堵）
                // ★ **被"开着的"起飞位/降落位互斥的存放位**也算锁住（用户 2026-10-11："让和打开的起飞位互斥的
                //   存放点位，直接变成非常透明的"）—— 这一条以前只在派活拒绝判定里用，图上漏了。
                if (!string.IsNullOrEmpty(DeckOpsZones.BlockedByOpenPoint(_deck, section))) return true;
            }
            catch { /* 忽略 */ }
            return false;
        }

        /// <summary>被锁 / 关掉时的"很淡"色：同色、alpha 只留 ~12%（原来 0x50 太不明显）。</summary>
        /// <summary>被锁 / 关掉时的色：同色、alpha 只留 **~7%**（用户 2026-10-11 反复强调"应该非常透明"，
        /// 上一版 0x20≈12% 还不够淡）。</summary>
        private static uint Dimmed(uint rgb) { return (rgb & 0x00FFFFFFu) | 0x12000000u; }

        /// <summary>
        /// 画**分区点**（存放 / 加油 / 整备），按位子功能着色（与浏览器编辑器同色）。
        /// （以前还有"显示仅停机位/加油位/整备位"三个勾选过滤，用户 2026-10-11 要求删掉 —— 一律全画。）
        /// </summary>
        private void DrawSpotPoints(DrawingContext ctx)
        {
            try
            {
                if (_deck._taxiPoints == null) return;
                var prof = DeckOpsRegistry.GetOrCreate(_deck);
                if (prof == null) return;
                for (int i = 0; i < _deck._taxiPoints.Count; i++)
                {
                    var tp = _deck._taxiPoints[i];
                    if (tp == null || string.IsNullOrEmpty(tp._sectionName)) continue;
                    var f = prof.FeatureOf(tp._sectionName);
                    if (f == DeckOpsFeature.None) continue;                 // 不是分区点
                    bool fuel = (f & DeckOpsFeature.Fueling) != 0;
                    bool rearm = (f & DeckOpsFeature.Rearming) != 0;
                    Vector2 q;
                    if (!WorldToView(tp._position, out q)) continue;
                    // **加油 + 整备同一个位子 → 画嵌套圆**（外圈加油橙、内芯整备青），跟浏览器编辑器同一套观感；
                    // 单一功能的还是实心圆（用户 2026-10-11："整备加油位的甲板图图标应该是嵌套圆，现在只显示蓝色"）。
                    bool locked = IsSpotLocked(tp._sectionName);
                    float sd = StackD(tp._sectionName);                     // 近点叠加：这堆里往外挪一点
                    if (locked)
                    {
                        // 用不了（被互斥 / 被"开着的起飞位"挡着 / 已被占）→ **空心，只剩一圈描边**
                        uint c0 = (fuel && rearm) ? 0xFFFFB347u : fuel ? 0xFFFFB347u : rearm ? 0xFF45C8E8u : 0xFF63B970u;
                        DrawShape(ctx, Shape.FilledCircle, q, 5f + sd, Dimmed(c0), c0);
                    }
                    else if (fuel && rearm)
                    {
                        // 加油 + 整备同一个位子 → 嵌套圆（外圈加油橙、内芯整备青）
                        DrawShape(ctx, Shape.FilledCircle, q, 6.5f + sd, 0xFFFFB347u, 0xFFFFB347u);
                        DrawShape(ctx, Shape.FilledCircle, q, 3.5f + sd, 0xFF45C8E8u, 0xFF45C8E8u);
                    }
                    else
                    {
                        uint col = fuel ? 0xFFFFB347u : rearm ? 0xFF45C8E8u : 0xFF63B970u;
                        DrawShape(ctx, Shape.FilledCircle, q, 5f + sd, col, col);
                    }
                }
            }
            catch { /* 忽略 */ }
        }

        /// <summary>舰体本地坐标 + 舰体本地朝向（度）。</summary>
        private bool LocalOf(ObjectBase veh, out Vector3 local, out float heading)
        {
            local = Vector3.zero; heading = 0f;
            try
            {
                var ship = _deck._baseObject.transform;
                local = ship.InverseTransformPoint(veh.transform.position);
                Vector3 fwd = ship.InverseTransformDirection(veh.transform.forward);
                heading = Mathf.Atan2(fwd.x, fwd.z) * Mathf.Rad2Deg;
                return true;
            }
            catch { return false; }
        }

        private void DrawPointKind(DrawingContext ctx, IEnumerable<FlightDeckPoint> pts, string kind)
        {
            if (pts == null) return;
            foreach (var p in pts)
            {
                if (p == null) continue;
                Vector2 q;
                if (!WorldToView(p._position, out q)) continue;

                uint col = kind == "Elevator" ? 0xFFFFD24Au : kind == "Launch" ? 0xFF5AA2FFu : 0xFFE066E0u;
                // **被锁上的点位画得很淡**（用户 2026-10-11）：关掉的起飞位/降落位（面板那两颗开关）、
                // 以及被互斥/单向排斥锁住的点位。
                if ((kind == "Launch" || kind == "Recovery")
                    && (!DeckOpsPointToggle.IsEnabled(_deck, p._sectionName) || IsSpotLocked(p._sectionName)))
                    col = Dimmed(col);      // 同色、alpha 只留 ~12%（原来 0x50 用户嫌不够淡）
                else if (kind != "Launch" && kind != "Recovery" && IsSpotLocked(p._sectionName))
                    col = Dimmed(col);      // 存放位同理
                if (kind == "Elevator")
                {
                    DrawShape(ctx, Shape.Square, q, 6f + StackD(p._sectionName), col, col);
                    // 多点梯：**每一位各画一个方块**（用户 2026-10-11："双点的升降机，甲板图应该显示双点位而不是一个"）。
                    // 位子坐标是"平台在下位"那套，画到**甲板层**才对得上飞机停的位置。
                    var slots = SlotsOf(p as Elevator);
                    if (slots != null && slots.Count > 1)
                        for (int i = 0; i < slots.Count; i++)
                        {
                            Vector2 q2;
                            if (!WorldToView(DeckOpsLanding.DeckSpotOnDeck(_deck, slots[i]), out q2)) continue;
                            if (Math.Abs(q2.x - q.x) < 0.5f && Math.Abs(q2.y - q.y) < 0.5f) continue;
                            DrawShape(ctx, Shape.Square, q2, 5f + StackD(p._sectionName + "#s" + i), col, col);
                        }
                }
                else DrawShape(ctx, Shape.Diamond, q, 7f + StackD(p._sectionName), col, col);

                // 朝向：升降机用 SpawnRotation，起飞位/降落点用段里的 Rotation
                var el = p as Elevator;
                float rot = el != null ? el._spawnRotation : ReadRotation(p);
                DrawHeading(ctx, q, rot, 16f, col);
            }
        }

        /// <summary>
        /// 起飞位/降落点的 Rotation（`FlightDeckPoint` 没有直接字段，只能从 ini 读；读不到就不画朝向）。
        /// ⚠ `DeckOpsIni.Resolve` 会走文件解析，**绝不能每帧每点调一次** → 按段名缓存。
        /// </summary>
        private readonly Dictionary<string, float> _rotCache = new Dictionary<string, float>();

        private float ReadRotation(FlightDeckPoint p)
        {
            if (p == null || string.IsNullOrEmpty(p._sectionName)) return float.NaN;
            float cached;
            if (_rotCache.TryGetValue(p._sectionName, out cached)) return cached;
            float rot = float.NaN;
            try
            {
                var obp = _deck != null ? _deck._baseObject : null;
                var ini = (obp != null && obp._obp != null) ? DeckOpsIni.Resolve(obp._obp) : null;
                if (ini != null && ini.doesSectionExist(p._sectionName) && ini.doesKeyExist(p._sectionName, "Rotation"))
                    rot = ini.readValue(p._sectionName, "Rotation", 0f, false);
            }
            catch { }
            _rotCache[p._sectionName] = rot;
            return rot;
        }

        private void DrawZoneSpots(DrawingContext ctx)
        {
            // ⚠ **这里只画朝向线**：分区点的**圆**统一由 `DrawSpotPoints` 画（那边才带"锁定判定 + 非常透明 +
            //   加油/整备嵌套圆"那一套）。以前这里又画了一遍同样的实心圆 ⇒ 与 `DrawSpotPoints` **alpha 叠加**
            //   ⇒ "被互斥 / 关掉 → 非常透明"根本看不出来（用户 2026-10-11："你是不能理解吗？"）。
            var prof = _deck != null ? DeckOpsRegistry.GetOrCreate(_deck) : null;
            if (prof == null || _deck._taxiPoints == null) return;
            foreach (var tp in _deck._taxiPoints)
            {
                if (tp == null) continue;
                DeckOpsFeature f;
                if (!prof.Features.TryGetValue(tp._sectionName, out f)) continue;
                Vector2 q;
                if (!WorldToView(tp._position, out q)) continue;
                uint col = ((f & DeckOpsFeature.Rearming) != 0) ? 0xFF45C8E8u
                         : ((f & DeckOpsFeature.Fueling) != 0) ? 0xFFFFB347u
                         : 0xFF63B970u;
                if (IsSpotLocked(tp._sectionName)) col = Dimmed(col);     // 锁住 → 朝向线也跟着变淡

                // 存放位朝向：ini 的 Rotation（有推出点的就是机头指向）
                var d = DeckOpsDock.Read(_deck, tp._sectionName);
                if (d.Has || d.HasPushOut) DrawHeading(ctx, q, d.Rotation, 16f, col);
            }
        }

        private static NColor ColorOf(uint argb)
        {
            return NColor.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
        }

        // ------------------------------------------------------------------
        //  近点叠加显示（照抄浏览器编辑器那套）
        // ------------------------------------------------------------------

        /// <summary>每个点位这次的"外扩量"（段名 → 像素；升降机每个存放位另给 `段名#sN`）。</summary>
        private readonly Dictionary<string, float> _stackOff = new Dictionary<string, float>();

        /// <summary>本次渲染已经登记过的标记中心（判"近不近"用）。</summary>
        private readonly List<Vector2> _stackSeen = new List<Vector2>();

        /// <summary>同一堆里两个点算"叠在一起"的屏幕距离阈值（px）、每多一个往外扩多少（px）——与编辑器同值。</summary>
        private const float StackNearPx = 7f;
        private const float StackStepPx = 3.5f;

        /// <summary>
        /// 把"屏幕距离 &lt; 7 px"的点位归成一堆，堆里第 N 个的外扩量 = N × 3.5 px
        /// （用户 2026-10-11："甲板图上对于非常近叠在一起的点位，应该像编辑器里一样能叠加显示"）——
        /// 于是几个点挤在一处时，会一圈圈往外画，"这里有 N 个点"一眼可见。
        ///
        /// ⚠ **同一段名只登记一次**：`DrawSpotPoints` 和 `DrawZoneSpots` 会画同一批存放位，
        /// 各登一次的话每个点都会凭空胖一圈。
        /// </summary>
        private void BuildStackOffsets()
        {
            _stackOff.Clear();
            _stackSeen.Clear();
            try
            {
                if (_deck == null) return;

                if (_deck._elevators != null)
                    foreach (var p in _deck._elevators)
                    {
                        if (p == null) continue;
                        Vector2 q; if (!WorldToView(p._position, out q)) continue;
                        PushStack(q, p._sectionName);
                        var el = p as Elevator;
                        var slots = el != null ? SlotsOf(el) : null;
                        if (slots == null) continue;
                        for (int i = 0; i < slots.Count; i++)
                        {
                            Vector2 q2;
                            if (!WorldToView(DeckOpsLanding.DeckSpotOnDeck(_deck, slots[i]), out q2)) continue;
                            PushStack(q2, p._sectionName + "#s" + i);
                        }
                    }

                PushStackOf(_deck._launchPoints);
                PushStackOf(_deck._recoveryPoints);

                // 分区点（存放/加油/整备 —— 就是甲板图上画圆的那批）
                var prof = DeckOpsRegistry.GetOrCreate(_deck);
                if (prof != null && _deck._taxiPoints != null)
                    foreach (var tp in _deck._taxiPoints)
                    {
                        if (tp == null || string.IsNullOrEmpty(tp._sectionName)) continue;
                        if (prof.FeatureOf(tp._sectionName) == DeckOpsFeature.None) continue;
                        Vector2 q; if (!WorldToView(tp._position, out q)) continue;
                        PushStack(q, tp._sectionName);
                    }
            }
            catch { /* 忽略 */ }
        }

        private void PushStackOf(IEnumerable<FlightDeckPoint> pts)
        {
            if (pts == null) return;
            foreach (var p in pts)
            {
                if (p == null) continue;
                Vector2 q;
                if (!WorldToView(p._position, out q)) continue;
                PushStack(q, p._sectionName);
            }
        }

        private void PushStack(Vector2 q, string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            if (_stackOff.ContainsKey(key)) return;                 // 同一点只登记一次
            int n = 0;
            for (int i = 0; i < _stackSeen.Count; i++)
                if (Math.Abs(_stackSeen[i].x - q.x) < StackNearPx && Math.Abs(_stackSeen[i].y - q.y) < StackNearPx) n++;
            _stackSeen.Add(q);
            _stackOff[key] = n * StackStepPx;
        }

        /// <summary>这个点位这次该往外扩多少像素（没登记 / 不在堆里 = 0）。</summary>
        private float StackD(string key)
        {
            float d;
            return (!string.IsNullOrEmpty(key) && _stackOff.TryGetValue(key, out d)) ? d : 0f;
        }

        /// <summary>画一个点位符号（形状/填充色/描边色与编辑器一致）。</summary>
        /// <summary>`DrawClearZones` 用的复用小表。</summary>
        private readonly List<DeckZone> _clearZones = new List<DeckZone>();
        /// <summary>`DrawClearZones` 用：**正在闪烁告警**的甲板区（复飞/抢不到降落点）。</summary>
        private readonly List<DeckZone> _flashZones = new List<DeckZone>();

        /// <summary>
        /// **正在净空的甲板区：透明红铺一层 + 红描边**（用户 2026-10-11）。
        ///
        /// 数据就是原版的甲板区多边形（`[DeckZoneN]`），哪些区要净空由
        /// <see cref="DeckOpsClearZone.Collect"/> 现算（有飞机正在降落、且它的降落点落在区里）。
        /// 一圈红框就是"现在这块地不能开进去"。
        /// </summary>
        private void DrawClearZones(DrawingContext ctx)
        {
            try
            {
                DeckOpsClearZone.Collect(_deck, _clearZones);
                // ⚠ **不能在这里提前 return**：下面「抢不到降落点」与「复飞红区闪烁」两个提示
                //   即使当前没有正在净空的区也要画（用户 2026-10-17）。
                if (_clearZones.Count > 0)
                {

                // ★ **正常降落的红区：静态标记**（用户 2026-10-17："降落时就正常标记红区（图上，和用于复飞判定）"
                //   —— 之前这里做成 0.5s 闪烁，和"降落点关闭复飞""抢不到降落点"等告警混在一起，分不清什么时候才该闪）。
                //   现在只有下面两种情况会闪：① 降落点已关但仍试图降落 → 复飞（10s 闪烁层）；
                //   ② 返航飞机无可用降落点（`IsNoRecoveryPoint`）。
                var fill = new SolidColorBrush(ColorOf(0x33FF3B30u));
                var pen = new Pen { Brush = new SolidColorBrush(ColorOf(0xCCFF3B30u)), Thickness = 2f };

                for (int z = 0; z < _clearZones.Count; z++)
                {
                    var zone = _clearZones[z];
                    if (zone == null || zone.Points == null || zone.Points.Count < 3) continue;

                    var sg = new StreamGeometry();
                    bool first = true;
                    using (StreamGeometryContext c = sg.Open())
                    {
                        for (int i = 0; i < zone.Points.Count; i++)
                        {
                            Vector2 q;
                            if (!WorldToView(zone.Points[i], out q)) continue;
                            if (first) { c.BeginFigure(new NPoint(q.x, q.y), true, true); first = false; }
                            else c.LineTo(new NPoint(q.x, q.y), false, false);
                        }
                    }
                    if (!first) ctx.DrawGeometry(fill, pen, sg);
                }
                }   // if (_clearZones.Count > 0) —— 没在净空也要画下面的告警闪烁

                // ★ **「返航飞机无可用降落点」→ 降落甲板区闪红**（用户 2026-10-15）：
                //   排队区有飞机、却一个降落点都抢不到时，把**降落点所在的甲板区**用闪着的红圈出来。
                //   **纯提示**：不参与路径阻挡（净空判定在 `DeckOpsClearZone` 里，一行没动）。
                //   闪烁节奏与飞机标记那套一致：0.5 s 切一次（亮红 ⇄ 暗红）。
                if (DeckOpsStatus.IsNoRecoveryPoint(_deck))
                {
                    bool on = (Mathf.FloorToInt(Time.unscaledTime / 0.5f) & 1) == 0;
                    var warnFill = new SolidColorBrush(ColorOf(on ? 0x66FF3B30u : 0x1AFF3B30u));
                    var warnPen = new Pen { Brush = new SolidColorBrush(ColorOf(on ? 0xFFFF3B30u : 0x99FF3B30u)), Thickness = 2.4f };
                    var rps = _deck._recoveryPoints;
                    if (rps != null)
                        for (int i = 0; i < rps.Count; i++)
                        {
                            var rp = rps[i];
                            if (rp == null) continue;
                            var zone = DeckOpsClearZone.ZoneOf(_deck, rp._position);
                            if (zone == null || zone.Points == null || zone.Points.Count < 3) continue;
                            var sg2 = new StreamGeometry();
                            bool first2 = true;
                            using (StreamGeometryContext c = sg2.Open())
                            {
                                for (int k = 0; k < zone.Points.Count; k++)
                                {
                                    Vector2 q;
                                    if (!WorldToView(zone.Points[k], out q)) continue;
                                    if (first2) { c.BeginFigure(new NPoint(q.x, q.y), true, true); first2 = false; }
                                    else c.LineTo(new NPoint(q.x, q.y), false, false);
                                }
                            }
                            if (!first2) ctx.DrawGeometry(warnFill, warnPen, sg2);
                        }
                }

                // ★ **「因为降落区里有飞机而复飞」→ 对应红区闪烁 10 秒**（用户 2026-10-17）：
                //   数据由 `DeckOpsApproach.RunwayBusy` → `DeckOpsStatus.ShowLandingZoneOccupied` 登记；
                //   与上面的"抢不到降落点"提示可以同时出现，节奏更快（0.35 s 切一次）、描边更粗。
                _flashZones.Clear();
                DeckOpsStatus.CollectFlashingZones(_deck, _flashZones);   // 10 秒窗口（降落点已关仍试图降落→复飞）
                DeckOpsStatus.CollectQueueFlashes(_deck, _flashZones);    // 排队区有飞机 + 对应类型降落点全关（持续闪）
                if (_flashZones.Count > 0)
                {
                    bool zon = (Mathf.FloorToInt(Time.unscaledTime / 0.35f) & 1) == 0;
                    var zfill = new SolidColorBrush(ColorOf(zon ? 0x77FF3B30u : 0x22FF3B30u));
                    var zpen = new Pen { Brush = new SolidColorBrush(ColorOf(zon ? 0xFFFF3B30u : 0xAAFF3B30u)), Thickness = 3f };
                    for (int z = 0; z < _flashZones.Count; z++)
                    {
                        var zone = _flashZones[z];
                        if (zone == null || zone.Points == null || zone.Points.Count < 3) continue;
                        var sg3 = new StreamGeometry();
                        bool first3 = true;
                        using (StreamGeometryContext c = sg3.Open())
                        {
                            for (int k = 0; k < zone.Points.Count; k++)
                            {
                                Vector2 q;
                                if (!WorldToView(zone.Points[k], out q)) continue;
                                if (first3) { c.BeginFigure(new NPoint(q.x, q.y), true, true); first3 = false; }
                                else c.LineTo(new NPoint(q.x, q.y), false, false);
                            }
                        }
                        if (!first3) ctx.DrawGeometry(zfill, zpen, sg3);
                    }
                }
            }
            catch { /* 忽略：画不出来不影响操作 */ }
        }

        /// <summary>
        /// **在走路径**（用户 2026-10-12）：
        ///   · 甲板图上只画**选中那架**的路径；甲板进程表（<see cref="ShowAllPaths"/>）画**所有**在走路径；
        ///   · 甲板滑行路径 = `DeckOpsAircraft.Route`（舰体本地折线）；
        ///   · **正在降落**（`Approaching`）的路径画**橙色**，其余画**透明的白线**；
        ///   · 降落路径取飞机自己当前那串航点（原版 `GetWaypoint(i).WaypointPosition`）。
        /// </summary>
        private void DrawPaths(DrawingContext ctx)
        {
            try
            {
                var list = FlightDeckOpsRuntime.Snapshot();
                for (int i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    if (e == null || e.Vehicle == null || !ReferenceEquals(e.Deck, _deck)) continue;
                    // 已经飞走的不要画（`e.Route` 还是甲板上那段旧路线，起点却在几百米外的空中 ⇒
                    // 甲板图上会拉出一条莫名其妙的斜线/扇形）。Approaching 的进场航线照画。
                    if (e.Phase == DeckOpsPhase.Airborne) continue;
                    bool sel = ReferenceEquals(e.Vehicle, _selected);
                    if (!ShowAllPaths && !sel) continue;
                    bool landing = e.Phase == DeckOpsPhase.Approaching;

                    Vector3 local; float hdg;
                    if (!LocalOf(e.Vehicle, out local, out hdg)) continue;

                    var pts = new List<Vector3>();
                    pts.Add(local);                                    // 起点＝飞机当前位置
                    if (landing) CollectLandingWaypoints(e.Vehicle, pts);
                    else if (e.Route != null) pts.AddRange(e.Route);
                    if (pts.Count < 2) continue;

                    // 降落=橙 / **选中的那架=不透明的白**（用户 2026-10-12）/ 其余=半透明白
                    uint col = landing ? 0xB0FF8C1Au : (sel ? 0xFFFFFFFFu : 0x88FFFFFFu);
                    var pen = new Pen { Brush = new SolidColorBrush(ColorOf(col)), Thickness = landing ? 2f : 1.6f };
                    var sg = new StreamGeometry();
                    bool first = true;
                    using (StreamGeometryContext c = sg.Open())
                    {
                        for (int k = 0; k < pts.Count; k++)
                        {
                            Vector2 q;
                            if (!WorldToView(pts[k], out q)) continue;
                            if (first) { c.BeginFigure(new NPoint(q.x, q.y), false, false); first = false; }
                            else c.LineTo(new NPoint(q.x, q.y), false, false);
                        }
                    }
                    if (!first) ctx.DrawGeometry(null, pen, sg);
                }
            }
            catch { /* 忽略：画不出来不影响操作 */ }
        }

        /// <summary>降落中的飞机：把当前那串航点（转成舰体本地）追加进 pts（读不到就什么都不加）。</summary>
        private void CollectLandingWaypoints(ObjectBase obj, List<Vector3> pts)
        {
            try
            {
                var shipT = (_deck != null && _deck._baseObject != null) ? _deck._baseObject.transform : null;
                if (shipT == null) return;
                int n = obj.GetNumberOfWaypoints();
                for (int w = 1; w <= n; w++)
                {
                    var wp = obj.GetWaypoint(w);
                    if (wp == null) continue;
                    Vector3 world = wp.WaypointPosition.ToUnity();
                    pts.Add(shipT.InverseTransformPoint(world));
                }
            }
            catch { /* 忽略 */ }
        }

        private static void DrawShape(DrawingContext ctx, Shape shape, Vector2 q, float r, uint fill, uint stroke)
        {
            Noesis.Geometry g;
            switch (shape)
            {
                case Shape.Square:
                    g = new RectangleGeometry { Rect = new NRect(q.x - r, q.y - r, r * 2f, r * 2f) };
                    break;
                case Shape.Diamond:
                    var sg = new StreamGeometry();
                    using (StreamGeometryContext c = sg.Open())
                    {
                        c.BeginFigure(new NPoint(q.x, q.y - r), true, true);
                        c.LineTo(new NPoint(q.x + r, q.y), false, false);
                        c.LineTo(new NPoint(q.x, q.y + r), false, false);
                        c.LineTo(new NPoint(q.x - r, q.y), false, false);
                    }
                    g = sg;
                    break;
                default:
                    g = new EllipseGeometry { Center = new NPoint(q.x, q.y), RadiusX = r, RadiusY = r };
                    break;
            }
            // **不可用的点位画成"空心、只剩描边"**（用户 2026-10-11："无法用的直接改成空心的只剩描边，
            //   如果恢复为能用的，图标也要恢复"）—— 约定：调用方传进来的 fill 若是 **`Dimmed()` 那种淡色
            //   （alpha < 0x80）**，就表示"这个点位现在用不了"：**不填充**，只拿它的**原色**描一圈；
            //   恢复正常色（alpha 0xFF）时又变回实心 + 半透明填充。
            //   （以前这里把 alpha 硬写成 0x40/0xB0/0xFF，`Dimmed()` 根本传不进来，"透明"当然没效果。）
            uint a = fill >> 24;
            bool unusable = a < 0x80;
            if (unusable)
            {
                ctx.DrawGeometry(null,
                                 new Pen { Brush = new SolidColorBrush(ColorOf((stroke & 0x00FFFFFFu) | 0xFF000000u)),
                                           Thickness = 1.6f }, g);
                return;
            }
            // 填充半透明（编辑器那套 "#40RRGGBB" 的味道），描边用实色
            uint fillA = (fill & 0x00FFFFFFu) | (shape == Shape.FilledCircle ? 0xB0000000u : 0x40000000u);
            ctx.DrawGeometry(new SolidColorBrush(ColorOf(fillA)),
                             new Pen { Brush = new SolidColorBrush(ColorOf((stroke & 0x00FFFFFFu) | 0xFF000000u)), Thickness = 1.6f }, g);
        }

        /// <summary>16px 朝向线：0° ＝ +Z（屏幕横轴是舰体 z、纵轴是舰体 x）。</summary>
        private void DrawHeading(DrawingContext ctx, Vector2 q, float rotDeg, float len, uint argb)
        {
            if (float.IsNaN(rotDeg)) return;
            float rad = rotDeg * Mathf.Deg2Rad;
            var p2 = new NPoint(q.x + Mathf.Cos(rad) * len, q.y + Mathf.Sin(rad) * len);
            // ⚠ 别把 alpha 硬写成 0xC0：传进来的是"淡色"（被互斥 / 关掉的点位）就原样用 ——
            //   否则朝向线还是很抢眼，"非常透明"照样看不出来。
            uint a = argb >> 24;
            uint lineA = a < 0x80 ? argb : ((argb & 0x00FFFFFFu) | 0xC0000000u);
            ctx.DrawLine(new Pen { Brush = new SolidColorBrush(ColorOf(lineA)), Thickness = 1.6f },
                         new NPoint(q.x, q.y), p2);
        }

        /* ── 鼠标 ── */
        private bool _dragging, _moved;
        private Point _dragStart;
        private float _panStartX, _panStartY;

        private void OnDown(object sender, MouseButtonEventArgs e)
        {
            _dragging = true; _moved = false;
            _dragStart = e.GetPosition(this);
            _panStartX = _panX; _panStartY = _panY;
            try { CaptureMouse(); } catch { }
        }

        private void OnMove(object sender, MouseEventArgs e)
        {
            if (!_dragging) return;
            try
            {
                var p = e.GetPosition(this);
                float dx = (float)(p.X - _dragStart.X), dy = (float)(p.Y - _dragStart.Y);
                if (Mathf.Abs(dx) + Mathf.Abs(dy) > 4f) _moved = true;
                if (_moved)
                {
                    _panX = _panStartX + dx; _panY = _panStartY + dy;
                    InvalidateVisual();
                }
            }
            catch { }
        }

        private void OnUp(object sender, MouseButtonEventArgs e)
        {
            bool wasDrag = _moved;
            _dragging = false;
            try { ReleaseMouseCapture(); } catch { }
            if (wasDrag) return;                       // 拖动＝平移，不当点击
            try
            {
                var pos = e.GetPosition(this);
                if (PickMode)
                {
                    // **重叠点位**（用户 2026-10-11："起飞位和降落位叠加的情况下，我希望转移到路点能到起飞位"）：
                    // 把阈值内**所有**点位按"距离 → 起飞位优先"排好，取当前循环位；
                    // 在同一点再点一次就**切换到下一个**（照浏览器编辑器那套"再点一次可循环切换"）。
                    var names = new List<string>();
                    var hits = CollectSpots(pos, names);
                    if (hits.Count == 0) { Notify(DeckOpsUiText.T("HintNoPoint", "此处附近无已标注位置，请再次点击", "No labelled point near here — click again")); return; }

                    bool samePlace = _cycleHits != null && _cycleHits.Count == hits.Count
                                     && Math.Abs(pos.X - _cycleAt.X) < 8 && Math.Abs(pos.Y - _cycleAt.Y) < 8;
                    if (samePlace) _cycleIdx = (_cycleIdx + 1) % hits.Count;
                    else { _cycleHits = hits; _cycleIdx = 0; }
                    _cycleAt = pos;

                    KeepPickMode = hits.Count > 1;                 // 还叠着别的 → 别关拾取模式，好再点一次
                    PickHint = hits.Count > 1
                        ? DeckOpsUiText.Fill("HintOverlap", "此处有 ${N} 个位置重叠：${Names}，再次点击可切换到下一个",
                                             "${N} points overlap here (${Names}) — click again to cycle",
                                             "N", hits.Count.ToString(),
                                             "Names", string.Join(DeckOpsUiText.T("ListSep", "、", ", "), names))
                        : null;

                    var cb = OnSpotPicked;
                    if (cb != null) cb(_cycleHits[_cycleIdx].Key, _cycleHits[_cycleIdx].Value);
                    return;
                }
                var hit = NearestAircraft(pos);
                if (hit != null)
                {
                    var cb = OnAircraftPicked;
                    if (cb != null) cb(hit);
                }
            }
            catch (Exception ex) { FlightDeckOpsDebug.Warn("FlightDeckOps: 地图点击异常: " + ex.Message); }
        }

        /// <summary>
        /// 右键：① 命中飞机 → 选中 + 原版形式的右键菜单；② 没命中飞机但命中**起飞位/降落位** →
        /// 弹「开关起降位」（用户 2026-10-12）。
        /// </summary>
        private void OnRightDown(object sender, MouseButtonEventArgs e)
        {
            try
            {
                var pos = e.GetPosition(this);
                var hit = NearestAircraft(pos);
                if (hit != null)
                {
                    var pick = OnAircraftPicked;
                    if (pick != null) pick(hit);          // 选中（复用左键那套）
                    var rmb = OnAircraftRightClick;
                    if (rmb != null) rmb(hit);            // 再由面板弹原版右键菜单
                    return;
                }
                // 没点到飞机 → 看是不是点在起飞位/降落位上（重叠时收集全部）
                var pts = CollectNearbyPoints(pos);
                if (pts.Count > 0)
                {
                    var prc = OnPointsRightClick;
                    if (prc != null) prc(pts);
                }
            }
            catch { }
        }

        /// <summary>
        /// 点附近（18 px 内）**所有**起飞位/降落位（kind, section），按距离由近到远。
        /// 点位重叠时不再只取最近一个 —— 每个都要能在右键菜单里单独开关。
        /// </summary>
        private List<KeyValuePair<string, string>> CollectNearbyPoints(Point pos)
        {
            var hits = new List<KeyValuePair<float, KeyValuePair<string, string>>>();
            float maxD = 18f * 18f;
            try
            {
                Action<string, FlightDeckPoint> tryHit = (k, p) =>
                {
                    if (p == null || string.IsNullOrEmpty(p._sectionName)) return;
                    Vector2 q;
                    if (!WorldToView(p._position, out q)) return;
                    float dx = q.x - (float)pos.X, dy = q.y - (float)pos.Y;
                    float d = dx * dx + dy * dy;
                    if (d <= maxD)
                        hits.Add(new KeyValuePair<float, KeyValuePair<string, string>>(
                            d, new KeyValuePair<string, string>(k, p._sectionName)));
                };
                foreach (var p in _deck._launchPoints) tryHit("Launch", p);
                foreach (var p in _deck._recoveryPoints) tryHit("Recovery", p);
                // 升降机也加开关（用户 2026-10-19："为升降机也加上和起降位等相同的开关"）
                if (_deck._elevators != null)
                    foreach (var p in _deck._elevators) tryHit("Elevator", p);
            }
            catch { /* 忽略 */ }
            hits.Sort((a, b) => a.Key.CompareTo(b.Key));
            var result = new List<KeyValuePair<string, string>>();
            var seen = new HashSet<string>();
            foreach (var h in hits)
            {
                // 同名段（不太可能）只列一次
                if (!seen.Add(h.Value.Key + "|" + h.Value.Value)) continue;
                result.Add(h.Value);
            }
            return result;
        }

        private ObjectBase NearestAircraft(Point pos)
        {
            var list = FlightDeckOpsRuntime.Snapshot();
            ObjectBase best = null; float bestD = 16f * 16f;
            for (int i = 0; i < list.Count; i++)
            {
                var e = list[i];
                if (e == null || e.Vehicle == null || e.Deck != _deck) continue;
                Vector3 local;
                try { local = _deck._baseObject.transform.InverseTransformPoint(e.Vehicle.transform.position); }
                catch { continue; }
                Vector2 q;
                if (!WorldToView(local, out q)) continue;
                float d = (q.x - (float)pos.X) * (q.x - (float)pos.X) + (q.y - (float)pos.Y) * (q.y - (float)pos.Y);
                if (d < bestD) { bestD = d; best = e.Vehicle; }
            }
            return best;
        }

        /// <summary>升降机停机位（按梯缓存 —— `Read` 会解析 ini，绝不能每帧每点调一次）。</summary>
        private readonly Dictionary<Elevator, List<Vector3>> _slotCache = new Dictionary<Elevator, List<Vector3>>();

        private List<Vector3> SlotsOf(Elevator el)
        {
            if (el == null) return null;
            List<Vector3> l;
            if (_slotCache.TryGetValue(el, out l)) return l;
            try { l = DeckOpsElevatorSlots.Read(_deck, el); } catch { l = null; }
            _slotCache[el] = l;
            return l;
        }

        /// <summary>`Elevator2#2` → `Elevator2 第 2 位`（只给界面显示用）。</summary>
        private static string Pretty(string section)
        {
            if (string.IsNullOrEmpty(section)) return "";
            int h = section.IndexOf('#');
            return h > 0 ? section.Substring(0, h) + " "
                + DeckOpsUiText.Fill("SlotN", "第 ${N} 位", "slot ${N}", "N", section.Substring(h + 1)) : section;
        }

        /// <summary>
        /// 点一下命中的**全部**点位（阈值 18 px 内），按 **距离 → 起飞位优先** 排好 ——
        /// 用户 2026-10-11："起飞位和降落位叠加的情况下，我希望我转移到路点能到起飞位"。
        /// 距离几乎一样（&lt;3 px）时**起飞位排在降落点/升降机/存放位前面**，于是叠在一起时先派到起飞位；
        /// 想改成别的，在同一点再点一次就切换到下一个。
        /// </summary>
        private List<KeyValuePair<string, string>> CollectSpots(Point pos, List<string> names)
        {
            var list = new List<KeyValuePair<string, float>>();      // (kind + '\u0001' + section, d²)
            names.Clear();
            Action<string, FlightDeckPoint, string> tryHit = (k, p, label) =>
            {
                if (p == null) return;
                Vector2 q;
                if (!WorldToView(p._position, out q)) return;
                float dx = q.x - (float)pos.X, dy = q.y - (float)pos.Y;
                float d = dx * dx + dy * dy;
                if (d > 18f * 18f) return;
                list.Add(new KeyValuePair<string, float>(k + "\u0001" + p._sectionName, d));
                names.Add(label + " " + p._sectionName);
            };
            try
            {
                // 升降机：多点梯**每一位各是一个可点目标**（段名写成 `Elevator2#2`，位号 1 起）——
                // 用户在"转移至…"模式下点第 2 个方块，就把飞机派到第 2 位（用户 2026-10-11）
                foreach (var p in _deck._elevators)
                {
                    // **主点**（`RidePosition`）本身也是目标：白名单外的飞机被派过去就停这儿（单点）
                    tryHit("Elevator", p, DeckOpsUiText.T("LgElevator", "升降机", "Elevator"));
                    var slots = SlotsOf(p as Elevator);
                    if (slots == null || slots.Count <= 1) continue;
                    for (int i = 0; i < slots.Count; i++)
                    {
                        Vector2 q2;
                        if (!WorldToView(DeckOpsLanding.DeckSpotOnDeck(_deck, slots[i]), out q2)) continue;
                        float dx = q2.x - (float)pos.X, dy = q2.y - (float)pos.Y;
                        float d2 = dx * dx + dy * dy;
                        if (d2 > 18f * 18f) continue;
                        list.Add(new KeyValuePair<string, float>("Elevator\u0001" + p._sectionName + "#" + (i + 1), d2));
                        names.Add(DeckOpsUiText.Fill("ElevatorSlotName", "升降机 ${Sec} 第 ${N} 位", "elevator ${Sec} slot ${N}",
                                                     "Sec", p._sectionName ?? "", "N", (i + 1).ToString()));
                    }
                }
                foreach (var p in _deck._launchPoints) tryHit("Launch", p, DeckOpsUiText.T("LgLaunch", "起飞位", "Launch pt"));
                foreach (var p in _deck._recoveryPoints) tryHit("Recovery", p, DeckOpsUiText.T("LgRecovery", "降落点", "Recovery"));
                var prof = DeckOpsRegistry.GetOrCreate(_deck);
                if (prof != null && _deck._taxiPoints != null)
                    foreach (var tp in _deck._taxiPoints)
                        if (prof.Features.ContainsKey(tp._sectionName)) tryHit("Spot", tp, DeckOpsUiText.T("LgParking", "存放位", "Parking"));
            }
            catch { /* 忽略 */ }

            // 排序：差得远（>3 px）按距离；几乎一样近 → **起飞位优先**（再是降落点、升降机、存放位）
            list.Sort((a, b) =>
            {
                if (Math.Abs(a.Value - b.Value) > 9f) return a.Value.CompareTo(b.Value);
                return KindRank(a.Key).CompareTo(KindRank(b.Key));
            });
            // 名字跟着重排：按 key 找回去（重名不会出现，段名唯一）
            var ordered = new List<KeyValuePair<string, string>>();
            for (int i = 0; i < list.Count; i++)
            {
                string k = list[i].Key;
                int bar = k.IndexOf('\u0001');
                string kind = k.Substring(0, bar), sec = k.Substring(bar + 1);
                ordered.Add(new KeyValuePair<string, string>(kind, sec));
            }
            return ordered;
        }

        /// <summary>重叠时谁先来（数字小＝优先）：起飞位 → 降落点 → 升降机 → 存放位。</summary>
        private static int KindRank(string kindPlusSection)
        {
            if (kindPlusSection.StartsWith("Launch")) return 0;
            if (kindPlusSection.StartsWith("Recovery")) return 1;
            if (kindPlusSection.StartsWith("Elevator")) return 2;
            return 3;
        }


        private void Notify(string s) { var cb = OnStatus; if (cb != null) cb(s); }
    }
}
