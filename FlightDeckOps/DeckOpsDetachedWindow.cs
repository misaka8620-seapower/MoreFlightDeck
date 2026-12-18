using System;
using System.Collections.Generic;
using Noesis;
using SeaPower;
using SeapowerUI;
using SeapowerUI.ViewModels;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// **「单独窗口」：把甲板作业面板从原版"单位状态"窗口里摘出来单开一个浮窗**（用户 2026-10-16 需求）。
    ///
    /// 需求原文：
    ///   · 默认状态和现在一模一样（面板还是装在原版窗口里）；
    ///   · 右下角**甲板图左边**加「单独窗口」按钮；按下后**自动关掉原版单位状态窗口**，
    ///     并按原版的窗口 UI 新建一个窗，**内容与现在的 mod 面板完全一致**；
    ///   · 要有**最小化**（缩成只有舰名 + 放大 + 关闭的小条）和**关闭**；
    ///   · **能同时开多个**（单局可能不止一条航母）。
    ///
    /// 做法（两条路都验证过，选了"直接 new 原版 Window"这条 —— 见探查结论）：
    ///   · `Window` 是 `SeapowerUI.Window : HeaderedContentControl`，**代码里 new 出来即可**，
    ///     外观走应用级隐式 Style/ControlTemplate（游戏自己在战役里也这么用），
    ///     于是白拿原版的标题栏、拖动、缩放、关闭按钮；
    ///   · 内容＝**新建的第二块 `DeckOpsPanelRoot(deck, detached: true)`** —— 一个 Noesis 元素只能有一个父，
    ///     不可能把原版窗口里那块同时挂过来；第二块有自己的甲板图/贴图/定时器（都是实例级，安全）。
    ///   · **不进** `DeckOpsVanillaPanel.Panels`（那是"一舰一份 + 每帧刷新"的登记表，塞第二块会把原版那块
    ///     顶掉、从此不刷新）；改由本类自己每帧 `Tick()`。
    ///   · 原版单位状态窗口：`CloseWindowCommand.Execute(UnitStatus, MainGameView.Instance)` + 同步
    ///     `UnitStatusVisible=false`（只关窗不改勾选状态的话，底栏那个勾还亮着）。
    ///   · **最小化**：原版 `Window` 没有最小化（只有最大化），所以自绘 —— 把 `Content` 换成一条小横条
    ///     （舰名 + ▣ 放大 + ✕ 关闭）并把 `Height` 压到 26；恢复时把面板挂回去、Height 还原。
    /// </summary>
    internal static class DeckOpsDetachedWindows
    {
        private sealed class Entry
        {
            public FlightDeck Deck;
            public Window Win;
            public DeckOpsPanelRoot Panel;        // 完整内容（最小化时先摘下来存这儿）
            public bool Minimized;
            public float RestoreHeight = 640f;    // 恢复时的窗口高度
            public float RestoreWidth = 1200f;    // 恢复时的窗口宽度（最小化会把宽度一起压掉）
            public bool TitleBarDone;             // 标题栏按钮注入过没有（`Loaded` 会多次触发）
            public float LastLogW = -999f, LastLogH = -999f;   // 尺寸诊断：上次打日志时的窗口尺寸
            public FrameworkElement Host;            // 装面板的容器（尺寸手动跟着窗口走）
            public ScrollViewer Scroller;           // 模板里的可视区（拿它精确算容器尺寸）
            public int SyncFrames;                  // 还要额外同步几帧（尺寸变化后布局要过一帧才算准）
            public Button TitleToggle;            // 标题栏那颗切换键（最小化 ⇄ 还原），要跟着状态改字
        }

        /// <summary>一舰一个独立窗口（用户："单局航母可能不止一条" ⇒ 必须能同时开多个）。</summary>

        private static readonly Dictionary<FlightDeck, Entry> Open = new Dictionary<FlightDeck, Entry>();

        public static bool IsOpen(FlightDeck deck)
        {
            return deck != null && Open.ContainsKey(deck);
        }

        /// <summary>面板上那颗「单独窗口」按钮的入口：开着就关、关着就开。</summary>
        public static void Toggle(FlightDeck deck)
        {
            try
            {
                if (deck == null) return;
                if (Open.ContainsKey(deck)) { Close(deck); return; }
                OpenFor(deck);
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: 单独窗口开关异常: " + e);
            }
        }

        /// <summary>每帧由 `FlightDeckOpsDriver` 调用：**自己刷**独立窗口里那块面板（它不在 `Panels` 里）。</summary>
        public static void Tick()
        {
            if (Open.Count == 0) return;
            List<FlightDeck> dead = null;
            foreach (var kv in Open)
            {
                var en = kv.Value;
                try
                {
                    // ⚠ **不能用 `Win.Parent` 判存活**：窗口是塞进原版 `WindowHost.Windows` 让 ItemsControl
                    //   渲染的，可视父节点未必是它 ⇒ `Parent == null` 会把**开着的**窗口误判成死掉，
                    //   于是那块面板从此**一帧都不刷新**（用户 2026-10-16 报的"单独窗口图不重新渲染"
                    //   就是这个）。改成只信 `OnClosed`（原版那颗 ✕ 走的就是它）＋ 构造失败时缺席。
                    if (en == null || en.Win == null)
                    {
                        (dead ?? (dead = new List<FlightDeck>())).Add(kv.Key);
                        continue;
                    }
                    if (!en.Minimized && en.Panel != null) en.Panel.Tick();
                    // 尺寸变化后（最小化还原、刚开窗）**连续几帧**再同步容器尺寸：布局要过一帧才算准
                    if (en.SyncFrames > 0) { en.SyncFrames--; SyncContentSize(en); }
                    // 尺寸诊断：窗口尺寸**变了 ≥8 px** 才打一行（拖一次大约几十行，够看是谁被压成 0）
                    try
                    {
                        float w = en.Win.ActualWidth, h = en.Win.ActualHeight;
                        if (System.Math.Abs(w - en.LastLogW) >= 8f || System.Math.Abs(h - en.LastLogH) >= 8f)
                        {
                            en.LastLogW = w; en.LastLogH = h;
                            FlightDeckOpsDebug.Diag("FlightDeckOps: [单独窗口尺寸] 窗口 " + (int)w + "×" + (int)h
                                + " / " + (en.Panel != null ? en.Panel.DebugSizes() : "(无面板)")
                                + " / 最小 " + (int)en.Win.MinWidth + "×" + (int)en.Win.MinHeight);
                        }
                    }
                    catch { /* 忽略 */ }
                }
                catch (Exception e)
                {
                    FlightDeckOpsDebug.Diag("FlightDeckOps: 单独窗口 Tick 异常: " + e.Message);
                }
            }
            if (dead != null) for (int i = 0; i < dead.Count; i++) Forget(dead[i]);
        }

        // ------------------------------------------------------------------
        //  开 / 关
        // ------------------------------------------------------------------

        private static void OpenFor(FlightDeck deck)
        {
            // ① **关掉原版单位状态窗口**（我们就从它里面的按钮点过来的）
            CloseVanillaUnitStatus();

            // ② 第二块面板（必须新建实例）+ 自建窗口
            // ── 内容：**新建的第二块面板**（一个 Noesis 元素只能有一个父，原版窗里那块搬不过来）──
            var panel = new DeckOpsPanelRoot(deck, detached: true);
            var win = new Window();

            // ── 窗口参数**照原版飞行甲板窗口，一行不差** —— 见 `_refs/sp_xaml/FlightDeckView.xaml` 里
            //    `DataTemplate DataType=FlightDeckViewModel` 那个 `PopupFlightDeckWindow`：
            //      <local:Window Template="{StaticResource WindowLayoutNoScroll}"
            //                    MinWidth="600" MinHeight="300" x:Name="PopupFlightDeckWindow">
            //        <local:FlightDeckContentView />
            //      </local:Window>
            //    mod 面板一直就住在这个窗的内容里，所以它才是「之前那个窗口」。
            //    原版**有**的：Template=WindowLayoutNoScroll / MinWidth=600 / MinHeight=300 / CanResize=true。
            //    原版**没有**、所以这里也不加的：Width/Height、MaxWidth/MaxHeight、AnchorRight/AnchorBottom。
            //      ⚠ 前几版我自作主张加过 MaxWidth/MaxHeight、加过单位状态窗口那对 540×340、还加过
            //        AnchorRight/AnchorBottom —— 锚点会把 `X` 的语义改成"离右边的间距"，与
            //        `ResizeCommand.ComputeSize` 的下限钳制（拿 X/ActualWidth/MinWidth 算）打架 ⇒
            //        **MinWidth 事实上卡不住**，窗口能被拖得比 600 还小、面板这才被挤（边栏折叠）。
            //        现在**只留原版有的那几条**，其余一律不加。
            try { win.MinWidth = 600f; win.MinHeight = 300f; } catch { /* 忽略 */ }
            try { win.CanResize = true; } catch { /* 忽略 */ }
            try
            {
                var tplNoScroll = win.FindResource("WindowLayoutNoScroll") as ControlTemplate;
                if (tplNoScroll != null) win.Template = tplNoScroll;
                else FlightDeckOpsDebug.Diag("FlightDeckOps: 没找到 WindowLayoutNoScroll（内容不会随窗口缩放）");
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 套窗口模板失败: " + e.Message); }

            // ── 只有两处是按我们自己的需要来的（都不算"窗口参数"）──
            // ① 标题栏文案：甲板调度 · 舰名（用户 2026-10-16 明确要求；多开时好分辨）
            string shipName = null;
            try { shipName = deck._baseObject != null ? deck._baseObject.getUIDAndName() : null; } catch { /* 忽略 */ }
            win.Header = DeckOpsUiText.T("DetachTopic", "甲板调度", "Deck ops")
                       + (string.IsNullOrEmpty(shipName) ? "" : " · " + shipName);
            // ② 初始位置：原版那个窗由宿主摆位；我们同屏可能开好几个，给个递增偏移，别叠在一起
            int n = Open.Count;
            try { win.X = 8f + n * 34f; win.Y = 4f + n * 30f; } catch { /* 忽略 */ }

            // ── 内容与关闭 ──
            var contentHost = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
            contentHost.Children.Add(panel);
            win.Content = contentHost;
            // ⚠ **必须给窗口设 `DataContext`**（用户 2026-10-16："我按那个 X 没有反应"）：
            //   原版关闭走 `Window.CloseWindowNow()` → `CloseWindowCommand.Execute(DataContext, this)`
            //   → 宿主 `Windows.Remove(param)`；而 `OpenWindowCommand` 塞进列表的就是**这个 Window 本身**
            //   ⇒ `DataContext` 必须是它自己才对得上（null 时移除失败 ⇒ 点 ✕ 没反应）。
            try { win.DataContext = win; } catch { /* 忽略 */ }

            var en = new Entry { Deck = deck, Win = win, Panel = panel, Host = contentHost };
            panel.MinimizeRequest = () => Minimize(en, true);
            panel.CloseRequest = () => Close(deck);
            panel.ForceMapReRender();                       // 独立窗口自己重渲一张底图，别复用原版那块缓存的那张
            win.OnClosed += (s, e) => Forget(deck);          // 用户按原版那颗 ✕ 也要收尾
            // 模板套上之后（Loaded）把「— / ▣」塞进**原版标题栏**（失败就退回面板内容区那两颗）
            win.Loaded += (s, e) => { InjectTitleBarButtons(win, en); SyncContentSize(en); };
            // 尺寸一变就连续几帧同步（`ActualWidth` 在事件里未必已经更新到新尺寸）
            win.SizeChanged += (s, e) => { SyncContentSize(en); en.SyncFrames = 3; };
            Open[deck] = en;

            // ③ 挂进原版窗口系统（拿不到 host 就退回 overlay 画布，至少能显示）
            bool placed = false;
            try
            {
                var mgv = MainGameView.Instance;
                if (mgv != null)
                {
                    WindowHostCommands.OpenWindowCommand.Execute(win, mgv);
                    placed = true;
                }
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: OpenWindowCommand 异常: " + e.Message); }
            if (!placed)
            {
                try
                {
                    var mgv = MainGameView.Instance;
                    var host = WindowHostManager.Instance != null ? WindowHostManager.Instance.CurrentHost : null;
                    if (host != null) { host.Windows.Add(win); placed = true; }
                    else if (mgv != null && mgv.OverlayCanvasNew != null) { mgv.OverlayCanvasNew.Children.Add(win); placed = true; }
                }
                catch (Exception e) { FlightDeckOpsDebug.Warn("FlightDeckOps: 单独窗口挂载失败: " + e.Message); }
            }

            FlightDeckOpsDebug.Info("FlightDeckOps: " + (win.Header != null ? win.Header.ToString() : "?")
                + " 单独窗口已打开" + (placed ? "" : "（⚠ 没挂进原版窗口层，可能不显示）"));
        }

        private static void Close(FlightDeck deck)
        {
            Entry en;
            if (deck == null || !Open.TryGetValue(deck, out en)) return;
            try
            {
                if (en.Win != null)
                {
                    try { en.Win.CloseWindowNow(); } catch { /* 忽略 */ }
                    try { WindowHostCommands.CloseWindowCommand.Execute(en.Win, MainGameView.Instance); } catch { /* 忽略 */ }
                    try { if (en.Win.Parent != null && en.Win.Parent is Panel) ((Panel)en.Win.Parent).Children.Remove(en.Win); } catch { /* 忽略 */ }
                }
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 单独窗口关闭异常: " + e.Message); }
            Forget(deck);
        }

        /// <summary>收尾：清注册表 + 把「视线跟随」还给原版宿主那块面板。</summary>
        private static void Forget(FlightDeck deck)
        {
            try
            {
                if (deck == null || !Open.ContainsKey(deck)) return;
                Open.Remove(deck);
                var back = DeckOpsVanillaPanel.GetPanel(deck);
                if (back != null) back.ClaimSelectionProvider();
                FlightDeckOpsDebug.Info("FlightDeckOps: 单独窗口已关闭");
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 单独窗口收尾异常: " + e.Message); }
        }

        // ------------------------------------------------------------------
        //  最小化 / 恢复
        // ------------------------------------------------------------------

        private static void Minimize(Entry en, bool on)
        {
            try
            {
                if (en == null || en.Win == null) return;
                if (on && !en.Minimized)
                {
                    float h = en.Win.ActualHeight > 0f ? en.Win.ActualHeight : en.Win.Height;
                    if (h > 60f) en.RestoreHeight = h;                 // 记下恢复时的高度
                    float w0 = en.Win.ActualWidth > 0f ? en.Win.ActualWidth : en.Win.Width;
                    if (w0 > 300f) en.RestoreWidth = w0;               // 记下恢复时的宽度（最小化会把宽度也压掉）
                    // ★ **最小化＝只留标题栏**（用户 2026-10-16："最小化之后也没有只剩标题栏，莫名其妙多出两个按钮"）——
                    //   之前拿一条"舰名 + ▣ + ✕"的小条当内容，它贴在标题栏下面就成了"多出来的两个按钮"。
                    //   现在**把内容摘掉**（`Content = null`），窗口自己就只剩标题栏了；名字靠标题栏那句
                    //   「甲板调度 · 舰名」，最小化/关闭靠标题栏那两颗键。
                    en.Win.Content = null;
                    // ⚠ **先把宽高下限放开**（用户 2026-10-16："注意：宽度也要压"）：
                    //   之前设了 `MinWidth=760 / MinHeight=400`，只把 `Height` 设成 26 会被**下限顶住** ⇒
                    //   窗口还是 400 高、1200 宽的一块空壳（"没有只剩标题栏"的另一半原因）。
                    //   `Width = NaN` ＝自动宽度 ⇒ 正好缩到"标题文字 + 两颗按钮"那么宽。
                    try { en.Win.MinWidth = 0f; en.Win.MinHeight = 0f; } catch { /* 忽略 */ }
                    try { en.Win.Width = float.NaN; en.Win.Height = 26f; } catch { /* 忽略 */ }
                    try { en.Win.CanResize = false; } catch { /* 忽略 */ }   // 只留标题栏时不该还能拉（会露出空区）
                    SetToggleGlyph(en, "□");
                    en.Minimized = true;
                    FlightDeckOpsDebug.Info("FlightDeckOps: 单独窗口已最小化（只留标题栏）");
                }
                else if (!on && en.Minimized)
                {
                    // ⚠ 还原时要设回**容器**（`Host`），不是面板本身（用户 2026-10-16："最小化后再点一次，
                    //   窗口不显示面板了"）：面板还挂在容器里、一个元素只能有一个父 ⇒ 直接设 `Content = 面板`
                    //   会失败，窗口就空着。设回容器后顺手把容器尺寸重新同步一次。
                    en.Win.Content = en.Host != null ? en.Host : (FrameworkElement)en.Panel;
                    // 还原尺寸**和下限**（最小化时把 MinWidth/MinHeight 放开过）
                    try { en.Win.MinWidth = 540f; en.Win.MinHeight = 340f; } catch { /* 忽略 */ }
                    try
                    {
                        if (en.RestoreWidth > 300f) en.Win.Width = en.RestoreWidth;
                        if (en.RestoreHeight > 60f) en.Win.Height = en.RestoreHeight;
                        // ⚠⚠ 同步**必须放这儿（设完宽高之后）**，而且不能只做一次
                        //   （用户 2026-10-16："最小化还原后，面板的宽度还是最小化的宽度"）：
                        //   宽高刚设完那一刻布局还没跑、`ActualWidth` 仍是"最小化后"那个窄尺寸 ⇒
                        //   只同步一次就把**窄尺寸**写进容器，后面再没人改它。置 `SyncFrames` 交给 `Tick`
                        //   连续几帧同步（那时布局已按新宽高算完）。
                        en.SyncFrames = 4;
                    }
                    catch { /* 忽略 */ }
                    try { en.Win.CanResize = true; } catch { /* 忽略 */ }
                    SetToggleGlyph(en, "–");
                    en.Minimized = false;
                    FlightDeckOpsDebug.Info("FlightDeckOps: 单独窗口已还原");
                }
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 单独窗口最小化异常: " + e.Message); }
        }

        /// <summary>
        /// **把「— 最小化 / ▣ 放大」塞进原版窗口标题栏**（用户 2026-10-16 第 4 条："原版的地图窗口最上沿有
        /// 全屏小窗等，给最小化功能塞那里"）。
        ///
        /// 做法：窗口模板里有**具名部件 `HeaderThumb`**（标题栏拖动用的 Thumb，见原版 `Window.OnInitialized`
        /// 的 `GetTemplateChild("HeaderThumb")`），它与"标题栏按钮区"是**同一个 Grid 的两个格子**
        /// （模板里：`Grid.Column=0` 放标题、`Grid.Column=1` 放按钮）。所以找到 `HeaderThumb` 所在的那一行，
        /// 往按钮那一格加一条**左对齐**的小按钮条 —— 原版自己的关闭/最大化仍在右侧，互不遮挡。
        ///
        /// 失败（模板里没有这个部件、或行列结构变了）就**静默放弃**：面板内容区右上角那两颗 `—`/`✕`
        /// 仍然在，功能不受影响。
        /// </summary>
        private static void InjectTitleBarButtons(Window win, Entry en)
        {
            try
            {
                if (en == null || en.TitleBarDone || win == null) return;
                var tpl = win.Template;
                var thumb = tpl != null ? tpl.FindName("HeaderThumb", win) as FrameworkElement : null;
                var row = thumb != null ? thumb.Parent as Panel : null;
                if (row == null) return;

                // ★★ **照原版抄**（用户 2026-10-16："单独窗口右上角两个按钮的图标压根看不见，你能不能直接抄原版的"）：
                //   原版 `Window.xaml` 的 `ButtonsTemplate` 长这样（标题栏**只有一颗**按钮）：
                //     <StackPanel Orientation="Horizontal">
                //       <Button Width="20" Focusable="False" Padding="0" Margin="0">
                //         <TextBlock FontWeight="Bold" Text="X"/>   ← 图标是**文本块**，不是按钮的 Content
                //       </Button>
                //     </StackPanel>
                //   之前我把 "—"/"✕" 直接当 `Button.Content` 塞进去 ⇒ 那套按钮样式的前景色在标题栏上
                //   **根本看不见**（原版是靠里面的 TextBlock 才显出来的）。现在：
                //   ① **原版那颗 ✕ 原样留着**（它本来就绑到 `Window.Close`，是正经关闭键）；
                //   ② 在它旁边**加一颗同样构造的切换键**（Button + Bold TextBlock，`–` ⇄ `□`）。
                var buttons = FindButtonsPanel(row);
                if (buttons == null) return;             // 结构对不上 → 保留面板内那两颗兜底按钮

                var bToggle = new Button { Width = 20f, Focusable = false, IsTabStop = false,
                                           Padding = new Thickness(0f), Margin = new Thickness(0f) };
                bToggle.Content = new TextBlock { Text = "–", FontWeight = FontWeight.Bold };
                bToggle.Click += (s, e) => { try { Minimize(en, !en.Minimized); } catch { /* 忽略 */ } };
                // 插在**原版 ✕ 的左边**（用户 2026-10-16："把最小化和关闭调换一下位置"）——
                // 视觉上左＝最小化、右＝关闭，和原版窗口的习惯一致。
                buttons.Children.Insert(0, bToggle);

                en.TitleToggle = bToggle;                // 最小化/还原时更新里面那个 TextBlock
                en.TitleBarDone = true;
                en.Panel.HideTopButtons();               // 面板右上角那两颗兜底按钮可以撤了
                FlightDeckOpsDebug.Info("FlightDeckOps: 单独窗口：标题栏已加「最小化/还原」切换键（✕ 用原版那颗）");
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 标题栏按钮注入失败（用面板内那两颗）: " + e.Message);
            }
        }

        /// <summary>在标题栏那一行里找"原版按钮所在的容器"——即 `ButtonsTemplate` 渲染出来的那个 StackPanel。</summary>
        private static Panel FindButtonsPanel(Panel row)
        {
            try
            {
                for (int i = 0; i < row.Children.Count; i++)
                {
                    var ch = row.Children[i] as FrameworkElement;
                    if (ch == null) continue;
                    var g = row as Grid;
                    if (g != null && Grid.GetColumn(ch) != 1) continue;      // 只有按钮那一格
                    var p = ch as Panel;
                    if (p != null) return p;
                    var inner = FirstPanelChild(ch);                          // ContentPresenter → 模板里的 StackPanel
                    if (inner != null) return inner;
                }
            }
            catch { /* 忽略 */ }
            return null;
        }

        /// <summary>
        /// **让面板尺寸跟着窗口走**（2026-10-16 靠日志定位到的真因）。
        ///
        /// 日志（`[单独窗口尺寸]`）显示：窗口缩到 600×303 时**面板还是 902×566** —— 那不是"边栏被折叠"，
        /// 是**内容比窗口大、被窗口边缘裁掉**（边栏跑到窗框外）。根因：我一直想换成
        /// `WindowLayoutNoScroll`（无 ScrollViewer、内容填满窗口），但那条模板**不在应用级资源里**
        /// （日志：`换窗口模板失败: Resource not found 'WindowLayoutNoScroll'`），所以实际用的还是
        /// **带 ScrollViewer** 的默认模板 ⇒ 内容按"期望尺寸"排，窗口怎么缩它都不动。
        ///
        /// 绕开模板的办法：内容外面套一层 `Grid`，**把它的尺寸设成窗口的实测尺寸减去窗框**
        /// （模板里：左右各 10 的缩放把手 ＋ 20 的标题栏）⇒ 面板拿到的是"窗口内可用区"这个确切的盒子，
        /// `DockPanel` 就会照它的规矩排：**甲板图先缩、边栏保位** ✓。
        ///
        /// ⚠ 只在窗口**被显式缩放后**（`Width/Height` 不是 NaN）才同步 —— 原版窗口初始是自动尺寸，
        ///   自动尺寸下再反向设内容宽高会**自激**（每帧缩一点）。
        /// </summary>
        private static void SyncContentSize(Entry en)
        {
            try
            {
                if (en == null || en.Win == null || en.Host == null) return;
                float w = en.Win.Width, h = en.Win.Height;
                if (float.IsNaN(w) || float.IsNaN(h)) return;                 // 自动尺寸 → 不同步（防自激）

                // ★ **用实测的可视区**（用户 2026-10-16："我只要一改遍单独窗口大小，边距就会变大"）：
                //   之前是**估算**窗框（宽 −20、高 −40）⇒ 给出来的容器比实际可视区小，
                //   `ScrollViewer` 会把内容**居中** ⇒ 四周凭空多出一圈"边距"。
                //   模板里的 `ScrollViewer` 有精确的 `ViewportWidth/ViewportHeight`（＝去掉标题栏与缩放把手
                //   之后真正能用的那块），拿它设容器尺寸，就一点空隙都不会有。
                float cw = 0f, ch = 0f;
                var sv = FindInTree<ScrollViewer>(en.Win, en, true);
                if (sv != null)
                {
                    if (sv.ViewportWidth > 10f) cw = sv.ViewportWidth;
                    if (sv.ViewportHeight > 10f) ch = sv.ViewportHeight;
                }
                if (cw <= 0f) cw = (float)System.Math.Max(200.0, en.Win.ActualWidth - 20.0);   // 兜底：估算
                if (ch <= 0f) ch = (float)System.Math.Max(120.0, en.Win.ActualHeight - 40.0);
                en.Host.Width = cw;
                en.Host.Height = ch;
            }
            catch { /* 忽略 */ }
        }

        /// <summary>在可视树里找第一个 `T`（用来拿模板里的 `ScrollViewer` 可视区尺寸）。`cache`=缓存到 `Entry`。</summary>
        private static T FindInTree<T>(FrameworkElement root, Entry en, bool cache) where T : class
        {
            try
            {
                if (cache && en != null && en.Scroller != null && en.Scroller is T cached) return cached;
                var found = FindInTree<T>(root);
                if (cache && en != null && found != null) en.Scroller = found as ScrollViewer;
                return found;
            }
            catch { return null; }
        }
        private static T FindInTree<T>(FrameworkElement fe) where T : class
        {
            try
            {
                int n = Noesis.VisualTreeHelper.GetChildrenCount(fe);
                for (int i = 0; i < n; i++)
                {
                    var c = Noesis.VisualTreeHelper.GetChild(fe, i) as FrameworkElement;
                    if (c == null) continue;
                    if (c is T t) return t;
                    var deeper = FindInTree<T>(c);
                    if (deeper != null) return deeper;
                }
            }
            catch { /* 忽略 */ }
            return null;
        }

        /// <summary>改那颗切换键的字（它里面是 **TextBlock**，不是按钮 Content —— 照原版那套才看得见）。</summary>
        private static void SetToggleGlyph(Entry en, string glyph)
        {
            try
            {
                if (en == null || en.TitleToggle == null) return;
                var tb = en.TitleToggle.Content as TextBlock;
                if (tb != null) tb.Text = glyph;
                else en.TitleToggle.Content = glyph;      // 兜底（万一没按 TextBlock 建）
            }
            catch { /* 忽略 */ }
        }

        /// <summary>在可视树里往下找第一个 `Panel`（用来穿过 `ContentPresenter` 拿到模板里的按钮条）。</summary>
        private static Panel FirstPanelChild(FrameworkElement fe)
        {
            try
            {
                int n = Noesis.VisualTreeHelper.GetChildrenCount(fe);
                for (int i = 0; i < n; i++)
                {
                    var c = Noesis.VisualTreeHelper.GetChild(fe, i) as FrameworkElement;
                    if (c == null) continue;
                    if (c is Panel p) return p;
                    var deeper = FirstPanelChild(c);
                    if (deeper != null) return deeper;
                }
            }
            catch { /* 忽略 */ }
            return null;
        }

        // ------------------------------------------------------------------
        //  原版「单位状态」窗口
        // ------------------------------------------------------------------

        /// <summary>
        /// **关掉原版单位状态窗口**（用户："按下后，自动关闭原版这个单位状态窗口"）。
        /// `MainGameView.ToggleUnitStatusWindow()` 是无条件翻转、拿不到当前态，所以直接走
        /// `CloseWindowCommand` + 把 `UnitStatusVisible` 归 false（否则底栏那颗勾还亮着）。
        /// </summary>
        private static void CloseVanillaUnitStatus()
        {
            try
            {
                var mgv = MainGameView.Instance;
                if (mgv == null) return;
                var vm = mgv.DataContext as MainGameViewModel;
                if (vm == null) return;
                try { if (vm.UnitStatusVisible) vm.UnitStatusVisible = false; } catch { /* 忽略 */ }
                if (vm.UnitStatus != null)
                    WindowHostCommands.CloseWindowCommand.Execute(vm.UnitStatus, mgv);
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 关闭原版单位状态窗口异常: " + e.Message);
            }
        }
    }
}
