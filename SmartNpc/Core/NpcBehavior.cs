using System;
using System.Numerics;
using PirtenHandoff;
using PirtenHandoff.Contracts;
using Dalamud.Plugin.Services;

namespace SmartNpc.Core;

/// <summary>
/// 行为层：决定「她现在该干什么、去哪」。
///
/// ── 旧版为什么是"一根会跟随的柱子" ──
/// 它每帧返回一对相对偏移（身后 1.6 米、侧移 0.7 米），由移动层换算成坐标。
/// 后果有三个：
///   1. 目标点每帧都跟着玩家变 → <b>永远不会"到达"</b>，于是
///      "到了→停下→观察四周"这套行为物理上无法触发；
///   2. 玩家的位置是唯一基准 → 想"往别处走走"的意图下一帧就被覆盖；
///   3. 状态机里那些"待机/观望/搭话"只是换了个站位，人在原地不动 —— 像贴图。
///
/// ── 新版的核心改动 ──
/// <b>目标点变成世界坐标，而且"选点"和"走向点"分离。</b>
/// 她会在玩家附近<b>自己挑一个地方</b>（去那边看看 / 换个位置站 / 绕到前面），
/// 走过去，在那儿待一会儿，再挑下一个。这才是"有自主意识"的全部来源 ——
/// 不是加了新动画，而是<b>目标不再每帧被重置</b>。
///
/// 跟随站位只由玩家决定。游荡在出发时用一次自己的位置估算步数，
/// 随后锁定落点，不用每帧变化的位置推算下一个目标。
/// </summary>
public sealed unsafe class NpcBehavior(IPluginLog log)
{
    /// <summary>她在干什么。诊断与面板都会显示。</summary>
    public enum Behaviour
    {
        /// <summary>走向玩家附近（速度分级在这一档里切换走/跑）。</summary>
        跟随,

        /// <summary>在玩家附近自主走动，去一个自己挑的点。</summary>
        游荡,

        /// <summary>站定，随机插待机小动作。</summary>
        待机,

        /// <summary>原地环顾四周。</summary>
        观望,

        /// <summary>走向玩家身边停下来搭话。</summary>
        搭话,

        /// <summary>战斗 / 生产中：贴紧玩家，不做小动作，不闲聊。</summary>
        警戒,
    }

    public Behaviour Current { get; private set; } = Behaviour.跟随;

    /// <summary>本次状态已持续多久（秒）。</summary>
    public float StateElapsed { get; private set; }

    /// <summary>总开关。关掉后退回"只站在玩家身后"的旧行为。</summary>
    public bool Enabled { get; set; } = true;

    // ── 外部输入 ──

    /// <summary>玩家当前是否在战斗。</summary>
    public bool PlayerInCombat { get; set; }

    /// <summary>玩家当前是否在采集 / 制作（制作里她不该凑过来）。</summary>
    public bool PlayerIsCrafting { get; set; }

    private readonly PlayerTrail _trail = new();
    private readonly GaitLatch _followGait = new();
    private Vector2? _formation;
    private float _lastFollowRadius;
    private bool _canSettle = true;
    private float _actorSpeed;
    private float _playerGap, _idleNearestGap;
    private Vector3 _pace;

    /// <summary>到位后重新跟随的间距。横移与折返还会参考玩家离开站定点的距离。</summary>
    public float FollowAgainDistance { get; set; } = 4.5f;

    /// <summary>
    /// 「移动中不做动作」关掉时为 true：允许在跟随 / 游荡（她在移动）的状态下
    /// 也插待机小动作 —— 插上之后她会被铁律（Paused）拦下站住做完再走。
    /// 开着「移动中不做动作」时保持 false，只有待机 / 观望（站定）才触发。
    /// </summary>
    public bool GesturesWhileMoving { get; set; }

    // ── 调参 ──

    /// <summary>拉远到超过这个距离就<b>跑</b>着追（米）。</summary>
    public float RunDistance { get; set; } = 7.5f;

    /// <summary>回到这个距离以内才降回<b>走</b>（米）。</summary>
    public float WalkDistance { get; set; } = 4.0f;

