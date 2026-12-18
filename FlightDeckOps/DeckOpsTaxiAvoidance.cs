using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SeaPower;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// 让**原版滑行避碰**忽略**停在停机位上的飞机**（用户 2026-10-11："原版的避碰能不能忽略停机位上的"）。
    ///
    /// 原版那段逻辑在 `GroundTaxiPhysics.OnFixedUpdate`（反编译 180–201 行）：
    /// 取 `objectBase.GetComponentsInChildren&lt;ObjectBase&gt;()` —— **船体下所有** air unit ——
    /// 逐架判"同舰、在前方 ±45°、距离 &lt; `_taxiInterval`"就把目标速度压 0。
    /// 这段循环**没有任何可配置的过滤点**（不像别的系统有 `Blocks…` 之类的名单），
    /// 所以只能**打补丁**：把循环里的 `objectBase2.IsAirUnit` 判据换成 <see cref="IsBlockingAirUnit"/>，
    /// 让"停着不动"的飞机在这一步直接返回 false ⇒ 原版当它不存在。
    ///
    /// ⚠ 只改**这一处** `IsAirUnit` 的调用（`OnFixedUpdate` 里就一处），
    ///   **不动** `ObjectBase.IsAirUnit` 本身，所以 AI / 索敌 / UI 等其它 30 多处语义完全不受影响。
    /// </summary>
    public static class DeckOpsTaxiAvoidance
    {
        /// <summary>
        /// 避碰名单里要不要把这架当**障碍**（＝替换原版的 `IsAirUnit` 判据）：
        /// 停着的 mod 飞机返回 false（忽略），其余（会动的、非 mod 飞机）保持原语义。
        /// </summary>
        public static bool IsBlockingAirUnit(ObjectBase ob)
        {
            if (ob == null) return false;
            if (!ob.IsAirUnit) return false;      // 原文语义：非空中单位本来就不算（无人艇/车辆等）
            return !IsSettledOnDeck(ob);          // 停着的 → 不算障碍
        }

        /// <summary>
        /// 这架是不是**停在甲板上不动**。只看 mod 记的相位：
        /// 机库 / 升降机 / 加油位 / 整备位 / 存放位 / 降落待命 / 回收中 都算"停着"；
        /// 正在滑行（`MovingTo*`、`Launching`）与在空中（`Airborne`、`Approaching`）不算。
        /// 非 mod 管的飞机返回 false（判不准 → 保守当障碍，行为与原来一致）。
        /// </summary>
        private static bool IsSettledOnDeck(ObjectBase ob)
        {
            try
            {
                DeckOpsAircraft e;
                if (!FlightDeckOpsRuntime.TryGet(ob, out e) || e == null) return false;
                switch (e.Phase)
                {
                    case DeckOpsPhase.Hangar:
                    case DeckOpsPhase.OnElevator:
                    case DeckOpsPhase.AtFueling:
                    case DeckOpsPhase.AtRearming:
                    case DeckOpsPhase.AtParking:
                    case DeckOpsPhase.AtLaunchHold:      // 停在起飞待位点上：是障碍物
                    case DeckOpsPhase.AtLaunchReady:     // 停在起飞位上待命：是障碍物
                    case DeckOpsPhase.PostLanding:
                    case DeckOpsPhase.Recalling:
                        return true;
                    default:
                        return false;
                }
            }
            catch { return false; }
        }
    }

    /// <summary>
    /// 把 `GroundTaxiPhysics.OnFixedUpdate` 里的 `objectBase2.IsAirUnit` 换成
    /// <see cref="DeckOpsTaxiAvoidance.IsBlockingAirUnit"/>（`GroundTaxiPhysics` 是 internal 类型，按名字找）。
    /// </summary>
    [HarmonyPatch]
    internal static class DeckOpsVanillaAvoidancePatch
    {
        private static MethodBase TargetMethod()
            => AccessTools.Method(AccessTools.TypeByName("SeaPower.GroundTaxiPhysics"), "OnFixedUpdate");

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instr)
        {
            var getter = AccessTools.PropertyGetter(typeof(ObjectBase), "IsAirUnit");
            var repl = AccessTools.Method(typeof(DeckOpsTaxiAvoidance), nameof(DeckOpsTaxiAvoidance.IsBlockingAirUnit));
            int n = 0;
            foreach (var ci in instr)
            {
                var mi = ci.operand as MethodInfo;
                if (getter != null && repl != null && mi != null && mi == getter)
                {
                    ci.opcode = OpCodes.Call;      // 原来是 callvirt（实例方法）→ 换成静态调用
                    ci.operand = repl;
                    n++;
                }
                yield return ci;
            }
            // 注入不到就得警惕（原版方法签名变了 / IL 变了）——留个日志好排查
            FlightDeckOpsDebug.Diag("FlightDeckOps: 原版避碰 IsAirUnit 过滤已注入 " + n + " 处"
                + (n == 0 ? "（⚠ 没找到 IsAirUnit 调用，原版避碰未过滤）" : ""));
        }
    }
}
