using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using PirtenHandoff;
using PirtenHandoff.Contracts;

namespace SmartNpc.Core;

/// <summary>读取 Slappy 公开姿势，并按用户选择上报本地演员。索引取自 GameObject，不能使用工厂的创建槽号。</summary>
internal sealed class SlappyInput(IDalamudPluginInterface pi)
{
    private ICallGateSubscriber<List<(int Giver, int Receiver, int Spot)>>? _poses;
    private ICallGateSubscriber<List<(int Giver, int Receiver, int Spot, bool Mine)>>? _live;
    private readonly HashSet<int> _actors = new();
    private float _poseRetry, _liveRetry;

    // GuestActors.Take 接受整张表，最后一次上报后 5 秒过期。按帧合并所有槽位，不能逐槽覆盖。
    private ICallGateSubscriber<int[], object>? _guests;
    private readonly record struct Guest(int Slot, int Index, nint Address);
    private readonly List<Guest> _offered = new(Configuration.ActorCount);
    private readonly List<Guest> _published = new(Configuration.ActorCount);
    private readonly int[] _indices = new int[Configuration.ActorCount];
    private float _renew, _retry;
    private string? _failure;
    private bool? _slappyEnabled, _dpsEnabled;
    private ICallGateSubscriber<bool>? _enabledGate, _dpsGate;
    private bool _commandFailed;
    internal bool WithdrawalFailed => _failure != null && _offered.Count == 0;

    // 普通场景下 Slappy 自己的 Editing 列表接受 Guests，单人设置 IPC 仅限 GPose。
    internal bool CanOpenDps(int slot) => _failure == null && _indices[slot] is >= 200 and <= 239
        && _published.Exists(actor => actor.Slot == slot && actor.Index == _indices[slot]);

    internal void OpenDps(int slot, ICommandManager commands)
    {
        if (!CanOpenDps(slot)) return;
        try { _commandFailed = !commands.ProcessCommand("/slappy dps"); }
        catch (Exception) { _commandFailed = true; }
    }

    private bool? ReadSwitch(string channel, ref ICallGateSubscriber<bool>? gate)
    {
        try
        {
            gate ??= pi.GetIpcSubscriber<bool>(channel);
            return gate.HasFunction ? gate.InvokeFunc() : null;
        }
        catch (Exception) { gate = null; return null; }
    }

    // LeadWalk.SelfMoveTimeline 取玩家第 0 槽。只读一次，供本帧所有角色比对。
    internal ushort ArmedMovement { get; private set; }

    internal unsafe void SampleLeader(nint address)
    {
        var player = (Character*)address;
        ArmedMovement = player != null && player->IsWeaponDrawn
            ? player->Timeline.TimelineSequencer.TimelineIds[0] : (ushort)0;
    }

    internal bool Sampled { get; private set; }
    internal bool PoseAvailable { get; private set; }
    internal bool LiveAvailable { get; private set; }

    internal string Status(int slot)
    {
        var index = _indices[slot];
        if (_failure != null && (_published.Exists(g => g.Slot == slot) || index is >= 200 and <= 239))
            return _failure;
        return index switch
        {
            0 => "等待召唤和模型同步",
            -1 => "等待对象表同步",
            -2 => "对象表中尚未识别为角色",
            < 200 or > 239 => $"对象 #{index} 不在 Slappy 支持的演员范围（200–239）",
            _ when !CanOpenDps(slot) => $"等待发送演员 #{index}",
            _ when _commandFailed => "无法打开 DPS 窗口，请检查 Slappy 是否已加载",
            _ when _slappyEnabled == false => $"演员 #{index} · 请在 Slappy 中启用插件",
            _ when _dpsEnabled == false => $"演员 #{index} · 请在 Slappy 中开启 DPS",
            _ when OwnsPose(index) => $"演员 #{index} · DPS 正在接管姿势",
            _ => $"已发送演员 #{index}，请在 Slappy 列表中确认"
        };
    }

    internal void BeginFrame()
    {
        // 没有玩家或 NPC 时本帧不查询 IPC，不能沿用旧的占用和在线状态。
        ArmedMovement = 0;
        Sampled = PoseAvailable = LiveAvailable = false;
        _actors.Clear();
        Array.Clear(_indices);
        _offered.Clear();
    }

    // 由通过 ClientObjectManager 校验的主副帧入口调用。还要与接收端使用的 Dalamud 对象表核对。
    internal void Offer(int slot, int index, nint address, IObjectTable? objects, NpcSlappyCompatibility model)
    {
        if (address == 0 || slot < 0 || slot >= _indices.Length || index <= 0) return;
        // Slappy 在演员离表时丢弃单人设置。首次登记要等同步，已登记的同一角色
        // 做骨骼调整时 ModelInSync 可短暂为 0，此时仍须维持登记并核对地址。
        var guest = new Guest(slot, index, address);
        if (!model.Ready && !(model is { KindReady: true, HumanDrawReady: true, SkeletonReady: true,
                PoseReady: true, BoneCount: > 0 and <= 4096 } && _published.Contains(guest))) return;
        _indices[slot] = index;
        if (index is < 200 or > 239) return;
        _indices[slot] = -1;
        var obj = objects?[index];
        if (obj?.Address != address) return;
        if (obj is not ICharacter) { _indices[slot] = -2; return; }
        foreach (var actor in _offered)
            if (actor.Slot == slot || actor.Index == index || actor.Address == address) return;
        _indices[slot] = index;
        _offered.Add(guest);
    }