    /// <summary>近到这个距离以内算"到位"（米）。</summary>
    public float ArriveDistance { get; set; } = 2.4f;
    public float VerticalArriveDistance { get; set; } = Configuration.DefaultVerticalArriveDistance;
    public float SecondaryArriveDistance { get; set; }

    // 到位按站位误差计算。重新跟随阈值只影响离开，不得截断到位滑块的上半段。
    internal static float StopTolerance(float arrive) => Math.Clamp(arrive, .5f, 8f) * .08f;

    /// <summary>超过这个距离说明跟丢了，直接追并取消当前目标（米）。</summary>
    public float StrayDistance { get; set; } = 13f;

    /// <summary>游荡最远能走多远（米，相对锚点）。</summary>
    public float RoamRange { get; set; } = 7f;
    private (int Min, int Max) _roamInterval;
    private int _roamWait;
    internal void SetRoamInterval(int min, int max)
    {
        var interval = Configuration.RoamInterval(min, max);
        if (interval == _roamInterval) return;
        _roamInterval = interval;
        if (_sinceRoam >= 0 && Current != Behaviour.游荡) RollRoamWait();
    }

    private void RollRoamWait()
    {
        var (min, max) = _roamInterval;
        _roamWait = min == max ? min : _random.Next(min, max + 1);
    }

    /// <summary>游荡至少要离开玩家多远（米）。</summary>
    public float RoamMin { get; set; } = 2.0f;

    /// <summary>待机时随机插小动作的频率（秒区间）。</summary>
    public float IdleGestureMin { get; set; } = 6f;
    public float IdleGestureMax { get; set; } = 15f;

    /// <summary>空闲徘徊或环顾的最短等待（秒），实际间隔还会随机延长。</summary>
    public float LookAroundAfter { get; set; } = 20f;

    /// <summary>环顾持续多久（秒）。</summary>
    public float LookAroundDuration { get; set; } = 3.5f;

    /// <summary>待机到点后选择自主游荡的概率。剩余概率用于原地环顾。</summary>
    public float RoamAfterIdleChance { get; set; } = 0.65f;

    /// <summary>玩家静止这么久之后，她会过来搭话（秒）。0 = 不主动搭话。</summary>
    public float ChatTriggerIdle { get; set; } = 45f;

    /// <summary>一次搭话持续多久（秒）。</summary>
    public float ChatDuration { get; set; } = 8f;

    /// <summary>搭话时站多近（米）。</summary>
    public float ChatDistance { get; set; } = 1.5f;

    /// <summary>玩家移动的判定阈值（米），小于它算"没动"。</summary>
    public float StillRadius { get; set; } = 0.12f;

    /// <summary>人格 → 跟随距离的倍率（不是覆盖，用户设定的距离是基准）。</summary>
    internal static float FollowDistanceFor(NpcBrain.Persona persona, float configured)
        => persona switch
        {
            NpcBrain.Persona.安静 => configured * 1.6f,
            NpcBrain.Persona.弱气 => configured * 1.3f,   // v0.18.50：学者 → 弱气（怕贴太近，但比你以为的近）
            NpcBrain.Persona.元气 => configured * 0.75f,
            _                      => configured,
        };

    public bool AvoidPlayer { get; set; } = true;

    // X 向右，Y 向后。面板和目标生成共用同一套最小间距规则。
    internal static Vector2 FormationOffset(float side, float behind, bool avoidPlayer)
    {
        const float clearance = .9f;
        var offset = new Vector2(side, behind);
        var lengthSquared = offset.LengthSquared();
        if (!avoidPlayer || lengthSquared >= clearance * clearance) return offset;
        return lengthSquared < 1e-6f ? new Vector2(0, clearance) : Vector2.Normalize(offset) * clearance;
    }

    /// <summary>常态跟随时站多远（米，相对玩家身后）。</summary>
    public float FollowBehind { get; set; } = 1.8f;

    /// <summary>常态跟随时的侧移（米）。</summary>
    public float FollowSide { get; set; } = 0.8f;

    /// <summary>普通跟随可保留的水平偏移。由主面板或副槽下发，0 使用原到位容差。</summary>
    public float FollowRadius { get; set; }

