using System;
using System.Reflection;
using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// 分区点的**停位参数**：朝向 + 前方推出/回收点。
    ///
    /// 为什么需要：加油位/整备位/存放位这类位置，飞机是**倒着进去**的（机头朝外，方便之后开出来），
    /// 所以除了点位本身，还需要
    ///     · `Rotation=`                 —— 停好后机头指向哪（和起飞位同一套约定：0° = +Z）
    ///     · `DeckOpsPushOutPosition=`   —— 前方 N 米的"推出/回收点"：飞机先滑到这里，
    ///                                      再沿机头方向**倒车**进位；离开时也是先正向滑到这里
    ///                                      （对应机库那套 SpawnPosition/RidePosition 的用法）。
    /// 两个键都由浏览器版甲板布局编辑器写（"甲板作业分区（mod）"面板里能一键按朝向生成）。
    ///
    /// 倒车靠 `GroundTaxiPhysics.backTaxi`（public 字段，但类型 internal → 反射）：
    /// 它会让偏航误差按 **-forward** 算，也就是"尾巴朝目标"→ 物理层自动倒着走，
    /// 最后机头自然停在指向推出点的方向（= Rotation）。
    /// </summary>
    internal static class DeckOpsDock
    {
        /// <summary>已经提醒过"推出点太近"的段名（每个点只吵一次）。</summary>
        private static readonly System.Collections.Generic.HashSet<string> Warned =
            new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public struct Dock
        {
            public bool Has;            // 配了推出点 + 角色 → 走"倒车进位"流程
            public bool HasPushOut;
            public Vector3 Spot;
            public Vector3 PushOut;
            public float Rotation;
            /// <summary>段里**写了** （没写时别把机头对到 0）。</summary>
            public bool HasRotation;
        }

        /// <summary>读某个滑行点的停位参数（读运行时段名，也就是 TaxiPointN）。</summary>
        public static Dock Read(FlightDeck deck, string sectionName)
        {
            var d = new Dock();
            if (deck == null || string.IsNullOrEmpty(sectionName)) return d;
            try
            {
                var ob = deck._baseObject;
                var obp = ob != null ? ob._obp : null;
                if (obp == null) return d;
                // 统一走 DeckOpsIni：保证 modder 用 #!extend 挂上来的键也能读到
                IniHandler ini = DeckOpsIni.Resolve(obp);
                if (ini == null) return d;
                if (!ini.doesSectionExist(sectionName)) return d;

                // ★ **先读朝向**（`Rotation=`，0° = +Z / 舰艏）：以前这一步在"有没有推出点"的早退之后，
                //   于是**没配推出点的点**（普通滑行点 / 起飞待位点）读到的是 NaN，`SnapParked` 不锁朝向 ——
                //   飞机停在待位点上是"来的时候什么方向就什么方向"（用户 2026-10-17："朝向怎么定的"）。
                d.Rotation = ini.readValue(sectionName, "Rotation", 0f, false);
                d.HasRotation = ini.doesKeyExist(sectionName, "Rotation");

                if (!ini.doesKeyExist(sectionName, "DeckOpsPushOutPosition")) return d;

                d.Spot = ini.readValue(sectionName, "Position", Vector3.zero, false);
                d.PushOut = ini.readValue(sectionName, "DeckOpsPushOutPosition", Vector3.zero, false);
                // 升降机段原版没有 `Rotation`（原版键是 `SpawnRotation` / `RideRotation`）——
                // 回退到**飞机停在平台上的朝向**（`RideRotation`，再退 `SpawnRotation`），
                // 这样即使编辑器还没给它写 `Rotation`，倒车进位最后机头也能停对方向。
                if (!d.HasRotation)
                {
                    if (ini.doesKeyExist(sectionName, "RideRotation"))
                    { d.Rotation = ini.readValue(sectionName, "RideRotation", 0f, false); d.HasRotation = true; }
                    else if (ini.doesKeyExist(sectionName, "SpawnRotation"))
                    { d.Rotation = ini.readValue(sectionName, "SpawnRotation", 0f, false); d.HasRotation = true; }
                }
                d.HasPushOut = d.PushOut != Vector3.zero;
                // 写了推出点就走这套流程 —— **不再强制要求同时有 `DeckOpsRole`**：
                // 调用点本身就限定了语义（存放位 / **升降机** / 起飞位），普通滑行点不会被当作"目标"查。
                // 用户 2026-10-10："为**双点升降机**写一个推出位，与存放位相同的机制" —— 升降机段
                // （`[ElevatorN]`）通常只写推出位/朝向、不会写 `DeckOpsRole`（那是"升降机待命区"的另一套语义）。
                d.Has = d.HasPushOut;

                // 推出点离停位太近 → 掉头/倒车会挤在一起（用户 2026-10-10 报过"兜圈"），提醒一次
                float dist = (d.PushOut - d.Spot).magnitude / 0.0148809375f;
                if (d.Has && dist < 20f && !Warned.Contains(sectionName))
                {
                    Warned.Add(sectionName);
                    FlightDeckOpsDebug.Warn("FlightDeckOps: " + sectionName + " 的推出/回收点离停位只有 "
                        + dist.ToString("0.#") + " m（建议 ≥30 m，否则掉头+倒车容易卡住）——在编辑器里把它拖远一点");
                }
                return d;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 读停位参数 [" + sectionName + "] 异常: " + e.Message);
                return new Dock();
            }
        }

        /// <summary>
        /// 读**升降机某个存放位自己的推出位**（用户 2026-10-10："我要给双点也加单独的推出位，
        /// 这样我才能给他连上路径"）。
        ///
        /// 键名 `DeckOpsPushOut1` / `DeckOpsPushOut2`（与 `DeckOpsSlot1` / `DeckOpsSlot2` 一一对应），
        /// 没写就回退到整梯那个 `DeckOpsPushOutPosition`。朝向**由位置反推**：
        /// 编辑器生成时就是"沿机头方向放出去"，所以 `atan2(pushOut - spot)` 正好是机头朝向，
        /// 不需要再写 `Rotation`（每个位子的朝向可以各不相同）。
        /// </summary>
        public static bool TryReadSlotPushOut(FlightDeck deck, string elevatorSection, int slotIndex,
                                              Vector3 spot, out Vector3 pushOut, out float rotation,
                                              ObjectBase veh = null)
        {
            pushOut = Vector3.zero;
            rotation = 0f;
            if (deck == null || string.IsNullOrEmpty(elevatorSection) || slotIndex < 0) return false;
            try
            {
                var ob = deck._baseObject;
                var obp = ob != null ? ob._obp : null;
                if (obp == null) return false;
                IniHandler ini = DeckOpsIni.Resolve(obp);
                if (ini == null || !ini.doesSectionExist(elevatorSection)) return false;

                // 键名规则（用户 2026-10-11）：
                //   · **白名单外**的飞机只能用**主点**（`RidePosition`）→ 读 `DeckOpsPushOutPosition`；
                //   · 白名单内的走**存放位** `DeckOpsSlot{i}` → 读 `DeckOpsPushOut{i}`（位号 i 从 1 起）。
                string key;
                if (!DeckOpsElevatorSlots.AllowsMultiSlot(deck, elevatorSection, veh))
                    key = "DeckOpsPushOutPosition";
                else
                    key = "DeckOpsPushOut" + (slotIndex + 1);
                if (!ini.doesKeyExist(elevatorSection, key))
                {
                    // 第 2 位没写自己的 → 回退主点那个（保持能倒车进位）
                    key = "DeckOpsPushOutPosition";
                    if (!ini.doesKeyExist(elevatorSection, key)) return false;
                }

                pushOut = ini.readValue(elevatorSection, key, Vector3.zero, false);
                if ((pushOut - spot).magnitude < 0.01f) return false;      // 位置等于停位 → 没意义
                rotation = Mathf.Atan2(pushOut.x - spot.x, pushOut.z - spot.z) * Mathf.Rad2Deg;
                if (rotation < 0f) rotation += 360f;
                return true;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 读升降机推出位 [" + elevatorSection + "] 异常: " + e.Message);
                return false;
            }
        }

        /// <summary>
        /// 打开甲板滑行的**飞机间避碰**（移植原版）：`GroundTaxiPhysics.useTrafficSeparationOnVessel = true`。
        ///
        /// 原版这套逻辑就在 `GroundTaxiPhysics.OnFixedUpdate` 里（不用自己写）：
        /// 遍历**同一条船**上（`transform.parent` 下的 Vessel）所有 air unit，若某架在**机头前方 ±45°**、且
        /// 距离小于"**两者 `_obp._taxiInterval` 的较大者**"，就把目标速度压到 **0**（原地等对方开走）。
        /// 原版只在 `TaxiToLaunchPoint.onEnter` 里按路线上的 `TaxiPath.AllowQueue` 打开它；
        /// mod 自己驱动滑行（出库/派位/回收），所以**统一打开**，免得机头怼上去。
        /// 字段在 internal 类型上但是 public，反射写一次即可（幂等，每帧调也便宜）。
        /// </summary>
        /// <summary>已经把 `_taxiInterval` 缩过的机型参数（每架只缩一次，免得反复调越缩越小）。</summary>
        private static readonly System.Collections.Generic.HashSet<ObjectBaseParameters> IntervalScaled =
            new System.Collections.Generic.HashSet<ObjectBaseParameters>();

        public static void EnableTrafficSeparation(MotionController mc)
        {
            if (mc == null) return;
            if (mc.GetType().Name != "GroundTaxiPhysics") return;
            // ★ 顺手把**安全间距**按 cfg 缩放（用户 2026-10-11："然后改参数"）——
            //   原版判据是"距离 < 两者 `_obp._taxiInterval` 较大者"，所以缩这个值就等于调它的灵敏度。
            try
            {
                var cfg = FlightDeckOpsConfig.Loaded;
                float scale = cfg != null ? cfg.TrafficIntervalScale : 1f;
                var ac = mc._ac;
                var obp = ac != null ? ac._obp : null;
                if (obp != null && scale > 0f && Math.Abs(scale - 1f) > 1e-4f && IntervalScaled.Add(obp))
                {
                    obp._taxiInterval *= scale;
                    FlightDeckOpsDebug.Diag("FlightDeckOps: " + ac.getUIDAndName() + " 避碰间距 ×"
                        + scale.ToString("0.##") + " → " + obp._taxiInterval.ToString("0.####"));
                }
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 避碰间距缩放异常: " + e.Message);
            }
            // ★ 直接**移植原版那套**（用户 2026-10-11："就不能给避碰移植出来？"）——
            //   `GroundTaxiPhysics.OnFixedUpdate` 里现成的：同船 air unit 里，凡在**前方 ±45°**、
            //   距离小于"两者 `_obp._taxiInterval` 较大者"的，目标速度压 0。打开这个开关就等于原版行为。
            SetTrafficSeparation(mc, true);
        }

        /// <summary>
        /// 开/关本机自己的滑行避碰（`GroundTaxiPhysics.useTrafficSeparationOnVessel`，**每架一份**的开关）。
        ///
        /// 关掉 = 原版 `OnFixedUpdate` 里那段"前方 ±45° 有同舰飞机就把目标速度压 0"不跑。
        /// 用户 2026-10-11："**在机库操作应该不启用避碰**" —— 机库里空间窄，避碰会把飞机互相顶住、
        /// 顶在舱门口走不动；甲板滑行才需要它。所以 mod 每帧按**当前在哪**（见
        /// `DeckOpsMove.ApplyTrafficSeparation`）开/关，而不是一律打开。
        /// </summary>
        public static void SetTrafficSeparation(MotionController mc, bool on)
        {
            if (mc == null) return;
            if (mc.GetType().Name != "GroundTaxiPhysics") return;
            try
            {
                var f = mc.GetType().GetField("useTrafficSeparationOnVessel",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (f != null && f.FieldType == typeof(bool)) f.SetValue(mc, on);
                else if (f == null) FlightDeckOpsDebug.Diag("FlightDeckOps: 未找到 GroundTaxiPhysics.useTrafficSeparationOnVessel");
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: SetTrafficSeparation 异常: " + e.Message);
            }
        }

        /// <summary>读 `GroundTaxiPhysics.backTaxi`（避碰判"前方"要按行驶朝向）。</summary>
        public static bool IsBackTaxi(MotionController mc)
        {
            if (mc == null || mc.GetType().Name != "GroundTaxiPhysics") return false;
            try
            {
                var f = mc.GetType().GetField("backTaxi",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                return f != null && f.FieldType == typeof(bool) && (bool)f.GetValue(mc);
            }
            catch { return false; }
        }

        /// <summary>反射设 GroundTaxiPhysics.backTaxi（类型 internal，字段 public）。</summary>
        public static void SetBackTaxi(MotionController mc, bool value)
        {
            if (mc == null) return;
            if (mc.GetType().Name != "GroundTaxiPhysics") return;
            try
            {
                var f = mc.GetType().GetField("backTaxi", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (f != null && f.FieldType == typeof(bool)) f.SetValue(mc, value);
                else FlightDeckOpsDebug.Diag("FlightDeckOps: 未找到 GroundTaxiPhysics.backTaxi 字段");
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: SetBackTaxi 异常: " + e.Message);
            }
        }

        /// <summary>节 → 米/秒（原版到处用的 0.514444）。</summary>
        public static float KtsToMs(float knots)
        {
            return Mathf.Abs(knots) * 0.514444f;
        }

        /// <summary>把驱动速度设成"前进/后退"档（Hold 会把 CommandVelocity 清零，重新开动前必须补回来）。</summary>
        public static void SetDriveSpeed(MotionController mc, FlightDeck deck, bool backwards)
        {
            if (mc == null || deck == null) return;
            try
            {
                mc.CommandVelocity = backwards
                    ? KtsToMs(deck._backwardsTaxiVelocity)
                    : KtsToMs(deck._forwardsTaxiVelocity);
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: SetDriveSpeed 异常: " + e.Message);
            }
        }
    }
}