    internal void Publish(float delta)
    {
        if (_offered.Count == 0 && _published.Count == 0)
        {
            _failure = null;
            _retry = 0;
            return;
        }
        if ((_retry -= delta) > 0) return;
        if ((_renew -= delta) > 0 && _offered.SequenceEqual(_published)) return;
        try
        {
            _guests ??= pi.GetIpcSubscriber<int[], object>("GrabbySlappy.Actors.Guests");
            if (!_guests.HasAction)
            {
                Retry("未检测到 DPS 演员接口，请确认已加载支持 Actors.Guests 的 Slappy（如 0.2.13）");
                return;
            }
            _guests.InvokeAction(_offered.Select(x => x.Index).ToArray());
            _published.Clear();
            _published.AddRange(_offered);
            _failure = null;
            if (_published.Count > 0)
            {
                _slappyEnabled = ReadSwitch("GrabbySlappy.IsEnabled", ref _enabledGate);
                _dpsEnabled = ReadSwitch("GrabbySlappy.Dps.IsOn", ref _dpsGate);
            }
            else _commandFailed = false;
            _renew = 1;
        }
        catch (Exception)
        {
            Retry(_offered.Count == 0 ? "撤回失败" : "发送失败");
        }
    }

    private void Retry(string reason)
    {
        _failure = reason + "，稍后重试";
        _guests = null;
        _retry = 1;
        _renew = 0;
    }

    internal void Withdraw()
    {
        BeginFrame();
        _retry = _renew = 0;
        Publish(0);
    }

    internal void Sample(float delta)
    {
        Sampled = true;
        _actors.Clear();
        // 0.1.1933 和 0.2.13 的 Api.Version 都是 2，前者没有 Live.Pairs。
        // 创建订阅也要独立重试，避免一个通道异常时丢失另一个通道。
        var poses = Read("GrabbySlappy.Dps.Pose.Pairs", ref _poses, ref _poseRetry, delta);
        PoseAvailable = poses != null;
        if (poses != null)
            foreach (var (a, b, _) in poses) { _actors.Add(a); _actors.Add(b); }

        var live = Read("GrabbySlappy.Dps.Live.Pairs", ref _live, ref _liveRetry, delta);
        LiveAvailable = live != null;
        if (live != null)
            foreach (var (a, b, _, _) in live) { _actors.Add(a); _actors.Add(b); }
    }

    private List<T>? Read<T>(string channel, ref ICallGateSubscriber<List<T>>? gate, ref float retry, float delta)
    {
        if ((retry -= delta) > 0) return null;
        try
        {
            gate ??= pi.GetIpcSubscriber<List<T>>(channel);
            if (gate.HasFunction) return gate.InvokeFunc();
        }
        catch (Exception)
        {
            // 提供方重载或签名不匹配。下一次重新获取订阅，期间继续观察原生姿态。
            gate = null;
        }
        retry = 1f;
        return null;
    }

    internal bool OwnsPose(int index) => _actors.Contains(index);
}

/// <summary>Slappy 已直接移动对象。记录实际姿态与预期写入的差异，供移动层判断接管与松手。</summary>
public sealed class NpcExternalControl
{
    private readonly ExternalActorStateMachine _state = new();
    private ActorPose? _expected;
    private ushort _foreignBase;

    internal bool OwnsAnimation { get; private set; }
    public bool IsActive => _state.Controlled;
    public bool Recovering => _state.Mode == ExternalActorMode.Recovering;
    public float RemainingSeconds => _state.State.RemainingLeaseSeconds;
    public string Reason { get; private set; } = string.Empty;

    public void Reset()
    {
        _state.Reset();
        _expected = null;
        _foreignBase = 0;
        OwnsAnimation = false;
        Reason = string.Empty;
    }

    internal ExternalControlSnapshot BeginFrame(Vector3 position, float rotation, float delta,
        bool enabled, bool pose, bool locked, ushort currentBase, ushort writtenBase)
    {
        var actual = new ActorPose(position.Dto(), rotation);
        var expected = _expected ?? actual;
        // 清零通常是模型重建。只有不同的非零基底才能作为其它写入者的证据。
        if (!enabled || currentBase == 0 || currentBase == writtenBase)
            _foreignBase = 0;
        else if (pose || locked || writtenBase != 0 || _foreignBase != 0)
            _foreignBase = currentBase;

        OwnsAnimation = enabled && (pose || locked || _foreignBase != 0);
        // 外部只接管动画时也必须保留控制。没有手持查询 IPC，纯位移使用实际采样。
        // 仅比较 XZ，避免贴地和跳跃高度修正误触。
        var frame = new ExternalControlFrame(actual.Position, rotation,
            expected.Position with { Y = position.Y }, expected.Rotation, delta);
        // 姿势列表只声明动画占用，不提供根变换指令。锁解除时仍可能有人牵着走。
        var snapshot = _state.Observe(frame, OwnsAnimation, enabled);
        _expected = actual;
        Reason = Recovering ? "释放恢复" : !IsActive ? "" : pose ? "Slappy 姿势"
            : locked ? "原生动画锁" : _foreignBase != 0 ? $"外部动画 #{_foreignBase}"
            : snapshot.Reason switch
            {
                ExternalControlReason.ExternalRotation => "外部朝向",
                ExternalControlReason.ExternalPositionAndRotation => "外部位置和朝向",
                _ => "外部位置"
            };
        return snapshot;
    }

    internal bool PositionChanged(Vector3 current) => _expected is { } expected
        && (current - expected.Position.Vector()).Flat().LengthSquared() > 1e-8f;

    internal bool WriteMissed(Vector3 current, float rotation) => _expected is { } expected
        && (current != expected.Position.Vector() || MathF.Abs(expected.Rotation - rotation) > .0001f);

    public void RecordInternalWrite(Vector3 expectedPosition, float expectedRotation)
        => _expected = new(expectedPosition.Dto(), expectedRotation);
}