    // ── 运行时状态 ──
    private float   _stateFor;
    private float   _nextGesture;
    private float   _playerStillFor;
    private const float SettleDelay = .18f;
    private bool _secondarySettled;
    private bool PlayerStill => _playerStillFor >= SettleDelay && _pace.LengthSquared() < .04f;
    private Vector3 _lastPlayerPos, _idlePlayerPos;
    private bool    _hasLastPlayerPos;
    private Random _random = Random.Shared;
    internal const float IdleWaitVariation = .6f;
    private const float RoamTimeout = 20f;
    private float _idleFor, _idleWait;
    private float _sinceRoam = -1f; // 尚未游荡。首次站定保留原来的随机等待。
    private bool _chatted, _restingAway;
    private Vector3 _roamTarget, _home;
    private enum RoamPhase { Choose, Outbound, Pause, Returning }
    private RoamPhase _roamPhase;
    private float _returnAfter;
    private const float RoamStop = .12f;

    /// <summary>本帧选定的目标（诊断用）。</summary>
    public Vector3 CurrentTarget { get; private set; }

    /// <summary>换区后复位，并清掉游荡目标（那个坐标在新地图毫无意义）。</summary>
    public void NotifyZoneChanged() => Reset();

    public void Reset()
    {
        _followGait.Reset();
        _formation = null;
        _trail.Reset();
        _canSettle = true;
        _pace = default;
        _hasLastPlayerPos = _chatted = _restingAway = false;
        _secondarySettled = false;
        _playerStillFor = _stateFor = StateElapsed = 0;
        Enter(Behaviour.跟随);
        _sinceRoam = -1f;
    }

    internal void SettleSecondary(Vector3 here)
    {
        _secondarySettled = true;
        CurrentTarget = here;
        Enter(Behaviour.待机);
    }

    private void Enter(Behaviour next)
    {
        if (Current == next)
            return;

        if (next == Behaviour.待机 && Current != Behaviour.观望)
            _idleNearestGap = _playerGap;
        // 出发、歇脚与折返合计一次。找不到落点时退回原有待机节奏，避免每帧重新选点。
        if (Current == Behaviour.游荡)
        {
            _sinceRoam = _roamPhase == RoamPhase.Choose ? -1f : 0f;
            if (_sinceRoam == 0f) RollRoamWait();
        }
        Current = next;
        if (next != Behaviour.跟随) _followGait.Reset();
        _stateFor = StateElapsed = _idleFor = 0f;
        _roamPhase = RoamPhase.Choose;
        _returnAfter = 0;
        if (next == Behaviour.待机)
        {
            _idlePlayerPos = _lastPlayerPos;
            // 每次站定只抽一次，帧率不会影响本轮等待时间。
            _idleWait = LookAroundAfter * (1 + IdleWaitVariation * _random.NextSingle());
        }
        if (next is Behaviour.跟随 or Behaviour.搭话 or Behaviour.警戒)
            _restingAway = false;

        // 换到需要"站着不动"的状态时立刻给一个随机延时，
        // 否则会出现"刚站定就弹动作"的突兀感。
        _nextGesture = Random.Shared.Next(
            Math.Max(1, (int)IdleGestureMin),
            Math.Max(2, (int)IdleGestureMax) + 1);

        log.Debug("[SmartNpc] 行为切换 → {0}", next);
    }

    // ── 每帧决策 ──────────────────────────────────────────────────

