using System;
using HarmonyLib;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// **清掉原版"顶部警报条"里已经淡完的残影**——用户 2026-10-13 报的那个"不显示的东西"就是它：
    /// "底边栏打开飞行甲板的上方会有一个不显示的东西，它会挡住面板，双击那个位置游戏视角会切换到一个
    ///  降落的飞机上"（补：有时是空中的飞机、有时是船；回收进机库后就没）。
    ///
    /// ── 根因（原版，不是 mod 画的）──
    /// · 原版 `MainGameView.xaml` 里那条 `ItemsControl`（`ItemsSource={Binding TopAlerts}`）排在
    ///   `OverlayCanvasNew`（**所有窗口都在这里**，飞行甲板窗口就是它的子项）**后面** ⇒ 在同一个 Grid 里
    ///   **后画的压前画的** ⇒ **警报条永远盖在飞行甲板面板上面**，正好在底栏按钮上方那条。
    /// · `Alert` 的透明度由 `MainGameViewModel.OnUpdate` 按
    ///   `alertTextFadeCurve = (0s→100, 3s→100, 6s→0)` 推：**6 秒后 opacity=0，彻底看不见**。
    /// · 但 `TopAlerts` **只在超过 3 条时才 `RemoveAt(0)` 挤掉最旧的**（`AlertyMcAlertFace` setter）——
    ///   **淡完的警报对象一直留在可视树里**。原版 `Border` 里那层是有 `Background` 的（可命中），
    ///   而 Noesis/WPF 里 **`Opacity=0` 照样参与命中测试** ⇒ 一块**看不见、却照样吃鼠标**的条。
    /// · 警报正文是 `FormatBindableTextBlock`（把文本当 XAML 解析成 Inlines），原版 `RaiseAlert` 会把
    ///   单位名替换成 `<Hyperlink Command="{Binding SelectRaisingObject}">`，而那个命令就是
    ///   `RenderPosition.switchToObject(单位)` ⇒ 点到残留的警报正文 = **镜头直接跳到那条警报的相关单位**
    ///   （飞机事件就是飞机、舰船事件就是船，正好对上用户说的"有时是空中的飞机有时是船"）。
    ///
    /// ── 做法 ──
    /// 在 `MainGameViewModel.OnUpdate` 的 Postfix 里，把**已经淡完（opacity ≤ 0）**的警报从 `TopAlerts`
    /// 摘掉 ⇒ 不可见的吃鼠标条与残留超链接一起消失。视觉上零变化（本来就已经看不见了），
    /// `EventLog.Alerts`（消息记录）不碰，游戏里其它用到 `TopAlerts` 的地方只有那个淡出循环
    /// （`MainGameViewModel.cs:1162`），删掉以后它自己就跳过了。
    /// </summary>
    [HarmonyPatch(typeof(SeapowerUI.ViewModels.MainGameViewModel),
                 nameof(SeapowerUI.ViewModels.MainGameViewModel.OnUpdate))]
    internal static class DeckOpsAlertCleanup
    {
        [HarmonyPostfix]
        private static void Postfix(SeapowerUI.ViewModels.MainGameViewModel __instance)
        {
            try
            {
                var list = __instance.TopAlerts;
                if (list == null || list.Count == 0) return;
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    var a = list[i];
                    if (a == null || a.AlertTextOpacity <= 0f) list.RemoveAt(i);
                }
            }
            catch { /* 忽略：清残影失败不影响游戏别的部分 */ }
        }
    }
}
