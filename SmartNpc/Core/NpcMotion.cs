using System;
using PirtenHandoff;
using PirtenHandoff.Contracts;
using ControlReason = PirtenHandoff.Contracts.ExternalControlReason;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using System.Numerics;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using GameVector3 = FFXIVClientStructs.FFXIV.Common.Math.Vector3;

namespace SmartNpc.Core;

/// <summary>
/// 移动执行层：把 <see cref="MoveGoal"/> 变成真实的位移、朝向与动画状态。
///
/// ── 这一层只做执行，不做决策 ──
/// 「她现在该去哪」是 <see cref="NpcBehavior"/> 的事，「怎么走过去」是这里的事。
/// 两者混在一起（旧版本就是这样）的后果是：任何一点自主性都写不进去，
/// 因为决策刚算出一个"想去的点"，下一帧就被跟随公式覆盖了。
///
/// ── 三条不能破的规矩 ──
/// 1. <b>目标点只依赖玩家，不依赖她自己。</b>期望站位若掺入 NPC 当前状态（朝向、位置），
///    就形成正反馈环 → 绕圈。这个坑踩过一次，见下面的历史记录。
/// 2. <b>速度分级要有加减速，不能只有速度上限。</b>真正的走/跑切换是
///    "加速 → 匀速 → 减速"，直接跳变会像滑块在拖。
/// 3. <b>朝向要单独处理。</b>转身和走路是两件事：她可以站着转身，
///    也可以边走边转（转向角速度有上限）。
/// </summary>
// ── 以下两个类型原本住在 NpcSteering.cs ──
// v0.13.0 删掉整个避让模块后，它们是移动流程的骨架（Gait 决定用哪套动作、
// MoveGoal 是一次移动请求），所以搬到这里，跟使用方住在一起。

/// <summary>移动姿态。它决定用哪一套动作动画 —— 行走播 walk，奔跑播 run。</summary>
public enum Gait
{
    /// <summary>站定不动。</summary>
    站立,

    /// <summary>常速行走。</summary>
    行走,

    /// <summary>小跑。被拉开、或玩家自己在跑时用这个。</summary>
    奔跑,
}

/// <summary>
/// 一次移动请求：<b>世界坐标</b>的目标点 + 姿态 + 到达判定半径。
///
/// <para>为什么目标点是世界坐标而不是"玩家身后 N 米"：
/// 旧实现每帧重算 <c>玩家位置 - forward × 距离</c>，她就会永远在追一个移动的点，
/// <b>永远不会"到达"</b>，于是"到达 → 停顿 → 观察"这套行为根本无从触发。
/// 改成世界坐标后，"走过去"才是一个真正的过程。</para>
/// </summary>
/// <param name="Point">目标点（Y 取 <paramref name="GroundY"/>，这里的 Y 仅作参考）。</param>
/// <param name="Gait">用什么姿态过去。</param>
/// <param name="GroundY">到达后要贴的地面高度。</param>
/// <param name="SlowRadius">进入这个半径开始减速（米）。</param>
/// <param name="Pace">随动站位的玩家水平速度。固定世界坐标目标不传。</param>
/// <param name="StopRadius">进入这个半径算到达（米）。</param>
public readonly record struct MoveGoal(
    Vector3 Point,
    Gait    Gait        = Gait.行走,
    float   GroundY     = 0f,
    float   SlowRadius  = 1.4f,
    float   StopRadius  = 0.30f,
    Vector3? Pace       = null)
{
    // 自主散步是可放弃的短途移动，不能为了到达随机落点跳跃或瞬移。
    internal bool IsRoam { get; init; }
    internal bool InSecondaryRange { get; init; }
    internal bool SecondaryArrival { get; init; }
    // 仅普通跟随允许偏离队形。搭话、警戒、演员和游荡的停步容差不参与随动修正。
    internal float FollowRadius { get; init; }
    internal float VerticalArriveDistance { get; init; } = Configuration.DefaultVerticalArriveDistance;
    // 让行必须看玩家此刻的速度，不使用身后足迹的切线。
    internal Vector3? PlayerVelocity { get; init; }
}

public sealed unsafe partial class NpcMotion
{
    // 仅用于 NPC 自己发起的步进。玩家接近时的停步由行为层处理。
    private const float PlayerAvoidanceDistance = .85f;
    private const float ForwardProbe = 1.25f;

    // ── 速度：跟着玩家走（v0.13.0 起不再用固定值）──
    //
    // 以前写死走 2.2 / 跑 4.6，问题是**和玩家实际速度无关**：
    // 换了软体地面、或者玩家自己加速，她还老速度，于是"她比我快"或"她拖后腿"。
    // 现在每帧由控制器实测玩家速度喂进来，基速直接由它派生 ——
    // 你走她小走、你跑她小跑，手感天然一致。
    //
    // 动画播放速度按它换算（见 NpcAnimator 的 ReferenceWalkSpeed），
    // 两边不一致就会出现"脚在倒着走"。

    /// <summary>
    /// 玩家的实测速度（米/秒，水平分量，已平滑）。
    /// 由 <c>NpcController</c> 每帧测量后喂进来。
    /// </summary>
    public float PlayerSpeed { get; set; }
    internal float PlayerGap { get; private set; }
    internal float GoalError { get; private set; }
    internal float VerticalGap { get; private set; }

    /// <summary>速度倍率（配置里的「速度倍率」）。1 = 与玩家完全同速。</summary>
    public float SpeedScale { get; set; } = 1f;

    /// <summary>本帧身体角速度（弧度/秒，带符号）。</summary>
    public float YawRate { get; private set; }

    /// <summary>
    /// v0.16.2：允许身体<b>不受站定限幅约束</b>地转过去。
    /// 头/眼追不上目标时，随机选中的"转身追"分支会把这个打开 ——
    /// 于是她是真的转身体（并带转身动作），而不是被硬掰过去的平移旋转。
    /// </summary>
    public bool AllowFullTurn { get; set; }

    /// <summary>
    /// 站定转向的基准朝向：她"停下那一刻"面朝的方向。
    /// 站定时只允许从这个方向偏 <see cref="MotionTuning.StandingTurnLimit"/> 以内。
    /// </summary>
    private float _restYaw;

    // ── 转向 ──

    /// <summary>朝向缓强度：站定时转身比移动中略慢一点（更稳）。</summary>
    private const float TurnStiffness = 6f;

    /// <summary>本帧确实在原地转动了身体。头眼朝向和还差多少角度不参与判断。</summary>
    public bool TurningInPlace => TurnDirection != 0;

    /// <summary>原地转身的转向：&lt; 0 左转，&gt; 0 右转。</summary>
    public int TurnDirection { get; private set; }

    // ── 瞬移兜底 ──

    /// <summary>超过这个距离直接瞬移（米）。玩家跑图、传送后慢慢挪既跟不上又难看。</summary>
    public float TeleportDistance { get; set; } = 14f;

    /// <summary>垂直落差超过这个值也瞬移（上下楼、跳台、换图）。</summary>
    // ⚠️ v0.16.2：原来是 4f，一段楼梯就超了 → 她被瞬移上楼（用户明确要求不能靠瞬移解决）。
    // 放宽容差，让她靠每帧的贴地采样（NpcGround.Resolve 已可上可下）自己逐级爬。
    // 只在真的离谱（比如隔了一整层、掉出地图）时才退回瞬移。
    // ⚠️ v0.17.0 起可从面板调（Configuration.TeleportHeight）。
    // 原来是 4f，一段楼梯的高差就超了 → 她被瞬移上楼（用户要求不能靠瞬移解决）。
    // 现在基本只有"水平距离拉开"才会瞬移，高差靠贴地采样自己爬。
    public float TeleportHeight { get; set; } = 20f;

    public float FollowHeightLimit { get; set; } = Configuration.DefaultFollowHeight;

    /// <summary>
    /// 玩家悬空判据（v0.18.69.19）：玩家比她高出这个值 = 在天上（坐骑飞行 / 跳台 / 电梯），
    /// <b>所有瞬移兜底冻结</b>（<see cref="TryResummonNearPlayer"/> 返回 false）。
    /// 玩家落地后自动恢复 —— 那时的一次性瞬移正是想要的。
    /// </summary>
    public float PlayerAirGap { get; set; } = 5f;

    /// <summary>普通无进度超时。0 关闭此兜底，不影响家具退让、无出口、越障失败或绕障超时。</summary>
    public float StuckTeleportSeconds { get; set; } = 3f;

    /// <summary>已有绕行路线时，重新检查直达路线的时间间隔。</summary>
    public float DetourDuration { get; set; } = 1.1f;

    /// <summary>搜索不到出口时才使用的重试间隔（秒）。</summary>
    public float DetourCooldown { get; set; } = 0.8f;

    /// <summary>
    /// 跟随强度（引力，v0.18.4）。1 = 与玩家同速追；
    /// <b>&gt;1 = 落后时追得更凶</b>（奔跑全程提速，迟滞带之外的行走也提速）；
    /// &lt;1 = 更松弛。由面板「跟随强度」滑条喂入。
    /// </summary>
    public float FollowStrength { get; set; } = 1.25f;

    /// <summary>
    /// 行走档的「落后线」：距离超过它（还在迟滞带之外）时，行走也按引力提速追赶；
    /// 贴身（迟滞带内）保持与你同速，不会怼着你走。
    /// </summary>
    public float WalkLagDistance { get; set; } = 4f;

    /// <summary>出生点前后偏移（瞬移兜底 / 脱困落点用，与 Configuration.SpawnOffsetBehind 同源）。</summary>
    public float SpawnOffsetBehind { get; set; } = 1.2f;

    /// <summary>出生点侧向偏移（同上）。</summary>
    public float SpawnOffsetSide { get; set; } = 0.6f;

    /// <summary>玩家朝向（弧度）。出生点式落点以它为基准，控制器每帧喂入。</summary>
    public float PlayerRotation { get; set; }

    /// <summary>
    /// 玩家当前位置。用于身体避让和验证脱困落点。
    /// </summary>
    public Vector3 PlayerPosition { get; set; }

    // ── 内部状态 ──
    internal NpcActorControl Actor { get; } = new();
    private readonly NpcExternalControl _externalControl = new();
    private readonly NpcLeadRelease _leadRelease = new();
    private readonly ICollisionWorld _world;
    private readonly AvoidancePlanner _planner;
    private readonly Action<NpcHandle, Vector3, float> _writePose;
    private readonly Action<NpcHandle, float>? _writeRotation;
    private readonly Action<NpcHandle, Vector3, float>? _syncHeldRoot;
    private bool _canSyncRoot;

    public NpcMotion() : this(NpcCollisionWorld.CreateNative(),
        static (npc, position, yaw) => NpcFactory.TeleportTo(npc, ToGame(position), yaw),
        Plugin.PluginInterface is { } ipc ? new NpcMeshPaths(ipc, static () => Plugin.ClientState.TerritoryType) : null)
    {
        _writeRotation = static (npc, yaw) => ((GameObject*)npc.Address)->SetRotation(yaw);
        _syncHeldRoot = static (npc, point, facing) =>
        {
            // 原版 HeldPlayers 在持有时把外部 setter 的参数保存为松手还原值。
            // 只送回刚读到的根姿态。不能调用 TeleportTo，它还会清空抱起的绘制偏移。
            var obj = (GameObject*)npc.Address;
            obj->SetPosition(point.X, point.Y, point.Z);
            obj->SetRotation(facing);
        };
    }

    internal NpcMotion(ICollisionWorld world, Action<NpcHandle, Vector3, float> writePose)
        : this(world, writePose, null) { }

    internal NpcMotion(ICollisionWorld world, Action<NpcHandle, Vector3, float> writePose, IPathProvider? paths)
    {
        _world = world;
        _planner = new(world);
        _detour = new(_planner, world);
        _guide = new(_planner, paths);
        _writePose = writePose;
    }

    private readonly GaitLatch _gait = new();
    public bool ExternalControlEnabled { get; set; } = true;
    // 临时等待只遮住跟随开关。重新应用配置时保留等待，解除后使用最新的槽位设置。
    internal bool FollowConfigured { get; private set; } = true;
    public bool FollowEnabled { get => FollowConfigured && !WaitingHere; set => FollowConfigured = value; }
    internal bool WaitingHere { get; private set; }

    internal void SetWaitingHere(bool wait)
    {
        if (WaitingHere == wait) return;
        WaitingHere = wait;
        // 丢弃呼唤、绕行与脱困请求，恢复时从现站位重新规划。外部控制权仍由 Advance 检查。
        CancelCall();
        Halt(false);
        CancelRecovery();
        ResetObstruction();
        _planner.Reset();
        _detour.Reset();
        _guide.Reset();
        _secondarySeconds = 0;
        _watchdogTime = _wallRetry = _formationRefresh = 0;
        _crossingGap = _settlingFeet = _hasHeading = false;
    }

    internal bool CanRoam => FollowEnabled && !ExternallyMoved && !Actor.Selected && !Actor.Anchored;
    internal bool CanStopFollowing => CanRoam && !IsJumping && !_crossingGap && !_settlingFeet;
    private const double SecondaryDelay = 3;
    private const string SecondaryStatus = "次到位 · 范围内连续受阻 3 秒，原地待机";
    private double _secondarySeconds;
    internal bool SecondaryReached => _secondarySeconds >= SecondaryDelay - 1e-6;