    /// <summary>
    /// 状态机推进。<paramref name="playerDistance"/> 是她到玩家的水平距离。
    /// </summary>
    public Behaviour Update(float playerDistance, float deltaTime, float actorSpeed = 0, Vector3 pace = default, bool canRoam = true)
    {
        _actorSpeed = actorSpeed;
        _playerGap = playerDistance;
        _canSettle = canRoam;
        _pace = pace;
        // 折返的瞬间速度会过零，且短时间位移小于 StillRadius。要求速度连续低于
        // 阈值，避免只慢一帧就切到待机，随后必须拉到重新跟随距离才能再动。
        if (_pace.LengthSquared() >= .04f) _playerStillFor = 0;
        var formation = FormationOffset(FollowSide, FollowBehind, AvoidPlayer);
        var tightened = FollowRadius < _lastFollowRadius && !_restingAway
            && Current is Behaviour.待机 or Behaviour.观望;
        if (_formation.HasValue && (_formation.Value != formation || tightened))
            Enter(Behaviour.跟随);
        _formation = formation;
        _lastFollowRadius = FollowRadius;
        var delta = Math.Clamp(deltaTime, 0f, 0.25f);
        if (_sinceRoam >= 0f && Current != Behaviour.游荡) _sinceRoam += delta;
        _stateFor += delta;
        StateElapsed = _stateFor;
        var still = PlayerStill;
        if (!still) _restingAway = false;

        if (!Enabled)
        {
            Enter(Behaviour.跟随);
            return Current;
        }

        // ── 1. 战斗 / 生产：警戒，压过一切 ──
        if (PlayerInCombat || PlayerIsCrafting)
        {
            Enter(Behaviour.警戒);
            return Current;
        }

        // ── 2. 跟丢了：距离大到没有讨论空间，先追回来 ──
        if (playerDistance > StrayDistance)
        {
            Enter(Behaviour.跟随);
            return Current;
        }

        if (Current == Behaviour.警戒)
            Enter(Behaviour.跟随);

        // 自己走出重新跟随半径不代表玩家离开。玩家起步、拉远或改变队形仍然优先。
        if (Current == Behaviour.游荡 && (!still || !canRoam))
            Enter(playerDistance > FollowAgainDistance ? Behaviour.跟随 : Behaviour.待机);
        if ((Current is Behaviour.待机 or Behaviour.观望) && !_restingAway)
        {
            // 走近不算离开。玩家每次靠得更近，就从这里重新计算横移和折返。
            // 宽队形可能原本就在重新跟随半径外，两次坐标采样之间也应保持原地。
            if (playerDistance < _idleNearestGap - .025f)
            {
                _idleNearestGap = playerDistance;
                _idlePlayerPos = _lastPlayerPos;
            }
            // 玩家横切、绕圈时到 NPC 的半径可能始终不变。把站定时玩家位置也作为
            // 参考点。贴近后按实际间距留出等待余量，避免宽队形下稍挪一步就追。
            var departure = MathF.Max(.45f, FollowAgainDistance - MathF.Min(formation.Length(), _idleNearestGap));
            var leftSpot = !still && _hasLastPlayerPos
                && Flat(_lastPlayerPos - _idlePlayerPos).LengthSquared() > departure * departure;
            // 宽松站位的外沿可能已经超过重新跟随距离。玩家没动时不要反复重进跟随。
            var settledGap = FollowRadius > 0
                ? formation.Length() + FollowRadius + .05f
                : formation.Length() + .4f;
            if (leftSpot || playerDistance > FollowAgainDistance && playerDistance > _idleNearestGap + .05f
                && (!still || playerDistance > settledGap))
                Enter(Behaviour.跟随);
        }

        if (Current == Behaviour.搭话)
        {
            if (!still || _stateFor > ChatDuration) Enter(Behaviour.跟随);
            else if (playerDistance <= Math.Min(ArriveDistance, FollowAgainDistance)) Enter(Behaviour.待机);
        }
        else if (Current == Behaviour.待机)
        {
            _idleFor = canRoam && still && actorSpeed < .35f ? _idleFor + delta : 0;
            // 搭话只在一次连续静止中触发一次，不能抢走游荡落点或在归位途中反复触发。
            if (!_chatted && !_restingAway && ChatTriggerIdle > 0 && _playerStillFor > ChatTriggerIdle
                && _idleFor > 1 && playerDistance > ChatDistance + .6f)
            {
                _chatted = true;
                Enter(Behaviour.搭话);
            }
            else if (_roamWait > 0 && _sinceRoam >= 0f)
            {
                // 间隔与待机并行，到点仍须能移动。社交、呼唤和跟随优先，不积攒次数。
                if (_sinceRoam >= _roamWait && _idleFor >= .5f)
                    Enter(Behaviour.游荡);
            }
            else if (_idleFor >= _idleWait)
                Enter(_random.NextSingle() < Math.Clamp(RoamAfterIdleChance, 0f, 1f)
                    ? Behaviour.游荡 : Behaviour.观望);
        }
        else if (Current == Behaviour.观望 && _stateFor > LookAroundDuration)
            Enter(Behaviour.待机);

        return Current;
    }

