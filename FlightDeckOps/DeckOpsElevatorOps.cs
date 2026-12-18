using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// **升降机操作（完全由 mod 执行）**。
    ///
    /// 原版把升降机操作绑在出库/回收任务状态机里：`LowerElevator / OpenHangarDoors /
    /// CloseHangarDoors / RaiseElevator / PlayCodeAnimations` 这几个状态各自"播一段动画 + 翻一个标志位"，
    /// 状态机走完它们才轮到下一步。本 mod 的甲板作业是运行时决定的，这套时序表达不了
    /// （多架同梯、待命等指派、玩家随时改派），所以**这几个状态对 mod 管的飞机降级为 no-op**
    /// （见 <see cref="DeckOpsElevatorStateSuppressPatch"/>），改由本类按 mod 自己的节奏执行：
    ///
    ///     下放平台 → 开舱门 → 【飞机上梯（DeckOpsMove 驱动）】→ 关舱门 → 升起平台
    ///
    /// 三个要点：
    ///   1. **动画得有人"喂"**：`ObjectCodeAnimation` 靠 `PlayCodeAnimations.onFixedUpdate` 里的
    ///      `update()` 推进。状态被 no-op 后就没人喂了，所以本类自己每帧 `Tick()` 喂
    ///      （`update()` 内部按 `GameTime.missionElapsedTime` 计时，与调用频率无关）。
    ///   2. **标志位照原版时序翻**：动画播完才翻 `_isLowered` / `_hangarOpen`
    ///      （原版是状态 onExit 时翻的）——`Elevator.IsBusy` 与 `Spawn.onUpdate` 都读它们。
    ///   3. **挂平台照抄原版**：`SetParent(elevator._transform, worldPositionStays:true)`，
    ///      平台怎么动飞机怎么动 —— 多架同梯时"一起随平台下降"就是靠这个。
    /// </summary>
    internal static class DeckOpsElevatorOps
    {
        // ---- 每台升降机一轮操作的步骤 ----
        private const int Idle = 0;      // 空闲
        private const int Lowering = 1;  // 平台下放中
        private const int Opening = 2;   // 舱门开启中
        private const int Ready = 3;     // 平台已下到位、门已开 → 允许飞机上梯
        private const int Closing = 4;   // 舱门关闭中
        private const int Raising = 5;   // 平台升起中
        private const int Hatch = 6;     // 舱门附加机构收放中（原版 retractHangar / extendHangar）

        private sealed class Op
        {
            public Elevator El;
            public int Step = Idle;
            /// <summary>本轮收尾（关门/上升）还没完，又来了上梯请求 → 收尾后自动开始下一轮。</summary>
            public bool PendingBegin;
            public bool InActive;
            /// <summary>这一轮在等的上梯飞机（中途被销毁 → 自动收尾，免得升降机一直停在下面）。</summary>
            public ObjectBase Rider;
            /// <summary>排在收尾之后的那一轮要用的 rider / 是否回收链。</summary>
            public ObjectBase PendingRider;
            public bool PendingRecovery;
            /// <summary>本轮是回收链（回收用 `_hangarExtendAnimation`，出库用 `_hangarRetractAnimation`）。</summary>
            public bool Recovery;
            /// <summary>正在收放的舱门附加机构动画。</summary>
            public ObjectCodeAnimation HatchAnim;
            /// <summary>为了等同梯后续飞机而留着平台下放的起始时刻（0 = 没在等）。</summary>
            /// <summary>"等下一架同梯飞机"开始的时刻（**游戏内时间**，`GameTime.missionElapsedTime` 是 double）。</summary>
            public double WaitForMoreSince;
            /// <summary>进入 Ready（平台下位+舱门开）的时刻，用于"空等无人"看门狗。</summary>
            public double ReadySince;
        }

        private static readonly ConditionalWeakTable<Elevator, Op> Table = new ConditionalWeakTable<Elevator, Op>();
        private static readonly List<Op> Active = new List<Op>();

        private static Op OpOf(Elevator el)
        {
            if (el == null) return null;
            Op op;
            if (Table.TryGetValue(el, out op)) return op;
            op = new Op { El = el };
            Table.Add(el, op);
            return op;
        }

        private static void Activate(Op op)
        {
            if (op == null || op.InActive) return;
            op.InActive = true;
            Active.Add(op);
        }

        // ------------------------------------------------------------------
        //  对外：两段操作
        // ------------------------------------------------------------------

        /// <summary>升上甲板前：把平台下放 + 开舱门。飞机要等 <see cref="CanBoard"/> 为真再上梯。</summary>
        /// <param name="recovery">回收链（舱门附加机构收 `_hangarExtendAnimation`，出库链收 `_hangarRetractAnimation`）。</param>
        public static void BeginEmbark(Elevator el, ObjectBase rider = null, bool recovery = false)
        {
            try
            {
                var op = OpOf(el);
                if (op == null) return;

                // 已经在下放/开门/收放舱门机构/就绪 → 不用重来（也不覆盖这一轮已经记下的 rider）
                if (op.Step == Lowering || op.Step == Opening || op.Step == Hatch || op.Step == Ready)
                {
                    if (op.Step == Ready && op.ReadySince <= 0) op.ReadySince = GameTime.missionElapsedTime;
                    return;
                }
                // 上一轮还在收尾（关门/上升）→ 排到它后面
                if (op.Step == Closing || op.Step == Raising)
                {
                    op.PendingBegin = true;
                    op.PendingRider = rider;
                    op.PendingRecovery = recovery;
                    return;
                }

                op.Rider = rider;
                op.Recovery = recovery;
                op.ReadySince = 0;

                if (!el._isLowered)
                {
                    PlayOnce(el._moveDownAnimation);
                    op.Step = Lowering;
                    Diag(el, "平台下放");
                }
                else if (!el._hangarOpen)
                {
                    PlayOnce(el._hangarOpenAnimation);
                    op.Step = Opening;
                    Diag(el, "开舱门（平台已在下位）");
                }
                else
                {
                    op.Step = Ready;
                    op.ReadySince = GameTime.missionElapsedTime;
                    Diag(el, "平台已就位（无需动作）");
                }
                Activate(op);
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: BeginEmbark 异常: " + e);
            }
        }

        /// <summary>飞机已停到存放位（并且已挂到平台上）→ 关舱门 + 升起平台。</summary>
        public static void EndEmbark(Elevator el)
        {
            try
            {
                var op = OpOf(el);
                if (op == null) return;
                if (op.Step == Closing || op.Step == Raising) return;

                // 保险：万一"起飞前一轮还没走完"就要求收尾，先把这一轮强制结算到就绪态
                if (op.Step == Lowering || op.Step == Opening || op.Step == Hatch)
                {
                    op.Step = Ready;
                    el._isLowered = true;
                    el._hangarOpen = true;
                    Diag(el, "收尾请求早到，强制结算到就绪态");
                }

                op.ReadySince = 0;
                if (el._hangarOpen) { PlayOnce(el._hangarCloseAnimation); op.Step = Closing; Diag(el, "关舱门"); }
                else { PlayOnce(el._moveUpAnimation); op.Step = Raising; Diag(el, "平台升起"); }
                op.Rider = null;
                Activate(op);
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: EndEmbark 异常: " + e);
            }
        }

        /// <summary>平台已下到位、舱门已开 → 飞机可以上梯。</summary>
        public static bool CanBoard(Elevator el)
        {
            if (el == null) return true;
            Op op;
            if (!Table.TryGetValue(el, out op)) return true;   // 没起过操作 → 不拦
            // ⚠ 这判据是**出库链**语义："平台已下位 + 舱门已开，飞机可以从机库开上去"。
            //   甲板→升降机那条链**平台要保持上位**、条件恰好相反，所以那边（DeckOpsMove）**不能**用它 ——
            //   曾经两边共用，导致用过一次的梯之后飞机被 Hold 钉死在 MovingToZone（用户 2026-10-11："动不了"）。
            return op.Step == Ready;
        }

        /// <summary>
        /// 本梯正开着"下放 + 开门"在**接飞机**（出库链）、平台已就位、门还开着、这一趟还没收 ——
        /// 也就是"这一趟还敞着口"。
        ///
        /// 调度器用它判断"**同一趟**能不能再上第 2 架"（见 <c>DeckOpsLaunchScheduler.CanTakeAboard</c>）：
        /// 用户 2026-10-11 修"双点升降机在机库接上一架飞机就不接第二架了" —— 以前每发一架都要求
        /// 升降机**全空**，第一架上位后第 2 位就算被占 ⇒ 第二架永远发不出来。
        /// 回收链（<c>op.Recovery</c>）不算"在接飞机"，免得把出库的飞机送进回收平台。
        /// </summary>
        public static bool IsReceiving(Elevator el)
        {
            if (el == null) return false;
            Op op;
            if (!Table.TryGetValue(el, out op)) return false;
            return !op.Recovery && op.Step == Ready;
        }

        /// <summary>
        /// 本梯**正在为上机（Embark）这一趟做准备**吗 —— 平台下放中 / 开门中 / 已就绪（不含收尾的关/升）。
        /// 用途（用户 2026-10-13 报"4 架 E-2 出库是一台梯一架，4 架 F-18 却能两台梯各 2 架"）：
        /// 后续架次只要**这一趟还开着**（哪怕平台还没下放到位）就该并到同一台梯上，
        /// 而不是因为 `IsReceiving` 还没成立就另挑一台。
        /// </summary>
        public static bool Embarking(Elevator el)
        {
            if (el == null) return false;
            Op op;
            if (!Table.TryGetValue(el, out op)) return false;
            if (op.Recovery) return false;
            return op.Step == Lowering || op.Step == Opening || op.Step == Ready;
        }

        /// <summary>这台升降机现在有没有 mod 发起的操作在跑。</summary>
        public static bool IsOperating(Elevator el)
        {
            if (el == null) return false;
            Op op;
            if (!Table.TryGetValue(el, out op)) return false;
            return op.Step != Idle;
        }

        /// <summary>
        /// **平台已经回到甲板面、这一趟收尾也跑完了吗** —— 停在梯上的飞机现在可以开下去滑行了
        /// （用户 2026-10-13："要等到升降机上升的甲板上才开始滑行"）。
        ///
        /// 判据：① 没有"下放 / 开门 / 舱门机构 / 关门 / 升起"这些**正在跑**的步骤；
        ///       ② `_isLowered` 为假（平台不在下位）。
        /// `Ready`（平台下位等上梯）与 `Idle` 都落到 ② 上判 —— 前者 `_isLowered` 为真 ⇒ false。
        /// </summary>
        public static bool PlatformOnDeck(Elevator el)
        {
            if (el == null) return true;
            try
            {
                Op op;
                if (Table.TryGetValue(el, out op))
                {
                    switch (op.Step)
                    {
                        case Lowering: case Opening: case Hatch:
                        case Closing:  case Raising:
                            return false;      // 正在动 ⇒ 还没到甲板面
                    }
                }
                return !el._isLowered;         // Ready / Idle（以及没起过操作）看标志位
            }
            catch { return true; }
        }

        // ------------------------------------------------------------------
        //  每帧驱动
        // ------------------------------------------------------------------

        /// <summary>由 Driver 每帧调：推进所有在跑的升降机操作 + 喂动画。</summary>
        public static void Tick()
        {
            for (int i = Active.Count - 1; i >= 0; i--)
            {
                var op = Active[i];
                if (op == null || op.El == null || op.El._transform == null)
                {
                    if (op != null) op.InActive = false;
                    Active.RemoveAt(i);
                    continue;
                }
                try { Advance(op); }
                catch (Exception e) { FlightDeckOpsDebug.Warn("FlightDeckOps: 升降机操作异常: " + e); }
                try { CheckIdleReady(op); }
                catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 升降机空等看门狗异常: " + e.Message); }

                if (op.Step == Idle && !op.PendingBegin)
                {
                    op.InActive = false;
                    Active.RemoveAt(i);
                }
            }
        }

        private static void Advance(Op op)
        {
            var el = op.El;

            // 在等的飞机没了（任务取消/被击毁）→ 自动收尾，别把升降机扔在下位。
            // 多架同梯（回收）时车上还有别人，就等它们走完再收尾 —— 那个由 TickRecall 负责。
            if (op.Rider != null && op.Rider.IsDestroyed)
            {
                op.Rider = null;
                if (DeckOpsElevatorMulti.OccupantsOf(el._flightDeck, el).Count == 0)
                {
                    Diag(el, "上梯飞机已不存在 → 自动收尾");
                    EndEmbark(el);
                    return;
                }
            }

            switch (op.Step)
            {
                case Lowering:
                    Pump(el._moveDownAnimation);
                    if (Animating(el._moveDownAnimation)) return;
                    el._isLowered = true;
                    PlayOnce(el._hangarOpenAnimation);
                    op.Step = Opening;
                    return;

                case Opening:
                    Pump(el._hangarOpenAnimation);
                    if (Animating(el._hangarOpenAnimation)) return;
                    el._hangarOpen = true;
                    // 原版出库链在开门之后还有一步 retractHangar（回收链是 extendHangar）
                    op.HatchAnim = op.Recovery ? el._hangarExtendAnimation : el._hangarRetractAnimation;
                    if (op.HatchAnim != null) { PlayOnce(op.HatchAnim); op.Step = Hatch; return; }
                    op.Step = Ready;
                    op.ReadySince = GameTime.missionElapsedTime;
                    Diag(el, "已就位，等待飞机上梯");
                    return;

                case Hatch:
                    Pump(op.HatchAnim);
                    if (Animating(op.HatchAnim)) return;
                    op.Step = Ready;
                    op.ReadySince = GameTime.missionElapsedTime;
                    Diag(el, "已就位，等待飞机上梯");
                    return;

                case Closing:
                    Pump(el._hangarCloseAnimation);
                    if (Animating(el._hangarCloseAnimation)) return;
                    el._hangarOpen = false;
                    PlayOnce(el._moveUpAnimation);
                    op.Step = Raising;
                    return;

                case Raising:
                    Pump(el._moveUpAnimation);
                    if (Animating(el._moveUpAnimation)) return;
                    el._isLowered = false;
                    op.Step = Idle;
                    Diag(el, "平台升起完毕");
                    StartPending(op);
                    return;

                case Idle:
                    StartPending(op);
                    return;
            }
        }

        /// <summary>
        /// **空等看门狗**：平台停在"下位 + 舱门开"（Ready）却没有任何飞机要来时，过一会儿自己收尾。
        ///
        /// 触发场景（用户 2026-10-18："有时候升降机不知道为什么会卡在下面不动"）：
        ///   · 调度器先 `BeginEmbark` 把平台放下去，出库单随后被取消/生成失败/改走别的梯；
        ///   · 上梯飞机中途被撤走/销毁，但 `OnArrivedAtSlot` 那套收尾没跑到。
        /// 这时板上没人，`DeckOpsMove.HeldOnElevator` 那条 60 s 看门狗**不会跑**
        /// （只有飞机在等它才会跑）⇒ 平台会永远敞着。这里没有"人"也照样收尾。
        /// </summary>
        private static void CheckIdleReady(Op op)
        {
            if (op == null || op.El == null) return;
            double now0 = GameTime.missionElapsedTime;

            // ① 操作已经收尾（Idle）但平台还停在下位：状态不同步，别让整台梯永远敞着。
            if (op.Step == Idle)
            {
                if (!op.El._isLowered) { op.ReadySince = 0; return; }
                if (op.ReadySince <= 0) { op.ReadySince = now0; return; }
                if (now0 - op.ReadySince < 20.0) return;
                op.ReadySince = 0;
                Diag(op.El, "空闲但平台停在下位 20s → 自动收尾升起");
                EndEmbark(op.El);
                return;
            }

            if (op.Step != Ready || op.PendingBegin) return;
            double now = now0;
            if (op.ReadySince <= 0) { op.ReadySince = now; return; }
            // 真有飞机正开过来（Hangar/MovingToSlot 且目标就是本梯）→ 绝不关门，等它。
            if (RiderEnRoute(op.El._flightDeck, op.El))
            {
                op.ReadySince = now;
                return;
            }
            // 只剩"队列里还有本梯的架次"：给 45 s，等不到就收尾；
            // 调度器发下一架前会重新 BeginEmbark，不会丢单。
            if (MoreRidersComing(op.El._flightDeck, op.El) && now - op.ReadySince < 45.0)
            {
                op.ReadySince = now;
                return;
            }
            if (now - op.ReadySince < 15.0) return;
            op.ReadySince = 0;
            Diag(op.El, "平台在下位空等 15s 且无人要来 → 自动收尾（关舱门+升起）");
            EndEmbark(op.El);
        }

        /// <summary>真有飞机正开向这台梯（Hangar / MovingToSlot 且目标段=本梯）。</summary>
        private static bool RiderEnRoute(FlightDeck deck, Elevator el)
        {
            if (deck == null || el == null) return false;
            try
            {
                var list = FlightDeckOpsRuntime.Snapshot();
                for (int i = 0; i < list.Count; i++)
                {
                    var a = list[i];
                    if (a == null || a.Deck != deck) continue;
                    if (a.Phase != DeckOpsPhase.MovingToSlot && a.Phase != DeckOpsPhase.Hangar) continue;
                    if (string.Equals(a.ElevatorTargetSection, el._sectionName, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch { /* 忽略 */ }
            return false;
        }

        /// <summary>收尾完了 → 如果排着一轮，接着开。</summary>
        private static void StartPending(Op op)
        {
            if (op == null || !op.PendingBegin) return;
            op.PendingBegin = false;
            var rider = op.PendingRider; bool rec = op.PendingRecovery;
            op.PendingRider = null; op.PendingRecovery = false;
            BeginEmbark(op.El, rider, rec);
        }

        /// <summary>推进一个动画（时间基准是 missionElapsedTime，与调用频率无关）。</summary>
        private static void Pump(ObjectCodeAnimation anim)
        {
            try { if (anim != null && anim.isPlaying()) anim.update(); }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 升降机动画 update 异常: " + e.Message); }
        }

        private static bool Animating(ObjectCodeAnimation anim)
        {
            try { return anim != null && anim.isPlaying(); }
            catch { return false; }
        }

        private static void PlayOnce(ObjectCodeAnimation anim)
        {
            try { if (anim != null && !anim.isPlaying()) anim.playAnim(); }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 升降机动画 play 异常: " + e.Message); }
        }

        private static void Diag(Elevator el, string what)
        {
            FlightDeckOpsDebug.Diag("FlightDeckOps: 升降机 " + (el != null && el._sectionName != null ? el._sectionName : "?")
                + " " + what);
        }

        // ------------------------------------------------------------------
        //  到达存放位（由 DeckOpsMove.Arrive 调）
        // ------------------------------------------------------------------

        /// <summary>
        /// 飞机开到存放位了：
        ///   ① 精确摆到平台上（照抄原版 save/load 的坐姿）；
        ///   ② **挂到平台**（`SetParent(elevator._transform)`）→ 之后随平台升降；
        ///   ③ 补齐原版 `EmbarkElevator.IsFinished` 的三个条件，把状态机放行到下一站；
        ///   ④ mod 操作升降机：**关舱门 + 升起平台**；
        ///   ⑤ 转入"升降机待命"，等玩家指派。
        /// </summary>
        public static void OnArrivedAtSlot(Taxi taxi, DeckOpsAircraft e)
        {
            try
            {
                var deck = e.Deck;
                var veh = e.Vehicle;
                var el = Find(deck, e.ElevatorTargetSection);
                if (el == null && taxi != null && taxi._flightDeckTask != null) el = taxi._flightDeckTask._elevator;

                if (el != null && veh != null)
                {
                    SeatOnSlot(veh, el, e.ElevatorSlotPos, e.VehicleType);
                    Attach(veh, el);
                    e.SeatedOnElevator = true;   // 真摆上位了才允许之后腾位子（见字段注释）
                    if (taxi != null) DeckOpsMove.ResyncCommand(taxi._motionController, veh.transform);
                }

                MarkEmbarkDone(taxi);

                // 对照诊断（用户 2026-10-15："在地上的时候为什么不播放？"）：出库飞机**停在梯上**的这一刻，
                // 它的冒烟粒子是什么状态 —— 与"生成直接摆在甲板上"那条路对着看，一次就能定死差别在哪。
                DeckOpsReadyUp.LogSmokeDiagnosis(veh, "出库到位");

                // 直接把状态机推到 TaxiToLaunchPoint（＝甲板待命位），**不等原版那条
                // `raiseElevator → taxiToLaunch` 的转移条件**：那条要求
                // `_elevator.getLaunchPoint(...) != null`，即"本梯关联的起飞位有一个不忙"。
                // 全忙时状态机会卡在 RaiseElevator（不是 Taxi 状态）→ mod 的驱动入口就失效了。
                // mod 的起飞位是自己挑的（`DeckOpsZones.PickLaunchPoint`），不需要这道门。
                try { taxi?._flightDeckTask?._stateMachine?.SetStateByName("TaxiToLaunchPoint"); }
                catch (Exception ex) { FlightDeckOpsDebug.Diag("FlightDeckOps: 推进到 TaxiToLaunchPoint 失败: " + ex.Message); }

                if (el != null)
                {
                    // ⚠ 别急着一架一趟：本梯还有空位、而且确实还有飞机要来（正开过来 / 还有没出完的订单），
                    // 就**让平台继续停在下位、舱门开着**，等下一架也上了位再一起关门升上去
                    // （规格 §二⑧：两架并排站在两个存放位上，一起随平台上去）。
                    var op = OpOf(el);
                    if (MoreRidersComing(deck, el))
                    {
                        // ⚠ 计时一律用**游戏内时间**（用户 2026-10-14："我说的时间都是游戏时间，都要改"）
                        if (op.WaitForMoreSince <= 0f) op.WaitForMoreSince = GameTime.missionElapsedTime;
                        // 兜底：等太久（订单被取消 / 那架一直没出来）就别耗着，自己收尾。
                        // 30 s 刚好覆盖"下单后出库 CD + 开过来"那点时间（同单内后续架次已被压到 3 s 间隔）
                        if (GameTime.missionElapsedTime - op.WaitForMoreSince < 30f)
                        {
                            FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 已上位（第 "
                                + (e.ElevatorSlot + 1) + " 位），平台继续开着等下一架同梯飞机");
                        }
                        else
                        {
                            op.WaitForMoreSince = 0f;
                            EndEmbark(el);
                        }
                    }
                    else
                    {
                        op.WaitForMoreSince = 0f;
                        EndEmbark(el);
                    }

                    // 占用交给 mod：原版 _incomingObjects 摘掉 → 该梯可再收下一架
                    try { el._incomingObjects.Remove(veh); } catch { /* 忽略 */ }
                    try
                    {
                        if (DeckOpsElevatorMulti.SlotCount(deck, el) > 1 && el._vehicleLaunched)
                            el._vehicleLaunched = false;
                    }
                    catch { /* 忽略 */ }
                }

                e.Phase = DeckOpsPhase.OnElevator;
                e.CurrentZone = DeckOpsRole.Elevator;
                e.CurrentSection = el != null ? el._sectionName : e.ElevatorTargetSection;
                e.CurrentSpotFeatures = DeckOpsFeature.None;
                e.WingsFolded = true;
                e.HoldingNow = true;
                e.TargetZone = DeckOpsRole.None;
                e.TargetSection = "";
                e.LoadoutSelectable = false;

                FlightDeckOpsDebug.Info("FlightDeckOps: " + e.DisplayName + " 已上梯就位 "
                    + e.CurrentSection + " 第 " + (e.ElevatorSlot + 1) + " 位（mod 关门/升平台），转升降机待命");
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: OnArrivedAtSlot 异常: " + ex);
            }
        }

        /// <summary>
        /// 本梯还有没有别的飞机要来（＝平台先别关/别升）。
        /// 判据：① 本梯还有空闲存放位；且 ② 有已出库的飞机正开向本梯（`MovingToSlot`/`Hangar` 且目标段＝本梯），
        /// 或 ③ 甲板上还有没派完的订单（`PendingLaunchTask.LaunchCount &gt; 0` —— 一架一架发，第二架还没生成时
        /// 只有这条能看出来）。
        /// </summary>
        private static bool MoreRidersComing(FlightDeck deck, Elevator el)
        {
            if (deck == null || el == null) return false;
            try
            {
                // ⚠ 这里以前用的是 `FreeSlotCount <= 0`（"位置满了"）—— 那是**已分配**的位子数，
                // 而第二架一生成就把第 2 位**预约**了、人还在路上 → 平台误以为"满了、没人要来了"，
                // 第一架一到就关门升起，第二架被留在机库（用户 2026-10-10 报"第二架没跟着一起上来"）。
                // 正解：数**实际在位**的架数（`OccupantsOf`），只有真坐满才算没人要来。
                // ⚠ **不能拿 `OccupantsOf` 当"已坐几架"**（用户 2026-10-13 报"新逻辑的升降机没有等第二架"）：
                //   那个 `Occupant` 字典是在**分配位子**那一刻就登记的（见 `TryAssign`），飞机还在滑过来
                //   ⇒ 分发表把两个位子都提前占上后，第一架一到位就被判"满了"、直接关门升起，第二架白等。
                //   正解：数**真正坐上位**的（`SeatedOnElevator` 且当前段＝本梯；离梯时那个标记会被清掉）。
                int seated = 0;
                int slots = DeckOpsElevatorMulti.SlotCount(deck, el);
                try
                {
                    var listSeat = FlightDeckOpsRuntime.Snapshot();
                    for (int i = 0; i < listSeat.Count; i++)
                    {
                        var a = listSeat[i];
                        if (a == null || a.Deck != deck || !a.SeatedOnElevator) continue;
                        if (string.Equals(a.CurrentSection, el._sectionName, StringComparison.OrdinalIgnoreCase)) seated++;
                    }
                }
                catch { /* 忽略 */ }
                if (slots > 0 && seated >= slots) return false;

                var list = FlightDeckOpsRuntime.Snapshot();
                for (int i = 0; i < list.Count; i++)
                {
                    var a = list[i];
                    if (a == null || a.Deck != deck) continue;
                    if (a.Phase != DeckOpsPhase.MovingToSlot && a.Phase != DeckOpsPhase.Hangar) continue;
                    if (string.Equals(a.ElevatorTargetSection, el._sectionName, StringComparison.OrdinalIgnoreCase))
                        return true;
                }

                // ★ **升降机队列只认"点过出库"的**（用户 2026-10-12："只有机库整备后点击出库，才进入升降机
                //   排队队列；整备与整备完成都不占据升降机队列"）。
                //   唯一来源＝mod 自己的出库调度那一单（`HasMoreFor`；订单是"点出库"那一刻才建出来的）。
                if (DeckOpsLaunchScheduler.HasMoreFor(deck, el)) return true;

                // ⚠ **原来这里还有一条兜底**："甲板上还有任何 `PendingLaunchTask.LaunchCount > 0` 就算有人要来"。
                //   那是"mod 没接管出库时"给原版 pending 任务留的；现在本 mod 已**完全接管出库**
                //   （原版 pending 的生成被 `DeckOpsLaunch_BlockVanillaSpawnPatch` 拦掉，只会被作废），
                //   这条兜底只会把**机库的「整备单」**（它本身就是 PendingLaunchTask，整备中/待命时
                //   `LaunchCount > 0`）误当成"要来的人" ⇒ 只要舰上还有没发出去的整备单，
                //   升降机就永远不肯升起（用户报"一架整备好、一架还在整备时点出库会等还在整备的飞机"）。
                //   故**整条去掉**：升降机等的只有"真按过出库、还没接完的架次"。
            }
            catch (Exception ex)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: MoreRidersComing 异常（当作没有）：" + ex.Message);
            }
            return false;
        }

        /// <summary>
        /// 补齐原版 `EmbarkElevator.IsFinished` 的三个条件
        /// （`_waypoints.Count == 0 && _ridePositionReached && |_angleDelta| &lt; 1`）——
        /// 位置是我们自己摆的，所以直接置位，不等原版 `MoveToRidePosition` 慢慢挪。
        /// </summary>
        private static void MarkEmbarkDone(Taxi taxi)
        {
            if (taxi == null) return;
            try { if (taxi._waypoints != null) taxi._waypoints.Clear(); } catch { /* 忽略 */ }
            if (taxi is EmbarkElevator)
            {
                FieldRef.Set(taxi, "_ridePositionReached", true);
                FieldRef.Set(taxi, "_angleDelta", 0f);
            }
        }

        // ------------------------------------------------------------------
        //  存放位几何（与 EmbarkElevator.onEnter 同一套算法）
        // ------------------------------------------------------------------

        /// <summary>上梯目标航点：存放位 + 机型甲板偏移（原版 `_offset + (0,0,0.012)`）。</summary>
        public static Vector3 RideWaypoint(Elevator el, VehicleTypeOnBoard vt, Vector3 slot)
        {
            if (el == null) return slot;
            Vector3 off = vt != null ? vt._offset : Vector3.zero;
            return slot + Quaternion.Euler(0f, el._spawnRotation, 0f) * (off + new Vector3(0f, 0f, 0.012f));
        }

        /// <summary>
        /// 把飞机**摆正**在存放位上（位置 + 机腹俯仰 + 上梯朝向）。
        /// 配方与 `EmbarkElevator.onEnter` 一致：`localPosition = 航点 − rot·GroundPivot`。
        /// </summary>
        public static void SeatOnSlot(ObjectBase veh, Elevator el, Vector3 slot, VehicleTypeOnBoard vt)
        {
            if (veh == null || el == null) return;
            try
            {
                // ⚠ **本函数写的是"舰体本地"坐标**（`RideLocalPosition` 那套就是舰体系）⇒
                //   调用前父级必须是**舰本体**。要是这架还挂在**升降机平台**上（比如"已在梯上、就地换位"
                //   那条路），直接写就等于把舰体本地坐标当成平台本地坐标 ⇒ 整体偏一个平台原点
                //   （用户 2026-10-11 报："点转移到已被占用的第二点时，飞机会向后瞬移"）。
                //   这里统一兜一层：不是舰本体就先摘回来（`worldPositionStays`，位置不跳），再来摆。
                try
                {
                    var deckT = (el._flightDeck != null && el._flightDeck._baseObject != null)
                                ? el._flightDeck._baseObject.transform : null;
                    if (deckT != null && veh.transform.parent != deckT) veh.transform.SetParent(deckT, true);
                }
                catch { /* 忽略 */ }

                float heading = RideRotation(el, veh);
                Vector3 ride = RideWaypoint(el, vt, slot);
                veh.transform.localPosition = RideLocalPosition(el, veh, ride);
                veh.transform.localEulerAngles = new Vector3(
                    veh._groundedPitchAngle,
                    heading,
                    veh.transform.localEulerAngles.z);

                // 诊断（用户 2026-10-11："他们重合在一个点上"）：把**入参 slot / 摆位目标 / 实际落点**
                // 都打出来，一眼能看出是不是两架拿到了同一个坐标。
                FlightDeckOpsDebug.Diag("FlightDeckOps: [摆位] " + (veh.getUIDAndName() ?? "?")
                    + " @ " + (el._sectionName ?? "升降机")
                    + " 传入slot=" + slot.ToString("0.####")
                    + " 摆位目标=" + ride.ToString("0.####")
                    + " 实际local=" + veh.transform.localPosition.ToString("0.####"));

                // 记下"这个位置该锁的朝向"：之后 Hold() 每帧按回去，
                // 免得物理层那条偏航链把飞机拧向别处（用户报"没有限制朝向"）。
                DeckOpsMove.LockHeadingTo(veh, heading);
                // 上面那句把 `_groundedPitchAngle` 写进了 **root**；而飞机可能已经带着
                // "甲板上补过的那份地面仰角"（`DeckOpsMove.SettleGroundPitch` 写在**子模型**上）
                // ⇒ 不消掉就会叠成两倍（飞机在梯上翘成 −10°）。这里立刻按"总角＝目标"收一次。
                DeckOpsMove.SettleGroundPitch(veh);
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 摆位异常: " + e.Message); }
        }

        /// <summary>上梯后飞机 `transform.localPosition` 的目标（原版再扣掉 ground pivot）。</summary>
        public static Vector3 RideLocalPosition(Elevator el, ObjectBase veh, Vector3 waypoint)
        {
            if (el == null) return waypoint;
            Vector3 pivot = (veh != null && veh._obp != null) ? veh._obp._onGroundPivot : Vector3.zero;
            return waypoint - Quaternion.Euler(0f, el._spawnRotation, 0f) * pivot;
        }

        /// <summary>取这台升降机的上梯朝向（原版 `Elevator.GetRideRotation`）。</summary>
        public static float RideRotation(Elevator el, ObjectBase veh)
        {
            if (el == null) return 0f;
            try { return el.GetRideRotation(veh); } catch { return el._spawnRotation; }
        }

        /// <summary>按段名找升降机。</summary>
        public static Elevator Find(FlightDeck deck, string section)
        {
            if (deck == null || deck._elevators == null || string.IsNullOrEmpty(section)) return null;
            for (int i = 0; i < deck._elevators.Count; i++)
            {
                var el = deck._elevators[i];
                if (el != null && string.Equals(el._sectionName, section, StringComparison.OrdinalIgnoreCase)) return el;
            }
            return null;
        }

        /// <summary>
        /// 把飞机**挂到升降机平台上**（照原版 `EmbarkElevator.onExit`）——
        /// 于是平台升降时飞机跟着走。多架同梯时两架都会随动。
        /// </summary>
        public static void Attach(ObjectBase veh, Elevator el)
        {
            if (veh == null || el == null || el._transform == null) return;
            // 诊断（用户 2026-10-11："回收时跟着机库走的，但是出库不跟"）：挂平台这一步到底跑没跑、
            // 挂的是哪台梯，一看日志就知道。
            FlightDeckOpsDebug.Diag("FlightDeckOps: [挂平台] " + (veh.getUIDAndName() ?? "?")
                + " → " + (el._sectionName ?? "升降机") + "（父级=" + (el._transform != null ? el._transform.name : "null") + "）");
            try { veh.transform.SetParent(el._transform, true); }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 挂平台异常: " + e.Message); }
        }

        /// <summary>把飞机从平台上摘下来（挂回母舰本体），否则滑行时坐标是在平台系里算的。</summary>
        public static void Detach(ObjectBase veh, FlightDeck deck)
        {
            if (veh == null || deck == null || deck._baseObject == null) return;
            try
            {
                var baseT = deck._baseObject.transform;
                if (veh.transform.parent != baseT) veh.transform.SetParent(baseT, true);
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 摘平台异常: " + e.Message); }
        }
    }

    /// <summary>
    /// **把原版那几个"升降机操作"状态对 mod 管的飞机降级为 no-op**。
    ///
    /// 覆盖到 `PlayCodeAnimations.onEnter`，是因为 `RaiseElevator / LowerElevator /
    /// OpenHangarDoors / CloseHangarDoors` 都 override 了 onEnter 但最后会 `base.onEnter()`
    /// （播动画那一步），而 `PreFlightAnim` 虽然也继承它却**没有**调 base，所以起飞前动画不受影响。
    ///
    /// 做法：Prefix 里置 `_interrupt = true` 并 return false ——
    ///   · `IsFinished` 立刻为真（`_interrupt` 短路），状态机照常往下走，不会卡住；
    ///   · 不播动画；
    ///   · 各 override 的 onExit 见 `_interrupt` 为真也不会去翻 `_isLowered` / `_hangarOpen`
    ///     —— 那两个标志位现在由 <see cref="DeckOpsElevatorOps"/> 负责。
    /// </summary>
    [HarmonyPatch(typeof(PlayCodeAnimations), nameof(PlayCodeAnimations.onEnter))]
    internal static class DeckOpsElevatorStateSuppressPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(PlayCodeAnimations __instance)
        {
            try
            {
                var task = __instance._flightDeckTask;
                if (task == null) return true;
                if (!DeckOpsRegistry.IsEnabled(task._flightDeck)) return true;

                var veh = task.Vehicle;
                if (veh == null) return true;
                if (!FlightDeckOpsRuntime.TryGet(veh, out var entry) || entry == null) return true;

                __instance._interrupt = true;
                FlightDeckOpsDebug.Diag("FlightDeckOps: " + entry.DisplayName + " 跳过一个原版升降机/舱门状态（"
                    + __instance.GetType().Name + "）—— 改由 mod 执行");
                return false;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: 状态降级 Prefix 异常（放行）: " + e);
                return true;
            }
        }
    }

    /// <summary>
    /// 兜底路径的收尾：**存放位满了、交回原版单架流程**的那架，由原版 Embark 把它带到
    /// `RidePosition`（mod 已把平台下放好）→ 原版 `onExit` 会把它挂到平台上 ——
    /// 这里补上 mod 的"关舱门 + 升起平台"。
    ///
    /// 正常路径不走这里：正常路径在 `OnArrivedAtSlot` 里就已经 `EndEmbark` 过了。
    /// </summary>
    [HarmonyPatch(typeof(EmbarkElevator), nameof(EmbarkElevator.onExit))]
    internal static class DeckOpsEmbarkFallbackExitPatch
    {
        [HarmonyPostfix]
        private static void Postfix(EmbarkElevator __instance)
        {
            try
            {
                var task = __instance._flightDeckTask;
                if (task == null || !(task is LaunchTask)) return;
                var veh = __instance._airVehicle;
                if (veh == null) return;
                if (!FlightDeckOpsRuntime.TryGet(veh, out var entry) || entry == null) return;
                if (!entry.VanillaFallback) return;
                DeckOpsElevatorOps.EndEmbark(task._elevator);
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: Embark onExit 兜底异常: " + e);
            }
        }
    }

    /// <summary>
    /// **接管上梯这一程**：`EmbarkElevator.onFixedUpdate` 由 mod 驱动，不再走原版
    /// `MoveToRidePosition()`（否则两边抢方向盘）。
    ///
    /// 原版 `onFixedUpdate` 只有在 `_waypoints.Count > 0` 时才会 `base.onFixedUpdate()`
    /// —— 也就是调 `Taxi.onFixedUpdate`（mod 的接管入口在那边）。这里整段拦下，
    /// 直接把驱动交给 `DeckOpsMove`。
    ///
    /// ⚠ `onEnter` **不能**拦：它负责建出租车物理模型（`SetTaxiPhysicsModel`），
    /// 位置由 <see cref="DeckOpsElevatorMulti"/> 的 Postfix 改成"自己的存放位"。
    /// </summary>
    [HarmonyPatch(typeof(EmbarkElevator), nameof(EmbarkElevator.onFixedUpdate))]
    internal static class DeckOpsEmbarkDrivePatch
    {
        [HarmonyPrefix]
        private static bool Prefix(EmbarkElevator __instance)
        {
            try
            {
                var task = __instance._flightDeckTask;
                if (task == null) return true;
                if (!(task is LaunchTask)) return true;                  // 回收链的 Embark 由 DeckOpsLanding 处理
                if (!DeckOpsRegistry.IsEnabled(task._flightDeck)) return true;

                var veh = __instance._airVehicle;
                if (veh == null) return true;
                if (!FlightDeckOpsRuntime.TryGet(veh, out var entry) || entry == null) return true;
                if (entry.Phase == DeckOpsPhase.Launching) return true;   // 已交还原版
                if (entry.VanillaFallback) return true;                   // 位满 → 交回原版单架流程

                // 安全网：正常流程在 Spawn 那一刻就把 Phase 设成 MovingToSlot 了，
                // 所以"在 EmbarkElevator 里还是 Hangar"只可能是异常/局内读档的恢复路径。
                // 这种飞机 mod 没有它的路线，钉住它就等于卡死 —— 交回原版单架流程，
                // 但平台仍由 mod 下放（否则原版会把它开到平台在上位的坐标、扎进船体）。
                if (entry.Phase == DeckOpsPhase.Hangar)
                {
                    entry.VanillaFallback = true;
                    DeckOpsElevatorOps.BeginEmbark(task._elevator, veh);
                    FlightDeckOpsDebug.Warn("FlightDeckOps: " + entry.DisplayName
                        + " 处于 Hangar 相位就进了上梯状态（异常/读档恢复）→ 交回原版单架流程");
                    return true;
                }

                // 平台还没下到位/舱门没开 → 先钉住，等 DeckOpsElevatorOps 报就绪
                var el = task._elevator;
                if (entry.Phase == DeckOpsPhase.MovingToSlot && !DeckOpsElevatorOps.CanBoard(el))
                {
                    DeckOpsMove.Hold(__instance, entry);      // 等平台下放的这段时间也得锁朝向
                    return false;
                }

                DeckOpsMove.Tick(__instance, entry);
                return false;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: Embark 驱动 Prefix 异常（放行本级）: " + e);
                return true;
            }
        }
    }
}