    internal void Configure(NpcSettings settings, bool hasJumpAnimation, bool mirrorPlayerJump)
    {
        FollowEnabled = settings.Follow.Enabled;
        FollowStrength = settings.Follow.FollowStrength;
        WalkLagDistance = settings.Follow.WalkDistance;
        SpeedScale = settings.Follow.SpeedScale;
        ExternalControlEnabled = settings.ExternalControlEnabled;
        AvoidanceEnabled = settings.Avoidance.Enabled;
        JumpEnabled = settings.Avoidance.AllowJump && hasJumpAnimation;
        MirrorJumpEnabled = mirrorPlayerJump && hasJumpAnimation;
    }

    // 姿势或动画锁可能在位移结束前解除。此时仍观察位移，但暂不接手播放。
    private const float ExternalReleaseHoldSeconds = 0.45f;
    private float _externalReleaseHold;
    public bool ExternallyMoved => _externalControl.IsActive || _externalReleaseHold > 0f;
    private bool _actorReleased;
    internal bool JustReleased => _externalControl.Recovering || _actorReleased;
    public bool CollisionFailed { get; private set; }
    private float _recoverTime;
    private bool _hasHeading;

    /// <summary>外部控制的最近原因，用于诊断和兼容性排查。</summary>
    public string ExternalControlReason
        => !string.IsNullOrEmpty(_externalControl.Reason)
            ? _externalControl.Reason
            : _externalReleaseHold > 0f ? "释放恢复" : string.Empty;

    /// <summary>外部控制宽限还剩多久。</summary>
    public float ExternalControlRemaining => MathF.Max(_externalControl.RemainingSeconds, _externalReleaseHold);

    /// <summary>当前速度（米/秒）。带加减速，是连续量，不是每帧重算的瞬时值。</summary>
    public float CurrentSpeed { get; private set; }

    /// <summary>水平 steering 速度。方向缓慢追随目标，避免跟随点一动 NPC 就硬折线。</summary>
    private Vector3 _horizontalVelocity;
    private float _plannedSpeed;
    /// <summary>跟随转向响应。数值越低越松弛，保留一点自然滞后。</summary>
    public float SteeringResponsiveness { get; set; } = 8.5f;

    /// <summary>当前朝向（弧度）。平滑逼近 <see cref="NpcHandle.DesiredRotation"/>。</summary>
    public float CurrentRotation { get; private set; }

    /// <summary>本帧是否真的在移动（决定要不要播走路动画）。</summary>
    public bool IsMoving { get; private set; }

    /// <summary>本帧的姿态。诊断与动画层都读它。</summary>
    public Gait CurrentGait { get; private set; } = Gait.站立;

    // 首次确认没有出口之后，重试仍属于同一轮。它与越障开关、普通卡住超时无关。
    private const double NoExitTimeout = 5;
    private double _noExitSeconds;
    private const double FurnitureTimeout = 3;
    private double _furnitureBlockedSeconds;
    private bool _furnitureBlockedThisFrame;
    private bool WaitingForExit => _noExitSeconds > 0 || _furnitureBlockedSeconds > 0;
    private enum Recovery { NoExit, Furniture, JumpFailed, Detour, Distance, Stalled }
    private Recovery? _waitingForSpawn;

    private readonly NpcDetour _detour;
    private readonly NpcRouteGuide _guide;

    // ── 无进度看门狗（v0.18.3）──
    private float   _watchdogTime;
    private float   _landingRetry;
    private float _wallRetry;
    private Vector3 _wallRetryAt;
    private bool _retryFurniture;
    private float _formationRefresh;
    private bool _movingFormation, _settlingFeet;
    private Vector3 _formationAnchor, _formationRequest, _formationPoint;
    private Vector3 _watchdogRef;

    // 跟跳只记录玩家起跳带来的垂直速度。越障使用单独的起点、落点和进度。
    private ObstacleJump? _obstacleJump;
    private float _obstacleTime;
    private enum JumpTrigger { NoRoute, LongRoute, Timeout }
    private JumpTrigger? _jumpReason;
    private double _detourSeconds, _nextHeightProbe;
    private float _detourLength;
    private bool _waitingForRoute, _retryingRoute, _towardsPlayer, _verticalWait;
    private string JumpReason => _jumpReason switch
    {
        JumpTrigger.NoRoute => "未找到绕行路线",
        JumpTrigger.LongRoute => "绕行超过 15 米",
        JumpTrigger.Timeout => _verticalWait ? "垂直等待满 3 秒" : "绕障累计满 3 秒",
        _ => "越障中"
    };
    private int _jumpAttempts;
    private Vector3 _blockedDirection;
    internal bool ObstaclePending => _waitingForSpawn != null || WaitingForExit
        || _waitingForRoute || _retryingRoute || _jumpReason != null || _jumpAttempts > 0 || DetourExpired;
    private bool _crossingGap;

    private bool _jumping;
    private float _jumpVelY;
    private float _mirrorFloor;
    private bool  _jumpFallSignaled;   // 本次滞空是否已切到下落动画（v0.18.9）
    private float _mirrorCooldown;     // 镜像跳跃自己的 0.5 秒节流，与直线受阻计时独立。
    private float _jumpRotation;       // 起跳时的朝向（v0.18.10：空中锁定——FF14 玩家跳跃也是空中朝向不变；
                                       // 每帧转向会让 SetRotation 反复重置动画状态，一次性跳跃动作就被
                                       // 反复从头重播 = 抽搐）

    /// <summary>起跳时回调（控制器把它接到动画层的 PlayJump）。</summary>
    public Action? OnJump { get; set; }

    /// <summary>起跳后转为下落时回调一次（动画层切到空中/掉落时间轴 32，v0.18.9）。</summary>
    public Action? OnJumpFalling { get; set; }

    /// <summary>落地时回调一次（动画层播落地动画 33，v0.18.9）。</summary>
    public Action? OnJumpLanded { get; set; }

    /// <summary>
    /// 是否允许越障跳跃。由动画层喂入：<b>动作表里没有跳跃动画就不许跳</b> ——
    /// 物理在飞、骨骼不动是最糟的观感（用户实测"跳一下完全没有动作"）。
    /// </summary>
    public bool JumpEnabled { get; set; }
    internal bool MirrorJumpEnabled { get; private set; }

    /// <summary>她当前是否在跳跃中（v0.18.8，镜像跳跃功能供动画层/控制器查询）。</summary>
    public bool IsJumping => _jumping || _obstacleJump.HasValue;

    /// <summary>
    /// 镜像玩家跳跃（v0.18.8 demo）：以<b>玩家实测的起跳垂直速度</b>起跳，
    /// 弧线大致与玩家一致。已在跳跃中 / 冷却未过 / 没有跳跃动画时静默忽略
    ///（控制器每帧都可能调用，靠这里的节流防连跳）。
    /// </summary>
    public bool TriggerMirrorJump(float takeoffVy)
    {
        // ⚠️ v0.18.9：不再借用避障跳跃的 2.5 秒冷却（那是给"卡住脱困跳"用的，
        // 玩家连续跳一次就被吞一次 = 用户实测"连续跳效果不好，似乎有内置冷却"）。
        // 镜像跳跃用自己 0.5 秒的短节流，只防同一次滞空内重复触发。
        if (Paused || !CanMirrorJump(takeoffVy))
            return false;

        _jumping          = true;
        _jumpVelY         = Math.Clamp(takeoffVy, 4.5f, 8f);   // 贴近玩家起跳速度，弧线才同步
        _mirrorCooldown   = 0.5f;
        _jumpFallSignaled = false;
        _jumpRotation     = CurrentRotation;                   // 空中朝向锁定（v0.18.10）
        OnJump?.Invoke();
        return true;
    }

    private bool CanMirrorJump(float impulse) => MirrorJumpEnabled && FollowEnabled && !ExternallyMoved
        && !IsJumping && _waitingForSpawn == null && _jumpAttempts == 0
        && _mirrorCooldown <= 0f && float.IsFinite(impulse) && impulse > 0f;

    // 只有可实际跟跳的这一帧允许打断自动待机。就位、挂机、说话等仍由 SetPause 独立裁决。
    internal bool ActionBlocksMovement(NpcAnimator? animator, float? impulse)
        => animator is { IsBusy: true } && !(animator.CanYieldToJump && impulse is float vy && CanMirrorJump(vy));

    private const float JumpGravity    = 18f;    // 下落加速度（米/秒²）→ 滞空约 0.6 秒

    /// <summary>就位、动作和挂机时停步。纯说话只在玩家停下时暂停。</summary>
    public bool Paused { get; set; }
    private string? _pauseReason;
    private string _navigation = "等待更新";
    private float _stillFor, _reportIn;
    private Vector3 _observed, _stillAt;

    internal void SetPause(bool settling, bool waiting, bool speaking, bool busy, bool afk = false)
    {
        _pauseReason = afk ? "坐下休息中" : settling ? "召唤就位中" : waiting ? "等待动画加载"
            : busy ? "播放动作中" : speaking && !ObstaclePending && PlayerSpeed < .3f ? "说话中" : null;
        Paused = _pauseReason != null;
    }

    internal string MovementStatus => ExternallyMoved ? $"外部接管 · {ExternalControlReason}"
        : Actor.Selected ? "本地演员控制"
        : WaitingHere ? "原地等待中"
        : _call is { } order ? order.Hold > 0 ? "呼唤已到达" : $"呼唤中 · {_navigation}"
        : Socializing ? "伙伴交谈中"
        : !FollowEnabled ? "跟随已关闭"
        : Paused ? _pauseReason ?? "动作暂停" : _waitingForSpawn != null ? _navigation
        : CollisionFailed ? "地面或碰撞采样失败，重试中"
        : _jumpReason != null ? $"{JumpReason} · {(_towardsPlayer ? "朝玩家" : "朝站位")} · {_navigation}"
        : _verticalWait ? $"{_navigation} · 垂直等待 {_detourSeconds:F2} 秒"
        : _detourLength > 0 ? $"{_navigation} · 剩余约 {_detourLength:F2} 米 · 绕障累计 {_detourSeconds:F2} 秒"
        : _detourSeconds > 0 ? $"{_navigation} · 绕障累计 {_detourSeconds:F2} 秒"
        : _navigation;

    // 依据最终读回位置判断进展。请求速度可能非零，但落点被外部插件还原，
    // 或每帧只在很小的区域来回挪动。各槽单独限频，平时不增加射线调用。
    internal void ReportStall(IPluginLog log, int slot, uint territory, MoveGoal goal, float dt)
    {
        _reportIn = Math.Max(0, _reportIn - dt);
        if (!FollowEnabled || Actor.Selected || goal.IsRoam || goal.Gait == Gait.站立
            || GoalError <= goal.StopRadius + .3f || IsJumping)
        {
            _stillFor = 0;
            return;
        }
        if (_stillFor == 0 || Vector3.DistanceSquared(_observed, _stillAt) > .01f)
        {
            _stillAt = _observed;
            _stillFor = 0;
        }
        _stillFor += Math.Min(dt, .1f);
        if (_stillFor < 1 || _reportIn > 0) return;
        _reportIn = 5;
        static string Xyz(Vector3 p) => FormattableString.Invariant($"({p.X:F2},{p.Y:F2},{p.Z:F2})");
        var sample = AvoidanceEnabled && !ExternallyMoved && !Paused
            ? InspectGround(goal.Point) : "跳过";
        var report = FormattableString.Invariant($"[SmartNpc] 跟随停步 槽={slot} 状态={MovementStatus} 时长={_stillFor:F1}s 玩家距离={PlayerGap:F2} 目标距离={GoalError:F2} 玩家速度={PlayerSpeed:F2} 避障={AvoidanceEnabled} 卡住瞬移={StuckTeleportSeconds:F1}s 区域={territory} 位置={Xyz(_observed)} 目标={Xyz(goal.Point)} 采样={sample}");
        log.Information(report);
        if (!Paused && !ExternallyMoved && AvoidanceEnabled) DiagFile.RecordStall(report);
    }