    /// <summary>
    /// 产出本帧的移动目标。
    ///
    /// ⚠️ 必须在 <see cref="Update"/> 之后调用。<b>返回值是"世界坐标"</b>，
    /// 不是相对玩家的偏移 —— 这是"她能自己走去某个地方"的前提。
    /// </summary>
    public MoveGoal Goal(Vector3 selfPosition, Vector3 playerPosition, float playerRotation, float playerDistance,
        NpcMotion? navigation = null)
    {
        if (navigation is { WaitingHere: true })
        {
            // 舍弃等待前的游荡和队形轨迹。回来时按玩家当前位置重新起步。
            _trail.Reset();
            _followGait.Reset();
            _sinceRoam = -1f;
            _idleFor = 0f;
            _restingAway = _secondarySettled = false;
            CurrentTarget = selfPosition;
            return new MoveGoal(selfPosition, Gait.站立, selfPosition.Y);
        }
        var forward = new Vector3(MathF.Sin(playerRotation), 0f, MathF.Cos(playerRotation));
        var right   = new Vector3(forward.Z, 0f, -forward.X);

        if (!_canSettle || navigation is { FollowEnabled: false }) _trail.Reset();
        var relocated = _trail.Sample(playerPosition, forward, _pace);

        // 球内仍要正常尝试跟随。只有运动层确认连续受阻满 3 秒后才保持原地待机。
        var inRange = SecondaryArriveDistance > 0 && _canSettle && navigation is { CanStopFollowing: true }
            && Vector3.DistanceSquared(selfPosition, playerPosition) <= SecondaryArriveDistance * SecondaryArriveDistance;
        if (_secondarySettled)
        {
            if (Current is Behaviour.跟随 or Behaviour.待机 or Behaviour.观望)
            {
                if (inRange)
                {
                    if (Current == Behaviour.跟随) Enter(Behaviour.待机);
                    CurrentTarget = selfPosition;
                    return new MoveGoal(selfPosition, Gait.站立, playerPosition.Y) { SecondaryArrival = true };
                }
                Enter(Behaviour.跟随);
            }
            _secondarySettled = false;
        }

        // 玩家可能只上了一层楼，水平间距和站位都没有变。收紧滑块也应当立即生效。
        var level = MathF.Abs(selfPosition.Y - playerPosition.Y) <= VerticalArriveDistance;
        if (!level && Current is Behaviour.待机 or Behaviour.观望)
            Enter(Behaviour.跟随);
        // 位置突变可能没有测速值，且仍在重新跟随距离内。只在新站位范围外唤醒待机。
        if (relocated && Current is Behaviour.待机 or Behaviour.观望)
        {
            var (target, _, _) = _trail.Follow(playerPosition, FormationOffset(FollowSide, FollowBehind, AvoidPlayer), AvoidPlayer);
            var tolerance = FollowRadius > 0 ? FollowRadius : StopTolerance(ArriveDistance);
            if (Flat(target - selfPosition).LengthSquared() > tolerance * tolerance)
                Enter(Behaviour.跟随);
        }

        switch (Current)
        {
            // 警戒：贴紧玩家。只用玩家当基准 → 反馈环仍然是断的。
            case Behaviour.警戒:
                CurrentTarget = playerPosition - forward * 0.9f + right * 0.45f;
                return new MoveGoal(CurrentTarget, Gait.行走, playerPosition.Y, 1.0f, 0.15f, _pace)
                    { VerticalArriveDistance = VerticalArriveDistance };

            // 搭话：走到你正前方，正对着你。
            case Behaviour.搭话:
                CurrentTarget = playerPosition + forward * ChatDistance * 0.4f - right * 0.4f;
                return new MoveGoal(CurrentTarget, Gait.行走, playerPosition.Y, 1.0f, 0.35f)
                    { VerticalArriveDistance = VerticalArriveDistance };

            case Behaviour.游荡:
                if (_roamPhase == RoamPhase.Choose)
                {
                    if (!PickRoamTarget(selfPosition, playerPosition))
                    {
                        Enter(Behaviour.待机);
                        goto case Behaviour.待机;
                    }
                    var offset = FormationOffset(FollowSide, FollowBehind, AvoidPlayer);
                    _home = playerPosition + right * offset.X - forward * offset.Y;
                    _roamPhase = RoamPhase.Outbound;
                }
                if (_stateFor >= RoamTimeout)
                {
                    // 随机散步遇到死路时留在脚下，不为随机目标强制脱困。
                    _restingAway = true;
                    Enter(Behaviour.待机);
                    goto case Behaviour.待机;
                }
                if (_roamPhase == RoamPhase.Pause)
                {
                    if (_stateFor < _returnAfter) goto case Behaviour.待机;
                    _roamPhase = RoamPhase.Returning;
                    _roamTarget = _home;
                }
                if (Flat(selfPosition - _roamTarget).Length() > RoamStop + .015f)
                {
                    CurrentTarget = _roamTarget;
                    return new MoveGoal(CurrentTarget, Gait.行走, _roamTarget.Y, 1f, RoamStop) { IsRoam = true };
                }
                if (_roamPhase == RoamPhase.Outbound && _random.Next(2) == 0)
                {
                    // 到达时只选择一次，停一会儿再折返。
                    _roamPhase = RoamPhase.Pause;
                    _returnAfter = _stateFor + 2 + 4 * _random.NextSingle();
                }
                else
                {
                    _restingAway = _roamPhase == RoamPhase.Outbound;
                    Enter(Behaviour.待机);
                }
                goto case Behaviour.待机;

            // 观望 / 待机：站着不动。目标点设成自己当前位置。
            case Behaviour.观望:
            case Behaviour.待机:
                CurrentTarget = selfPosition;
                return new MoveGoal(CurrentTarget, Gait.站立, playerPosition.Y, 1f, 0.3f);

            // 跟随：唯一的"活"目标 —— 距离大就跑。
            default:
            {
                var formation = FormationOffset(FollowSide, FollowBehind, AvoidPlayer);
                var (point, course, pace) = _trail.Follow(playerPosition, formation, AvoidPlayer);
                var offset = point - playerPosition;
                CurrentTarget = point;
                var still = PlayerStill;
                if (navigation != null)
                    CurrentTarget = navigation.ResolveFormation(playerPosition, course, CurrentTarget, !still);
                var error = Flat(CurrentTarget - selfPosition).Length();
                var loose = FollowRadius > 0;
                var radius = loose ? FollowRadius : StopTolerance(ArriveDistance);
                // 暂停、冻结和外部接管期间未检查可达性，恢复后再决定是否站稳。
                var ready = !loose || _canSettle && navigation is not { Paused: true } and not { IsJumping: true };
                // 到位前只检查最后一段。隔墙或紧贴玩家时，继续走原来的避障和让行流程。
                if (loose && AvoidPlayer && playerDistance < .849f)
                    radius = MathF.Min(radius, .02f);
                else if (loose && ready && error <= radius + .001f && _pace.LengthSquared() <= .04f
                    && navigation != null && !navigation.CanSettleAtOffset(selfPosition, CurrentTarget))
                    radius = MathF.Min(radius, StopTolerance(ArriveDistance));
                if (Enabled && level && ready && still && _actorSpeed < .35f && error <= radius + (loose ? .001f : .025f))
                {
                    Enter(Behaviour.待机);
                    return new MoveGoal(selfPosition, Gait.站立, playerPosition.Y);
                }
                // 宽队形本身可能比降档距离更远。给站位容差和一帧玩家步行留量，
                // 仅在原阈值到不了时抬高降档线，保留至少 0.8 米的走跑迟滞。
                var walk = MathF.Max(WalkDistance, offset.Length() + radius + .25f);
                var run = MathF.Max(RunDistance, walk + .8f);
                var gait = _followGait.ByDistance(playerDistance, run, walk) == NpcGait.Run
                    ? Gait.奔跑 : Gait.行走;
                return new MoveGoal(CurrentTarget, gait, playerPosition.Y, 1.4f, radius, still ? default : pace * _pace.Length())
                    { FollowRadius = this.FollowRadius, PlayerVelocity = _pace, VerticalArriveDistance = VerticalArriveDistance,
                      InSecondaryRange = inRange };
            }
        }
    }

