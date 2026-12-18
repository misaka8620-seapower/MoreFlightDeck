using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>甲板上受本 mod 接管的这架飞机，处于哪个阶段。</summary>
    internal enum DeckOpsPhase
    {
        /// <summary>机库中（订单已下、还没升上来）。</summary>
        Hangar = 0,
        /// <summary>已升到甲板，停在升降机上待命（等玩家指派）。</summary>
        OnElevator = 1,
        /// <summary>正沿 mod 规划的路径前往某个作业区。</summary>
        MovingToZone = 2,
        /// <summary>停在加油区。</summary>
        AtFueling = 3,
        /// <summary>停在整备区。</summary>
        AtRearming = 4,
        /// <summary>停在仅存放区。</summary>
        AtParking = 5,
        /// <summary>正前往起飞位（mod 驱动，到点后交还原版起飞链）。</summary>
        MovingToLaunch = 6,
        /// <summary>已交还原版，等待弹射/滑跑起飞。</summary>
        Launching = 7,
        /// <summary>已升空（脱离甲板管理）。</summary>
        Airborne = 8,
        /// <summary>降落后停在存放位，处于不可操作锁定中。</summary>
        PostLanding = 9,
        /// <summary>正被回收进机库（升降机下行）。</summary>
        Recalling = 10,
        /// <summary>已生成在机库，正由 mod 自己开往升降机的存放位（上梯）。</summary>
        MovingToSlot = 11,
        /// <summary>已返航，正由 mod 接管进场航线并着舰（原版 ReturnTask 链已被拦下）。</summary>
        Approaching = 12,
        /// <summary>正滑往**起飞待位点**（起飞位不够时，排队的飞机先去待位点等）。</summary>
        MovingToLaunchHold = 13,
        /// <summary>停在**起飞待位点**，等绑定的起飞位空出来后进入。</summary>
        AtLaunchHold = 14,
        /// <summary>**停在起飞位上待命**（`AutoLaunchOnArrival=0` 时）：等玩家按「起飞」才交还原版起飞链。</summary>
        AtLaunchReady = 15,
    }

    /// <summary>mod 接管降落时的子阶段（返航 → 下滑 → 拉平触舰 → 滑跑停稳）。</summary>
    internal enum DeckOpsApproachStage
    {
        /// <summary>返航：让飞机自己飞向本舰（照抄原版 ReturnToBase 的航点做法）。</summary>
        Return = 0,
        /// <summary>排队区：没有空闲降落位/升降机时，在等待航线上盘旋等（照原版 `HoldingPattern`）。</summary>
        Holding = 5,
        /// <summary>沿进场航线飞（读该舰 ini 的 CircuitWaypoints；没写才回退 mod 直线下滑）。</summary>
        Glide = 1,
        /// <summary>原版 CircuitWaypoints 飞完 → 走原版 `Approach.CreateWaypoints` 的 3.5° 短下滑。</summary>
        Final = 2,
        /// <summary>航点走完，直接追踪降落点（照抄原版 Approach.onUpdate）。</summary>
        Float = 3,
        /// <summary>已触舰，滑跑减速（照抄原版 Rollout）。</summary>
        Rollout = 4,
        /// <summary>
        /// **直升机专用落地**（照抄原版 `HelicopterLanding`）：不走滑跑 ——
        /// 直接把机体从当前位置**按 10 节匀速挪到降落点**（同时把姿态拨回水平/降落点朝向），
        /// 到位后 `setTaxiPositionAndRotation` + **关车**（`stopRotors`），
        /// 旋翼停稳 → 开座舱盖 + 折机翼，15 s 后收尾。
        /// 用户 2026-10-11："直升机降落不对，这个也抄原版的"。
        /// </summary>
        HeloLand = 6,
    }

    /// <summary>分区点上正在做的那件事（**加油与整备互斥，同一时刻只做一件**）。</summary>
    internal enum DeckOpsSpotJob { None = 0, Fuel = 1, Service = 2 }

    /// <summary>一架甲板作业飞机的运行时状态。</summary>
    internal sealed class DeckOpsAircraft
    {
        public ObjectBase Vehicle;
        public FlightDeck Deck;
        public VehicleTypeOnBoard VehicleType;
        public string AircraftIniName = "";
        public string DisplayName = "";

        public DeckOpsPhase Phase = DeckOpsPhase.Hangar;

        // ---- 位置 ----
        /// <summary>当前停靠所在区角色（OnElevator / At* 时有意义）。</summary>
        public DeckOpsRole CurrentZone = DeckOpsRole.None;
        /// <summary>当前停靠点段名（升降机段名或 TaxiPointN）。</summary>
        public string CurrentSection = "";
        /// <summary>当前停机位的功能位标（可组合：停机/加油/整备）；升降机待命是特例。</summary>
        /// <summary>当前正在做的作业（玩家下了哪条令就是哪件；None＝按位子/相位推）。</summary>
        public DeckOpsSpotJob Job = DeckOpsSpotJob.None;
        public DeckOpsFeature CurrentSpotFeatures = DeckOpsFeature.None;
        /// <summary>目标停机位的功能位标（在途时用）。</summary>
        public DeckOpsFeature TargetSpotFeatures = DeckOpsFeature.None;
        /// <summary>在途目标区角色 / 段名。</summary>
        public DeckOpsRole TargetZone = DeckOpsRole.None;
        public string TargetSection = "";

        // ---- 起飞位待命（`AutoLaunchOnArrival=0`）----
        /// <summary>停在起飞位待命时手里的原版 Taxi 状态（玩家按「起飞」时交还给它）。</summary>
        public Taxi LaunchTaxi;
        /// <summary>停在起飞位待命时手里的原版甲板任务（同上）。</summary>
        public FlightDeckTask LaunchTask;
        /// <summary>停在哪个起飞位待命（段名；离开待命时据此释放占位）。</summary>
        public string LaunchReadySection = "";
        /// <summary>交还原版起飞时所用的起飞位段名（`Launching` 卡住时看门狗据此重新贴正）。</summary>
        public string LastLaunchPointSection = "";
        /// <summary>起飞诊断节流：每 3 游戏秒打一条状态快照（排查"到起飞位停不稳"）。</summary>
        public int LaunchDiagBucket;

        /// <summary>
        /// **回收指令下达时还在滑向升降机** → 记下那台梯的段名，等它到梯就位后**自动接着回收**
        /// （用户 2026-10-17："升降机在回收两架飞机时，返回机库的数量会少一架"——以前只带走
        /// 已经停稳的那一架，还在路上的那架到梯后就永远留在平台上，数量自然少一架）。
        /// 玩家中途改派别的目的地时会被 `AssignToSection`/`SendToElevator` 清掉。
        /// </summary>
        public string RecallOnArrivalSection = "";

        // ---- mod 自管路径 ----
        /// <summary>待走的本地路径点（舰体坐标系，与 Taxi._waypoints 同系）。</summary>
        public readonly List<Vector3> Route = new List<Vector3>();
        public int RouteIndex;

        // ---- 「停止 / 倒车回出发点」（2026-10-13 用户："甲板上滑行的飞机能停止与倒车回出发点"）----
        /// <summary>玩家按了「停止」：**就地钉住**，路线留着，按「继续」接着走。</summary>
        public bool TaxiPaused;
        /// <summary>
        /// **离开位置的时间**（游戏时间 `GameTime.missionElapsedTime`，秒）—— "开动那一刻 / 按继续那一刻"记下。
        /// 「暂停」要等离开位置满 <see cref="DeckOpsMove.PauseArmSeconds"/> 才给按（用户 2026-10-16：
        /// "为路点暂停功能加上离开位置后 2s 游戏时间才能暂停"，**按钮直接置灰**）。
        /// </summary>
        public double TaxiLeaveTime;
        /// <summary>
        /// 「倒车回出发点」**当前这一段**已经磨了多久（游戏秒）。倒车是"尾巴朝目标"那套自驾，
        /// 目标点落进机身底下时它会绕着点画圈 ⇒ 超过 20 s 就丢掉这个点走下一段（见 `ReverseStep`）。
        /// </summary>
        public float ReverseLegTime;
        /// <summary>正在**倒车回出发点**（沿 <see cref="Trail"/> 原路倒着退回去）。</summary>
        public bool TaxiReversing;
        /// <summary>倒车这个"高度异常"诊断打过没有（每次倒车只报一次，免得刷屏）。</summary>
        public bool ReverseYLogged;
        /// <summary>本趟滑行的出发点（舰体本地坐标，开动那一刻的所在位置）。</summary>
        public Vector3 TaxiOrigin;
        /// <summary>出发时**在哪个点/哪个区/什么相位/位子什么功能** —— 退回出发点后要把这套账原样还原，
        /// 否则玩家再下指令会因为"找不到当前所在点"被拒。</summary>
        public string TaxiOriginSection = "";
        public DeckOpsRole TaxiOriginZone = DeckOpsRole.None;
        public DeckOpsPhase TaxiOriginPhase = DeckOpsPhase.Hangar;
        public DeckOpsFeature TaxiOriginFeatures = DeckOpsFeature.None;
        /// <summary>上一帧的相位（判"刚从停着变成开动" ⇒ 记出发点）。</summary>
        public DeckOpsPhase LastTickPhase = DeckOpsPhase.Hangar;
        /// <summary>停着的时候最后一帧的所在点/区/位子功能（开动那一刻 `CurrentSection` 已经被清空，
        /// 出发点的段名只能靠它记）。</summary>
        public string IdleSection = "";
        public DeckOpsRole IdleZone = DeckOpsRole.None;
        public DeckOpsFeature IdleFeatures = DeckOpsFeature.None;
        /// <summary>本趟**已经开过的点**（含出发点），倒车按它原路退回。</summary>
        public readonly List<Vector3> Trail = new List<Vector3>();

        // ---- 分区点停位（朝向 + 前方推出/回收点）----
        /// <summary>
        /// 停位时应锁住的**绝对朝向**（度，舰体本地 Y）。NaN = 不锁。
        /// 为什么需要：`GroundTaxiPhysics` 的偏航是每帧按 `YawError` 积分出来的，
        /// `holdPosition` 只锁速度、锁不住朝向 —— 不按回去，停在位子上的飞机会被物理层慢慢拧走。
        /// </summary>
        public float SeatHeading = float.NaN;
        /// <summary>
        /// 停位/停机时**锁住俯仰与横滚**（度，舰体本地 X / Z；NaN = 不锁）。
        ///
        /// 为什么连这两个也要锁（用户 2026-10-14："倍速过高时停机位飞机会在甲板上翻跟斗"）：
        /// 甲板在舰体系里是平的，正常就该 ≈ 0；而高倍速下 `GameTime.fixedDeltaTime` 被线性放大
        /// （`GameTime.cs:372-378`），任何"用放大后的 dt 做一步比例收敛"的环都会越界振荡。
        /// 主要那条已经由 `DeckOpsTaxiPitchLoopPatch` 掐掉（原版 `Taxi.onUpdate` 的子模型俯仰环，
        /// 用 `GameTime.deltaTime`，比 fixedDeltaTime 还大 10 倍 ⇒ 约 480 倍速就发散）；
        /// 这两个字段是**兜底**：万一还有漏网的帧把 root 拧歪，`Hold` 每帧按回来。
        /// </summary>
        public float SeatPitch = float.NaN;
        public float SeatRoll = float.NaN;
        /// <summary>目标是带推出点的分区点：先滑到前方推出点，再倒车进位。</summary>
        public bool DockActive;
        /// <summary>推出/回收点的坐标（到它附近就原地掉头 —— 不依赖路线末点）。</summary>
        public Vector3 DockPushOut;
        /// <summary>正在推出点**原地掉头**（转到位才开始倒车）。</summary>
        public bool Turning;
        /// <summary>
        /// 转完这一下之后干吗：true = **倒车进位**（推出点流程）；false = **转向完成后停住**
        /// （起飞待位点用，用户 2026-10-17："到达待位点应该像推出点一样转向而不是瞬间到位"）。
        /// </summary>
        public bool DockAfterTurn = true;
        /// <summary>"停下→掉头"之间那点停顿（秒）。</summary>
        public float TurnHold;
        /// <summary>掉头方向（+1/-1，开始时定一次；0 = 未定）。</summary>
        public float TurnDir;
        /// <summary>卡住看门狗：当前位置 / 已停滞秒数。</summary>
        public Vector3 MoveWatchPos;
        public float StuckTime;
        /// <summary>正在倒车进位那一段。</summary>
        public bool Docking;
        /// <summary>停位点（舰体本地）。</summary>
        public Vector3 DockSpot;
        /// <summary>停位朝向（度，舰体本地）。</summary>
        public float DockRotation;

        // ---- 开往升降机存放位（回收前就位）----
        /// <summary>目标升降机段名（"" = 不是去升降机）。</summary>
        public string ElevatorTargetSection = "";
        /// <summary>目标存放位序号（0 = 第 1 位）。</summary>
        public int ElevatorSlot = -1;
        /// <summary>该存放位的甲板层世界（舰体本地）坐标。</summary>
        public Vector3 ElevatorSlotPos;
        /// <summary>
        /// 这架**真的摆到存放位上**了吗（`DeckOpsElevatorOps.OnArrivedAtSlot` 里置真）。
        ///
        /// ⚠ 腾位子（`DeckOpsMove.ReleaseSlotWhenDeparted`）必须以它为闸门：生成点在机库里，
        /// 离存放位本来就有好几米 —— 只看"离开停放位 4 m"的话，**路线一开动就判成已离开**，
        /// 位子当场放掉，下一架于是分到**同一个点**：两架叠在一起（用户 2026-10-11："他们重合在一个点上"）、
        /// 后到的被前车顶在 2 m 外卡 25 s 才被看门狗强行摆位。
        /// </summary>
        public bool SeatedOnElevator;

        /// <summary>
        /// **指派已受理、但飞机还停在尚未升上甲板的升降机上** → 先冻结不上路（用户 2026-10-13：
        /// "到升降机上停住后就能指派并滑行了，应该能指派，但是要等到升降机上升的甲板上才开始滑行"）。
        ///
        /// 由 `DeckOpsMove.Tick` 每帧判定：在梯位上 + 平台还没回到甲板面 ⇒ 置真并冻结；
        /// 平台升到位（`DeckOpsElevatorOps.PlatformOnDeck`）那一刻清零，之后放行滑行。
        /// 用**锁存**而不是每帧重判：飞机刚开出平台那 20 m 里位子还没腾（`SeatedOnElevator` 仍为真），
        /// 若此刻平台又开始下一轮下放，每帧重判会把这架**已经开出半路的**飞机重新钉住。
        /// </summary>
        public bool AwaitingElevatorRise;
        /// <summary>在等哪台升降机升起（面板/诊断用）。</summary>
        public string AwaitingElevatorSection = "";
        /// <summary>
        /// 等平台升起已经等了多久（游戏秒）。兜底用：升降机停在"等后续飞机"那一档上一直没人来的话，
        /// 超过 60 s 就替它收尾（关舱门 + 升平台），别让板上这架**一直冻在机库里**（见 `DeckOpsMove.HeldOnElevator`）。
        /// </summary>
        public float AwaitingElevatorRiseTime;

        // ---- 挂载 ----
        /// <summary>玩家选定的挂载下标，-1 = 还没选。</summary>
        public int LoadoutIndex = -1;
        /// <summary>玩家选定的挂载名。</summary>
        public string LoadoutName = "";
        /// <summary>当前实体**实际装配**的挂载名（出库时是 Empty）。</summary>
        public string InstalledLoadoutName = "";
        /// <summary>下单时用的挂载下标（原版在这一刻就扣了甲板弹药）。</summary>
        public int PlannedLoadoutIndex = -1;
        public string PlannedLoadoutName = "";
        public bool AmmoReconciled;
        /// <summary>
        /// 这架**当前记在甲板弹药账上**的那套挂载（null = 空机/没记账）。
        /// 每次换装用它做"退旧的、扣新的"（见 `DeckOpsRearm.ReconcileAmmo`）；
        /// 第一次用的是 `PlannedLoadoutIndex` 指的那套（下单时原版就扣过了）。
        /// </summary>
        public Loadout AmmoPaidLoadout;
        /// <summary>「弹药不够、先不开工」的日志只打一次。</summary>
        public bool AmmoBlockedLogged;
        /// <summary>「开进降落区被拦停」的日志只打一次（等放行后清掉）。</summary>
        public bool LandingHoldLogged;
        /// <summary>复飞后要把机头相对仰角从 `_landingPitch` 收敛回 0（用户 2026-10-11："复飞应该恢复降落航线的速度与仰角"）。</summary>
        public bool RestorePitch;
        /// <summary>是否符合"可以选挂载"的窗口（停在整备区 / 前往整备区途中）。</summary>
        public bool LoadoutSelectable;
        /// <summary>
        /// **这轮整备开始时展过翼没有** —— 决定整备完成那一刻要不要放**折翼动画**
        /// （用户 2026-10-13："整备完成后，仅有需要折叠的飞机（在整备开始时就判定了）需要执行回收机翼动画"）。
        /// 开始就没展的（机型硬点无父级、直升机）完成时也不折。
        /// </summary>
        public bool WingsExtendedForService;

        // ---- 整备 ----
        public float ServiceElapsed;
        public float ServiceDuration;
        public bool LoadoutApplied;
        /// <summary>整备到 50% 时"挂载已经就地换好了"（用户 2026-10-15：换挂载＝50%，但**整备完成**要等时间走完）。
        /// 只是防"重复换一次"的标记，不代表整备结束 —— 结束看 <see cref="LoadoutApplied"/>。</summary>
        public bool LoadoutSwapped;
        /// <summary>正在整备的挂载名（用于面板显示与防重复触发）。</summary>
        public string ServicingLoadoutName = "";
        /// <summary>"因整备互斥被挡"的日志只打一次的标记。</summary>
        public bool ServiceBlockedLogged;

        // **同挂载补弹**（用户 2026-10-18："需要能够整备与当前相同的挂载，按回收的弹药点数之比折算整备时间"）：
        // 本机回到甲板后，玩家再选**同一套挂载**＝只补打掉的弹药。
        /// <summary>这轮要补的**弹药点数**（＝满挂载点数 − 机上剩余点数，按弹种点数逐项算）。</summary>
        public float TopUpPoints;
        /// <summary>补弹比例 0..1（按弹药点数之比）；换挂载时不用（整套重来＝1）。</summary>
        public float TopUpFraction;
        /// <summary>补弹要扣的**专项弹药**（类别 → 件数）；没有就是 null。</summary>
        public Dictionary<string, int> TopUpAccountable;

        // ---- 加油 ----
        public float FuelElapsed;
        public float FuelDuration;
        /// <summary>本机加油流量覆盖（kg/s）；&lt;0 表示用 cfg 默认。</summary>
        public float FuelRateOverride = -1f;
        /// <summary>本机整备/加油目标是否为"加满至 100%"。</summary>
        public bool FuelToFull = true;

        // ---- 锁定 ----
        /// <summary>降落后不可操作剩余秒数。</summary>
        public float LockdownRemaining;

        // ---- 触舰判定的上一步采样（对高倍速的粗固定步长鲁棒，见 DeckOpsApproach.TickFloat）----
        /// <summary>上一帧机腹枢轴的世界位置；`HasLastBelly=false` 表示还没采过样。</summary>
        public Vector3 LastBelly;
        /// <summary>上一帧机腹采样是否有效（进入拉平阶段时清零）。</summary>
        public bool HasLastBelly;

        /// <summary>本机是刚降落的（到位后要进入降落后锁定，而不是普通停放）。</summary>
        public bool JustLanded;

        /// <summary>
        /// **降落后停在跑道上、还没被派活**的标记（用户 2026-10-11："为降落后没动的飞机加一个标记，
        /// 指定点后消去，判定就看有没有这个标记的飞机在甲板上"）。
        /// 置真：`ToPostLanding` / `DetachFromRecovery`（着舰停稳）；置假：**被指定点位时**
        /// （`ReleaseLandingHold`，所有派活路径都经过它）+ 回收进机库。
        /// 复飞判定（`RunwayBusy`）就只看它 —— 不用相位、不用位置。
        /// </summary>
        public bool ParkedOnRunway;

        /// <summary>
        /// **正在等"换回原版起飞任务"**（`DeckOpsZones.EnsureVanillaLaunchTask` 排的队，
        /// 真正替换在 `DeckOpsZones.TickLaunchSwaps`）。
        /// 换任务不能在 `Taxi.onFixedUpdate` 里当场做（会让原版 `FlightDeck.OnFixedUpdate` 抛
        /// "Collection was modified" —— 用户 2026-10-15 的崩溃），所以延后一帧；
        /// 而这一帧里 `DeckOpsLanding.HandleTaxi` 看到任务还是 `RecoveryTask` + `ClearRunway` 的话，
        /// 会把它当"降落收尾"**拉回 `PostLanding`**（用户 2026-10-15："到了起飞位又不起飞了"）。
        /// 这个标记就是让那一步**先别摘链、原地钉住**，等下一帧换完任务再交还原版。
        /// </summary>
        public bool AwaitingLaunchSwap;

        /// <summary>
        /// 本机是**随编队一起被接管**的僚机（`TryTakeOverFormation`）。它**自己不带 RTB 指令**
        /// （原版里僚机由长机带飞），所以 `TickOne` 那条"接到新指令就中止"的判据**不能套在它身上** ——
        /// 否则 leader 抢到降落位后一 `Formation.Disband()`，僚机的 `FollowingFormation` 变假，
        /// 下一帧就被 mod 自己中止（用户 2026-10-11："编队没继承返回基地状态"）。
        /// </summary>
        public bool FormationWing;

        /// <summary>
        /// 这一趟甲板滑行已经**收起过起落架**了（开动时播一次 `Gear_Retract`，见 `DeckOpsMove.Advance`）。
        /// 进降落链放起落架时（`PlayApproachAnims`）复位，好让下一次被派活还能收。
        /// </summary>
        public bool DeckGearRetracted;

        /// <summary>
        /// **甲板图上闪烁提示**（用户 2026-10-11：整备完成 / 加油完成 / 降落后移交 之后
        /// "应该在甲板图上闪烁描边（0.5s 切换黑白），选中后停止"）。
        /// 由那几个完成点置真；地图把它画成黑白交替的描边，**玩家一选中这架就清掉**（见 `DeckOpsMapView.OnRender`）。
        /// </summary>
        public bool NeedsAttention;

        /// <summary>降落后**就地停在回收点待命**（用户 2026-10-10 改的降落流程）—— 被派走时才把原版回收点还给它。</summary>
        public bool LandedHold;

        /// <summary>
        /// **落舰时油量低于起飞门限**（用户 2026-10-13："当最低油量着舰后，仍然被降落锁定。
        /// 应该在加油高于 15% 后清除锁定状态"）—— 这种飞机落地后**加油到门限以上就立刻解除降落锁定**
        /// （不然它本来也派不出去，白等那 120s）。落舰时油就够的不置此位、照走正常锁定。
        /// </summary>
        public bool LandedLowFuel;

        /// <summary>回收倒计时（步骤6：升降机回收按钮按下后）。</summary>
        public float RecallTimer;

        /// <summary>
        /// **交还原版起飞后已过去多少秒**（`Phase == Launching` 期间累加）—— 用来给"起飞"这个显示状态
        /// 兜底：超过 `DeckOpsTuning.LaunchingMaxSeconds`（默认 50 s，日志实测那段约 48–50 s）原版还没清
        /// `_flightDeckState` 就按"已升空"收尾，免得面板一直显示"起飞"（用户 2026-10-16）。
        /// </summary>
        public float LaunchElapsed;

        /// <summary>回收时"已经切进机库滑行、正滑回出生位"那一段（照原版 `DisembarkElevator`）。</summary>
        public bool DeSpawnStarted;

        // ---- mod 接管降落（Phase == Approaching）----
        /// <summary>降落子阶段。</summary>
        public DeckOpsApproachStage ApproachStage = DeckOpsApproachStage.Return;
        /// <summary>本阶段已累计秒数（返航兜底重发航点、拉平超时都用它）。</summary>
        public float ApproachTimer;
        /// <summary>本趟降落的降落点段名（RecoveryPointN）。</summary>
        public string ApproachPointSection = "";
        /// <summary>本趟降落的目标升降机段名（ElevatorN）。</summary>
        public string ApproachElevatorSection = "";
        /// <summary>上一帧测到的剩余航点数（判断"航点走完"）。</summary>
        public int PrevWaypointCount = -1;
        /// <summary>
        /// 上一帧"当前正在飞的那个航点"的名字 —— 与 `PrevWaypointCount` 配合：
        /// 剩余航点数变少的**那一刻**，说明离世的那个就是它 ⇒ 记下"这个航点是何时被走完的"
        /// （用户 2026-10-13 的"同航点间隔 <20s 就打回排队区"判据要用）。空串 = 还没测到。
        /// </summary>
        public string LastWpName = "";
        /// <summary>本趟进场用的是原版 ini 的 CircuitWaypoints（true）还是 mod 的回退下滑道（false）。</summary>
        public bool ApproachVanillaRoute;
        /// <summary>主航线刚下发的游戏时间（判断航点是不是被玩家/其它系统"提前清掉"）。</summary>
        public double GlideIssuedAt;
        /// <summary>主航线计划航点数（&lt;3 时不启用"提前清空重发"保护）。</summary>
        public int GlidePointCount;
        /// <summary>本趟主航线因被提前清空而重发的次数（最多 2 次，防止死循环）。</summary>
        public int GlideReissues;
        /// <summary>排队区里已飞完的等待航线圈数（进排队区必飞满一圈才允许抢降落位）。</summary>
        public int HoldLaps;
        /// <summary>
        /// **下一次发等待航点时从第几个点起**（-1 = 从头，正常值）—— 用户 2026-10-13：
        /// "打回只返回到**排队区的倒数第二点**"：被航点间隔检查打回时置成 `Count-2`，
        /// 由 `ReissueHoldWaypoints` 用掉一次（切入近尾，飞完剩下那两点就能再抢位），随后复位 -1。
        /// </summary>
        public int HoldEntry = -1;
        /// <summary>本趟进排队区已累计秒数（飞圈计数与兜底超时都用它）。</summary>
        public float HoldElapsed;

        // ---- 直升机落地（照抄原版 `HelicopterLanding` 的那几个状态量）----
        /// <summary>已经挪到降落点、车也关了。</summary>
        public bool HeloLanded;
        /// <summary>当前挪动速度（节，原版 `_currentlandingSpeedKnots`，初值 5）。</summary>
        public float HeloCurSpeed = 5f;
        /// <summary>目标挪动速度（节，原版 `_landingSpeedKnots`，初值 10，贴近后降 5）。</summary>
        public float HeloTargetSpeedKnots = 10f;
        /// <summary>机体本地位置（原版 `_currentPosition`，逐帧 MoveTowards 到降落点）。</summary>
        public Vector3 HeloPos;
        /// <summary>降落点（已减掉 `_onGroundPivot.y`，原版 `_endPosition`）。</summary>
        public Vector3 HeloEndPos;
        /// <summary>已经注意到"旋翼停了"（原版 `_rotorsStopNoticed`）。</summary>
        public bool HeloRotorStopNoticed;
        /// <summary>旋翼停转的时刻（原版 `_rotorsStopTime`，停转后 15 s 收尾）。</summary>
        public double HeloRotorStopTime;

        // ---- 机翼 ----
        /// <summary>当前机翼是否处于折叠状态（mod 视角的记录）。</summary>
        public bool WingsFolded;

        // ---- 拦停 ----
        public bool HoldingNow;

        /// <summary>
        /// 升降机存放位已满 → 这架**交回原版单架流程**（原版 Embark 会把它拖到 `RidePosition`）。
        /// 面板一次下单多架时会出现；不这样兜底会把它钉死在生成点。
        /// </summary>
        public bool VanillaFallback;

        /// <summary>
        /// **滑行路线冲突等待**（2026-10-14）：我要开进去的下一个滑行点被别人占着 / 别人正要去时，
        /// 原地等它空出来的累计秒数；超过上限就放弃等待（防两台飞机互相等死）。
        /// </summary>
        public float TrafficWaitTime;
        /// <summary>这次等待是否已经打过日志（别每帧刷屏）。</summary>
        public bool TrafficWaitLogged;

        /// <summary>
        /// **AI 船专用**：这架是"着舰后被 mod 收回来进机库"的（＝走原版 `DeSpawn` 那一圈），
        /// 而不是"出库待放飞"的。升降机上两种都要自动下一步，靠它区分：
        /// 回收的 → 等停稳再 `RecallToHangar`；出库的 → 等停稳再 `AssignLaunch` 派去起飞位。
        /// </summary>
        public bool AiRecycling;

        /// <summary>
        /// **AI 船专用**：着舰后"在甲板上停够 `cfg.AiHangarDelay` 秒"的计时；
        /// 到点先转去升降机、到位再回收进机库（＝原版 AI 的"着舰→销毁回机库→冷却→回库存"那一圈）。
        /// </summary>
        public float AiHangarTimer;

        // ---- 就地补挂载用的快照（出库那一刻记下，整备时回滚/重算） ----
        /// <summary>出库时被 Empty 藏掉的子模型（补挂载时要放出来）。</summary>
        public readonly List<GameObject> EmptyHiddenModels = new List<GameObject>();
        /// <summary>mod 换挂载时**新建出来**的模型对象（容器/弹药）：换装/拆空机时必须销毁，否则旧导弹留在场景里。</summary>
        public readonly List<GameObject> InstalledObjects = new List<GameObject>();
        /// <summary>出库时的干净 maxFuel（未被任何挂载污染）。</summary>
        public float SnapDefaultMaxFuel;
        /// <summary>出库时的干净 maxRange。</summary>
        public float SnapDefaultMaxRangeInKm;
        public bool SnapTaken;

        /// <summary>
        /// 作业进度 0..1（整备按 ServiceDuration，加油按 FuelDuration）。
        ///
        /// ⚠ 整备是"**进度到 50% 就实际换挂载并算完成**"（见 `DeckOpsService.Tick`），
        /// 所以 `LoadoutApplied` 之后必须**直接算 100%** —— 否则 `ServiceElapsed` 就停在 50% 那个点不动，
        /// 进度条永远卡在一半，看起来"挂载换了但还没完成、还在等时间"（用户 2026-10-15）。
        /// </summary>
        public float ServiceProgress => LoadoutApplied ? 1f
            : ServiceDuration <= 0f ? 0f
            : Mathf.Clamp01(ServiceElapsed / ServiceDuration);

        public float FuelProgress => FuelDuration <= 0f ? 1f
            : Mathf.Clamp01(FuelElapsed / FuelDuration);

        /// <summary>是否停在某个作业区上（不是升降机、不是在途）。</summary>
        public bool IsParked => Phase == DeckOpsPhase.AtFueling
                                || Phase == DeckOpsPhase.AtRearming
                                || Phase == DeckOpsPhase.AtParking
                                || Phase == DeckOpsPhase.PostLanding;

        /// <summary>
        /// 当前**实际在做**的作业：玩家明确下过令就是它；没下过令就按相位推
        /// （整备位跑整备、加油位跑加油）—— 与 `DeckOpsZones.TickJobs` 的判定保持一致。
        /// </summary>
        public DeckOpsSpotJob EffectiveJob
        {
            get
            {
                if (Job != DeckOpsSpotJob.None) return Job;
                if (Phase == DeckOpsPhase.AtRearming) return DeckOpsSpotJob.Service;
                if (Phase == DeckOpsPhase.AtFueling) return DeckOpsSpotJob.Fuel;
                return DeckOpsSpotJob.None;
            }
        }

        /// <summary>
        /// 作业**真在进行中**（还没收尾）—— 加油没加满 / 整备没换完挂载。
        ///
        /// 用户 2026-10-11："整备、加油等项目，正在进行时应该禁止移动"：作业跑到一半把飞机开走，
        /// 计时的 `ServiceElapsed` / `FuelElapsed` 还挂在这架身上，后半程（换挂载那一下 / 补油）
        /// 就会落到别处或半途而废。判据照 `DeckOpsZones.TickJobs`：位子得**真带这项功能**，
        /// 而且这个作业**还没收尾**（整备＝`LoadoutApplied`；加油＝`FuelElapsed` 到点）。
        /// </summary>
        public bool JobInProgress
        {
            get
            {
                var j = EffectiveJob;
                if (j == DeckOpsSpotJob.Service)
                    return (CurrentSpotFeatures & DeckOpsFeature.Rearming) != 0
                           && !LoadoutApplied && ServiceDuration > 0f && ServiceElapsed < ServiceDuration;
                if (j == DeckOpsSpotJob.Fuel)
                    return (CurrentSpotFeatures & DeckOpsFeature.Fueling) != 0
                           && FuelDuration > 0f && FuelElapsed < FuelDuration;
                return false;
            }
        }

        /// <summary>
        /// 不能下指令的**原因**（能下就给空串）。日志走它，面板的"转移失败 → X：…"也走它，
        /// 所以文案要能看懂 —— 别只报一个相位枚举名。
        /// </summary>
        public string OrderBlockReason
        {
            get
            {
                try
                {
                    if (JobInProgress)
                        return EffectiveJob == DeckOpsSpotJob.Fuel
                             ? DeckOpsUiText.T("BlkFueling", "正在加油，作业完成前不可移动", "refueling in progress — cannot move until it finishes")
                             : DeckOpsUiText.T("BlkServicing", "正在整备，作业完成前不可移动", "servicing in progress — cannot move until it finishes");
                    if (LockdownRemaining > 0f)
                        return DeckOpsUiText.Fill("BlkLockdown", "降落锁定剩余 ${T} 秒", "landing lock ${T}s left",
                                                  "T", LockdownRemaining.ToString("0"));
                    if (Phase == DeckOpsPhase.OnElevator) return "";
                    if (Phase == DeckOpsPhase.AtLaunchHold || Phase == DeckOpsPhase.AtLaunchReady) return "";
                    if (IsParked) return "";
                    return DeckOpsUiText.Fill("BlkPhase", "当前状态不接受指令：${P}", "orders not accepted now (phase ${P})",
                                              "P", DeckOpsPanelRoot.PhaseName(Phase));
                }
                catch { return ""; }
            }
        }

        /// <summary>是否可以被玩家下达新指令。</summary>
        public bool CanAcceptOrders =>
            !JobInProgress
            && (Phase == DeckOpsPhase.OnElevator
                // ★ **停在起飞待位点/起飞位待命也算"可以接指令"**（用户 2026-10-17：
                //   "起飞位上的飞机已经起飞了，待位的飞机还不进起飞位"）。
                //   待位机要由 `TickLaunchQueue` 调 `AssignLaunchTo` 送进起飞位，而那条函数
                //   第一道闸就是 `CanAcceptOrders` —— 少了这两档，待位机会每秒被自己拒一次。
                || Phase == DeckOpsPhase.AtLaunchHold
                || Phase == DeckOpsPhase.AtLaunchReady
                || (IsParked && LockdownRemaining <= 0f));

        /// <summary>当前实际装配的挂载（对象，供折叠条件判定用）。</summary>
        public Loadout InstalledLoadout()
        {
            try
            {
                var vt = VehicleType;
                if (vt == null || vt._loadouts == null) return null;
                for (int i = 0; i < vt._loadouts.Count; i++)
                {
                    var l = vt._loadouts[i];
                    if (l != null && !string.IsNullOrEmpty(InstalledLoadoutName)
                        && string.Equals(l.Name, InstalledLoadoutName, StringComparison.OrdinalIgnoreCase))
                        return l;
                }
            }
            catch { /* 忽略 */ }
            return null;
        }
    }

    /// <summary>
    /// 运行时总账：所有正在走本 mod 流程的飞机 + 所有启用了本 mod 的甲板。
    /// 用 ConditionalWeakTable 旁挂到 ObjectBase 上，飞机销毁即自动回收。
    /// </summary>
    internal static class FlightDeckOpsRuntime
    {
        private static readonly ConditionalWeakTable<ObjectBase, DeckOpsAircraft> Table =
            new ConditionalWeakTable<ObjectBase, DeckOpsAircraft>();

        /// <summary>用于面板枚举的稳定顺序表（弱表不能枚举）。</summary>
        private static readonly List<DeckOpsAircraft> Active = new List<DeckOpsAircraft>();

        public static bool TryGet(ObjectBase ob, out DeckOpsAircraft entry)
        {
            if (ob == null) { entry = null; return false; }
            return Table.TryGetValue(ob, out entry);
        }

        public static DeckOpsAircraft Track(ObjectBase ob, FlightDeck deck)
        {
            if (Table.TryGetValue(ob, out var e)) return e;
            e = new DeckOpsAircraft
            {
                Vehicle = ob,
                Deck = deck,
                AircraftIniName = SafeIniName(ob),
                DisplayName = SafeDisplayName(ob),
            };
            Table.Add(ob, e);
            Active.Add(e);
            FlightDeckOpsDebug.Diag("FlightDeckOps: 接管 " + e.DisplayName + "（" + e.AircraftIniName + "）");
            return e;
        }

        public static void Forget(ObjectBase ob)
        {
            if (ob == null) return;
            if (Table.TryGetValue(ob, out var e)) Active.Remove(e);
            Table.Remove(ob);
        }

        /// <summary>面板用：当前所有在流程里的飞机（已剔除销毁的）。</summary>
        public static IReadOnlyList<DeckOpsAircraft> Snapshot()
        {
            for (int i = Active.Count - 1; i >= 0; i--)
            {
                var e = Active[i];
                // 诊断（用户 2026-10-11："问题是在甲板上互相撞毁怎么解决"）：**飞机在流程里被销毁的那一刻**
                // 把现场打出来一次（条目随即从表里移除，所以只会打一次）——是不是"挨太近"、当时在哪、父级是谁，
                // 一眼就能看出来。销毁后 transform 可能已无效，全部 try 住。
                if (e != null && e.Vehicle != null && e.Vehicle.IsDestroyed)
                {
                    try
                    {
                        string pos = "?", parent = "?";
                        try
                        {
                            var lp = e.Vehicle.transform.localPosition;
                            pos = lp.x.ToString("0.###") + "," + lp.y.ToString("0.###") + "," + lp.z.ToString("0.###");
                            parent = e.Vehicle.transform.parent != null ? e.Vehicle.transform.parent.name : "null";
                        }
                        catch { /* 忽略 */ }
                        DeckOpsAircraft near = null; float nd = float.MaxValue;
                        try
                        {
                            for (int j = 0; j < Active.Count; j++)
                            {
                                var o = Active[j];
                                if (o == null || ReferenceEquals(o, e) || o.Vehicle == null || o.Vehicle.IsDestroyed) continue;
                                if (!ReferenceEquals(o.Deck, e.Deck)) continue;
                                float d = Vector3.Distance(o.Vehicle.transform.position, e.Vehicle.transform.position);
                                if (d < nd) { nd = d; near = o; }
                            }
                        }
                        catch { /* 忽略 */ }
                        FlightDeckOpsDebug.Warn("FlightDeckOps: " + e.DisplayName + " 在流程里被销毁 —— 相位 " + e.Phase
                            + "，本地坐标 (" + pos + ")，父级 " + parent
                            + (near != null ? "，最近的那架 " + near.DisplayName + " 相距 " + (nd * 67.200066f).ToString("0.#") + " m" : "，旁边没有别的飞机"));
                    }
                    catch { /* 忽略 */ }
                }
                if (e == null || e.Vehicle == null || e.Vehicle.IsDestroyed) Active.RemoveAt(i);
            }
            return Active;
        }

        /// <summary>某条甲板上、处于某个停靠阶段的所有飞机（分区互斥判定用）。</summary>
        public static void CollectParked(FlightDeck deck, List<DeckOpsAircraft> into)
        {
            into.Clear();
            var list = Snapshot();
            for (int i = 0; i < list.Count; i++)
            {
                var e = list[i];
                if (e == null || ReferenceEquals(e.Deck, null)) continue;
                if (!ReferenceEquals(e.Deck, deck)) continue;
                if (e.IsParked || e.Phase == DeckOpsPhase.OnElevator) into.Add(e);
            }
        }

        /// <summary>低频巡检（由 Driver 每 2s 调一次）：异常隔离 + 日志。</summary>
        public static void Sweep()
        {
            try
            {
                var list = Snapshot();
                if (list.Count == 0) return;
                FlightDeckOpsDebug.Diag("FlightDeckOps: Sweep 在流程飞机数 = " + list.Count);
                for (int i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    FlightDeckOpsDebug.Diag("  - " + e.DisplayName
                        + " phase=" + e.Phase
                        + " 区=" + e.CurrentZone + "(" + (string.IsNullOrEmpty(e.CurrentSection) ? "-" : e.CurrentSection) + ")"
                        + " 挂载=" + (string.IsNullOrEmpty(e.InstalledLoadoutName) ? "(空)" : e.InstalledLoadoutName)
                        + " 选定=" + (string.IsNullOrEmpty(e.LoadoutName) ? "(未选)" : e.LoadoutName)
                        + " 油率=" + e.FuelRateOverride.ToString("0")
                        + " 翼=" + (e.WingsFolded ? "折叠" : "展开")
                        + " 锁定=" + e.LockdownRemaining.ToString("0.#"));
                }
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: Sweep 异常: " + e);
            }
        }

        private static string SafeIniName(ObjectBase ob)
        {
            // ObjectBase._objectIniName 是 protected，走 ObjectBaseParameters 上的同名公开字段
            try { return ob._obp != null ? (ob._obp._objectIniName ?? "") : ""; } catch { return ""; }
        }

        private static string SafeDisplayName(ObjectBase ob)
        {
            try
            {
                string n = ob.Name != null ? ob.Name.Value : null;
                if (!string.IsNullOrEmpty(n)) return n;
                return ob._obp != null ? (ob._obp._objectName ?? "") : "";
            }
            catch { return ""; }
        }
    }
}