    // 只读快照，不能重置规划器的失败状态或改变本帧移动。中心射线只说明
    // 朝目标方向的命中，不代表整段通道是否可走，亦不能直接据此判定停步原因。
    private string InspectGround(Vector3 target)
    {
        try
        {
            var floor = _world.GroundHeight(_observed);
            if (!float.IsFinite(floor)) return "脚下无地面";
            var feet = _observed with { Y = floor };
            var room = _world.CanStand(feet, .25f);
            var direction = Vector3.Normalize((target - feet).Flat());
            var reach = MathF.Min(ForwardProbe, GoalError);
            string Nearest(CollisionLayer layer)
            {
                float? nearest = null;
                foreach (float height in (ReadOnlySpan<float>)[.16f, .85f, 1.6f])
                {
                    var hit = _world.Raycast(feet + Vector3.UnitY * height, direction, reach, layer);
                    if (hit.HasValue && (nearest == null || hit < nearest)) nearest = hit;
                }
                return nearest?.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) ?? "无";
            }
            // 停步后才做一次独立扫掠，区分中心射线无命中与全宽通道可走。
            // 不动本槽的规划、绕行缓存和 QueryFailed。
            var probe = new AvoidancePlanner(_world);
            var clear = probe.TryStep(NpcDetour.Probe(_observed, direction, reach), out _);
            var sweep = clear ? "可走" : probe.QueryFailed ? "采样失败" : "受阻";
            var support = clear ? "正常" : InspectSupport(feet, direction, reach);
            var scene = _world as NpcCollisionWorld;
            var mask = scene == null ? "" : $" 身体层={scene.BodyMask}";
            return FormattableString.Invariant($"地面Y={floor:F2} 净空={room} 住宅层={scene?.HousingActive == true} 前墙={Nearest(CollisionLayer.Geometry)} 家具={Nearest(CollisionLayer.Furniture)} 全宽={sweep} 支撑={support}{mask}");
        }
        catch (Exception) { return "射线不可用"; }
    }

    private string InspectSupport(Vector3 feet, Vector3 direction, float reach)
    {
        int count = (int)MathF.Ceiling(reach / .2f);
        for (int lane = -1; lane <= 1; ++lane)
        {
            var start = feet + direction.Right() * (lane * NpcDetour.BodyRadius);
            float previous = feet.Y;
            for (int i = 0; i <= count + (lane == 0 ? 2 : 0); ++i)
            {
                var travel = i <= count ? reach * i / count : reach + (i - count) * .125f;
                var point = (start + direction * travel) with { Y = previous };
                var y = _world.GroundHeight(point);
                if (!AvoidancePlanner.WithinStep(y, previous))
                    return FormattableString.Invariant($"线{lane}@{travel:F2}m({previous:F2}→{y:F2})");
                previous = y;
            }
        }
        return "正常";
    }

    /// <summary>
    /// 是否启用墙体避障（v0.17.3）。
    /// 关掉她就恢复成直线穿模；开着就会贴墙滑 / 侧向绕。
    /// </summary>
    public bool AvoidanceEnabled { get; set; } = true;

    public bool AvoidNpcs { get; set; } = true;
    internal NpcSeparation? Group { get; set; }
    internal Vector3 GroupVelocity => CanRoam && !Paused && IsMoving ? _horizontalVelocity : Vector3.Zero;

    public bool AvoidPlayer
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            _formationRefresh = 0;
        }
    } = true;

    /// <summary>重置内部状态。换区 / 重新召唤时调用，否则会带着上一段的速度继续冲。</summary>
    public void Reset()
    {
        LookAtCompanion(null);
        WaitingHere = false;
        _call = null;
        _plannedSpeed = CurrentSpeed = 0f;
        _horizontalVelocity = Vector3.Zero;
        CurrentGait     = Gait.站立;
        IsMoving        = false;
        TurnDirection   = 0;
        _canSyncRoot = false;
        _externalControl.Reset();
        _leadRelease.Reset();
        Actor.Reset();
        Actor.Ready = false;
        PlayerGap = VerticalGap = GoalError = _stillFor = _reportIn = 0;
        _navigation = "等待更新";
        _secondarySeconds = 0;
        _actorReleased = false;
        _externalReleaseHold = 0f;
        _planner.Reset();
        _detour.Reset();
        _guide.Reset();
        _gait.Reset();
        _hasHeading = false;
        YawRate = 0;
        _recoverTime = 0;
        CollisionFailed = false;
        CancelRecovery();
        _jumping        = false;
        _jumpVelY       = 0f;
        _obstacleJump = null;
        ResetObstruction();
        _crossingGap = false;
        _jumpFallSignaled = false;
        _mirrorCooldown = 0f;
        _watchdogTime   = 0f;
        _formationRefresh = _wallRetry = 0f;
        _settlingFeet = false;
        _watchdogRef    = Vector3.Zero;
    }

    /// <summary>
    /// 每帧调用。整个执行层就这一个入口。
    /// </summary>
    /// <param name="npc">她。</param>
    /// <param name="goal">决策层给的<b>世界坐标</b>目标。</param>
    /// <param name="desiredFacing">希望她面朝的方向（弧度）。
    /// <b>只在站定时才用</b>；一旦真的走起来就改成看前进方向。</param>
    /// 也可以是"看着玩家"——由调用方决定。</param>
    internal bool Update(NpcHandle npc, MoveGoal goal, float desiredFacing, float delta,
        NpcAnimator animator, SlappyInput? input, float? mirrorJump = null)
    {
        TurnDirection = 0;
        if (npc.Address == 0 || !(delta > 0) || !float.IsFinite(delta))
        {
            _furnitureBlockedSeconds = _secondarySeconds = 0;
            return false;
        }
        var go = (GameObject*)npc.Address;
        var current = ToNumerics(go->Position);
        if (!current.Dto().Valid() || !float.IsFinite(go->Rotation) || !goal.Point.Dto().Valid()
            || goal.Pace is { } pace && !pace.Dto().Valid() || !float.IsFinite(desiredFacing) || !float.IsFinite(goal.GroundY))
        {
            _furnitureBlockedSeconds = _secondarySeconds = 0;
            Halt(false);
            return false;
        }

        if (_world is NpcCollisionWorld scene)
            scene.PlayerFloorY = !goal.IsRoam && FollowEnabled && !Calling ? PlayerPosition.Y : float.NaN;
        _furnitureBlockedThisFrame = false;
        var beforeYaw = go->Rotation;
        Advance(npc, current, goal, desiredFacing, delta, animator, input, mirrorJump);
        // 包括退让成功、暂停、接管和跳跃等提前返回的帧，只有连续受阻才能累计。
        if (!_furnitureBlockedThisFrame) _furnitureBlockedSeconds = 0;
        if (!CanStopFollowing || npc.NeedsTeleport) _secondarySeconds = 0;
        if (SecondaryReached)
        {
            Halt(false);
            CancelRecovery();
            ResetObstruction();
            _watchdogTime = 0;
            _guide.Pause(0);
            _detour.Reset();
            _navigation = SecondaryStatus;
        }
        animator.ObstaclePending = ObstaclePending;

        // 面板与本帧步态使用同一个落点。接管检测仍保留 MoveTo 记录的请求值。
        var actual = ToNumerics(go->Position);
        // 用提交后读回的根朝向。被外部插件拦下的写入、行进转弯和瞬移都不算原地转身。
        // 呼唤到位时会在同一帧收齐不足一厘米的站位误差。
        var localActor = Actor.Selected && Actor.Ready && Actor.Anchored;
        if (!ExternallyMoved && !IsMoving && !IsJumping && !animator.Frozen
            && (localActor || animator.CanTurnInPlace)
            && Vector3.DistanceSquared(current, actual) <= (FacingCaller ? .000101f : 1e-8f))
        {
            var step = NormalizeAngle(go->Rotation - beforeYaw);
            // 角色面向 +Z 时，角度增加会转向 +X（角色左侧）。方向以角色自身为准。
            if (MathF.Abs(step) > .0001f) TurnDirection = -Math.Sign(step);
        }
        if (localActor)
            animator.HoldActorTimeline(Actor.Timeline, TurnDirection, delta);
        else
            animator.SetTurning(TurnDirection, delta);

        // 无动画锁的静止牵手可能超过控制宽限。若尝试的跟随步被暂存而未生效，
        // 同帧把还原位置改回原地，仍保留请求值供下一帧识别接管。
        if (_canSyncRoot && current == actual && _externalControl.WriteMissed(actual, go->Rotation))
            _syncHeldRoot!(npc, actual, go->Rotation);
        _observed = actual;
        PlayerGap = (actual - PlayerPosition).Flat().Length();
        VerticalGap = MathF.Abs(actual.Y - PlayerPosition.Y);
        GoalError = SecondaryReached ? 0 : (actual - goal.Point).Flat().Length();
        return true;
    }

    private void Advance(NpcHandle npc, Vector3 current, MoveGoal goal, float desiredFacing, float delta,
        NpcAnimator animator, SlappyInput? input, float? mirrorJump)
    {
        var go = (GameObject*)npc.Address;
        var character = (Character*)go;
        CollisionFailed = false;
        _actorReleased = false;
        _navigation = "站位已到或待机";
        var hadAnimation = _externalControl.OwnsAnimation;
        var posed = input?.OwnsPose(go->ObjectIndex) == true;
        var locked = character->Mode == CharacterModes.AnimLock;
        var observeLead = ExternalControlEnabled && !posed && !animator.Frozen && input != null
            && (input.PoseAvailable || input.LiveAvailable);
        _canSyncRoot = observeLead && _syncHeldRoot != null && npc.ObjectIndex != 0 && go->ObjectIndex != 0
            && npc.Address != NpcFactory.LocalPlayerAddress && go->ObjectKind == ObjectKind.BattleNpc
            && go->BattleNpcSubKind is BattleNpcSubKind.Pet or BattleNpcSubKind.Buddy;
        if (!observeLead)
            _leadRelease.Reset();
        else if (_leadRelease.Observe(npc, current, go->Rotation, delta, locked,
            character->Timeline.BaseOverride == 0, out var pointAtRelease, out var facingAtRelease))
        {
            _canSyncRoot = false; // 此处本来就在纠正还原点，不能把回拉后的读数再写回。
            MoveTo(npc, pointAtRelease, facingAtRelease);
            current = ToNumerics(go->Position);
        }
        else if (_canSyncRoot && (locked && _leadRelease.RootChanged || _externalControl.PositionChanged(current)))
        {
            // 原版在站立、慢行和抱起过程中可能没有 AnimLock。只同步实际外部位移，
            // 不把本插件提交的跟随步、松手后的补写或玩家的显示高度送回去。
            _syncHeldRoot!(npc, current, go->Rotation);
        }
        var state = _externalControl.BeginFrame(current, go->Rotation, delta, ExternalControlEnabled,
            posed, locked,
            character->Timeline.BaseOverride, animator.WrittenBase);
        if (_externalControl.OwnsAnimation)
            _externalReleaseHold = 0f;
        else if (hadAnimation || JustReleased)
            _externalReleaseHold = ExternalReleaseHoldSeconds;
        else
            _externalReleaseHold = MathF.Max(0f, _externalReleaseHold - delta);

        var external = ExternallyMoved;
        // 外部权威优先。被牵走后丢弃旧锚点，松手不再将人拉回原地。
        if (external || Actor.Selected || Actor.Anchored)
        {
            _call = null;
            _secondarySeconds = 0;
            CancelRecovery();
            _wallRetry = 0;
        }
        if (external) Actor.Reset();
        if (Actor.Selected || Actor.Anchored)
        {
            animator.SetControl(true, true, false);
            Halt(false);
            _obstacleJump = null;
            ResetObstruction();
            _crossingGap = false;
            _jumping = _jumpFallSignaled = npc.NeedsTeleport = false;
            _watchdogTime = YawRate = 0;
            _watchdogRef = current;
            _planner.Reset();
            _detour.Reset();
            _guide.Reset();
            _recoverTime = .45f;
            _hasHeading = true;
            _restYaw = CurrentRotation = npc.DesiredRotation = go->Rotation;
            if (!Actor.Selected)
            {
                Actor.Reset();
                _actorReleased = true;
                _externalControl.RecordInternalWrite(current, go->Rotation);
                return;
            }
            if (!Actor.Ready || animator.Frozen) return;
            var (point, yaw) = Actor.Target(current, go->Rotation);
            if (Vector3.DistanceSquared(current, point) > 1e-8f || MathF.Abs(go->Rotation - yaw) > .0001f)
                MoveTo(npc, point, yaw);
            _restYaw = CurrentRotation = npc.DesiredRotation = yaw;
            return;
        }

        animator.SetControl(external, _externalControl.OwnsAnimation, _externalReleaseHold > 0f);
        if (!_hasHeading || external)
        {
            _hasHeading = true;
            _restYaw = CurrentRotation = npc.DesiredRotation = go->Rotation;
        }
        if (external)
        {
            _horizontalVelocity = Vector3.Zero;
            _obstacleJump = null;
            ResetObstruction();
            _crossingGap = false;
            _jumping = _jumpFallSignaled = npc.NeedsTeleport = false;
            _watchdogTime = YawRate = 0;
            _watchdogRef = current;
            _planner.Reset();
            _detour.Reset();
            _guide.Reset();
            _gait.Reset();
            _plannedSpeed = 0;
            // 只在有外部位移证据并且 Slappy 正在同步玩家步态时修正战斗走跑。
            if (!posed && ExternalControlEnabled && input is { ArmedMovement: > 0 }
                && (input.PoseAvailable || input.LiveAvailable)
                // 停步或瞬移后位置接管仍可有效，但已没有可跟播的步态。
                && state.Gait is NpcGait.Walk or NpcGait.Run
                && state.Reason is ControlReason.ExternalPosition or ControlReason.ExternalPositionAndRotation)
                animator.NormalizeLedMovement(input.ArmedMovement);
            CurrentSpeed = state.ExternalSpeed;
            CurrentGait = ToGait(state.Gait);
            IsMoving = CurrentGait != Gait.站立;
            _recoverTime = 0.45f;
            return;
        }

        var dt = MathF.Min(0.1f, delta);
        _recoverTime = MathF.Max(0, _recoverTime - dt);
        // 社交转身会提前返回，不能把上一帧的瞬移标记留给台词层。
        if (WaitingHere) npc.NeedsTeleport = false;
        if (!Calling && !animator.Frozen && mirrorJump.HasValue && TriggerMirrorJump(mirrorJump.Value))
            _mirrorFloor = current.Y;
        try
        {
            if (_call is { } order && !IsJumping)
            {
                AdvanceCall(order, npc, go, current, animator, dt);
                return;
            }
            if (SocialPoint is { } partner && Socializing && !IsJumping && !animator.Frozen)
            {
                Halt(false);
                if (animator.CanTurnInPlace) FacePoint(npc, current, partner, dt);
                return;
            }
            if (!FollowEnabled || Paused || goal.IsRoam || !JumpEnabled || !AvoidanceEnabled || _jumping)
                ResetObstruction();
            if (_obstacleJump is { } jump)
                AdvanceObstacleJump(npc, current, jump, dt);
            else
                UpdateCore(npc, go, current, goal, desiredFacing, dt, animator);
        }
        catch (CollisionUnavailableException)
        {
            Halt(true);
        }
    }

    private static Gait ToGait(NpcGait value) => value switch
    {
        NpcGait.Run => Gait.奔跑,
        NpcGait.Walk => Gait.行走,
        _ => Gait.站立
    };

    private void Halt(bool queryFailed)
    {
        CollisionFailed = queryFailed;
        YawRate = 0;
        _horizontalVelocity = Vector3.Zero;
        _plannedSpeed = CurrentSpeed = 0;
        IsMoving = false;
        CurrentGait = Gait.站立;
        _gait.Reset();
        // 采样失败时不移动。保留无进度计时，超时后仍须独立验证玩家附近的地面与路径。
        if (queryFailed)
        {
            ResetObstruction();
            _guide.Pause(0);
            _detour.Reset();
            _noExitSeconds = 0;
        }
    }

    /// <summary>
    /// 写位置 + 朝向，并记下"我们请求的值"（v0.18.69.33）。
    /// </summary>
    /// <remarks>
    /// 被 Slappy &amp; Grabby 牵着 / 抱着时，它的 SetPosition / SetRotation 钩子会把别的插件的
    /// 写入吞掉（只记成"服务器位置"，不真的写进去）。这里记的是<b>请求值</b>而不是回读值——
    /// 下一帧开头真实位置 / 朝向对不上请求值，就是外部接管（见 <see cref="UpdateCore"/> 开头的比对）。
    /// </remarks>
    private void MoveTo(NpcHandle npc, Vector3 worldPos, float rotation)
    {
        _writePose(npc, worldPos, rotation);
        _externalControl.RecordInternalWrite(worldPos, rotation);
        var obj = (GameObject*)npc.Address;
        _leadRelease.RecordPlacement(npc, ToNumerics(obj->Position), obj->Rotation);
    }

    private void CommitFacing(NpcHandle npc, Vector3 current)
    {
        var gameObject = (GameObject*)npc.Address;
        if (MathF.Abs(NormalizeAngle(CurrentRotation - gameObject->Rotation)) <= .0001f) return;
        // 原地只写角度，不重写位置和绘制偏移。自定义姿态写入器也复用相同的方向与位置。
        if (_writeRotation != null)
        {
            _writeRotation(npc, CurrentRotation);
            _externalControl.RecordInternalWrite(current, CurrentRotation);
            _leadRelease.RecordPlacement(npc, ToNumerics(gameObject->Position), gameObject->Rotation);
        }
        else MoveTo(npc, current, CurrentRotation);
    }

    private void ResetObstruction()
    {
        _detourSeconds = 0;
        _verticalWait = false;
        ClearRouteState();
    }

    // 站位正上方或下方的等待只用于验栏，不能带入绕行的瞬移计时。
    private void CountObstruction(float dt, bool vertical = false)
    {
        if (_verticalWait != vertical) ResetObstruction();
        _verticalWait = vertical;
        _detourSeconds += dt;
    }

    // 放弃一段越障接近路线时仍保留本轮遇阻时间。
    private void ClearRouteState()
    {
        _nextHeightProbe = 0;
        _detourLength = 0;
        _waitingForRoute = _retryingRoute = false;
        _jumpReason = null;
        _jumpAttempts = 0;
        _blockedDirection = default;
    }

    private bool TimedOut => _detourSeconds >= ObstacleJump.DetourTimeout - 1e-6;
    private bool DetourExpired => !_verticalWait && _detourSeconds >= ObstacleJump.DetourTeleportSeconds - 1e-6;

    private JumpTrigger? CheckDetour(Vector3 current, Vector3 target, bool hasRoute)
    {
        _waitingForRoute = !hasRoute && (_detour.Searching || _guide.Waiting);
        _retryingRoute = !hasRoute && !_waitingForRoute && !TimedOut;
        _detourLength = !hasRoute ? 0 : _guide.Following ? _guide.RemainingDistance(current, target)
            : _detour.RemainingDistance(current, target);
        // 高墙等无法越过的目标不必每帧都对两个方向做分层射线。
        if (_detourSeconds < _nextHeightProbe) return null;
        if (TimedOut) return JumpTrigger.Timeout;
        if (!hasRoute) return _waitingForRoute ? null : JumpTrigger.NoRoute;
        return !_guide.FollowingMtr && _detourLength > ObstacleJump.MaxDetourLength ? JumpTrigger.LongRoute : null;
    }

    // 转角处的下一段往往和玩家方向相反，不能把该段切线用作起跳方向。
    private ObstacleJump? JumpLine(Vector3 current, Vector3 target, float ahead)
    {
        var delta = (target - current).Flat();
        var distance = delta.Length();
        if (!float.IsFinite(distance) || distance <= .001f || ahead <= 0) return null;
        var dir = delta / distance;
        if (_jumpAttempts > 0 && Vector3.Dot(_blockedDirection, dir) < .5f) return null;
        var reach = MathF.Min(distance, ahead);
        var near = MathF.Min(reach, ForwardProbe + NpcDetour.BodyRadius);
        if (!ObstacleJump.TryBarrier(_world, current, dir, near, out var barrier)
            && !(reach > near && ObstacleJump.TryBarrier(_world, current, dir, reach, out barrier)))
            return null;
        if (barrier >= reach) return null;
        // 退离墙面绕行后可能已离栏杆数米。只沿能正常落脚的直线靠近，不跨空洞。
        if (barrier > near && !_planner.TryStep(NpcDetour.Probe(current, dir, ForwardProbe), out _))
            return null;
        return new(current, dir, MathF.Min(reach, ObstacleJump.Reach), barrier);
    }

    // 返回 true 代表已起跳；距离尚远时只切换到直线，沿用正常的扫掠、落脚和玩家间距校验。
    private bool TryObstacleJump(NpcHandle npc, Vector3 current, MoveGoal goal, float ahead, float dt,
        JumpTrigger reason, ref Vector3 dir, ref float segmentLimit)
    {
        var line = JumpLine(current, goal.Point, ahead);
        _towardsPlayer = line == null;
        if (_towardsPlayer && !_planner.QueryFailed)
            line = JumpLine(current, PlayerPosition, (PlayerPosition - current).Flat().Length());
        if (_planner.QueryFailed) { Halt(true); return true; }
        if (line is not { } jump)
        {
            _jumpReason = null;
            _jumpAttempts = 0;
            // 等待重试时的验高节流不能推迟跨过 3 秒的那一帧。
            _nextHeightProbe = TimedOut ? _detourSeconds + .2
                : Math.Min(_detourSeconds + .2, ObstacleJump.DetourTimeout - 1e-6);
            return false;
        }

        _guide.Pause(0);
        _detour.Reset();
        _jumpReason = reason;
        _waitingForRoute = _retryingRoute = false;
        _watchdogTime = 0;
        _noExitSeconds = 0;
        _watchdogRef = current;
        dir = jump.Direction;
        if (jump.Barrier > ForwardProbe + NpcDetour.BodyRadius)
        {
            segmentLimit = jump.Barrier - ForwardProbe;
            return false;
        }

        Halt(false);
        _blockedDirection = dir;
        _obstacleTime = 0;
        _jumpAttempts++;
        _obstacleJump = jump;
        _restYaw = CurrentRotation = npc.DesiredRotation = MathF.Atan2(dir.X, dir.Z);
        OnJump?.Invoke();
        AdvanceObstacleJump(npc, current, jump, dt);
        return true;
    }

    private void AdvanceObstacleJump(NpcHandle npc, Vector3 current, ObstacleJump jump, float delta)
    {
        var t = _obstacleTime + delta / ObstacleJump.Duration;
        if (t >= 1 - .00001f) t = 1;
        // 紧贴矮栏时脚刚离地就会碰栏。只停这一帧的水平步，升高后仍可前进，
        // 不追补被挡住的距离，以免恢复时突进或越过玩家。
        var next = jump.Step(current, _obstacleTime, t);
        bool blocked;
        try { blocked = !ClearsPlayer(current, next) || jump.HitsWall(_world, current, next); }
        catch (CollisionUnavailableException) { blocked = true; }
        if (blocked) next = current with { Y = next.Y };
        if (_obstacleTime < .5f && t >= .5f) OnJumpFalling?.Invoke();
        _obstacleTime = t;
        _horizontalVelocity = (next - current).Flat() / delta;
        _plannedSpeed = CurrentSpeed = _horizontalVelocity.Length();
        CurrentGait = MovingGait(Gait.奔跑, CurrentSpeed);
        IsMoving = CurrentSpeed > 0;
        YawRate = 0;
        _navigation = $"第 {_jumpAttempts} 次越障{(blocked ? "，前方受阻" : "")}";
        MoveTo(npc, next, CurrentRotation);
        if (t < 1) return;
        _obstacleJump = null;
        _watchdogRef = next;
        OnJumpLanded?.Invoke();
        // 按实际跨过本次障碍判断，不能因落地帧恰好能挪一步而忘掉前两次失败。
        if (Vector3.Dot(next - jump.Start, jump.Direction) > jump.Barrier)
        {
            ResetObstruction();
            _crossingGap = true;
        }
        else if (!Calling && _jumpAttempts >= ObstacleJump.Attempts)
        {
            RecoverAtSpawn(npc, Recovery.JumpFailed);
        }
    }

    private void CancelRecovery()
    {
        _waitingForSpawn = null;
        _furnitureBlockedSeconds = _noExitSeconds = 0;
        _landingRetry = 0;
    }

    // 所有自动传送共用一个等待状态。找不到安全落点时不再执行旧路线或发出新移动。
    private void RecoverAtSpawn(NpcHandle npc, Recovery cause)
    {
        Halt(false);
        if (_waitingForSpawn == null)
        {
            _waitingForSpawn = cause;
            _furnitureBlockedSeconds = _noExitSeconds = _watchdogTime = _landingRetry = 0;
            _settlingFeet = _crossingGap = false;
            ResetObstruction();
            _guide.Pause(0);
            _detour.Reset();
        }
        var reason = cause switch
        {
            Recovery.NoExit => "暂未找到出口满 5 秒",
            Recovery.Furniture => "家具退让受阻满 3 秒",
            Recovery.JumpFailed => "越障失败 3 次",
            Recovery.Detour => "绕障满 13 秒",
            Recovery.Distance => "跟随距离或高度超限",
            _ => "跟随卡住"
        };
        npc.NeedsTeleport = false;
        _navigation = $"{reason}，等待安全出生点";
        if (Paused) return;
        npc.NeedsTeleport = TryResummonNearPlayer(npc,
            cause is Recovery.NoExit or Recovery.Furniture or Recovery.JumpFailed or Recovery.Detour, out var alreadyThere);
        if (npc.NeedsTeleport) _navigation = $"{reason}，已在玩家附近重新落地";
        else if (alreadyThere)
        {
            CancelRecovery();
            _navigation = "已在安全出生点";
        }
        else CollisionFailed = _planner.QueryFailed;
    }

    private float MirrorFloor(Vector3 point)
    {
        var y = _world.GroundHeight(point);
        if (!float.IsFinite(y) && _crossingGap) return _mirrorFloor;
        return float.IsFinite(y) ? y : throw new CollisionUnavailableException("No valid floor");
    }

    private bool TryFollowStep(Vector3 current, Vector3 direction, float distance, MoveGoal goal,
        bool direct, out Vector3Dto feet, out bool crossing, out bool beyondLimit)
    {
        crossing = beyondLimit = false;
        if (_planner.TryStep(NpcDetour.Probe(current, direction, distance), out feet, out var groundBlocked)) return true;
        if (!direct || goal.IsRoam || (_planner.QueryFailed && !groundBlocked)) return false;
        var end = current + direction * distance;
        if (!groundBlocked && (_world is not NpcCollisionWorld { SolidProbe: not null }
            || !float.IsFinite(FollowTerrain.EdgeSupport(_world, end, direction, _world.GroundHeight(end)))))
            return false;
        if (_crossingGap && _planner.QueryFailed) _planner.Reset();
        // 跟随高度超限时可以找楼梯绕行，不能把落差本身当成一堵墙连续起跳。
        if (MathF.Abs(current.Y - goal.GroundY) > FollowHeightLimit)
        {
            beyondLimit = true;
            ResetObstruction();
            return false;
        }
        if (!FollowTerrain.TryCross(_world, current, direction, distance,
                goal.GroundY, FollowHeightLimit, _crossingGap, out var height)) return false;
        if (_world is NpcCollisionWorld { SolidProbe: not null } scene
            && !scene.CanStand(end with { Y = height }, NpcDetour.BodyRadius)) return false;
        feet = (end with { Y = height }).Dto();
        crossing = true;
        return true;
    }

    private void UpdateCore(NpcHandle npc, GameObject* gameObject, Vector3 current,
        MoveGoal goal, float desiredFacing, float deltaTime, NpcAnimator animator)
    {
        var animationReady = !animator.Frozen;
        if (FollowEnabled && AvoidanceEnabled && !_jumping && !goal.IsRoam
            && float.IsFinite(PlayerPosition.X) && float.IsFinite(PlayerPosition.Y) && float.IsFinite(PlayerPosition.Z))
            _guide.Sample(PlayerPosition, deltaTime);
        else
            _guide.Reset();
        if (!FollowEnabled && !Calling && !_jumping)
        {
            _secondarySeconds = 0;
            _crossingGap = false;
            Halt(false);
            npc.NeedsTeleport = false;
            CancelRecovery();
            _watchdogTime = 0;
            _detour.Reset();
            return;
        }
        var toTarget = new Vector3(goal.Point.X - current.X, 0f, goal.Point.Z - current.Z);
        var distance = toTarget.Length();

        // ── 瞬移兜底 ──
        // 优先于一切：跑图 / 传送之后慢慢挪既跟不上又难看。
        _landingRetry = MathF.Max(0, _landingRetry - deltaTime);
        _wallRetry = MathF.Max(0, _wallRetry - deltaTime);
        _formationRefresh = MathF.Max(0, _formationRefresh - deltaTime);
        var heightGap = MathF.Abs(goal.GroundY - current.Y);
        var heightPending = !goal.IsRoam && goal.Gait != Gait.站立 && heightGap > goal.VerticalArriveDistance;
        var insideRadius = distance <= goal.StopRadius;
        var needsFollow = !goal.IsRoam && goal.Gait != Gait.站立 && (!insideRadius || heightPending);
        // 本帧先预留时间，确定为正常跟随后立即清零。独立于越障开关和无出口重试周期。
        _secondarySeconds = needsFollow && goal.InSecondaryRange && !Paused && animationReady && CanStopFollowing
            ? _secondarySeconds + deltaTime : 0;
        if (!needsFollow || _waitingForSpawn == Recovery.Furniture && !AvoidanceEnabled)
            CancelRecovery();
        else if (_waitingForSpawn is { } reason)
        {
            if (reason == Recovery.Furniture) _secondarySeconds = 0;
            else if (SecondaryReached) return;
            RecoverAtSpawn(npc, reason);
            return;
        }
        if (Paused || _jumping || !AvoidanceEnabled) _noExitSeconds = 0;
        if (goal.SecondaryArrival)
        {
            // 旧路线即使已经等到脱困时限，也不能把已到位的 NPC 再拉回出生点。
            _navigation = SecondaryStatus;
            _watchdogTime = 0;
        }

        // ⚠️ v0.17.2：瞬移分支也必须遵守"做动作就不移动"。
        // 这条分支在旧代码里**完全没检查 Paused** —— 于是只要玩家跑远 / 上下楼，
        // 她就会一边保持表情姿态一边被瞬移过去，正是用户说的"又开始边走边做动作"，
        // 而且它专挑高差大的时候发作（和瞬移出问题的场景完全重合，很容易混淆）。
        if (needsFollow && !Paused && !_jumping && _recoverTime == 0
            && !ObstaclePending && !SecondaryReached
            && (distance > TeleportDistance || heightGap > MathF.Max(TeleportHeight, FollowHeightLimit)))
        {
            RecoverAtSpawn(npc, Recovery.Distance);
            return;
        }

        npc.NeedsTeleport = false;

        // 这里只判断本帧是否有资格计时，等规划器确定仍在绕障后再累计。
        var tracking = needsFollow && !Paused && !_jumping && JumpEnabled && AvoidanceEnabled && animationReady;
        if (!tracking) ResetObstruction();

        // 镜像跳跃节流倒计时（v0.18.9）
        if (_mirrorCooldown > 0f)
            _mirrorCooldown -= deltaTime;

        // ── 无进度看门狗（v0.18.3）──
        //
        // 与"她为什么没走"完全解耦的最后一道保险：不管是因为避障误判、
        // 绕行失败、动作停顿叠加还是状态机死角 —— 只要「目标还需要移动、
        // 人却长时间没挪窝」，就强制脱困（瞬移到玩家身边）。
        //
        // 阈值取 StuckTeleportSeconds + 2：比避障分支里那几条兜底更晚触发，
        // 让"有明确原因的卡住"先走自己的出路，这里只兜真正的无解情况。
        // 待机/观望（目标=自己脚下）不累计 —— 她本来就该站着。
        var flatNow = new Vector3(current.X, 0f, current.Z);

        if (goal.IsRoam || Paused || !FollowEnabled || ObstaclePending || _recoverTime > 0 || (flatNow - _watchdogRef).LengthSquared() > 0.16f     // 挪过 0.4 米 = 有进度
            || !heightPending && distance <= goal.StopRadius + 0.3f
            || _jumping)                                          // 跳跃中，位置本来就在变
        {
            _watchdogRef  = flatNow;
            _watchdogTime = 0f;
        }
        else
        {
            _watchdogTime += deltaTime;

            if (!SecondaryReached && StuckTeleportSeconds > 0f && _watchdogTime > StuckTeleportSeconds + 2f)
            {
                RecoverAtSpawn(npc, Recovery.Stalled);
                return;
            }
        }

        // 高差超限时继续走到站位中心，不能被水平减速和步长裁剪提前截停。
        // 已在跨落差的最后一段时保留原地竖直插值，不沿零长度方向探路。
        var finishHeight = heightPending && (distance <= .001f || insideRadius && _crossingGap);
        if (finishHeight && SecondaryReached) return;
        if (heightPending && !_crossingGap && !finishHeight)
            goal = goal with { StopRadius = 0, FollowRadius = 0 };
        // 正好在站位上方或下方时没有水平朝向。满 3 秒后仍可沿玩家方向验栏，
        // 不能仅凭楼层高度起跳，也不能用零长度的队形向量限制接近栏杆的步长。
        var dir = Vector3.Zero;
        var segmentLimit = float.PositiveInfinity;
        if (finishHeight && tracking)
        {
            if (!_crossingGap && heightGap <= FollowHeightLimit) CountObstruction(deltaTime, vertical: true);
            else ResetObstruction();
        }
        if (finishHeight && !_crossingGap && tracking && TimedOut && heightGap <= FollowHeightLimit
            && _detourSeconds >= _nextHeightProbe && AvoidancePlanner.WithinStep(_world.GroundHeight(current), current.Y)
            && TryObstacleJump(npc, current, goal, 0, deltaTime, JumpTrigger.Timeout, ref dir, ref segmentLimit))
            return;
        var verticalApproach = float.IsFinite(segmentLimit);
        var wantedGait = verticalApproach ? goal.Gait : ResolveGait(goal.Gait, distance, goal);
        var stopped = Paused || (!FollowEnabled && !Calling) || wantedGait == Gait.站立 || finishHeight && !verticalApproach;

        if (stopped)
        {
            if (finishHeight)
            {
                _waitingForRoute = _retryingRoute = false;
                _detourLength = 0;
                _navigation = "垂直距离未到位";
            }
            _guide.Pause(deltaTime);
            if (goal.SecondaryArrival || !Paused || !FollowEnabled) _detour.Reset();
            _gait.Reset();
            _plannedSpeed = CurrentSpeed = 0f;
            _horizontalVelocity = Vector3.Zero;
            IsMoving     = false;
            CurrentGait  = Gait.站立;

            // v0.18.8 demo：镜像跳跃在**站定状态**下也要跑垂直物理 ——
            // 否则站着触发跳跃只有动画没有位移（悬在半空定格到落地为止）。
            // 移动中的跳跃由下方主流程的正常积分处理，这里只兜站定的情况。
            if (_jumping)
            {
                var jx = gameObject->Position.X;
                var jy = gameObject->Position.Y;
                var jz = gameObject->Position.Z;

                var jGround = MirrorFloor(current);
                _jumpVelY -= JumpGravity * deltaTime;
                var jumpY  = jy + _jumpVelY * deltaTime;

                // v0.18.9：下落/落地信号（与移动路径同款）
                if (!_jumpFallSignaled && _jumpVelY < 0f)
                {
                    _jumpFallSignaled = true;
                    OnJumpFalling?.Invoke();
                }

                if (_jumpVelY < 0f && jumpY <= jGround)
                {
                    _jumping          = false;
                    _jumpFallSignaled = false;
                    OnJumpLanded?.Invoke();
                    MoveTo(npc, new Vector3(jx, jGround, jz), _jumpRotation);
                }
                else
                {
                    MoveTo(npc, new Vector3(jx, jumpY, jz), _jumpRotation);
                }
                return;
            }

            // 水平站位先到时，仍需把大落差的最后一段高度走完。
            if ((_crossingGap || finishHeight) && !Paused && FollowEnabled && !goal.IsRoam && heightGap <= FollowHeightLimit)
            {
                var y = FollowTerrain.Height(_world, current, goal.GroundY);
                if (!float.IsFinite(y) && _crossingGap) y = goal.GroundY;
                else if (MathF.Abs(y - current.Y) < .001f) _crossingGap = false;
                if (MathF.Abs(y - current.Y) > (finishHeight ? 0 : .001f)
                    && MathF.Abs(y - current.Y) <= FollowHeightLimit
                    && (_crossingGap || AvoidancePlanner.WithinStep(y, current.Y)))
                {
                    MoveTo(npc, current with { Y = ApproachHeight(current.Y, y, deltaTime) }, CurrentRotation);
                    return;
                }
            }

            // 表情、落地或坐姿占用身体时先保持朝向，等能迈步时再转。
            if (animator.CanTurnInPlace)
            {
                RotateTowards(npc, desiredFacing, deltaTime, Gait.站立);
                CommitFacing(npc, current);
            }
            return;
        }

        var previousSpeed = _plannedSpeed;
        if (!verticalApproach) dir = PlanDirection(current, goal, deltaTime);
        var movingSpot = goal.Pace is { } pace && pace.LengthSquared() > .04f;
        // 固定目标只走到到位圈。圈外的墙不应阻止 NPC 靠近站位。
        var ahead = movingSpot ? MathF.Max(distance, _plannedSpeed * .25f) : distance - goal.StopRadius;
        var guided = false;
        if (_jumping || !AvoidanceEnabled) _detour.Reset();
        else if (!verticalApproach)
        {
            // 无出口计时中仍要检测新打开的侧门。真正等待出生点时已在前面返回。
            if (previousSpeed == 0 && (!ObstaclePending || WaitingForExit) && !_crossingGap
                && RecoverContact(npc, current, dir, deltaTime, needsFollow && animationReady)) return;
            if (_settlingFeet && SettleFeet(npc, current, deltaTime)) return;
            // 搜索期间也看直路，临时障碍移开即可起步。已有路线由 Steer 判断何时抄近路。
            bool beyondLimit = false;
            var blocked = _jumpReason != null || _guide.Following || _detour.Walking ||
                !TryFollowStep(current, dir, Math.Clamp(ahead, .01f, ForwardProbe), goal, true, out _, out _, out beyondLimit);
            if (!blocked)
            {
                _detour.Reset();
                ResetObstruction();
            }
            if (!blocked || _detour.Walking) _guide.Pause(deltaTime);
            if (_planner.QueryFailed) { Halt(true); return; }
            if (blocked && !_detour.Walking && !_crossingGap && SettleFeet(npc, current, deltaTime)) return;
            var canJump = tracking && !beyondLimit;
            if (!canJump) ResetObstruction();
            if (blocked && _jumpReason != null && SecondaryReached) return;
            if (blocked && canJump && _jumpReason is { } reason &&
                TryObstacleJump(npc, current, goal, ahead, deltaTime, reason, ref dir, ref segmentLimit)) return;

            var hasRoute = false;
            if (blocked && _jumpReason == null)
            {
                if (!goal.IsRoam && !_detour.Walking)
                {
                    guided = _guide.TryGuide(current, goal.Point, deltaTime, DetourDuration, out dir, out segmentLimit);
                    if (_planner.QueryFailed) { Halt(true); return; }
                    if (guided) _detour.Reset();
                }
                hasRoute = guided || _detour.Steer(current, goal.Point, movingSpot ? 0 : goal.StopRadius,
                    deltaTime, DetourDuration, DetourCooldown, out dir, out segmentLimit);
                if (_planner.QueryFailed) { Halt(true); return; }
                // 两种规划器都可能在本帧交还直路。即使恰逢超时也应先恢复跟随。
                if (hasRoute && !_guide.Following && !_detour.Walking)
                    ResetObstruction();
                else if (SecondaryReached)
                    return; // 同帧确认仍在绕行或寻路，次到位优先于越障和瞬移。
                else if (canJump)
                {
                    CountObstruction(deltaTime);
                    if (DetourExpired)
                    {
                        _detourLength = 0;
                        RecoverAtSpawn(npc, Recovery.Detour);
                        return;
                    }
                    if (CheckDetour(current, goal.Point, hasRoute) is { } trigger &&
                        TryObstacleJump(npc, current, goal, ahead, deltaTime, trigger, ref dir, ref segmentLimit)) return;
                }
            }
            if (blocked && !hasRoute && _jumpReason == null)
            {
                Halt(false);
                // 第一次搜索尚未结束不能算无路。确认无路后，重试不能反复重置期限。
                var searching = _detour.Searching || _guide.Waiting;
                _navigation = _waitingForRoute ? "寻找绕行路线"
                    : searching ? "正在寻找绕行路线" : "暂未找到出口，等待重试";
                if (!goal.IsRoam && (!searching || _noExitSeconds > 0))
                {
                    _noExitSeconds += deltaTime;
                    _navigation = $"暂未找到出口，等待重试 · {_noExitSeconds:F2} / 5 秒";
                    if (_noExitSeconds >= NoExitTimeout - 1e-6)
                        RecoverAtSpawn(npc, Recovery.NoExit);
                }
                return;
            }
        }
        _noExitSeconds = 0;

        // 路径转角直接切换速度方向，防止上一段的惯性将实际步子推回墙里。
        var detouring = float.IsFinite(segmentLimit);
        if (detouring)
        {
            // 沿已验过的折线走。移动目标的前向限幅可能把横移或后退截成零，
            // 也可能把斜向路段投到墙上。跟随速度只在回到直路后参与转向。
            var approachPlayer = _jumpReason != null && _towardsPlayer && heightPending;
            if (approachPlayer) goal = goal with { Point = PlayerPosition };
            if (movingSpot || approachPlayer)
            {
                _plannedSpeed = previousSpeed;
                goal = goal with { Pace = null, StopRadius = 0 };
                PlanDirection(current, goal, deltaTime);
            }
            _horizontalVelocity = dir * _plannedSpeed;
        }
        var displacement = PlanStep(current, goal, dir, deltaTime);
        if (displacement.LengthSquared() > segmentLimit * segmentLimit)
            displacement = Vector3.Normalize(displacement) * segmentLimit;
        // 先按自己的目标、速度和路线限长，再让行。任何改向仍需通过原有的落脚和墙体检查。
        bool yielding = false;
        var alternative = Vector3.Zero;
        if (AvoidNpcs && Group is { } group && !_jumping && !_crossingGap && _jumpReason == null)
        {
            var adjusted = group.Steer(this, current, displacement, deltaTime,
                movingSpot || detouring || heightPending ? null : goal.Point with { Y = goal.GroundY }, out alternative);
            if (adjusted != displacement)
            {
                if (adjusted.LengthSquared() < 1e-10f)
                {
                    Halt(false);
                    _navigation = "给其他 NPC 让行";
                    _watchdogTime = 0;
                    return;
                }
                yielding = true;
                displacement = adjusted;
                _horizontalVelocity = adjusted / deltaTime;
            }
        }
        var step = displacement.Length();
        var moveDir = step > 1e-6f ? displacement / step : dir;
        var next = current + moveDir * step;
        float groundY;
        bool crossing = false;
        if (!_jumping && AvoidanceEnabled)
        {
            // 贴墙恢复全宽后，向玩家外侧退的分量可能又把脚步推回墙里。
            // 仅此时尝试等长的切向步，仍需通过完整扫掠及下方的玩家间距复核。
            bool beyondLimit = false;
            var feet = step > 0 && TryFollowStep(current, moveDir, step, goal, !detouring, out var landing, out crossing, out beyondLimit)
                ? landing : null;
            if (feet == null && !_planner.QueryFailed && alternative.LengthSquared() > 1e-10f
                && TryFollowStep(current, Vector3.Normalize(alternative), alternative.Length(), goal,
                    !detouring, out landing, out crossing, out beyondLimit))
            {
                feet = landing;
                step = alternative.Length();
                moveDir = alternative / step;
                next = current + alternative;
                _horizontalVelocity = alternative / deltaTime;
            }
            var away = (current - PlayerPosition).Flat();
            if (AvoidPlayer && feet == null && step > 0 && !_planner.QueryFailed && away.LengthSquared() is > .000001f and < (PlayerAvoidanceDistance * PlayerAvoidanceDistance))
            {
                var tangent = PassingSide(current, away, Vector3.Normalize(away), goal);
                if (!_planner.QueryFailed && _planner.TryStep(NpcDetour.Probe(current, tangent, step), out landing))
                {
                    feet = landing;
                    moveDir = tangent;
                    next = current + moveDir * step;
                    _horizontalVelocity = moveDir * (step / deltaTime);
                }
            }
            if (feet == null)
            {
                _guide.Pause(0);
                if (_jumpReason != null) ClearRouteState();
                _navigation = step <= 0 ? "减速让行" : "落脚点受阻，重新寻路";
                _detour.Reset();
                Halt(_planner.QueryFailed);
                return;
            }
            groundY = feet.Y;
        }
        else
        {
            // 空中也检测墙体与净空，受阻后只进行垂直运动。
            if (_jumping && AvoidanceEnabled && step > 0
                && _world is NpcCollisionWorld scene && !scene.AirClear(current, moveDir, step, _jumpVelY * deltaTime))
            {
                next = current;
                step = 0;
            }
            // 关闭避障仍允许跟过断面，不把一个缺失的地面样本当成整帧失败。
            groundY = !_jumping && !goal.IsRoam ? FollowTerrain.Height(_world, next, goal.GroundY)
                : _world.GroundHeight(next);
            if (!_jumping && !goal.IsRoam && !AvoidancePlanner.WithinStep(groundY, current.Y))
            {
                if (!float.IsFinite(groundY)) groundY = goal.GroundY;
                if (heightGap > FollowHeightLimit || MathF.Abs(groundY - current.Y) > FollowHeightLimit)
                {
                    Halt(false);
                    _navigation = "超过跟随落差上限";
                    return;
                }
                crossing = true;
            }
            if (_jumping && !float.IsFinite(groundY) && !goal.IsRoam &&
                (_crossingGap || MathF.Abs(_mirrorFloor - goal.GroundY) <= FollowHeightLimit))
            {
                _crossingGap = true;
                groundY = _mirrorFloor;
            }
            if (!float.IsFinite(groundY)) throw new CollisionUnavailableException("No valid floor");
            if (_jumping && (groundY > current.Y + 0.4f || groundY < current.Y - 3f))
            {
                next = current;
                step = 0;
                groundY = MirrorFloor(current);
            }
        }
        var clearOfPlayer = ClearsPlayer(current, next);
        if (_jumping && !clearOfPlayer)
        {
            // 玩家突然折返时仍须继续下落。
            next = current;
            step = 0;
            groundY = MirrorFloor(current);
        }
        else if (!clearOfPlayer)
        {
            if (_jumpReason != null) ClearRouteState();
            _navigation = "给玩家让行";
            _guide.Pause(0);
            _detour.Reset();
            Halt(false);
            return;
        }
        RotateTowards(npc, MathF.Atan2(moveDir.X, moveDir.Z), deltaTime, wantedGait);

        float targetY;
        if (_jumping)
        {
            // ── 跳跃抛物线（v0.17.8）──
            // 欧拉积分：每帧 Y += 速度×dt，速度 -= 重力×dt。
            // 位置每帧经 TeleportTo 写回，下一帧的 current.Y 就是上一帧的积分值。
            _jumpVelY -= JumpGravity * deltaTime;
            var jumpY  = current.Y + _jumpVelY * deltaTime;

            // v0.18.9：垂直速度转负（到顶开始下落）→ 通知动画层切空中/掉落时间轴
            if (!_jumpFallSignaled && _jumpVelY < 0f)
            {
                _jumpFallSignaled = true;
                OnJumpFalling?.Invoke();
            }

            if (_jumpVelY < 0f && jumpY <= groundY)
            {
                // 落地：交回贴地逻辑，并通知动画层播落地动画
                _jumping          = false;
                _jumpFallSignaled = false;
                OnJumpLanded?.Invoke();
                targetY = groundY;
            }
            else
            {
                targetY = jumpY;
            }
        }
        else
        {
            // 恢复普通探地后的最后 40 cm 仍须限速，避免落地瞬间跳变。
            crossing |= _crossingGap && MathF.Abs(groundY - current.Y) > .001f;
            _crossingGap = crossing && (MathF.Abs(groundY - current.Y) > .001f ||
                !AvoidancePlanner.WithinStep(_world.GroundHeight(next), groundY));
            // 仅平滑脚下的小起伏。跑上连续台阶时不能让高度误差累积到下一阶。
            var lag = (current.Y - groundY) * MathF.Exp(-8f * deltaTime);
            targetY = crossing ? ApproachHeight(current.Y, groundY, deltaTime, step)
                : groundY + Math.Clamp(lag, -.08f, .08f);
            // 上家具时先抬脚再前进，包括普通步高内的矮台。普通地形仍使用坡面平滑。
            if (targetY < groundY - .001f && _world is NpcCollisionWorld { SolidProbe: not null } room
                && (FollowTerrain.OnFurniture(room, next, groundY)
                    || crossing && MathF.Abs(FollowTerrain.EdgeSupport(room, next, moveDir, room.GroundHeight(next))
                        - groundY) < .01f))
            {
                targetY = ApproachHeight(current.Y, groundY, deltaTime, step);
                if (targetY < groundY - .001f)
                {
                    if (!room.CanPass(current with { Y = groundY }, NpcDetour.BodyRadius))
                    {
                        Halt(false);
                        return;
                    }
                    next = current;
                    step = 0;
                    targetY = ApproachHeight(current.Y, groundY, deltaTime);
                }
            }
        }

        next = new Vector3(next.X, targetY, next.Z);

        // 跳跃期间朝向锁定在起跳时的朝向（v0.18.10）—— 与 FF14 玩家跳跃一致，
        // 也避免 SetRotation 每帧重置动画状态导致一次性跳跃动作反复重播。
        MoveTo(npc, next, _jumping ? _jumpRotation : CurrentRotation);
        // 规划器刚交还直路时仍可能有步长上限，按实际路线状态结束计时。
        var onDetour = guided ? _guide.Following : detouring && _detour.Walking;
        if (crossing || (_jumpReason == null && !onDetour))
            _secondarySeconds = 0;
        _navigation = _jumpReason != null ? "直线接近障碍"
            : crossing ? "跨落差跟随" : yielding ? "给其他 NPC 让行" : guided ? _guide.Status
            : detouring ? (_detour.Walking ? "沿本地路线绕行" : "重新直接跟随")
            : Calling ? "走向玩家前方" : goal.IsRoam ? "游荡中" : "直接跟随";
        _detour.Arrived(next);

        CurrentSpeed = step / deltaTime;
        CurrentGait = MovingGait(wantedGait, CurrentSpeed);
        IsMoving = CurrentGait != Gait.站立;
    }

    private static float ApproachHeight(float y, float target, float dt, float horizontal = 0)
    {
        var maxStep = 9f * dt;
        var rise = MathF.Min(6f * dt, MathF.Sqrt(MathF.Max(0, maxStep * maxStep - horizontal * horizontal)));
        return y + Math.Clamp(target - y, -rise, rise);
    }

    // 接管或召唤后根位置可能悬空或略低于地板。起点高度超出单步容差时，
    // 所有方向的扫掠都会失败。仅在原 XZ 核实连续地面和净空，逐帧垂直贴地。
    private bool SettleFeet(NpcHandle npc, Vector3 current, float dt, NpcCollisionWorld? exit = null)
    {
        var world = exit ?? _world;
        var floor = world.GroundHeight(current);
        var dy = floor - current.Y;
        var minimum = _settlingFeet ? .001f : exit != null ? .08f : .4001f;
        _settlingFeet = false;
        // 较高的松手落点可向下贴地。仍限制上移、跨层落差及四周支撑。
        if (!float.IsFinite(dy) || MathF.Abs(dy) <= minimum || dy > .75f || dy < -1.2f) return false;
        var feet = current with { Y = floor };
        if (!world.CanStand(feet, .25f)) return false;
        foreach (var side in (ReadOnlySpan<Vector3>)[Vector3.UnitX, -Vector3.UnitX, Vector3.UnitZ, -Vector3.UnitZ])
        {
            var height = world.GroundHeight(feet + side * .25f);
            // 住宅门槛和楼梯两侧可以落在相邻踏面。这里仅修正脚下 Y，
            // 下一步仍由完整扫掠决定能否通过门框、矮栏和前方的落差。
            if (!AvoidancePlanner.WithinStep(height, floor)) return false;
        }
        var top = feet + Vector3.UnitY * 1.6f;
        if (dy < 0 && (world.Raycast(top, Vector3.UnitY, -dy, CollisionLayer.Geometry) != null
            || world.Raycast(top, Vector3.UnitY, -dy, CollisionLayer.Furniture) != null)) return false;
        Halt(false);
        _detour.Reset();
        _noExitSeconds = 0;
        MoveTo(npc, current + Vector3.UnitY * Math.Clamp(dy, -3f * dt, 3f * dt), CurrentRotation);
        _settlingFeet = true;
        _navigation = "原地贴地";
        return true;
    }

    // 每个槽位独立重试。只缓存当前位置脱困失败这一事实，绝不缓存通过的步子。
    private bool RecoverContact(NpcHandle npc, Vector3 here, Vector3 desired, float dt, bool canRecover)
    {
        Vector3 away = default, tangent = default;
        var room = _world as NpcCollisionWorld;
        bool furniture = room is { HousingActive: true } && NpcHousing.FindOverlap(here, out away, out tangent);
        if (_wallRetry > 0 && here == _wallRetryAt && furniture == _retryFurniture)
        {
            // 普通直达和绕行仍可逐帧尝试。圆内必须先单调退出，不能借普通路线穿过家具。
            return furniture && HoldAtFurniture();
        }
        _wallRetry = 0;

        var exit = furniture ? room!.ForExit(here) : null;
        if ((furniture || _settlingFeet) && SettleFeet(npc, here, dt, exit)) return true;
        var planner = exit == null ? _planner : new AvoidancePlanner(exit);
        var recovery = new NpcContactRecovery(exit ?? _world, planner, here, PlayerPosition, dt, furniture, AvoidPlayer);
        var result = recovery.WallStep(out var step);
        if (result == ContactResult.Clear && furniture)
            result = recovery.FurnitureStep(desired, away, tangent, out step);
        switch (result)
        {
            case ContactResult.Clear:
                return false;
            case ContactResult.Failed:
                Halt(true);
                return true;
            case ContactResult.Moved:
                return ApplySeparation(npc, step.Position, step.Direction, step.Distance, dt,
                    furniture ? "家具退让" : "贴墙退让");
            default:
                _wallRetryAt = here;
                _retryFurniture = furniture;
                // Keep sealed furniture from repeating a full multi-lane
                // recovery probe every frame.  100 ms still leaves a newly
                // opened side within the 120 ms release target at 30/60/144 Hz.
                _wallRetry = .1f;
                return furniture && HoldAtFurniture();
        }

        // 探测失败与两次探测间的等待共用计时。仍卡在家具内时不能就地判为次到位。
        bool HoldAtFurniture()
        {
            Halt(false);
            _navigation = "家具退让受阻";
            if (!canRecover) return true;
            _furnitureBlockedThisFrame = true;
            _noExitSeconds = _secondarySeconds = 0;
            _furnitureBlockedSeconds += dt;
            if (_furnitureBlockedSeconds >= FurnitureTimeout - 1e-6)
                RecoverAtSpawn(npc, Recovery.Furniture);
            else
                _navigation = $"家具退让受阻 · {_furnitureBlockedSeconds:F2} / 3 秒";
            return true;
        }
    }

    private bool ApplySeparation(NpcHandle npc, Vector3 next, Vector3 dir, float distance, float dt, string state)
    {
        _noExitSeconds = 0;
        _detour.Reset();
        _guide.Pause(0);
        _horizontalVelocity = Vector3.Zero;
        _plannedSpeed = 0;
        CurrentSpeed = distance / dt;
        CurrentGait = MovingGait(Gait.行走, CurrentSpeed);
        IsMoving = CurrentGait != Gait.站立;
        RotateTowards(npc, MathF.Atan2(dir.X, dir.Z), dt, Gait.行走);
        MoveTo(npc, next, CurrentRotation);
        _navigation = state;
        return true;
    }

    internal static bool InPlayerPath(Vector3 relative, Vector3 velocity)
    {
        float speed = velocity.Length();
        if (speed < .35f) return false;
        var forward = velocity / speed;
        float along = Vector3.Dot(relative, forward);
        return along > 0 && along < 1.1f + .55f * speed && MathF.Abs(Vector3.Dot(relative, forward.Right())) < PlayerAvoidanceDistance;
    }
    private Vector3 PlanDirection(Vector3 current, MoveGoal goal, float dt)
    {
        var error = (goal.Point - current).Flat();
        var distance = error.Length();
        var strength = Math.Clamp(FollowStrength, .5f, 2.5f);
        var scale = Math.Clamp(SpeedScale, .25f, 3f);
        var accel = MotionTuning.Acceleration * strength * scale;
        var brake = MotionTuning.Deceleration * strength * scale;
        var dir = distance > 1e-6f ? error / distance : Vector3.Zero;

        if (goal.Pace is { } pace && pace.LengthSquared() > .04f)
        {
            // 玩家已经走完本帧，消掉一帧前馈偏差。制动距离约束的是相对速度。
            error -= pace * dt;
            var gap = error.Length();
            var catchUp = goal.Gait == Gait.奔跑 ? MathF.Max(MotionTuning.MaxRunSpeed, 9f) : MotionTuning.MaxWalkSpeed;
            var correction = MathF.Min(2.2f * strength * scale * gap, MathF.Sqrt(2 * brake * gap));
            if (goal.FollowRadius > 0)
            {
                // 内半圈只匹配玩家速度，保留起步、转弯和让行留下的自然偏移。
                // 外半圈平滑增大引力，越界时恢复完整追赶，避免边缘来回切换。
                var t = Math.Clamp(2 * gap / goal.FollowRadius - 1, 0, 1);
                correction *= t * t * (3 - 2 * t);
            }
            var desired = pace + error * (correction / MathF.Max(gap, .0001f));
            // 玩家迎面折返时，等到进入 85 cm 再绕已经来不及。按相对速度预判
            // 交会位置，往各自所在的一侧让行，仍由后续整段碰撞检查裁决。
            var relative = (current - PlayerPosition).Flat();
            var incoming = goal.PlayerVelocity ?? pace;
            var forward = Vector3.Normalize(incoming);
            var along = Vector3.Dot(relative, forward);
            var closing = Vector3.Dot(incoming - _horizontalVelocity, forward);
            if (AvoidPlayer && along > 0 && closing > .5f && along < .55f * closing + 1.1f)
            {
                var right = forward.Right();
                var side = Vector3.Dot(relative, right);
                if (MathF.Abs(side) < 1.15f)
                {
                    if (side < 0) right = -right;
                    var lateral = Math.Clamp((1.25f - MathF.Abs(side)) * 8, 0, 6);
                    desired += right * Math.Max(0, lateral - Vector3.Dot(desired, right));
                    // 玩家沿原路折返，脚印还在朝相反方向延伸。先取消迎头的速度分量。
                    if (Vector3.Dot(pace, incoming) < 0)
                        desired -= forward * Math.Min(0, Vector3.Dot(desired, forward));
                    // 从静止起步时，通常的加速度来不及避开近在眼前的玩家。
                    // 只在即将交会的窄带内加快侧步响应，步长仍由行走层和整段扫掠裁决。
                    if (MathF.Abs(side) < PlayerAvoidanceDistance && along < .95f + .2f * closing)
                    {
                        float urgency = Math.Clamp((.95f + .2f * closing - along) / .65f, 0, 1);
                        accel = MathF.Max(accel, 120f * urgency * scale);
                        catchUp = MathF.Max(catchUp, 6f * urgency);
                    }
                }
            }
            var speed = desired.Length();
            var limit = MathF.Max(pace.Length() + .45f * scale, catchUp * scale);
            var target = MathF.Min(speed, limit);
            _plannedSpeed += Math.Clamp(target - _plannedSpeed, -brake * dt, accel * dt);
            if (speed > .001f) dir = desired / speed;
        }
        else
        {
            var target = Calling ? MotionTuning.FallbackWalk : TargetSpeed(goal.Gait, distance, goal) * scale;
            _plannedSpeed = VelocityPlanner.NextSpeed(_plannedSpeed, target, distance - goal.StopRadius, accel, brake, dt);
        }
        return dir;
    }

    private Vector3 PassingSide(Vector3 current, Vector3 away, Vector3 normal, MoveGoal goal)
    {
        var tangent = new Vector3(normal.Z, 0, -normal.X);
        // 玩家正在朝自己靠近时，沿当前一侧让行，避免为回到队形横穿玩家。
        var turn = (goal.Point - PlayerPosition).Flat();
        if ((goal.PlayerVelocity ?? goal.Pace) is { } passing && Vector3.Dot(away, passing) > 0 && passing.LengthSquared() > .25f)
        {
            var right = passing.Right();
            turn = Vector3.Dot(away, right) < 0 ? -right : right;
        }
        if (Vector3.Dot(tangent, turn) < 0) tangent = -tangent;
        // 玩家挡在前面时，避让会改变之前检验过的跟随方向。门框、家具或
        // 墙面挡住首选侧时，先确认另一侧能容纳整个身体，再改变绕行方向。
        if (AvoidanceEnabled && !_jumping)
        {
            if (!_planner.TryStep(NpcDetour.Probe(current, tangent, .42f), out _)
                && !_planner.QueryFailed && _planner.TryStep(NpcDetour.Probe(current, -tangent, .42f), out _))
                tangent = -tangent;
        }
        return tangent;
    }

    // 在实际碰撞扫描前限制惯性步长。迎面交叉时沿玩家安全圆切线侧绕。
    private Vector3 PlanStep(Vector3 current, MoveGoal goal, Vector3 dir, float dt)
    {
        var away = (current - PlayerPosition).Flat();
        var length = away.Length();
        // 先改变期望速度，再做平滑。否则每帧都在用追赶方向抵消上一帧的让行速度。
        // 呼唤需走进常规 0.85 米避让圈，绕行时为 0.6 米碰撞复检留少量余量。
        var clearance = Calling ? CallDistance + CallArrival * .5f : PlayerAvoidanceDistance;
        if (AvoidPlayer && length > .001f && length < clearance && Vector3.Dot(dir, away) < 0)
        {
            var normal = away / length;
            dir = normal * .6f + PassingSide(current, away, normal, goal) * .8f;
        }
        var response = Math.Clamp(SteeringResponsiveness, 2f, 18f);
        if (AvoidPlayer && length < 2.5f && goal.PlayerVelocity is { } velocityNow && goal.Pace is { } trail
            && Vector3.Dot(trail, velocityNow) < 0 && Vector3.Dot(velocityNow, away) > 0)
            response = Math.Max(response, 24f);
        if (AvoidPlayer && length < 1.5f && goal.PlayerVelocity is { } approaching && InPlayerPath(away, approaching))
            response = Math.Max(response, 36f);
        var blend = 1 - MathF.Exp(-response * dt);
        _horizontalVelocity = Vector3.Lerp(_horizontalVelocity, dir * _plannedSpeed, blend);
        var step = _horizontalVelocity * dt;
        if (goal.Pace is not { } pace || pace.LengthSquared() <= .04f)
        {
            var error = (goal.Point - current).Flat();
            var distance = error.Length();
            var remaining = MathF.Max(0, distance - goal.StopRadius);
            if (step.LengthSquared() > remaining * remaining)
                step = Vector3.Normalize(step) * remaining;
        }

        // 防止匀速追赶的惯性沿玩家行进方向冲过队形。容忍一帧坐标未刷新的误差。
        if (goal.Pace is { } velocity && velocity.LengthSquared() > .04f)
        {
            var forward = Vector3.Normalize(velocity);
            // 前向偏移也要留出余量，否则在中心前方的 NPC 每一帧都被刹停。
            var roomAhead = MathF.Max(0, Vector3.Dot(goal.Point - current, forward) + .12f + goal.FollowRadius * .5f);
            step -= forward * MathF.Max(0, Vector3.Dot(step, forward) - roomAhead);
        }
        if (AvoidPlayer && length > .001f && length < 1.4f + step.Length())
        {
            var normal = away / length;
            var inward = -Vector3.Dot(step, normal);
            // 松手时可能本来就挨着玩家。纯切线小步在大坐标下会被舍入到
            // 安全圆内，导致复检拒绝、速度清零、下一帧再试同一步。先向外分配
            // 部分步长，切向分量按剩余长度计算，既不加速也不放松复检。
            var room = MathF.Max(length - clearance, -step.Length() * .5f);
            if (inward > room)
            {
                var tangent = PassingSide(current, away, normal, goal);
                var sideways = MathF.Sqrt(MathF.Max(0, step.LengthSquared() - room * room));
                step = tangent * sideways - normal * room;
                _horizontalVelocity = step / dt;
            }
        }
        return step;
    }

    private Gait MovingGait(Gait requested, float speed)
    {
        // 起跑服从目标层。速度迟滞仍逐帧采样，降档时保留减速过程中的跑步状态。
        var measured = ToGait(_gait.BySpeed(speed));
        return requested == Gait.奔跑 && speed > 0f ? Gait.奔跑 : measured;
    }

    /// <summary>按姿态与剩余距离决定目标速度（arrive：越近越慢）。</summary>
    private float TargetSpeed(Gait gait, float distance, MoveGoal goal)
    {
        if (gait == Gait.站立)
            return 0f;

        var baseSpeed = BaseSpeedFor(gait, distance);

        // arrive：进入 SlowRadius 之后按比例收速，最后刚好停在 StopRadius 上。
        // 不这么做的话她会一直冲过目标、掉头、再冲过来。
        if (distance < goal.SlowRadius)
            baseSpeed *= Math.Clamp(distance / MathF.Max(goal.SlowRadius, 0.01f), 0.15f, 1f);

        return baseSpeed;
    }

    /// <summary>
    /// 基速：**由玩家实测速度派生**，不再是写死的数字。
    ///
    /// <list type="bullet">
    /// <item>奔跑姿态 → 玩家速度 × <see cref="MotionTuning.RunCatchUp"/>（不乘就永远追不上），
    ///       同时动画层切到 run 动作 —— 这就是"跑起来要用跑的动作"。</item>
    /// <item>行走姿态 → 与玩家同速。</item>
    /// <item>玩家几乎静止 → 用兜底步速，否则她只能站着等你先动。</item>
    /// </list>
    /// 上下限用来兜住瞬移 / 极端加速，别把她甩飞。
    /// </summary>
    private float BaseSpeedFor(Gait gait, float distance)
    {
        // v0.18.4：跟随强度（引力）。
        // 奔跑全程放大（追人就是要有"非追上不可"的劲）；行走只在她仍落后于
        // 迟滞带下限（WalkLagDistance）时放大 —— 贴身时保持同速，不怼着你走。
        //
        // ⚠️ 行走提速的上限必须压在跑走分界（RunGaitThreshold=3.0）之下：
        // CurrentGait 按速度切姿态，速度一过 3.0 就判成奔跑 → 下一帧走奔跑公式
        // → 又慢回来 → 又判成行走 …… 姿态来回横跳（"走两步跑两步"）。
        // 2.9 = 分界之下留 0.1 余量。
        var strength = Math.Clamp(FollowStrength, 0.5f, 2.5f);

        if (gait == Gait.奔跑)
        {
            var chase = PlayerSpeed > 0.5f ? PlayerSpeed * MotionTuning.RunCatchUp
                                           : MotionTuning.FallbackRun;
            // v0.18.20：7.2 上限撤销，恢复 9.0 —— slide-trace + 用户目击证实平移与
            // 速度无关（她站得笔直地在滑 = 走路动画根本没播，换什么上限都一样滑）。
            // 真正的病灶在动画层，见 slide-trace 的动画状态列。
            return Math.Clamp(chase * strength, 1.5f, MathF.Max(MotionTuning.MaxRunSpeed, 9f));
        }

        var same = PlayerSpeed > 0.3f ? PlayerSpeed : MotionTuning.FallbackWalk;
        var lag  = distance > WalkLagDistance ? MathF.Max(strength, 1f) : 1f;
        var cap  = lag > 1f ? MotionTuning.RunGaitThreshold - 0.1f : MotionTuning.MaxWalkSpeed;
        return Math.Clamp(same * lag, 0.8f, cap);
    }

    /// <summary>目标姿态：<c>StopRadius</c> 内一律视为站立（已经到位了）。</summary>
    private static Gait ResolveGait(Gait requested, float distance, MoveGoal goal)
    {
        if (distance <= goal.StopRadius && !(goal.Pace is { } pace && pace.LengthSquared() > .04f))
            return Gait.站立;

        return requested;
    }

    /// <summary>
    /// 朝向平滑：按最大角速度逼近，而不是直接赋值。
    ///
    /// 直接 <c>SetRotation(target)</c> 的话她会"瞬移式转头"——很假，
    /// 而且游戏自己的朝向插值会和我们打架，出现抖动。
    ///
    /// <para><b>站定时（v0.14.0）走的是另一条规则</b>：
    /// 以前她会把整个身子一路拧向玩家，看起来就是"整个人原地旋转"。
    /// 现在改成"只从停下时的朝向偏最多 <see cref="MotionTuning.StandingTurnLimit"/>，
    /// 而且转得很慢、还有死区" —— 剩下的部分交给<b>头部/视线</b>去看（游戏自己的 look-at），
    /// 真要整个人转过来，是走两步顺带转的。</para>
    /// </summary>
    private void RotateTowards(NpcHandle npc, float target, float deltaTime, Gait gait)
    {
        var wanted = NormalizeAngle(target);

        if (gait == Gait.站立)
        {
            // 站定：先按"停下时的朝向"限幅，再套死区 + 慢速。
            var raw     = NormalizeAngle(wanted - _restYaw);

            // v0.16.2：开了 AllowFullTurn 就**不再限幅** ——
            // 头/眼追不上时让她真的把身体转过去（并带转身动作），而不是硬掰成平移旋转。
            var offset  = AllowFullTurn || Calling || Socializing
                        ? raw
                        : Math.Clamp(raw, -MotionTuning.StandingTurnLimit, MotionTuning.StandingTurnLimit);
            var diff    = NormalizeAngle(NormalizeAngle(_restYaw + offset) - CurrentRotation);

            // 呼唤、双人交谈都需要转向对方。最后不足 0.3° 时对齐。
            var precise = FacingCaller || Socializing;
            if (MathF.Abs(diff) < (precise ? .005f : MotionTuning.StandingTurnDeadzone))
            {
                if (precise) CurrentRotation = wanted;
                YawRate             = 0f; // 已进入死区：不再转身，转身动画应收起
                npc.DesiredRotation = CurrentRotation;
                return;
            }

            var slow = Math.Clamp(diff * (1f - MathF.Exp(-MotionTuning.StandingTurnStiffness * deltaTime)),
                                  -MotionTuning.StandingTurnRate * deltaTime,
                                   MotionTuning.StandingTurnRate * deltaTime);
            // 精确对齐的末段不能以极小角速度原地踏上好几步，还要给社交的开口留出时间。
            if (precise && MathF.Abs(slow) < .35f * deltaTime)
                slow = Math.Clamp(diff, -.35f * deltaTime, .35f * deltaTime);
            CurrentRotation     = NormalizeAngle(CurrentRotation + slow);
            if (AllowFullTurn) _restYaw = CurrentRotation;
            YawRate             = deltaTime > 0f ? slow / deltaTime : 0f;
            npc.DesiredRotation = CurrentRotation;
            return;
        }

        // 移动中：面朝前进方向。同时把"停下时的朝向基准"持续更新成当前朝向，
        // 这样她一停住，_restYaw 就是她最后走的方向，衔接得上。
        var diffMoving = NormalizeAngle(wanted - CurrentRotation);
        // 行进中滤掉细碎的左右摆动，限制角加速度。身体朝实际步子转，不干预碰撞选路。
        var targetRate = MathF.Abs(diffMoving) < .05f ? 0f
            : Math.Clamp(diffMoving * TurnStiffness, -MotionTuning.TurnRate, MotionTuning.TurnRate);
        var rate = YawRate + Math.Clamp(targetRate - YawRate, -18f * deltaTime, 18f * deltaTime);
        var moved = Math.Clamp(rate * deltaTime, -MathF.Abs(diffMoving), MathF.Abs(diffMoving));
        CurrentRotation     = NormalizeAngle(CurrentRotation + moved);
        YawRate             = deltaTime > 0f ? moved / deltaTime : 0f;
        _restYaw            = CurrentRotation;
        npc.DesiredRotation = CurrentRotation;
    }

    private bool ClearsPlayer(Vector3 from, Vector3 to) => !AvoidPlayer || ClearsPlayer(from, to, PlayerPosition);

    internal static bool ClearsPlayer(Vector3 from, Vector3 to, Vector3 player)
    {
        var v = (to - from).Flat();
        var p = (player - from).Flat();
        var t = Math.Clamp(Vector3.Dot(p, v) / MathF.Max(v.LengthSquared(), 1e-9f), 0, 1);
        var radius = FollowController.PlayerClearance;
        return (p - t * v).LengthSquared() >= MathF.Min(radius * radius, p.LengthSquared()) - 1e-6f;
    }

    public static float NormalizeAngle(float a)
    {
        while (a >  MathF.PI) a -= MathF.Tau;
        while (a < -MathF.PI) a += MathF.Tau;
        return a;
    }

    public static Vector3 ToNumerics(GameVector3 v) => new(v.X, v.Y, v.Z);
    public static GameVector3 ToGame(Vector3 v)      => new(v.X, v.Y, v.Z);

    internal bool CanSettleAtOffset(Vector3 here, Vector3 center)
    {
        var delta = (center - here).Flat();
        return !AvoidanceEnabled || delta.LengthSquared() < .0001f
            || _planner.TryStep(NpcDetour.Probe(here, delta, delta.Length()), out _);
    }

    // 行进中也要核对队形。缓存相对偏移，让落点随玩家移动，不追逐上一帧的世界坐标。
    internal Vector3 ResolveFormation(Vector3 player, Vector3 forward, Vector3 requested, bool moving)
    {
        if (_world is NpcCollisionWorld scene) scene.PlayerFloorY = player.Y;
        if (!AvoidanceEnabled || !CanRoam || Paused || IsJumping || _waitingForSpawn != null) return requested;
        var offset = (requested - player).Flat();
        if (!AvoidPlayer && offset.LengthSquared() < .000001f) return requested;
        if (_formationRefresh > 0 && moving == _movingFormation
            && Vector3.DistanceSquared(player, _formationAnchor) < (moving ? 1f : .0025f)
            && Vector3.DistanceSquared(offset, _formationRequest) < .0025f)
            return player + _formationPoint;

        _movingFormation = moving;
        _formationAnchor = player;
        _formationRequest = _formationPoint = offset;
        _formationRefresh = moving ? .18f : .6f;
        var right = forward.Right();
        var across = Vector3.Dot(offset, right);
        var along = Vector3.Dot(offset, forward);
        var side = right * (across < 0 ? -1 : 1);
        ReadOnlySpan<Vector3> candidates = [
            offset,
            moving ? forward * along : default,
            right * across + forward * (along * .75f),
            right * across + forward * (along * .50f),
            right * across + forward * (along * .25f),
            side, -side, -forward, forward
        ];
        foreach (var candidate in candidates)
        {
            var length = candidate.Length();
            if (length < (AvoidPlayer ? .899f : .001f)) continue;
            if (_planner.TryStep(NpcDetour.Probe(player, candidate, length), out _))
            {
                _formationPoint = candidate;
                break;
            }
            if (_planner.QueryFailed) break;
        }
        // 玩家站稳后，立即放弃去不可达旧目标的搜索和重试冷却。
        if (!moving && Vector3.DistanceSquared(_formationPoint, offset) > .0025f && !_detour.Walking)
            _detour.Retarget(player + _formationPoint);
        return player + _formationPoint;
    }

    // 卡住和拉远共用同一落点校验。先试用户的出生偏移，再试玩家身边的地面。
    // 以玩家为起点扫完整条线，拒绝隔墙、悬空、低顶或无地面的候选。
    private bool TryResummonNearPlayer(NpcHandle npc, bool restoreSpawn, out bool alreadyThere)
    {
        alreadyThere = false;
        if (_landingRetry > 0 || !PlayerPosition.Dto().Valid() || !float.IsFinite(PlayerRotation)) return false;
        var current = ToNumerics(((GameObject*)npc.Address)->Position);
        if (PlayerAirGap > 0 && PlayerPosition.Y - current.Y > PlayerAirGap) return false;
        _landingRetry = .5f;
        var forward = new Vector3(MathF.Sin(PlayerRotation), 0, MathF.Cos(PlayerRotation));
        var side = forward.Right() * (SpawnOffsetSide < 0 ? -1 : 1);
        var spawn = forward.Right() * SpawnOffsetSide - forward * SpawnOffsetBehind;
        ReadOnlySpan<Vector3> offsets = [
            spawn, -forward, side, -side, forward,
            (side - forward) * .75f, (-side - forward) * .75f,
            (side + forward) * .75f, (forward - side) * .75f
        ];
        foreach (var offset in offsets)
        {
            var length = offset.Length();
            // 越障失败或绕障超时时还原召唤偏移，包括用户主动设置的贴身或零偏移。
            if (!float.IsFinite(length) || !restoreSpawn && length < .85f) continue;
            Vector3 landing;
            if (length < .001f)
            {
                var y = _world.GroundHeight(PlayerPosition);
                if (!float.IsFinite(y)) continue;
                landing = PlayerPosition with { Y = y };
                if (!_world.CanStand(landing, NpcDetour.BodyRadius)) continue;
            }
            else if (_planner.TryStep(NpcDetour.Probe(PlayerPosition, offset, length), out var feet))
                landing = feet.Vector();
            else
            {
                if (_planner.QueryFailed) return false;
                continue;
            }
            if (MathF.Abs(landing.Y - PlayerPosition.Y) > .8f) continue;
            // 同一站位仍被挡时不要每隔几秒重复刷回原处、触发抱怨台词。
            alreadyThere = !restoreSpawn && Vector3.DistanceSquared(current, landing) < .04f;
            if (alreadyThere) return false;
            SoftResummon(npc, landing, length < .001f ? PlayerRotation : MathF.Atan2(-offset.X, -offset.Z));
            return true;
        }
        return false;
    }

    /// <summary>
    /// 软重召唤：位置写过去之后，把运动层的<b>全部状态归零</b> ——
    /// 速度、姿态、朝向、卡住计时、绕行承诺、看门狗、跳跃残留。
    ///
    /// <para>等价于"销毁再召唤一次"，但<b>不走对象销毁/重建</b>：
    /// CreateBattleCharacter + PrepareModel 是重操作且有换区窗口的崩溃史（C0000005），
    /// 频繁触发才是真正的风险源。只写位置 + 清托管状态，拿到重召唤的全部好处，零风险。</para>
    /// </summary>
    private void SoftResummon(NpcHandle npc, Vector3 landing, float facing)
    {
        _writePose(npc, landing, facing);

        Reset();                          // 全部运动状态归零
        _navigation = "已在玩家附近重新落地"; // （含绕行 / 看门狗 / 跳跃 / 卡住计时）

        // v0.18.69.34：记请求值。若写入被外部钩子吞掉，下一帧会转入外部控制租约。
        _externalControl.RecordInternalWrite(landing, facing);

        _hasHeading = true;
        CurrentRotation     = facing;     // 朝向从"面朝玩家"重新开始，
        _restYaw            = facing;     // 站定转向的基准也以它为原点
        npc.DesiredRotation = facing;

        _watchdogRef = new Vector3(landing.X, 0f, landing.Z);
    }
}