    // 按人形步幅估算 2～7 步，步数与方向一同抽取。只在出发时采样一次，
    // 同时检查相对玩家的活动范围和直线路径，避免横穿玩家或被追赶阈值打断。
    private bool PickRoamTarget(Vector3 self, Vector3 player)
    {
        var from = Flat(self - player);
        var max = MathF.Min(RoamRange, StrayDistance - .2f);
        for (int i = 0; i < 24; i++)
        {
            var steps = _random.Next(2, 8);
            var yaw = _random.NextSingle() * MathF.Tau;
            var direction = new Vector3(MathF.Sin(yaw), 0, MathF.Cos(yaw));
            var distance = steps * .6f + RoamStop;
            var offset = from + direction * distance;
            var radius = offset.Length();
            if (radius < RoamMin || radius > max) continue;
            var nearest = from + direction * Math.Clamp(-Vector3.Dot(from, direction), 0, distance);
            if (AvoidPlayer && nearest.LengthSquared() < MathF.Min(.9f * .9f, from.LengthSquared())) continue;
            _roamTarget = player + offset;
            log.Debug("[SmartNpc] 游荡约 {0} 步，目标 {1:0.0},{2:0.0}", steps, _roamTarget.X, _roamTarget.Z);
            return true;
        }
        return false;
    }

