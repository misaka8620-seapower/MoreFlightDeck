using System;
using System.Linq;
using System.Reflection;
using AnchorChain;
using HarmonyLib;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// 飞行甲板机制 mod 入口。
    ///
    /// 目标：把原版"纯计时器式"的甲板作业空间化——
    ///   机库(数据) → 升降机 → 【存放位】空机等待 → 【整备位】展开机翼+加油+挂弹 → 弹射位/跑道 → 升空
    ///
    /// 三条硬性要求：
    ///   1) 触发器：只有当舰船 ini 的 [FlightDeck] 段带 DeckOps 词条时，才覆盖该舰行为（见 FlightDeckOpsGate）。
    ///   2) 空机出库：从机库拉上来时不指定挂载，可去整备位或去存放位等待；挂载只在"在途/在位"时才选。
    ///   3) 整备完成：挂载就地补齐（不销毁重建）。
    /// </summary>
    [ACPlugin("io.github.yourname.flightdeckops", "Flight Deck Ops", "0.1.0")]
    public class FlightDeckOpsMod : IAnchorChainMod
    {
        public static FlightDeckOpsMod Instance { get; private set; }
        private static Harmony _harmony;

        public void TriggerEntryPoint()
        {
            Instance = this;
            FlightDeckOpsDebug.Init();

            try { FlightDeckOpsConfig.Loaded.Load(); }
            catch (Exception e) { FlightDeckOpsDebug.Info("FlightDeckOps: 配置加载异常: " + e); }

            // 加载插件时先识别一次用户语言（游戏语言可能还没初始化 → 第一次打开 mod 船面板时会再识别一次）
            try { DeckOpsUiText.Load(); }
            catch (Exception e) { FlightDeckOpsDebug.Info("FlightDeckOps: UI 语言预载异常: " + e); }

            _harmony = new Harmony("io.github.yourname.flightdeckops");
            // ⚠ 不能用 PatchAll：它一个补丁类失败就**抛异常中止**，后面的补丁全都不上，
            //   表现是"整艘船完全还是原版"（用户 2026-10-09 报的正是这个症状）。
            //   这里一个类一个 try，坏掉的那个单独记日志，其余照常上。
            try
            {
                int ok = 0, bad = 0;
                var names = new System.Text.StringBuilder();
                foreach (var type in Assembly.GetExecutingAssembly().GetTypes())
                {
                    if (type.GetCustomAttributes(typeof(HarmonyPatch), true).Length == 0) continue;
                    try
                    {
                        _harmony.CreateClassProcessor(type).Patch();
                        ok++;
                        names.Append(type.Name).Append(' ');
                    }
                    catch (Exception e)
                    {
                        bad++;
                        FlightDeckOpsDebug.Warn("FlightDeckOps: ✗ 补丁类 " + type.Name + " 应用失败（其余补丁不受影响）: " + e.Message);
                    }
                }
                FlightDeckOpsDebug.Info("FlightDeckOps: 补丁应用完成 ok=" + ok + " 失败=" + bad
                    + "，patched methods=" + _harmony.GetPatchedMethods().Count() + "｜" + names.ToString().Trim());
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Info("FlightDeckOps: 补丁应用异常: " + e);
            }

            try
            {
                var go = new GameObject("FlightDeckOpsDriver");
                UnityEngine.Object.DontDestroyOnLoad(go);
                go.AddComponent<FlightDeckOpsDriver>();
                FlightDeckOpsDebug.Info("FlightDeckOps: Driver GameObject created");
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Info("FlightDeckOps: Driver 创建异常: " + e);
            }
        }
    }
}