    // ── 每帧被调用的小接口 ────────────────────────────────────────

    /// <summary>待机 / 观望时要不要插一个小动作。<b>调用方每帧问一次</b>。</summary>
    public bool WantsIdleGesture(float deltaTime)
    {
        var stationary = Current is Behaviour.待机 or Behaviour.观望;

        // ⚠️ v0.17.6：开关B（移动中不做动作）关掉时，跟随 / 游荡状态也允许触发 ——
        // 这是"可以在移动时开始播放动作"的入口。插上之后控制器里的铁律
        // （Paused = actionBusy）会让她站住做完再走，永远不边走边做。
        if (!stationary && !GesturesWhileMoving)
            return false;

        _nextGesture -= deltaTime;
        if (_nextGesture > 0f)
            return false;

        _nextGesture = Random.Shared.Next(
            Math.Max(1, (int)IdleGestureMin),
            Math.Max(2, (int)IdleGestureMax) + 1);

        return true;
    }

    /// <summary>环顾时的朝向偏移（弧度）。用摆动而不是固定角度，固定角度看着像卡住。</summary>
    public float LookAwayYawOffset =>
        Current == Behaviour.观望
            ? MathF.Sin((float)_stateFor * (MathF.Tau / 2.4f)) * 0.9f
            : 0f;

    /// <summary>累计"玩家静止了多久"。需要在每帧调用。</summary>
    public void TrackPlayerStillness(Vector3 playerPosition, float deltaTime)
    {
        if (!_hasLastPlayerPos)
        {
            _lastPlayerPos    = playerPosition;
            _hasLastPlayerPos = true;
            return;
        }

        if (Flat(playerPosition - _lastPlayerPos).LengthSquared() > StillRadius * StillRadius)
        {
            _lastPlayerPos  = playerPosition;
            _playerStillFor = 0f;
            _chatted = false;
            return;
        }

        _playerStillFor += deltaTime;
    }

    // ── 辅助 ──────────────────────────────────────────────────────

    private static Vector3 Flat(Vector3 v) => new(v.X, 0f, v.Z);

    /// <summary>诊断用的一行摘要。</summary>
    public string Describe() =>
        $"{Current}（{StateElapsed:0.0}s｜静止 {_playerStillFor:0.0}s"
        + $"｜战斗={PlayerInCombat} 生产={PlayerIsCrafting}"
        + $"｜目标 {CurrentTarget.X:0.0},{CurrentTarget.Z:0.0}）";
}
